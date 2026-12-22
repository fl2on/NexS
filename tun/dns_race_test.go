package main

import (
	"context"
	"encoding/binary"
	"errors"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"golang.org/x/net/dns/dnsmessage"
)

func TestDNSFallback(t *testing.T) {
	list := []*resolver{{addr: "a"}, {addr: "b"}, {addr: "c"}, {addr: "d"}, {addr: "e"}}
	for i := range 6 {
		var count atomic.Int32
		_, winner, err := raceResolvers(context.Background(), list, nil, func(ctx context.Context, addr string, q []byte) ([]byte, error) {
			count.Add(1)
			if i < len(list) && addr == list[i].addr {
				return []byte{1}, nil
			}
			return nil, errors.New("offline")
		})
		if i == len(list) {
			if err == nil || count.Load() != 5 {
				t.Fatal("outage")
			}
			continue
		}
		if err != nil || winner != list[i] || int(count.Load()) != i+1 {
			t.Fatal(i, winner, err, count.Load())
		}
	}
}

func TestDNSStalled(t *testing.T) {
	ctx, cancel := context.WithTimeout(context.Background(), 300*time.Millisecond)
	defer cancel()
	finished := make(chan struct{})
	slow := &resolver{addr: "slow", ewma: 10 * time.Millisecond, rttvar: time.Millisecond}
	begin := time.Now()
	_, winner, err := raceResolvers(ctx, []*resolver{slow, {addr: "backup"}}, nil, func(ctx context.Context, addr string, q []byte) ([]byte, error) {
		if addr == "slow" {
			<-ctx.Done() // a stalled resolver: only the query deadline ends it
			defer close(finished)
			return nil, ctx.Err()
		}
		return []byte{1}, nil
	})
	if err != nil || winner.addr != "backup" {
		t.Fatal(winner, err)
	}
	if took := time.Since(begin); took > 100*time.Millisecond {
		t.Fatal("backup started late", took)
	}
	select {
	case <-finished: // the loser ran to the deadline instead of being cut, so it was measured
	case <-time.After(time.Second):
		t.Fatal("loser never finished")
	}
	time.Sleep(10 * time.Millisecond)
	dnsMu.Lock()
	defer dnsMu.Unlock()
	if slow.score() < 100*time.Millisecond {
		t.Fatal("stalled resolver still preferred", slow.score())
	}
}

// A preferred resolver that answers within its usual time must not trigger a backup:
// that was 50 of 61 queries when the head start was a fixed 45 ms on a 60-150 ms phone link.
func TestDNSNoNeedlessHedge(t *testing.T) {
	steady := &resolver{addr: "steady", ewma: 120 * time.Millisecond, rttvar: 10 * time.Millisecond}
	var asked atomic.Int32
	_, winner, err := raceResolvers(context.Background(), []*resolver{steady, {addr: "other"}}, nil, func(ctx context.Context, addr string, q []byte) ([]byte, error) {
		asked.Add(1)
		if addr == "steady" {
			time.Sleep(130 * time.Millisecond)
		}
		return []byte{1}, nil
	})
	if err != nil || winner != steady || asked.Load() != 1 {
		t.Fatal(winner, err, asked.Load())
	}
}

// RFC 6298 smoothing: one outlier moves the estimate a little, a steady resolver
// beats a jumpy one with the same average, and failures sink a resolver.
func TestDNSScoring(t *testing.T) {
	steady, jumpy, broken := &resolver{addr: "s"}, &resolver{addr: "j"}, &resolver{addr: "b"}
	for i := range 40 {
		record(steady, 60*time.Millisecond, true)
		record(jumpy, time.Duration(20+160*(i%2))*time.Millisecond, true) // averages 100 ms
		record(broken, 30*time.Millisecond, i%3 != 0)
	}
	if steady.ewma < 59*time.Millisecond || steady.ewma > 61*time.Millisecond || steady.rttvar > 2*time.Millisecond {
		t.Fatal("steady", steady.ewma, steady.rttvar)
	}
	if steady.score() >= jumpy.score() || jumpy.rttvar < 50*time.Millisecond {
		t.Fatal("jumpy", jumpy.ewma, jumpy.rttvar)
	}
	if broken.score() < 300*time.Millisecond {
		t.Fatal("broken", broken.score())
	}
	saved := resolvers
	resolvers = []*resolver{jumpy, broken, steady}
	defer func() { resolvers = saved }()
	if r := ranked(); r[0] != steady || r[2] != broken {
		t.Fatal("ranking", r[0].addr, r[1].addr, r[2].addr)
	}
	before := steady.ewma
	record(steady, time.Second, true)
	if steady.ewma > before+130*time.Millisecond {
		t.Fatal("one outlier moved it too much", steady.ewma)
	}
	if h := steady.hedge(); h < 25*time.Millisecond || h > 800*time.Millisecond {
		t.Fatal("hedge", h)
	}
}

func TestDNSValidation(t *testing.T) {
	m := dnsmessage.Message{Header: dnsmessage.Header{ID: 1}, Questions: []dnsmessage.Question{{Name: dnsmessage.MustNewName("example.org."), Type: dnsmessage.TypeA, Class: dnsmessage.ClassINET}}}
	q, _ := m.Pack()
	for _, h := range []dnsmessage.Header{{ID: 1}, {Response: true, ID: 2}, {Response: true, ID: 1, Truncated: true}, {Response: true, ID: 1, RCode: dnsmessage.RCodeServerFailure}, {Response: true, ID: 1, RCode: dnsmessage.RCodeRefused}} {
		m.Header = h
		a, _ := m.Pack()
		if validateDNS(q, a) == nil {
			t.Fatal(h)
		}
	}
	m.Header = dnsmessage.Header{ID: 1, Response: true}
	a, _ := m.Pack()
	if err := validateDNS(q, a); err != nil {
		t.Fatal(err)
	}
	m.Questions[0].Type = dnsmessage.TypeTXT
	a, _ = m.Pack()
	if validateDNS(q, a) == nil || validateDNS(q, a[:10]) == nil {
		t.Fatal("wrong question or malformed reply")
	}
}

func TestDNSCoalescing(t *testing.T) {
	const n = 64
	var calls atomic.Int32
	before := sharedCount.Load()
	var wg sync.WaitGroup
	release := make(chan struct{})
	for id := range n {
		wg.Add(1)
		go func() {
			defer wg.Done()
			q := binary.BigEndian.AppendUint16(nil, uint16(id))
			q = append(q, 1, 2, 3)
			a, err := sharedLookup(q, func() ([]byte, error) { calls.Add(1); <-release; return q, nil })
			if err != nil || binary.BigEndian.Uint16(a) != uint16(id) {
				t.Error(id, err)
			}
		}()
	}
	deadline := time.Now().Add(2 * time.Second)
	for sharedCount.Load()-before < n-1 && time.Now().Before(deadline) {
		time.Sleep(time.Millisecond)
	}
	close(release)
	wg.Wait()
	if calls.Load() != 1 {
		t.Fatal(calls.Load())
	}
}
