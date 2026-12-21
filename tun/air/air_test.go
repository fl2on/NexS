package air

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/binary"
	"io"
	"net"
	"testing"
	"time"
)

func TestAir(t *testing.T) {
	l, pin, e := Listen("127.0.0.1:0")
	if e != nil {
		t.Fatal(e)
	}
	defer l.Close()
	var key [32]byte
	rand.Read(key[:])
	go Serve(l, key, func() (net.Conn, error) {
		a, b := net.Pipe()
		go func() { defer b.Close(); io.Copy(b, b) }()
		return a, nil
	})
	ctx, cancel := context.WithTimeout(context.Background(), 12*time.Second)
	defer cancel()
	addr := l.Addr().String()
	if bad, _ := Dial(ctx, addr, [32]byte{}, key); bad != nil {
		bad.Close()
		t.Fatal("wrong pin")
	}
	if bad, _ := Dial(ctx, addr, pin, [32]byte{}); bad != nil {
		bad.Close()
		t.Fatal("wrong ticket")
	}
	s, e := Dial(ctx, addr, pin, key)
	if e != nil {
		t.Fatal(e)
	}
	defer s.Close()
	sent, large := Sent.Load(), StreamFrames.Load()
	var peers []net.Conn
	for range 4 {
		c, e := s.Open(ctx)
		if e != nil {
			t.Fatal(e)
		}
		defer c.Close()
		c.SetDeadline(time.Now().Add(6 * time.Second))
		peers = append(peers, c)
	}
	for i := range 32 {
		for j, c := range peers {
			n := []int{1, 80, 1000, 5000}[i%4]
			msg := binary.BigEndian.AppendUint16(nil, uint16(n))
			msg = append(msg, 127, 0, 0, 1, 1, byte(j))
			msg = append(msg, bytes.Repeat([]byte{byte(i)}, n)...)
			if _, err := c.Write(msg); err != nil {
				t.Fatal(err)
			}
			b := make([]byte, len(msg))
			if _, err := io.ReadFull(c, b); err != nil || !bytes.Equal(b, msg) {
				t.Fatal(i, j, err)
			}
		}
	}
	t.Log("native", Sent.Load()-sent, "large", StreamFrames.Load()-large)
	if Sent.Load()-sent != 192 || StreamFrames.Load()-large != 64 {
		t.Fatal("unexpected framing")
	}
}
