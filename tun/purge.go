package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"time"

	"golang.org/x/sys/windows/registry"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
)

// purge is the uninstaller's elevated half: the service and everything it changed in Windows.
// Firewall rules that blocked a program for stealing data stay: removing them would let it talk again.
func purge() error {
	waitStopped()
	err := uninstall()
	dnsPolicy(false)
	wifiFullPower(false)
	dir := filepath.Join(os.Getenv("ProgramData"), "NexS")
	data, _ := os.ReadFile(filepath.Join(dir, "windows.json"))
	for path, values := range policiesOn(data) {
		deleteValues(path, values)
	}
	if _, serr := os.Stat(filepath.Join(dir, "usb-bloqueo")); serr == nil {
		deleteValues(usbPolicyKey, []string{"Deny_Execute"})
	}
	flag, _ := os.ReadFile(filepath.Join(dir, "acortadores"))
	forgetCA(string(flag))
	if rerr := os.RemoveAll(dir); err == nil {
		err = rerr
	}
	return err
}

func waitStopped() {
	m, err := mgr.Connect()
	if err != nil {
		return
	}
	defer m.Disconnect()
	s, err := m.OpenService(serviceName)
	if err != nil {
		return
	}
	defer s.Close()
	s.Control(svc.Stop)
	for i := 0; i < 200; i++ { // routes and DNS go back to Windows while it stops
		if st, err := s.Query(); err != nil || st.State == svc.Stopped {
			return
		}
		time.Sleep(100 * time.Millisecond)
	}
}

// policiesOn lists the registry values of the tweaks NexS turned on. A tweak it never turned on may be
// the user's or the company's, so it is left alone.
func policiesOn(windowsJSON []byte) map[string][]string {
	var wanted map[string]bool
	json.Unmarshal(windowsJSON, &wanted)
	found := map[string][]string{}
	for name, t := range tweaks {
		if wanted[name] {
			for value := range t.values {
				found[t.path] = append(found[t.path], value)
			}
		}
	}
	return found
}

func deleteValues(path string, values []string) {
	k, err := registry.OpenKey(registry.LOCAL_MACHINE, path, registry.SET_VALUE)
	if err != nil {
		return
	}
	defer k.Close()
	for _, v := range values {
		k.DeleteValue(v)
	}
}

// validThumbprint guards forgetCA: the flag file is writable by users and ends up in a registry path.
func validThumbprint(s string) bool {
	return len(s) == 40 && strings.Trim(strings.ToUpper(s), "0123456789ABCDEF") == ""
}

// forgetCA removes the shortener certificate from every signed-in user's trusted roots. Done here
// because Windows would stop the uninstaller with a dialog if the user's own process did it.
func forgetCA(thumbprint string) {
	thumbprint = strings.TrimSpace(thumbprint)
	if !validThumbprint(thumbprint) {
		return
	}
	users, err := registry.USERS.ReadSubKeyNames(-1)
	if err != nil {
		return
	}
	for _, sid := range users {
		registry.DeleteKey(registry.USERS, sid+`\Software\Microsoft\SystemCertificates\Root\Certificates\`+strings.ToUpper(thumbprint))
	}
}
