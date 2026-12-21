package main

import (
	"encoding/binary"
	"errors"
	"golang.org/x/net/dns/dnsmessage"
	"time"
)

// Return SERVFAIL on upstream exhaustion instead of leaving UDP callers waiting
// for a timeout or tearing down a persistent TCP connection.
func dnsFailure(q []byte) ([]byte, error) {
	var m dnsmessage.Message
	if m.Unpack(q) != nil || m.Response || len(m.Questions) != 1 || m.OpCode != 0 {
		return nil, errors.New("invalid DNS query")
	}
	answer := dnsmessage.Message{Header: dnsmessage.Header{ID: m.ID, Response: true, RecursionDesired: m.RecursionDesired, RecursionAvailable: true, RCode: dnsmessage.RCodeServerFailure}, Questions: m.Questions}
	return answer.Pack()
}

func (hit cached) answer(q []byte, now time.Time) []byte {
	a := append([]byte(nil), hit.msg...)
	copy(a[:2], q[:2])
	elapsed := uint32(max(0, now.Sub(hit.stored)/time.Second))
	for _, off := range hit.ttlOffsets {
		ttl := binary.BigEndian.Uint32(a[off:])
		binary.BigEndian.PutUint32(a[off:], ttl-min(ttl, elapsed))
	}
	return a
}

// Walk only owner names and fixed headers. Never repack unknown RDATA or
// change EDNS flags (the OPT record reuses the TTL field).
func afterName(b []byte, i int) int {
	for i < len(b) {
		n := int(b[i])
		i++
		switch {
		case n == 0:
			return i
		case n >= 192 && i < len(b):
			return i + 1
		case n > 63:
			return -1
		default:
			i += n
		}
	}
	return -1
}

func cacheEntry(msg []byte, now time.Time) (cached, bool) {
	if len(msg) < 12 || msg[2]&0x82 != 0x80 || msg[3]&15 != 0 || binary.BigEndian.Uint16(msg[4:]) != 1 || binary.BigEndian.Uint16(msg[6:]) == 0 {
		return cached{}, false
	}
	i := afterName(msg, 12)
	if i < 0 || i+4 > len(msg) {
		return cached{}, false
	}
	i += 4
	ttl := uint32(300)
	var offsets []int
	for section := 6; section <= 10; section += 2 {
		for range binary.BigEndian.Uint16(msg[section:]) {
			i = afterName(msg, i)
			if i < 0 || i+10 > len(msg) {
				return cached{}, false
			}
			typ := binary.BigEndian.Uint16(msg[i:])
			switch typ {
			case 250:
				return cached{}, false // TSIG
			case 41:
				if msg[i+4] != 0 {
					return cached{}, false
				}
			default:
				ttl = min(ttl, binary.BigEndian.Uint32(msg[i+4:]))
				offsets = append(offsets, i+4)
			}
			i += 10 + int(binary.BigEndian.Uint16(msg[i+8:]))
		}
	}
	if ttl == 0 || i != len(msg) || len(offsets) == 0 {
		return cached{}, false
	}
	return cached{msg: append([]byte(nil), msg...), stored: now, expires: now.Add(time.Duration(ttl) * time.Second), ttlOffsets: offsets}, true
}

func store(key string, msg []byte) {
	now := time.Now()
	entry, ok := cacheEntry(msg, now)
	dnsMu.Lock()
	defer dnsMu.Unlock()
	if !ok {
		cache.remove(key)
		return
	}
	cache.put(key, entry)
}
