package main

import (
	"context"
	"encoding/binary"
	"io"
	"net"
	"nexs-tun/air"
	"strconv"
	"sync/atomic"
	"time"
)

var wireless atomic.Pointer[air.Session]
var airFlows atomic.Uint64

func onLocalRadio(ip net.IP) bool {
	if ip.IsLoopback() || !ip.IsPrivate() {
		return false
	}
	interfaces, _ := net.Interfaces()
	for _, nic := range interfaces {
		if nic.Flags&net.FlagUp == 0 || nic.Name == adapterName {
			continue
		}
		addrs, _ := nic.Addrs()
		for _, a := range addrs {
			if n, ok := a.(*net.IPNet); ok && n.Contains(ip) && !n.IP.Equal(ip) {
				return true
			}
		}
	}
	return false
}

func discoverAir(ctx context.Context) *air.Session {
	c, _, e := socksRequestContext(ctx, 0x87, "0.0.0.0", 0, 0)
	if e != nil {
		return nil
	}
	defer c.Close()
	var offer [70]byte
	c.SetReadDeadline(time.Now().Add(2 * time.Second))
	if _, e = io.ReadFull(c, offer[:]); e != nil {
		return nil
	}
	ip := net.IP(offer[:4])
	if !onLocalRadio(ip) {
		return nil
	}
	peer := net.JoinHostPort(ip.String(), strconv.Itoa(int(binary.BigEndian.Uint16(offer[4:]))))
	s, e := air.Dial(ctx, peer, [32]byte(offer[6:38]), [32]byte(offer[38:]))
	if e != nil {
		return nil
	}
	return s
}

func startAir(parent context.Context) context.CancelFunc {
	ctx, stop := context.WithCancel(parent)
	go watchAir(ctx)
	return stop
}
func watchAir(ctx context.Context) {
	for ctx.Err() == nil {
		timeout, cancel := context.WithTimeout(ctx, 4*time.Second)
		s := discoverAir(timeout)
		cancel()
		if s != nil {
			wireless.Store(s)
			select {
			case <-s.Done():
			case <-ctx.Done():
			}
			wireless.CompareAndSwap(s, nil)
			s.Close()
		}
		select {
		case <-ctx.Done():
			return
		case <-time.After(15 * time.Second):
		}
	}
}

// Try native datagrams only for the default route. Never replay an application
// packet after sending it, especially when the peer disappears mid-flow.
func openAir() net.Conn {
	s := wireless.Load()
	if s == nil {
		return nil
	}
	ctx, cancel := context.WithTimeout(context.Background(), 300*time.Millisecond)
	defer cancel()
	c, e := s.Open(ctx)
	if e != nil {
		return nil
	}
	airFlows.Add(1)
	return c
}
