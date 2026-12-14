package main

import (
	"encoding/json"
	"net/http/httptest"
	"testing"
	"time"
)

func wysePanel() (*Agent, Profile, publishedLayout) {
	m := Mode{2560, 1440, 60}
	a := &Agent{hwProfile: &HardwareProfile{Vendor: "intel", VAAPIDriver: "i965", Codecs: []string{"H.264"},
		HardwareDecode: true, LegacyIntelXorg: true, MaxBitrateKbps: 32000}}
	a.status.Displays = []Display{{Connector: "DP1", EDIDHash: "new", Active: true, Primary: true, Current: m, Modes: []Mode{m}}}
	p := Profile{Width: 2560, Height: 1440, FPS: 60, Bitrate: 20000}
	layout := publishedLayout{Plan: splitPlan{Connector: "DP1", EDID: "new", ColumnWeights: []int{1, 1}, RowWeights: []int{1},
		Slots: []splitSlot{{1, 0, 0, 1, 1, true}, {2, 1, 0, 1, 1, true}}}, IDs: map[int]string{1: "A", 2: "B"}}
	return a, p, layout
}

func TestWyseWholeScreenUnchangedByStaleLayout(t *testing.T) {
	a, p, layout := wysePanel()
	layout.Plan.EDID = "unplugged"
	for _, saved := range [][]publishedLayout{nil, {layout}} {
		a.saved.Config.Layouts = saved
		d, ok := a.resolveOutput(a.status.Displays, "host", "DP1", "new")
		if !ok || !d.acceptsOutputProfile(p) || a.busyStreamConnectorsLocked()["DP1"] || len(a.publishedDisplaysLocked()) != 0 {
			t.Fatal("replacement monitor has a phantom region or owner")
		}
		if got, code := a.checkOutputLocked("DP1", p); code != "" || got != p {
			t.Fatalf("saved=%d, expected native 1440p60, got %+v %s", len(saved), got, code)
		}
		if s := a.statusForRequestLocked("host", true); len(s.Outputs) != 0 {
			t.Fatalf("stale split advertised as busy: %+v", s.Outputs)
		}
	}
	if len(a.saved.Config.Layouts) != 1 {
		t.Fatal("replacing a monitor must preserve the previous user's saved layout")
	}
}

func TestWyseSplitAndRestoreNative1440p(t *testing.T) {
	a, p, layout := wysePanel()
	a.saved.Config.Layouts = []publishedLayout{layout}
	if _, ok := a.resolveOutput(a.status.Displays, "host", "DP1", "new"); ok {
		t.Fatal("active split was bypassed")
	}
	a.claims = map[string]regionClaim{
		"DP1~1": {regionTarget: regionTarget{RegionID: "A"}, Owner: "host1"},
		"DP1~2": {regionTarget: regionTarget{RegionID: "B"}, Owner: "host2"},
	}
	if _, code := a.checkPublishedLocked("", Profile{}); code != "" {
		t.Fatal("two 1280x1440@60 claims rejected:", code)
	}
	p.Width /= 2
	left, code := a.checkOutputLocked("DP1~1", p)
	if code != "" || left.Bitrate != 16000 || left.FPS != 60 {
		t.Fatalf("left: %+v %s", left, code)
	}
	a.outputs = map[string]*outputSession{"DP1~1": {outputStatus: outputStatus{Profile: &left}, cancel: func() {}}}
	if right, code := a.checkOutputLocked("DP1~2", p); code != "" || right != left {
		t.Fatalf("right: %+v %s", right, code)
	}
	load := a.decoderLoadLocked(a.publishedDisplaysLocked(), "", false)
	if load != (decoderLoad{2, 24000, 2560 * 1440 * 60}) {
		t.Fatalf("claim and running session counted twice: %+v", load)
	}
	left.FPS = 30
	if load := a.decoderLoadLocked(a.publishedDisplaysLocked(), "", false); load.pixels != 1280*1440*(30+60) {
		t.Fatalf("charged native instead of negotiated fps: %+v", load)
	}
	if _, code := a.checkOutputLocked("DP2", p); code != "OUTPUT_STREAM_LIMIT" {
		t.Fatalf("third stream admitted: %s", code)
	}
	change := &layoutChange{edit: configEdit{Connector: "DP1", EDID: "new", Clear: true}, resume: map[string][]string{"host1": {"DP1"}}}
	if code := a.layoutLimitErrorLocked(change); code != "" {
		t.Fatalf("restoring whole display failed: %s", code)
	}
	a.hwProfile.HardwareDecode = false
	if _, code := a.checkPublishedLocked("", Profile{}); code != "OUTPUT_PIXEL_LIMIT" {
		t.Fatalf("expected software ceiling, got %q", code)
	}
	a.saved.Config.Layouts[0].Plan.PlaybackFPS = 30
	if _, code := a.checkPublishedLocked("", Profile{}); code != "" {
		t.Fatalf("software 1440p30 failed: %s", code)
	}
}

func TestWholeScreenResumeReservesCapacityUntilConsumed(t *testing.T) {
	a, p, _ := wysePanel()
	a.status.Displays = append(a.status.Displays, Display{Connector: "DP2", EDIDHash: "other", Active: true, Current: Mode{2560, 1440, 60}, X: 2560})
	now := time.Now()
	a.lease.Acquire("host1", "127.0.0.1", "lease", now, true)
	a.layoutChanges = map[string]*layoutChange{"DP1": {
		state: "applied", expires: now.Add(time.Minute), edit: configEdit{Clear: true, Connector: "DP1", EDID: "new"},
		before: map[string]layoutBinding{"DP1~1": {Owner: "host1", Lease: "lease"}}, resume: map[string][]string{"host1": {"DP1"}},
	}}
	p.Bitrate = 32000
	if got, code := a.checkOutputLocked("DP2", p); got.Bitrate != 24000 || code != "" {
		t.Fatalf("reconnect hold missing: %+v %s", got, code)
	}
	if got, code := a.checkOutputLocked("DP1", p); got != p || code != "" {
		t.Fatalf("own hold counted twice: %+v %s", got, code)
	}
	a.consumeReservationLocked("DP1", "host1")
	if got, code := a.checkOutputLocked("DP2", p); got != p || code != "" {
		t.Fatal("consumed reservation still charged")
	}
	a.outputs = map[string]*outputSession{"DP1": {outputStatus: outputStatus{Profile: &p}, cancel: func() {}}}
	if _, code := a.checkOutputLocked("DP2", p); code != "OUTPUT_BUDGET_EXCEEDED" {
		t.Fatalf("bitrate exhaustion misreported: %s", code)
	}
}

func TestSoftwareWholeScreenFallbackAndRecovery(t *testing.T) {
	a, p, layout := wysePanel()
	a.hwProfile.HardwareDecode = false
	a.hwProfile.MaxBitrateKbps = 20000
	change := &layoutChange{edit: configEdit{Connector: "DP1", EDID: "new", Clear: true}, resume: map[string][]string{"host1": {"DP1"}}}
	a.saved.Config.Layouts = []publishedLayout{layout}
	if code := a.layoutLimitErrorLocked(change); code != "" {
		t.Fatalf("resume at native size and lower rate rejected: %s", code)
	}
	a.saved.Config.Layouts = nil
	if got, code := a.checkOutputLocked("DP1", p); code != "" || got.FPS != 30 || got.Width != 2560 || got.Height != 1440 || got.Bitrate != 10000 {
		t.Fatalf("software 2K fallback failed: %+v, %s", got, code)
	}
	p.Width, p.Height = 3840, 2160
	a.status.Displays[0].Current = Mode{3840, 2160, 60}
	if _, code := a.checkOutputLocked("DP1", p); code != "OUTPUT_PIXEL_LIMIT" {
		t.Fatalf("software budget not enforced: %s", code)
	}
	w := httptest.NewRecorder()
	a.failAdmissionLocked(w, "OUTPUT_PIXEL_LIMIT")
	var failure map[string]string
	if w.Code != 409 || json.Unmarshal(w.Body.Bytes(), &failure) != nil || failure["error"] != "OUTPUT_PIXEL_LIMIT" || failure["reason"] != "software_decode" {
		t.Fatalf("old and new hosts must recognize the reason: %s", w.Body)
	}
}

func TestPublishedRecoveryHoldStartsAtCommit(t *testing.T) {
	a, _, layout := wysePanel()
	now := time.Now()
	a.lease.Acquire("host1", "127.0.0.1", "lease", now, true)
	c := &layoutChange{state: "pending", expires: now.Add(time.Minute), edit: configEdit{Plan: &layout.Plan, Connector: "DP1", EDID: "new"},
		before: map[string]layoutBinding{"DP1": {Owner: "host1", Lease: "lease"}}, resume: map[string][]string{"host1": {"DP1~1"}}}
	a.layoutChanges = map[string]*layoutChange{"DP1": c}
	load := func() decoderLoad { return a.decoderLoadLocked(a.publishedDisplaysLocked(), "", false) }
	if load().streams != 0 {
		t.Fatal("unapproved edit consumed a stream")
	}
	a.saved.Config.Layouts = []publishedLayout{layout}
	c.state = "applied"
	if got := load(); got != (decoderLoad{1, 8000, 1280 * 1440 * 60}) {
		t.Fatalf("applied non-clear edit not reserved: %+v", got)
	}
	a.claims = map[string]regionClaim{"DP1~1": {Owner: "host1", regionTarget: regionTarget{RegionID: "A"}}}
	if load().streams != 1 {
		t.Fatal("hold and claim were charged twice")
	}
	delete(a.claims, "DP1~1")
	c.expires = now.Add(-time.Second)
	if load().streams != 0 {
		t.Fatal("expired edit still consumed a stream")
	}
}
