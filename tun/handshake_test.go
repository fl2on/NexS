package main

import (
	"context"
	"encoding/binary"
	wun "golang.zx2c4.com/wireguard/tun"
	"gvisor.dev/gvisor/pkg/tcpip/checksum"
	"gvisor.dev/gvisor/pkg/tcpip/header"
	"os"
	"testing"
	"time"
)

type virtualTestDevice struct {
	wun.Device
	in, out chan []byte
}

func (d *virtualTestDevice) BatchSize() int { return 1 }
func (d *virtualTestDevice) Read(bufs [][]byte, sizes []int, offset int) (int, error) {
	b, ok := <-d.in
	if !ok {
		return 0, os.ErrClosed
	}
	sizes[0] = copy(bufs[0][offset:], b)
	return 1, nil
}
func (d *virtualTestDevice) Write(bufs [][]byte, offset int) (int, error) {
	d.out <- append([]byte(nil), bufs[0][offset:]...)
	return 1, nil
}
func TestMobileHandshake(t *testing.T) {
	old, m := mobile, mtu
	defer func() { mobile, mtu = old, m }()
	mobile = mobileProfile{Enabled: true, MTU: 1420}
	mtu = mobile.MTU
	d := &virtualTestDevice{in: make(chan []byte, 1), out: make(chan []byte, 8)}
	failed := make(chan struct{}, 2)
	ctx, cancel := context.WithCancel(context.Background())
	s := newStack(ctx, d, failed)
	defer func() {
		cancel()
		close(d.in)
		s.Close()
		for i := 0; i < 2; i++ {
			select {
			case <-failed:
			case <-time.After(2 * time.Second):
				t.Error("worker did not stop")
				return
			}
		}
	}()
	// SYN to the local TCP DNS handler. No access to a real adapter or resolver.
	ip := header.IPv4([]byte{0x45, 0, 0, 44, 0, 0, 0x40, 0, 128, 6, 0, 0, 198, 18, 77, 1, 198, 18, 77, 53,
		0xc0, 1, 0, 53, 0, 0, 0, 1, 0, 0, 0, 0, 0x60, 2, 0xff, 0xff, 0, 0, 0, 0, 2, 4, 5, 180})
	ip.SetChecksum(^ip.CalculateChecksum())
	tcp := header.TCP(ip[20:])
	pseudo := header.PseudoHeaderChecksum(header.TCPProtocolNumber, ip.SourceAddress(), ip.DestinationAddress(), 24)
	tcp.SetChecksum(^checksum.Checksum(tcp, pseudo))
	d.in <- ip
	select {
	case b := <-d.out:
		reply := header.IPv4(b)
		if reply.TTL() != 65 || !reply.IsChecksumValid() {
			t.Fatal("IPv4", reply)
		}
		segment := header.TCP(reply.Payload())
		opts := segment.Options()
		if len(opts) < 4 || opts[0] != 2 || int(binary.BigEndian.Uint16(opts[2:])) != mtu-40 {
			t.Fatalf("TCP options %x", opts)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("missing SYN-ACK")
	}
}
