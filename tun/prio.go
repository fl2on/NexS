package main

import (
	"io"
	"sync"
	"sync/atomic"
	"time"
)

// Separate upload and download budgets. Latency spikes reduce the share for
// background TCP traffic without changing the user's explicit per-app ceiling.
const (
	bulkAfter   = 256 << 10
	activeFor   = 2 * time.Second
	minBulkRate = 64 << 10
)

type direction struct {
	moved, peak, best       atomic.Int64
	bulk                    limiter
	lastBulk, pressureUntil atomic.Int64
	scale                   atomic.Int64
}

var downlink, uplink direction
var lastRealtime atomic.Int64

func traffic(upload bool) *direction {
	if upload {
		return &uplink
	}
	return &downlink
}

var clockOrigin = time.Now().Add(-time.Hour)

func tickNanos() int64     { return time.Since(clockOrigin).Nanoseconds() }
func markRealtime()        { lastRealtime.Store(tickNanos()) }
func realtimeActive() bool { return tickNanos()-lastRealtime.Load() < int64(activeFor) }

// Each direction of a UDP flow has a single reader. No locks or per-packet
// allocations. Ignore one-off discovery packets and ordinary web QUIC.
type packetCadence struct {
	first, last int64
	count       int
}

func (c *packetCadence) observe(f *flow, n int) {
	game := f.game.Load()
	if !game && (n > 1200 || f.port == 443) {
		return
	}
	now := tickNanos()
	if game || c.observeAt(now) {
		lastRealtime.Store(now)
	}
}
func (c *packetCadence) observeAt(now int64) bool {
	if c.count == 0 || now-c.last > int64(350*time.Millisecond) {
		c.first, c.count = now, 0
	}
	c.last = now
	if c.count < 4 {
		c.count++
	}
	return c.count >= 4 && now-c.first >= int64(30*time.Millisecond)
}

func (d *direction) signal(now int64) {
	if last := d.lastBulk.Load(); last > 0 && now-last < int64(1500*time.Millisecond) {
		d.pressureUntil.Store(now + int64(3*time.Second))
	}
}
func (d *direction) adjust(now int64, active bool) {
	scale := d.scale.Load()
	if scale == 0 || !active {
		scale = 100
	}
	if active && now < d.pressureUntil.Load() {
		scale = max(50, scale-5)
	} else if scale < 100 {
		scale++
	}
	d.scale.Store(scale)
}

func rateWatch() {
	last := time.Now()
	for range time.Tick(250 * time.Millisecond) {
		now := time.Now()
		elapsed := now.Sub(last).Seconds()
		last = now
		stamp := tickNanos()
		for _, d := range []*direction{&downlink, &uplink} {
			rate := int64(float64(d.moved.Swap(0)) / elapsed)
			best := d.best.Load()
			d.best.Store(max(rate, best-best/14400))
			peak := d.peak.Load()
			active := realtimeActive() && stamp-d.lastBulk.Load() < int64(time.Second)
			d.adjust(stamp, active)
			peak = nextPeak(peak, rate, active, d.scale.Load())
			d.peak.Store(max(rate, peak))
		}
	}
}

// Avoid carrying a fast Wi-Fi estimate indefinitely after cellular service
// slows down. Back off only with corroborating delay and actual bulk traffic.
func nextPeak(peak, rate int64, active bool, scale int64) int64 {
	switch {
	case !active:
		peak -= peak / 200
	case scale < 100 && rate >= minBulkRate/4 && rate < peak/3:
		peak -= peak / 10
	case scale == 100 && rate >= minBulkRate/2 && rate >= peak/2:
		peak += max(4096, peak/40)
	}
	return max(rate, peak)
}

type limiter struct {
	sync.Mutex
	tokens float64
	at     time.Time
}

// Reserve transmission times under the lock. Sleep outside it so an
// overscheduled Windows worker cannot hold up every other active stream.
func (l *limiter) take(n int, rate float64, burstSeconds float64, bulk bool) {
	floor := float64(minBulkRate)
	if bulk {
		floor = 16 << 10
	}
	rate = max(rate, floor)
	burst := max(1024, rate*burstSeconds)
	if !bulk {
		burst = max(4096, burst)
	}
	for n > 0 {
		if bulk && !realtimeActive() {
			return
		}
		size := min(n, int(burst))
		l.Lock()
		now := time.Now()
		l.tokens = min(burst, l.tokens+now.Sub(l.at).Seconds()*rate)
		l.at = now
		// Bound future reservations. Excess waiters recheck the live budget.
		if l.tokens < -rate*0.1 {
			l.Unlock()
			time.Sleep(10 * time.Millisecond)
			continue
		}
		l.tokens -= float64(size)
		wait := time.Duration(-l.tokens / rate * float64(time.Second))
		l.Unlock()
		if wait > 0 {
			time.Sleep(wait)
		}
		n -= size
	}
}
func (d *direction) budget() float64 {
	share := 0.75
	if d == &uplink {
		share = 0.65
	}
	scale := d.scale.Load()
	if scale == 0 {
		scale = 100
	}
	return max(16<<10, float64(max(minBulkRate, d.peak.Load()))*share*float64(scale)/100)
}
func (d *direction) pacedBudget() int64 {
	if !realtimeActive() || tickNanos()-d.lastBulk.Load() > int64(time.Second) {
		return 0
	}
	return int64(d.budget())
}
func (d *direction) takeBulk(n int) {
	if !realtimeActive() {
		return
	}
	d.lastBulk.Store(tickNanos())
	d.bulk.take(n, d.budget(), 0.012, true)
}

var limiters sync.Map

func limitApp(f *flow, upload bool, pct, n int) {
	name := "Otros"
	if p := f.app.Load(); p != nil {
		name = *p
	}
	key := name + "/down"
	if upload {
		key = name + "/up"
	}
	v, ok := limiters.Load(key)
	if !ok {
		v, _ = limiters.LoadOrStore(key, &limiter{})
	}
	d := traffic(upload)
	v.(*limiter).take(n, float64(d.best.Load())*float64(pct)/100, 0.1, false)
}

// pump copies src to dst, counting bytes and pacing the flow once it turns bulk.
// moved is shared by both directions of one flow.
func pump(dst io.Writer, src io.Reader, f *flow, upload bool) {
	moved := f.moved
	pct := &f.downPct
	if upload {
		pct = &f.upPct
	}
	buf := make([]byte, 32<<10)
	var transferred int64
	for {
		n, err := src.Read(buf)
		if n > 0 {
			moved.Add(int64(n))
			transferred += int64(n)
			d := traffic(upload)
			if f.game.Load() && n <= 1400 {
				markRealtime()
			}
			p := f.prio.Load()
			bulk := !f.pcLink.Load() && p != prioHigh && (transferred > bulkAfter || p == prioLow)
			for offset := 0; offset < n; {
				end := n
				if bulk && realtimeActive() {
					end = min(n, offset+min(8192, max(1024, int(d.budget()*0.012))))
					d.takeBulk(end - offset)
				}
				if limit := pct.Load(); limit > 0 && limit < 100 {
					limitApp(f, upload, int(limit), end-offset)
				}
				written, werr := dst.Write(buf[offset:end])
				if !f.pcLink.Load() {
					d.moved.Add(int64(written))
				}
				if werr != nil || written == 0 {
					return
				}
				offset += written
			}
		}
		if err != nil {
			return
		}
	}
}
