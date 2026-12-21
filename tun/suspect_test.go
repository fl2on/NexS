package main

import "testing"

func TestSuspicion(t *testing.T) {
	for name, want := range map[string]bool{
		"www.google.com": false, "discord.com": false, "cdn.discordapp.com": false, "store.steampowered.com": false,
		"login.microsoftonline.com": false, "updates.example.top": false,
		"steamcommunity-gift.xyz": true, "discord-nitro-free.ru": true, "paypal-account-verify.com": true,
	} {
		if got := suspicionScore(name) >= 3; got != want {
			t.Errorf("%s: score %d", name, suspicionScore(name))
		}
	}
}

func TestCategory(t *testing.T) {
	for app, want := range map[string]string{"Code": "otros", "SearchHost": "otros", "VALORANT-Win64-Shipping": "juego", "cs2": "juego",
		"obs64": "streaming", "ms-teams": "voz", "Discord": "voz", "chrome": "web", "steam": "descargas", "Palworld-Win64-Shipping": "juego",
		"ChromeSetup": "descargas", "javaw": "otros", "claude": "ia", "ollama": "ia", "EOSOverlayRenderer-Win64-Shipping": "otros"} {
		if got, _ := category(app); got != want {
			t.Errorf("%s: %s, want %s", app, got, want)
		}
	}
}

func TestScam(t *testing.T) {
	for name, bad := range map[string]bool{
		"dlscord.com": true, "discord-nitro-gift.xyz": true, "steamcommunlty.com": true, "free-nitro.ru": true,
		"epicgames-giveaway.com": true, "discord.com": false, "cdn.discordapp.com": false, "steamcommunity.com": false,
		"google.com": false, "store.epicgames.com": false, "discordbotlist.com": false, "microsoft.com": false,
	} {
		if got := scam(name) != ""; got != bad {
			t.Errorf("%s: scam=%v want %v (%s)", name, got, bad, scam(name))
		}
	}
	if !isIPLogger("grabify.link") || !isIPLogger("x.iplogger.org") || isIPLogger("google.com") {
		t.Error("ip loggers")
	}
}

func TestLocal(t *testing.T) {
	for _, n := range []string{"localhost", "router.asus.com.local", "printer.lan", "192.168.1.1", "fritz.box.home.arpa", "router"} {
		if !localName(n) || blockReason(n) != "" {
			t.Errorf("%s should be local and never blocked", n)
		}
	}
	if localName("google.com") {
		t.Error("google.com is not local")
	}
}

func TestLoggerBlocked(t *testing.T) {
	if blockReason("grabify.link") != ipLoggerReason {
		t.Fatal("IP loggers must never resolve")
	}
}
