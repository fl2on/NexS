// nexs-tun: system-wide mode for NexS. A Wintun adapter captures all IPv4 traffic,
// a userland TCP/IP stack (gVisor) ends each TCP flow and re-opens it through the NexS SOCKS5 link
// on loopback. DNS is answered here, over TCP through the link, by the fastest public resolver.
// UDP uses a separate framed stream per flow. IPv6 is refused at the SYN so
// apps use IPv4 at once and nothing leaks around the phone.
//
// Runs as the Windows service "NexS" (installed once, elevated), so the adapter is always there
// and NexS never asks for administrator rights again. Routes, DNS and the IPv6
// block exist only while NexS.exe (from this folder) listens on its SOCKS port.
//
// Usage (elevated): nexs-tun install <socks port> | nexs-tun uninstall
package main

import (
	"bufio"
	"context"
	"encoding/binary"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
	wun "golang.zx2c4.com/wireguard/tun"
	"gvisor.dev/gvisor/pkg/buffer"
	"gvisor.dev/gvisor/pkg/tcpip"
	"gvisor.dev/gvisor/pkg/tcpip/adapters/gonet"
	"gvisor.dev/gvisor/pkg/tcpip/header"
	"gvisor.dev/gvisor/pkg/tcpip/link/channel"
	"gvisor.dev/gvisor/pkg/tcpip/network/ipv4"
	"gvisor.dev/gvisor/pkg/tcpip/network/ipv6"
	"gvisor.dev/gvisor/pkg/tcpip/stack"
	"gvisor.dev/gvisor/pkg/tcpip/transport/tcp"
	"gvisor.dev/gvisor/pkg/tcpip/transport/udp"
	"gvisor.dev/gvisor/pkg/waiter"
)

const (
	serviceName = "NexS"
	adapterName = "NexS"
	defaultMTU  = 9000 // traffic never leaves the PC; big packets cost far less CPU
	// fixed subnet in the RFC 2544 benchmark range; pick a free /24 if it ever clashes.
	tunAddr = "198.18.77.1"
	dnsAddr = "198.18.77.53"
	tunIP6  = "fd6e:6578:7300::1" // ULA: Windows then prefers IPv4, and we refuse IPv6 anyway
)

var socksPort int
var mtu = defaultMTU

func main() {
	var err error
	switch {
	case len(os.Args) == 3 && os.Args[1] == "install":
		err = install(os.Args[2])
	case len(os.Args) == 2 && os.Args[1] == "uninstall":
		err = uninstall()
	case len(os.Args) == 2 && os.Args[1] == "purge": // NexS.msi is being uninstalled
		err = purge()
	case len(os.Args) == 3 && os.Args[1] == "service":
		port, perr := strconv.Atoi(os.Args[2])
		if perr != nil || port < 1 || port > 65535 {
			os.Exit(2)
		}
		socksPort = port
		err = svc.Run(serviceName, service{})
	default:
		fmt.Fprintln(os.Stderr, "usage: nexs-tun install <socks port> | uninstall")
		os.Exit(2)
	}
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}

func install(port string) error {
	if p, err := strconv.Atoi(port); err != nil || p < 1 || p > 65535 {
		return fmt.Errorf("bad port")
	}
	exe, err := os.Executable()
	if err != nil {
		return err
	}
	m, err := mgr.Connect()
	if err != nil {
		return err
	}
	defer m.Disconnect()
	config := mgr.Config{
		DisplayName: "NexS · adaptador de red",
		Description: "Adaptador NexS: lleva todo el tráfico de Windows por el móvil mientras NexS está conectado.",
		StartType:   mgr.StartAutomatic,
	}
	s, err := m.OpenService(serviceName)
	if err == nil { // reinstall: new folder or port
		s.Control(svc.Stop)
		for i := 0; i < 50; i++ {
			if st, _ := s.Query(); st.State == svc.Stopped {
				break
			}
			time.Sleep(100 * time.Millisecond)
		}
		current, cerr := s.Config() // UpdateConfig needs every field (a zero ServiceType is rejected)
		if cerr != nil {
			s.Close()
			return cerr
		}
		current.BinaryPathName = `"` + exe + `" service ` + port
		current.DisplayName, current.Description, current.StartType = config.DisplayName, config.Description, config.StartType
		if err = s.UpdateConfig(current); err != nil {
			s.Close()
			return err
		}
	} else if s, err = m.CreateService(serviceName, exe, config, "service", port); err != nil {
		return err
	}
	defer s.Close()
	// Let the signed-in user start and stop it (not change it), so NexS restarts the adapter without UAC.
	sh("sc", "sdset", serviceName, "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWRPWPDTLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)")
	s.SetRecoveryActions([]mgr.RecoveryAction{{Type: mgr.ServiceRestart, Delay: 2 * time.Second}}, 60)
	s.SetRecoveryActionsOnNonCrashFailures(true) // also restart after a clean error exit (self-update)
	return s.Start()
}

func uninstall() error {
	m, err := mgr.Connect()
	if err != nil {
		return err
	}
	defer m.Disconnect()
	s, err := m.OpenService(serviceName)
	if err != nil {
		return nil
	}
	defer s.Close()
	s.Control(svc.Stop)
	return s.Delete()
}

type service struct{}

func (service) Execute(_ []string, requests <-chan svc.ChangeRequest, status chan<- svc.Status) (bool, uint32) {
	status <- svc.Status{State: svc.StartPending}
	if m, err := mgr.Connect(); err == nil { // older installs lack this: restart after a self-update exit
		if self, err := m.OpenService(serviceName); err == nil {
			self.SetRecoveryActionsOnNonCrashFailures(true)
			self.Close()
		}
		m.Disconnect()
	}
	go writeStats()
	go discordGuard() // independent of the phone link
	go mergeLoop()
	go func() { learnMu.Lock(); loadMemory(); learnMu.Unlock() }() // drops plain site names left by older versions
	stop := make(chan struct{})
	done := make(chan error, 1)
	go func() { done <- run(stop) }()
	status <- svc.Status{State: svc.Running, Accepts: svc.AcceptStop | svc.AcceptShutdown}
	for {
		select {
		case err := <-done:
			if err != nil {
				return true, 1 // recovery restarts us
			}
			return false, 0
		case r := <-requests:
			switch r.Cmd {
			case svc.Interrogate:
				status <- r.CurrentStatus
			case svc.Stop, svc.Shutdown:
				status <- svc.Status{State: svc.StopPending}
				close(stop)
				<-done
				return false, 0
			}
		}
	}
}

func run(stop <-chan struct{}) error {
	loadMobileProfile()
	wun.WintunTunnelType = "NexS"
	guid, _ := windows.GUIDFromString("{6b3f2a8c-4e1d-4c7a-9f20-5a8e1c3d7b64}") // one network profile, not a new one per run
	dev, err := wun.CreateTUNWithRequestedGUID(adapterName, &guid, mtu)
	if err != nil {
		return fmt.Errorf("adapter: %w", err)
	}
	defer dev.Close()
	idx, err := configure()
	if err != nil {
		return err
	}
	dnsPolicy(false) // a rule left by a crash would send DNS to an adapter that is not routed
	failed := make(chan struct{}, 2)
	ctx, cancel := context.WithCancel(context.Background())
	s := newStack(ctx, dev, failed)
	defer s.Close()
	defer cancel()
	go rateWatch()
	go loadCA() // leaves nexs-ca.cer for the app; nothing is intercepted until the user trusts it
	go dnsProbe(func() bool { return owned(socksPort) })
	go prefetchLoop(func() bool { return owned(socksPort) })

	// When the phone goes away Windows falls back to its normal routes.
	routed := false
	var releaseDNS func()
	var stopAir context.CancelFunc
	clearDNS := func() {
		if stopAir != nil {
			stopAir()
			stopAir = nil
		}
		dnsLinks.reset()
		if releaseDNS != nil {
			releaseDNS()
			releaseDNS = nil
		}
		dnsGuardActive.Store(false)
		dnsGuardError.Store(nil)
	}
	defer clearDNS()
	defer func() {
		if routed {
			setRoutes(idx, false)
		}
	}()
	exe, _ := os.Executable()
	built, _ := os.Stat(exe)
	tick := time.NewTicker(time.Second)
	defer tick.Stop()
	for {
		select {
		case <-stop:
			return nil
		case <-failed:
			return fmt.Errorf("adapter packet worker stopped")
		case <-tick.C:
		}
		// A new nexs-tun.exe was copied in (old one renamed): exit as failed so Windows restarts us on it.
		if now, err := os.Stat(exe); !routed && err == nil && built != nil && !now.ModTime().Equal(built.ModTime()) {
			return fmt.Errorf("updated")
		}
		up := owned(socksPort)
		if up && releaseDNS == nil {
			guard, err := openDNSGuard(dev.(*wun.NativeTun).LUID())
			if err != nil {
				msg := err.Error()
				dnsGuardError.Store(&msg)
			} else {
				releaseDNS = func() { guard.Close() }
				dnsGuardError.Store(nil)
				dnsGuardActive.Store(true)
			}
		}
		if up != routed {
			if !up {
				setRoutes(idx, false)
				routed = false
				clearDNS()
			} else if setRoutes(idx, true) == nil {
				routed = true
				stopAir = startAir(ctx)
			} else {
				clearDNS()
				// A partial route table can make half the Internet unreachable.
				select {
				case <-stop:
					return nil
				case <-time.After(5 * time.Second):
				}
			}
		}
	}
}

// ---- adapter setup ----

func configure() (string, error) {
	var ifc *net.Interface
	for try := 0; ; try++ {
		var err error
		if ifc, err = net.InterfaceByName(adapterName); err == nil {
			break
		}
		if try > 100 {
			return "", fmt.Errorf("adapter did not appear: %w", err)
		}
		time.Sleep(50 * time.Millisecond)
	}
	idx := strconv.Itoa(ifc.Index)
	// Windows sometimes drops an address set the moment the adapter appears; retry until it sticks.
	for try := 0; !hasAddr(ifc, tunAddr); try++ {
		if try > 20 {
			return "", fmt.Errorf("adapter did not keep its address")
		}
		if try%4 == 0 {
			sh("netsh", "interface", "ipv4", "set", "address", "name="+idx, "source=static",
				"address="+tunAddr, "mask=255.255.255.0", "store=active")
		}
		time.Sleep(250 * time.Millisecond)
	}
	if err := sh("netsh", "interface", "ipv4", "set", "subinterface", "interface="+idx, "mtu="+strconv.Itoa(mtu), "store=active"); err != nil && mobile.Enabled {
		return "", err
	}
	sh("netsh", "interface", "ipv4", "set", "interface", "interface="+idx, "metric=1", "store=active")
	sh("netsh", "interface", "ipv6", "add", "address", "interface="+idx, "address="+tunIP6+"/64", "store=active")
	setRoutes(idx, false) // clean up after a crash
	return idx, nil
}

// setRoutes points IPv4, DNS and IPv6 at the adapter, or gives them back to Windows. With the link
// down the adapter holds nothing, so an idle NexS adds no delay to the PC's own network.
func setRoutes(idx string, on bool) error {
	err := applyRoutes(idx, on, sh)
	if err == nil || !on {
		dnsPolicy(on)
	}
	if !on {
		restoreUpdateServices()
	}
	if err == nil || !on {
		wifiFullPower(on)
		wifiSteady(on)
	}
	return err
}

// dnsPolicy sends every name to NexS with one catch-all NRPT rule while the link is up.
// Without it Windows also waits on the other adapters' DNS servers (VirtualBox, Hyper-V,
// unplugged NICs, all blocked by the DNS guard) whenever the answer is "no such name":
// measured 11 s per nonexistent name, 76 ms once only NexS is asked.
// Removed when the link goes down and at every start, so a crash never leaves DNS pointing here.
func dnsPolicy(on bool) error {
	script := "Get-DnsClientNrptRule | ? Comment -eq 'NexS' | Remove-DnsClientNrptRule -Force"
	if on {
		script += "; Add-DnsClientNrptRule -Namespace '.' -NameServers " + dnsAddr + " -Comment NexS"
	}
	return sh("powershell", "-NoProfile", "-NonInteractive", "-Command", script+"; Clear-DnsClientCache")
}

// Only undo routes that this attempt installed. Leave pre-existing routes alone.
func applyRoutes(idx string, on bool, runCommand func(string, ...string) error) error {
	type change struct{ add, remove []string }
	var steps []change
	for _, p := range []string{"::/1", "8000::/1"} {
		steps = append(steps, change{
			[]string{"netsh", "interface", "ipv6", "add", "route", "prefix=" + p, "interface=" + idx, "metric=1", "store=active"},
			[]string{"netsh", "interface", "ipv6", "delete", "route", "prefix=" + p, "interface=" + idx, "store=active"}})
	}
	dns := func(address string) []string {
		return []string{"netsh", "interface", "ipv4", "set", "dnsservers", "name=" + idx, "source=static", "address=" + address, "register=none", "validate=no"}
	}
	steps = append(steps, change{dns(dnsAddr), dns("none")})
	for _, dst := range []string{"0.0.0.0", "128.0.0.0"} {
		steps = append(steps, change{
			[]string{"route", "add", dst, "mask", "128.0.0.0", "0.0.0.0", "metric", "1", "if", idx},
			[]string{"route", "delete", dst, "mask", "128.0.0.0", "0.0.0.0", "if", idx}})
	}
	run := func(cmd []string) error { return runCommand(cmd[0], cmd[1:]...) }
	undo := func(n int) {
		for i := n - 1; i >= 0; i-- {
			run(steps[i].remove)
		}
	}
	if !on {
		undo(len(steps))
		return nil
	}
	for i, step := range steps {
		if err := run(step.add); err != nil {
			undo(i)
			return err
		}
	}
	return nil
}

// Restore settings left by older releases. The mobile filter only affects DNS.
var updateServices = []string{"wuauserv", "UsoSvc", "BITS", "DoSvc"}

func restoreUpdateServices() {
	m, err := mgr.Connect()
	if err != nil {
		return
	}
	defer m.Disconnect()
	saved, _, err := registry.CreateKey(registry.LOCAL_MACHINE, `SYSTEM\CurrentControlSet\Services\NexS\Paused`, registry.ALL_ACCESS)
	if err != nil {
		return
	}
	defer saved.Close()
	for _, name := range updateServices {
		s, err := m.OpenService(name)
		if err != nil {
			continue
		}
		cfg, err := s.Config()
		if err == nil {
			old, _, missing := saved.GetIntegerValue(name)
			if missing == nil && cfg.StartType != mgr.StartDisabled {
				saved.DeleteValue(name)
			} else if missing == nil {
				cfg.StartType = uint32(old)
				if s.UpdateConfig(cfg) == nil {
					saved.DeleteValue(name)
				}
			}
		}
		s.Close()
	}
}

func hasAddr(ifc *net.Interface, ip string) bool {
	addrs, _ := ifc.Addrs()
	for _, a := range addrs {
		if n, ok := a.(*net.IPNet); ok && n.IP.String() == ip {
			return true
		}
	}
	return false
}

// Wi-Fi power saving lets the card doze between packets, which adds 10-100 ms spikes exactly when
// a game sends little. While the link is up the Wi-Fi card runs at maximum performance, on battery
// too; the previous values are kept in a file and put back when the link ends (or at the next start).
const wifiSub, wifiSetting = "19cbb8fa-5279-450e-9fac-8a3d5fedd0c1", "12bbebe6-58d6-4636-95bb-3217ef867c1a"

func wifiFullPower(on bool) {
	saved := filepath.Join(os.Getenv("ProgramData"), "NexS", "wifi-power.txt")
	if on {
		if _, err := os.Stat(saved); err != nil {
			out, err := exec.Command("powercfg", "/q", "SCHEME_CURRENT", wifiSub, wifiSetting).Output()
			values := regexp.MustCompile(`0x([0-9a-fA-F]{8})`).FindAllStringSubmatch(string(out), -1)
			if err != nil || len(values) < 2 {
				return
			}
			os.MkdirAll(filepath.Dir(saved), 0o755)
			os.WriteFile(saved, []byte(values[0][1]+" "+values[1][1]), 0o644)
		}
		sh("powercfg", "/setacvalueindex", "SCHEME_CURRENT", wifiSub, wifiSetting, "0")
		sh("powercfg", "/setdcvalueindex", "SCHEME_CURRENT", wifiSub, wifiSetting, "0")
	} else {
		data, err := os.ReadFile(saved)
		parts := strings.Fields(string(data))
		if err != nil || len(parts) != 2 {
			return
		}
		ac, _ := strconv.ParseUint(parts[0], 16, 32)
		dc, _ := strconv.ParseUint(parts[1], 16, 32)
		sh("powercfg", "/setacvalueindex", "SCHEME_CURRENT", wifiSub, wifiSetting, strconv.FormatUint(ac, 10))
		sh("powercfg", "/setdcvalueindex", "SCHEME_CURRENT", wifiSub, wifiSetting, strconv.FormatUint(dc, 10))
		os.Remove(saved)
	}
	sh("powercfg", "/setactive", "SCHEME_CURRENT")
}

func sh(name string, args ...string) error {
	ctx, cancel := context.WithTimeout(context.Background(), 8*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, name, args...)
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	if out, err := cmd.CombinedOutput(); err != nil {
		return fmt.Errorf("%s: %v: %s", name, err, out)
	}
	return nil
}

var getTCPTable = windows.NewLazySystemDLL("iphlpapi.dll").NewProc("GetExtendedTcpTable")

// listenerPid returns the process listening on 127.0.0.1:port, or 0. Reads the table instead of connecting,
// so the check never opens a tunnel to the phone.
func listenerPid(port int) uint32 {
	var size uint32
	getTCPTable.Call(0, uintptr(unsafe.Pointer(&size)), 0, 2, 3, 0) // AF_INET, TCP_TABLE_OWNER_PID_LISTENER
	if size < 4 {
		return 0
	}
	buf := make([]byte, size)
	if r, _, _ := getTCPTable.Call(uintptr(unsafe.Pointer(&buf[0])), uintptr(unsafe.Pointer(&size)), 0, 2, 3, 0); r != 0 {
		return 0
	}
	count := binary.LittleEndian.Uint32(buf)
	for i := uint32(0); i < count && int(4+i*24+24) <= len(buf); i++ {
		row := buf[4+i*24:]
		// state, local addr, local port (network order in the low word), remote addr, remote port, pid
		if binary.LittleEndian.Uint32(row[4:]) == 0x0100007f && int(binary.BigEndian.Uint16(row[8:])) == port {
			return binary.LittleEndian.Uint32(row[20:])
		}
	}
	return 0
}

// owned reports whether NexS.exe from this folder listens on the SOCKS port. Any other program
// on that port gets no traffic.
func owned(port int) bool {
	pid := listenerPid(port)
	if pid == 0 {
		return false
	}
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	if err != nil {
		return false
	}
	defer windows.CloseHandle(h)
	buf := make([]uint16, windows.MAX_LONG_PATH)
	size := uint32(len(buf))
	if windows.QueryFullProcessImageName(h, 0, &buf[0], &size) != nil {
		return false
	}
	exe, _ := os.Executable()
	return strings.EqualFold(windows.UTF16ToString(buf[:size]), filepath.Join(filepath.Dir(exe), "NexS.exe"))
}

// ---- userland stack ----

func newStack(ctx context.Context, dev wun.Device, failed chan<- struct{}) *stack.Stack {
	s := stack.New(stack.Options{
		NetworkProtocols:   []stack.NetworkProtocolFactory{ipv4.NewProtocol, ipv6.NewProtocol},
		TransportProtocols: []stack.TransportProtocolFactory{tcp.NewProtocol, udp.NewProtocol},
	})
	sack := tcpip.TCPSACKEnabled(true)
	s.SetTransportProtocolOption(tcp.ProtocolNumber, &sack)
	moderate := tcpip.TCPModerateReceiveBufferOption(true) // window grows with the link, like Windows' autotuning
	s.SetTransportProtocolOption(tcp.ProtocolNumber, &moderate)
	link := channel.New(1024, uint32(mtu), "")
	s.CreateNIC(1, link)
	s.SetPromiscuousMode(1, true) // accept packets for any destination
	s.SetSpoofing(1, true)        // and answer from that destination
	s.SetRouteTable([]tcpip.Route{
		{Destination: header.IPv4EmptySubnet, NIC: 1},
		{Destination: header.IPv6EmptySubnet, NIC: 1},
	})

	tf := tcp.NewForwarder(s, 0, 1024, func(r *tcp.ForwarderRequest) {
		id := r.ID()
		if id.LocalAddress.Len() != 4 {
			r.Complete(true) // RST at the SYN: Happy Eyeballs moves to IPv4 instantly
			return
		}
		if net.IP(id.LocalAddress.AsSlice()).String() == blockAddr { // a name NexS blocked as dangerous
			if id.LocalPort == 443 && shortOn() { // an IP logger over https: NexS's CA can answer it (a rickroll)
				var wq waiter.Queue
				ep, terr := r.CreateEndpoint(&wq)
				r.Complete(terr != nil)
				if terr == nil {
					go serveShort(gonet.NewTCPConn(&wq, ep), blockAddr, id.RemotePort)
				}
				return
			}
			if id.LocalPort != 80 {
				r.Complete(true) // HTTPS: refused at once (no certificate could show a page)
				return
			}
			var wq waiter.Queue
			ep, terr := r.CreateEndpoint(&wq)
			r.Complete(terr != nil)
			if terr == nil {
				go serveBlockPage(gonet.NewTCPConn(&wq, ep))
			}
			return
		}
		if id.LocalPort == 53 {
			var wq waiter.Queue
			ep, err := r.CreateEndpoint(&wq)
			r.Complete(err != nil)
			if err == nil {
				go mobileDNS(gonet.NewTCPConn(&wq, ep))
			}
			return
		}
		if dst := net.IP(id.LocalAddress.AsSlice()).String(); id.LocalPort == 443 && isShortAddr(dst) {
			var wq waiter.Queue
			ep, terr := r.CreateEndpoint(&wq)
			r.Complete(terr != nil)
			if terr == nil {
				go serveShort(gonet.NewTCPConn(&wq, ep), dst, id.RemotePort)
			}
			return
		}
		// Dial first: the app sees a refused connect instead of a connect followed by a reset.
		// Per-app rules (block, network, priority) need the owner now; with no rules this costs nothing.
		name, rule := "", appRule{}
		if haveRules() || id.LocalPort == 25565 {
			name = gameName(exeName(ownerPid(false, id.RemotePort)), id.LocalPort)
			rule = ruleFor(name)
		}
		if rule.Block {
			r.Complete(true) // RST: the app sees no internet at once
			return
		}
		network := rule.network()
		if isVPNAddr(net.IP(id.LocalAddress.AsSlice()).String()) {
			network = netVPN
		} else if dst := net.IP(id.LocalAddress.AsSlice()); network == 0 && !dst.IsPrivate() && !dst.IsLoopback() && (id.LocalPort == 80 || isLoggerAddr(dst.String())) { // router panels and home devices stay direct
			network = netVPNIfUp // plain-HTTP sites: through the VPN when it is on, so nobody on the way reads them
		}
		if network == 0 && gameViaVPN(net.IP(id.LocalAddress.AsSlice()).String(), time.Now()) {
			network = netVPNIfUp // a game server faster through the VPN; normal route if the VPN is off
		}
		// Advisory only for automatic TCP. Explicit routes, VPN policies and UDP stay intact.
		if network == 0 && rule.Red == "velocidad" && id.LocalPort != 53 {
			network = 5
		}
		dstHost := net.IP(id.LocalAddress.AsSlice()).String()
		path := (*mergePath)(nil)
		if network == 0 && id.LocalPort != 53 && !net.IP(id.LocalAddress.AsSlice()).IsPrivate() {
			path = pickPath() // the PC's own link or the phone, whichever has room
		}
		var up net.Conn
		var err error
		if path != nil && path != phonePath {
			if up, err = path.dial(dstHost, id.LocalPort); err != nil {
				path = phonePath // that link just failed: the phone takes it, the app never notices
			}
		}
		if up == nil {
			up, err = socksVia(1, dstHost, id.LocalPort, network)
			if err != nil && path == phonePath { // phone not linked (yet): the PC's own internet carries it
				phoneDown()
				if other := pickPath(); other != phonePath {
					if up, err = other.dial(dstHost, id.LocalPort); err == nil {
						path = other
					}
				}
			}
		}
		if err != nil {
			r.Complete(true)
			return
		}
		if network == netVPN || network == netVPNIfUp {
			vpnConns.Add(1)
		} else {
			directConns.Add(1)
		}
		var wq waiter.Queue
		ep, terr := r.CreateEndpoint(&wq)
		if terr != nil {
			up.Close()
			r.Complete(true)
			return
		}
		r.Complete(false)
		ep.SocketOptions().SetKeepAlive(true)
		ep.SocketOptions().SetDelayOption(false) // no Nagle: game and chat packets leave at once
		go relay(gonet.NewTCPConn(&wq, ep), up, id.RemotePort, dstHost, name, id.LocalPort, network == netVPN || network == netVPNIfUp, path)
	})
	s.SetTransportProtocolHandler(tcp.ProtocolNumber, tf.HandlePacket)

	uf := udp.NewForwarder(s, func(r *udp.ForwarderRequest) bool {
		id := r.ID()
		if id.LocalAddress.Len() != 4 {
			return false // ICMP unreachable: the app falls back to IPv4
		}
		dst := net.IP(id.LocalAddress.AsSlice()).String()
		name := ""
		rule := appRule{}
		if id.LocalPort != 53 {
			if haveRules() {
				name = exeName(ownerPid(true, id.RemotePort))
				rule = ruleFor(name)
			}
			if rule.Block || id.LocalPort == 443 && isShortAddr(dst) {
				return false
			}
		}
		var wq waiter.Queue
		ep, err := r.CreateEndpoint(&wq)
		if err != nil {
			return false
		}
		app := gonet.NewUDPConn(&wq, ep)
		if id.LocalPort == 53 {
			go serveDNS(app)
		} else {
			// Never block the adapter's receive loop on the phone handshake.
			go func() {
				network := rule.network()
				auto := false
				if isVPNAddr(dst) {
					network = netVPN
				} else if network == 0 && gameViaVPN(dst, time.Now()) {
					network, auto = netVPN, true // this game server answers faster through the VPN
				}
				var stream net.Conn
				var e error
				storage := udpFrames.Get().(*[65535 + 8]byte)
				defer func() { clear(storage[:]); udpFrames.Put(storage) }()
				frame := storage[:]
				copy(frame[2:6], id.LocalAddress.AsSlice())
				binary.BigEndian.PutUint16(frame[6:], id.LocalPort)
				first := -1
				if network == netVPN {
					// Dedicated command: an older phone must reject it, never use a direct socket.
					stream, e = socksVia(udpVPN, dst, id.LocalPort, netVPN)
					if e != nil && auto { // VPN gone since the last ping: the normal route, as if never chosen
						network, e = 0, nil
					}
				}
				if network == 0 {
					if stream = openAir(); stream != nil {
						serveUDP(app, stream, id, name, false, frame, -1)
						return
					}
					// Auto route has no fallback that might replay this first datagram.
					// Queue it behind the SOCKS request in the same authenticated stream.
					app.SetReadDeadline(time.Now().Add(5 * time.Second))
					first, e = app.Read(frame[8:])
					if e == nil {
						binary.BigEndian.PutUint16(frame, uint16(first))
						stream, _, e = socksWithPayload(context.Background(), udpStream, "0.0.0.0", 0, 0, frame[:8+first])
					}
				} else if network != netVPN {
					stream, e = socksVia(udpStream, "0.0.0.0", 0, network)
				}
				if e != nil {
					app.Close()
					return
				}
				serveUDP(app, stream, id, name, network == netVPN, frame, first)
			}()
		}
		return true
	})
	s.SetTransportProtocolHandler(udp.ProtocolNumber, uf.HandlePacket)

	go func() { // adapter -> stack
		defer func() { failed <- struct{}{} }()
		batch := dev.BatchSize()
		bufs, sizes := make([][]byte, batch), make([]int, batch)
		for i := range bufs {
			bufs[i] = make([]byte, 65535)
		}
		for {
			n, err := dev.Read(bufs, sizes, 0)
			if err != nil {
				return
			}
			for i := 0; i < n; i++ {
				if sizes[i] == 0 {
					continue
				}
				if mobile.Enabled && !mobilePacket(bufs[i][:sizes[i]], upload) {
					continue
				}
				proto := ipv4.ProtocolNumber
				if bufs[i][0]>>4 == 6 {
					proto = ipv6.ProtocolNumber
				}
				pkt := stack.NewPacketBuffer(stack.PacketBufferOptions{
					// MakeWithData copies into its own pooled view before the next device read.
					Payload: buffer.MakeWithData(bufs[i][:sizes[i]]),
				})
				link.InjectInbound(proto, pkt)
				pkt.DecRef()
			}
		}
	}()
	go func() { // stack -> adapter
		defer func() { failed <- struct{}{} }()
		for {
			pkt := link.ReadContext(ctx)
			if pkt == nil {
				return
			}
			v := pkt.ToView()
			pkt.DecRef()
			if mobile.Enabled && !mobilePacket(v.AsSlice(), download) {
				v.Release()
				continue
			}
			_, err := dev.Write([][]byte{v.AsSlice()}, 0)
			v.Release()
			if err != nil {
				return
			}
		}
	}()
	return s
}

func relay(app *gonet.TCPConn, up net.Conn, appPort uint16, dst, name string, port uint16, vpn bool, path *mergePath) {
	var moved atomic.Int64
	f := track(false, appPort, dst, &moved, name, port, vpn, func() { app.Close(); up.Close() })
	if path != nil {
		f.pcLink.Store(path != phonePath)
		defer path.carry(&moved)()
	}
	defer f.done.Store(true)
	done := make(chan struct{})
	go func() {
		pump(up, app, f, true)
		up.(*net.TCPConn).CloseWrite()
		close(done)
	}()
	pump(app, up, f, false)
	app.CloseWrite()
	select {
	case <-done:
	case <-time.After(60 * time.Second): // half-closed flows get a minute, then go
	}
	app.Close()
	up.Close()
}

// socksDial opens host:port through NexS's SOCKS5 listener. Greeting and CONNECT share one write,
// which saves a round trip to the phone.
func socksDial(host string, port uint16) (net.Conn, error) { return socksOpen(1, host, port) }

func socksOpen(command byte, host string, port uint16) (net.Conn, error) {
	c, _, err := socksRequest(command, host, port, 0)
	return c, err
}

// socksVia asks the phone for a given network (1 Wi-Fi, 2 mobile data). A phone app older than
// 0.23 refuses that byte, so it retries on automatic: the app never loses its connection.
func socksVia(command byte, host string, port uint16, network byte) (net.Conn, error) {
	c, _, err := socksRequest(command, host, port, network)
	if err != nil && network != 0 && network != netVPN { // VPN traffic never falls back: no IP leak
		c, _, err = socksRequest(command, host, port, 0)
	}
	return c, err
}

// socksRequest also returns the reply's bound port (the ping command puts its milliseconds there).
func socksRequest(command byte, host string, port uint16, network byte) (net.Conn, uint16, error) {
	return socksRequestContext(context.Background(), command, host, port, network)
}

func socksRequestContext(ctx context.Context, command byte, host string, port uint16, network byte) (net.Conn, uint16, error) {
	return socksWithPayload(ctx, command, host, port, network, nil)
}

func socksWithPayload(ctx context.Context, command byte, host string, port uint16, network byte, payload []byte) (net.Conn, uint16, error) {
	dialer := net.Dialer{Timeout: 2 * time.Second}
	c, err := dialer.DialContext(ctx, "tcp", net.JoinHostPort("127.0.0.1", strconv.Itoa(socksPort)))
	if err != nil {
		return nil, 0, err
	}
	stop := context.AfterFunc(ctx, func() { c.Close() })
	defer stop()
	c.(*net.TCPConn).SetNoDelay(true)
	ip := net.ParseIP(host).To4()
	if ip == nil {
		c.Close()
		return nil, 0, fmt.Errorf("IPv4 only")
	}
	req := append([]byte{5, 1, 0, 5, command, network, 1}, ip...)
	req = binary.BigEndian.AppendUint16(req, port)
	req = append(req, payload...)
	c.SetDeadline(time.Now().Add(12 * time.Second))
	reply := make([]byte, 12) // 2 method bytes + 10 bytes of an IPv4 CONNECT reply
	if _, err = c.Write(req); err == nil {
		_, err = io.ReadFull(c, reply)
	}
	if err == nil && (reply[0] != 5 || reply[1] != 0 || reply[2] != 5 || reply[3] != 0 || reply[5] != 1) {
		err = fmt.Errorf("socks refused")
	}
	if err != nil {
		c.Close()
		return nil, 0, err
	}
	c.SetDeadline(time.Time{})
	return c, binary.BigEndian.Uint16(reply[10:]), nil
}

// One exclusive frame per live flow. Return it only after the final Write.
var udpFrames = sync.Pool{New: func() any { return new([65535 + 8]byte) }}

const udpVPN = 0x86
const udpStream = 0x83 // NexS private SOCKS command, see UsbProxy.relayUdp on Android

// serveUDP carries one app UDP flow over a framed stream to the phone:
// [length:2][IPv4:4][port:2][payload] both ways. It marks real-time traffic for the priority engine.
func serveUDP(app *gonet.UDPConn, stream net.Conn, id stack.TransportEndpointID, name string, vpn bool, buf []byte, first int) {
	defer app.Close()
	defer stream.Close()
	dst := id.LocalAddress.AsSlice()
	var moved atomic.Int64
	f := track(true, id.RemotePort, net.IP(dst).String(), &moved, name, id.LocalPort, vpn, func() { app.Close(); stream.Close() })
	defer f.done.Store(true)
	go func() {
		var cadence packetCadence
		reader := bufio.NewReaderSize(stream, 16384)
		var large []byte
		for {
			payload, err := nextDatagram(reader, &large)
			if err != nil {
				app.Close()
				return
			}
			n := len(payload)
			cadence.observe(f, n)
			downlink.moved.Add(int64(n))
			moved.Add(int64(n))
			app.Write(payload) // connected endpoint: replies come from the flow's destination
		}
	}()
	var cadence packetCadence
	if first >= 0 {
		cadence.observe(f, first)
		uplink.moved.Add(int64(first))
		moved.Add(int64(first))
		f.packets.Add(1)
	}
	for {
		app.SetReadDeadline(time.Now().Add(90 * time.Second)) // idle flows end; games keep sending
		n, err := app.Read(buf[8:])
		if err != nil {
			return
		}
		cadence.observe(f, n)
		uplink.moved.Add(int64(n))
		moved.Add(int64(n))
		f.packets.Add(1)
		binary.BigEndian.PutUint16(buf, uint16(n))
		if _, err := stream.Write(buf[:8+n]); err != nil {
			return
		}
	}
}

// The returned slice is valid until the next read. Typical datagrams stay
// in the reader buffer. Allocate separate storage only for large frames.
func nextDatagram(r *bufio.Reader, large *[]byte) ([]byte, error) {
	var header [8]byte
	if _, err := io.ReadFull(r, header[:]); err != nil {
		return nil, err
	}
	n := int(binary.BigEndian.Uint16(header[:]))
	if n <= r.Size() {
		b, err := r.Peek(n)
		if err != nil {
			return nil, err
		}
		_, err = r.Discard(n)
		return b, err
	}
	if cap(*large) < n {
		*large = make([]byte, n)
	}
	b := (*large)[:n]
	_, err := io.ReadFull(r, b)
	return b, err
}
