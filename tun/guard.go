package main

import (
	"encoding/binary"
	"net"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Discord webhook guard. Data stealers send stolen passwords, cookies and tokens to Discord
// webhooks (POST discord.com/api/webhooks/...). The path is encrypted, but the sender isn't: a
// program that is neither Discord nor a browser talking to Discord is treated as a stealer. Its
// connection is cut, Windows Firewall blocks the program from the internet, and the dashboard
// lists it. Runs in the service, so it works whether or not the phone is connected.

var discordNames = []string{"discord.com", "discordapp.com", "ptb.discord.com", "canary.discord.com", "discordapp.net"}

// Programs allowed to talk to Discord: Discord itself and browsers (webhooks from a web page can't
// read your files). Lowercase image names.
var discordAllowed = map[string]bool{
	"discord.exe": true, "discordptb.exe": true, "discordcanary.exe": true, "chrome.exe": true, "msedge.exe": true,
	"firefox.exe": true, "brave.exe": true, "opera.exe": true, "vivaldi.exe": true, "arc.exe": true,
	"msedgewebview2.exe": true, "nexs.exe": true, "nexs-tun.exe": true, "librewolf.exe": true, "waterfox.exe": true,
	"floorp.exe": true, "zen.exe": true, "thorium.exe": true, "yandex.exe": true,
}

var (
	guardMu   sync.Mutex
	stopped   = map[string]bool{} // programs already blocked
	setTCP    = windows.NewLazySystemDLL("iphlpapi.dll").NewProc("SetTcpEntry")
	discordIP = map[[4]byte]bool{}
)

func discordGuard() {
	// Undo blocks an older NexS put on installed programs or Discord itself.
	sh("powershell", "-NoProfile", "-Command", `Get-NetFirewallRule -DisplayName 'NexS bloque*' | Where-Object { $p = (Get-NetFirewallApplicationFilter -AssociatedNetFirewallRule $_).Program; $p -like "$env:SystemRoot\*" -or $p -like "$env:ProgramFiles*" -or $p -like '*\Discord*' } | Remove-NetFirewallRule`)
	refreshed := time.Time{}
	for range time.Tick(250 * time.Millisecond) { // ~0.1 ms per scan; catches even short uploads
		if time.Since(refreshed) > 5*time.Minute {
			ips := map[[4]byte]bool{}
			for _, name := range discordNames {
				addrs, _ := net.LookupIP(name)
				for _, a := range addrs {
					if v4 := a.To4(); v4 != nil {
						ips[[4]byte(v4)] = true
					}
				}
			}
			if len(ips) > 0 {
				guardMu.Lock()
				discordIP = ips
				guardMu.Unlock()
				refreshed = time.Now()
			}
		}
		checkConnections()
	}
}

func checkConnections() {
	var size uint32
	getTCPTable.Call(0, uintptr(unsafe.Pointer(&size)), 0, 2, 4, 0) // AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS
	if size < 4 {
		return
	}
	buf := make([]byte, size)
	if r, _, _ := getTCPTable.Call(uintptr(unsafe.Pointer(&buf[0])), uintptr(unsafe.Pointer(&size)), 0, 2, 4, 0); r != 0 {
		return
	}
	guardMu.Lock()
	ips := discordIP
	guardMu.Unlock()
	count := binary.LittleEndian.Uint32(buf)
	for i := uint32(0); i < count && int(4+i*24+24) <= len(buf); i++ {
		row := buf[4+i*24 : 4+i*24+24]
		var remote [4]byte
		copy(remote[:], row[12:16])
		if !ips[remote] || binary.BigEndian.Uint16(row[16:]) != 443 {
			continue
		}
		pid := binary.LittleEndian.Uint32(row[20:])
		path := imagePath(pid)
		if path == "" || discordAllowed[strings.ToLower(filepath.Base(path))] || trusted(path) {
			continue
		}
		stopStealer(path, row)
	}
}

func imagePath(pid uint32) string {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	if err != nil {
		return ""
	}
	defer windows.CloseHandle(h)
	buf := make([]uint16, windows.MAX_LONG_PATH)
	size := uint32(len(buf))
	if windows.QueryFullProcessImageName(h, 0, &buf[0], &size) != nil {
		return ""
	}
	return windows.UTF16ToString(buf[:size])
}

func stopStealer(path string, row []byte) {
	// Cut this connection now (MIB_TCPROW with state DELETE_TCB).
	var entry [20]byte
	binary.LittleEndian.PutUint32(entry[0:], 12)
	copy(entry[4:20], row[4:20])
	setTCP.Call(uintptr(unsafe.Pointer(&entry[0])))

	guardMu.Lock()
	first := !stopped[path]
	stopped[path] = true
	guardMu.Unlock()
	if !first {
		return
	}
	name := filepath.Base(path)
	sh("netsh", "advfirewall", "firewall", "add", "rule", "name=NexS bloqueó (webhook de Discord): "+name,
		"dir=out", "action=block", "program="+path, "enable=yes")
	stats.webhooks.Add(1)
	stats.mu.Lock()
	stats.recent = append(stats.recent, blockEvent{Name: name + " (" + path + ")", Reason: "envío de datos a Discord", Time: time.Now().Unix()})
	if len(stats.recent) > 50 {
		stats.recent = stats.recent[len(stats.recent)-50:]
	}
	stats.mu.Unlock()
}

// Stealers run from folders anyone can write to (Downloads, Temp, AppData…). Installed programs
// (Windows, Program Files) and everything in Discord's own folders are never touched.
func trusted(path string) bool {
	lower := strings.ToLower(path)
	for _, dir := range []string{os.Getenv("SystemRoot"), os.Getenv("ProgramFiles"), os.Getenv("ProgramFiles(x86)"), os.Getenv("ProgramW6432")} {
		if dir != "" && strings.HasPrefix(lower, strings.ToLower(dir)+`\`) {
			return true
		}
	}
	return strings.Contains(lower, `\discord`) || strings.Contains(lower, `\vesktop`) || strings.Contains(lower, `\betterdiscord`)
}
