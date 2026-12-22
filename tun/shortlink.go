package main

// Link shorteners opened in the browser. With the NexS CA trusted by the user (the app installs it
// in the user's own store after a Windows prompt), a visit to bit.ly & co. is answered here: NexS
// follows the jumps itself and shows where the link really goes, then takes you there after a few
// seconds, or lets you continue through the shortener.
//
// The CA is name-constrained to the shortener domains: Windows and the browsers reject anything it
// would sign for any other site, so it is useless for banks, Discord or Google even if stolen. Its
// key never leaves %ProgramData%\NexS\ca, readable only by SYSTEM and administrators.

import (
	"bufio"
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"

	"errors"
	"fmt"
	"html"
	"io"
	"math/big"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"

	"golang.org/x/sys/windows"
)

var shorteners = []string{"bit.ly", "tinyurl.com", "t.co", "goo.gl", "is.gd", "cutt.ly", "shorturl.at", "rb.gy", "ow.ly", "linkvertise.com",
	"link-target.net", "lootlabs.gg", "work.ink", "ouo.io", "adf.ly", "shrinkme.io", "bit.do", "rebrand.ly", "t.ly", "s.id", "tiny.cc", "v.gd"}

// The other sites the CA may speak for (and nothing else, by its name constraints):
// raw code on GitHub (no logins there), IP loggers, and the public CDNs whose libraries NexS keeps locally.
var (
	codeHosts = []string{"raw.githubusercontent.com", "gist.githubusercontent.com"}
	cdnHosts  = []string{"ajax.googleapis.com", "cdnjs.cloudflare.com", "cdn.jsdelivr.net", "code.jquery.com", "ajax.aspnetcdn.com"}
)

const rickroll = "https://www.youtube.com/watch?v=dQw4w9WgXcQ"

func caDomains() []string {
	return append(append(append(append([]string(nil), shorteners...), ipLoggers...), codeHosts...), cdnHosts...)
}

// kind says what NexS does with a name: "short", "logger", "code", "cdn" or "" (nothing).
func kind(host string) string {
	host = strings.TrimSuffix(strings.ToLower(host), ".")
	switch {
	case host == "":
		return ""
	case isShortener(host):
		return "short"
	case isIPLogger(host):
		return "logger"
	case slices.Contains(codeHosts, host):
		return "code"
	case slices.Contains(cdnHosts, host):
		return "cdn"
	}
	return ""
}

func isShortener(host string) bool {
	host = strings.TrimSuffix(strings.ToLower(host), ".")
	for _, s := range shorteners {
		if host == s || strings.HasSuffix(host, "."+s) {
			return true
		}
	}
	return false
}

var (
	shortIPs   sync.Map // IPv4 a shortener's name resolved to -> expiry
	shortPass  sync.Map // host -> time: "continue through the shortener" was picked, relay it untouched
	shortOnAt  time.Time
	shortOnVal bool
	shortOnMu  sync.Mutex
)

// shortOn: the app writes this file once the user trusted the CA (and removes it when turned off).
// Without it nothing is intercepted, so an untrusted certificate can never show up.
func shortOn() bool {
	shortOnMu.Lock()
	defer shortOnMu.Unlock()
	if time.Since(shortOnAt) > 2*time.Second {
		_, err := os.Stat(filepath.Join(os.Getenv("ProgramData"), "NexS", "acortadores"))
		shortOnVal, shortOnAt = err == nil, time.Now()
	}
	return shortOnVal
}

func isShortAddr(ip string) bool {
	until, ok := shortIPs.Load(ip)
	return ok && time.Now().Before(until.(time.Time)) && shortOn()
}

// ---- CA ----

var (
	caOnce  sync.Once
	caError error
	caCert  *x509.Certificate
	caKey   *ecdsa.PrivateKey
	leaves  sync.Map // host -> *tls.Certificate
)

func caDir() string { return filepath.Join(os.Getenv("ProgramData"), "NexS", "ca") }

// loadCA reads the CA or makes one, and always leaves its public part where the app can install it.
func loadCA() error { return loadCAWithACL(true) }
func loadCAWithACL(restrict bool) error {
	caOnce.Do(func() {
		var err error
		defer func() { caError = err }()
		dir := caDir()
		if err = os.MkdirAll(dir, 0700); err != nil {
			return
		}
		if restrict {
			sd, e := windows.SecurityDescriptorFromString("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)")
			if e != nil {
				err = e
				return
			}
			dacl, _, e := sd.DACL()
			if e != nil {
				err = e
				return
			}
			err = windows.SetNamedSecurityInfo(dir, windows.SE_FILE_OBJECT, windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION, nil, nil, dacl, nil)
			if err != nil {
				return
			}
		}
		keyPath, certPath := filepath.Join(dir, "ca.key"), filepath.Join(dir, "ca.cer")
		legacy := false
		if k, e := os.ReadFile(keyPath); e == nil {
			defer clear(k)
			caKey, legacy, err = readCAKey(k)
			if err != nil {
				return
			}
			c, e := os.ReadFile(certPath)
			if e != nil {
				err = e
				return
			}
			caCert, err = x509.ParseCertificate(c)
			if err != nil {
				return
			}
			if !caKey.PublicKey.Equal(caCert.PublicKey) {
				err = errors.New("CA mismatch")
				return
			}
		} else if !os.IsNotExist(e) {
			err = e
			return
		}
		// A new CA when the list of sites changes (the app then swaps it in the user's store).
		if caCert != nil && !slices.Equal(caCert.PermittedDNSDomains, caDomains()) {
			caCert = nil
		}
		if caKey == nil || caCert == nil || time.Until(caCert.NotAfter) < 30*24*time.Hour {
			if caKey, err = ecdsa.GenerateKey(elliptic.P256(), rand.Reader); err != nil {
				return
			}
			serial, _ := rand.Int(rand.Reader, new(big.Int).Lsh(big.NewInt(1), 120))
			_, all4, _ := net.ParseCIDR("0.0.0.0/0")
			_, all6, _ := net.ParseCIDR("::/0")
			tmpl := &x509.Certificate{
				SerialNumber: serial, Subject: pkix.Name{CommonName: "NexS · solo acortadores, IP loggers, código de GitHub y librerías web", Organization: []string{"NexS"}},
				NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().AddDate(2, 0, 0),
				IsCA: true, BasicConstraintsValid: true, MaxPathLen: 0, MaxPathLenZero: true,
				KeyUsage:                    x509.KeyUsageCertSign | x509.KeyUsageCRLSign,
				PermittedDNSDomainsCritical: true, PermittedDNSDomains: caDomains(),
				ExcludedIPRanges: []*net.IPNet{all4, all6},
			}
			var der []byte
			if der, err = x509.CreateCertificate(rand.Reader, tmpl, tmpl, &caKey.PublicKey, caKey); err != nil {
				return
			}
			caCert, _ = x509.ParseCertificate(der)
			if err = saveCAKey(keyPath, caKey); err != nil {
				return
			}
			if err = os.WriteFile(certPath, der, 0600); err != nil {
				return
			}
		} else if legacy {
			if err = saveCAKey(keyPath, caKey); err != nil {
				return
			}
		}
		caProtected.Store(true)
		err = os.WriteFile(filepath.Join(os.Getenv("ProgramData"), "NexS", "nexs-ca.cer"), caCert.Raw, 0o644)
	})
	return caError
}

func leafFor(host string) (*tls.Certificate, error) {
	if c, ok := leaves.Load(host); ok && time.Until(c.(*tls.Certificate).Leaf.NotAfter) > time.Hour {
		return c.(*tls.Certificate), nil
	}
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		return nil, err
	}
	serial, _ := rand.Int(rand.Reader, new(big.Int).Lsh(big.NewInt(1), 120))
	tmpl := &x509.Certificate{
		SerialNumber: serial, Subject: pkix.Name{CommonName: host}, DNSNames: []string{host},
		NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(7 * 24 * time.Hour),
		KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth},
	}
	der, err := x509.CreateCertificate(rand.Reader, tmpl, caCert, &key.PublicKey, caKey)
	if err != nil {
		return nil, err
	}
	leaf, _ := x509.ParseCertificate(der)
	c := &tls.Certificate{Certificate: [][]byte{der, caCert.Raw}, PrivateKey: key, Leaf: leaf}
	leaves.Store(host, c)
	return c, nil
}

// ---- serving ----

var errPeek = errors.New("peek")

// recorder keeps what the browser sent while its ClientHello is read, so it can be replayed upstream.
type recorder struct {
	net.Conn
	seen bytes.Buffer
}

func (r *recorder) Read(p []byte) (int, error) {
	n, err := r.Conn.Read(p)
	r.seen.Write(p[:n])
	return n, err
}
func (r *recorder) Write(p []byte) (int, error) { return 0, errPeek }

type replayed struct {
	net.Conn
	r io.Reader
}

func (c *replayed) Read(p []byte) (int, error) { return c.r.Read(p) }

// serveShort handles a TLS connection to an address a shortener resolved to. Shorteners often sit
// on shared CDN addresses, so the name the browser asks for (SNI) decides, not the address.
// Browsers with their own certificate list (Firefox) or apps that pin certificates never see NexS's
// page: they are relayed untouched, and a host whose handshake failed is left alone for 10 minutes.
var ownStore = map[string]bool{"firefox": true, "librewolf": true, "waterfox": true, "floorp": true, "zen": true, "thunderbird": true, "NexS": true /* its own link checks must see the real site */}

func serveShort(app net.Conn, dst string, appPort uint16) {
	defer app.Close()
	app.SetDeadline(time.Now().Add(10 * time.Second))
	rec := &recorder{Conn: app}
	sni := ""
	tls.Server(rec, &tls.Config{GetConfigForClient: func(h *tls.ClientHelloInfo) (*tls.Config, error) {
		sni = strings.ToLower(h.ServerName)
		return nil, errPeek
	}}).Handshake()
	client := &replayed{app, io.MultiReader(bytes.NewReader(rec.seen.Bytes()), app)}
	_, passing := shortPass.Load(sni)
	if until, ok := shortPass.Load(sni); ok && time.Now().After(until.(time.Time)) {
		shortPass.Delete(sni)
		passing = false
	}
	what := kind(sni)
	if what == "" || passing || loadCA() != nil || ownStore[strings.ToLower(exeName(ownerPid(false, appPort)))] {
		app.SetDeadline(time.Time{})
		up, err := socksVia(1, dst, 443, 0)
		if err != nil {
			return
		}
		defer up.Close()
		go func() { io.Copy(up, client); up.(*net.TCPConn).CloseWrite() }()
		io.Copy(app, up)
		return
	}
	cert, err := leafFor(sni)
	if err != nil {
		return
	}
	conn := tls.Server(client, &tls.Config{Certificates: []tls.Certificate{*cert}, NextProtos: []string{"http/1.1"}, MinVersion: tls.VersionTLS12})
	if conn.Handshake() != nil {
		shortPass.Store(sni, time.Now().Add(10*time.Minute)) // this client doesn't trust the CA: stay out of its way
		return
	}
	reader := bufio.NewReader(conn)
	for {
		conn.SetDeadline(time.Now().Add(30 * time.Second))
		req, err := http.ReadRequest(reader)
		if err != nil {
			return
		}
		switch what {
		case "logger": // it wanted your IP: it gets the VPN's and a song in its log; you get the song too
			go baitLogger("https://" + sni + req.URL.RequestURI())
			shortReply(conn, 302, rickroll, "")
			return
		case "cdn", "code":
			if q := req.URL.Query(); q.Get("nexs") == "ver" { // «ver igualmente»: this host is left alone for 2 minutes
				q.Del("nexs")
				req.URL.RawQuery = q.Encode()
				shortPass.Store(sni, time.Now().Add(2*time.Minute))
				shortReply(conn, 302, "https://"+sni+req.URL.RequestURI(), "")
				return
			}
			if !proxy(conn, req, sni, what) {
				return
			}
			continue
		}
		io.Copy(io.Discard, req.Body)
		original := "https://" + sni + req.URL.RequestURI()
		q := req.URL.Query()
		if q.Get("nexs") == "seguir" { // continue through the shortener: relay this host untouched for 2 minutes
			q.Del("nexs")
			req.URL.RawQuery = q.Encode()
			shortPass.Store(sni, time.Now().Add(2*time.Minute))
			shortReply(conn, 302, "https://"+sni+req.URL.RequestURI(), "")
			return
		}
		if req.Method != http.MethodGet || req.URL.Path == "/" || req.URL.Path == "/favicon.ico" {
			shortPass.Store(sni, time.Now().Add(2*time.Minute)) // the shortener's own site, not a link
			shortReply(conn, 302, original, "")
			return
		}
		final, hops := follow(original)
		if final == "" { // the shortener hides it behind its own page: let the browser go on as usual
			shortPass.Store(sni, time.Now().Add(2*time.Minute))
			shortReply(conn, 302, original, "")
			return
		}
		shortReply(conn, 200, "", shortPage(sni, original, final, hops, browserLanguage(req)))
	}
}

func hostOf(link string) string {
	u, err := url.Parse(link)
	if err != nil {
		return link
	}
	return strings.TrimPrefix(u.Hostname(), "www.")
}

func shortReply(c net.Conn, code int, location, body string) {
	var b strings.Builder
	fmt.Fprintf(&b, "HTTP/1.1 %d %s\r\nConnection: close\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n", code, http.StatusText(code))
	if location != "" {
		fmt.Fprintf(&b, "Location: %s\r\n", location)
	}
	fmt.Fprintf(&b, "Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'\r\nContent-Length: %d\r\n\r\n%s", len(body), body)
	c.Write([]byte(b.String()))
}

var (
	metaRefresh = regexp.MustCompile(`(?i)<meta[^>]+http-equiv=["']?refresh["']?[^>]*url=['"]?([^"'>\s]+)`)
	jsLocation  = regexp.MustCompile(`(?i)(?:window|document|top)\.location(?:\.href)?\s*=\s*["'](https?://[^"']+)["']`)
	tracking    = regexp.MustCompile(`(?i)^(utm_\w+|fbclid|gclid|dclid|gbraid|wbraid|msclkid|mc_cid|mc_eid|igshid|igsh|yclid|twclid|ttclid|_hsenc|_hsmi|mkt_tok|ref_src|ref_url|si|spm|share_source|share_medium|vero_id|oly_\w+|rb_clickid|s_cid|__s|_ga|_gl)$`)
)

// follow walks the shortener's jumps (redirects, meta refresh, script) through the phone, without
// running anything, until the link leaves the shortener. "" when it never does.
func follow(link string) (string, int) {
	client := &http.Client{
		Timeout:       8 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
		Transport: &http.Transport{TLSClientConfig: upstreamTLS(), DialContext: func(ctx context.Context, _, address string) (net.Conn, error) {
			host, port, _ := net.SplitHostPort(address)
			ips, err := net.DefaultResolver.LookupIP(ctx, "ip4", host)
			if err != nil || len(ips) == 0 {
				return nil, fmt.Errorf("no address for %s", host)
			}
			p, _ := strconv.Atoi(port)
			return socksVia(1, ips[0].String(), uint16(p), 0)
		}},
	}
	for hop := range 8 {
		req, _ := http.NewRequest(http.MethodGet, link, nil)
		req.Header.Set("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36")
		resp, err := client.Do(req)
		if err != nil {
			return "", 0
		}
		next := resp.Header.Get("Location")
		if next == "" && resp.StatusCode == 200 {
			body, _ := io.ReadAll(io.LimitReader(resp.Body, 256<<10))
			if m := metaRefresh.FindSubmatch(body); m != nil {
				next = html.UnescapeString(string(m[1]))
			} else if m := jsLocation.FindSubmatch(body); m != nil {
				next = string(m[1])
			}
		}
		resp.Body.Close()
		if next == "" {
			return "", 0
		}
		base, _ := url.Parse(link)
		to, err := base.Parse(next)
		if err != nil || (to.Scheme != "http" && to.Scheme != "https") {
			return "", 0
		}
		if !isShortener(to.Hostname()) {
			return cleanLink(to), hop + 1
		}
		link = to.String()
	}
	return "", 0
}

func cleanLink(u *url.URL) string {
	q := u.Query()
	for k := range q {
		if tracking.MatchString(k) {
			q.Del(k)
		}
	}
	u.RawQuery = q.Encode()
	if u.Scheme == "http" { // assume https works (nearly every site); an http-only site then fails to load
		u.Scheme = "https"
	}
	return u.String()
}

func shortPage(short, original, final string, hops int, lang pageText) string {
	dest := hostOf(final)
	why := blockReason(dest)
	if why == "" {
		why = blockReason("www." + dest)
	}
	danger := why != ""
	e := html.EscapeString
	sep := "?"
	if strings.Contains(original, "?") {
		sep = "&"
	}
	stay := e(original + sep + "nexs=seguir")
	accent, verdict, title := "#2ecc71", lang("Sin peligro conocido"), lang("Este enlace lleva a <b>")+e(dest)+"</b>"
	if danger {
		accent, verdict, title = "#ff6352", lang("Peligroso · ")+e(lang(why)), lang("Cuidado: <b>")+e(dest)+"</b>"
	}
	jumps := lang("salto")
	if hops != 1 {
		jumps = lang("saltos")
	}
	primary := fmt.Sprintf(lang(`<a class="btn" href="%s" autofocus>Ir a %s</a>`), e(final), e(dest))
	timer, script := "", ""
	if danger {
		primary = lang(`<a class="btn" href="javascript:history.back()" autofocus>Volver atrás</a>`)
	} else {
		timer = lang(`<div class="timer" id="timer"><svg viewBox="0 0 36 36" aria-hidden="true"><circle cx="18" cy="18" r="15.5"/><circle id="ring" cx="18" cy="18" r="15.5"/></svg><span id="n">4</span></div>`)
		script = fmt.Sprintf(lang(`<script>let s=4;const n=document.getElementById('n'),ring=document.getElementById('ring'),go=()=>location.replace(%q);
ring.style.transition='stroke-dashoffset 4s linear';requestAnimationFrame(()=>ring.style.strokeDashoffset='97.4');
const t=setInterval(()=>{s--;n.textContent=s;if(s<=0){clearInterval(t);go()}},1000);
document.getElementById('stop').onclick=e=>{e.preventDefault();clearInterval(t);ring.style.transition='none';document.getElementById('timer').style.opacity='.3';e.target.textContent='Te quedas aquí'}</script>`), final)
	}
	stop := ""
	if !danger {
		stop = lang(`<a href="#" id="stop" class="link">Quedarme aquí</a>`)
	}
	return fmt.Sprintf(lang(`<!doctype html><html lang="es"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>NexS · %s</title>
<style>:root{color-scheme:dark;--a:%s}*{box-sizing:border-box}body{margin:0;min-height:100vh;display:grid;place-items:center;background:radial-gradient(1200px 600px at 50%% -10%%,color-mix(in srgb,var(--a) 14%%,#161616),#161616);color:#f3f3f3;font:15px/1.55 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif}
.card{box-sizing:border-box;overflow-wrap:anywhere;width:min(600px,92vw);background:#232323;border:1px solid #343434;border-radius:18px;padding:30px 32px 26px;box-shadow:0 24px 60px #0008;animation:in .4s cubic-bezier(.2,.8,.2,1)}
@keyframes in{from{opacity:0;transform:translateY(12px) scale(.98)}}@media (prefers-reduced-motion:reduce){.card{animation:none}}
.top{display:flex;align-items:center;gap:10px;margin-bottom:18px;color:#bbb;font-size:13px}.logo{width:28px;height:28px;border-radius:8px;background:#111;display:grid;place-items:center;font-weight:800;color:var(--a)}
.chip{margin-left:auto;font-size:12px;padding:4px 11px;border-radius:99px;background:color-mix(in srgb,var(--a) 16%%,transparent);color:var(--a);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;max-width:60%%}
h1{font-size:24px;margin:0 0 4px;font-weight:500;overflow-wrap:anywhere}h1 b{font-weight:700}
.path{display:flex;align-items:center;gap:8px;flex-wrap:wrap;color:#aaa;font-size:13px;margin:14px 0 6px}.path span{background:#1a1a1a;border:1px solid #2f2f2f;border-radius:8px;padding:4px 10px;color:#ddd;overflow-wrap:anywhere}
.url{background:#1a1a1a;border:1px solid #2f2f2f;border-radius:10px;padding:10px 12px;font:12.5px "Cascadia Mono",Consolas,monospace;color:#bbb;overflow-wrap:anywhere;margin:12px 0 4px;max-height:7.5em;overflow:auto}
.note{color:#9a9a9a;font-size:12.5px;margin:6px 0 0}
.row{display:flex;align-items:center;gap:10px;flex-wrap:wrap;margin-top:22px}.btn,.ghost{padding:11px 20px;border-radius:10px;text-decoration:none;font-weight:600;transition:transform .12s,filter .12s}.btn{background:var(--a);color:#0d0d0d}.ghost{color:#eee;background:#303030}
.btn:hover,.ghost:hover{filter:brightness(1.1)}.btn:active,.ghost:active{transform:scale(.97)}a:focus-visible{outline:2px solid #fff;outline-offset:3px}
.link{color:#aaa;font-size:13px;margin-left:auto}.timer{position:relative;width:38px;height:38px;display:grid;place-items:center;font-weight:700;font-size:13px;transition:opacity .2s}.timer svg{position:absolute;inset:0;transform:rotate(-90deg)}
.timer circle{fill:none;stroke-width:3}.timer circle:first-child{stroke:#333}#ring{stroke:var(--a);stroke-dasharray:97.4;stroke-dashoffset:0;stroke-linecap:round}</style></head>
<body><main class="card" role="main"><div class="top"><div class="logo">N</div>NexS revisó este acortador<span class="chip">%s</span></div>
<h1>%s</h1><div class="path"><span>%s</span>→ %d %s →<span>%s</span></div><div class="url">%s</div>
<p class="note">Sin rastreadores (utm, fbclid…) y en https. NexS lo abrió sin ejecutar nada de la página.</p>
<div class="row">%s<a class="ghost" href="%s">Seguir por %s</a>%s%s</div></main>%s</body></html>`),
		e(dest), accent, verdict, title, e(short), hops, jumps, e(dest), e(final), primary, stay, e(short), stop, timer, script)
}

var baited sync.Map // link -> time: one visit per link and hour

// baitLogger visits the logger link once, only through the VPN (it fails closed: never your IP), so
// its owner's log shows the VPN's address and a browser called «Never Gonna Give You Up».
// With the VPN off nothing is sent at all.
func baitLogger(link string) {
	if at, ok := baited.Load(link); ok && time.Since(at.(time.Time)) < time.Hour {
		return
	}
	baited.Store(link, time.Now())
	client := &http.Client{Timeout: 10 * time.Second, Transport: &http.Transport{TLSClientConfig: upstreamTLS(), DialContext: func(ctx context.Context, _, address string) (net.Conn, error) {
		host, port, _ := net.SplitHostPort(address)
		// NexS's own DNS answers loggers with the block address: ask 1.1.1.1 directly, through the VPN too.
		viaVPN := &net.Resolver{PreferGo: true, Dial: func(context.Context, string, string) (net.Conn, error) { return socksVia(1, "1.1.1.1", 53, netVPN) }}
		ips, err := viaVPN.LookupIP(ctx, "ip4", host)
		if err != nil || len(ips) == 0 {
			return nil, fmt.Errorf("no address for %s", host)
		}
		p, _ := strconv.Atoi(port)
		return socksVia(1, ips[0].String(), uint16(p), netVPN)
	}}}
	req, err := http.NewRequest(http.MethodGet, link, nil)
	if err != nil {
		return
	}
	req.Header.Set("User-Agent", "Never Gonna Give You Up / Rick Astley (https://youtu.be/dQw4w9WgXcQ)")
	req.Header.Set("Referer", rickroll)
	if resp, err := client.Do(req); err == nil {
		io.Copy(io.Discard, io.LimitReader(resp.Body, 64<<10))
		resp.Body.Close()
	}
}
