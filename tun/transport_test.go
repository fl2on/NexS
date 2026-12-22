package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/binary"
	"io"
	"net"
	"testing"
	"testing/iotest"
	"time"
)

func TestDatagramFrames(t *testing.T) {
	var frames bytes.Buffer
	sizes := []int{0, 1, 63, 1500, 16384, 16385, 65507, 2}
	for i, n := range sizes {
		frames.Write(binary.BigEndian.AppendUint16(nil, uint16(n)))
		frames.Write(make([]byte, 6))
		frames.Write(bytes.Repeat([]byte{byte(i)}, n))
	}
	for _, src := range []io.Reader{bytes.NewReader(frames.Bytes()), iotest.OneByteReader(bytes.NewReader(frames.Bytes()))} {
		r := bufio.NewReaderSize(src, 16384)
		var large []byte
		for i, n := range sizes {
			b, err := nextDatagram(r, &large)
			if err != nil || !bytes.Equal(b, bytes.Repeat([]byte{byte(i)}, n)) {
				t.Fatal(i, n, err)
			}
		}
		if _, err := nextDatagram(r, &large); err != io.EOF {
			t.Fatal(err)
		}
	}
}

func TestDNSIdleRecovery(t *testing.T) {
	listener, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	old := socksPort
	socksPort = listener.Addr().(*net.TCPAddr).Port
	defer func() { socksPort = old; dnsLinks.reset() }()
	q, a := cacheFixture(t)
	server := "192.0.2.1"
	dead, peer := net.Pipe()
	peer.Close()
	dnsLinks.put(server, dead, dnsLinks.epoch)
	go func() {
		c, e := listener.Accept()
		if e != nil {
			return
		}
		defer c.Close()
		for i := 0; i < 2; i++ {
			size := 2 + len(q)
			if i == 0 {
				size += 13
			}
			req := make([]byte, size)
			if _, e = io.ReadFull(c, req); e != nil {
				return
			}
			if !bytes.Equal(req[size-len(q):], q) {
				return
			}
			if i == 0 {
				c.Write([]byte{5, 0, 5, 0, 0, 1, 0, 0, 0, 0, 0, 0})
			}
			c.Write(append(binary.BigEndian.AppendUint16(nil, uint16(len(a))), a...))
		}
	}()
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	before := dnsReused.Load()
	for i := 0; i < 2; i++ {
		msg, e := queryContext(ctx, server, q)
		if e != nil || !bytes.Equal(msg, a) {
			t.Fatal(i, e)
		}
	}
	if dnsReused.Load() != before+1 {
		t.Fatal("second query was not reused")
	}
	dnsLinks.reset()
	if c, _ := dnsLinks.take(server); c != nil {
		t.Fatal("connection survived reset")
	}
}
