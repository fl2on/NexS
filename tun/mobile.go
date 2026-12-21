package main

import (
	"context"
	"encoding/binary"
	"encoding/json"
	"io"
	"net"
	"os"
	"path/filepath"
	"strings"
	"time"

	"golang.org/x/net/dns/dnsmessage"
	"golang.org/x/time/rate"
	"gvisor.dev/gvisor/pkg/tcpip/header"
)

// Read once before starting packet workers. Only the virtual adapter is affected.
type mobileProfile struct {
	Enabled      bool
	MTU          int
	PauseUpdates bool
	Mbps         int
}

var mobile mobileProfile
var upload, download *rate.Limiter

func loadMobileProfile() {
	data, err := os.ReadFile(filepath.Join(os.Getenv("ProgramData"), "NexS", "mobile.json"))
	var p mobileProfile
	if err != nil || json.Unmarshal(data, &p) != nil || !p.Enabled {
		return
	}
	if p.MTU == 0 {
		p.MTU = 1420
	}
	if p.MTU < 1280 || p.MTU > 1500 || p.Mbps < 0 || p.Mbps > 10000 {
		return
	}
	mobile = p
	mtu = p.MTU
	if p.Mbps > 0 {
		bytes := rate.Limit(p.Mbps * 125000)
		upload = rate.NewLimiter(bytes, mtu*4)
		download = rate.NewLimiter(bytes, mtu*4)
	}
}

func mobilePacket(b []byte, limit *rate.Limiter) bool {
	if len(b) < header.IPv4MinimumSize || b[0]>>4 != 4 {
		return false
	}
	ip := header.IPv4(b)
	if !ip.IsValid(len(b)) || !ip.IsChecksumValid() {
		return false
	}
	ip.SetTTL(65)
	ip.SetChecksum(0)
	ip.SetChecksum(^ip.CalculateChecksum())
	return limit == nil || limit.WaitN(context.Background(), len(b)) == nil
}

// Standard DNS over TCP uses a two-byte length prefix. Never fall back to the host resolver.
func mobileDNS(c net.Conn) {
	defer c.Close()
	for {
		c.SetDeadline(time.Now().Add(15 * time.Second))
		var size [2]byte
		if _, err := io.ReadFull(c, size[:]); err != nil {
			return
		}
		q := make([]byte, binary.BigEndian.Uint16(size[:]))
		if _, err := io.ReadFull(c, q); err != nil {
			return
		}
		a, err := resolve(q)
		if err != nil || len(a) > 65535 {
			return
		}
		noteVPNSite(a)
		if _, err = c.Write(append(binary.BigEndian.AppendUint16(nil, uint16(len(a))), a...)); err != nil {
			return
		}
	}
}

func updateAnswer(h dnsmessage.Header, question dnsmessage.Question, name string) []byte {
	for _, domain := range []string{"windowsupdate.com", "windowsupdate.microsoft.com", "update.microsoft.com", "delivery.mp.microsoft.com", "swscan.apple.com", "swcdn.apple.com", "swdist.apple.com", "mesu.apple.com", "archive.ubuntu.com", "security.ubuntu.com", "changelogs.ubuntu.com"} {
		if name == domain || strings.HasSuffix(name, "."+domain) {
			m := dnsmessage.Message{Header: dnsmessage.Header{ID: h.ID, Response: true, RecursionDesired: h.RecursionDesired, RecursionAvailable: true, RCode: dnsmessage.RCodeRefused}, Questions: []dnsmessage.Question{question}}
			out, _ := m.Pack()
			return out
		}
	}
	return nil
}
