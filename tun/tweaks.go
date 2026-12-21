package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"time"

	"golang.org/x/sys/windows/registry"
)

// Windows privacy tweaks that need administrator rights, asked for by NexS's app through
// %ProgramData%\NexS\windows.json ({"telemetry":true,...}). Only these fixed policies exist: the file
// can switch them on or off, nothing else. Off deletes the value, which is Windows' own default.

type tweak struct {
	path   string
	values map[string]uint32
}

var tweaks = map[string]tweak{
	"telemetry": {`SOFTWARE\Policies\Microsoft\Windows\DataCollection`, map[string]uint32{"AllowTelemetry": 0, "DoNotShowFeedbackNotifications": 1}},
	"activity":  {`SOFTWARE\Policies\Microsoft\Windows\System`, map[string]uint32{"EnableActivityFeed": 0, "PublishUserActivities": 0, "UploadUserActivities": 0}},
	"delivery":  {`SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization`, map[string]uint32{"DODownloadMode": 0}}, // no sharing updates with other PCs (saves data)
	// Apps are denied location quietly. (DisableLocation switched the whole service off, and Windows kept
	// showing «la ubicación está desactivada» every time an app asked.)
	"location": {`SOFTWARE\Policies\Microsoft\Windows\AppPrivacy`, map[string]uint32{"LetAppsAccessLocation": 2}},
	"ransom":   {`SOFTWARE\Policies\Microsoft\Windows Defender\Windows Defender Exploit Guard\Controlled Folder Access`, map[string]uint32{"EnableControlledFolderAccess": 1}},
	"ads":      {`SOFTWARE\Policies\Microsoft\Windows\CloudContent`, map[string]uint32{"DisableWindowsConsumerFeatures": 1, "DisableSoftLanding": 1}},
}

var tweaksStamp time.Time

func applyTweaks() {
	file := filepath.Join(os.Getenv("ProgramData"), "NexS", "windows.json")
	info, err := os.Stat(file)
	if err != nil || info.ModTime().Equal(tweaksStamp) {
		return
	}
	tweaksStamp = info.ModTime()
	data, _ := os.ReadFile(file)
	var wanted map[string]bool
	if json.Unmarshal(data, &wanted) != nil {
		return
	}
	if _, listed := wanted["location"]; listed { // undo what older NexS versions set
		if k, err := registry.OpenKey(registry.LOCAL_MACHINE, `SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors`, registry.SET_VALUE); err == nil {
			k.DeleteValue("DisableLocation")
			k.Close()
		}
	}
	for name, t := range tweaks {
		on, listed := wanted[name]
		if !listed {
			continue
		}
		k, _, err := registry.CreateKey(registry.LOCAL_MACHINE, t.path, registry.SET_VALUE|registry.QUERY_VALUE)
		if err != nil {
			continue
		}
		for value, data := range t.values {
			current, _, err := k.GetIntegerValue(value)
			if on && (err != nil || uint32(current) != data) { // only real changes: each one makes Windows refresh policies
				k.SetDWordValue(value, data)
			} else if !on && err == nil {
				k.DeleteValue(value)
			}
		}
		k.Close()
	}
}
