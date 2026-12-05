package main

import (
	"net/http"
	"net/http/httptest"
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
	if _, ok := displays[1].match(Profile{1280, 720, 60, 10000}); !ok {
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
	if !display.acceptsOutputProfile(Profile{1366, 768, 60, 10000}) {
		t.Fatal("fractional native resolution should accept the nominal 60 fps profile")
	}
	if display.acceptsOutputProfile(Profile{1280, 800, 60, 10000}) {
		t.Fatal("a custom unselected physical mode must not be accepted")
	}
	display.Current = Mode{1280, 800, 59.91}
	if !display.acceptsOutputProfile(Profile{1280, 800, 60, 10000}) || display.acceptsOutputProfile(Profile{1366, 768, 60, 10000}) {
		t.Fatal("custom resolutions must follow the mode actually in use")
	}
}
