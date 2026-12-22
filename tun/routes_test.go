package main

import (
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestRoutesRecover(t *testing.T) {
	var commands []string
	failAt := -1
	run := func(name string, args ...string) error {
		commands = append(commands, name+" "+strings.Join(args, " "))
		if len(commands) == failAt {
			return errors.New("simulated network error")
		}
		return nil
	}
	if err := applyRoutes("17", true, run); err != nil || len(commands) != 5 {
		t.Fatal(commands)
	}
	commands = nil
	applyRoutes("17", false, run)
	cleanup := commands
	for i := 1; i <= 5; i++ {
		commands = nil
		failAt = i
		if err := applyRoutes("17", true, run); err == nil {
			t.Fatal("missed failure", i)
		}
		if fmt.Sprint(commands[i:]) != fmt.Sprint(cleanup[6-i:]) {
			t.Fatal(i, commands)
		}
	}
}

func TestMobileConfig(t *testing.T) {
	old, m, u, d := mobile, mtu, upload, download
	defer func() { mobile, mtu, upload, download = old, m, u, d }()
	root := t.TempDir()
	t.Setenv("ProgramData", root)
	dir := filepath.Join(root, "NexS")
	if err := os.Mkdir(dir, 0700); err != nil {
		t.Fatal(err)
	}
	for _, test := range []struct {
		cfg     string
		wantMTU int
		limited bool
	}{
		{"{", 9000, false},
		{`{"Enabled":true,"MTU":500}`, 9000, false},
		{`{"Enabled":true,"Mbps":-1}`, 9000, false},
		{`{"Enabled":false}`, 9000, false},
		{`{"Enabled":true}`, 1420, false},
		{`{"Enabled":true,"MTU":1280,"Mbps":10}`, 1280, true},
	} {
		mobile, mtu, upload, download = mobileProfile{}, defaultMTU, nil, nil
		if err := os.WriteFile(filepath.Join(dir, "mobile.json"), []byte(test.cfg), 0600); err != nil {
			t.Fatal(err)
		}
		loadMobileProfile()
		if mtu != test.wantMTU || (upload != nil) != test.limited || (download != nil) != test.limited || mobile.Enabled != (mtu != defaultMTU) {
			t.Fatal(test)
		}
		if test.limited && (upload == download || upload.Limit() != 1250000 || download.Limit() != 1250000) {
			t.Fatal("rate")
		}
	}
}
