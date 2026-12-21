package main

import "testing"

func TestPurgeOnlyTouchesWhatNexSTurnedOn(t *testing.T) {
	got := policiesOn([]byte(`{"telemetry":true,"ads":false,"unknown":true}`))
	if len(got) != 1 || len(got[tweaks["telemetry"].path]) != len(tweaks["telemetry"].values) {
		t.Fatalf("got %v", got)
	}
	if len(policiesOn(nil)) != 0 || len(policiesOn([]byte("roto"))) != 0 {
		t.Fatal("no file must mean no policies")
	}
}

func TestThumbprint(t *testing.T) {
	if !validThumbprint("0123456789abcdefABCDEF0123456789abcdef01") {
		t.Fatal("valid one rejected")
	}
	for _, bad := range []string{"", "ABC", `..\..\..\..\Software\Microsoft\Windows\Cu`} {
		if validThumbprint(bad) {
			t.Fatalf("accepted %q", bad)
		}
	}
}
