package main

import (
	"context"
	"encoding/binary"
	"io"
	"net"
	"sync"
	"sync/atomic"
	"time"
)

// Only idle TCP connections are shared. Each query has an exclusive reader,
// deadline and cancellation scope, so a slow resolver cannot stall its peers.
type idleDNS struct {
	net.Conn
	timer *time.Timer
}
type dnsConnections struct {
	sync.Mutex
	epoch uint64
	idle  map[string][]*idleDNS
}

var dnsLinks = dnsConnections{idle: make(map[string][]*idleDNS)}
var dnsReused atomic.Uint64

func (p *dnsConnections) reset() {
	p.Lock()
	p.epoch++
	old := p.idle
	p.idle = make(map[string][]*idleDNS)
	p.Unlock()
	for _, list := range old {
		for _, v := range list {
			v.timer.Stop()
			v.Close()
		}
	}
}

func (p *dnsConnections) take(server string) (net.Conn, uint64) {
	p.Lock()
	defer p.Unlock()
	list := p.idle[server]
	if len(list) == 0 {
		return nil, p.epoch
	}
	n := len(list) - 1
	v := list[n]
	p.idle[server] = list[:n]
	v.timer.Stop()
	return v.Conn, p.epoch
}

func (p *dnsConnections) put(server string, c net.Conn, epoch uint64) {
	p.Lock()
	if epoch != p.epoch || len(p.idle[server]) >= 2 {
		p.Unlock()
		c.Close()
		return
	}
	v := &idleDNS{Conn: c}
	p.idle[server] = append(p.idle[server], v)
	v.timer = time.AfterFunc(8*time.Second, func() {
		p.Lock()
		for i, item := range p.idle[server] {
			if item == v {
				list := p.idle[server]
				p.idle[server] = append(list[:i], list[i+1:]...)
				p.Unlock()
				c.Close()
				return
			}
		}
		p.Unlock()
	})
	p.Unlock()
}

func queryContext(ctx context.Context, server string, q []byte) ([]byte, error) {
	frame := append(binary.BigEndian.AppendUint16(nil, uint16(len(q))), q...)
	c, epoch := dnsLinks.take(server)
	if c != nil {
		a, err := exchangeDNS(ctx, c, server, epoch, q, frame)
		if err == nil {
			dnsReused.Add(1)
			return a, nil
		}
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		// Some upstreams close idle TCP early. Retry a standard lookup once.
		if len(q) < 12 || q[2]&0xf8 != 0 {
			return nil, err
		}
	}
	c, _, err := socksWithPayload(ctx, 1, server, 53, 0, frame)
	if err != nil { // phone not linked: the PC's own internet answers, so browsing never stops
		phoneDown()
		other := pickPath()
		if other == phonePath {
			return nil, err
		}
		if c, err = other.dial(server, 53); err != nil {
			return nil, err
		}
		return exchangeDNS(ctx, c, server, epoch, q, frame)
	}
	return exchangeDNS(ctx, c, server, epoch, q, nil)
}

func exchangeDNS(ctx context.Context, c net.Conn, server string, epoch uint64, q, write []byte) (answer []byte, err error) {
	stop := context.AfterFunc(ctx, func() { c.Close() })
	defer func() {
		if stop() && err == nil && ctx.Err() == nil && c.SetDeadline(time.Time{}) == nil {
			dnsLinks.put(server, c, epoch)
		} else {
			c.Close()
		}
	}()
	if err = c.SetDeadline(time.Now().Add(4 * time.Second)); err != nil {
		return nil, err
	}
	if write != nil {
		if _, err = c.Write(write); err != nil {
			return nil, err
		}
	}
	var size [2]byte
	if _, err = io.ReadFull(c, size[:]); err != nil {
		return nil, err
	}
	a := make([]byte, binary.BigEndian.Uint16(size[:]))
	if _, err = io.ReadFull(c, a); err != nil {
		return nil, err
	}
	return a, validateDNS(q, a)
}
