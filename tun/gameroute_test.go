package main

import (
	"testing"
	"time"
)

func TestGameRoute(t *testing.T) {
	saved := gameRoutes
	defer func() { gameRoutes = saved }()
	gameRoutes = map[string]*routeStat{}
	now := time.Now()
	feed := func(server string, direct, vpn, n int) {
		for range n {
			now = now.Add(2 * time.Second)
			notePath(server, direct, false, now)
			notePath(server, vpn, true, now)
		}
	}
	feed("a", 90, 40, 4)
	if gameViaVPN("a", now) {
		t.Fatal("decided before enough samples")
	}
	feed("a", 90, 40, 2)
	if !gameViaVPN("a", now) {
		t.Fatal("clearly faster VPN not used")
	}
	feed("b", 60, 55, 10) // 5 ms better: not worth a different path
	if gameViaVPN("b", now) {
		t.Fatal("marginal gain")
	}
	feed("c", 20, 15, 10) // 25 % better but only 5 ms: not worth it
	if gameViaVPN("c", now) {
		t.Fatal("small absolute gain")
	}
	feed("a", 90, 88, 3) // VPN got worse but still a bit better: stays (no flapping)…
	if !gameViaVPN("a", now) {
		t.Fatal("flapped")
	}
	feed("a", 90, 100, 15) // …and leaves once it is not better
	if gameViaVPN("a", now) {
		t.Fatal("stuck on a slower VPN")
	}
	feed("d", 90, 40, 6)
	for range 12 { // VPN stopped answering: falls back by itself
		now = now.Add(2 * time.Second)
		notePath("d", 90, false, now)
		notePath("d", 0, true, now)
	}
	if gameViaVPN("d", now) {
		t.Fatal("VPN down but still chosen")
	}
	if _, ok := gameRoutes["b"]; !ok {
		t.Fatal("forgot too early")
	}
	notePath("e", 50, false, now.Add(time.Hour))
	if _, ok := gameRoutes["b"]; ok {
		t.Fatal("old server kept")
	}
}
