package main

import (
	"bufio"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"strings"
	"testing"
	"time"
)

// Serve synthetic shortener responses behind a loopback SOCKS stub. No requests leave the PC.
func TestShortLinkResponses(t *testing.T) {
	l, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	old := socksPort
	socksPort = l.Addr().(*net.TCPAddr).Port
	defer func() { socksPort = old; l.Close() }()
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			func() {
				defer c.Close()
				c.SetDeadline(time.Now().Add(3 * time.Second))
				if _, err := io.ReadFull(c, make([]byte, 13)); err != nil {
					return
				}
				if _, err := c.Write([]byte{5, 0, 5, 0, 0, 1, 127, 0, 0, 1, 0, 80}); err != nil {
					return
				}
				req, err := http.ReadRequest(bufio.NewReader(c))
				if err != nil {
					return
				}
				defer req.Body.Close()
				body := ""
				switch req.URL.Path {
				case "/redirect":
					fmt.Fprint(c, "HTTP/1.1 302 Found\r\nLocation: https://example.org/test?utm_source=x&keep=1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
					return
				case "/meta":
					body = `<meta http-equiv="refresh" content="0;url=https://example.org/test?keep=1">`
				case "/js":
					body = `window.location.href = "https://example.org/test?keep=1"`
				case "/plain":
					body = "No redirection"
				}
				fmt.Fprintf(c, "HTTP/1.1 200 OK\r\nContent-Length: %d\r\nConnection: close\r\n\r\n%s", len(body), body)
			}()
		}
	}()
	for _, path := range []string{"redirect", "meta", "js", "plain"} {
		t.Run(path, func(t *testing.T) {
			dst, hops := follow("http://127.0.0.1/" + path)
			if path == "plain" {
				if dst != "" || hops != 0 {
					t.Fatal(dst, hops)
				}
				return
			}
			if dst != "https://example.org/test?keep=1" || hops != 1 {
				t.Fatal(dst, hops)
			}
		})
	}
}

func TestShortLinkVerdict(t *testing.T) {
	t.Setenv("ProgramData", t.TempDir())
	old, stamp := vtList, vtStamp
	defer func() { vtList, vtStamp = old, stamp }()
	if err := os.Mkdir(os.Getenv("ProgramData")+"/NexS", 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(vtFile(), []byte("flagged.example.org\n"), 0600); err != nil {
		t.Fatal(err)
	}
	loadVT()
	for _, tc := range []struct {
		host   string
		danger bool
	}{
		{"flagged.example.org", true}, {"example.org", false}, {"grabify.link", true}, {"discord-nitro-gift.xyz", true},
	} {
		page := shortPage("bit.ly", "https://bit.ly/fixture", "https://"+tc.host+"/", 1, spanishPage)
		auto := strings.Contains(page, "location.replace(")
		if auto == tc.danger {
			t.Errorf("%s unexpected automatic navigation=%v", tc.host, auto)
		}
		if tc.host == "flagged.example.org" && !strings.Contains(page, "VirusTotal") {
			t.Error("missing VT explanation")
		}
	}
	if err := os.Remove(vtFile()); err != nil {
		t.Fatal(err)
	}
	loadVT()
	if vtBad("flagged.example.org") {
		t.Error("stale verdict")
	}
}
