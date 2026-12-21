package main

import (
	"encoding/binary"
	"golang.zx2c4.com/wireguard/tun/netstack"
	"io"
	"net"
	"net/netip"
	"testing"
	"time"
)

func TestDatagramBoundaries(t *testing.T) {
	ip := net.IPv4(127, 0, 0, 1).To4()
	echo, err := net.ListenUDP("udp4", &net.UDPAddr{IP: ip})
	if err != nil {
		t.Fatal(err)
	}
	defer echo.Close()
	peer := echo.LocalAddr().(*net.UDPAddr)
	up, err := net.DialUDP("udp4", nil, peer)
	if err != nil {
		t.Fatal(err)
	}
	c, s := net.Pipe()
	defer c.Close()
	c.SetDeadline(time.Now().Add(3 * time.Second))
	echo.SetDeadline(time.Now().Add(3 * time.Second))
	done := make(chan struct{})
	go func() { relayDatagrams(s, up, ip, uint16(peer.Port)); close(done) }()
	for _, n := range []int{1, 1200, 32, 1400, 4096, 13} {
		b := make([]byte, n+8)
		binary.BigEndian.PutUint16(b, uint16(n))
		copy(b[2:], ip)
		binary.BigEndian.PutUint16(b[6:], uint16(peer.Port))
		b[len(b)-1] = 99
		if _, err = c.Write(b); err != nil {
			t.Fatal(err)
		}
		msg := make([]byte, 65535)
		m, client, err := echo.ReadFromUDP(msg)
		if err != nil || m != n || msg[m-1] != 99 {
			t.Fatal(m, err)
		}
		if _, err = echo.WriteToUDP(msg[:m], client); err != nil {
			t.Fatal(err)
		}
		if _, err = io.ReadFull(c, msg[:len(b)]); err != nil || string(msg[:len(b)]) != string(b) {
			t.Fatal("reply", err)
		}
	}
	c.Write(make([]byte, 8))
	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("wrong destination accepted")
	}
}
func TestTunnelUDPCommand(t *testing.T) {
	ip := netip.MustParseAddr("192.0.2.10")
	dev, stack, err := netstack.CreateNetTUN([]netip.Addr{ip}, nil, 1280)
	if err != nil {
		t.Fatal(err)
	}
	defer dev.Close()
	echo, err := stack.ListenUDPAddrPort(netip.AddrPortFrom(ip, 25565))
	if err != nil {
		t.Fatal(err)
	}
	defer echo.Close()
	c, s := net.Pipe()
	defer c.Close()
	c.SetDeadline(time.Now().Add(3 * time.Second))
	echo.SetDeadline(time.Now().Add(3 * time.Second))
	go serve(s, stack)
	c.Write([]byte{5, 1, 0})
	var answer [10]byte
	if _, err = io.ReadFull(c, answer[:2]); err != nil {
		t.Fatal(err)
	}
	host := ip.String()
	req := append([]byte{5, 0x86, 0, 3, byte(len(host))}, host...)
	c.Write(binary.BigEndian.AppendUint16(req, 25565))
	if _, err = io.ReadFull(c, answer[:]); err != nil || answer[1] != 0 {
		t.Fatal(err, answer)
	}
	frame := []byte{0, 3, 192, 0, 2, 10, 99, 221, 8, 9, 10}
	if _, err = c.Write(frame); err != nil {
		t.Fatal(err)
	}
	msg := make([]byte, 1024)
	n, src, err := echo.ReadFrom(msg)
	if err != nil || n != 3 {
		t.Fatal(err, n)
	}
	if _, err = echo.WriteTo(msg[:n], src); err != nil {
		t.Fatal(err)
	}
	if _, err = io.ReadFull(c, msg[:len(frame)]); err != nil || string(msg[:len(frame)]) != string(frame) {
		t.Fatal(err)
	}
}
