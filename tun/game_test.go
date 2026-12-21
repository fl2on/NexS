package main

import (
	"testing"
	"time"
)

func TestLowRateProgress(t *testing.T) {
	old := lastRealtime.Load()
	defer lastRealtime.Store(old)
	markRealtime()
	var d direction
	d.peak.Store(256 << 10)
	done := make(chan bool, 2)
	go func() { d.takeBulk(32 << 10); done <- true }()
	go func() { limitApp(&flow{}, true, 50, 32<<10); done <- true }()
	timeout := time.After(1400 * time.Millisecond)
	for i := 0; i < 2; i++ {
		select {
		case <-done:
		case <-timeout:
			t.Fatal("32 KiB stalled")
		}
	}
}
func TestGameLatencyWindow(t *testing.T) {
	p := gamePing{}
	p.sample(40)
	p.sample(50)
	if !p.sample(110) || p.Jitter != 35 {
		t.Fatal(p)
	}
	p.sample(0)
	p.sample(48)
	if p.Missed != 1 || p.Jitter != 35 {
		t.Fatal(p)
	}
	for i := 0; i < 30; i++ {
		p.sample(42)
	}
	if p.Missed != 0 || p.Jitter != 0 || len(p.History) != 30 {
		t.Fatal(p)
	}
}
func TestGameRecognition(t *testing.T) {
	for _, app := range []string{"RobloxPlayerBeta.exe", "RobloxPlayer.exe", "cs2.exe", "FortniteClient-Win64-Shipping.exe", "VALORANT-Win64-Shipping.exe", gameName("javaw", 25565)} {
		if cat, l := category(app); cat != "juego" || l != 1 {
			t.Fatal(app, cat, l)
		}
	}
	if gameName("javaw", 443) != "javaw" {
		t.Fatal("other Java misclassified")
	}
	if traffic(true) == traffic(false) {
		t.Fatal("shared budget")
	}
}
