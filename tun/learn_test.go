package main

import (
	"fmt"
	"net"
	"os"
	"testing"
	"time"

	"golang.org/x/net/dns/dnsmessage"
)

func TestNetworkKey(t *testing.T) {
	for in, want := range map[string]string{
		"181.65.12.9": "181.65.0.0/16", "181.65.200.1": "181.65.0.0/16", "8.8.8.8": "8.8.0.0/16",
		"192.168.1.5": "", "10.0.0.1": "", "127.0.0.1": "", "0.0.0.0": "", "2800:200::1": "",
	} {
		if got := networkKey(net.ParseIP(in)); got != want {
			t.Fatal(in, got)
		}
	}
}

// Carrier and home Wi-Fi learn different things; switching back restores each one,
// and live measurements still move the restored values.
func TestNetworkMemory(t *testing.T) {
	t.Setenv("ProgramData", t.TempDir())
	savedRes, savedSites, savedNet := resolvers, siteBest, currentNet
	savedDown := downlink.best.Load()
	defer func() {
		resolvers, siteBest, currentNet = savedRes, savedSites, savedNet
		downlink.best.Store(savedDown)
	}()
	a, b := &resolver{addr: "1.1.1.1"}, &resolver{addr: "8.8.8.8"}
	resolvers, siteBest, currentNet = []*resolver{a, b}, newRecentIndex[*resolver](4096), ""

	onNetwork("181.65.0.0/16") // carrier: Google is fast, YouTube best on Google
	a.ewma, a.rttvar, b.ewma, b.rttvar = 200*time.Millisecond, 50*time.Millisecond, 60*time.Millisecond, 5*time.Millisecond
	siteBest.put(siteKey("youtube.com"), b)
	downlink.best.Store(300 << 10)

	onNetwork("190.43.0.0/16") // home: nothing known yet, keeps going from what it has
	a.ewma, a.rttvar, b.ewma, b.rttvar = 9*time.Millisecond, time.Millisecond, 40*time.Millisecond, 9*time.Millisecond
	siteBest.put(siteKey("youtube.com"), a)
	downlink.best.Store(0)

	onNetwork("181.65.0.0/16") // back on the carrier
	if b.ewma != 60*time.Millisecond || a.ewma != 200*time.Millisecond || ranked()[0] != b {
		t.Fatal("carrier not restored", a.ewma, b.ewma)
	}
	if r, _ := siteBest.get(siteKey("youtube.com")); r != b {
		t.Fatal("site memory")
	}
	if downlink.best.Load() != 300<<10 {
		t.Fatal("rate", downlink.best.Load())
	}
	for range 30 { // the carrier got better: live answers win within a few dozen
		record(a, 30*time.Millisecond, true)
	}
	if ranked()[0] != a {
		t.Fatal("memory overrode live measurements")
	}

	onNetwork("190.43.0.0/16")
	if a.ewma != 9*time.Millisecond || b.ewma != 40*time.Millisecond {
		t.Fatal("home not restored", a.ewma, b.ewma)
	}
	if r, _ := siteBest.get(siteKey("youtube.com")); r != a {
		t.Fatal("home site memory")
	}
}

func TestNetworkMemoryLimits(t *testing.T) {
	t.Setenv("ProgramData", t.TempDir())
	savedRes, savedSites, savedNet := resolvers, siteBest, currentNet
	defer func() { resolvers, siteBest, currentNet = savedRes, savedSites, savedNet }()
	r := &resolver{addr: "1.1.1.1", ewma: 70 * time.Millisecond}
	resolvers, siteBest, currentNet = []*resolver{r}, newRecentIndex[*resolver](4096), ""

	os.MkdirAll(memoryFile()[:len(memoryFile())-len("aprendido.json")], 0o755)
	os.WriteFile(memoryFile(), []byte("{broken"), 0o644)
	onNetwork("1.2.0.0/16") // a damaged file is just a fresh start
	if r.ewma != 70*time.Millisecond {
		t.Fatal("damaged file changed estimates")
	}

	all := loadMemory()
	all["9.9.0.0/16"] = &netMemory{Seen: time.Now().Add(-40 * 24 * time.Hour), DNS: map[string][2]time.Duration{"1.1.1.1": {time.Second, 0}}}
	all["7.7.0.0/16"] = &netMemory{Seen: time.Now(), DNS: map[string][2]time.Duration{"1.1.1.1": {-5, 0}, "6.6.6.6": {time.Millisecond, 0}},
		Sites: map[string]string{"x.com": "6.6.6.6"}}
	saveMemory(all)
	onNetwork("9.9.0.0/16") // too old to trust
	if r.ewma != 70*time.Millisecond {
		t.Fatal("stale memory used", r.ewma)
	}
	onNetwork("7.7.0.0/16") // nonsense values and unknown servers are ignored
	if r.ewma <= 0 {
		t.Fatal("invalid memory used", r.ewma)
	}
	if _, ok := siteBest.get(siteKey("x.com")); ok {
		t.Fatal("unknown server restored")
	}
	onNetwork("") // no public address: nothing changes
	if currentNet != "7.7.0.0/16" {
		t.Fatal(currentNet)
	}

	for i := range 40 {
		onNetwork(fmt.Sprintf("100.%d.0.0/16", i))
	}
	if n := len(loadMemory()); n != memoryNetworks {
		t.Fatal("kept", n)
	}
	if _, ok := loadMemory()["100.39.0.0/16"]; !ok {
		t.Fatal("dropped the newest")
	}
}

func TestClientSubnet(t *testing.T) {
	b := dnsmessage.NewBuilder(nil, dnsmessage.Header{ID: 1, Response: true})
	b.StartQuestions()
	b.Question(dnsmessage.Question{Name: dnsmessage.MustNewName("o-o.myaddr.l.google.com."), Type: dnsmessage.TypeTXT, Class: dnsmessage.ClassINET})
	b.StartAnswers()
	h := dnsmessage.ResourceHeader{Name: dnsmessage.MustNewName("o-o.myaddr.l.google.com."), Class: dnsmessage.ClassINET, TTL: 60}
	b.TXTResource(h, dnsmessage.TXTResource{TXT: []string{"172.253.7.25"}}) // Google itself: must be ignored
	b.TXTResource(h, dnsmessage.TXTResource{TXT: []string{"edns0-client-subnet 138.84.47.0/24"}})
	a, _ := b.Finish()
	if ip := clientSubnet(a); networkKey(ip) != "138.84.0.0/16" {
		t.Fatal(ip)
	}
	if clientSubnet(a[:20]) != nil || clientSubnet(nil) != nil {
		t.Fatal("malformed")
	}
}
