package main

import (
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"golang.org/x/net/dns/dnsmessage"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

// Data per app and live game ping. Nothing here sits in the packet path: a flow only gets a
// pointer to its byte counter registered, the owner is looked up in a goroutine after the flow
// starts, and all the adding up happens in the 2 s stats tick.

type flow struct {
	moved   *atomic.Int64
	pcLink  atomic.Bool // routed on the PC's own link: the phone's pacing leaves it alone
	counted int64
	app     atomic.Pointer[string]
	done    atomic.Bool
	udp     bool
	game    atomic.Bool
	vpn     bool
	port    uint16
	dst     string
	packets atomic.Int64 // UDP only: game detection by packet rate
	prio    atomic.Int32 // prioAuto, prioHigh or prioLow, from the app's level
	upPct   atomic.Int32 // per-app speed limits in % of the link (0 = none)
	downPct atomic.Int32
	stop    func() // cuts the flow when its app gets blocked
}

// ---- per-app rules, set in NexS's «Datos y juegos» page (apps.json, written by the app) ----

const (
	prioAuto = iota
	prioHigh // never paced, even when it moves a lot
	prioLow  // paced from the first byte whenever a game or call is active
)

// Per-app rule: level 1 (first) to 6 (last), 0 = NexS's default for the app's category.
type appRule struct {
	Level int    `json:"level,omitempty"`
	Up    int    `json:"up,omitempty"`    // upload limit, % of the link (1-99; 0 = none)
	Down  int    `json:"down,omitempty"`  // download limit
	Red   string `json:"red,omitempty"`   // "wifi" / "datos" / "vpn"
	Block bool   `json:"block,omitempty"` // no internet through NexS
}

// Categories and their default levels: games and calls first, big downloads last.
// Categories by real process name (lowercase, without .exe), exact match: substrings misfire
// («cod» is inside «vscode», «arc» inside «searchhost»). Unreal Engine games all end in
// -win64-shipping, and BattlEye/EAC builds in _be/_eac, so those count as games too.
var categories = map[string][]string{
	"juego": {"valorant-win64-shipping", "valorant", "cs2", "csgo", "r5apex", "r5apex_dx12", "fortniteclient-win64-shipping",
		"overwatch", "cod", "league of legends", "rocketleague", "dota2", "tslgame", "rainbowsix", "rainbowsix_be", "destiny2",
		"eldenring", "minecraft.windows", "minecraft java", "robloxplayerbeta", "robloxplayer", "gta5", "gta5_enhanced", "fc25", "fc24", "fc26", "deadlock",
		"discovery", "bf2042", "bf6", "battlefield6", "genshinimpact", "zenlesszonezero", "starrail", "helldivers2",
		"escapefromtarkov", "eft", "huntgame", "sotgame", "aces", "fivem", "lostark", "newworld", "pathofexile",
		"pathofexilesteam", "pathofexile_x64steam", "wow", "diablo iv", "hearthstone", "sc2_x64", "tf_win64", "left4dead2",
		"brawlhalla", "warframe.x64", "rustclient", "dayz_x64", "arma3_x64", "osu!", "dota", "teamfighttactics", "xdefiant",
		"splitgate", "thefinals", "marvel-win64-shipping", "palworld-win64-shipping", "naraka", "warthunder", "ffxiv_dx11",
		"gw2-64", "eso64", "starcitizen", "mcc-win64-shipping", "haloinfinite", "forzahorizon5", "rocketleague_be"},
	"voz": {"discord", "discordptb", "discordcanary", "ms-teams", "teams", "zoom", "cpthost", "skype", "slack", "whatsapp",
		"telegram", "signal", "webexhost", "ciscocollabhost", "atmgr", "webex", "ringcentral", "g2mcomm", "element", "mumble",
		"teamspeak", "ts3client_win64", "ventrilo"},
	"streaming": {"obs64", "obs32", "streamlabs obs", "streamlabs", "twitchstudio", "xsplit.core", "prismlivestudio", "meld",
		"vmix64", "restream", "nvidia broadcast"},
	// Helpers that look like games by name but aren't: overlays, crash reporters, launchers' web views.
	"otros": {"eosoverlayrenderer-win64-shipping", "unrealcefsubprocess", "crashreportclient", "easyanticheat", "beservice",
		"vgc", "overlay", "gameoverlayui", "nvidia overlay"},
	"ia": {"claude", "chatgpt", "copilot", "copilotapp", "microsoft.copilot", "perplexity", "ollama", "ollama app", "lm studio",
		"lmstudio", "jan", "gpt4all", "msty", "anythingllm", "cursor", "windsurf", "kiro", "antigravity", "gemini", "codex", "koboldcpp"},
	"web": {"brave", "chrome", "msedge", "firefox", "opera", "vivaldi", "arc", "zen", "librewolf",
		"waterfox", "thorium", "steamwebhelper"},
	"descargas": {"backgrounddownload", "officeclicktorun", "steam", "epicgameslauncher", "epicwebhelper", "onedrive", "dropbox", "googledrivefs", "qbittorrent", "utorrent",
		"bittorrent", "battle.net", "eadesktop", "origin", "upc", "ubisoftconnect", "galaxyclient", "riotclientservices",
		"msiexec", "wuauclt", "mousocoreworker", "tiworker", "trustedinstaller", "idman", "fdm", "jdownloader2"},
}

var levels = map[string]int{"juego": 1, "voz": 2, "streaming": 2, "ia": 3, "web": 3, "otros": 4, "descargas": 6}

var byName = func() map[string]string {
	m := map[string]string{}
	for cat, names := range categories {
		for _, n := range names {
			m[n] = cat
		}
	}
	return m
}()

func category(app string) (string, int) {
	lower := strings.TrimSuffix(strings.ToLower(app), ".exe")
	cat, ok := byName[lower]
	switch {
	case ok:
	case strings.HasSuffix(lower, "-win64-shipping"), strings.HasSuffix(lower, "_be"), strings.HasSuffix(lower, "_eac"):
		cat = "juego"
	case strings.Contains(lower, "setup"), strings.Contains(lower, "installer"), strings.HasSuffix(lower, "update"), strings.HasSuffix(lower, "updater"):
		cat = "descargas"
	default:
		cat = "otros"
	}
	return cat, levels[cat]
}

func levelFor(app string) int {
	if l := ruleFor(app).Level; l >= 1 && l <= 6 {
		return l
	}
	_, l := category(app)
	return l
}

// Levels 1-2 are never paced; 3-4 are paced only when they turn into big transfers during a game
// or call; 5-6 yield from the first byte whenever a game or call is active.
func prioOf(level int) int32 {
	switch {
	case level <= 2:
		return prioHigh
	case level >= 5:
		return prioLow
	}
	return prioAuto
}

func (f *flow) apply(app string, r appRule) {
	cat, level := category(app)
	if r.Level >= 1 && r.Level <= 6 {
		level = r.Level
	}
	f.game.Store(cat == "juego")
	f.prio.Store(prioOf(level))
	f.upPct.Store(int32(r.Up))
	f.downPct.Store(int32(r.Down))
}

func (r appRule) network() byte {
	switch r.Red {
	case "vpn":
		return netVPN
	case "wifi":
		return 1
	case "datos":
		return 2
	}
	return 0
}

const (
	netVPN     = 3 // the phone's WireGuard tunnel (Proton or any provider); fails closed
	netVPNIfUp = 4 // the tunnel if it is up, otherwise the best network
)

var (
	rules   atomic.Pointer[map[string]appRule]
	rulesAt time.Time

	// Sites that go through the VPN (vpn-sitios.txt, one per line; a name covers its subdomains).
	// The DNS answers for them mark their addresses, and connections to those addresses use the VPN.
	vpnSites   atomic.Pointer[[]string]
	vpnSitesAt time.Time
	vpnIPs     sync.Map // ip string -> expiry time.Time
)

func loadVPNSites() {
	path := filepath.Join(os.Getenv("ProgramData"), "NexS", "vpn-sitios.txt")
	info, err := os.Stat(path)
	if err != nil {
		vpnSites.Store(nil)
		return
	}
	if info.ModTime().Equal(vpnSitesAt) {
		return
	}
	vpnSitesAt = info.ModTime()
	data, _ := os.ReadFile(path)
	var list []string
	for _, line := range strings.FieldsFunc(strings.ToLower(string(data)), func(r rune) bool { return r == '\n' || r == '\r' || r == ',' || r == ' ' }) {
		line = strings.TrimSuffix(strings.TrimPrefix(strings.TrimPrefix(strings.TrimPrefix(line, "https://"), "http://"), "*."), "/")
		if line != "" {
			list = append(list, line)
		}
	}
	vpnSites.Store(&list)
}

func isVPNSite(name string) bool {
	list := vpnSites.Load()
	if list == nil {
		return false
	}
	name = strings.TrimSuffix(strings.ToLower(name), ".")
	for _, site := range *list {
		if name == site || strings.HasSuffix(name, "."+site) {
			return true
		}
	}
	return false
}

// noteVPNSite marks the IPv4 answers of a VPN site's (or an IP logger's) lookup.
func noteVPNSite(answer []byte) {
	var p dnsmessage.Parser
	h, err := p.Start(answer)
	if err != nil || h.RCode != dnsmessage.RCodeSuccess {
		return
	}
	q, err := p.Question()
	if err != nil {
		return
	}
	name := strings.TrimSuffix(q.Name.String(), ".")
	marks, why := &vpnIPs, "elegido por ti"
	if k := kind(name); k == "short" || k == "code" || k == "cdn" {
		marks = &shortIPs // answered by NexS in the browser (see shortlink.go)
	} else if !isVPNSite(name) {
		// Automatic: IP loggers and odd-looking sites (cheap domains, brand look-alikes, lure words)
		// go through the VPN when it is up, so they never see your real IP.
		switch {
		case localName(name):
			return
		case isIPLogger(name):
			why = "registra tu IP"
		case suspicionScore(name) >= 2:
			why = "sitio sospechoso"
		default:
			return
		}
		marks = &loggerIPs
	}
	if marks != &shortIPs {
		noteRoute(name, why)
	}
	p.SkipAllQuestions()
	for {
		rh, err := p.AnswerHeader()
		if err != nil {
			return
		}
		if rh.Type != dnsmessage.TypeA {
			p.SkipAnswer()
			continue
		}
		a, err := p.AResource()
		if err != nil {
			return
		}
		ttl := time.Duration(max(rh.TTL, 300)) * time.Second
		marks.Store(net.IP(a.A[:]).String(), time.Now().Add(ttl+time.Hour))
	}
}

func isVPNAddr(ip string) bool {
	until, ok := vpnIPs.Load(ip)
	return ok && time.Now().Before(until.(time.Time))
}

func haveRules() bool { m := rules.Load(); return m != nil && len(*m) > 0 }

func ruleFor(app string) appRule {
	if m := rules.Load(); m != nil {
		return (*m)[strings.ToLower(app)]
	}
	return appRule{}
}

// loadRules rereads apps.json when it changes (checked in the 2 s stats tick).
func loadRules() {
	path := filepath.Join(os.Getenv("ProgramData"), "NexS", "apps.json")
	info, err := os.Stat(path)
	if err != nil {
		rules.Store(nil)
		return
	}
	if info.ModTime().Equal(rulesAt) {
		return
	}
	rulesAt = info.ModTime()
	saved := map[string]appRule{}
	if data, err := os.ReadFile(path); err == nil && json.Unmarshal(data, &saved) == nil {
		m := map[string]appRule{}
		for name, r := range saved {
			m[strings.ToLower(name)] = r
		}
		rules.Store(&m)
	}
}

var (
	flows       sync.Map // *flow -> struct{}
	getUDPTable = windows.NewLazySystemDLL("iphlpapi.dll").NewProc("GetExtendedUdpTable")
	exeNames    sync.Map // pid -> exe name (pids are reused rarely enough for a cache that resets monthly)
	exePaths    sync.Map // exe name -> full path, so the app can show its icon

	usageMu    sync.Mutex
	usageMonth string
	usageTotal int64
	usageApps  = map[string]int64{}

	pingMu sync.Mutex
	pings  = map[string]*gamePing{} // server ip -> last ping
)

type gamePing struct {
	App      string `json:"app"`
	Server   string `json:"server"`
	Ms       int    `json:"ms"` // phone -> server; 0 = the server doesn't answer pings
	seen     time.Time
	pending  bool
	History  []int `json:"history"`
	samples  [60]int
	next     int
	Base     int `json:"baseMs"`
	P95      int `json:"p95Ms"`
	elevated bool
	Jitter   int  `json:"jitter"`
	Missed   int  `json:"missed"`
	VPN      bool `json:"vpn"`
}

// Games known by name get ping right away; any other UDP flow above ~20 packets/s counts too.
func track(isUDP bool, appPort uint16, dst string, moved *atomic.Int64, known string, port uint16, vpn bool, stop func()) *flow {
	f := &flow{port: port, vpn: vpn, moved: moved, udp: isUDP, dst: dst, stop: stop}
	flows.Store(f, struct{}{})
	if known != "" {
		f.app.Store(&known)
		f.apply(known, ruleFor(known))
		return f
	}
	queueOwner(f, appPort)
	return f
}

func exeName(pid uint32) string {
	if name, ok := exeNames.Load(pid); ok {
		return name.(string)
	}
	name := "Sistema"
	if path := imagePath(pid); path != "" {
		name = strings.TrimSuffix(filepath.Base(path), filepath.Ext(path))
		if (strings.EqualFold(name, "javaw") || strings.EqualFold(name, "java")) && strings.Contains(strings.ToLower(path), "minecraft") {
			name = "Minecraft Java"
		}
		exePaths.Store(name, path)
	}
	exeNames.Store(pid, name)
	return name
}

func gameName(name string, port uint16) string {
	if port == 25565 && (strings.EqualFold(name, "javaw") || strings.EqualFold(name, "java")) {
		return "Minecraft Java"
	}
	return name
}

func isGame(f *flow, name string, rate float64) bool {
	if !f.udp {
		return name == "Minecraft Java" && f.port != 443 && f.port != 80
	}
	if cat, _ := category(name); cat == "juego" {
		return true
	}
	lower := strings.ToLower(name)
	// Unknown app: a game only if it streams UDP to a public server. Local/carrier addresses
	// (Phone Link, casting, 10.x/192.168.x/100.64.x) and known non-games are never games.
	if ip := net.ParseIP(f.dst); ip == nil || ip.IsPrivate() || ip.IsLoopback() || ip.IsLinkLocalUnicast() || (ip[12] == 100 && ip[13]&0xC0 == 64) {
		return false
	}
	for _, not := range []string{"discord", "chrome", "msedge", "brave", "firefox", "crossdevice", "phonelink", "yourphone", "svchost", "teams", "zoom", "spotify", "sistema", "otros"} {
		if strings.Contains(lower, not) {
			return false
		}
	}
	return rate > 20
}

// collectUsage runs in the stats tick: adds each flow's new bytes to its app and the month, and
// keeps one ping probe going per game server.
func collectUsage(seconds float64) {
	loadRules()
	loadVT()
	usbPolicy()
	applyTweaks()
	loadVPNSites()
	month := time.Now().Format("2006-01")
	usageMu.Lock()
	defer usageMu.Unlock()
	if usageMonth != month {
		loadUsage(month)
	}
	flows.Range(func(key, _ any) bool {
		f := key.(*flow)
		now := f.moved.Load()
		delta := now - f.counted
		f.counted = now
		name := "Otros"
		if p := f.app.Load(); p != nil {
			name = *p
		}
		if !f.pcLink.Load() { // the PC's own Ethernet or Wi-Fi is not the phone's data: it doesn't count toward the limit
			usageTotal += delta
			usageApps[name] += delta
		}
		rule := ruleFor(name)
		f.apply(name, rule) // a changed level or limit applies to open flows too
		if f.done.Load() {
			flows.Delete(f)
		} else if rule.Block {
			f.stop()
		} else if isGame(f, name, float64(f.packets.Swap(0))/seconds) && delta > 0 {
			probe(name, f.dst, f.vpn || rule.network() == netVPN, rule.network() == 0)
		}
		return true
	})
}

// A missing echo is not evidence of a lost game datagram. Keep gaps visible.
func (p *gamePing) sample(ms int) bool {
	p.Ms = ms
	// Mirrored circular buffer: one contiguous chronological view after wrap.
	const window = 30
	p.samples[p.next], p.samples[p.next+window] = ms, ms
	p.next = (p.next + 1) % window
	n := min(window, len(p.History)+1)
	start := p.next + window - n
	p.History = p.samples[start : start+n]
	var valid [window]int
	count, sum, pairs := 0, 0, 0
	for i, v := range p.History {
		if v <= 0 {
			continue
		}
		valid[count] = v
		count++
		if i > 0 && p.History[i-1] > 0 {
			diff := v - p.History[i-1]
			sum += max(diff, -diff)
			pairs++
		}
	}
	p.Missed = n - count
	p.Jitter = sum / max(1, pairs)
	p.Base, p.P95 = 0, 0
	if count > 0 {
		slices.Sort(valid[:count])
		p.Base = valid[count/5]
		p.P95 = valid[(95*count-1)/100]
	}
	// Ignore isolated moderate spikes and unanswered probes. A severe spike
	// may trigger immediately once we have a useful baseline.
	extra := ms - p.Base
	high := count >= 3 && extra >= max(12, p.Base/4)
	congested := high && (p.elevated || extra >= max(35, p.Base/2))
	p.elevated = high
	return congested
}
// probe pings a game server from the phone, about every 1.5 s. With the app on the automatic
// route it pings both ways, by the phone's network and through its VPN, so the game route can
// pick the faster one for the next connection; the ping shown is the path the game uses now.
func probe(app, server string, vpn, auto bool) {
	key := app + "|" + server
	pingMu.Lock()
	p := pings[key]
	if p == nil || p.VPN != vpn {
		p = &gamePing{App: app, Server: server, VPN: vpn}
		pings[key] = p
	}
	if time.Since(p.seen) < 1500*time.Millisecond {
		pingMu.Unlock()
		return
	}
	p.seen = time.Now()
	if (vpn && !auto) || p.pending {
		pingMu.Unlock()
		return
	}
	p.pending = true
	pingMu.Unlock()
	go func() {
		ms := phonePing(server, 0)
		if auto {
			now := time.Now()
			notePath(server, ms, false, now)
			tunnel := phonePing(server, netVPN)
			notePath(server, tunnel, true, now)
			if vpn {
				ms = tunnel
			}
		}
		pingMu.Lock()
		defer pingMu.Unlock()
		p.pending = false
		if pings[key] == p && p.sample(ms) && realtimeActive() {
			now := tickNanos()
			downlink.signal(now)
			uplink.signal(now)
		}
	}()
}

const pingCommand = 0x84 // see UsbProxy PING on Android

// phonePing asks the phone to ping the server on its own network: the ICMP packet never crosses
// the PC link, so the game's packets don't wait for it.
func phonePing(server string, network byte) int {
	c, ms, err := socksRequest(pingCommand, server, 0, network)
	if err != nil {
		return 0
	}
	c.Close()
	return int(ms)
}

func gamesNow() []gamePing {
	pingMu.Lock()
	defer pingMu.Unlock()
	var list []gamePing
	for server, p := range pings {
		if time.Since(p.seen) > 10*time.Second {
			delete(pings, server)
			continue
		}
		snap := *p
		snap.History = append([]int(nil), p.History...)
		list = append(list, snap)
	}
	return list
}

func usagePath() string { return filepath.Join(os.Getenv("ProgramData"), "NexS", "usage.json") }

func loadUsage(month string) {
	usageMonth, usageTotal, usageApps = month, 0, map[string]int64{}
	var saved struct {
		Month string           `json:"month"`
		Total int64            `json:"total"`
		Apps  map[string]int64 `json:"apps"`
	}
	if data, err := os.ReadFile(usagePath()); err == nil && json.Unmarshal(data, &saved) == nil && saved.Month == month {
		usageTotal, usageApps = saved.Total, saved.Apps
		if usageApps == nil {
			usageApps = map[string]int64{}
		}
	}
	exeNames.Range(func(k, _ any) bool { exeNames.Delete(k); return true })
}

// usageSnapshot returns the month and the top apps, and saves them so a restart keeps the count.
func usageSnapshot() (int64, []map[string]any) {
	usageMu.Lock()
	defer usageMu.Unlock()
	data, _ := json.Marshal(map[string]any{"month": usageMonth, "total": usageTotal, "apps": usageApps})
	os.WriteFile(usagePath()+".tmp", data, 0o644)
	os.Rename(usagePath()+".tmp", usagePath())
	var top []map[string]any
	for name, bytes := range usageApps {
		if bytes > 0 {
			cat, _ := category(name)
			path, _ := exePaths.Load(name)
			top = append(top, map[string]any{"app": name, "bytes": bytes, "cat": cat, "level": levelFor(name), "path": path})
		}
	}
	for i := 1; i < len(top); i++ { // insertion sort, a few dozen apps at most
		for j := i; j > 0 && top[j]["bytes"].(int64) > top[j-1]["bytes"].(int64); j-- {
			top[j], top[j-1] = top[j-1], top[j]
		}
	}
	if len(top) > 14 {
		shown := top[:14]
		for _, app := range top[14:] {
			if app["cat"] == "juego" {
				shown = append(shown, app)
			}
		}
		top = shown
	}
	return usageTotal, top
}

// usbPolicy applies Windows' own "Removable disks: deny execute" policy while NexS's app asks for
// it (the file usb-bloqueo exists): programs on USB memories can't run, files still open normally.
// Checked every 2 s; the registry is only written when the choice changes.
var usbBlocked = -1

const usbPolicyKey = `SOFTWARE\Policies\Microsoft\Windows\RemovableStorageDevices\{53f5630d-b6bf-11d0-94f2-00a0c91efb8b}`

func usbPolicy() {
	_, err := os.Stat(filepath.Join(os.Getenv("ProgramData"), "NexS", "usb-bloqueo"))
	want := 0
	if err == nil {
		want = 1
	}
	if want == usbBlocked {
		return
	}
	usbBlocked = want
	k, _, err := registry.CreateKey(registry.LOCAL_MACHINE, usbPolicyKey, registry.SET_VALUE)
	if err != nil {
		return
	}
	defer k.Close()
	if want == 1 {
		k.SetDWordValue("Deny_Execute", 1)
	} else {
		k.DeleteValue("Deny_Execute")
	}
}
