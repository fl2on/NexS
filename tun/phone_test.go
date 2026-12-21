package main

import (
	"crypto/tls"
	"encoding/binary"
	"io"
	"net"
	"os"
	"testing"
	"time"

	"golang.org/x/net/dns/dnsmessage"
)

// Opt-in only. Use a running NexS phone session without taking over USB or changing Windows routes.
func TestLivePhone(t *testing.T) {
	if os.Getenv("NEXS_TEST_PHONE") != "1" {
		t.Skip("requires active NexS link")
	}
	old, port := mobile, socksPort
	defer func() { mobile, socksPort = old, port }()
	mobile = mobileProfile{Enabled: true, PauseUpdates: true, MTU: 1420}
	socksPort = 10880
	for _, site := range []string{"example.com", "www.microsoft.com", "www.cloudflare.com"} {
		t.Run(site, func(t *testing.T) {
			c, s := net.Pipe()
			defer c.Close()
			go mobileDNS(s)
			c.SetDeadline(time.Now().Add(20 * time.Second))
			for i := 0; i < 4; i++ {
				start := time.Now()
				m := dnsmessage.Message{Header: dnsmessage.Header{ID: uint16(123 + i), RecursionDesired: true}, Questions: []dnsmessage.Question{{Name: dnsmessage.MustNewName(site + "."), Type: dnsmessage.TypeA, Class: dnsmessage.ClassINET}}}
				q, _ := m.Pack()
				if _, err := c.Write(append(binary.BigEndian.AppendUint16(nil, uint16(len(q))), q...)); err != nil {
					t.Fatal(err)
				}
				var n uint16
				if err := binary.Read(c, binary.BigEndian, &n); err != nil {
					t.Fatal(err)
				}
				b := make([]byte, n)
				if _, err := io.ReadFull(c, b); err != nil {
					t.Fatal(err)
				}
				var ans dnsmessage.Message
				if err := ans.Unpack(b); err != nil || ans.ID != m.ID || ans.RCode != 0 {
					t.Fatal("DNS", err, ans.RCode)
				}
				dst := ""
				for _, rr := range ans.Answers {
					if a, ok := rr.Body.(*dnsmessage.AResource); ok {
						dst = net.IP(a.A[:]).String()
						break
					}
				}
				if dst == "" {
					t.Fatal("missing IPv4")
				}
				dnsTime := time.Since(start)
				conn, err := socksVia(1, dst, 443, 0)
				if err != nil {
					t.Fatal(err)
				}
				conn.SetDeadline(time.Now().Add(8 * time.Second))
				client := tls.Client(conn, &tls.Config{ServerName: site, MinVersion: tls.VersionTLS12})
				err = client.Handshake()
				client.Close()
				if err != nil {
					t.Fatal(err)
				}
				t.Logf("DNS %v, TCP+TLS %v", dnsTime, time.Since(start)-dnsTime)
			}
		})
	}
}
