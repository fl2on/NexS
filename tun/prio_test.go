package main

import (
	"testing"
	"time"
)

// Bulk flows run free without real-time traffic and are paced to the budget with it.
func TestBulkPacing(t *testing.T) {
	old := lastRealtime.Swap(0)
	defer lastRealtime.Store(old)
	var testLink direction
	testLink.peak.Store(4 << 20) // 4 MiB/s peak -> 3 MiB/s budget
	start := time.Now()
	for i := 0; i < 100; i++ {
		testLink.takeBulk(32 << 10)
	}
	if time.Since(start) > 50*time.Millisecond {
		t.Fatal("bulk was paced with no real-time traffic")
	}
	markRealtime()
	start = time.Now()
	for i := 0; i < 48; i++ { // 1.5 MiB at 3 MiB/s ~ 0.5 s
		testLink.takeBulk(32 << 10)
	}
	if d := time.Since(start); d < 350*time.Millisecond || d > 900*time.Millisecond {
		t.Fatalf("1.5 MiB took %v, want about 0.5 s", d)
	}
}

func TestBlocklist(t *testing.T) {
	blocked = map[string]string{"ads.example.com": "anuncios o rastreo"}
	if !isBlocked("ads.example.com.") || !isBlocked("x.ads.example.com") || isBlocked("example.com") || isBlocked("bads.example.com") {
		t.Fatal("blocklist matching is wrong")
	}
}

func TestSiteOf(t *testing.T) {
	if siteOf("www.youtube.com./A/ClassINET") != "youtube.com" || siteOf("valorant.com./AAAA/ClassINET") != "valorant.com" {
		t.Fatal("siteOf")
	}
}
