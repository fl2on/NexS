package main

import (
	"bufio"
	"bytes"
	"context"
	"fmt"
	"html"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
)

// upstream reaches the real site through the phone, like everything else.
var upstream = &http.Transport{
	TLSClientConfig: upstreamTLS(),
	DialContext: func(ctx context.Context, _, address string) (net.Conn, error) {
		host, port, _ := net.SplitHostPort(address)
		ips, err := net.DefaultResolver.LookupIP(ctx, "ip4", host)
		if err != nil || len(ips) == 0 {
			return nil, fmt.Errorf("no address for %s", host)
		}
		p, _ := strconv.Atoi(port)
		return socksVia(1, ips[0].String(), uint16(p), 0)
	},
	MaxIdleConnsPerHost: 4,
	IdleConnTimeout:     60 * time.Second,
}

// ---- local libraries (cdn\map.tsv next to the exe, built by tools/cdn.py from Decentraleyes) ----

var (
	cdnOnce sync.Once
	cdnMap  map[string]string // "host/path" -> file under cdn\
)

func cdnFile(host, path string) string {
	cdnOnce.Do(func() {
		cdnMap = map[string]string{}
		exe, _ := os.Executable()
		f, err := os.Open(filepath.Join(filepath.Dir(exe), "cdn", "map.tsv"))
		if err != nil {
			return
		}
		defer f.Close()
		lines := bufio.NewScanner(f)
		for lines.Scan() {
			if url, file, ok := strings.Cut(lines.Text(), "\t"); ok {
				cdnMap[url] = filepath.Join(filepath.Dir(exe), "cdn", filepath.FromSlash(file))
			}
		}
	})
	return cdnMap[host+path]
}

// proxy answers one request for a CDN or a code host. false = the connection is done.
func proxy(c net.Conn, req *http.Request, host, what string) bool {
	if what == "cdn" && req.Method == http.MethodGet {
		if file := cdnFile(host, req.URL.Path); file != "" {
			if body, err := os.ReadFile(file); err == nil {
				ct := "application/javascript; charset=utf-8"
				if strings.HasSuffix(req.URL.Path, ".css") {
					ct = "text/css; charset=utf-8"
				}
				fmt.Fprintf(c, "HTTP/1.1 200 OK\r\nContent-Type: %s\r\nContent-Length: %d\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: public, max-age=31536000, immutable\r\nX-Served-By: NexS (local)\r\n\r\n", ct, len(body))
				c.Write(body)
				cdnLocal.Add(1)
				return true
			}
		}
	}
	req.RequestURI = ""
	req.URL.Scheme, req.URL.Host = "https", host
	if what == "code" {
		req.Header.Del("Accept-Encoding") // the code is read as text below
	}
	resp, err := upstream.RoundTrip(req)
	if err != nil {
		shortReply(c, 502, "", "")
		return false
	}
	defer resp.Body.Close()
	if what == "code" && resp.StatusCode == 200 && resp.ContentLength < 4<<20 {
		body, _ := io.ReadAll(io.LimitReader(resp.Body, 4<<20))
		if found := scanCode(body); len(found) > 0 {
			noteBlocked(host+req.URL.Path, "código sospechoso: "+found[0])
			shortReply(c, 200, "", codePage(req.URL.String(), found, browserLanguage(req)))
			return false
		}
		resp.Body = io.NopCloser(bytes.NewReader(body))
		resp.ContentLength = int64(len(body))
		resp.Header.Del("Content-Length")
	}
	if resp.Write(c) != nil {
		return false
	}
	return !resp.Close
}

// ---- code that steals or downloads things ----

var codeSigns = []struct {
	re   *regexp.Regexp
	what string
}{
	{regexp.MustCompile(`(?i)discord(?:app)?\.com/api/webhooks/\d+/[\w-]+`), "manda datos a un webhook de Discord"},
	{regexp.MustCompile(`(?i)api\.telegram\.org/bot\d+:[\w-]+`), "manda datos a un bot de Telegram"},
	{regexp.MustCompile(`(?i)(?:iex|invoke-expression)\s*\(?\s*\(?\s*(?:new-object\s+net\.webclient\)?\.downloadstring|iwr|invoke-webrequest|irm|invoke-restmethod)`), "descarga y ejecuta código de internet"},
	{regexp.MustCompile(`(?i)powershell(?:\.exe)?\s+[^\n]{0,80}-e(?:nc|ncodedcommand)?\s+[A-Za-z0-9+/=]{40,}`), "PowerShell con un comando escondido en base64"},
	{regexp.MustCompile(`(?i)add-mppreference\s+-exclusion`), "desactiva Windows Defender para una carpeta"},
	{regexp.MustCompile(`(?i)vssadmin\s+delete\s+shadows|wbadmin\s+delete\s+catalog`), "borra las copias de seguridad (ransomware)"},
	{regexp.MustCompile(`(?i)(?:exec|eval)\s*\(\s*(?:base64\.b64decode|zlib\.decompress|marshal\.loads|bytes\.fromhex)`), "ejecuta código escondido (Python)"},
	{regexp.MustCompile(`(?i)eval\s*\(\s*(?:atob|unescape|String\.fromCharCode)`), "ejecuta código escondido (JavaScript)"},
	{regexp.MustCompile(`(?i)Local Storage[\\/]+leveldb`), "lee los datos de sesión de Discord o del navegador (tokens)"},
	{regexp.MustCompile(`(?i)User Data[\\/]+Default[\\/]+(?:Login Data|Cookies|Network[\\/]+Cookies)|logins\.json|key4\.db`), "lee contraseñas o cookies del navegador"},
	{regexp.MustCompile(`(?i)wallet\.dat|[\\/]Exodus[\\/]|[\\/]atomic[\\/]+Local Storage`), "busca billeteras de criptomonedas"},
	{regexp.MustCompile(`(?i)certutil(?:\.exe)?\s+-urlcache|bitsadmin\s+/transfer|mshta(?:\.exe)?\s+https?:|regsvr32\s+/s\s+/n\s+/u\s+/i:http`), "descarga con herramientas de Windows (técnica de malware)"},
}

func scanCode(body []byte) []string {
	var found []string
	for _, s := range codeSigns {
		if s.re.Match(body) {
			found = append(found, s.what)
		}
	}
	return found
}

func codePage(link string, found []string, lang pageText) string {
	e := html.EscapeString
	var items strings.Builder
	for _, f := range found {
		items.WriteString("<li>" + e(lang(f)) + "</li>")
	}
	sep := "?"
	if strings.Contains(link, "?") {
		sep = "&"
	}
	return lang(`<!doctype html><html lang="es"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>NexS · código sospechoso</title>
<style>:root{color-scheme:dark}body{margin:0;min-height:100vh;display:grid;place-items:center;background:#161616;color:#f3f3f3;font:15px/1.55 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif}
.card{box-sizing:border-box;overflow-wrap:anywhere;width:min(600px,92vw);background:#232323;border:1px solid #3a2a28;border-radius:18px;padding:30px 32px;box-shadow:0 24px 60px #0008;animation:in .4s cubic-bezier(.2,.8,.2,1)}
@keyframes in{from{opacity:0;transform:translateY(12px)}}@media (prefers-reduced-motion:reduce){.card{animation:none}}
.chip{display:inline-block;font-size:12px;padding:4px 11px;border-radius:99px;background:#ff635226;color:#ff6352;margin-bottom:14px}h1{font-size:23px;margin:0 0 8px;font-weight:600}
li{margin:6px 0}.url{background:#1a1a1a;border:1px solid #2f2f2f;border-radius:10px;padding:10px 12px;font:12.5px Consolas,monospace;color:#bbb;overflow-wrap:anywhere}
.row{display:flex;gap:10px;flex-wrap:wrap;margin-top:22px}a{padding:11px 20px;border-radius:10px;text-decoration:none;font-weight:600}.btn{background:#ff6352;color:#111}.ghost{background:#303030;color:#eee}a:focus-visible{outline:2px solid #fff;outline-offset:3px}</style></head>
<body><main class="card"><span class="chip">NexS · código sospechoso</span><h1>Este código hace cosas raras</h1><p>NexS lo leyó antes de mostrártelo, sin ejecutarlo, y encontró que:</p><ul>`) + items.String() + lang(`</ul>
<div class="url">`) + e(link) + lang(`</div><p style="color:#aaa;font-size:13px">No lo copies ni lo ejecutes si no sabes exactamente qué hace.</p>
<div class="row"><a class="btn" href="javascript:history.back()" autofocus>Volver atrás</a><a class="ghost" href="`) + e(link+sep+"nexs=ver") + lang(`">Ver el código igualmente</a></div></main></body></html>`)
}
