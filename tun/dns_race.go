package main

import (
	"context"
	"errors"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"golang.org/x/net/dns/dnsmessage"
)

type pendingDNS struct {
	done chan struct{}
	msg  []byte
	err  error
}

var pendingMu sync.Mutex
var pendingQueries = map[string]*pendingDNS{}
var sharedCount, fallbackCount, prefetched atomic.Int64

// Only the transaction ID may differ. Never share replies across different EDNS options.
func sharedLookup(q []byte, lookup func() ([]byte, error)) ([]byte, error) {
	key := string(q[2:])
	pendingMu.Lock()
	if pending := pendingQueries[key]; pending != nil {
		pendingMu.Unlock()
		sharedCount.Add(1)
		<-pending.done
		if pending.err != nil {
			return nil, pending.err
		}
		answer := append([]byte(nil), pending.msg...)
		copy(answer[:2], q[:2])
		return answer, nil
	}
	pending := &pendingDNS{done: make(chan struct{})}
	pendingQueries[key] = pending
	pendingMu.Unlock()
	pending.msg, pending.err = lookup()
	pendingMu.Lock()
	delete(pendingQueries, key)
	close(pending.done)
	pendingMu.Unlock()
	return pending.msg, pending.err
}

func validateDNS(q, a []byte) error {
	var p dnsmessage.Parser
	request, err := p.Start(q)
	if err != nil || request.Response {
		return errors.New("invalid DNS request")
	}
	question, err := p.Question()
	if err != nil {
		return err
	}
	var reply dnsmessage.Message
	if err := reply.Unpack(a); err != nil {
		return err
	}
	if !reply.Response || reply.Truncated || reply.ID != request.ID || reply.OpCode != request.OpCode || len(reply.Questions) != 1 {
		return errors.New("invalid DNS reply")
	}
	got := reply.Questions[0]
	if got.Type != question.Type || got.Class != question.Class || !strings.EqualFold(got.Name.String(), question.Name.String()) {
		return errors.New("mismatched DNS question")
	}
	if reply.RCode != dnsmessage.RCodeSuccess && reply.RCode != dnsmessage.RCodeNameError {
		return errors.New("resolver failure")
	}
	return nil
}

type dnsExchange func(context.Context, string, []byte) ([]byte, error)

// raceResolvers asks the best resolver first and waits its own hedge time (about its p99)
// before asking the next one too. A failure moves on at once. The first good answer wins.
//
// Losers are not cut off: each one finishes in the background (bounded by the query's
// deadline), so it records its true time and keeps its pooled TCP link to the resolver.
// Cutting them used to close that link, so the next query to it paid a new handshake,
// looked slow, and the ranking kept flipping.
func raceResolvers(parent context.Context, list []*resolver, q []byte, exchange dnsExchange) ([]byte, *resolver, error) {
	if len(list) == 0 {
		return nil, nil, errors.New("no DNS servers")
	}
	type result struct {
		idx    int
		answer []byte
		err    error
	}
	deadline, ok := parent.Deadline()
	if !ok {
		deadline = time.Now().Add(4500 * time.Millisecond)
	}
	results := make(chan result, len(list)) // buffered: losers never block after we return
	next, active := 0, 0
	start := func() {
		i := next
		next++
		active++
		go func() {
			ctx, cancel := context.WithDeadline(context.WithoutCancel(parent), deadline)
			defer cancel()
			begin := time.Now()
			a, err := exchange(ctx, list[i].addr, q)
			record(list[i], time.Since(begin), err == nil)
			results <- result{i, a, err}
		}()
	}
	start()
	dnsMu.Lock()
	wait := list[0].hedge()
	dnsMu.Unlock()
	timer := time.NewTimer(wait)
	defer timer.Stop()
	var last error
	for {
		select {
		case <-parent.Done():
			return nil, nil, parent.Err()
		case <-timer.C:
			if next < len(list) {
				dnsMu.Lock()
				wait = list[next-1].hedge()
				dnsMu.Unlock()
				start()
				timer.Reset(wait)
			}
		case res := <-results:
			active--
			if res.err == nil {
				if res.idx != 0 {
					fallbackCount.Add(1)
				}
				return res.answer, list[res.idx], nil
			}
			last = res.err
			if next < len(list) {
				start()
			} else if active == 0 {
				return nil, nil, last
			}
		}
	}
}
