package main

import (
	"context"
	"golang.org/x/net/dns/dnsmessage"
	"os"
	"sort"
	"testing"
	"time"
)

// Exercise the full PC -> phone -> resolver path without the answer cache.
func TestLiveDNSPath(t *testing.T) {
	if os.Getenv("NEXS_TEST_PHONE") != "1" {
		t.Skip("requires active link")
	}
	old := socksPort
	socksPort = 10880
	defer func() { socksPort = old }()
	for _, server := range []string{"1.1.1.1", "8.8.8.8"} {
		var samples []time.Duration
		for i := range 12 {
			m := dnsmessage.Message{Header: dnsmessage.Header{ID: uint16(i + 500), RecursionDesired: true}, Questions: []dnsmessage.Question{{Name: dnsmessage.MustNewName("example.com."), Type: dnsmessage.TypeA, Class: dnsmessage.ClassINET}}}
			q, _ := m.Pack()
			ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
			start := time.Now()
			_, err := queryContext(ctx, server, q)
			cancel()
			if err != nil {
				t.Log(server, err)
				continue
			}
			samples = append(samples, time.Since(start))
		}
		sort.Slice(samples, func(i, j int) bool { return samples[i] < samples[j] })
		if len(samples) == 0 {
			t.Fatal(server)
		}
		t.Logf("%s %d/12 median %v worst %v", server, len(samples), samples[len(samples)/2], samples[len(samples)-1])
	}
}
