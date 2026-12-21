package main

import (
	"sync/atomic"
	"testing"
	"time"
)

func TestPickPath(t *testing.T) {
	eth := &mergePath{name: "Ethernet", speed: 10e6, live: map[*atomic.Int64]int64{}}
	phonePath.speed = 5e6
	localPaths = []*mergePath{eth}
	defer func() { localPaths = nil; phonePath.busy.Store(0) }()
	if pickPath() != eth {
		t.Fatal("an idle, faster PC link takes the first flow")
	}
	eth.busy.Store(3) // 4/10e6 > 1/5e6
	if pickPath() != phonePath {
		t.Fatal("a busy PC link leaves the next flow to the phone")
	}
	eth.busy.Store(0)
	eth.downAt = time.Now()
	if pickPath() != phonePath {
		t.Fatal("a link that just failed gets nothing")
	}
}
