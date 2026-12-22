package main

import (
	"testing"

	"golang.org/x/net/idna"
)

func TestHomograph(t *testing.T) {
	for name, want := range map[string]bool{
		"www.google.com":    false,
		"pаypal.com":        true,  // Cyrillic а mixed with Latin
		"аррӏе.com":         true,  // all Cyrillic, reads «apple»
		"disсord.gift":      true,  // Cyrillic с
		"españa.com":        false, // a real Spanish name
		"münchen.de":        false,
		"gооgle.com":        true, // Cyrillic о о
		"ροblox.com":        true, // Greek ρ ο + Latin
		"stеamcommunity.ru": true,
	} {
		ascii, err := idna.ToASCII(name)
		if err != nil {
			t.Fatal(name, err)
		}
		if got := homograph(ascii); got != want {
			t.Errorf("%s (%s): got %v, want %v", name, ascii, got, want)
		}
	}
}
