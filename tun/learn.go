package main

import (
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"golang.org/x/net/dns/dnsmessage"
)

// Per-network memory. What NexS learns on a network (each DNS server's speed and
// steadiness, the fastest server per site, the line's best rates) is kept under that
// network's name, so coming back to it starts tuned instead of relearning for a minute.
//
// It only seeds the estimates: every live measurement still updates them with the usual
// smoothing, so a network that changed overrides its memory within a few answers.
// Nothing is blocked or prioritized from memory alone, so it cannot cause false positives.
//
// The network's name is the /16 of the public address the internet sees (asked to
// Google's resolver): a carrier, a home ISP and a café differ; one carrier's
// changing CGNAT addresses usually stay in one /16.
// /16 key; a carrier that hops /16s just relearns, as before.

type netMemory struct {
	Seen     time.Time
	DNS      map[string][2]time.Duration // server -> SRTT, RTTVAR
	Sites    map[string]string           // site -> its fastest server
	Down, Up int64                       // best rates seen, bytes/s
}

const (
	memoryNetworks = 16
	memorySites    = 1024
	memoryMaxAge   = 30 * 24 * time.Hour
)

var (
	learnMu    sync.Mutex
	currentNet string
	memoryFile = func() string { return filepath.Join(os.Getenv("ProgramData"), "NexS", "aprendido.json") }
)

// networkKey turns the public address into the network's name ("" if it is not public).
func networkKey(ip net.IP) string {
	v4 := ip.To4()
	if v4 == nil || v4.IsPrivate() || v4.IsLoopback() || v4.IsUnspecified() {
		return ""
	}
	return net.IPv4(v4[0], v4[1], 0, 0).String() + "/16"
}

func loadMemory() map[string]*netMemory {
	all := map[string]*netMemory{}
	if b, err := os.ReadFile(memoryFile()); err == nil {
		json.Unmarshal(b, &all) // a damaged file just means starting fresh
	}
	dropped := false
	for _, m := range all {
		for site := range m.Sites {
			if !fingerprint(site) { // a plain site name from an older version: never kept
				delete(m.Sites, site)
				dropped = true
			}
		}
	}
	if dropped {
		saveMemory(all)
	}
	return all
}

func fingerprint(site string) bool {
	return len(site) == 16 && strings.Trim(site, "0123456789abcdef") == ""
}

func saveMemory(all map[string]*netMemory) {
	for len(all) > memoryNetworks { // forget the network not seen for longest
		oldest := ""
		for k, m := range all {
			if oldest == "" || m.Seen.Before(all[oldest].Seen) {
				oldest = k
			}
		}
		delete(all, oldest)
	}
	b, err := json.Marshal(all)
	if err != nil {
		return
	}
	path := memoryFile()
	os.MkdirAll(filepath.Dir(path), 0o755)
	if os.WriteFile(path+".tmp", b, 0o644) == nil {
		os.Rename(path+".tmp", path) // atomic: a crash never leaves half a file
	}
}

// snapshot copies what was learned on the current network.
func snapshot() *netMemory {
	m := &netMemory{Seen: time.Now(), DNS: map[string][2]time.Duration{}, Sites: map[string]string{},
		Down: downlink.best.Load(), Up: uplink.best.Load()}
	dnsMu.Lock()
	defer dnsMu.Unlock()
	for _, r := range resolvers {
		if r.ewma > 0 {
			m.DNS[r.addr] = [2]time.Duration{r.ewma, r.rttvar}
		}
	}
	for e := siteBest.order.Front(); e != nil && len(m.Sites) < memorySites; e = e.Next() {
		item := e.Value.(*recentEntry[*resolver])
		m.Sites[item.key] = item.value.addr
	}
	return m
}

// restore seeds the estimates from a network's memory. Unknown servers and stale
// memories are ignored. Rates only raise the floor: a live higher rate wins.
func restore(m *netMemory) {
	if m == nil || time.Since(m.Seen) > memoryMaxAge {
		return
	}
	dnsMu.Lock()
	byAddr := map[string]*resolver{}
	for _, r := range resolvers {
		byAddr[r.addr] = r
		if v, ok := m.DNS[r.addr]; ok && v[0] > 0 && v[0] < 5*time.Second && v[1] >= 0 {
			r.ewma, r.rttvar = v[0], v[1]
		}
	}
	siteBest = newRecentIndex[*resolver](4096)
	for site, addr := range m.Sites {
		if r := byAddr[addr]; r != nil {
			siteBest.put(site, r)
		}
	}
	dnsMu.Unlock()
	for d, v := range map[*direction]int64{&downlink: m.Down, &uplink: m.Up} {
		if v > 0 && v > d.best.Load() {
			d.best.Store(v)
		}
	}
}

// onNetwork is called with the network's name about once a minute. On a change it
// files what was learned under the old network and loads the new one's memory.
func onNetwork(key string) {
	if key == "" {
		return
	}
	learnMu.Lock()
	defer learnMu.Unlock()
	all := loadMemory()
	if key != currentNet {
		if currentNet != "" {
			all[currentNet] = snapshot()
		}
		restore(all[key])
		currentNet = key
	}
	all[key] = snapshot()
	saveMemory(all)
}

var whoamiQuery = func() []byte {
	b := dnsmessage.NewBuilder(nil, dnsmessage.Header{ID: 0x4e59, RecursionDesired: true})
	b.StartQuestions()
	b.Question(dnsmessage.Question{Name: dnsmessage.MustNewName("o-o.myaddr.l.google.com."), Type: dnsmessage.TypeTXT, Class: dnsmessage.ClassINET})
	q, _ := b.Finish()
	return q
}()

// publicAddress asks Google's resolver which client subnet it sees: the phone's network.
// Its answer has two TXT records; the bare address is Google's own, so only the
// "edns0-client-subnet a.b.c.0/24" one counts.
func publicAddress() net.IP {
	a, err := queryTCP("8.8.8.8", whoamiQuery)
	if err != nil {
		return nil
	}
	return clientSubnet(a)
}

func clientSubnet(a []byte) net.IP {
	var p dnsmessage.Parser
	if _, err := p.Start(a); err != nil || p.SkipAllQuestions() != nil {
		return nil
	}
	for {
		h, err := p.AnswerHeader()
		if err != nil {
			return nil
		}
		if h.Type != dnsmessage.TypeTXT {
			p.SkipAnswer()
			continue
		}
		txt, err := p.TXTResource()
		if err != nil {
			return nil
		}
		for _, s := range txt.TXT {
			if rest, ok := strings.CutPrefix(s, "edns0-client-subnet "); ok {
				if ip, _, err := net.ParseCIDR(rest); err == nil {
					return ip
				}
			}
		}
	}
}
