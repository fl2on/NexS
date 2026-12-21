package main

import (
	"sync"
	"testing"
	"time"
)

func TestFPSWindow(t *testing.T) {
	var p gamePing
	for i := 0; i < 60; i++ {
		if p.sample(30 + i%3) {
			t.Fatal("stable baseline")
		}
	}
	if p.sample(48) || p.sample(30) {
		t.Fatal("isolated outlier")
	}
	if p.sample(49) || !p.sample(52) {
		t.Fatal("sustained delay")
	}
	if p.Base != 30 || p.P95 != 49 {
		t.Fatal(p.Base, p.P95)
	}
	if p.sample(0) || p.sample(51) {
		t.Fatal("missing probe treated as delay")
	}
	if !p.sample(110) {
		t.Fatal("large spike ignored")
	}
	for i := 1; i <= 90; i++ {
		p.sample(i)
	}
	for i, ms := range p.History {
		if ms != 61+i {
			t.Fatal("out of order", p.History)
		}
	}
	for range 30 {
		if p.sample(0) {
			t.Fatal("missing probe")
		}
	}
	if p.Base != 0 || p.P95 != 0 || p.Missed != 30 {
		t.Fatal("stale metrics")
	}
}
func TestFPSIsolation(t *testing.T) {
	var d, u direction
	now := tickNanos()
	d.lastBulk.Store(now)
	d.peak.Store(8 << 20)
	d.signal(now)
	u.signal(now)
	if u.pressureUntil.Load() != 0 {
		t.Fatal("idle direction penalized")
	}
	for i := range 12 {
		d.adjust(now+int64(i)*int64(250*time.Millisecond), true)
	}
	if d.scale.Load() != 50 {
		t.Fatal("floor")
	}
	peak := d.peak.Load()
	for range 12 {
		peak = nextPeak(peak, 512<<10, true, d.scale.Load())
	}
	if peak >= 3<<20 || peak < 512<<10 {
		t.Fatal("stale capacity", peak)
	}
	for range 50 {
		d.adjust(now+int64(4*time.Second), true)
	}
	if d.scale.Load() != 100 {
		t.Fatal("recovery")
	}
	d.signal(now)
	d.adjust(now, true)
	d.adjust(now, false)
	if d.scale.Load() != 100 {
		t.Fatal("stale limit")
	}
}
func TestFPSCadence(t *testing.T) {
	var c packetCadence
	for i := range 10 {
		if c.observeAt(int64(i) * int64(time.Second)) {
			t.Fatal("keepalive")
		}
	}
	start := int64(11 * time.Second)
	for i := range 3 {
		if c.observeAt(start + int64(i)*int64(time.Millisecond)) {
			t.Fatal("burst")
		}
	}
	if !c.observeAt(start + int64(40*time.Millisecond)) {
		t.Fatal("game traffic ignored")
	}
	if c.observeAt(start + int64(time.Second)) {
		t.Fatal("stale session")
	}
}
func TestFPSConcurrentProgress(t *testing.T) {
	old := lastRealtime.Swap(tickNanos())
	defer lastRealtime.Store(old)
	var d direction
	d.peak.Store(1 << 20)
	var group sync.WaitGroup
	start := time.Now()
	for range 8 {
		group.Add(1)
		go func() {
			defer group.Done()
			for range 8 {
				d.takeBulk(4096)
			}
		}()
	}
	group.Wait()
	if elapsed := time.Since(start); elapsed < 270*time.Millisecond || elapsed > 1500*time.Millisecond {
		t.Fatalf("aggregate pacing %v", elapsed)
	}
}
func BenchmarkFPSHistory(b *testing.B) {
	var p gamePing
	for b.Loop() {
		p.sample(34)
	}
}
