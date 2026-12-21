package main

import (
	"sync"
	"unsafe"

	"golang.org/x/sys/windows"
)

// While the link is up, the PC's Wi-Fi card stops background scanning and runs in media
// streaming mode. A background scan leaves the channel for ~100 ms to listen on the others,
// which over Wi-Fi Direct is a ping spike each time (Windows scans every minute or so, and
// whenever an app asks for nearby networks). Both settings belong to our WLAN handle:
// they are set back and the handle closed when the link goes down, and Windows drops them
// by itself if the service dies.

var (
	wlanapi            = windows.NewLazySystemDLL("wlanapi.dll")
	wlanOpenHandle     = wlanapi.NewProc("WlanOpenHandle")
	wlanCloseHandle    = wlanapi.NewProc("WlanCloseHandle")
	wlanEnumInterfaces = wlanapi.NewProc("WlanEnumInterfaces")
	wlanSetInterface   = wlanapi.NewProc("WlanSetInterface")
	wlanFreeMemory     = wlanapi.NewProc("WlanFreeMemory")

	wlanMu     sync.Mutex
	wlanHandle uintptr
)

const (
	wlanBackgroundScan = 2 // wlan_intf_opcode_background_scan_enabled
	wlanStreamingMode  = 3 // wlan_intf_opcode_media_streaming_mode
	wlanInfoSize       = 532
)

func wlanSet(handle uintptr, guid *windows.GUID, opcode uintptr, value uint32) {
	wlanSetInterface.Call(handle, uintptr(unsafe.Pointer(guid)), opcode, 4, uintptr(unsafe.Pointer(&value)), 0)
}

func wlanInterfaces(handle uintptr) []windows.GUID {
	var list *wlanList
	if r, _, _ := wlanEnumInterfaces.Call(handle, 0, uintptr(unsafe.Pointer(&list))); r != 0 || list == nil {
		return nil
	}
	defer wlanFreeMemory.Call(uintptr(unsafe.Pointer(list)))
	var out []windows.GUID
	for i := range min(list.count, uint32(len(list.items))) {
		out = append(out, list.items[i].guid)
	}
	return out
}

// WLAN_INTERFACE_INFO_LIST with room for 8 cards; only the GUID of each entry is read.
type wlanList struct {
	count, current uint32
	items          [8]struct {
		guid windows.GUID
		rest [wlanInfoSize - 16]byte
	}
}

func wifiSteady(on bool) {
	if wlanapi.Load() != nil {
		return // no Wi-Fi stack on this PC
	}
	wlanMu.Lock()
	defer wlanMu.Unlock()
	if on && wlanHandle == 0 {
		var version uint32
		var handle uintptr
		if r, _, _ := wlanOpenHandle.Call(2, 0, uintptr(unsafe.Pointer(&version)), uintptr(unsafe.Pointer(&handle))); r != 0 {
			return
		}
		wlanHandle = handle
		for _, g := range wlanInterfaces(handle) {
			wlanSet(handle, &g, wlanBackgroundScan, 0)
			wlanSet(handle, &g, wlanStreamingMode, 1)
		}
	} else if !on && wlanHandle != 0 {
		for _, g := range wlanInterfaces(wlanHandle) {
			wlanSet(wlanHandle, &g, wlanStreamingMode, 0)
			wlanSet(wlanHandle, &g, wlanBackgroundScan, 1)
		}
		wlanCloseHandle.Call(wlanHandle, 0)
		wlanHandle = 0
	}
}
