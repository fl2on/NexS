package main

import (
	"bufio"
	"cmp"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"nexs-tun/air"

	"encoding/json"
	"errors"
	"fmt"
	"html"

	"net"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"golang.org/x/net/dns/dnsmessage"
	"gvisor.dev/gvisor/pkg/tcpip/adapters/gonet"
)

// DNS optimizer: every query goes over TCP through the phone link to the resolver that has
// answered fastest lately, with a hedged second resolver if the first is slow, and a small cache.
// Background probes keep the ranking current.

type resolver struct {
	addr   string
	ewma   time.Duration // smoothed answer time (TCP's SRTT); 0 = not measured yet
	rttvar time.Duration // smoothed deviation (TCP's RTTVAR): how jumpy it is
}

// score ranks resolvers: a steady 60 ms beats one that swings between 20 and 200 ms.
func (r *resolver) score() time.Duration {
	if r.ewma == 0 {
		return 200 * time.Millisecond // unmeasured: tried soon, never first over a good one
	}
	return r.ewma + r.rttvar
}

// hedge is how long to wait for this resolver before asking the next one too: about its
// 99th percentile (RFC 6298's SRTT + 4·RTTVAR), so a backup goes out only when it is really late.
func (r *resolver) hedge() time.Duration {
	if r.ewma == 0 {
		return 150 * time.Millisecond
	}
	return min(max(r.ewma+4*r.rttvar, 25*time.Millisecond), 800*time.Millisecond)
}

var (
	dnsMu     sync.Mutex
	resolvers = []*resolver{{addr: "1.1.1.1"}, {addr: "8.8.8.8"}, {addr: "9.9.9.9"}, {addr: "1.0.0.1"}, {addr: "8.8.4.4"}}
	cache     = newRecentIndex[cached](4096)
)

type cached struct {
	msg             []byte
	stored, expires time.Time
	ttlOffsets      []int
}

// ranked returns resolvers best first.
func ranked() []*resolver {
	dnsMu.Lock()
	defer dnsMu.Unlock()
	out := append([]*resolver(nil), resolvers...)
	slices.SortStableFunc(out, func(a, b *resolver) int { return cmp.Compare(a.score(), b.score()) })
	return out
}

// record folds one answer time into the resolver's SRTT/RTTVAR (RFC 6298 gains: 1/8 and 1/4).
func record(r *resolver, took time.Duration, ok bool) {
	if !ok {
		took = time.Second // a failure sinks it in the ranking for a while
	}
	dnsMu.Lock()
	defer dnsMu.Unlock()
	if r.ewma == 0 {
		r.ewma, r.rttvar = took, took/2
		return
	}
	r.rttvar = (3*r.rttvar + (r.ewma - took).Abs()) / 4
	r.ewma = (7*r.ewma + took) / 8
}

func serveDNS(c *gonet.UDPConn) {
	defer c.Close()
	buf := make([]byte, 4096)
	for {
		c.SetReadDeadline(time.Now().Add(15 * time.Second))
		n, from, err := c.ReadFrom(buf)
		if err != nil {
			return
		}
		q := append([]byte(nil), buf[:n]...)
		go func() {
			if a, err := resolve(q); err == nil {
				noteVPNSite(a) // before the app gets the address, so its first connection already knows
				c.WriteTo(a, from)
			}
		}()
	}
}

// Blocking, AdGuard-style, from lists next to nexs-tun.exe (delete a file to turn it off):
//   - blocklist.txt: ads and trackers (StevenBlack's unified hosts, MIT) -> 0.0.0.0, fails at once.
//   - phishing.txt: phishing and scams (Phishing Army, free for personal use) -> blockAddr, where
//     the adapter serves a "Bloqueado por NexS" page and the PC app shows a warning.
//
// A name and all its subdomains match. Lookups are one map read per label: no measurable delay.
const blockAddr = "198.18.77.80"

var blocked = loadList("blocklist.txt", "anuncios o rastreo")

func init() {
	for name := range loadList("phishing.txt", "") {
		blocked[name] = "phishing o estafa"
	}
}

func loadList(file, reason string) map[string]string {
	set := map[string]string{}
	exe, _ := os.Executable()
	f, err := os.Open(filepath.Join(filepath.Dir(exe), file))
	if err != nil {
		return set
	}
	defer f.Close()
	lines := bufio.NewScanner(f)
	for lines.Scan() {
		fields := strings.Fields(lines.Text())
		if len(fields) == 0 || strings.HasPrefix(fields[0], "#") {
			continue
		}
		name := fields[0]
		if len(fields) >= 2 && (name == "0.0.0.0" || name == "127.0.0.1") { // hosts format
			name = fields[1]
		} else if len(fields) != 1 {
			continue
		}
		if name != "0.0.0.0" && name != "localhost" && strings.Contains(name, ".") {
			set[strings.ToLower(name)] = reason
		}
	}
	return set
}

// Sites the user let through from the block page, kept in %ProgramData%\NexS\permitidos.txt.
var (
	allowMu sync.Mutex
	allowed = loadAllowed()
)

// editing it needs administrator rights; add an "unallow" page if that ever matters.
func allowedFile() string { return filepath.Join(os.Getenv("ProgramData"), "NexS", "permitidos.txt") }

func loadAllowed() map[string]bool {
	set := map[string]bool{}
	data, _ := os.ReadFile(allowedFile())
	for _, line := range strings.Fields(string(data)) {
		set[line] = true
	}
	return set
}

func allow(name string) {
	allowMu.Lock()
	defer allowMu.Unlock()
	allowed[name] = true
	var lines []string
	for n := range allowed {
		lines = append(lines, n)
	}
	os.MkdirAll(filepath.Dir(allowedFile()), 0o755)
	os.WriteFile(allowedFile(), []byte(strings.Join(lines, "\n")+"\n"), 0o644)
}

// blockReason returns why a name is blocked, or "".
func blockReason(name string) string {
	name = strings.TrimSuffix(strings.ToLower(name), ".")
	allowMu.Lock()
	ok := allowed[name]
	allowMu.Unlock()
	if ok {
		return ""
	}
	if localName(name) { // router panels, localhost, the home network: never blocked
		return ""
	}
	if homograph(name) {
		return "dominio con letras falsas (homógrafo)"
	}
	if vtBad(name) {
		return "peligroso según VirusTotal"
	}
	if isIPLogger(name) { // it never gets your IP: the name answers with NexS's local block address
		return ipLoggerReason
	}
	if why := scam(name); why != "" {
		return why
	}
	for name != "" {
		if reason, ok := blocked[name]; ok {
			return reason
		}
		dot := strings.IndexByte(name, '.')
		if dot < 0 {
			return ""
		}
		name = name[dot+1:]
	}
	return ""
}

func isBlocked(name string) bool { return blockReason(name) != "" }

// blockedAnswer returns a reply for a blocked name, or nil. A real answer, not NXDOMAIN, because
// Windows retries a "no such domain" on its other adapters' DNS servers.
func blockedAnswer(h dnsmessage.Header, question dnsmessage.Question, name string) []byte {
	reason := blockReason(name)
	if reason == "" {
		noteSuspect(name)
		return nil
	}
	countBlock(strings.TrimSuffix(question.Name.String(), "."), reason)
	var a [4]byte
	if reason != "anuncios o rastreo" { // dangerous: the block page, with «continuar de todos modos»
		copy(a[:], net.ParseIP(blockAddr).To4())
		noteBlocked(question.Name.String(), reason)
	}
	b := dnsmessage.NewBuilder(nil, dnsmessage.Header{ID: h.ID, Response: true, RecursionDesired: h.RecursionDesired,
		RecursionAvailable: true})
	b.StartQuestions()
	b.Question(question)
	b.StartAnswers()
	rh := dnsmessage.ResourceHeader{Name: question.Name, Class: dnsmessage.ClassINET, TTL: 300}
	if a[0] != 0 {
		rh.TTL = 5 // so "Permitir este sitio" works at the next reload
	}
	switch question.Type {
	case dnsmessage.TypeA:
		b.AResource(rh, dnsmessage.AResource{A: a})
	case dnsmessage.TypeAAAA:
		b.AAAAResource(rh, dnsmessage.AAAAResource{})
	}
	out, _ := b.Finish()
	return out
}

// Protection stats for the NexS dashboard, written to %ProgramData%\NexS\stats.json every 2 s.
var stats struct {
	queries, instant, ads, phishing, webhooks atomic.Int64
	mu                                        sync.Mutex
	recent                                    []blockEvent
}

type blockEvent struct {
	Name   string `json:"name"`
	Reason string `json:"reason"`
	Time   int64  `json:"time"`
}

func countBlock(name, reason string) {
	if reason != "anuncios o rastreo" {
		stats.phishing.Add(1)
	} else {
		stats.ads.Add(1)
	}
	stats.mu.Lock()
	if n := len(stats.recent); n == 0 || stats.recent[n-1].Name != name {
		stats.recent = append(stats.recent, blockEvent{name, reason, time.Now().Unix()})
		if len(stats.recent) > 50 {
			stats.recent = stats.recent[len(stats.recent)-50:]
		}
	}
	stats.mu.Unlock()
}

// routes: the last sites NexS sent through the VPN by itself or by your list, for the panel.
type routeEvent struct {
	Name string `json:"name"`
	Why  string `json:"why"`
	At   int64  `json:"at"`
}

var (
	vpnConns, directConns atomic.Int64 // TCP connections by route since the service started
	cdnLocal              atomic.Int64 // libraries served from this PC instead of a public CDN
	routesMu              sync.Mutex
	routes                []routeEvent
)

func noteRoute(name, why string) {
	routesMu.Lock()
	defer routesMu.Unlock()
	for i, r := range routes {
		if r.Name == name { // already listed: just move it to the end
			routes = append(routes[:i], routes[i+1:]...)
			break
		}
	}
	routes = append(routes, routeEvent{name, why, time.Now().Unix()})
	if len(routes) > 30 {
		routes = routes[len(routes)-30:]
	}
}

const ipLoggerReason = "IP logger: quería tu IP"

type dnsInfo struct {
	Server string `json:"server"`
	Ms     int64  `json:"ms"`
}

// dnsRanking: the resolvers from fastest to slowest, as NexS uses them now.
func dnsRanking() []dnsInfo {
	out := []dnsInfo{}
	for _, r := range ranked() {
		dnsMu.Lock()
		ms := r.ewma.Milliseconds()
		dnsMu.Unlock()
		out = append(out, dnsInfo{r.addr, ms})
	}
	return out
}

func writeStats() {
	path := filepath.Join(os.Getenv("ProgramData"), "NexS", "stats.json")
	os.MkdirAll(filepath.Dir(path), 0o755)
	for range time.Tick(2 * time.Second) {
		collectUsage(2)
		month, apps := usageSnapshot()
		stats.mu.Lock()
		recent := append([]blockEvent{}, stats.recent...)
		stats.mu.Unlock()
		suspectMu.Lock()
		sus := append([]string{}, suspects...)
		suspectMu.Unlock()
		routesMu.Lock()
		vpnRoutes := append([]routeEvent{}, routes...)
		routesMu.Unlock()
		data, _ := json.Marshal(map[string]any{"realtime": realtimeActive(), "pacedDownBps": downlink.pacedBudget() * 8, "pacedUpBps": uplink.pacedBudget() * 8,
			"quicReady": wireless.Load() != nil, "quicFlows": airFlows.Load(), "quicSent": air.Sent.Load(), "quicReceived": air.Received.Load(), "quicDropped": air.Dropped.Load(), "quicStreamFrames": air.StreamFrames.Load(),
			"dnsReused": dnsReused.Load(), "caProtected": caProtected.Load(), "hybridTLS": hybridTLS.Load(), "classicalTLS": classicalTLS.Load(),
			"dnsGuard": dnsGuardActive.Load(), "dnsGuardError": dnsGuardError.Load(), "dnsShared": sharedCount.Load(), "dnsFallback": fallbackCount.Load(), "dnsPrefetched": prefetched.Load(), "queries": stats.queries.Load(), "instant": stats.instant.Load(),
			"ads": stats.ads.Load(), "phishing": stats.phishing.Load(), "webhooks": stats.webhooks.Load(), "recent": recent,
			"month": month, "apps": apps, "games": gamesNow(), "suspects": sus,
			"vpnRoutes": vpnRoutes, "dns": dnsRanking(), "cdnLocal": cdnLocal.Load(), "vpnConns": vpnConns.Load(), "directConns": directConns.Load(), "merge": mergeSnapshot()})
		os.WriteFile(path+".tmp", data, 0o644)
		os.Rename(path+".tmp", path)
	}
}

// noteBlocked tells NexS.exe (which shows the warning) the last dangerous site it stopped.
var (
	lastNoted string
	noteMu    sync.Mutex
)

func noteBlocked(name, reason string) {
	name = strings.TrimSuffix(name, ".")
	noteMu.Lock()
	defer noteMu.Unlock()
	if name == lastNoted {
		return
	}
	lastNoted = name
	dir := filepath.Join(os.Getenv("ProgramData"), "NexS")
	os.MkdirAll(dir, 0o755)
	os.WriteFile(filepath.Join(dir, "blocked.txt"), []byte(name+"\n"+reason+"\n"), 0o644)
}

// serveBlockPage answers plain HTTP to a blocked site with a page that says why, and lets the user
// go back or, knowingly, let the site through.
func serveBlockPage(c net.Conn) {
	defer c.Close()
	c.SetDeadline(time.Now().Add(5 * time.Second))
	req, err := http.ReadRequest(bufio.NewReader(c))
	if err != nil {
		return
	}
	host := req.Host
	if h, _, err := net.SplitHostPort(host); err == nil {
		host = h
	}
	host = strings.ToLower(host)
	lang := browserLanguage(req)
	if req.URL.Path == "/__nexs/allow" && req.Method == http.MethodPost {
		allow(host)
		reply(c, "200 OK", `<!doctype html><meta charset="utf-8"><meta http-equiv="refresh" content="6;url=/">`+
			`<body style="background:#000;color:#f2f7fa;font:18px system-ui;display:grid;place-items:center;height:90vh">`+
			`<p><b>`+html.EscapeString(host)+lang(`</b> queda permitido. Abriendo en unos segundos…</p>`))
		return
	}
	reason := blockReason(host)
	if reason == ipLoggerReason { // the logger gets nothing, and you get a song
		c.Write([]byte("HTTP/1.1 302 Found\r\nLocation: https://www.youtube.com/watch?v=dQw4w9WgXcQ\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"))
		return
	}
	if reason == "" {
		reason = "phishing o estafa"
	}
	reply(c, "403 Forbidden", strings.NewReplacer("{host}", html.EscapeString(host), "{reason}", html.EscapeString(lang(reason))).Replace(lang(blockPage)))
}

func reply(c net.Conn, status, page string) {
	fmt.Fprintf(c, "HTTP/1.1 %s\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: %d\r\nConnection: close\r\n\r\n%s", status, len(page), page)
}

const blockPage = `<!doctype html><html lang="es"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Bloqueado por NexS</title>
<style>
body{margin:0;min-height:100vh;display:grid;place-items:center;background:#000;color:#f2f7fa;font:17px/1.5 "Segoe UI",system-ui,sans-serif}
.card{overflow-wrap:anywhere;max-width:560px;margin:24px;padding:32px;border:1px solid #2a0d0d;border-radius:20px;background:linear-gradient(180deg,#140606,#0a0a0a)}
h1{margin:16px 0 8px;font-size:28px}.host{color:#ff6b6b;word-break:break-all}
.tag{display:inline-block;padding:4px 12px;border-radius:99px;background:#3a0f0f;color:#ff9b9b;font-size:14px;font-weight:600}
ul{color:#c4ccd2;padding-left:20px}button{font:inherit;border:0;border-radius:12px;padding:12px 20px;cursor:pointer}
.back{background:#00ff88;color:#000;font-weight:700}.allow{background:none;color:#9aa5ad;text-decoration:underline;padding:12px 4px}
footer{margin-top:20px;color:#5d676e;font-size:13px}
</style>
<div class="card">
<svg width="64" height="64" viewBox="0 0 64 64" aria-hidden="true"><circle cx="32" cy="32" r="28" fill="#ff3b3b"/>
<circle cx="22" cy="26" r="6" fill="#fff"/><circle cx="42" cy="26" r="6" fill="#fff"/><circle cx="22" cy="27" r="3"/><circle cx="42" cy="27" r="3"/>
<path d="M20 46q12-10 24 0" stroke="#000" stroke-width="3.5" fill="none" stroke-linecap="round"/></svg>
<h1>NexS bloqueó esta página</h1>
<p><span class="host">{host}</span></p>
<p><span class="tag">Motivo: {reason}</span></p>
<p>Está en una lista pública de sitios que se hacen pasar por bancos, tiendas o redes sociales para robar contraseñas, tarjetas o dinero.</p>
<ul><li>No escribas contraseñas ni datos de pago aquí.</li><li>Si te llegó por mensaje o correo, bórralo.</li></ul>
<p><button class="back" onclick="history.length>1?history.back():location.replace('about:blank')">Volver a un sitio seguro</button></p>
<form method="post" action="/__nexs/allow" onsubmit="return confirm('Solo si confías en este sitio. ¿Permitirlo de todas formas?')">
<button class="allow">Conozco este sitio, permitirlo</button></form>
<footer>Protección de NexS</footer>
</div>`

func resolve(q []byte) ([]byte, error) {
	if len(q) < 12 {
		return nil, errors.New("short query")
	}
	var parser dnsmessage.Parser
	h, err := parser.Start(q)
	if err != nil || h.Response {
		return nil, errors.New("invalid DNS request")
	}
	question, err := parser.Question()
	if err != nil {
		return nil, err
	}
	name := strings.TrimSuffix(strings.ToLower(question.Name.String()), ".")
	stats.queries.Add(1)
	if mobile.Enabled && mobile.PauseUpdates {
		if a := updateAnswer(h, question, name); a != nil {
			return a, nil
		}
	}
	if a := blockedAnswer(h, question, name); a != nil {
		return a, nil
	}
	if a := noIPv6(h, question); a != nil {
		return a, nil
	}
	// The wire question already includes type, class, case and EDNS options.
	// Only the transaction ID differs between otherwise identical requests.
	key := string(q[2:])
	now := time.Now()
	noteUse(key, name, q, now)
	dnsMu.Lock()
	hit, ok := cache.get(key)
	dnsMu.Unlock()
	if ok && now.Before(hit.expires) {
		stats.instant.Add(1)
		// Refresh popular records in the final tenth of their lifetime, never serve expired data.
		if hit.expires.Sub(now) <= hit.expires.Sub(hit.stored)/10 && hit.expires.Sub(hit.stored) >= 10*time.Second {
			dnsMu.Lock()
			start := !refreshing[key] && len(refreshing) < 16
			if start {
				refreshing[key] = true
			}
			dnsMu.Unlock()
			if start {
				fresh := append([]byte(nil), q...)
				go func() {
					defer func() { dnsMu.Lock(); delete(refreshing, key); dnsMu.Unlock() }()
					sharedLookup(fresh, func() ([]byte, error) { return fetch(fresh, key, name) })
				}()
			}
		}
		return hit.answer(q, now), nil
	}
	a, err := sharedLookup(q, func() ([]byte, error) { return fetch(q, key, name) })
	if err != nil {
		return dnsFailure(q)
	}
	return a, nil
}

var refreshing = map[string]bool{}

// fetch asks the resolvers (this site's fastest first, hedged) and caches the answer.
func fetch(q []byte, key, name string) ([]byte, error) {
	list := ranked()
	if len(list) == 0 {
		return nil, errors.New("no DNS servers")
	}
	site := siteKey(siteOf(name)) // only a fingerprint is kept, so the memory file is no browsing history
	dnsMu.Lock()
	if best, _ := siteBest.get(site); best != nil && best != list[0] && best.score() < list[0].score()+list[0].rttvar { // this site's own fastest resolver first
		for i, r := range list {
			if r == best {
				list[0], list[i] = list[i], list[0]
				break
			}
		}
	}
	dnsMu.Unlock()
	ctx, cancel := context.WithTimeout(context.Background(), 4500*time.Millisecond)
	defer cancel()
	msg, winner, err := raceResolvers(ctx, list, q, queryContext)
	if err != nil {
		return nil, err
	}
	store(key, msg)
	dnsMu.Lock()
	siteBest.put(site, winner)
	dnsMu.Unlock()
	return msg, nil
}

// Per-site DNS: each site (youtube.com, google.com, a game's domain…) remembers the resolver that
// answered it fastest, since resolvers differ per site (anycast, their own caches, CDN partners).
var siteBest = newRecentIndex[*resolver](4096)

// siteKey is the site's fingerprint: enough to recognise it again, not to read it back.
func siteKey(site string) string {
	sum := sha256.Sum256([]byte(site))
	return hex.EncodeToString(sum[:8])
}

// siteOf turns a cache key ("www.youtube.com./A/ClassINET") into its site ("youtube.com").
// last two labels; co.uk-style suffixes share one entry, which only costs a little speed.
func siteOf(key string) string {
	name := strings.TrimSuffix(strings.SplitN(key, "/", 2)[0], ".")
	labels := strings.Split(name, ".")
	if len(labels) > 2 {
		labels = labels[len(labels)-2:]
	}
	return strings.Join(labels, ".")
}

// queryTCP sends one DNS message over TCP (RFC 7766 framing) through the phone link.
func queryTCP(server string, q []byte) ([]byte, error) {
	ctx, cancel := context.WithTimeout(context.Background(), 4500*time.Millisecond)
	defer cancel()
	return queryContext(ctx, server, q)
}

// dnsProbe re-measures every resolver once a minute while the link is up.
func dnsProbe(up func() bool) {
	b := dnsmessage.NewBuilder(nil, dnsmessage.Header{ID: 0x4e58, RecursionDesired: true})
	b.StartQuestions()
	b.Question(dnsmessage.Question{Name: dnsmessage.MustNewName("www.google.com."), Type: dnsmessage.TypeA, Class: dnsmessage.ClassINET})
	probe, _ := b.Finish()
	for {
		if up() {
			if ip := publicAddress(); ip != nil {
				onNetwork(networkKey(ip)) // before measuring: the new network's memory is the starting point
			}
			for _, r := range resolvers {
				start := time.Now()
				_, err := queryTCP(r.addr, probe)
				record(r, time.Since(start), err == nil)
			}
		}
		time.Sleep(time.Minute)
	}
}

// noIPv6 answers AAAA with "no address": the link only carries IPv4, and an IPv6 address made every
// browser try it first and wait ~250 ms (Happy Eyeballs) before each new connection fell back to IPv4.
func noIPv6(h dnsmessage.Header, question dnsmessage.Question) []byte {
	if question.Type != dnsmessage.TypeAAAA {
		return nil
	}
	b := dnsmessage.NewBuilder(nil, dnsmessage.Header{ID: h.ID, Response: true, RecursionDesired: h.RecursionDesired, RecursionAvailable: true})
	b.StartQuestions()
	b.Question(question)
	out, _ := b.Finish()
	return out
}
