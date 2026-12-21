package main

import (
	"encoding/binary"
	"sync"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// The foreground path never caches a PID across connections. Reuse only
// scratch space and retry Windows' size negotiation if new sockets appear.
var tableScratch = sync.Pool{New: func() any { b := make([]byte, 16<<10); return &b }}

func scanOwners(udp bool, visit func(uint16, uint32) bool) {
	proc, class := getTCPTable, uintptr(4)
	if udp {
		proc, class = getUDPTable, 1
	}
	buf := tableScratch.Get().(*[]byte)
	defer func() {
		if len(*buf) <= 256<<10 {
			tableScratch.Put(buf)
		}
	}()
	for range 3 {
		size := uint32(len(*buf))
		r, _, _ := proc.Call(uintptr(unsafe.Pointer(&(*buf)[0])), uintptr(unsafe.Pointer(&size)), 0, 2, class, 0)
		if r == 0 {
			if size <= uint32(len(*buf)) {
				walkOwners((*buf)[:size], udp, visit)
			}
			return
		}
		if r != uintptr(windows.ERROR_INSUFFICIENT_BUFFER) || size > 32<<20 {
			return
		}
		*buf = make([]byte, int(size)+4096)
	}
}

func walkOwners(data []byte, udp bool, visit func(uint16, uint32) bool) {
	if len(data) < 4 {
		return
	}
	stride, portAt, pidAt := 24, 8, 20
	if udp {
		stride, portAt, pidAt = 12, 4, 8
	}
	n := min(int(binary.LittleEndian.Uint32(data)), (len(data)-4)/stride)
	for i := 0; i < n; i++ {
		row := data[4+i*stride:]
		if !visit(binary.BigEndian.Uint16(row[portAt:]), binary.LittleEndian.Uint32(row[pidAt:])) {
			break
		}
	}
}

func ownerPid(udp bool, port uint16) (pid uint32) {
	scanOwners(udp, func(p uint16, id uint32) bool {
		if p != port {
			return true
		}
		pid = id
		return false
	})
	return
}

// Only delayed statistics lookups share a snapshot. Index requested ports,
// not the entire system table. Keep TCP and UDP in separate batches.
type ownerRequest struct {
	f    *flow
	port uint16
}
type ownerBatch struct {
	until    time.Time
	requests []ownerRequest
}

var ownerQueue struct {
	sync.Mutex
	tcp, udp *ownerBatch
}

func queueOwner(f *flow, port uint16) {
	ownerQueue.Lock()
	defer ownerQueue.Unlock()
	slot := &ownerQueue.tcp
	if f.udp {
		slot = &ownerQueue.udp
	}
	now := time.Now()
	if *slot == nil || now.After((*slot).until) {
		batch := &ownerBatch{until: now.Add(10 * time.Millisecond)}
		*slot = batch
		time.AfterFunc(50*time.Millisecond, func() {
			ownerQueue.Lock()
			if *slot == batch {
				*slot = nil
			}
			requests := batch.requests
			ownerQueue.Unlock()
			ports := make(map[uint16]uint32, len(requests))
			for _, r := range requests {
				ports[r.port] = 0
			}
			lookupOwners(f.udp, ports)
			for _, r := range requests {
				if pid := ports[r.port]; pid != 0 {
					name := gameName(exeName(pid), r.f.port)
					r.f.app.Store(&name)
					r.f.apply(name, ruleFor(name))
				}
			}
		})
	}
	(*slot).requests = append((*slot).requests, ownerRequest{f, port})
}

func lookupOwners(udp bool, ports map[uint16]uint32) {
	remaining := len(ports)
	scanOwners(udp, func(port uint16, pid uint32) bool {
		if old, ok := ports[port]; ok && old == 0 && pid != 0 {
			ports[port] = pid
			remaining--
		}
		return remaining > 0
	})
}
