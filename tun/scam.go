package main

import (
	"net"
	"strings"
	"sync"
	"time"
)

// Classic traps: fake «free Nitro», Steam or Epic gifts on look-alike domains (dlscord, steamcommunlty,
// discord-gift.xyz…), and IP loggers (grabify and friends) that only want your IP.

var scamBrands = map[string][]string{ // brand → its real registered domains
	"discord":        {"discord.com", "discord.gg", "discordapp.com", "discord.media", "discordapp.net", "discord.new", "discord.gift", "discordstatus.com"},
	"steamcommunity": {"steamcommunity.com"},
	"steampowered":   {"steampowered.com"},
	"epicgames":      {"epicgames.com", "epicgames.dev", "unrealengine.com"},
	"roblox":         {"roblox.com", "rbxcdn.com"},
	"paypal":         {"paypal.com", "paypalobjects.com"},
}

var scamWords = []string{"nitro", "gift", "free", "giveaway", "airdrop", "claim", "promo", "skins", "trade", "verify", "login"}

// IP loggers: opening one of these hands your IP to whoever sent the link. They go through the VPN.
var ipLoggers = []string{"grabify.link", "iplogger.org", "iplogger.com", "iplogger.ru", "iplogger.co", "iplogger.info", "2no.co", "yip.su",
	"blasze.com", "ps3cfw.com", "bmwforum.co", "leancoding.co", "quickmessage.io", "spottyfly.com", "stopify.co", "lovebird.guru",
	"trulove.guru", "dateing.club", "otherhalf.life", "shrekis.life", "datasig.io", "datauth.io", "headshot.monster", "gaming-at-my.best",
	"progaming.monster", "yourmy.monster", "screenshare.host", "imageshare.best", "screenshot.best", "gamingfun.me", "catsnthing.com",
	"mypic.icu", "catsnthings.fun", "curiouscat.club", "joinmy.site", "fortnitechat.site", "fortnight.space", "freegiftcards.co",
	"iplis.ru", "ezstat.ru", "02ip.ru", "ipgrabber.ru", "ipgraber.ru", "iplogger.cn", "lnkiy.in", "iplog.co", "blasze.tk"}

var loggerNames = func() map[string]bool {
	names := make(map[string]bool, len(ipLoggers))
	for _, host := range ipLoggers {
		names[host] = true
	}
	return names
}()

func isIPLogger(name string) bool {
	name = strings.TrimSuffix(strings.ToLower(name), ".")
	for {
		if loggerNames[name] {
			return true
		}
		dot := strings.IndexByte(name, '.')
		if dot < 0 {
			return false
		}
		name = name[dot+1:]
	}
}

// Levenshtein distance needs only the previous row and one diagonal.
// All configured brands fit on the stack.
func distance(a, b string) int {
	if d := len(a) - len(b); d > 2 || d < -2 {
		return 3
	}
	var scratch [32]int
	row := scratch[:]
	if len(b) >= len(row) {
		row = make([]int, len(b)+1)
	}
	for j := 0; j <= len(b); j++ {
		row[j] = j
	}
	for i := 1; i <= len(a); i++ {
		diag := row[0]
		row[0] = i
		for j := 1; j <= len(b); j++ {
			cost := 1
			if a[i-1] == b[j-1] {
				cost = 0
			}
			diag, row[j] = row[j], min(row[j]+1, row[j-1]+1, diag+cost)
		}
	}
	return row[len(b)]
}

var normalizeBrand = strings.NewReplacer("-", "", "0", "o", "1", "l", "3", "e", "5", "s", "rn", "m", "vv", "w")

// scam says why a name is a gift/login trap, or "".
func scam(name string) string {
	name = strings.TrimSuffix(strings.ToLower(name), ".")
	end := strings.LastIndexByte(name, '.')
	if end < 0 {
		return ""
	}
	start := strings.LastIndexByte(name[:end], '.') + 1
	reg, label := name[start:], name[start:end]
	plain := normalizeBrand.Replace(label)
	for brand, real := range scamBrands {
		for _, r := range real {
			if reg == r {
				return ""
			}
		}
		if plain != brand && distance(plain, brand) <= max(1, len(brand)/7) {
			return "imita a " + brand + " con una letra cambiada (estafa)"
		}
		if strings.Contains(label, brand) {
			for _, w := range scamWords {
				if strings.Contains(label, w) {
					return "falso regalo o inicio de sesión de " + brand + " (estafa)"
				}
			}
		}
	}
	if strings.Contains(label, "nitro") && (strings.Contains(label, "free") || strings.Contains(label, "gift") || strings.Contains(label, "dis")) {
		return "falso regalo de Discord Nitro (estafa)"
	}
	return ""
}

// loggerIPs: addresses an IP logger's name resolved to (filled by noteVPNSite); through the VPN when it is up.
var loggerIPs sync.Map

func isLoggerAddr(ip string) bool {
	until, ok := loggerIPs.Load(ip)
	return ok && time.Now().Before(until.(time.Time))
}

// localName: names that only exist at home or on this PC (router.local, printer.lan, localhost, a
// single word). Nothing about them is judged: no lists, no VirusTotal, no suspicion.
func localName(name string) bool {
	name = strings.TrimSuffix(strings.ToLower(name), ".")
	if !strings.Contains(name, ".") || net.ParseIP(name) != nil {
		return true
	}
	for _, suffix := range []string{".local", ".lan", ".home", ".home.arpa", ".internal", ".localhost", ".localdomain", ".corp", ".intranet", ".router", ".gateway"} {
		if strings.HasSuffix(name, suffix) {
			return true
		}
	}
	return false
}
