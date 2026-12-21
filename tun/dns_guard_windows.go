package main

import (
	"fmt"
	"sync/atomic"

	"github.com/tailscale/wf"
	"golang.org/x/sys/windows"
)

var dnsGuardActive atomic.Bool
var dnsGuardError atomic.Pointer[string]

// Keep all rules in a dynamic WFP session. Windows also removes them on process exit.
func openDNSGuard(luid uint64) (*wf.Session, error) {
	if luid == 0 {
		return nil, fmt.Errorf("missing NexS LUID")
	}
	s, err := wf.New(&wf.Options{Name: "NexS DNS", Dynamic: true})
	if err != nil {
		return nil, err
	}
	ready := false
	defer func() {
		if !ready {
			s.Close()
		}
	}()
	id, err := windows.GenerateGUID()
	if err != nil {
		return nil, err
	}
	sub := wf.SublayerID(id)
	if err = s.AddSublayer(&wf.Sublayer{ID: sub, Name: "NexS DNS", Weight: 0xfffe}); err != nil {
		return nil, err
	}
	// ALE denies new connects. Transport also covers sockets opened before the tunnel.
	for _, layer := range []wf.LayerID{wf.LayerALEAuthConnectV4, wf.LayerALEAuthConnectV6, wf.LayerOutboundTransportV4, wf.LayerOutboundTransportV6} {
		for _, proto := range []uint8{6, 17} {
			for _, port := range []uint16{53, 853} {
				rid, err := windows.GenerateGUID()
				if err != nil {
					return nil, err
				}
				err = s.AddRule(&wf.Rule{ID: wf.RuleID(rid), Name: "NexS DNS", Layer: layer, Sublayer: sub, Weight: 1, Action: wf.ActionBlock,
					Conditions: []*wf.Match{
						{Field: wf.FieldIPProtocol, Op: wf.MatchTypeEqual, Value: proto},
						{Field: wf.FieldIPRemotePort, Op: wf.MatchTypeEqual, Value: port},
						{Field: wf.FieldIPLocalInterface, Op: wf.MatchTypeNotEqual, Value: luid},
					}})
				if err != nil {
					return nil, fmt.Errorf("%v: %w", layer, err)
				}
			}
		}
	}
	// The virtual adapter routes cannot override a more specific IPv6
	// route on a physical NIC. Reject non-loopback IPv6 at transport too.
	if mobile.Enabled {
		for _, layer := range []wf.LayerID{wf.LayerALEAuthConnectV6, wf.LayerOutboundTransportV6, wf.LayerInboundTransportV6} {
			rid, e := windows.GenerateGUID()
			if e != nil {
				return nil, e
			}
			if e = s.AddRule(&wf.Rule{ID: wf.RuleID(rid), Name: "NexS IPv6", Layer: layer, Sublayer: sub, Weight: 2, Action: wf.ActionBlock, Conditions: []*wf.Match{
				{Field: wf.FieldFlags, Op: wf.MatchTypeFlagsNoneSet, Value: uint32(1)}, // FWP_CONDITION_FLAG_IS_LOOPBACK
			}}); e != nil {
				return nil, e
			}
		}
	}
	ready = true
	return s, nil
}
