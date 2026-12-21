package main

import (
	"testing"
	"time"
)

func TestPrefetchChoice(t *testing.T) {
	savedCache, savedUsed := cache, used
	defer func() { cache, used = savedCache, savedUsed }()
	cache, used = newRecentIndex[cached](64), map[string]*usedName{}
	now := time.Now()
	entry := func(ttl, left time.Duration) cached {
		return cached{msg: []byte{0}, stored: now.Add(left - ttl), expires: now.Add(left)}
	}
	q := func(k string) []byte { return append([]byte{0, 0}, k...) }
	ask := func(k string, n int, at time.Time) {
		for range n {
			noteUse(k, k, q(k), at)
		}
	}
	ask("popular", 3, now)
	cache.put("popular", entry(time.Minute, 5*time.Second))
	ask("once", 1, now) // asked once: not yours yet
	cache.put("once", entry(time.Minute, 5*time.Second))
	ask("fresh", 3, now) // plenty of life left
	cache.put("fresh", entry(time.Minute, 50*time.Second))
	ask("short", 3, now) // TTL under 10 s: renewing would just hammer the resolver
	cache.put("short", entry(5*time.Second, 2*time.Second))
	ask("left", 3, now.Add(-31*time.Minute)) // not used for half an hour: forgotten
	cache.put("left", entry(time.Minute, 5*time.Second))
	ask("uncached", 3, now)

	got := due(now)
	if len(got) != 1 || got[0].name != "popular" {
		t.Fatal(len(got))
	}
	if _, ok := used["left"]; ok {
		t.Fatal("unused name kept")
	}
	if len(due(now)) != 0 { // already being renewed
		t.Fatal("renewed twice")
	}
	delete(refreshing, "popular")

	for i := range 40 { // a burst of expiring names is spread out
		k := string(rune('A' + i))
		ask(k, 2, now)
		cache.put(k, entry(time.Minute, time.Second))
	}
	if n := len(due(now)); n != prefetchPerRun {
		t.Fatal("per run", n)
	}
	for k := range refreshing {
		delete(refreshing, k)
	}
	for i := range 2 * prefetchNames {
		noteUse(string(rune(1000+i)), "x", q("x"), now)
	}
	if len(used) > prefetchNames {
		t.Fatal("unbounded", len(used))
	}
}
