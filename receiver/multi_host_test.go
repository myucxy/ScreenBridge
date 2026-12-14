package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"encoding/binary"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func sharedCall(a *Agent, method, path, token, lease, remoteAddr string, body any) *httptest.ResponseRecorder {
	var reader bytes.Buffer
	if body != nil {
		_ = json.NewEncoder(&reader).Encode(body)
	}
	req := httptest.NewRequest(method, path, &reader)
	req.RemoteAddr = remoteAddr
	if token != "" {
		req.Header.Set("Authorization", "Bearer "+token)
	}
	if lease != "" {
		req.Header.Set(leaseHeader, lease)
	}
	req.Header.Set(clientProtocolHeader, "3")
	req.Header.Set(sharingHeader, "per-output")
	rec := httptest.NewRecorder()
	a.handle(rec, req)
	return rec
}

func makeDualDisplayAgent(t *testing.T, tokens ...string) *Agent {
	t.Helper()
	paired := make(map[string]bool, len(tokens))
	for _, tok := range tokens {
		paired[digest(tok)] = true
	}
	displays := []Display{
		{
			Connector: "DP1", Active: true, Primary: true, X: 0, Y: 0, EDIDHash: "edid-1", Number: 1,
			Current: Mode{Width: 1920, Height: 1080, Rate: 60},
			Modes:   []Mode{{Width: 1920, Height: 1080, Rate: 60}},
		},
		{
			Connector: "DP2", Active: true, Primary: false, X: 1920, Y: 0, EDIDHash: "edid-2", Number: 2,
			Current: Mode{Width: 1920, Height: 1080, Rate: 60},
			Modes:   []Mode{{Width: 1920, Height: 1080, Rate: 60}},
		},
	}
	a := &Agent{
		stateDir: t.TempDir(),
		dataDir:  t.TempDir(),
		saved:    Saved{DeviceID: "dev-multi", Paired: paired},
		status:   Status{State: "waiting_host", Generation: 1, Displays: displays, Display: displays[0]},
		platformDisplays: func() []Display {
			return displays
		},
	}
	return a
}

func TestMultiHostConcurrentPerOutputSharing(t *testing.T) {
	tokenA := strings.Repeat("a", 64)
	tokenB := strings.Repeat("b", 64)
	tokenC := strings.Repeat("c", 64)
	leaseA := strings.Repeat("1", 48)
	leaseB := strings.Repeat("2", 48)
	a := makeDualDisplayAgent(t, tokenA, tokenB, tokenC)
	ownerA, ownerB := digest(tokenA), digest(tokenB)

	// Host A and Host B acquire concurrent shared leases.
	if res := sharedCall(a, "POST", "/v3/lease/acquire", tokenA, "", "192.0.2.10:50001", map[string]string{"id": leaseA}); res.Code != 200 {
		t.Fatalf("host A lease failed: %d %s", res.Code, res.Body)
	}
	if res := sharedCall(a, "POST", "/v3/lease/acquire", tokenB, "", "192.0.2.20:50002", map[string]string{"id": leaseB}); res.Code != 200 {
		t.Fatalf("host B shared lease failed: %d %s", res.Code, res.Body)
	}

	// Simulate active stream by Host A on DP1.
	ctxA, cancelA := context.WithCancel(context.Background())
	defer cancelA()
	doneA := make(chan struct{})
	go func() { <-ctxA.Done(); close(doneA) }()
	a.outputs = map[string]*outputSession{
		"DP1": {
			outputStatus: outputStatus{
				Connector: "DP1",
				State:     "streaming",
				Profile:   &Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 20000},
				Codec:     "H.264",
			},
			owner:   ownerA,
			peer:    "192.0.2.10",
			leaseID: leaseA,
			display: a.status.Displays[0],
			cancel:  cancelA,
			done:    doneA,
		},
	}
	a.status.Layout = "outputs"

	a.outputs["DP1"].Stats = &OutputStats{RenderedFPS: 57, observed: time.Now()}
	own := sharedCall(a, "GET", "/v1/status", tokenA, leaseA, "192.0.2.10:50001", nil)
	var stA Status
	if own.Code != 200 || json.Unmarshal(own.Body.Bytes(), &stA) != nil || len(stA.Outputs) != 1 || stA.Outputs[0].Stats == nil || stA.Outputs[0].Stats.RenderedFPS != 57 {
		t.Fatal("the active host did not receive live output stats")
	}

	// Host B (with lease) checks status: sees Usage="owned" for its own lease and DP1 occupied WITHOUT leaking A's profile/IP.
	resB := sharedCall(a, "GET", "/v1/status", tokenB, leaseB, "192.0.2.20:50002", nil)
	if resB.Code != 200 {
		t.Fatalf("host B status failed: %d %s", resB.Code, resB.Body)
	}
	var stB Status
	if err := json.Unmarshal(resB.Body.Bytes(), &stB); err != nil {
		t.Fatal(err)
	}
	if stB.Usage != "owned" {
		t.Fatalf("expected Usage=owned for leased host B, got %q", stB.Usage)
	}
	// Unleased host C sees Usage="shared" while free display DP2 remains.
	resCBefore := sharedCall(a, "GET", "/v1/status", tokenC, "", "192.0.2.30:50003", nil)
	var stCBefore Status
	if err := json.Unmarshal(resCBefore.Body.Bytes(), &stCBefore); err != nil {
		t.Fatal(err)
	}
	if stCBefore.Usage != "shared" {
		t.Fatalf("expected Usage=shared for unleased host C while DP2 is free, got %q", stCBefore.Usage)
	}
	// Shared lease must be rejected on legacy v1 receiver-wide playback.
	if v1Res := sharedCall(a, "POST", "/v1/video/pair", tokenB, leaseB, "192.0.2.20:50002", nil); v1Res.Code != 409 {
		t.Fatalf("expected 409 RECEIVER_IN_USE for shared lease calling /v1/video/pair, got %d %s", v1Res.Code, v1Res.Body)
	}
	if stB.Host != "192.0.2.20" {
		t.Fatalf("expected Host=B's own IP, got %q", stB.Host)
	}
	if len(stB.Outputs) != 1 || stB.Outputs[0].Connector != "DP1" || !stB.Outputs[0].Occupied || stB.Outputs[0].State != "in_use" {
		t.Fatalf("expected sanitized occupied DP1 for B, got %+v", stB.Outputs)
	}
	if stB.Outputs[0].Profile != nil || stB.Outputs[0].Codec != "" || stB.Outputs[0].Stats != nil {
		t.Fatalf("privacy leak: B received A's profile/codec: %+v", stB.Outputs[0])
	}

	// Host B must NOT be able to stop Host A's DP1.
	if stopB := sharedCall(a, "POST", "/v2/output/stop", tokenB, leaseB, "192.0.2.20:50002", map[string]string{"connector": "DP1"}); stopB.Code != 409 || !strings.Contains(stopB.Body.String(), "OUTPUT_IN_USE") {
		t.Fatalf("expected 409 OUTPUT_IN_USE when B stops A's DP1, got %d %s", stopB.Code, stopB.Body)
	}

	// Simulate active stream by Host B on DP2.
	ctxB, cancelB := context.WithCancel(context.Background())
	defer cancelB()
	doneB := make(chan struct{})
	go func() { <-ctxB.Done(); close(doneB) }()
	a.outputs["DP2"] = &outputSession{
		outputStatus: outputStatus{Connector: "DP2", State: "streaming"},
		owner:        ownerB,
		peer:         "192.0.2.20",
		leaseID:      leaseB,
		display:      a.status.Displays[1],
		cancel:       cancelB,
		done:         doneB,
	}

	// 3rd host C sees Usage=busy because both DP1 and DP2 are occupied.
	resC := sharedCall(a, "GET", "/v1/status", tokenC, "", "192.0.2.30:50003", nil)
	var stC Status
	if err := json.Unmarshal(resC.Body.Bytes(), &stC); err != nil {
		t.Fatal(err)
	}
	if stC.Usage != "busy" || len(stC.Outputs) != 2 || !stC.Outputs[0].Occupied || !stC.Outputs[1].Occupied {
		t.Fatalf("expected busy with 2 occupied outputs for C, got usage=%q outputs=%+v", stC.Usage, stC.Outputs)
	}

	// Host A stops its session -> only DP1 stops; Host B's DP2 stays running AND PerOutputMaxBitrateKbps stays stable (no oscillation back to 0 while both hold leases).
	if stopA := sharedCall(a, "POST", "/v1/session/stop", tokenA, leaseA, "192.0.2.10:50001", nil); stopA.Code != 200 {
		t.Fatalf("host A session stop failed: %d %s", stopA.Code, stopA.Body)
	}
	if a.outputs["DP1"] != nil {
		t.Fatal("expected A's DP1 to be removed after A session stop")
	}
	if a.outputs["DP2"] == nil || a.outputs["DP2"].cancel == nil {
		t.Fatal("host B's DP2 was unexpectedly stopped when A stopped its session")
	}
	resBSteady := sharedCall(a, "GET", "/v1/status", tokenB, leaseB, "192.0.2.20:50002", nil)
	var stBSteady Status
	if err := json.Unmarshal(resBSteady.Body.Bytes(), &stBSteady); err != nil {
		t.Fatal(err)
	}
	if stBSteady.PerOutputMaxBitrateKbps != 16000 {
		t.Fatalf("expected PerOutputMaxBitrateKbps=16000 while both leases exist, got %d", stBSteady.PerOutputMaxBitrateKbps)
	}

	// Host A releases lease -> Host B still holds its lease and DP2, and single-host budget returns to uncapped (0).
	if relA := sharedCall(a, "POST", "/v3/lease/release", tokenA, leaseA, "192.0.2.10:50001", nil); relA.Code != 200 {
		t.Fatalf("host A release failed: %d %s", relA.Code, relA.Body)
	}
	if a.leases[ownerA] != nil || a.leases[ownerB] == nil || a.outputs["DP2"] == nil {
		t.Fatalf("unexpected lease/output state after A release: leases=%v outputs=%v", a.leases, a.outputs)
	}
	resBAlone := sharedCall(a, "GET", "/v1/status", tokenB, leaseB, "192.0.2.20:50002", nil)
	var stBAlone Status
	if err := json.Unmarshal(resBAlone.Body.Bytes(), &stBAlone); err != nil {
		t.Fatal(err)
	}
	if stBAlone.PerOutputMaxBitrateKbps != 0 {
		t.Fatalf("expected PerOutputMaxBitrateKbps=0 once B is the sole lease holder, got %d", stBAlone.PerOutputMaxBitrateKbps)
	}
}

func TestMultiHostPerDisplayIndependentSleep(t *testing.T) {
	tokenA := strings.Repeat("a", 64)
	tokenB := strings.Repeat("b", 64)
	leaseA := strings.Repeat("1", 48)
	leaseB := strings.Repeat("2", 48)
	a := makeDualDisplayAgent(t, tokenA, tokenB)
	ownerA, ownerB := digest(tokenA), digest(tokenB)

	dpmsSleepCount := 0
	monitorState := "On"
	a.power.state = "on"
	a.power.run = func(args ...string) (string, error) {
		if len(args) >= 3 && args[0] == "dpms" && args[1] == "force" && args[2] == "off" {
			dpmsSleepCount++
			monitorState = "Off"
			return "", nil
		}
		if len(args) >= 3 && args[0] == "dpms" && args[1] == "force" && args[2] == "on" {
			monitorState = "On"
			return "", nil
		}
		return "DPMS is Enabled\n  Monitor is " + monitorState, nil
	}
	// Mark controlOnly=false for DPMS, but prevent real xrandr/ddcutil calls by keeping DISPLAY empty in unit test.
	t.Setenv("DISPLAY", "")

	sharedCall(a, "POST", "/v3/lease/acquire", tokenA, "", "192.0.2.10:50001", map[string]string{"id": leaseA})
	sharedCall(a, "POST", "/v3/lease/acquire", tokenB, "", "192.0.2.20:50002", map[string]string{"id": leaseB})

	ctxA, cancelA := context.WithCancel(context.Background())
	doneA := make(chan struct{})
	go func() { <-ctxA.Done(); close(doneA) }()
	ctxB, cancelB := context.WithCancel(context.Background())
	defer cancelB()
	doneB := make(chan struct{})
	go func() { <-ctxB.Done(); close(doneB) }()

	a.outputs = map[string]*outputSession{
		"DP1": {outputStatus: outputStatus{Connector: "DP1", State: "streaming"}, owner: ownerA, display: a.status.Displays[0], cancel: cancelA, done: doneA},
		"DP2": {outputStatus: outputStatus{Connector: "DP2", State: "streaming"}, owner: ownerB, display: a.status.Displays[1], cancel: cancelB, done: doneB},
	}

	// Host A sleeps -> DP1 sleeps independently, whole-machine DPMS MUST NOT trigger, Host B stays active.
	resOffA := sharedCall(a, "PUT", "/v2/display/host-power", tokenA, leaseA, "192.0.2.10:50001", map[string]string{"state": "off"})
	if resOffA.Code != 200 {
		t.Fatalf("host A power off failed: %d %s", resOffA.Code, resOffA.Body)
	}
	if dpmsSleepCount != 0 {
		t.Fatalf("whole-machine DPMS sleep triggered while host B is active! count=%d", dpmsSleepCount)
	}
	if a.sleepingOutputs["DP1"] == nil || a.sleepingOutputs["DP1"].Owner != ownerA {
		t.Fatalf("expected DP1 in sleepingOutputs owned by A, got %+v", a.sleepingOutputs)
	}
	if a.outputs["DP2"] == nil || a.outputs["DP2"].cancel == nil {
		t.Fatal("host B's DP2 was disturbed by host A sleeping")
	}

	// Host A wakes -> DP1 leaves sleepingOutputs cleanly.
	resOnA := sharedCall(a, "PUT", "/v2/display/host-power", tokenA, leaseA, "192.0.2.10:50001", map[string]string{"state": "on"})
	if resOnA.Code != 200 {
		t.Fatalf("host A power on failed: %d %s", resOnA.Code, resOnA.Body)
	}
	if len(a.sleepingOutputs) != 0 {
		t.Fatalf("expected sleepingOutputs cleared on wake, got %+v", a.sleepingOutputs)
	}

	// Both Host A and Host B sleep -> whole-machine DPMS sleep triggers.
	sharedCall(a, "PUT", "/v2/display/host-power", tokenA, leaseA, "192.0.2.10:50001", map[string]string{"state": "off"})
	sharedCall(a, "PUT", "/v2/display/host-power", tokenB, leaseB, "192.0.2.20:50002", map[string]string{"state": "off"})
	if dpmsSleepCount == 0 {
		t.Fatal("expected whole-machine DPMS sleep once ALL hosts are asleep")
	}
}

func TestMultiHostLegacyExclusiveCompatibility(t *testing.T) {
	tokenA := strings.Repeat("a", 64)
	tokenB := strings.Repeat("b", 64)
	leaseA := strings.Repeat("1", 48)
	leaseB := strings.Repeat("2", 48)
	a := makeDualDisplayAgent(t, tokenA, tokenB)

	// Shared host A acquires lease.
	if res := sharedCall(a, "POST", "/v3/lease/acquire", tokenA, "", "192.0.2.10:50001", map[string]string{"id": leaseA}); res.Code != 200 {
		t.Fatalf("shared acquire failed: %d %s", res.Code, res.Body)
	}
	// Legacy host B (without X-ScreenBridge-Sharing header) cannot preempt A.
	if res := leaseCall(a, "POST", "/v3/lease/acquire", tokenB, "", map[string]string{"id": leaseB}); res.Code != 409 {
		t.Fatalf("legacy client should get 409 RECEIVER_IN_USE against shared lease, got %d %s", res.Code, res.Body)
	}
}

func TestPowerKeyStateMachine(t *testing.T) {
	var sm powerKeyStateMachine
	t0 := time.Date(2026, 12, 7, 12, 0, 0, 0, time.UTC)
	const devA = "/dev/input/event0"
	const devB = "/dev/input/event1"

	// 1. In standby: x86 ACPI instantaneous press+release (<1ms) wakes screen immediately without opening menu.
	sm.OnPressDev(devA, t0, true)
	res := sm.OnReleaseDev(devA, t0.Add(500*time.Microsecond), true)
	if !res.WakeScreen || res.Menu != nil || res.Action != "" {
		t.Fatalf("standby ACPI instant pulse unexpected result: %+v", res)
	}

	// 2. Duplicate contact bounce / dual LNXPWRBN+PNP0C0C event within 80ms of release is ignored.
	sm.OnPressDev(devB, t0.Add(10*time.Millisecond), false)
	if bounce := sm.OnReleaseDev(devB, t0.Add(11*time.Millisecond), false); bounce.Changed || bounce.Menu != nil {
		t.Fatalf("bounce within 80ms of release should be ignored, got %+v", bounce)
	}

	// 3. While awake: x86 ACPI instantaneous press+release opens Power Menu with safe default "cancel" (index 2).
	t1 := t0.Add(2 * time.Second)
	sm.OnPressDev(devA, t1, false)
	res = sm.OnReleaseDev(devA, t1.Add(1*time.Millisecond), false)
	if res.Menu == nil || !res.Menu.Visible || res.Menu.Selected != defaultPowerMenuSelection {
		t.Fatalf("expected power menu opened at safe default cancel (%d), got %+v", defaultPowerMenuSelection, res)
	}

	// 4. While menu open: single ACPI tap advances selection after double-tap window (2 cancel -> 0 reboot).
	t2 := t1.Add(1 * time.Second)
	sm.OnPressDev(devA, t2, false)
	sm.OnReleaseDev(devA, t2.Add(1*time.Millisecond), false)
	if early := sm.OnTick(t2.Add(200*time.Millisecond), false); early.Changed {
		t.Fatalf("single tap should wait for double-tap window before switching, got %+v", early)
	}
	sw1 := sm.OnTick(t2.Add(500*time.Millisecond), false)
	if sw1.Menu == nil || sw1.Menu.Selected != 0 {
		t.Fatalf("expected single tap to advance from cancel(2) to reboot(0), got %+v", sw1)
	}

	// 5. Late press right after 450ms tap deadline (with tick delayed!) MUST resolve the due single tap first.
	t3 := t2.Add(1 * time.Second)
	sm.OnPressDev(devA, t3, false)
	sm.OnReleaseDev(devA, t3.Add(1*time.Millisecond), false) // pendingTapDeadline = t3 + 451ms
	// Press at t3 + 500ms WITHOUT calling OnTick first: must advance 0->1 ("poweroff") and NOT confirm reboot!
	latePress := sm.OnPressDev(devA, t3.Add(500*time.Millisecond), false)
	if latePress.Action != "" || latePress.Menu == nil || latePress.Menu.Selected != 1 {
		t.Fatalf("press after 450ms deadline without tick must advance to poweroff(1) without confirming, got %+v", latePress)
	}
	sm.OnReleaseDev(devA, t3.Add(501*time.Millisecond), false)
	// Let that tap expire? Cancel it via OnDeviceLost to keep poweroff(1) highlighted cleanly.
	sm.OnDeviceLost(devA)

	// 6. Cross-device second pulse MUST NOT confirm double-tap; same-device complete press+release DOES confirm.
	t4 := t3.Add(2 * time.Second)
	sm.OnPressDev(devA, t4, false)
	sm.OnReleaseDev(devA, t4.Add(1*time.Millisecond), false)
	// Different device devB pressing at +200ms must NOT confirm.
	crossPress := sm.OnPressDev(devB, t4.Add(200*time.Millisecond), false)
	crossRel := sm.OnReleaseDev(devB, t4.Add(201*time.Millisecond), false)
	if crossPress.Action != "" || crossRel.Action != "" {
		t.Fatalf("cross-device pulse must not confirm destructive action: press=%+v rel=%+v", crossPress, crossRel)
	}
	// Now same-device double-tap on devB (second press > 80ms after release, < 450ms): confirms ONLY on complete release!
	t5 := t4.Add(360 * time.Millisecond)
	p2 := sm.OnPressDev(devB, t5, false)
	if p2.Action != "" {
		t.Fatalf("second down edge must NOT confirm before release, got %+v", p2)
	}
	r2 := sm.OnReleaseDev(devB, t5.Add(1*time.Millisecond), false)
	if r2.Action != "poweroff" || r2.Menu != nil {
		t.Fatalf("expected same-device complete double-tap release to confirm poweroff, got %+v", r2)
	}

	// 7. GPIO release bounce within 80ms after long tap (>80ms) MUST NOT trigger double-tap confirm.
	t6 := t5.Add(2 * time.Second)
	sm.OpenMenu(t6)
	sm.SelectOption(t6.Add(100*time.Millisecond), 0, sm.generation) // highlight reboot(0)
	sm.OnPressDev(devA, t6.Add(200*time.Millisecond), false)
	sm.OnReleaseDev(devA, t6.Add(400*time.Millisecond), false) // 200ms GPIO press
	// Bounce 20ms after release must be ignored!
	bPress := sm.OnPressDev(devA, t6.Add(420*time.Millisecond), false)
	bRel := sm.OnReleaseDev(devA, t6.Add(430*time.Millisecond), false)
	if bPress.Action != "" || bRel.Action != "" {
		t.Fatalf("GPIO release bounce within 80ms must never confirm, got press=%+v rel=%+v", bPress, bRel)
	}

	// 8. GPIO hold confirm (>=700ms) NEVER fires on OnTick timer; confirms ONLY on complete OnRelease.
	t7 := t6.Add(2 * time.Second)
	sm.CloseMenu()
	sm.OnPressDev(devA, t7, false)
	holdOpen := sm.OnTick(t7.Add(650*time.Millisecond), false)
	if holdOpen.Menu == nil || !holdOpen.Menu.Visible || holdOpen.Menu.Selected != defaultPowerMenuSelection {
		t.Fatalf("expected GPIO hold-open at safe default cancel, got %+v", holdOpen)
	}
	sm.OnReleaseDev(devA, t7.Add(750*time.Millisecond), false)
	sm.SelectOption(t7.Add(900*time.Millisecond), 0, sm.generation) // reboot(0)
	t8 := t7.Add(1 * time.Second)
	sm.OnPressDev(devA, t8, false)
	if tickHold := sm.OnTick(t8.Add(900*time.Millisecond), false); tickHold.Action != "" {
		t.Fatalf("OnTick must never execute destructive confirm before release, got %+v", tickHold)
	}
	relHold := sm.OnReleaseDev(devA, t8.Add(950*time.Millisecond), false)
	if relHold.Action != "reboot" || relHold.Menu != nil {
		t.Fatalf("expected GPIO complete hold release to confirm reboot, got %+v", relHold)
	}

	// 9. Late press AFTER 5s menu expiry (with tick delayed!) MUST expire menu first, NOT revive destructive selection.
	t9 := t8.Add(2 * time.Second)
	sm.OpenMenu(t9)
	sm.SelectOption(t9.Add(100*time.Millisecond), 1, sm.generation) // highlight poweroff(1), expires t9+5.1s
	// Jump past 5.1s deadline without calling OnTick: pressing must expire old menu and open fresh menu on cancel(2)!
	tExpired := t9.Add(5200 * time.Millisecond)
	sm.OnPressDev(devA, tExpired, false)
	fresh := sm.OnReleaseDev(devA, tExpired.Add(1*time.Millisecond), false)
	if fresh.Action != "" || fresh.Menu == nil || fresh.Menu.Selected != defaultPowerMenuSelection {
		t.Fatalf("press after expired menu must open fresh menu at cancel(%d), got %+v", defaultPowerMenuSelection, fresh)
	}

	// 10. Local OSD action enforces generation + expiry + two-step select/confirm.
	gen := sm.generation
	if badGen := sm.ConfirmLocalAction(tExpired.Add(100*time.Millisecond), "cancel", gen+99); badGen.Changed {
		t.Fatalf("stale generation cancel must be ignored, got %+v", badGen)
	}
	if unSelected := sm.ConfirmLocalAction(tExpired.Add(150*time.Millisecond), "reboot", gen); unSelected.Action != "" {
		t.Fatalf("confirming unselected reboot must be ignored, got %+v", unSelected)
	}
	sm.SelectOption(tExpired.Add(200*time.Millisecond), 0, gen)
	if okConfirm := sm.ConfirmLocalAction(tExpired.Add(300*time.Millisecond), "reboot", gen); okConfirm.Action != "reboot" {
		t.Fatalf("expected selected local reboot confirm to succeed, got %+v", okConfirm)
	}

	// 11. Menu auto-closes after 5 seconds without input.
	t10 := tExpired.Add(2 * time.Second)
	sm.OpenMenu(t10)
	if tickEarly := sm.OnTick(t10.Add(4*time.Second), false); tickEarly.Changed {
		t.Fatalf("menu closed too early at 4s: %+v", tickEarly)
	}
	if tickLate := sm.OnTick(t10.Add(5100*time.Millisecond), false); !tickLate.Changed || tickLate.Menu != nil {
		t.Fatalf("expected menu auto-close after 5s, got %+v", tickLate)
	}

	// 12. Verify evdev KEY_POWER 24-byte, 16-byte, SYN_DROPPED, and SYN_REPORT parsers.
	raw64 := make([]byte, 24)
	binary.LittleEndian.PutUint16(raw64[16:18], evKeyType)
	binary.LittleEndian.PutUint16(raw64[18:20], keyPowerCode)
	binary.LittleEndian.PutUint32(raw64[20:24], 1)
	if ok, val := parsePowerKeyEvent(raw64); !ok || val != 1 {
		t.Fatalf("64-bit KEY_POWER parse failed: ok=%v val=%d", ok, val)
	}
	raw32 := make([]byte, 16)
	binary.LittleEndian.PutUint16(raw32[8:10], evKeyType)
	binary.LittleEndian.PutUint16(raw32[10:12], keyPowerCode)
	binary.LittleEndian.PutUint32(raw32[12:16], 0)
	if ok, val := parsePowerKeyEvent(raw32); !ok || val != 0 {
		t.Fatalf("32-bit KEY_POWER parse failed: ok=%v val=%d", ok, val)
	}
	rawDrop := make([]byte, 24)
	binary.LittleEndian.PutUint16(rawDrop[16:18], evSynType)
	binary.LittleEndian.PutUint16(rawDrop[18:20], synDroppedCode)
	if ev := parseEvdevPowerEvent(rawDrop); !ev.IsDropped {
		t.Fatalf("SYN_DROPPED parse failed: %+v", ev)
	}
}

func TestValidateReceiverReleaseLinux(t *testing.T) {
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	checksum := strings.Repeat("ab", 32)
	sums := []byte(checksum + "  screenbridge-receiver_0.4.1-1_amd64.deb\n")
	sig := ed25519.Sign(priv, sums)
	rel, err := validateReceiverRelease("v0.4.1", "linux", sums, sig, pub)
	if err != nil {
		t.Fatalf("expected valid linux release, got err=%v", err)
	}
	if rel.Tag != "v0.4.1" || rel.asset != "screenbridge-receiver_0.4.1-1_amd64.deb" || rel.checksum != checksum {
		t.Fatalf("unexpected release metadata: %+v", rel)
	}
	// Tampered signature must fail.
	badSig := append([]byte(nil), sig...)
	badSig[0] ^= 0xff
	if _, err := validateReceiverRelease("v0.4.1", "linux", sums, badSig, pub); err == nil {
		t.Fatal("expected tampered signature to be rejected")
	}
	_ = http.StatusOK
}
