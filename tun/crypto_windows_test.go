package main

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/pem"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
	"time"
)

func TestCAEnvelope(t *testing.T) {
	k, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	der, _ := x509.MarshalECPrivateKey(k)
	old := pem.EncodeToMemory(&pem.Block{Type: "EC PRIVATE KEY", Bytes: der})
	got, legacy, err := readCAKey(old)
	if err != nil || !legacy || !k.Equal(got) {
		t.Fatal("legacy", err)
	}
	f := filepath.Join(t.TempDir(), "ca.key")
	if err = os.WriteFile(f, old, 0600); err != nil {
		t.Fatal(err)
	}
	if err = saveCAKey(f, got); err != nil {
		t.Fatal(err)
	}
	b, err := os.ReadFile(f)
	if err != nil {
		t.Fatal(err)
	}
	got, legacy, err = readCAKey(b)
	if err != nil || legacy || !k.Equal(got) {
		t.Fatal("roundtrip", err)
	}
	b[len(b)/2] ^= 1
	if _, _, err = readCAKey(b); err == nil {
		t.Fatal("accepted modified envelope")
	}
}
func TestHybridTLS(t *testing.T) {
	for _, group := range []tls.CurveID{tls.X25519MLKEM768, tls.X25519} {
		s := httptest.NewUnstartedServer(http.NotFoundHandler())
		s.TLS = &tls.Config{CurvePreferences: []tls.CurveID{group}}
		s.StartTLS()
		defer s.Close()
		c := upstreamTLS()
		c.RootCAs = x509.NewCertPool()
		c.RootCAs.AddCert(s.Certificate())
		tr := &http.Transport{TLSClientConfig: c}
		req, _ := http.NewRequest("GET", s.URL, nil)
		resp, err := tr.RoundTrip(req)
		if err != nil {
			t.Fatal(err)
		}
		resp.Body.Close()
		if resp.TLS.CurveID != group {
			t.Fatal(resp.TLS.CurveID)
		}
	}
}

func TestLiveUpstreamTLS(t *testing.T) {
	if os.Getenv("NEXS_LIVE_TLS") != "1" {
		t.Skip("opt-in network test")
	}
	c := &http.Client{Transport: &http.Transport{TLSClientConfig: upstreamTLS()}, Timeout: 10 * time.Second}
	res, err := c.Head("https://www.cloudflare.com/")
	if err != nil {
		t.Fatal(err)
	}
	defer res.Body.Close()
	t.Log(res.Status, res.TLS.CurveID, tls.CipherSuiteName(res.TLS.CipherSuite))
}
