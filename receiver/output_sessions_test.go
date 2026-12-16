package main

import (
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"testing"
)

func TestIndividualOutputFailureAndAuthenticatedStop(t *testing.T) {
	displays := parseDisplayOutputs("DP3 connected primary 1920x1080+0+0\n   1920x1080 60.00*\n" +
		"HDMI1 connected 1366x768+1920+0\n   1366x768 59.79*\n   1280x720 60.00\n")
	displays[0].EDIDHash, displays[1].EDIDHash = "first-edid", "second-edid"
	if _, ok := outputTarget(displays, "HDMI1", "old-edid"); ok {
		t.Fatal("a replaced physical display matched the previous binding")
	}
	overlap := append([]Display(nil), displays...)
	overlap[1].X = 1910
	if _, ok := outputTarget(overlap, "HDMI1", "second-edid"); ok {
		t.Fatal("outputs with overlapping viewports are ambiguous")
	}
	if _, ok := displays[1].match(Profile{Width: 1280, Height: 720, FPS: 60, Bitrate: 10000}); !ok {
		t.Fatal("the 720p stream must be compatible with HDMI1")
	}
	token := strings.Repeat("a", 64)
	a := Agent{stateDir: t.TempDir(), outputs: map[string]*outputSession{}, saved: Saved{TokenHash: digest(token)}}
	var stopped []string
	for _, display := range displays {
		done := make(chan struct{})
		a.outputs[display.Connector] = &outputSession{
			outputStatus: outputStatus{Connector: display.Connector, State: "rendering_unverified"},
			request:      outputRequest{Connector: display.Connector, EDID: display.EDIDHash}, display: display, done: done,
			cancel: func() { stopped = append(stopped, display.Connector); close(done) },
		}
	}
	a.checkOutputsLocked(displays[:1])
	if len(stopped) != 1 || stopped[0] != "HDMI1" || !a.hasOutputPlayersLocked() || a.outputs["HDMI1"].LastError != "DISPLAY_CHANGED" {
		t.Fatalf("only the lost connector should stop: %v", stopped)
	}
	stop := func(authorized bool) int {
		r := httptest.NewRequest(http.MethodPost, "/v2/output/stop", strings.NewReader(`{"connector":"DP3"}`))
		if authorized {
			r.Header.Set("Authorization", "Bearer "+token)
		}
		w := httptest.NewRecorder()
		a.handle(w, r)
		return w.Code
	}
	if stop(false) != http.StatusUnauthorized || len(stopped) != 1 {
		t.Fatal("an unpaired client stopped an independent output")
	}
	if stop(true) != http.StatusOK || a.hasOutputPlayersLocked() || len(stopped) != 2 || stopped[1] != "DP3" {
		t.Fatalf("the paired client could not stop the remaining output: %v", stopped)
	}
}

func TestOutputVideoPortFamilies(t *testing.T) {
	for _, port := range []int{48989, 49021, 49053, 65501} {
		if !outputVideoPort(port) {
			t.Fatalf("valid family rejected: %d", port)
		}
	}
	for _, port := range []int{0, 22, 48990, 49010, 65533} {
		if outputVideoPort(port) {
			t.Fatalf("an arbitrary or overflowing endpoint was accepted: %d", port)
		}
	}
}

func TestExactOutputModeRequiresActualScanout(t *testing.T) {
	display := Display{Current: Mode{1366, 768, 59.79}, Modes: []Mode{{1366, 768, 59.79}, {1280, 800, 59.91}}}
	if !display.acceptsOutputProfile(Profile{Width: 1366, Height: 768, FPS: 60, Bitrate: 10000}) {
		t.Fatal("fractional native resolution should accept the nominal 60 fps profile")
	}
	if display.acceptsOutputProfile(Profile{Width: 1280, Height: 800, FPS: 60, Bitrate: 10000}) {
		t.Fatal("a custom unselected physical mode must not be accepted")
	}
	display.Current = Mode{1280, 800, 59.91}
	if !display.acceptsOutputProfile(Profile{Width: 1280, Height: 800, FPS: 60, Bitrate: 10000}) || display.acceptsOutputProfile(Profile{Width: 1366, Height: 768, FPS: 60, Bitrate: 10000}) {
		t.Fatal("custom resolutions must follow the mode actually in use")
	}
	win59 := Display{Current: Mode{3840, 2160, 59}, Modes: []Mode{{3840, 2160, 59}}, Active: true, Primary: true}
	if !win59.acceptsOutputProfile(Profile{Width: 3840, Height: 2160, FPS: 60, Bitrate: 80000}) {
		t.Fatal("Windows 59 Hz (59.94 Hz truncated) 4K monitor must accept nominal 60 fps 80 Mbps profile")
	}
	if win59.acceptsOutputProfile(Profile{Width: 3840, Height: 2160, FPS: 75, Bitrate: 60000}) {
		t.Fatal("Windows 59 Hz monitor must not accept 75 fps profile")
	}
	win60 := Display{Current: Mode{3840, 2160, 60}, Modes: []Mode{{3840, 2160, 60}}, Active: true, Primary: true}
	if win60.acceptsOutputProfile(Profile{Width: 3840, Height: 2160, FPS: 59, Bitrate: 60000}) {
		t.Fatal("60 Hz monitor must not accept mismatched 59 fps profile")
	}
	fakePlayer := t.TempDir() + "/Moonlight.exe"
	if err := atomicWrite(fakePlayer, []byte("ok")); err != nil {
		t.Fatal(err)
	}
	preview := Agent{controlOnly: true, platformPlayer: fakePlayer}
	if blockers := preview.platformPlaybackBlockers([]Display{win59}); len(blockers) != 0 {
		t.Fatalf("Win64 preview must accept 3840x2160@59 Hz, got blockers: %v", blockers)
	}
	tooWide := Display{Current: Mode{4096, 2160, 60}, Modes: []Mode{{4096, 2160, 60}}, Active: true, Primary: true}
	if blockers := preview.platformPlaybackBlockers([]Display{tooWide}); len(blockers) == 0 {
		t.Fatal("Win64 preview must reject displays wider than 3840x2160")
	}
}

func TestPlayerEvidenceMatchesMacroblockAlignedResolutions(t *testing.T) {
	ev := playerEvidence{width: 1366, height: 768}
	// Startup test decode (1280x720) must NOT prematurely satisfy 1366x768 evidence.
	if ev.observe("FFmpeg: [h264] Reinit context to 1280x720, pix_fmt: vaapi") {
		t.Fatal("1280x720 test decode must not match 1366x768")
	}
	if ev.observe("Wyse pinned output ready") {
		t.Fatal("pinned output without decoded frame must not complete evidence")
	}
	// H.264 16-pixel macroblock alignment encodes 1366x768 as 1376x768.
	if !ev.observe("FFmpeg: [h264] Reinit context to 1376x768, pix_fmt: vaapi") {
		t.Fatal("1376x768 H.264 macroblock-aligned VA-API frame must satisfy 1366x768 evidence")
	}
	// HEVC/AV1 8-pixel alignment and common landscape/portrait modes.
	if !matchesDecodedFrameSize("Reinit context to 1368x768, pix_fmt: vaapi", 1366, 768) {
		t.Fatal("1368x768 (8-pixel aligned) must satisfy 1366x768")
	}
	if !matchesDecodedFrameSize("Reinit context to 1440x904, pix_fmt: vaapi", 1440, 900) {
		t.Fatal("1440x904 (8-pixel aligned) must satisfy 1440x900")
	}
	if !matchesDecodedFrameSize("Reinit context to 1600x904, pix_fmt: vaapi", 1600, 900) {
		t.Fatal("1600x904 (8-pixel aligned) must satisfy 1600x900")
	}
	if !matchesDecodedFrameSize("Reinit context to 768x1368, pix_fmt: vaapi", 768, 1366) {
		t.Fatal("portrait 768x1368 must satisfy 768x1366")
	}
	// 1920x1080 -> 1920x1088 (16-aligned height) and 3840x2160 -> 3840x2176 (64-aligned CTU)
	if !matchesDecodedFrameSize("Reinit context to 1920x1088, pix_fmt: vaapi", 1920, 1080) {
		t.Fatal("1920x1088 must satisfy 1920x1080")
	}
	if !matchesDecodedFrameSize("Reinit context to 3840x2176, pix_fmt: vaapi", 3840, 2160) {
		t.Fatal("3840x2176 must satisfy 3840x2160")
	}
	if matchesDecodedFrameSize("Reinit context to 1280x720, pix_fmt: vaapi", 1920, 1080) {
		t.Fatal("1280x720 must not satisfy 1920x1080")
	}
	if matchesAlignedDimension(0, 1920) || matchesAlignedDimension(1920, 0) {
		t.Fatal("non-positive dimensions must not match")
	}
}

func TestStreamArgumentsWyseLockAndWin64Modes(t *testing.T) {
	hasFlag := func(args []string, flag string) bool {
		for _, a := range args {
			if a == flag {
				return true
			}
		}
		return false
	}
	flagValue := func(args []string, flag string) string {
		for i := 0; i+1 < len(args); i++ {
			if args[i] == flag {
				return args[i+1]
			}
		}
		return ""
	}

	// Wyse must remain strictly locked to H.264 4:2:0 even at 4K or sharp_text mode.
	wyse4k := streamArguments("192.168.9.10:48989", Profile{Width: 3840, Height: 2160, FPS: 60, Bitrate: 20000, QualityMode: "sharp_text"}, false, false)
	if flagValue(wyse4k, "--video-codec") != "H.264" || !hasFlag(wyse4k, "--no-yuv444") || !hasFlag(wyse4k, "--no-hdr") || hasFlag(wyse4k, "--yuv444") {
		t.Fatalf("Wyse must stay locked to H.264 + --no-yuv444 + --no-hdr, got: %v", wyse4k)
	}
	// Wyse low_latency adds --no-vsync and --no-frame-pacing while keeping H.264 lock.
	wyseLL := streamArguments("192.168.9.10:48989", Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 16000, QualityMode: "low_latency"}, false, false)
	if flagValue(wyseLL, "--video-codec") != "H.264" || !hasFlag(wyseLL, "--no-vsync") || !hasFlag(wyseLL, "--no-frame-pacing") {
		t.Fatalf("Wyse low_latency flags mismatch: %v", wyseLL)
	}

	// Win64 balanced negotiates HEVC/H.264 via auto without 4:4:4; sharp_text requests --yuv444; fallbackCompat forces H.264 4:2:0.
	winBal := streamArguments("192.168.9.10:48989", Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 20000}, true, false)
	if flagValue(winBal, "--video-codec") != "auto" || !hasFlag(winBal, "--no-yuv444") || hasFlag(winBal, "--no-vsync") {
		t.Fatalf("Win64 balanced flags mismatch: %v", winBal)
	}
	winSharp := streamArguments("192.168.9.10:48989", Profile{Width: 2560, Height: 1440, FPS: 60, Bitrate: 35000, QualityMode: "sharp_text"}, true, false)
	if flagValue(winSharp, "--video-codec") != "auto" || !hasFlag(winSharp, "--yuv444") {
		t.Fatalf("Win64 sharp_text flags mismatch: %v", winSharp)
	}
	winFallback := streamArguments("192.168.9.10:48989", Profile{Width: 2560, Height: 1440, FPS: 60, Bitrate: 35000, QualityMode: "sharp_text"}, true, true)
	if flagValue(winFallback, "--video-codec") != "H.264" || !hasFlag(winFallback, "--no-yuv444") || !hasFlag(winFallback, "--no-hdr") || hasFlag(winFallback, "--yuv444") {
		t.Fatalf("Win64 fallbackCompat must lock to H.264 4:2:0, got: %v", winFallback)
	}

	// Invalid quality_mode must be rejected.
	d := Display{Connector: "DP1", Active: true, Current: Mode{Width: 1920, Height: 1080, Rate: 60}}
	if !d.acceptsOutputProfile(Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 20000, QualityMode: "low_latency"}) {
		t.Fatal("valid low_latency quality_mode must be accepted")
	}
	if d.acceptsOutputProfile(Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 20000, QualityMode: "injected --flag"}) {
		t.Fatal("invalid quality_mode must be rejected")
	}
}

func TestPlatformPlaybackBlockersAllowsPortrait2K4K(t *testing.T) {
	player := filepath.Join(t.TempDir(), "Moonlight.exe")
	if err := os.WriteFile(player, []byte("stub"), 0o600); err != nil {
		t.Fatal(err)
	}
	a := &Agent{platformPlayer: player}
	for _, m := range []Mode{{1080, 1920, 60}, {1440, 2560, 60}, {2160, 3840, 60}} {
		if blockers := a.platformPlaybackBlockers([]Display{{Connector: "primary", Active: true, Primary: true, Current: m}}); len(blockers) != 0 {
			t.Fatalf("portrait mode %+v unexpectedly blocked: %v", m, blockers)
		}
	}
	if blockers := a.platformPlaybackBlockers([]Display{{Connector: "primary", Active: true, Primary: true, Current: Mode{2162, 3840, 60}}}); !slices.Contains(blockers, "PREVIEW_RESOLUTION_UNSUPPORTED") {
		t.Fatalf("oversized portrait mode must be rejected, got: %v", blockers)
	}
}
