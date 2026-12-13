package main

import (
	"bytes"
	"context"
	"crypto/tls"
	"encoding/json"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"
)

func TestDesktopConfigurationInterop(t *testing.T) {
	executable := os.Getenv("SCREENBRIDGE_DESKTOP_INTEROP_TEST")
	if executable == "" {
		t.Skip("Set SCREENBRIDGE_DESKTOP_INTEROP_TEST to the Windows test executable")
	}
	agent, _ := sharedFixture(t)
	certificate, fingerprint, err := ensureTLS(agent.stateDir)
	if err != nil {
		t.Fatal(err)
	}
	agent.fingerprint = fingerprint
	listener, err := net.Listen("tcp4", "127.0.0.1:47995")
	if err != nil {
		t.Fatal(err)
	}
	server := &http.Server{Handler: http.HandlerFunc(agent.handle), TLSConfig: &tls.Config{MinVersion: tls.VersionTLS12, Certificates: []tls.Certificate{certificate}}}
	go server.ServeTLS(listener, "", "")
	defer server.Close()
	ctx, stop := context.WithTimeout(context.Background(), 40*time.Second)
	defer stop()
	command := exec.CommandContext(ctx, executable, "--config-interop")
	command.Stdin = strings.NewReader(fingerprint + "\n")
	output, err := command.CombinedOutput()
	if err != nil {
		t.Fatalf("interop failed: %v %s", err, output)
	}
	t.Log(string(output))
}

func sharedFixture(t *testing.T) (*Agent, splitPlan) {
	t.Helper()
	bridge := &androidPlayback{dir: t.TempDir()}
	bridge.secondary = &androidPlayback{dir: filepath.Join(bridge.dir, "secondary")}
	if err := bridge.reset(); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(bridge.path("ready"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	mode := Mode{1080, 1920, 60}
	parent := Display{Connector: "primary", Current: mode, Modes: []Mode{mode}, Active: true, Primary: true}
	agent := &Agent{controlOnly: true, androidPlayback: bridge, stateDir: t.TempDir(), saved: Saved{DeviceID: configID(), Paired: map[string]bool{}}, status: Status{Displays: []Display{parent}, Display: parent, Generation: 1}}
	for _, host := range []string{"a", "b", "c"} {
		agent.saved.Paired[digest(strings.Repeat(host, 64))] = true
	}
	agent.bumpConfigLocked()
	agent.displayKey = displayIdentity(agent.status.Displays)
	agent.platformDisplays = func() []Display { return []Display{parent} }
	agent.rotateScreen = func(current Display, angle int) error {
		if (angle-current.Rotation)%180 != 0 {
			parent.Current.Width, parent.Current.Height = current.Current.Height, current.Current.Width
		}
		parent.Modes = []Mode{parent.Current}
		parent.Rotation = angle
		return nil
	}
	return agent, splitPlan{Connector: "primary", ColumnWeights: []int{1}, RowWeights: []int{1, 1}, Slots: []splitSlot{{1, 0, 0, 1, 1, true}, {4, 0, 1, 1, 1, true}}}
}

func configCall(agent *Agent, host, method, path string, body any) *httptest.ResponseRecorder {
	encoded, _ := json.Marshal(body)
	request := httptest.NewRequest(method, path, bytes.NewReader(encoded))
	request.RemoteAddr = "192.0.2." + map[string]string{"a": "1", "b": "2", "c": "3"}[host] + ":5500"
	request.Header.Set("Authorization", "Bearer "+strings.Repeat(host, 64))
	request.Header.Set(clientProtocolHeader, "3")
	request.Header.Set(sharingHeader, "per-output")
	request.Header.Set("X-ScreenBridge-Config", "5")
	if path != "/v3/lease/acquire" {
		request.Header.Set(leaseHeader, strings.Repeat(host, 48))
	}
	result := httptest.NewRecorder()
	agent.handle(result, request)
	return result
}

func configRead(t *testing.T, agent *Agent, host string) Status {
	t.Helper()
	resp := configCall(agent, host, "GET", "/v1/status", nil)
	var status Status
	if resp.Code != 200 || json.Unmarshal(resp.Body.Bytes(), &status) != nil || status.Config == nil {
		t.Fatalf("no configuration for %s: %d", host, resp.Code)
	}
	return status
}

func TestConfigSyncAllPeersAndConflict(t *testing.T) {
	agent, _ := sharedFixture(t)
	initial := configRead(t, agent, "b")
	responses := make(chan *httptest.ResponseRecorder, 2)
	for _, host := range []string{"b", "c"} {
		go func() { responses <- configCall(agent, host, "GET", "/v5/changes?after="+initial.Config.Cursor, nil) }()
	}
	name := "会议室副屏"
	edit := configEdit{Epoch: initial.Config.Epoch, Revision: initial.Config.Revision, Name: &name}
	if result := configCall(agent, "a", "PATCH", "/v5/config", edit); result.Code != 200 {
		t.Fatal(result.Code)
	}
	for range 2 {
		select {
		case response := <-responses:
			var status Status
			if json.Unmarshal(response.Body.Bytes(), &status) != nil || status.Config == nil || status.Config.Name != name || status.Generation != initial.Generation {
				t.Fatal("observer missed configuration or display reset")
			}
		case <-time.After(3 * time.Second):
			t.Fatal("observer timed out")
		}
	}
	if response := configCall(agent, "b", "PATCH", "/v5/config", edit); response.Code != 409 || !strings.Contains(response.Body.String(), "CONFIG_CHANGED") {
		t.Fatal("stale edit was not rejected")
	}
	var saved Saved
	data, err := os.ReadFile(filepath.Join(agent.stateDir, "agent.json"))
	if err != nil || json.Unmarshal(data, &saved) != nil || saved.Config.Name != name || saved.Config.Revision != 2 {
		t.Fatal("configuration not persisted")
	}
	delete(agent.saved.Paired, digest(strings.Repeat("b", 64)))
	if result := configCall(agent, "b", "GET", "/v5/config", nil); result.Code != 401 {
		t.Fatal("revoked peer received config")
	}
}

func publishFixture(t *testing.T, agent *Agent, plan splitPlan) Status {
	t.Helper()
	initial := configRead(t, agent, "a")
	edit := configEdit{Epoch: initial.Config.Epoch, Revision: initial.Config.Revision, Generation: initial.Generation, Connector: plan.Connector, Plan: &plan}
	if result := configCall(agent, "a", "PATCH", "/v5/config", edit); result.Code != 200 {
		t.Fatalf("publish: %s", result.Body.String())
	}
	status := configRead(t, agent, "b")
	if len(status.Published) != 2 {
		t.Fatal("unclaimed regions not published")
	}
	return status
}

func TestRegionTwoHostsAndLeaseIsolation(t *testing.T) {
	agent, plan := sharedFixture(t)
	status := publishFixture(t, agent, plan)
	var old Status
	legacy := leaseCall(agent, "GET", "/v1/status", strings.Repeat("c", 64), "", nil)
	if json.Unmarshal(legacy.Body.Bytes(), &old) != nil || len(old.Outputs) != 1 || !old.Outputs[0].Occupied || len(old.Published) != 0 {
		t.Fatal("legacy client saw available whole screen")
	}
	targets := []regionTarget{}
	for index, host := range []string{"a", "b"} {
		if response := configCall(agent, host, "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat(host, 48)}); response.Code != 200 {
			t.Fatal("lease", response.Code)
		}
		region := status.Published[index]
		target := regionTarget{region.Connector, region.RegionID, configID()}
		targets = append(targets, target)
		edit := configEdit{Epoch: status.Config.Epoch, Generation: status.Generation, Regions: []regionTarget{target}}
		if result := configCall(agent, host, "POST", "/v5/regions/claim", edit); result.Code != 200 {
			t.Fatal("claim", result.Code, result.Body.String())
		}
		request := outputRequest{Connector: target.Connector, ClaimID: target.ClaimID, Generation: status.Generation, VideoPort: managedVideoPort + 32, Profile: Profile{Width: 1080, Height: 960, FPS: 60, Bitrate: 10000}}
		if result := configCall(agent, host, "PUT", "/v2/output/apply", request); result.Code != 202 {
			t.Fatal("start", result.Code, result.Body.String())
		}
	}
	if agent.androidPlayback.request.Host == agent.androidPlayback.secondary.request.Host {
		t.Fatal("both regions routed to one host")
	}
	for _, worker := range []*androidPlayback{agent.androidPlayback, agent.androidPlayback.secondary} {
		data, _ := json.Marshal(androidPlaybackReport{ID: worker.request.ID, State: "first_frame"})
		if err := atomicWrite(worker.path("report"), data); err != nil {
			t.Fatal(err)
		}
	}
	agent.refreshAndroidPlaybackLocked(time.Now())
	if after := configRead(t, agent, "a"); len(after.Outputs) != 2 || after.Usage != "owned" || after.Outputs[0].State != "streaming" || !after.Outputs[1].Occupied || after.Outputs[1].Profile != nil {
		t.Fatal("unexpected ownership view")
	}
	if result := configCall(agent, "a", "POST", "/v2/output/stop", map[string]string{"connector": targets[1].Connector}); result.Code != 409 {
		t.Fatal("stopped sibling")
	}
	if result := configCall(agent, "a", "PATCH", "/v5/config", configEdit{Epoch: status.Config.Epoch, Revision: status.Config.Revision, Generation: status.Generation, Clear: true, Connector: plan.Connector}); result.Code != 409 {
		t.Fatal("cleared active layout")
	}
	if result := configCall(agent, "a", "POST", "/v3/lease/release", nil); result.Code != 200 {
		t.Fatal("release failed")
	}
	if len(agent.claims) != 1 || len(agent.outputs) != 1 || agent.outputs[targets[1].Connector].State != "streaming" || len(configRead(t, agent, "c").Published) != 2 {
		t.Fatal("other host or persistent layout interrupted")
	}
}

func TestRegionClaimRace(t *testing.T) {
	agent, plan := sharedFixture(t)
	status := publishFixture(t, agent, plan)
	region := status.Published[0]
	var group sync.WaitGroup
	codes := make(chan int, 2)
	for _, host := range []string{"a", "b"} {
		configCall(agent, host, "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat(host, 48)})
		group.Add(1)
		go func() {
			defer group.Done()
			codes <- configCall(agent, host, "POST", "/v5/regions/claim", configEdit{Epoch: status.Config.Epoch, Generation: status.Generation, Regions: []regionTarget{{region.Connector, region.RegionID, configID()}}}).Code
		}()
	}
	group.Wait()
	if <-codes+<-codes != 609 || len(agent.claims) != 1 {
		t.Fatal("two simultaneous claims did not produce exactly one winner")
	}
}

func TestConfigRotationConfirmAndRollback(t *testing.T) {
	agent, plan := sharedFixture(t)
	status := publishFixture(t, agent, plan)
	for _, confirm := range []bool{false, true} {
		angle := 90
		edit := configEdit{Epoch: status.Config.Epoch, Revision: status.Config.Revision, Generation: status.Generation, Connector: plan.Connector, Angle: &angle}
		result := configCall(agent, "a", "POST", "/v5/screens/trial", edit)
		var trial struct {
			ID string `json:"trial_id"`
		}
		if result.Code != 200 || json.Unmarshal(result.Body.Bytes(), &trial) != nil || trial.ID == "" {
			t.Fatal("orientation trial", result.Code, result.Body.String())
		}
		if response := configCall(agent, "b", "POST", "/v5/screens/confirm", configEdit{TrialID: trial.ID}); response.Code != 409 {
			t.Fatal("another owner confirmed trial")
		}
		path := "/v5/screens/revert"
		if confirm {
			path = "/v5/screens/confirm"
		}
		if response := configCall(agent, "a", "POST", path, configEdit{TrialID: trial.ID}); response.Code != 200 {
			t.Fatal("finish rotation", response.Code)
		}
		after := configRead(t, agent, "b")
		if after.Config.Rotating != "" || len(after.Published) != 2 || after.Published[0].RegionID != status.Published[0].RegionID {
			t.Fatal("rotation lost region")
		}
		if confirm && (after.Published[0].X != 960 || after.Published[0].Current.Width != 960 || after.Config.Revision != status.Config.Revision+1) {
			t.Fatal("wrong rotated position or revision")
		}
		if !confirm && (after.Displays[0].Rotation != 0 || after.Config.Revision != status.Config.Revision) {
			t.Fatal("failed rollback")
		}
		status = after
	}
}

func TestPrivateRegionAccessAndLayoutMigration(t *testing.T) {
	agent, plan := sharedFixture(t)
	status := configRead(t, agent, "a")
	edit := configEdit{Epoch: status.Config.Epoch, Revision: status.Config.Revision, Generation: status.Generation, Connector: plan.Connector, Plan: &plan, Private: true}
	if result := configCall(agent, "a", "PATCH", "/v5/config", edit); result.Code != 200 {
		t.Fatal(result.Code)
	}
	before := configRead(t, agent, "a")
	observer := configRead(t, agent, "b")
	if len(observer.Published) != 2 || len(observer.Outputs) != 2 || !observer.Outputs[0].Occupied || observer.Usage != "busy" {
		t.Fatal("private regions available to another host")
	}
	for _, host := range []string{"a", "b"} {
		if result := configCall(agent, host, "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat(host, 48)}); result.Code != 200 {
			t.Fatal(result.Code)
		}
	}
	region := before.Published[0]
	claim := configEdit{Epoch: before.Config.Epoch, Generation: before.Generation, Regions: []regionTarget{{region.Connector, region.RegionID, configID()}}}
	if result := configCall(agent, "b", "POST", "/v5/regions/claim", claim); result.Code != 409 {
		t.Fatal("another host claimed a private region")
	}
	edit.Revision = before.Config.Revision
	edit.Generation = before.Generation
	edit.Private = false
	if result := configCall(agent, "b", "PATCH", "/v5/config", edit); result.Code != 409 {
		t.Fatal("another host republished a private layout")
	}
	if result := configCall(agent, "a", "PATCH", "/v5/config", edit); result.Code != 200 {
		t.Fatal(result.Code)
	}
	if result := configCall(agent, "b", "POST", "/v5/regions/claim", claim); result.Code != 409 {
		t.Fatal("stale generation accepted")
	}
	after := configRead(t, agent, "b")
	claim.Generation = after.Generation
	if result := configCall(agent, "b", "POST", "/v5/regions/claim", claim); result.Code != 200 {
		t.Fatal("new public layout not usable")
	}
	if result := configCall(agent, "a", "POST", "/v5/regions/release", claim); result.Code != 409 {
		t.Fatal("foreign release accepted")
	}
	old := agent.claims[region.Connector]
	old.Deadline = time.Now().Add(-time.Second)
	agent.claims[region.Connector] = old
	if len(configRead(t, agent, "a").Outputs) != 0 {
		t.Fatal("failed reservation was not reclaimed")
	}
}

func TestOrientationTimeoutAndConfigRestart(t *testing.T) {
	if testing.Short() {
		t.Skip("real timeout")
	}
	agent, plan := sharedFixture(t)
	status := publishFixture(t, agent, plan)
	angle := 270
	edit := configEdit{Epoch: status.Config.Epoch, Revision: status.Config.Revision, Generation: status.Generation, Angle: &angle, Connector: plan.Connector}
	if response := configCall(agent, "a", "POST", "/v5/screens/trial", edit); response.Code != 200 {
		t.Fatal(response.Code)
	}
	if current := configRead(t, agent, "b"); current.Displays[0].Rotation != 270 || current.Config.Rotating != "primary" {
		t.Fatal("missing tentative direction")
	}
	deadline := time.Now().Add(19 * time.Second)
	for time.Now().Before(deadline) {
		time.Sleep(250 * time.Millisecond)
		current := configRead(t, agent, "b")
		if current.Config.Rotating != "" {
			continue
		}
		if current.Displays[0].Rotation != 0 || current.Config.Revision != status.Config.Revision || len(current.Published) != 2 {
			t.Fatal("trial did not revert")
		}
		var saved Saved
		data, err := os.ReadFile(filepath.Join(agent.stateDir, "agent.json"))
		if err != nil || json.Unmarshal(data, &saved) != nil || saved.Recovery != nil || len(saved.Config.Layouts) != 1 {
			t.Fatal("rollback did not persist")
		}
		restarted, _ := sharedFixture(t)
		restarted.saved = saved
		if after := configRead(t, restarted, "c"); after.Config.Epoch != status.Config.Epoch || after.Config.Cursor == status.Config.Cursor || after.Published[0].RegionID != status.Published[0].RegionID {
			t.Fatal("restart lost layout or reused cursor")
		}
		return
	}
	t.Fatal("timeout did not restore original orientation")
}

func TestDirectionTransformAndConflict(t *testing.T) {
	agent, plan := sharedFixture(t)
	plan.RowWeights = []int{2, 1}
	for _, angle := range []int{0, 90, 180, 270} {
		rotated := rotatePlan(plan, angle)
		restored := rotatePlan(rotated, -angle)
		before, _ := json.Marshal(plan)
		after, _ := json.Marshal(restored)
		if !bytes.Equal(before, after) {
			t.Fatalf("rotation %d changed the source geometry", angle)
		}
	}
	plan.RowWeights = []int{1, 1}
	status := publishFixture(t, agent, plan)
	target := status.Published[0]
	configCall(agent, "b", "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat("b", 48)})
	claim := configEdit{Epoch: status.Config.Epoch, Generation: status.Generation, Regions: []regionTarget{{target.Connector, target.RegionID, configID()}}}
	if result := configCall(agent, "b", "POST", "/v5/regions/claim", claim); result.Code != 200 {
		t.Fatal(result.Code)
	}
	angle := 90
	edit := configEdit{Epoch: status.Config.Epoch, Generation: status.Generation, Revision: status.Config.Revision, Connector: plan.Connector, Angle: &angle}
	if result := configCall(agent, "a", "POST", "/v5/screens/trial", edit); result.Code != 409 || agent.trial != nil {
		t.Fatal("rotated over a foreign reservation")
	}
	configCall(agent, "b", "POST", "/v3/lease/release", nil)
	if result := configCall(agent, "a", "POST", "/v5/screens/trial", edit); result.Code != 200 {
		t.Fatal(result.Code)
	}
	if len(configRead(t, agent, "b").Published) != 0 {
		t.Fatal("regions exposed before rotation confirmed")
	}
	name := "Changed during trial"
	if result := configCall(agent, "c", "PATCH", "/v5/config", configEdit{Epoch: edit.Epoch, Revision: edit.Revision, Name: &name}); result.Code != 200 {
		t.Fatal(result.Code)
	}
	if result := configCall(agent, "a", "POST", "/v5/screens/confirm", configEdit{TrialID: agent.trial.ID}); result.Code != 200 || agent.saved.Config.Name != name {
		t.Fatal("confirmation lost a concurrent edit")
	}
}

func TestStaleLayoutDoesNotBlockWholeScreenAndInvalidClaimReturns422(t *testing.T) {
	agent, plan := sharedFixture(t)
	_ = publishFixture(t, agent, plan)
	// Replace the physical monitor behind "primary" with a different EDID so the saved layout is stale.
	agent.mu.Lock()
	agent.status.Displays[0].EDIDHash = "edid-replaced"
	staleLayout := agent.activeLayoutForLocked(agent.status.Displays, "primary")
	resolved, ok := agent.resolveOutput(agent.status.Displays, "a", "primary", "edid-replaced")
	agent.mu.Unlock()
	if staleLayout != nil {
		t.Fatal("stale layout with mismatched EDID should not be treated as active")
	}
	if !ok || resolved.Connector != "primary" {
		t.Fatalf("stale layout must not block whole-screen resolution: ok=%v resolved=%+v", ok, resolved)
	}
	// Invalid empty region list in /v5/regions/claim must return 422 INVALID_REQUEST, not 409.
	if r := configCall(agent, "a", "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat("a", 48)}); r.Code != 200 {
		t.Fatalf("acquire failed: %d %s", r.Code, r.Body.String())
	}
	s := configRead(t, agent, "a")
	if r := configCall(agent, "a", "POST", "/v5/regions/claim", configEdit{Epoch: s.Config.Epoch, Generation: s.Generation, Regions: nil}); r.Code != 422 {
		t.Fatalf("expected 422 INVALID_REQUEST for empty regions claim, got %d %s", r.Code, r.Body.String())
	}
}

func TestExternalRotationPreservesIncompatibleLayoutWithoutBlockingWholeScreen(t *testing.T) {
	agent, _ := sharedFixture(t)
	wide := Display{Active: true, Primary: true, Connector: "primary", EDIDHash: "edid-rot", Current: Mode{Width: 1920, Height: 1080, Rate: 60}}
	agent.mu.Lock()
	agent.status.Displays = []Display{wide}
	agent.saved.Config.Layouts = []publishedLayout{{
		Plan: splitPlan{
			Connector: "primary", EDID: "edid-rot",
			ColumnWeights: []int{1}, RowWeights: []int{1, 1, 1},
			Slots: []splitSlot{{1, 0, 0, 1, 1, true}, {2, 0, 1, 1, 1, true}},
		},
		IDs: map[int]string{1: "s1", 2: "s2"},
	}}
	// External rotation switches to 800x1920 (rotated 3 columns -> 266px < 320px min region width).
	// Layout must be preserved for explicit user inspection/clearing, yet MUST NOT block whole-screen connection.
	tall := Display{Active: true, Primary: true, Connector: "primary", EDIDHash: "edid-rot", Rotation: 90, Current: Mode{Width: 800, Height: 1920, Rate: 60}}
	agent.updateDisplaysLocked([]Display{tall})
	remaining := len(agent.saved.Config.Layouts)
	active := agent.activeLayoutForLocked(agent.status.Displays, "primary")
	resolved, ok := agent.resolveOutput(agent.status.Displays, "a", "primary", "edid-rot")
	agent.mu.Unlock()
	if remaining != 1 {
		t.Fatalf("incompatible layout after external rotation should be retained for user inspection, got %d", remaining)
	}
	if active != nil || !ok || resolved.Connector != "primary" {
		t.Fatalf("incompatible layout must not block whole-screen use: active=%v ok=%v resolved=%+v", active, ok, resolved)
	}
}

func TestConfigIdleAndTrialRejectForeignExclusiveLease(t *testing.T) {
	agent, plan := sharedFixture(t)
	if r := configCall(agent, "a", "POST", "/v3/lease/acquire", map[string]string{"id": strings.Repeat("a", 48)}); r.Code != 200 {
		t.Fatalf("acquire failed: %d", r.Code)
	}
	s := configRead(t, agent, "b")
	idle := 600
	if r := configCall(agent, "b", "PATCH", "/v5/config", configEdit{Epoch: s.Config.Epoch, Revision: s.Config.Revision, IdleSeconds: &idle}); r.Code != 409 {
		t.Fatalf("foreign host changed idle seconds under exclusive lease: %d %s", r.Code, r.Body.String())
	}
	angle := 90
	if r := configCall(agent, "b", "POST", "/v5/screens/trial", configEdit{Epoch: s.Config.Epoch, Revision: s.Config.Revision, Generation: s.Generation, Connector: plan.Connector, Angle: &angle}); r.Code != 409 {
		t.Fatalf("foreign host started rotation trial under exclusive lease: %d %s", r.Code, r.Body.String())
	}
}
