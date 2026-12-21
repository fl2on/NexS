package main

import (
	"strings"
	"unicode"

	"golang.org/x/net/idna"
)

// Homograph domains: names written with look-alike letters from other alphabets (pаypal.com with a
// Cyrillic «а») to pass for a real site. Only xn-- (internationalized) names are examined, so normal
// lookups cost one strings.Contains. Two rules:
//   - a label that mixes Latin with Cyrillic or Greek letters is never legitimate;
//   - a name whose letters, read as Latin, spell a well-known site is an impersonation.

var confusable = map[rune]rune{
	'а': 'a', 'е': 'e', 'о': 'o', 'р': 'p', 'с': 'c', 'х': 'x', 'у': 'y', 'і': 'i', 'ј': 'j', 'ѕ': 's',
	'ԁ': 'd', 'ɡ': 'g', 'һ': 'h', 'ӏ': 'l', 'ո': 'n', 'ս': 'u', 'ԝ': 'w', 'ѵ': 'v', 'к': 'k', 'м': 'm',
	'т': 't', 'в': 'b', 'н': 'h', 'α': 'a', 'ο': 'o', 'ρ': 'p', 'ν': 'v', 'τ': 't', 'κ': 'k', 'ι': 'i',
	'υ': 'u', 'χ': 'x', 'ε': 'e', 'á': 'a', 'à': 'a', 'â': 'a', 'ä': 'a', 'ã': 'a', 'å': 'a', 'é': 'e',
	'è': 'e', 'ê': 'e', 'ë': 'e', 'í': 'i', 'ì': 'i', 'î': 'i', 'ï': 'i', 'ó': 'o', 'ò': 'o', 'ô': 'o',
	'ö': 'o', 'õ': 'o', 'ú': 'u', 'ù': 'u', 'û': 'u', 'ü': 'u', 'ç': 'c', 'ı': 'i', 'ł': 'l', 'ø': 'o',
}

// Sites attackers copy most. ponytail: a short list; extend when a new target shows up.
var famous = map[string]bool{
	"google": true, "gmail": true, "youtube": true, "microsoft": true, "outlook": true, "office": true,
	"live": true, "apple": true, "icloud": true, "paypal": true, "amazon": true, "facebook": true,
	"instagram": true, "whatsapp": true, "discord": true, "steam": true, "steamcommunity": true,
	"epicgames": true, "roblox": true, "netflix": true, "spotify": true, "binance": true, "coinbase": true,
	"github": true, "twitter": true, "x": true, "tiktok": true, "telegram": true, "linkedin": true,
	"mercadolibre": true, "bancogeneral": true, "banistmo": true, "bac": true, "chase": true, "wellsfargo": true,
	"bankofamerica": true, "santander": true, "bbva": true, "riotgames": true, "valorant": true, "blizzard": true,
}

func homograph(name string) bool {
	if !strings.Contains(name, "xn--") {
		return false
	}
	unicodeName, err := idna.ToUnicode(name)
	if err != nil {
		return true // a broken punycode name is not something a real site uses
	}
	labels := strings.Split(strings.TrimSuffix(unicodeName, "."), ".")
	for _, label := range labels {
		var latin, other bool
		for _, r := range label {
			switch {
			case unicode.Is(unicode.Cyrillic, r), unicode.Is(unicode.Greek, r), unicode.Is(unicode.Armenian, r):
				other = true
			case r < 128 && unicode.IsLetter(r):
				latin = true
			}
		}
		if latin && other {
			return true
		}
	}
	if len(labels) >= 2 {
		var skeleton strings.Builder
		for _, r := range labels[len(labels)-2] { // the registered name: «paypal» in www.paypal.com
			if c, ok := confusable[r]; ok {
				r = c
			}
			if r != '-' {
				skeleton.WriteRune(r)
			}
		}
		if famous[skeleton.String()] && labels[len(labels)-2] != skeleton.String() {
			return true
		}
	}
	return false
}
