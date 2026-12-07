package main

import (
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestControlOnlyDeclinesPlaybackAndUpdate(t *testing.T) {
	token := strings.Repeat("a", 64)
	a := &Agent{controlOnly: true, stateDir: t.TempDir(), saved: Saved{Paired: map[string]bool{digest(token): true}}}
	info := leaseCall(a, "GET", "/v1/info", "", "", nil)
	var capabilities map[string]any
	if info.Code != 200 || json.Unmarshal(info.Body.Bytes(), &capabilities) != nil ||
		capabilities["playback_supported"] != false || capabilities["alternate_streaming"] != false ||
		capabilities["output_streaming"] != false || capabilities["update_supported"] != false || capabilities["short_pairing"] != true {
		t.Fatalf("unexpected control-only capabilities: %s", info.Body)
	}
	for _, path := range []string{"/v2/output/pair", "/v1/video/pair", "/v3/update/stage"} {
		if response := leaseCall(a, "POST", path, token, "", nil); response.Code != 501 || !strings.Contains(response.Body.String(), "PLAYBACK_UNAVAILABLE") {
			t.Fatalf("%s reported %d: %s", path, response.Code, response.Body)
		}
	}
	if response := leaseCall(a, "PUT", "/v1/host/presence", token, "", map[string]string{"state": "online"}); response.Code != 501 {
		t.Fatalf("pair-only preview unexpectedly accepted presence: %d %s", response.Code, response.Body)
	}
	if result := leaseCall(a, "GET", "/v1/status", token, "", nil); result.Code != 200 {
		t.Fatalf("status unavailable: %s", result.Body)
	}
}

func TestPlaybackPreviewRequiresSinglePrimaryOutput(t *testing.T) {
	player := filepath.Join(t.TempDir(), "Moonlight.exe")
	if err := os.WriteFile(player, []byte("player fixture"), 0600); err != nil {
		t.Fatal(err)
	}
	a := &Agent{controlOnly: true, platformPlayer: player}
	if a.supportsOutputSessions() {
		t.Fatal("no-display receiver advertised playback")
	}
	a.status.Displays = []Display{{Connector: "DISPLAY1", Active: true, Primary: true, Current: Mode{Width: 1920, Height: 1080, Rate: 60}}}
	if !a.supportsOutputSessions() {
		t.Fatal("single-display preview should advertise playback")
	}
	a.status.Displays = append(a.status.Displays, Display{Connector: "DISPLAY2", Active: true, Current: Mode{Width: 1920, Height: 1080, Rate: 60}})
	if !a.supportsOutputSessions() {
		t.Fatal("v0.4.0 multi-display Win64 receiver should advertise playback")
	}
	a.status.Displays[0].Current = Mode{Width: 3840, Height: 2160, Rate: 59}
	a.status.Displays = a.status.Displays[:1]
	if !a.supportsOutputSessions() {
		t.Fatal("4K single-display preview should advertise playback")
	}
	a.status.Displays = append(a.status.Displays, Display{Connector: "DISPLAY2", Active: true, Current: Mode{Width: 5120, Height: 2880, Rate: 60}})
	a.status.Displays[0].Current = Mode{Width: 5120, Height: 2880, Rate: 60}
	status := a.snapshotLocked()
	if status.PlaybackSupported == nil || *status.PlaybackSupported || len(status.Displays) != 2 ||
		!strings.Contains(strings.Join(status.PlaybackBlockers, ","), "PREVIEW_RESOLUTION_UNSUPPORTED") {
		t.Fatalf("playback restrictions hid display inventory or omitted a cause: %+v", status)
	}
	a.status.Displays = a.status.Displays[:1]
	a.status.Displays[0].Current = Mode{Width: 1920, Height: 1080, Rate: 60}
	if status := a.snapshotLocked(); status.PlaybackSupported == nil || !*status.PlaybackSupported || len(status.PlaybackBlockers) != 0 {
		t.Fatalf("status did not reflect a newly eligible display: %+v", status)
	}
}

func TestPortablePlayerAcceptsHostPresence(t *testing.T) {
	token := strings.Repeat("a", 64)
	a := &Agent{controlOnly: true, platformPlayer: filepath.Join(t.TempDir(), "Moonlight.exe"),
		stateDir: t.TempDir(), saved: Saved{Paired: map[string]bool{digest(token): true}}}
	if response := leaseCall(a, "POST", "/v3/lease/acquire", token, "", nil); response.Code != 200 {
		t.Fatal(response.Body.String())
	}
	if response := leaseCall(a, "PUT", "/v1/host/presence", token, a.lease.ID, map[string]string{"state": "online"}); response.Code != 200 {
		t.Fatalf("portable player rejected presence: %d %s", response.Code, response.Body)
	}
}

func TestPlaybackEvidenceRequiresLivePacketsAndHardware(t *testing.T) {
	evidence := playerEvidence{width: 1920, windows: true}
	for _, line := range []string{
		"Using D3D11VA accelerated renderer", "Received first video packet after 121 ms",
		"Reinit context to 1920x1088, pix_fmt: yuv420p", "Reinit context to 1280x720, pix_fmt: d3d11",
	} {
		if evidence.observe(line) {
			t.Fatalf("reported playback prematurely after %q", line)
		}
	}
	if !evidence.observe("Reinit context to 1920x1088, pix_fmt: d3d11") {
		t.Fatal("expected hardware stream evidence after first packet")
	}
}
