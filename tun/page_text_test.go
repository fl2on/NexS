package main

import (
	"net/http/httptest"
	"strings"
	"testing"
)

func TestBrowserLanguage(t *testing.T) {
	for _, test := range []struct{ header, lang, back string }{
		{"en-US,en;q=0.9", "en", "Go back"},
		{"en", "en", "Go back"},
		{"es-PA,en;q=0.7", "es", "Volver atrás"},
		{"", "es", "Volver atrás"},
	} {
		req := httptest.NewRequest("GET", "https://example.org", nil)
		req.Header.Set("Accept-Language", test.header)
		lang := browserLanguage(req)
		page := codePage("https://example.org/salto", []string{"ejecuta código escondido (Python)"}, lang)
		for _, v := range []string{test.back, "https://example.org/salto", "lang=\"" + test.lang + "\""} {
			if !strings.Contains(page, v) {
				t.Errorf("%s missing %q", test.header, v)
			}
		}
		link := shortPage("example.org", "https://example.org/salto", "https://example.org/salto", 2, lang)
		if !strings.Contains(link, "https://example.org/salto") || strings.Contains(link, "%!") {
			t.Errorf("broken destination or format for %s", test.header)
		}
	}
}
