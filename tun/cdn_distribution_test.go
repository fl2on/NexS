package main

import (
	"bufio"
	"bytes"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// Run the compiled test from the distribution directory to check actual files.
func TestCDNDistribution(t *testing.T) {
	if os.Getenv("NEXS_TEST_CDN") != "1" {
		t.Skip("requires built CDN map")
	}
	exe, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	dir := filepath.Join(filepath.Dir(exe), "cdn")
	raw, err := os.ReadFile(filepath.Join(dir, "map.tsv"))
	if err != nil {
		t.Fatal(err)
	}
	count := 0
	for _, line := range strings.Split(strings.TrimSpace(string(raw)), "\n") {
		endpoint, name, ok := strings.Cut(strings.TrimSpace(line), "\t")
		if !ok || !filepath.IsLocal(name) {
			t.Fatal(line)
		}
		req, err := http.NewRequest("GET", "https://"+endpoint, nil)
		if err != nil {
			t.Fatal(err)
		}
		if kind(req.Host) != "cdn" || cdnFile(req.Host, req.URL.Path) == "" {
			t.Fatal(endpoint)
		}
		expected, err := os.ReadFile(filepath.Join(dir, name))
		if err != nil || len(expected) == 0 {
			t.Fatal(name, err)
		}
		c, s := net.Pipe()
		go func() { defer s.Close(); proxy(s, req, req.Host, "cdn") }()
		r, err := http.ReadResponse(bufio.NewReader(c), req)
		if err != nil {
			t.Fatal(err)
		}
		body, err := io.ReadAll(r.Body)
		r.Body.Close()
		c.Close()
		if err != nil || r.StatusCode != 200 || r.Header.Get("X-Served-By") != "NexS (local)" || !bytes.Equal(body, expected) {
			t.Fatal(endpoint)
		}
		count++
	}
	t.Logf("local responses: %d", count)
}
