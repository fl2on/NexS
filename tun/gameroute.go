package main

import (
	"sync"
	"time"
)

// Game route: for each game server, NexS measures the ping by the phone's own network and
// through the phone's VPN, and sends new connections to that server by the VPN only while
// it is clearly faster (a closer relay, a cleaner path than the carrier's). Only game
// servers are measured, so nothing else ever changes route.
//
// A live game is never moved: changing route changes the address the server sees, which
// would drop the match. The choice applies to the next connection (next match, next login).
// Manual choices in «Datos y juegos» always win, and if the VPN stops the route falls back.

type routeStat struct {
	direct, vpn   float64 // smoothed ms; 0 = no answer yet
	nDirect, nVPN int
	useVPN        bool
	seen, vpnAt   time.Time
}

const (
	routeSamples = 5                // answers needed on each path before deciding
	routeGainMs  = 8                // the VPN must win by at least this much…
	routeGain    = 0.85             // …and be at most 85 % of the direct ping
	routeBack    = 0.95             // leave the VPN once it is no longer 5 % better
	routeForget  = 30 * time.Minute // servers not played for this long are forgotten
	routeFresh   = 20 * time.Second // a VPN answer older than this means the VPN is down
)

var (
	routeMu    sync.Mutex
	gameRoutes = map[string]*routeStat{}
)

// notePath adds one ping (0 = no answer) on one path and updates the choice.
func notePath(server string, ms int, vpn bool, now time.Time) {
	routeMu.Lock()
	defer routeMu.Unlock()
	r := gameRoutes[server]
	if r == nil {
		r = &routeStat{}
		gameRoutes[server] = r
	}
	r.seen = now
	if ms > 0 {
		v, n := &r.direct, &r.nDirect
		if vpn {
			v, n = &r.vpn, &r.nVPN
			r.vpnAt = now
		}
		if *n == 0 {
			*v = float64(ms)
		} else {
			*v = *v*0.8 + float64(ms)*0.2
		}
		*n++
	}
	switch {
	case r.nDirect < routeSamples || r.nVPN < routeSamples:
		r.useVPN = false
	case !r.useVPN:
		r.useVPN = r.vpn+routeGainMs < r.direct && r.vpn < r.direct*routeGain
	default:
		r.useVPN = r.vpn < r.direct*routeBack
	}
	for s, other := range gameRoutes {
		if now.Sub(other.seen) > routeForget {
			delete(gameRoutes, s)
		}
	}
}

// gameViaVPN: should a new connection to this server go through the VPN?
func gameViaVPN(server string, now time.Time) bool {
	routeMu.Lock()
	defer routeMu.Unlock()
	r := gameRoutes[server]
	return r != nil && r.useVPN && now.Sub(r.vpnAt) < routeFresh
}

// routeInfo for the stats page: both pings and the choice.
func routeInfo(server string) (direct, vpn int, useVPN bool) {
	routeMu.Lock()
	defer routeMu.Unlock()
	if r := gameRoutes[server]; r != nil {
		return int(r.direct), int(r.vpn), r.useVPN
	}
	return 0, 0, false
}
