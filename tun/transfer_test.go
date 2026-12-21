package main

import (
	"bufio"
	"context"
	"crypto/tls"
	"io"
	"net/http"
	"os"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"golang.org/x/net/dns/dnsmessage"
	"gvisor.dev/gvisor/pkg/buffer"
	"gvisor.dev/gvisor/pkg/tcpip"
	"gvisor.dev/gvisor/pkg/tcpip/adapters/gonet"
	"gvisor.dev/gvisor/pkg/tcpip/header"
	"gvisor.dev/gvisor/pkg/tcpip/link/channel"
	"gvisor.dev/gvisor/pkg/tcpip/network/ipv4"
	"gvisor.dev/gvisor/pkg/tcpip/stack"
	"gvisor.dev/gvisor/pkg/tcpip/transport/tcp"
)

// Pair the production tunnel stack with a synthetic IPv4 client. Only the final
// SOCKS hop uses the live phone. No Windows routes, settings or USB handles change.
func TestLiveMobileTransfer(t *testing.T) {
	if os.Getenv("NEXS_TEST_PHONE") != "1" {
		t.Skip("requires active NexS link")
	}
	old, m, port := mobile, mtu, socksPort
	defer func() { mobile, mtu, socksPort = old, m, port }()
	mobile = mobileProfile{Enabled: true, PauseUpdates: true, MTU: 1420}
	mtu, socksPort = mobile.MTU, 10880
	q := dnsmessage.Message{Header: dnsmessage.Header{ID: 456, RecursionDesired: true}, Questions: []dnsmessage.Question{{Name: dnsmessage.MustNewName("speed.cloudflare.com."), Type: dnsmessage.TypeA, Class: dnsmessage.ClassINET}}}
	raw, _ := q.Pack()
	start := time.Now()
	a, err := resolve(raw)
	dnsTime := time.Since(start)
	if err != nil {
		t.Fatal(err)
	}
	var ans dnsmessage.Message
	if err = ans.Unpack(a); err != nil {
		t.Fatal(err)
	}
	var dst tcpip.Address
	for _, r := range ans.Answers {
		if ip, ok := r.Body.(*dnsmessage.AResource); ok {
			dst = tcpip.AddrFrom4(ip.A)
			break
		}
	}
	if dst.Len() != 4 {
		t.Fatal("DNS")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	client := stack.New(stack.Options{NetworkProtocols: []stack.NetworkProtocolFactory{ipv4.NewProtocol}, TransportProtocols: []stack.TransportProtocolFactory{tcp.NewProtocol}})
	defer client.Close()
	link := channel.New(512, uint32(mtu), "")
	if e := client.CreateNIC(1, link); e != nil {
		t.Fatal(e)
	}
	addr := tcpip.AddrFrom4([4]byte{198, 18, 77, 1})
	if e := client.AddProtocolAddress(1, tcpip.ProtocolAddress{Protocol: ipv4.ProtocolNumber, AddressWithPrefix: addr.WithPrefix()}, stack.AddressProperties{}); e != nil {
		t.Fatal(e)
	}
	client.SetRouteTable([]tcpip.Route{{Destination: header.IPv4EmptySubnet, NIC: 1}})
	dev := &virtualTestDevice{in: make(chan []byte, 512), out: make(chan []byte, 512)}
	failed := make(chan struct{}, 2)
	server := newStack(ctx, dev, failed)
	var wg sync.WaitGroup
	var packets, largest, mss atomic.Int32
	wg.Add(2)
	go func() {
		defer wg.Done()
		defer close(dev.in)
		for {
			p := link.ReadContext(ctx)
			if p == nil {
				return
			}
			v := p.ToView()
			p.DecRef()
			b := append([]byte(nil), v.AsSlice()...)
			v.Release()
			select {
			case dev.in <- b:
			case <-ctx.Done():
				return
			}
		}
	}()
	go func() {
		defer wg.Done()
		for {
			select {
			case <-ctx.Done():
				return
			case b := <-dev.out:
				ip := header.IPv4(b)
				if len(b) > mtu || ip.TTL() != 65 || !ip.IsChecksumValid() {
					t.Error("invalid IP packet")
					return
				}
				if ip.TransportProtocol() == header.TCPProtocolNumber {
					tcpHeader := header.TCP(ip.Payload())
					if tcpHeader.Flags()&header.TCPFlagSyn != 0 {
						mss.Store(int32(header.ParseSynOptions(tcpHeader.Options(), true).MSS))
					}
				}
				packets.Add(1)
				if int32(len(b)) > largest.Load() {
					largest.Store(int32(len(b)))
				}
				p := stack.NewPacketBuffer(stack.PacketBufferOptions{Payload: buffer.MakeWithData(b)})
				link.InjectInbound(ipv4.ProtocolNumber, p)
				p.DecRef()
			}
		}
	}()
	defer func() {
		cancel()
		wg.Wait()
		server.Close()
		for i := 0; i < 2; i++ {
			select {
			case <-failed:
			case <-time.After(time.Second):
				t.Error("shutdown")
				return
			}
		}
	}()
	begin := time.Now()
	conn, err := gonet.DialContextTCP(ctx, client, tcpip.FullAddress{NIC: 1, Addr: dst, Port: 443}, ipv4.ProtocolNumber)
	if err != nil {
		t.Fatal(err)
	}
	tcpTime := time.Since(begin)
	conn.SetDeadline(time.Now().Add(10 * time.Second))
	c := tls.Client(conn, &tls.Config{ServerName: "speed.cloudflare.com", MinVersion: tls.VersionTLS12})
	defer c.Close()
	begin = time.Now()
	if err = c.HandshakeContext(ctx); err != nil {
		t.Fatal(err)
	}
	tlsTime := time.Since(begin)
	begin = time.Now()
	req, _ := http.NewRequest("GET", "https://speed.cloudflare.com/__down?bytes=262144", nil)
	req.Close = true
	if err = req.Write(c); err != nil {
		t.Fatal(err)
	}
	res, err := http.ReadResponse(bufio.NewReader(c), req)
	if err != nil {
		t.Fatal(err)
	}
	defer res.Body.Close()
	headersTime := time.Since(begin)
	begin = time.Now()
	n, err := io.Copy(io.Discard, io.LimitReader(res.Body, 262145))
	if err != nil || n != 262144 || res.StatusCode != 200 {
		t.Fatal(n, err, res.StatusCode)
	}
	t.Logf("DNS=%v TCP=%v TLS=%v headers=%v body=%v", dnsTime, tcpTime, tlsTime, headersTime, time.Since(begin))
	t.Logf("bytes=%d packets=%d largest=%d TTL=65 MSS=%d", n, packets.Load(), largest.Load(), mss.Load())
	if mss.Load() <= 0 || mss.Load() > int32(mtu-40) {
		t.Fatal("unexpected MSS")
	}
}
