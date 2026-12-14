package main

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"testing"
	"time"

	"wyse-receiver/internal/controlcore"
)

func TestSplitLayoutPreviewGeometryAndBudget(t *testing.T) {
	plan := splitPlan{ColumnWeights: []int{1, 2}, RowWeights: []int{1}, Slots: []splitSlot{
		{ID: 1, Columns: 1, Rows: 1, Selected: true}, {ID: 2, Column: 1, Columns: 1, Rows: 1, Selected: true},
	}}
	for _, tc := range []struct{ width, height, left, right int }{
		{1366, 768, 456, 910}, {1920, 1080, 640, 1280}, {2560, 1440, 854, 1706}, {1367, 769, 456, 910},
	} {
		got, err := calculateSplit(plan, Mode{tc.width, tc.height, 60}, 7, 32000)
		if err != nil || len(got.Regions) != 2 || got.Regions[0].Width != tc.left || got.Regions[1].X != tc.left ||
			got.Regions[1].Width != tc.right || got.Regions[0].Height != tc.height-tc.height%2 || got.MinimumBitrate != 16000 || !got.BudgetFits {
			t.Fatalf("%+v: %+v, %v", tc, got, err)
		}
		if got.Regions[0].ModeSupported != (tc.left >= 640) {
			t.Fatalf("incorrect size eligibility: %+v", got)
		}
	}
	plan.ColumnWeights, plan.RowWeights = []int{1, 1, 1}, []int{1, 1, 1}
	plan.Slots = nil
	for row := 0; row < 3; row++ {
		for col := 0; col < 3; col++ {
			plan.Slots = append(plan.Slots, splitSlot{ID: row*3 + col + 1, Row: row, Column: col, Rows: 1, Columns: 1, Selected: true})
		}
	}
	preview, err := calculateSplit(plan, Mode{2560, 1440, 60}, 7, 32000)
	if err != nil || preview.Regions[1].Width != 852 || preview.Regions[3].Y != 480 || preview.MinimumBitrate != 72000 || preview.BudgetFits {
		t.Fatalf("nine-grid budget/geometry: %+v, %v", preview, err)
	}
	plan.Slots[2].Column = 1
	if _, err := calculateSplit(plan, Mode{2560, 1440, 60}, 7, 32000); err == nil {
		t.Fatal("overlapping slots accepted")
	}
}

func TestCustomGridGeometryAndPublication(t *testing.T) {
	agent, plan := sharedFixture(t)
	if configRead(t, agent, "a").Config.MaxGridAxis != 8 {
		t.Fatal("missing grid capability")
	}
	plan.ColumnWeights = []int{1, 2, 1, 2, 1, 2, 1, 2}
	plan.RowWeights = []int{1, 1, 1, 1, 1, 1, 1, 1}
	plan.Slots = nil
	for i := 0; i < 64; i++ {
		plan.Slots = append(plan.Slots, splitSlot{i + 1, i % 8, i / 8, 1, 1, false})
	}
	preview, err := calculateSplit(plan, Mode{3841, 2161, 60}, 2, 32000)
	if err != nil || len(preview.Regions) != 64 || preview.Regions[63].X != 3200 || preview.Regions[63].Y != 1890 || preview.Regions[63].Height != 270 {
		t.Fatalf("incorrect large grid: %+v %v", preview, err)
	}
	if _, err := splitEdges(1920, append(slices.Clone(plan.ColumnWeights), 1)); err == nil {
		t.Fatal("accepted more than 8 columns")
	}
	plan.Slots[63].ID = 65
	if _, err := calculateSplit(plan, Mode{1920, 1080, 60}, 1, 32000); err == nil {
		t.Fatal("out-of-range slot accepted")
	}
	plan.Slots = []splitSlot{{1, 0, 0, 8, 4, true}, {33, 0, 4, 8, 4, true}}
	status := publishFixture(t, agent, plan)
	if status.Published[1].Connector != "primary~33" || status.Published[1].Current.Width != 1080 || status.Published[1].Current.Height != 960 {
		t.Fatalf("unexpected published grid: %+v", status.Published)
	}
	rotated, err := calculateSplit(rotatePlan(plan, 90), Mode{1920, 1080, 60}, 1, 32000)
	if err != nil || rotated.Regions[1].ID != 33 || rotated.Regions[1].Width != 960 || rotated.Regions[1].Height != 1080 {
		t.Fatal("rotating merged regions changed identity or dimensions")
	}
}

func TestSplitLayoutPreviewIsReadOnlyAndVerifiesParent(t *testing.T) {
	token := strings.Repeat("a", 64)
	parent := Display{Connector: "DP1", EDIDHash: "edid", Active: true, Current: Mode{1920, 1080, 60}}
	a := Agent{saved: Saved{TokenHash: digest(token)}, status: Status{Generation: 7, Displays: []Display{parent}}}
	const path = "/v4/display/split/preview"
	const body = `{"display_generation":7,"plan":{"connector":"DP1","edid":"edid","column_weights":[1,2],"row_weights":[1],"slots":[{"id":1,"row":0,"column":0,"rows":1,"columns":1,"selected":true},{"id":2,"row":0,"column":1,"rows":1,"columns":1,"selected":false}]}}`
	request := func(payload string, authorized bool) *httptest.ResponseRecorder {
		r := httptest.NewRequest(http.MethodPost, path, strings.NewReader(payload))
		if authorized {
			r.Header.Set("Authorization", "Bearer "+token)
		}
		w := httptest.NewRecorder()
		a.handle(w, r)
		return w
	}
	if got := request(body, false); got.Code != 401 {
		t.Fatalf("unauthorized preview: %d", got.Code)
	}
	if got := request(strings.Replace(body, `"display_generation":7`, `"display_generation":6`, 1), true); got.Code != 409 {
		t.Fatalf("stale generation: %d", got.Code)
	}
	if got := request(strings.Replace(body, `"edid":"edid"`, `"edid":"replacement"`, 1), true); got.Code != 409 {
		t.Fatalf("different parent: %d", got.Code)
	}
	got := request(body, true)
	var preview splitPreview
	if got.Code != 200 || json.Unmarshal(got.Body.Bytes(), &preview) != nil || preview.MinimumBitrate != 8000 || len(preview.Regions) != 2 ||
		preview.Regions[1].Selected || preview.Regions[1].Width != 1280 {
		t.Fatalf("preview failed: %d %s", got.Code, got.Body.String())
	}
	if a.hasAnyLeaseLocked() || len(a.outputs) != 0 || a.status.Generation != 7 || a.status.Displays[0].Current != parent.Current {
		t.Fatal("preview changed playback allocation")
	}
}

func TestOutputBitrateAdmissionRejectsExhaustedBudget(t *testing.T) {
	a := Agent{hwProfile: &HardwareProfile{HardwareDecode: true, MaxBitrateKbps: 32000}, outputs: map[string]*outputSession{}}
	for _, connector := range []string{"A", "B", "C", "D"} {
		a.outputs[connector] = &outputSession{outputStatus: outputStatus{Profile: &Profile{Bitrate: 8000}}, cancel: func() {}}
	}
	requested := Profile{Bitrate: 12000}
	if _, code := a.checkOutputLocked("E", requested); code != "OUTPUT_STREAM_LIMIT" {
		t.Fatal("fifth output was admitted despite the 32 Mbps aggregate budget")
	}
	if profile, code := a.checkOutputLocked("A", requested); code != "" || profile.Bitrate != 8000 {
		t.Fatal("replacement cannot double-count its own previous stream")
	}
	delete(a.outputs, "D")
	if profile, code := a.checkOutputLocked("E", requested); code != "" || profile.Bitrate != 8000 {
		t.Fatal("new output should fit the remaining budget once one stream stops")
	}
}

func TestAndroidSplitLeaseWorkersAndTouchIsolation(t *testing.T) {
	const token = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
	const other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
	const path = "/v4/display/split"
	now := time.Now()
	parent := Display{Connector: "panel", EDIDHash: "edid", Active: true, Primary: true, Current: Mode{1920, 1080, 60}}
	primary := &androidPlayback{dir: t.TempDir()}
	primary.secondary = &androidPlayback{dir: filepath.Join(primary.dir, "secondary")}
	if err := primary.reset(); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(primary.path("ready"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	owner := digest(token)
	a := Agent{controlOnly: true, androidPlayback: primary, stateDir: t.TempDir(),
		saved:  Saved{Paired: map[string]bool{owner: true, digest(other): true}},
		lease:  controlcore.Lease{Owner: owner, Peer: "192.0.2.1", ID: "test-lease", Explicit: true, Expires: now.Add(time.Minute)},
		status: Status{Generation: 7, Displays: []Display{parent}}}
	plan := splitPlan{Connector: parent.Connector, EDID: parent.EDIDHash, ColumnWeights: []int{1, 2}, RowWeights: []int{1}, Slots: []splitSlot{
		{ID: 1, Columns: 1, Rows: 1, Selected: true}, {ID: 2, Column: 1, Columns: 1, Rows: 1, Selected: true},
	}}
	call := func(token, lease string, generation uint64, layout *splitPlan) *httptest.ResponseRecorder {
		return leaseCall(&a, http.MethodPut, path, token, lease, map[string]any{"display_generation": generation, "plan": layout})
	}
	for _, tc := range []struct {
		token, lease string
		generation   uint64
		want         int
	}{{"", "", 7, 401}, {other, a.lease.ID, 7, 409}, {token, "wrong", 7, 409}, {token, a.lease.ID, 6, 409}} {
		if got := call(tc.token, tc.lease, tc.generation, &plan); got.Code != tc.want || a.splitPlan != nil {
			t.Fatalf("invalid split request accepted, got %d want %d: %s", got.Code, tc.want, got.Body.String())
		}
	}
	if got := call(token, a.lease.ID, 7, &plan); got.Code != 200 || a.status.Generation != 8 {
		t.Fatalf("apply split: %d %s", got.Code, got.Body.String())
	}
	selected := a.statusForLocked(owner).SplitDisplays
	if len(selected) != 2 || selected[0].Current.Width != 640 || selected[1].Current.Width != 1280 || selected[1].X != 640 ||
		len(a.statusForLocked(digest(other)).SplitDisplays) != 0 {
		t.Fatalf("incorrect committed regions: %+v", selected)
	}
	if _, ok := a.resolveOutput(a.status.Displays, owner, parent.Connector, parent.EDIDHash); ok {
		t.Fatal("physical output remained available alongside its split regions")
	}
	for i, d := range selected {
		in := outputRequest{Connector: d.Connector, EDID: d.EDIDHash, Generation: 8,
			VideoPort: managedVideoPort + i*32, Profile: Profile{Width: d.Current.Width, Height: d.Current.Height, FPS: 60, Bitrate: 20000}}
		if err := a.startOutputLocked(owner, a.lease.Peer, a.lease.ID, in, d, ""); err != nil {
			t.Fatal(err)
		}
	}
	if primary.request.Output != selected[0].Connector || primary.secondary.request.Output != selected[1].Connector ||
		primary.request.Region.X != 0 || primary.secondary.request.Region.X != 640 ||
		primary.request.Profile.Bitrate+primary.secondary.request.Profile.Bitrate != androidBitrateBudget {
		t.Fatal("split requests share a player, rectangle or exceed the aggregate bitrate")
	}
	writeReport := func(worker *androidPlayback, id, state string) {
		t.Helper()
		data, _ := json.Marshal(androidPlaybackReport{ID: id, State: state})
		if err := atomicWrite(worker.path("report"), data); err != nil {
			t.Fatal(err)
		}
	}
	writeReport(primary, primary.secondary.request.ID, "first_frame")
	writeReport(primary.secondary, primary.secondary.request.ID, "first_frame")
	a.refreshAndroidPlaybackLocked(time.Now())
	left, right := a.outputs[selected[0].Connector], a.outputs[selected[1].Connector]
	if left.State != "starting" || right.State != "streaming" {
		t.Fatal("report from a different worker revealed the wrong region")
	}
	previousRequest := primary.request.ID
	siblingRequest := primary.secondary.request.ID
	writeReport(primary, previousRequest, "pair_required")
	a.refreshAndroidPlaybackLocked(time.Now())
	if left.LastError != "VIDEO_PAIR_REQUIRED" || primary.request.ID != "" || right.State != "streaming" || primary.secondary.request.ID != siblingRequest {
		t.Fatal("video certificate repair must be isolated to the mismatched region")
	}
	if err := a.startOutputLocked(owner, a.lease.Peer, a.lease.ID, left.request, selected[0], ""); err != nil {
		t.Fatal(err)
	}
	left = a.outputs[selected[0].Connector]
	a.refreshAndroidPlaybackLocked(time.Now())
	if primary.request.ID == previousRequest || left.State != "starting" || right.State != "streaming" {
		t.Fatal("the previous mismatch report affected a restarted region")
	}
	writeReport(primary, primary.request.ID, "first_frame")
	a.refreshAndroidPlaybackLocked(time.Now())
	g1 := a.grantForTouchLocked(left, owner, a.lease.ID, now)
	g2 := a.grantForTouchLocked(right, owner, a.lease.ID, now)
	g1.until, g2.until = now.Add(time.Second), now.Add(time.Second)
	a.acceptTouchFrame(touchFrame{Epoch: g2.Epoch, touchSnapshot: touchSnapshot{Contacts: []touchContact{{ID: 0, X: 100, Y: 200}}}}, now)
	if len(g1.frames) != 0 || len(g2.frames) != 1 {
		t.Fatal("touch frame crossed split regions")
	}
	writeReport(primary, primary.request.ID, "decoder_failed")
	a.refreshAndroidPlaybackLocked(time.Now())
	if left.LastError != "VIDEO_DECODER_FAILED" || a.validateTouchGrantLocked(g1, now) != nil ||
		right.State != "streaming" || a.validateTouchGrantLocked(g2, now) == nil {
		t.Fatal("a decoder failure affected the healthy sibling region")
	}
	a.releaseLeaseLocked()
	if a.splitPlan != nil || len(a.outputs) != 0 || primary.secondary.request.ID != "" || len(a.splitTouchGrants) != 0 {
		t.Fatal("release did not reclaim region playback and touch leases")
	}
}

func TestDesktopSplitAdmissionAndPlacement(t *testing.T) {
	const token = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
	const other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
	owner := digest(token)
	player := filepath.Join(t.TempDir(), "Moonlight.exe")
	if err := os.WriteFile(player, []byte("player fixture"), 0700); err != nil {
		t.Fatal(err)
	}
	parent := Display{Connector: "left", EDIDHash: "panel", Active: true, Primary: true, X: -2560, Y: -144, Current: Mode{2560, 1440, 60}}
	adjacent := Display{Connector: "right", Active: true, Current: Mode{1280, 720, 60}}
	a := Agent{controlOnly: true, platformPlayer: player, platformRegionPlacement: true, stateDir: t.TempDir(),
		saved:  Saved{Paired: map[string]bool{owner: true, digest(other): true}},
		leases: map[string]*controlcore.Lease{owner: {Owner: owner, Peer: "192.0.2.1", ID: "lease", Explicit: true, Expires: time.Now().Add(time.Minute)}},
		status: Status{Generation: 7, Displays: []Display{parent, adjacent}}}
	plan := splitPlan{Connector: parent.Connector, EDID: parent.EDIDHash, ColumnWeights: []int{1}, RowWeights: []int{1, 1}, PlaybackFPS: 45, Slots: []splitSlot{
		{ID: 1, Columns: 1, Rows: 1, Selected: true}, {ID: 2, Row: 1, Columns: 1, Rows: 1, Selected: true},
	}}
	call := func(generation uint64, layout *splitPlan) *httptest.ResponseRecorder {
		return leaseCall(&a, http.MethodPut, "/v4/display/split", token, "lease", map[string]any{"display_generation": generation, "plan": layout})
	}
	a.platformRegionPlacement = false
	if got := call(7, &plan); got.Code != 501 {
		t.Fatalf("legacy shell accepted region playback: %d %s", got.Code, got.Body)
	}
	a.platformRegionPlacement = true
	a.platformWindowMode = "windowed"
	if got := call(7, &plan); got.Code != 501 {
		t.Fatalf("windowed shell accepted region playback: %d %s", got.Code, got.Body)
	}
	a.platformWindowMode = "fullscreen"
	a.externalCast = &CastStatus{Connector: parent.Connector}
	if got := call(7, &plan); got.Code != 409 {
		t.Fatalf("layout displaced an active cast: %d %s", got.Code, got.Body)
	}
	a.externalCast = nil
	otherOwner := digest(other)
	a.leases[otherOwner] = &controlcore.Lease{Owner: otherOwner, Peer: "192.0.2.2", ID: "other-lease", Explicit: true, Expires: time.Now().Add(time.Minute)}
	foreignProfile := Profile{Width: 1280, Height: 720, FPS: 60, Bitrate: 8000}
	a.outputs = map[string]*outputSession{adjacent.Connector: {outputStatus: outputStatus{Profile: &foreignProfile}, owner: otherOwner, cancel: func() {}}}
	if got := call(7, &plan); got.Code != 409 || a.outputs[adjacent.Connector] == nil {
		t.Fatalf("split overbooked the device or discarded another host's output: %d %s", got.Code, got.Body)
	}
	delete(a.outputs, adjacent.Connector)
	if got := call(7, &plan); got.Code != 200 {
		t.Fatalf("desktop split apply failed: %d %s", got.Code, got.Body)
	}
	status := a.statusForRequestLocked(owner, true)
	if !status.SplitPlayback || status.SplitMaxWidth != 3840 || status.SplitBudgetKbps != desktopSplitBitrate || len(status.SplitDisplays) != 2 {
		t.Fatalf("incorrect desktop capability or logical displays: %+v", status)
	}
	top, bottom := status.SplitDisplays[0], status.SplitDisplays[1]
	if bottom.X != 0 || bottom.Y != 720 || bottom.Current != (Mode{2560, 720, 45}) {
		t.Fatalf("absolute desktop offset leaked onto the protocol: %+v", bottom)
	}
	if physical, absolute, ok := splitDesktopPlacement(a.status.Displays, bottom); !ok || physical.Connector != "left" || absolute.X != -2560 || absolute.Y != 576 {
		t.Fatalf("incorrect physical placement: %+v %+v %v", physical, absolute, ok)
	}
	outside := bottom
	outside.X = 1
	if _, _, ok := splitDesktopPlacement(a.status.Displays, outside); ok {
		t.Fatal("accepted a region that overlaps the next physical monitor")
	}
	if !a.busyStreamConnectorsLocked()[parent.Connector] || a.tryBeginExternalCast(&CastStatus{Connector: parent.Connector}) {
		t.Fatal("split parent was not reserved against external casting")
	}
	if remote := a.statusForRequestLocked(digest(other), true); len(remote.SplitDisplays) != 0 ||
		!slices.ContainsFunc(remote.Outputs, func(output outputStatus) bool { return output.Connector == parent.Connector && output.Occupied }) {
		t.Fatal("another host must see the physical output occupied without seeing the split regions")
	}
	requested := Profile{Width: 2560, Height: 720, FPS: 45, Bitrate: desktopSplitBitrate}
	if fitted, code := a.checkOutputLocked(top.Connector, requested); code != "" || fitted.Bitrate != desktopSplitBitrate-8000 {
		t.Fatal("the first stream failed to reserve its sibling's minimum bitrate")
	}
	if _, code := a.checkOutputLocked(adjacent.Connector, Profile{Width: 1280, Height: 720, FPS: 60, Bitrate: 8000}); code != "OUTPUT_STREAM_LIMIT" {
		t.Fatal("a third stream took a reserved split decoder")
	}
	channel := make(chan struct{})
	close(channel)
	a.outputs = map[string]*outputSession{
		top.Connector:    {outputStatus: outputStatus{Connector: top.Connector, State: "placing", Profile: &requested}, display: top, parent: parent, owner: owner, placementID: "current", cancel: func() {}, done: channel},
		bottom.Connector: {outputStatus: outputStatus{Connector: bottom.Connector, State: "placing", Profile: &requested}, display: bottom, parent: parent, owner: owner, placementID: "sibling", cancel: func() {}, done: channel},
	}
	if remote := a.statusForRequestLocked(digest(other), true); remote.Usage != "owned" || len(remote.Outputs) != 1 ||
		remote.Outputs[0].Connector != parent.Connector || !remote.Outputs[0].Occupied {
		t.Fatalf("active split routes leaked through shared status: %+v", remote.Outputs)
	}
	a.updateLocalPlacement("retired", true)
	if a.outputs[top.Connector].State != "placing" {
		t.Fatal("late acknowledgment exposed a new session")
	}
	a.updateLocalPlacement("current", true)
	a.updateLocalPlacement("sibling", false)
	if a.outputs[top.Connector].State != "rendering_unverified" || a.outputs[bottom.Connector].LastError != "DISPLAY_CHANGED" {
		t.Fatal("region placement failure stopped a healthy sibling or advanced the wrong player")
	}
	shifted := parent
	shifted.X -= 20
	a.checkOutputsLocked([]Display{shifted, adjacent})
	if a.outputs[top.Connector].LastError != "DISPLAY_CHANGED" {
		t.Fatal("movement of the physical parent left a visible stream in the old rectangle")
	}
	if got := call(8, nil); got.Code != 200 || a.busyStreamConnectorsLocked()[parent.Connector] || a.leases[otherOwner] == nil {
		t.Fatalf("return to full-screen left the physical parent reserved: %d %s", got.Code, got.Body)
	}
}
