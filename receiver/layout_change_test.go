package main

import (
	"encoding/json"
	"net/http"
	"strings"
	"testing"
	"time"
)

func reserveTestRegion(t *testing.T, a *Agent, who string, s Status, idx int) regionTarget {
	t.Helper()
	if result := configCall(a, who, "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat(who, 48)}); result.Code != 200 {
		t.Fatal("acquire", result.Code)
	}
	d := s.Published[idx]
	target := regionTarget{d.Connector, d.RegionID, configID()}
	if resp := configCall(a, who, "POST", "/v5/regions/claim", configEdit{Epoch: s.Config.Epoch, Generation: s.Generation, Regions: []regionTarget{target}}); resp.Code != 200 {
		t.Fatal("claim", resp.Code, resp.Body.String())
	}
	return target
}
func testDecision(t *testing.T, a *Agent, who string, e configEdit, want int) Status {
	t.Helper()
	result := configCall(a, who, "POST", "/v5/layout/change", e)
	if result.Code != want {
		t.Fatalf("%s status %d: %s", e.Decision, result.Code, result.Body.String())
	}
	var status Status
	if want == http.StatusOK && json.Unmarshal(result.Body.Bytes(), &status) != nil {
		t.Fatal("invalid response")
	}
	return status
}
func changeRatio(s Status, plan splitPlan) configEdit {
	plan.RowWeights = []int{1, 2}
	return configEdit{Epoch: s.Config.Epoch, Revision: s.Config.Revision, Generation: s.Generation, Connector: plan.Connector, Plan: &plan, Decision: "request"}
}
func TestLayoutApprovalEveryone(t *testing.T) {
	a, p := sharedFixture(t)
	base := publishFixture(t, a, p)
	for i, who := range []string{"a", "b"} {
		target := reserveTestRegion(t, a, who, base, i)
		request := outputRequest{Connector: target.Connector, ClaimID: target.ClaimID, Generation: base.Generation, VideoPort: managedVideoPort + 32, Profile: Profile{Width: 1080, Height: 960, FPS: 60, Bitrate: 10000}}
		if resp := configCall(a, who, "PUT", "/v2/output/apply", request); resp.Code != 202 {
			t.Fatal("play", resp.Code)
		}
	}
	edit := changeRatio(base, p)
	req := testDecision(t, a, "c", edit, 200).Config.Changes[0]
	if req.Remaining != 2 || req.Participant || !req.Requester || len(req.Resume) > 0 {
		t.Fatal("requester gained access")
	}
	vote := configEdit{Connector: p.Connector, ChangeID: req.ID, Decision: "approve"}
	testDecision(t, a, "c", vote, 409)
	invalid := vote
	invalid.Resume = []string{base.Published[1].Connector}
	testDecision(t, a, "a", invalid, 409)
	testDecision(t, a, "b", edit, 409)
	for range 2 {
		v := testDecision(t, a, "a", vote, 200)
		if v.Config.Changes[0].Remaining != 1 || v.Config.Revision != base.Config.Revision || len(a.outputs) != 2 {
			t.Fatal("premature interruption")
		}
	}
	if result := configCall(a, "c", "PATCH", "/v5/config", edit); result.Code != 409 {
		t.Fatal("direct mutation while busy")
	}
	applied := testDecision(t, a, "b", vote, 200)
	if applied.Config.Revision != base.Config.Revision+1 || applied.Config.Changes[0].State != "applied" || len(a.outputs) != 0 || len(a.claims) != 0 || applied.Published[1].Current.Height != 1280 {
		t.Fatal("approved layout not committed")
	}
	if again := testDecision(t, a, "a", vote, 200); again.Config.Revision != applied.Config.Revision || len(again.Config.Changes[0].Resume) != 1 {
		t.Fatal("duplicate decision")
	}
	if configRead(t, a, "c").Usage != "busy" {
		t.Fatal("resume slots not held")
	}
	reserveTestRegion(t, a, "a", applied, 0)
	reserveTestRegion(t, a, "b", applied, 1)
}
func TestLayoutApprovalCancellation(t *testing.T) {
	for _, why := range []string{"rejected", "cancelled", "expired", "changed", "failed"} {
		t.Run(why, func(t *testing.T) {
			a, p := sharedFixture(t)
			s := publishFixture(t, a, p)
			target := reserveTestRegion(t, a, "a", s, 0)
			req := testDecision(t, a, "b", changeRatio(s, p), 200).Config.Changes[0]
			if len(configRead(t, a, "c").Config.Changes) != 0 {
				t.Fatal("unrelated observer received request")
			}
			v := configEdit{Connector: p.Connector, ChangeID: req.ID, Decision: "approve"}
			switch why {
			case "rejected":
				no := v
				no.Decision = "reject"
				testDecision(t, a, "a", no, 200)
			case "cancelled":
				no := v
				no.Decision = "cancel"
				testDecision(t, a, "b", no, 200)
			case "expired":
				a.layoutChanges[p.Connector].expires = time.Now().Add(-time.Second)
			case "changed":
				a.status.Generation++
			case "failed":
				a.stateDir = t.TempDir() + "/missing"
				testDecision(t, a, "a", v, 409)
			}
			after := testDecision(t, a, "a", v, 200)
			if after.Config.Changes[0].State != why || after.Config.Revision != s.Config.Revision || a.claims[target.Connector].ClaimID != target.ClaimID {
				t.Fatalf("old state lost: %s", after.Config.Changes[0].State)
			}
		})
	}
}
func TestLayoutCapacityIndependentOfGrid(t *testing.T) {
	a, p := sharedFixture(t)
	p.RowWeights = []int{1, 1, 1, 1}
	p.Slots = nil
	for i := 0; i < 4; i++ {
		p.Slots = append(p.Slots, splitSlot{i + 1, 0, i, 1, 1, true})
	}
	s := configRead(t, a, "a")
	edit := configEdit{Epoch: s.Config.Epoch, Revision: s.Config.Revision, Generation: s.Generation, Connector: p.Connector, Plan: &p}
	if response := configCall(a, "a", "PATCH", "/v5/config", edit); response.Code != 200 {
		t.Fatalf("publish: %d %s", response.Code, response.Body.String())
	}
	s = configRead(t, a, "a")
	if s.Config.RegionCapacity != 2 || len(s.Published) != 4 || !s.Config.LayoutApproval {
		t.Fatal("android workers and published count must differ")
	}
	first := reserveTestRegion(t, a, "a", s, 0)
	reserveTestRegion(t, a, "b", s, 3)
	d := s.Published[2]
	third := regionTarget{d.Connector, d.RegionID, configID()}
	claim := configEdit{Epoch: s.Config.Epoch, Generation: s.Generation, Regions: []regionTarget{third}}
	if r := configCall(a, "b", "POST", "/v5/regions/claim", claim); r.Code != 409 || !strings.Contains(r.Body.String(), "OUTPUT_STREAM_LIMIT") || len(a.claims) != 2 {
		t.Fatal("third Android stream admitted")
	}
	if r := configCall(a, "a", "POST", "/v5/regions/release", configEdit{Regions: []regionTarget{first}}); r.Code != 200 {
		t.Fatal("release")
	}
	if r := configCall(a, "b", "POST", "/v5/regions/claim", claim); r.Code != 200 {
		t.Fatal("free region not reusable")
	}
	a.androidPlayback = nil
	a.platformPlayer = "windows-player"
	if a.regionCapacity() != 4 {
		t.Fatal("desktop budget not used")
	}
	if _, code := a.checkOutputLocked(s.Published[0].Connector, Profile{Width: 1080, Height: 480, FPS: 60, Bitrate: 8000}); code != "" {
		t.Fatal("third desktop stream blocked")
	}
}

func TestRegionBudgetErrorAtBoundary(t *testing.T) {
	const maxRate = 2160 * 1080 * 60
	if regionLimitError(2, 2, maxRate, maxRate, false) != "" || regionLimitError(3, 2, maxRate, maxRate, false) != "OUTPUT_STREAM_LIMIT" ||
		regionLimitError(2, 2, maxRate+1, maxRate, false) != "OUTPUT_PIXEL_LIMIT" || regionLimitError(2, 2, maxRate, maxRate, true) != "OUTPUT_BUDGET_EXCEEDED" {
		t.Fatal("incorrect reason for resource refusal")
	}
}

func TestDesktopPanelPixelBudgetFollowsTopology(t *testing.T) {
	a := Agent{platformPlayer: "windows"}
	a.status.Displays = []Display{{Active: true, Current: Mode{2560, 1440, 60}}, {Active: true, Current: Mode{1366, 768, 59.94}}, {Active: false, Current: Mode{3840, 2160, 60}}}
	if got := a.desktopPanelPixels(); got != (2560*1440+1366*768)*60 {
		t.Fatalf("desktop total %d", got)
	}
	a.status.Displays[1].Active = false
	a.status.Displays[0].Current = Mode{1440, 2560, 45}
	if got := a.desktopPanelPixels(); got != 1440*2560*45 {
		t.Fatalf("rotation or unplug not reflected: %d", got)
	}
	a.platformPlayer = ""
	a.hwProfile = &HardwareProfile{LegacyIntelXorg: true, HardwareDecode: true}
	if got := a.desktopPanelPixels(); got != 1440*2560*45 {
		t.Fatalf("hardware decoder incorrectly capped at 1080p60: %d", got)
	}
	a.hwProfile.HardwareDecode = false
	if a.desktopPanelPixels() != softwareDecodePixelLimit {
		t.Fatal("software decoder ceiling bypassed")
	}
}

func TestFullDisplayOwnerApprovalAndFastReceipt(t *testing.T) {
	a, p := sharedFixture(t)
	s := configRead(t, a, "a")
	lease := strings.Repeat("a", 48)
	if r := configCall(a, "a", "POST", "/v3/lease/acquire", map[string]string{"id": lease}); r.Code != 200 {
		t.Fatal("acquire", r.Code)
	}
	request := outputRequest{Connector: p.Connector, Generation: s.Generation, VideoPort: managedVideoPort + 32, Profile: Profile{Width: 1080, Height: 1920, FPS: 60, Bitrate: 16000}}
	if r := configCall(a, "a", "PUT", "/v2/output/apply", request); r.Code != 202 {
		t.Fatal("play", r.Code, r.Body.String())
	}
	worker := a.androidPlayback
	writeFrame := func(id string) {
		data, _ := json.Marshal(androidPlaybackReport{ID: id, State: "first_frame"})
		if err := atomicWrite(worker.path("report"), data); err != nil {
			t.Fatal(err)
		}
	}
	writeFrame("old")
	if !a.pollAndroidStartup() || a.outputs[p.Connector].State != "starting" {
		t.Fatal("accepted stale frame")
	}
	writeFrame(worker.request.ID)
	if !a.pollAndroidStartup() || a.pollAndroidStartup() || a.outputs[p.Connector].State != "streaming" {
		t.Fatal("startup polling did not settle")
	}
	observer := configRead(t, a, "b")
	if len(observer.Outputs) != 1 || !observer.Outputs[0].Occupied {
		t.Fatal("observer cannot request a layout for active Android display")
	}
	req := testDecision(t, a, "b", changeRatio(s, p), 200).Config.Changes[0]
	vote := configEdit{Connector: p.Connector, ChangeID: req.ID, Decision: "approve"}
	testDecision(t, a, "b", vote, 409)
	options := configRead(t, a, "a").Config.Changes[0].Choices
	if len(options) != 2 {
		t.Fatal("missing restore choices")
	}
	vote.Resume = options[:1]
	onA := testDecision(t, a, "a", vote, 200)
	if onA.Config.Changes[0].State != "applied" || len(onA.Config.Changes[0].Resume) != 1 {
		t.Fatal("owner did not retain the selected region")
	}
	if r := configCall(a, "b", "PATCH", "/v5/config", configEdit{Epoch: onA.Config.Epoch, Revision: onA.Config.Revision, Generation: onA.Generation, Connector: p.Connector, Clear: true}); r.Code != 409 {
		t.Fatal("cleared reconnecting layout")
	}
}

// Redmi Note 5 Pro in landscape. The first PC is already playing the right
// half when a second PC claims the left. Retain both full-resolution surfaces.
func TestWideAndroidTwoHostsAtNative60(t *testing.T) {
	for _, vertical := range []bool{false, true} {
		a, p := sharedFixture(t)
		m := Mode{2160, 1080, 60}
		p.ColumnWeights = []int{1, 1}
		p.RowWeights = []int{1}
		p.Slots = []splitSlot{{1, 0, 0, 1, 1, true}, {2, 1, 0, 1, 1, true}}
		if vertical {
			m = Mode{1080, 2160, 60}
			p.ColumnWeights = []int{1}
			p.RowWeights = []int{1, 1}
			p.Slots[1] = splitSlot{4, 0, 1, 1, 1, true}
		}
		parent := a.status.Display
		parent.Current = m
		parent.Modes = []Mode{m}
		a.status.Display = parent
		a.status.Displays = []Display{parent}
		a.displayKey = displayIdentity(a.status.Displays)
		a.platformDisplays = func() []Display { return []Display{parent} }
		s := publishFixture(t, a, p)
		for i, who := range []string{"a", "b"} {
			target := reserveTestRegion(t, a, who, s, 1-i)
			in := outputRequest{Connector: target.Connector, ClaimID: target.ClaimID, Generation: s.Generation, VideoPort: managedVideoPort + 32, Profile: Profile{Width: 1080, Height: 1080, FPS: 60, Bitrate: 11250}}
			if r := configCall(a, who, "PUT", "/v2/output/apply", in); r.Code != 202 {
				t.Fatal("start", r.Code, r.Body.String())
			}
			worker := a.outputs[target.Connector].androidPlayer
			data, _ := json.Marshal(androidPlaybackReport{ID: worker.request.ID, State: "first_frame"})
			if err := atomicWrite(worker.path("report"), data); err != nil {
				t.Fatal(err)
			}
			a.pollAndroidStartup()
			if i == 0 {
				s = configRead(t, a, "b")
				if s.Usage == "busy" {
					t.Fatal("idle half of screen hidden")
				}
			}
		}
		total := 0
		for _, session := range a.outputs {
			if session.State != "streaming" || session.Profile.Width != 1080 || session.Profile.Height != 1080 || session.Profile.FPS != 60 {
				t.Fatal("one half failed to stream at native 60")
			}
			total += session.Profile.Bitrate
		}
		if len(a.outputs) != 2 || total > androidBitrateBudget {
			t.Fatalf("outputs=%d combined bitrate=%d", len(a.outputs), total)
		}
		t.Logf("parent=%dx%d two separate owners, 1080x1080@60 each, total=%d kbps", m.Width, m.Height, total)
	}
}

func TestAdaptivePanelRateAndDecoderSlots(t *testing.T) {
	a, _ := sharedFixture(t)
	for _, m := range []Mode{{1280, 720, 30}, {1366, 768, 59.94}, {1920, 1080, 60}, {2160, 1080, 60}, {1080, 2160, 60}, {2400, 1080, 60}, {2560, 1440, 45}, {1440, 2560, 60}, {2560, 1600, 60}} {
		panel := Display{Active: true, Primary: true, Connector: "primary", Current: m, DecoderSlots: 3}
		a.status.Displays = []Display{panel}
		w, h, br, pixels := a.splitLimits()
		if w != m.Width || h != m.Height || pixels != int64(m.Width*m.Height*splitFrameCount(m.Rate)) || br != androidBitrateBudget || a.regionCapacity() != 2 {
			t.Fatalf("wrong capacity for %+v: %d %d %d", m, w, h, pixels)
		}
		p := splitPlan{Connector: "primary", ColumnWeights: []int{1, 1}, RowWeights: []int{1}, Slots: []splitSlot{{1, 0, 0, 1, 1, true}, {2, 1, 0, 1, 1, true}}}
		if m.Height > m.Width {
			p = rotatePlan(p, 90)
		}
		preview, err := a.playbackSplitPreview(p, m)
		if err != nil || !preview.BudgetFits || len(preview.Regions) != 2 || !preview.Regions[0].ModeSupported || !preview.Regions[1].ModeSupported {
			t.Fatalf("native split failed for %+v: %+v %v", m, preview, err)
		}
		t.Logf("native=%dx%d %.2f Hz budget=%d pixels/s", w, h, m.Rate, pixels)
	}
	a.status.Displays[0].DecoderSlots = 1
	if a.regionCapacity() != 1 {
		t.Fatal("ignored codec concurrency")
	}
	a.status.Displays = nil
	if _, _, _, pixels := a.splitLimits(); pixels != 0 {
		t.Fatal("removed panel retained stale pixel budget")
	}
}

func TestReceiverRestartDoesNotRotateGridTwice(t *testing.T) {
	a, p := sharedFixture(t)
	p.ColumnWeights = []int{1, 1}
	p.RowWeights = []int{1}
	p.Slots = []splitSlot{{1, 0, 0, 1, 1, true}, {2, 1, 0, 1, 1, true}}
	a.saved.Config.Layouts = []publishedLayout{{Plan: p, IDs: map[int]string{1: "left", 2: "right"}}}
	a.saved.Config.Directions = []screenDirection{{Connector: "primary", Angle: 90}}
	version := a.saved.Config.Revision
	a.restoreScreenDirections()
	a.restoreScreenDirections()
	if a.saved.Config.Revision != version || a.status.Display.Rotation != 90 || a.restoringDirections {
		t.Fatal("startup changed the committed layout revision")
	}
	regions := a.saved.Config.Layouts[0].displays(a.status.Displays)
	if len(regions) != 2 || regions[1].RegionID != "right" || regions[1].X != 960 || regions[1].Y != 0 || regions[1].Current.Width != 960 || regions[1].Current.Height != 1080 {
		t.Fatalf("wrong layout after restart: %+v", regions)
	}
}

func TestAndroidSplitPublishMigratesExclusiveLeaseAndClearReclaimsIdle(t *testing.T) {
	a, p := sharedFixture(t)
	ownerA := digest(strings.Repeat("a", 64))
	ownerB := digest(strings.Repeat("b", 64))
	// Host "a" acquires exclusive single-host lease first (no published layouts yet on Android).
	if r := configCall(a, "a", "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat("a", 48)}); r.Code != 200 {
		t.Fatalf("exclusive acquire failed: %d %s", r.Code, r.Body.String())
	}
	if a.lease.Owner != ownerA || len(a.leases) != 0 {
		t.Fatalf("expected exclusive lease for a, got lease=%+v leases=%d", a.lease, len(a.leases))
	}
	// Publishing split layout on Android must atomically migrate exclusive lease into shared leases.
	s := publishFixture(t, a, p)
	if a.lease.Owner != "" || a.leases[ownerA] == nil {
		t.Fatalf("exclusive lease was not migrated to shared leases: lease=%+v leases=%+v", a.lease, a.leases)
	}
	// Host "a" can immediately claim a region, and host "b" can join with a shared lease.
	_ = reserveTestRegion(t, a, "a", s, 0)
	if r := configCall(a, "b", "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat("b", 48)}); r.Code != 200 {
		t.Fatalf("second host shared acquire failed after migration: %d %s", r.Code, r.Body.String())
	}
	// Host "a" releases its claim while host "b" stays idle with no claim/output; clearing split reclaims idle "b"
	// and allows host "a" to immediately re-acquire exclusive lease.
	a.mu.Lock()
	clear(a.claims)
	a.mu.Unlock()
	s = configRead(t, a, "a")
	clearEdit := configEdit{Epoch: s.Config.Epoch, Revision: s.Config.Revision, Generation: s.Generation, Connector: p.Connector, Clear: true}
	if r := configCall(a, "a", "PATCH", "/v5/config", clearEdit); r.Code != 200 {
		t.Fatalf("clear layout via PATCH /v5/config failed: %d %s", r.Code, r.Body.String())
	}
	if a.leases[ownerB] != nil {
		t.Fatalf("idle shared lease b was not reclaimed when last Android split cleared")
	}
	if r := configCall(a, "a", "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat("a", 48)}); r.Code != 200 {
		t.Fatalf("exclusive acquire after clearing split failed: %d %s", r.Code, r.Body.String())
	}
}

func TestLayoutBudgetChargesActiveStreamRateNotNativeRefresh(t *testing.T) {
	a, _ := sharedFixture(t)
	a.controlOnly = false
	a.androidPlayback = nil
	a.desktopSplitPlayer = "/usr/bin/moonlight"
	a.hwProfile = &HardwareProfile{LegacyIntelXorg: false, HardwareDecode: true, MaxBitrateKbps: 32000}
	native := Display{
		Active: true, Primary: true, Connector: "DP-1", EDIDHash: "edid-144", X: 0, Y: 0,
		Current: Mode{Width: 1920, Height: 1080, Rate: 144},
		Modes:   []Mode{{Width: 1920, Height: 1080, Rate: 144}, {Width: 1920, Height: 1080, Rate: 60}},
	}
	sibling := Display{
		Active: true, Connector: "DP-2", EDIDHash: "edid-2", X: 1920, Y: 0,
		Current: Mode{Width: 1920, Height: 1080, Rate: 60},
		Modes:   []Mode{{Width: 1920, Height: 1080, Rate: 60}},
	}
	a.status.Displays = []Display{native, sibling}
	// Active stream on 144Hz DP-1 runs at 60fps, NOT 144fps.
	// Panel pixel budget is 1920*1080*75 + 1920*1080*60 = 279,936,000; charging DP-1 at native 144Hz (298,598,400) would overflow.
	a.outputs = map[string]*outputSession{
		"DP-1": {
			outputStatus: outputStatus{Connector: "DP-1", State: "streaming", Profile: &Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 12000}},
			cancel:       func() {},
		},
	}
	plan := splitPlan{Connector: "DP-2", EDID: "edid-2", ColumnWeights: []int{1, 1}, RowWeights: []int{1},
		Slots: []splitSlot{{1, 0, 0, 1, 1, true}, {2, 1, 0, 1, 1, true}}}
	change := &layoutChange{
		edit:   configEdit{Connector: "DP-2", EDID: "edid-2", Plan: &plan},
		resume: map[string][]string{"a": {"DP-2~1", "DP-2~2"}},
	}
	a.mu.Lock()
	errCode := a.layoutLimitErrorLocked(change)
	a.mu.Unlock()
	if errCode != "" {
		t.Fatalf("144Hz panel streaming at 60fps should fit legacy pixel budget alongside DP-2 split: got %s", errCode)
	}
}
