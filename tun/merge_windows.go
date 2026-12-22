package main

// When the PC has its own internet
// (Ethernet, or a Wi-Fi with a gateway that is not the phone), new automatic TCP connections are
// spread between it and the phone. A new flow goes to the path with the lowest (busy + 1) / speed,
// where speed comes from the bytes each path really moved: no speed tests. Ties go to the PC's
// own link, so a lone small request spares the phone's data and battery. Rules, VPN, games and UDP
// keep their route; only flows NexS was free to place move.

import (
	"math"
	"net"
	"os"
	"path/filepath"
	"strconv"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
)

type mergePath struct {
	name     string // "" for the phone
	ip       net.IP
	index    int
	busy     atomic.Int64
	speed    float64 // smoothed bytes per second, guarded by mergeMu
	live     map[*atomic.Int64]int64
	downAt   time.Time
	probing  atomic.Bool
	measured time.Time // last second it really moved data
}

var (
	mergeMu    sync.Mutex
	phonePath  = &mergePath{speed: 1, live: map[*atomic.Int64]int64{}}
	localPaths []*mergePath
	mergeOff   = filepath.Join(os.Getenv("ProgramData"), "NexS", "sumar-desactivado") // the app's switch
)

var phoneDownAt time.Time // guarded by mergeMu

func phoneDown() {
	mergeMu.Lock()
	phoneDownAt = time.Now()
	mergeMu.Unlock()
}

// pickPath chooses where a new automatic flow goes. It returns phonePath when there is no other link.
func pickPath() *mergePath {
	mergeMu.Lock()
	defer mergeMu.Unlock()
	best, score := phonePath, float64(phonePath.busy.Load()+1)/phonePath.speed
	if time.Since(phoneDownAt) < 5*time.Second {
		score = math.Inf(1) // the phone just refused: any working PC link wins
	}
	for _, p := range localPaths {
		if !p.downAt.IsZero() { // rescan probes it again; flows never wait on a dead link
			continue
		}
		if s := float64(p.busy.Load()+1) / p.speed; s <= score {
			best, score = p, s
		}
	}
	return best
}

func (p *mergePath) dial(host string, port uint16) (net.Conn, error) {
	c, err := p.rawDial(host, port)
	if err != nil && p.probing.CompareAndSwap(false, true) {
		go func() { // one site refusing is not the link failing: ask the internet before dropping it
			defer p.probing.Store(false)
			if !p.reaches() {
				mergeMu.Lock()
				p.downAt = time.Now() // the phone takes its flows until a probe succeeds
				mergeMu.Unlock()
			}
		}()
	}
	return c, err
}

func (p *mergePath) rawDial(host string, port uint16) (net.Conn, error) {
	index := p.index
	d := net.Dialer{
		Timeout:   3 * time.Second,
		LocalAddr: &net.TCPAddr{IP: p.ip},
		Control: func(_, _ string, raw syscall.RawConn) error {
			var err error
			raw.Control(func(fd uintptr) { // IP_UNICAST_IF: out of this adapter, never back into NexS
				err = syscall.SetsockoptInt(syscall.Handle(fd), syscall.IPPROTO_IP, 31, int(htonl(uint32(index))))
			})
			return err
		},
	}
	c, err := d.Dial("tcp4", net.JoinHostPort(host, strconv.Itoa(int(port))))
	if err != nil {
		return nil, err
	}
	c.(*net.TCPConn).SetNoDelay(true)
	return c, nil
}

// carry counts one flow on the path until done is called; moved is the flow's byte counter.
func (p *mergePath) carry(moved *atomic.Int64) (done func()) {
	p.busy.Add(1)
	mergeMu.Lock()
	p.live[moved] = 0
	mergeMu.Unlock()
	return func() {
		p.busy.Add(-1)
		mergeMu.Lock()
		delete(p.live, moved)
		mergeMu.Unlock()
	}
}

func htonl(v uint32) uint32 { return v>>24 | v>>8&0xff00 | v<<8&0xff0000 | v<<24 }

// mergeLoop measures each path every second and looks for the PC's own links every 3 s.
func mergeLoop() {
	tick := time.NewTicker(time.Second)
	for n := 0; ; n++ {
		<-tick.C
		if n%3 == 0 {
			rescan()
		}
		mergeMu.Lock()
		all := append([]*mergePath{phonePath}, localPaths...)
		top := 1.0
		for _, p := range all {
			var moved int64
			for c, last := range p.live {
				now := c.Load()
				moved += now - last
				p.live[c] = now
			}
			if len(p.live) > 0 && moved > 0 { // measured only while it carries traffic
				p.speed = 0.8*p.speed + 0.2*float64(moved)
				p.measured = time.Now()
			}
			top = max(top, p.speed)
		}
		for _, p := range all { // an idle link is worth half the best until it shows otherwise, never equal
			if len(p.live) == 0 && time.Since(p.measured) > time.Minute { // a slow phone stays slow for a while
				p.speed = max(p.speed, top/2)
			}
		}
		mergeMu.Unlock()
	}
}

// rescan keeps the links that are up, have an IPv4 address, are not NexS or the phone's Wi-Fi Direct
// network, and really reach the internet (a bound connect, so LAN-only and virtual adapters drop out).
func rescan() {
	if _, err := os.Stat(mergeOff); err == nil {
		mergeMu.Lock()
		localPaths = nil // switched off: everything back to the phone (open flows finish where they are)
		mergeMu.Unlock()
		return
	}
	ifaces, _ := net.Interfaces()
	var found []*mergePath
	for _, i := range ifaces {
		if i.Flags&net.FlagUp == 0 || i.Flags&net.FlagLoopback != 0 || i.Name == adapterName {
			continue
		}
		addrs, _ := i.Addrs()
		for _, a := range addrs {
			n, ok := a.(*net.IPNet)
			if !ok || n.IP.To4() == nil || !mergeCandidate(n.IP.To4()) {
				continue
			}
			found = append(found, &mergePath{name: i.Name, ip: n.IP.To4(), index: i.Index})
			break
		}
	}
	mergeMu.Lock()
	old := localPaths
	mergeMu.Unlock()
	var keep []*mergePath
	for _, f := range found {
		var p *mergePath
		for _, o := range old {
			if o.index == f.index && o.ip.Equal(f.ip) {
				p = o
			}
		}
		if p == nil {
			mergeMu.Lock()
			f.speed, f.live = max(1, phonePath.speed/2), map[*atomic.Int64]int64{} // unmeasured: half the phone
			mergeMu.Unlock()
			p = f
			if !p.reaches() {
				continue
			}
		} else {
			mergeMu.Lock()
			retry := !p.downAt.IsZero() && time.Since(p.downAt) > 10*time.Second
			mergeMu.Unlock()
			if retry {
				p.reaches()
			}
		}
		keep = append(keep, p)
	}
	mergeMu.Lock()
	localPaths = keep
	mergeMu.Unlock()
}

func mergeCandidate(ip net.IP) bool {
	private := func(cidr string) bool { _, n, _ := net.ParseCIDR(cidr); return n.Contains(ip) }
	return !private("192.168.49.0/24") && !private("169.254.0.0/16") && !private("198.18.0.0/15")
}

func (p *mergePath) reaches() bool {
	for _, host := range []string{"1.1.1.1", "8.8.8.8"} {
		if c, err := p.rawDial(host, 443); err == nil {
			c.Close()
			mergeMu.Lock()
			p.downAt = time.Time{}
			mergeMu.Unlock()
			return true
		}
	}
	return false
}

// mergeSnapshot is what NexS.exe shows: each link in use and its measured speed in Mb/s.
func mergeSnapshot() []map[string]any {
	mergeMu.Lock()
	defer mergeMu.Unlock()
	out := []map[string]any{{"name": "Móvil", "mbps": phonePath.speed * 8 / 1e6, "flows": phonePath.busy.Load()}}
	for _, p := range localPaths {
		if p.downAt.IsZero() {
			out = append(out, map[string]any{"name": p.name, "mbps": p.speed * 8 / 1e6, "flows": p.busy.Load()})
		}
	}
	return out
}
