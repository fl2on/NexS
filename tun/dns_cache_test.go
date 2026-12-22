package main

import (
	"bytes"
	"encoding/binary"
	"fmt"
	"golang.org/x/net/dns/dnsmessage"
	"testing"
	"time"
)

func cacheFixture(t testing.TB) ([]byte, []byte) {
	t.Helper()
	name := dnsmessage.MustNewName("example.org.")
	m := dnsmessage.Message{Header: dnsmessage.Header{ID: 42, RecursionDesired: true}, Questions: []dnsmessage.Question{{Name: name, Type: dnsmessage.TypeA, Class: dnsmessage.ClassINET}}}
	q, err := m.Pack()
	if err != nil {
		t.Fatal(err)
	}
	m.Response = true
	m.Answers = []dnsmessage.Resource{{Header: dnsmessage.ResourceHeader{Name: name, Class: dnsmessage.ClassINET, TTL: 60}, Body: &dnsmessage.AResource{A: [4]byte{192, 0, 2, 1}}}}
	m.Additionals = []dnsmessage.Resource{{Header: dnsmessage.ResourceHeader{Name: dnsmessage.MustNewName("."), Class: 1232, TTL: 0x8000}, Body: &dnsmessage.OPTResource{}}}
	a, err := m.Pack()
	if err != nil {
		t.Fatal(err)
	}
	return q, a
}

func TestDNSCacheAging(t *testing.T) {
	q, a := cacheFixture(t)
	now := time.Now()
	hit, ok := cacheEntry(a, now)
	if !ok || hit.expires.Sub(now) != time.Minute {
		t.Fatal("expiry")
	}
	q[0] = 9
	var m dnsmessage.Message
	if err := m.Unpack(hit.answer(q, now.Add(47*time.Second))); err != nil {
		t.Fatal(err)
	}
	if m.ID != binary.BigEndian.Uint16(q) || m.Answers[0].Header.TTL != 13 || m.Additionals[0].Header.TTL != 0x8000 || !bytes.Equal(hit.msg, a) {
		t.Fatal("ID, TTL, EDNS or cache changed")
	}
	for n := range len(a) {
		if _, ok := cacheEntry(a[:n], now); ok {
			t.Fatalf("accepted truncated response %d", n)
		}
	}
	binary.BigEndian.PutUint32(a[hit.ttlOffsets[0]:], 0)
	if _, ok := cacheEntry(a, now); ok {
		t.Fatal("zero TTL")
	}
}

func TestDNSCacheLimit(t *testing.T) {
	_, a := cacheFixture(t)
	old := cache
	cache = newRecentIndex[cached](4096)
	defer func() { cache = old }()
	for i := range 4100 {
		store(fmt.Sprint(i), a)
	}
	if len(cache.entries) != 4096 {
		t.Fatal(len(cache.entries))
	}
	a[3] |= 3
	store("4099", a)
	if _, ok := cache.get("4099"); ok {
		t.Fatal("NXDOMAIN must invalidate cache")
	}
}

func TestDNSExhaustion(t *testing.T) {
	q, _ := cacheFixture(t)
	old := resolvers
	resolvers = nil
	defer func() { resolvers = old }()
	a, err := resolve(q)
	var m dnsmessage.Message
	if err != nil || m.Unpack(a) != nil || !m.Response || m.ID != 42 || m.RCode != dnsmessage.RCodeServerFailure || len(m.Questions) != 1 {
		t.Fatal("missing SERVFAIL", err)
	}
}
