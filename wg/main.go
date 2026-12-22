// nexs-wg runs on the phone: a userspace WireGuard tunnel (no VpnService, no root) behind a local
// SOCKS5 listener. NexS's proxies send only what the user chose (some PC apps, some sites) to it;
// everything else keeps using the phone's networks directly.
//
// Usage: libnexswg.so <port>, with the wg-quick .conf on stdin (never in argv: ps would show it),
// followed by a "[NexS-End]" line.
package main

import (
	"bufio"
	"context"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"fmt"
	"io"
	"net"
	"net/netip"
	"os"
	"strconv"
	"strings"
	"time"

	"golang.zx2c4.com/wireguard/conn"
	"golang.zx2c4.com/wireguard/device"
	"golang.zx2c4.com/wireguard/tun/netstack"
)

// endMark ends the config on stdin; stdin then stays open, and its end means the app is gone.
const endMark = "[NexS-End]"

type config struct {
	addrs, dns []netip.Addr
	ipc        string // wireguard-go UAPI text
}

// parse reads a wg-quick file. Only the keys a VPN provider's config uses; the rest is ignored.
func parse(scan *bufio.Scanner) (config, error) {
	var c config
	var ipc strings.Builder
	section := ""
	key := func(b64 string) (string, error) {
		raw, err := base64.StdEncoding.DecodeString(strings.TrimSpace(b64))
		if err != nil || len(raw) != 32 {
			return "", fmt.Errorf("clave no válida")
		}
		return hex.EncodeToString(raw), nil
	}
	for scan.Scan() {
		line := strings.TrimSpace(scan.Text())
		if line == endMark {
			break
		}
		if i := strings.IndexByte(line, '#'); i >= 0 {
			line = strings.TrimSpace(line[:i])
		}
		if line == "" {
			continue
		}
		if strings.HasPrefix(line, "[") {
			section = strings.ToLower(strings.Trim(line, "[]"))
			continue
		}
		name, value, ok := strings.Cut(line, "=")
		if !ok {
			continue
		}
		name, value = strings.ToLower(strings.TrimSpace(name)), strings.TrimSpace(value)
		switch section + "." + name {
		case "interface.privatekey":
			k, err := key(value)
			if err != nil {
				return c, err
			}
			fmt.Fprintf(&ipc, "private_key=%s\n", k)
		case "interface.address", "interface.dns":
			for _, part := range strings.Split(value, ",") {
				part = strings.TrimSpace(part)
				if p, err := netip.ParsePrefix(part); err == nil {
					c.addrs = append(c.addrs, p.Addr())
				} else if a, err := netip.ParseAddr(part); err == nil {
					if name == "dns" {
						c.dns = append(c.dns, a)
					} else {
						c.addrs = append(c.addrs, a)
					}
				}
			}
		case "peer.publickey":
			k, err := key(value)
			if err != nil {
				return c, err
			}
			fmt.Fprintf(&ipc, "public_key=%s\n", k)
		case "peer.presharedkey":
			if k, err := key(value); err == nil {
				fmt.Fprintf(&ipc, "preshared_key=%s\n", k)
			}
		case "peer.endpoint":
			ap, err := netip.ParseAddrPort(value)
			if err != nil {
				host, port, splitErr := net.SplitHostPort(value)
				if splitErr != nil {
					return c, fmt.Errorf("endpoint no válido")
				}
				ips, lookErr := net.LookupIP(host)
				if lookErr != nil || len(ips) == 0 {
					return c, fmt.Errorf("no se pudo resolver %s", host)
				}
				n, _ := strconv.Atoi(port)
				a, _ := netip.AddrFromSlice(ips[0])
				ap = netip.AddrPortFrom(a.Unmap(), uint16(n))
			}
			fmt.Fprintf(&ipc, "endpoint=%s\n", ap)
		case "peer.allowedips":
			for _, part := range strings.Split(value, ",") {
				fmt.Fprintf(&ipc, "allowed_ip=%s\n", strings.TrimSpace(part))
			}
		case "peer.persistentkeepalive":
			fmt.Fprintf(&ipc, "persistent_keepalive_interval=%s\n", value)
		}
	}
	if len(c.addrs) == 0 || !strings.Contains(ipc.String(), "public_key=") || !strings.Contains(ipc.String(), "private_key=") {
		return c, fmt.Errorf("faltan datos en la configuración")
	}
	if len(c.dns) == 0 {
		c.dns = []netip.Addr{netip.MustParseAddr("1.1.1.1")}
	}
	c.ipc = ipc.String()
	return c, nil
}

func main() {
	if len(os.Args) != 2 {
		fmt.Println("uso: nexs-wg <puerto> < wg.conf")
		os.Exit(2)
	}
	scan := bufio.NewScanner(os.Stdin)
	c, err := parse(scan)
	if err != nil {
		fmt.Println("error:", err)
		os.Exit(1)
	}
	tdev, tnet, err := netstack.CreateNetTUN(c.addrs, c.dns, 1280) // 1280: fits inside any mobile network
	if err != nil {
		fmt.Println("error:", err)
		os.Exit(1)
	}
	dev := device.NewDevice(tdev, conn.NewDefaultBind(), device.NewLogger(device.LogLevelSilent, ""))
	if err := dev.IpcSet(c.ipc); err != nil {
		fmt.Println("error:", err)
		os.Exit(1)
	}
	if err := dev.Up(); err != nil {
		fmt.Println("error:", err)
		os.Exit(1)
	}
	ln, err := net.Listen("tcp", "127.0.0.1:"+os.Args[1])
	if err != nil {
		fmt.Println("error:", err)
		os.Exit(1)
	}
	fmt.Println("ready")
	go health(dev)
	go func() { // the app's end closes our stdin: leave with it, freeing the port
		for scan.Scan() {
		}
		os.Exit(0)
	}()
	for {
		client, err := ln.Accept()
		if err != nil {
			return
		}
		go serve(client, tnet)
	}
}

// health reports every 5 s whether the server answers: WireGuard re-handshakes at least every
// 2 minutes while in use, so no handshake for 3 minutes means the server or the path is down.
func health(dev *device.Device) {
	last := ""
	for range time.Tick(5 * time.Second) {
		state := "stale"
		if text, err := dev.IpcGet(); err == nil {
			for _, line := range strings.Split(text, "\n") {
				if sec, ok := strings.CutPrefix(line, "last_handshake_time_sec="); ok {
					if n, _ := strconv.ParseInt(sec, 10, 64); n > 0 && time.Since(time.Unix(n, 0)) < 3*time.Minute {
						state = "ok"
					} else if n == 0 {
						state = "ready" // no traffic yet: nothing to judge
					}
				}
			}
		}
		if state != last {
			fmt.Println(state)
			last = state
		}
	}
}

// serve is a minimal SOCKS5 CONNECT (no auth). Names resolve through the VPN's own DNS.
func serve(client net.Conn, tnet *netstack.Net) {
	defer client.Close()
	client.SetDeadline(time.Now().Add(15 * time.Second))
	head := make([]byte, 262)
	if _, err := io.ReadFull(client, head[:2]); err != nil || head[0] != 5 {
		return
	}
	if _, err := io.ReadFull(client, head[:head[1]]); err != nil {
		return
	}
	client.Write([]byte{5, 0})
	if _, err := io.ReadFull(client, head[:4]); err != nil || head[0] != 5 || (head[1] != 1 && head[1] != 0x86 && head[1] != pingCmd) {
		client.Write([]byte{5, 7, 0, 1, 0, 0, 0, 0, 0, 0})
		return
	}
	udp := head[1] == 0x86
	ping := head[1] == pingCmd
	var host string
	switch head[3] {
	case 1:
		io.ReadFull(client, head[:4])
		host = net.IP(head[:4]).String()
	case 4:
		io.ReadFull(client, head[:16])
		host = net.IP(head[:16]).String()
	case 3:
		io.ReadFull(client, head[:1])
		n := int(head[0])
		io.ReadFull(client, head[:n])
		host = string(head[:n])
	default:
		return
	}
	if _, err := io.ReadFull(client, head[:2]); err != nil {
		return
	}
	port := binary.BigEndian.Uint16(head[:2])
	if ping { // round trip to the host through the tunnel, in the reply's port field (0 = no answer)
		ms := pingVia(tnet, host)
		code := byte(0)
		if ms == 0 {
			code = 4
		}
		client.Write([]byte{5, code, 0, 1, 0, 0, 0, 0, byte(ms >> 8), byte(ms)})
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	network := "tcp"
	if udp {
		if net.ParseIP(host).To4() == nil || port == 0 {
			cancel()
			return
		}
		network = "udp4"
	}
	up, err := tnet.DialContext(ctx, network, net.JoinHostPort(host, strconv.Itoa(int(port))))
	cancel()
	if err != nil {
		client.Write([]byte{5, 5, 0, 1, 0, 0, 0, 0, 0, 0})
		return
	}
	defer up.Close()
	client.Write([]byte{5, 0, 0, 1, 0, 0, 0, 0, 0, 0})
	client.SetDeadline(time.Time{})
	if udp {
		relayDatagrams(client, up, net.ParseIP(host).To4(), port)
		return
	}
	go func() {
		io.Copy(up, client)
		up.Close()
	}()
	io.Copy(client, up)
}

// One connected WireGuard socket per game flow. Retain datagram boundaries and
// reject any frame for a destination other than the authenticated flow's peer.
func relayDatagrams(client, up net.Conn, ip net.IP, port uint16) {
	defer client.Close()
	defer up.Close()
	go func() {
		defer up.Close()
		frame := make([]byte, 65535+8)
		for {
			if _, err := io.ReadFull(client, frame[:8]); err != nil {
				return
			}
			n := int(binary.BigEndian.Uint16(frame))
			if n > 65507 || !ip.Equal(net.IP(frame[2:6])) || binary.BigEndian.Uint16(frame[6:]) != port {
				return
			}
			if _, err := io.ReadFull(client, frame[8:8+n]); err != nil {
				return
			}
			if _, err := up.Write(frame[8 : 8+n]); err != nil {
				return
			}
		}
	}()
	frame := make([]byte, 65535+8)
	copy(frame[2:6], ip)
	binary.BigEndian.PutUint16(frame[6:], port)
	for {
		n, err := up.Read(frame[8:])
		if err != nil {
			return
		}
		binary.BigEndian.PutUint16(frame, uint16(n))
		if _, err := client.Write(frame[:8+n]); err != nil {
			return
		}
	}
}

const pingCmd = 0x84

// pingVia sends one ICMP echo through the WireGuard tunnel: what a game's packets would see
// going by the VPN instead of the phone's own network. Milliseconds, 0 if no answer in 1.5 s.
func pingVia(tnet *netstack.Net, host string) int {
	ip := net.ParseIP(host).To4()
	if ip == nil {
		return 0
	}
	c, err := tnet.Dial("ping4", ip.String())
	if err != nil {
		return 0
	}
	defer c.Close()
	echo := []byte{8, 0, 0, 0, 0x4e, 0x58, 0, 1, 'N', 'e', 'x', 'S'} // type 8 echo, id "NX", seq 1
	sum := 0
	for i := 0; i < len(echo); i += 2 {
		sum += int(echo[i])<<8 | int(echo[i+1])
	}
	for sum > 0xffff {
		sum = sum>>16 + sum&0xffff
	}
	binary.BigEndian.PutUint16(echo[2:], ^uint16(sum))
	c.SetDeadline(time.Now().Add(1500 * time.Millisecond))
	start := time.Now()
	if _, err := c.Write(echo); err != nil {
		return 0
	}
	reply := make([]byte, 1500)
	for {
		n, err := c.Read(reply)
		if err != nil {
			return 0
		}
		if n >= 8 && reply[0] == 0 { // echo reply
			return max(1, min(65535, int(time.Since(start).Milliseconds())))
		}
	}
}
