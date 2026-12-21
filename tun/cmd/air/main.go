// Android companion. The parent passes ephemeral credentials through stdin.
// Open the existing TLS UDP relay locally so NetMerge still owns the sockets.
package main

import (
	"context"
	"crypto/rand"
	"crypto/tls"
	"encoding/binary"
	"errors"
	"io"
	"net"
	"nexs-tun/air"
	"os"
	"time"
)

func main() {
	if len(os.Args) != 2 {
		return
	}
	target := os.Args[1]
	host, _, err := net.SplitHostPort(target)
	if err != nil || net.ParseIP(host).To4() == nil {
		return
	}
	var token, pin, key [32]byte
	if _, err = io.ReadFull(os.Stdin, token[:]); err != nil {
		return
	}
	if _, err = io.ReadFull(os.Stdin, pin[:]); err != nil {
		return
	}
	rand.Read(key[:])
	l, hash, err := air.Listen(net.JoinHostPort(host, "0"))
	if err != nil {
		return
	}
	defer l.Close()
	offer := append(net.ParseIP(host).To4(), binary.BigEndian.AppendUint16(nil, uint16(l.Addr().(*net.UDPAddr).Port))...)
	offer = append(offer, hash[:]...)
	offer = append(offer, key[:]...)
	if _, err = os.Stdout.Write(offer); err != nil {
		return
	}
	go func() { io.Copy(io.Discard, os.Stdin); os.Exit(0) }()
	air.Serve(l, key, func() (net.Conn, error) {
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		defer cancel()
		cfg := air.Pinned(pin)
		cfg.MinVersion = tls.VersionTLS12
		c, e := (&tls.Dialer{Config: cfg}).DialContext(ctx, "tcp4", target)
		if e != nil {
			return nil, e
		}
		c.SetDeadline(time.Now().Add(3 * time.Second))
		req := append(token[:], 0, 5, 1, 0, 5, 0x83, 0, 1, 0, 0, 0, 0, 0, 0)
		var reply [13]byte
		if _, e = c.Write(req); e == nil {
			_, e = io.ReadFull(c, reply[:])
		}
		if e != nil || reply[0] != 0 || reply[1] != 5 || reply[2] != 0 || reply[3] != 5 || reply[4] != 0 || reply[6] != 1 {
			c.Close()
			return nil, errors.New("phone relay unavailable")
		}
		c.SetDeadline(time.Time{})
		return c, nil
	})
}
