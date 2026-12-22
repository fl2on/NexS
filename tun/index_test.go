package main

import (
	"net"
	"os"
	"strconv"
	"testing"
	"time"
)

func BenchmarkCachedQuery(b *testing.B) {
	q, a := cacheFixture(b)
	store(string(q[2:]), a)
	before := stats.instant.Load()
	for b.Loop() {
		if _, e := resolve(q); e != nil {
			b.Fatal(e)
		}
	}
	if stats.instant.Load()-before != int64(b.N) {
		b.Fatal("not a cache hit")
	}
}
func BenchmarkCacheRotation(b *testing.B) {
	_, a := cacheFixture(b)
	keys := make([]string, 8192)
	for i := range keys {
		keys[i] = strconv.Itoa(i)
	}
	for i := range 4096 {
		store(keys[i], a)
	}
	i := 4096
	for b.Loop() {
		store(keys[i%len(keys)], a)
		i++
	}
}
func BenchmarkOwnerBurst(b *testing.B) {
	for b.Loop() {
		ports := make(map[uint16]uint32, 32)
		for i := range 32 {
			ports[uint16(48000+i)] = 0
		}
		lookupOwners(false, ports)
	}
}
func TestRecentIndex(t *testing.T) {
	r := newRecentIndex[int](3)
	r.put("a", 1)
	r.put("b", 2)
	r.put("c", 3)
	r.get("a")
	r.put("d", 4)
	if _, ok := r.get("b"); ok {
		t.Fatal("oldest survived")
	}
	r.put("a", 5)
	r.remove("d")
	r.put("e", 6)
	if v, ok := r.get("a"); !ok || v != 5 || r.order.Len() != 3 || len(r.entries) != 3 {
		t.Fatal("index inconsistent")
	}
}
func TestLoggerAndBrandIndex(t *testing.T) {
	for _, d := range ipLoggers {
		if !isIPLogger(d) || !isIPLogger("sub."+d+".") || isIPLogger("unrelated"+d) {
			t.Fatal(d)
		}
	}
	if distance("kitten", "sitting") != 3 || distance("roblox", "roblux") != 1 || scam("roblux.example") == "" || scam("www.roblox.com") != "" {
		t.Fatal("lookalike check")
	}
}
func TestPolicyBeforeCache(t *testing.T) {
	q, a := cacheFixture(t)
	old, oldVT := cache, vtList
	defer func() { cache = old; vtList = oldVT }()
	cache = newRecentIndex[cached](3)
	store(string(q[2:]), a)
	vtList = map[string]bool{"example.org": true}
	before := stats.instant.Load()
	if _, err := resolve(q); err != nil || stats.instant.Load() != before {
		t.Fatal("ignored fresh verdict", err)
	}
	vtList = map[string]bool{}
	if _, err := resolve(q); err != nil || stats.instant.Load() != before+1 {
		t.Fatal("stale verdict", err)
	}
}
func TestLiveOwnerIndex(t *testing.T) {
	listener, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	client, err := net.Dial("tcp4", listener.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	udp, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer udp.Close()
	for proto, port := range map[bool]int{false: client.LocalAddr().(*net.TCPAddr).Port, true: udp.LocalAddr().(*net.UDPAddr).Port} {
		p := uint16(port)
		ports := map[uint16]uint32{p: 0}
		lookupOwners(proto, ports)
		if ports[p] != uint32(os.Getpid()) || ports[p] != ownerPid(proto, p) {
			t.Fatalf("udp=%t unexpected owner %d", proto, ports[p])
		}
		f := &flow{udp: proto}
		queueOwner(f, p)
		deadline := time.Now().Add(time.Second)
		for f.app.Load() == nil && time.Now().Before(deadline) {
			time.Sleep(10 * time.Millisecond)
		}
		if f.app.Load() == nil {
			t.Fatal("delayed lookup failed")
		}
	}
}
