package main

import (
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"
)

// Very suspicious names (cheap-trick TLDs, brand names on someone else's domain, lure words) are
// listed in stats.json for NexS.exe, which asks VirusTotal about them in the background when you set
// a key. Nothing waits: the answer to the app goes out at once; if VirusTotal later says the site is
// dangerous, the next visit shows the block page (with «continuar de todos modos»).
// The bar is high on purpose: normal browsing never reaches VirusTotal, so no quota is wasted.

var (
	suspectMu sync.Mutex
	suspects  []string
	seen      = newRecentIndex[bool](4096)
	vtMu      sync.Mutex
	vtList    = map[string]bool{}
	vtStamp   time.Time
)

var cheapTLD = map[string]bool{"zip": true, "mov": true, "top": true, "xyz": true, "click": true, "tk": true, "ml": true,
	"ga": true, "cf": true, "gq": true, "work": true, "rest": true, "cam": true, "icu": true, "sbs": true, "cfd": true,
	"lol": true, "buzz": true, "kim": true, "country": true, "monster": true, "quest": true, "bond": true}

var lures = []string{"login", "verify", "secure", "account", "gift", "free", "airdrop", "wallet", "update", "bonus", "claim", "nitro", "recovery", "support"}

// suspicionScore: 3 or more is «ultra suspicious».
func suspicionScore(name string) int {
	labels := strings.Split(name, ".")
	if len(labels) < 2 {
		return 0
	}
	registered, tld := labels[len(labels)-2], labels[len(labels)-1]
	score := 0
	if cheapTLD[tld] {
		score += 2
	}
	sub := strings.Join(labels[:len(labels)-2], ".")
	for brand := range famous {
		if len(brand) > 4 && (strings.Contains(registered, brand+"-") || strings.Contains(registered, "-"+brand) || strings.Contains(sub, brand)) {
			score += 2 // steamcommunity-login.ru, discord-gift.xyz, paypal.com.verify.top
			break
		}
	}
	for _, word := range lures {
		if strings.Contains(registered, word) {
			score++
			break
		}
	}
	if strings.Count(registered, "-") >= 2 {
		score++
	}
	if strings.Contains(name, "xn--") || len(registered) > 30 {
		score++
	}
	return score
}

func noteSuspect(name string) {
	if localName(name) || suspicionScore(name) < 3 {
		return
	}
	suspectMu.Lock()
	defer suspectMu.Unlock()
	if _, ok := seen.get(name); ok {
		return
	}
	seen.put(name, true)
	suspects = append(suspects, name)
	if len(suspects) > 30 {
		suspects = suspects[1:]
	}
}

func vtFile() string {
	return filepath.Join(os.Getenv("ProgramData"), "NexS", "virustotal-bloqueados.txt")
}

// loadVT rereads NexS.exe's list of sites VirusTotal judged dangerous, only when it changed.
func loadVT() {
	info, err := os.Stat(vtFile())
	vtMu.Lock()
	defer vtMu.Unlock()
	if err != nil {
		vtList = map[string]bool{}
		return
	}
	if info.ModTime().Equal(vtStamp) {
		return
	}
	vtStamp = info.ModTime()
	data, _ := os.ReadFile(vtFile())
	list := map[string]bool{}
	for _, line := range strings.Fields(string(data)) {
		list[strings.ToLower(line)] = true
	}
	vtList = list
}

func vtBad(name string) bool {
	vtMu.Lock()
	defer vtMu.Unlock()
	return vtList[name]
}
