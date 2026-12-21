package main

import "time"

// Prefetch: names you keep using are renewed just before they expire, so the next
// lookup is instant instead of a round trip through the phone.
//
// Windows caches answers for the same TTL, so NexS only hears a name again right after
// it expired everywhere: refresh-on-hit (last tenth of the TTL) rarely gets the chance.
// A name counts as yours once it was asked twice; it is dropped after 30 minutes unused,
// so a site you left stops costing anything. At most 8 renewals per 5 s.
// ponytail: popularity = asked twice in 30 min; time-of-day patterns if this proves too little.

type usedName struct {
	q        []byte
	name     string
	asks     int
	lastUsed time.Time
}

const (
	prefetchKeep   = 30 * time.Minute
	prefetchAhead  = 8 * time.Second
	prefetchNames  = 512
	prefetchPerRun = 8
)

var used = map[string]*usedName{} // by cache key, under dnsMu

// noteUse is called for every forwarded query.
func noteUse(key, name string, q []byte, now time.Time) {
	dnsMu.Lock()
	defer dnsMu.Unlock()
	if u := used[key]; u != nil {
		u.asks++
		u.lastUsed = now
		return
	}
	if len(used) < prefetchNames {
		used[key] = &usedName{q: append([]byte(nil), q...), name: name, asks: 1, lastUsed: now}
	}
}

// due picks the names to renew now and forgets the ones no longer used.
func due(now time.Time) []*usedName {
	dnsMu.Lock()
	defer dnsMu.Unlock()
	var out []*usedName
	for key, u := range used {
		if now.Sub(u.lastUsed) > prefetchKeep {
			delete(used, key)
			continue
		}
		hit, ok := cache.get(key)
		if u.asks < 2 || !ok || refreshing[key] || len(out) >= prefetchPerRun {
			continue
		}
		if left := hit.expires.Sub(now); left <= prefetchAhead && hit.expires.Sub(hit.stored) >= 10*time.Second {
			refreshing[key] = true
			out = append(out, u)
		}
	}
	return out
}

func prefetchLoop(up func() bool) {
	for range time.Tick(5 * time.Second) {
		if !up() {
			continue
		}
		for _, u := range due(time.Now()) {
			go func() {
				key := string(u.q[2:])
				defer func() { dnsMu.Lock(); delete(refreshing, key); dnsMu.Unlock() }()
				prefetched.Add(1)
				sharedLookup(u.q, func() ([]byte, error) { return fetch(u.q, key, u.name) })
			}()
		}
	}
}
