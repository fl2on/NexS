package main

import (
	"encoding/binary"
	"golang.org/x/net/dns/dnsmessage"
	"gvisor.dev/gvisor/pkg/tcpip/header"
	"io"
	"net"
	"testing"
)

func TestMobileIPv4(t *testing.T) {
	ip := header.IPv4(make([]byte, 20))
	ip[0] = 0x45
	ip[3] = 20
	ip.SetTTL(128)
	ip.SetChecksum(^ip.CalculateChecksum())
	if !mobilePacket(ip, nil) || ip.TTL() != 65 || !ip.IsChecksumValid() {
		t.Fatal("TTL/checksum")
	}
	if mobilePacket([]byte{0x45}, nil) || mobilePacket(append([]byte{0x60}, make([]byte, 39)...), nil) {
		t.Fatal("accepted non-IPv4")
	}
}
func TestMobileDNS(t *testing.T) {
	old := mobile
	defer func() { mobile = old }()
	mobile = mobileProfile{Enabled: true, PauseUpdates: true}
	for _, name := range []string{"download.windowsupdate.com.", "swcdn.apple.com.", "us.archive.ubuntu.com.", "notwindowsupdate.com."} {
		m := dnsmessage.Message{Header: dnsmessage.Header{ID: 42}, Questions: []dnsmessage.Question{{Name: dnsmessage.MustNewName(name), Type: dnsmessage.TypeA, Class: dnsmessage.ClassINET}}}
		q, _ := m.Pack()
		if name == "notwindowsupdate.com." {
			if updateAnswer(m.Header, m.Questions[0], "notwindowsupdate.com") != nil {
				t.Fatal("suffix")
			}
			continue
		}
		c, s := net.Pipe()
		go mobileDNS(s)
		if _, err := c.Write(append(binary.BigEndian.AppendUint16(nil, uint16(len(q))), q...)); err != nil {
			t.Fatal(err)
		}
		var n uint16
		if err := binary.Read(c, binary.BigEndian, &n); err != nil {
			t.Fatal(err)
		}
		b := make([]byte, n)
		_, err := io.ReadFull(c, b)
		c.Close()
		var ans dnsmessage.Message
		if err != nil || ans.Unpack(b) != nil || ans.ID != 42 || ans.RCode != dnsmessage.RCodeRefused {
			t.Fatal(name)
		}
	}
}
