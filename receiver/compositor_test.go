package main

import (
	"errors"
	"slices"
	"sync"
	"testing"
	"time"
)

type fakeCompositorProc struct {
	sockPath string
	mu       sync.Mutex
	slots    map[int][4]int
	cleared  []int
	stopped  bool
	done     chan struct{}
}

func newFakeCompositorProc(sockPath string) *fakeCompositorProc {
	return &fakeCompositorProc{
		sockPath: sockPath,
		slots:    make(map[int][4]int),
		done:     make(chan struct{}),
	}
}

func (f *fakeCompositorProc) SocketPath() string { return f.sockPath }
func (f *fakeCompositorProc) WaitDone() <-chan struct{} { return f.done }

func (f *fakeCompositorProc) SetSlot(slot, x, y, w, h int) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	if f.stopped {
		return errors.New("stopped")
	}
	f.slots[slot] = [4]int{x, y, w, h}
	return nil
}

func (f *fakeCompositorProc) ClearSlot(slot int) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	delete(f.slots, slot)
	f.cleared = append(f.cleared, slot)
	return nil
}

func (f *fakeCompositorProc) Stop() {
	f.mu.Lock()
	defer f.mu.Unlock()
	if !f.stopped {
		f.stopped = true
		close(f.done)
	}
}

func TestCompositorPortrait2KSplitLifecycleAndOverlay(t *testing.T) {
	a := &Agent{
		dataDir: t.TempDir(),
		hwProfile: &HardwareProfile{
			Vendor:          "intel",
			VAAPIDriver:     "i965",
			Codecs:          []string{"H.264"},
			HardwareDecode:  true,
			MaxBitrateKbps:  32000,
			LegacyIntelXorg: true,
		},
	}

	parent := Display{
		Connector: "DP1",
		EDIDHash:  "edid-2k",
		Active:    true,
		X:         0,
		Y:         0,
		Rotation:  270,
		Current:   Mode{Width: 1440, Height: 2560, Rate: 60},
	}
	top := Display{
		Connector: "DP1#region-1",
		Parent:    "DP1",
		RegionID:  "region-1",
		EDIDHash:  "edid-2k",
		Active:    true,
		X:         0,
		Y:         0,
		Current:   Mode{Width: 1440, Height: 1280, Rate: 60},
	}
	bottom := Display{
		Connector: "DP1#region-2",
		Parent:    "DP1",
		RegionID:  "region-2",
		EDIDHash:  "edid-2k",
		Active:    true,
		X:         0,
		Y:         1280,
		Current:   Mode{Width: 1440, Height: 1280, Rate: 60},
	}
	a.status.Displays = []Display{parent}

	var rotMu sync.Mutex
	var rotations []int
	currentPhysRot := 270
	a.rotateScreen = func(d Display, angle int) error {
		rotMu.Lock()
		defer rotMu.Unlock()
		rotations = append(rotations, angle)
		currentPhysRot = angle
		return nil
	}

	var startCount int
	var gotPhysW, gotPhysH, gotShaderRot int
	var fakeProc *fakeCompositorProc
	a.compositorStarter = func(bin, sockPath string, physX, physY, physW, physH, shaderRot int, noVsync bool, logFn func(string)) (compositorProcess, error) {
		startCount++
		gotPhysW, gotPhysH, gotShaderRot = physW, physH, shaderRot
		fakeProc = newFakeCompositorProc(sockPath)
		return fakeProc, nil
	}

	// Slot 0 (top half) starts the compositor and temporarily un-rotates DP1 to 0 deg.
	a.mu.Lock()
	comp0, slot0 := a.ensureCompositorReleasingMuLocked(top, parent, false)
	a.mu.Unlock()
	if comp0 == nil || slot0 != 0 {
		t.Fatalf("expected compositor slot 0, got comp=%v slot=%d", comp0, slot0)
	}
	if startCount != 1 || gotPhysW != 2560 || gotPhysH != 1440 || gotShaderRot != 270 {
		t.Fatalf("unexpected compositor geometry: starts=%d phys=%dx%d shaderRot=%d", startCount, gotPhysW, gotPhysH, gotShaderRot)
	}
	if fakeProc.slots[0] != [4]int{0, 0, 1440, 1280} {
		t.Fatalf("unexpected slot 0 rect: %v", fakeProc.slots[0])
	}

	// While un-rotated to physical 2560x1440@0, probeDisplaysUnlocked MUST still report logical 1440x2560@270!
	probed, ok := a.probeDisplaysUnlocked(func() []Display {
		return []Display{{
			Connector: "DP1",
			EDIDHash:  "edid-2k",
			Active:    true,
			Rotation:  0,
			Current:   Mode{Width: 2560, Height: 1440, Rate: 60},
		}}
	})
	if !ok || len(probed) != 1 || probed[0].Rotation != 270 || probed[0].Current.Width != 1440 || probed[0].Current.Height != 2560 {
		t.Fatalf("logical overlay failed during un-rotated scanout: %+v", probed)
	}

	// Slot 1 (bottom half) reuses the exact same compositor instance without starting a second one.
	a.mu.Lock()
	comp1, slot1 := a.ensureCompositorReleasingMuLocked(bottom, parent, false)
	a.mu.Unlock()
	if comp1 != comp0 || slot1 != 1 || startCount != 1 {
		t.Fatalf("expected slot 1 reuse on same compositor, got comp1=%v slot1=%d starts=%d", comp1, slot1, startCount)
	}
	if fakeProc.slots[1] != [4]int{0, 1280, 1440, 1280} {
		t.Fatalf("unexpected slot 1 rect: %v", fakeProc.slots[1])
	}

	// Releasing Slot 0 clears only slot 0 and keeps compositor running for Slot 1.
	a.mu.Lock()
	a.releaseCompositorSlotByConnectorLocked("DP1", "DP1#region-1")
	stillAlive := a.compositors["DP1"] != nil
	a.mu.Unlock()
	if !stillAlive || fakeProc.stopped {
		t.Fatalf("compositor stopped prematurely while slot 1 is still active")
	}

	// Releasing Slot 1 (last slot) stops compositor and restores xrandr rotation to 270 deg.
	a.mu.Lock()
	a.releaseCompositorSlotByConnectorLocked("DP1", "DP1#region-2")
	a.mu.Unlock()

	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		rotMu.Lock()
		done := currentPhysRot == 270 && len(rotations) == 2
		rotMu.Unlock()
		if done {
			break
		}
		time.Sleep(10 * time.Millisecond)
	}
	rotMu.Lock()
	defer rotMu.Unlock()
	if !slices.Equal(rotations, []int{0, 270}) {
		t.Fatalf("expected xrandr rotations [0 270], got %v", rotations)
	}
	if !fakeProc.stopped {
		t.Fatalf("expected compositor process to be stopped after last slot release")
	}
}

func TestCompositorMultiMonitorSkipsUnrotationAndStartupFailureRollsBack(t *testing.T) {
	a := &Agent{
		dataDir: t.TempDir(),
		hwProfile: &HardwareProfile{
			Vendor:         "intel",
			VAAPIDriver:    "i965",
			Codecs:         []string{"H.264"},
			HardwareDecode: true,
		},
	}
	dp1 := Display{Connector: "DP1", EDIDHash: "edid-1", Active: true, Rotation: 270, Current: Mode{Width: 1440, Height: 2560, Rate: 60}}
	dp2 := Display{Connector: "DP2", EDIDHash: "edid-2", Active: true, X: 1440, Rotation: 0, Current: Mode{Width: 1920, Height: 1080, Rate: 60}}
	a.status.Displays = []Display{dp1, dp2}

	rotated := false
	a.rotateScreen = func(d Display, angle int) error {
		rotated = true
		return nil
	}
	var gotShaderRot, gotW, gotH int
	a.compositorStarter = func(bin, sockPath string, physX, physY, physW, physH, shaderRot int, noVsync bool, logFn func(string)) (compositorProcess, error) {
		gotShaderRot, gotW, gotH = shaderRot, physW, physH
		return newFakeCompositorProc(sockPath), nil
	}

	a.mu.Lock()
	comp, slot := a.ensureCompositorReleasingMuLocked(dp1, dp1, false)
	a.mu.Unlock()
	if comp == nil || slot != 0 {
		t.Fatalf("expected compositor to start on multi-monitor display")
	}
	if rotated || gotShaderRot != 0 || gotW != 1440 || gotH != 2560 {
		t.Fatalf("multi-monitor must not un-rotate xrandr: rotated=%v shaderRot=%d phys=%dx%d", rotated, gotShaderRot, gotW, gotH)
	}
	a.mu.Lock()
	a.stopAllCompositorsLocked()
	a.mu.Unlock()

	// Single-monitor compositor startup failure must roll back xrandr rotation immediately.
	a.status.Displays = []Display{dp1}
	var rotLog []int
	a.rotateScreen = func(d Display, angle int) error {
		rotLog = append(rotLog, angle)
		return nil
	}
	a.compositorStarter = func(bin, sockPath string, physX, physY, physW, physH, shaderRot int, noVsync bool, logFn func(string)) (compositorProcess, error) {
		return nil, errors.New("egl unavailable")
	}
	a.mu.Lock()
	comp, slot = a.ensureCompositorReleasingMuLocked(dp1, dp1, false)
	a.mu.Unlock()
	if comp != nil || slot != -1 {
		t.Fatalf("expected nil compositor on startup failure")
	}
	if !slices.Equal(rotLog, []int{0, 270}) {
		t.Fatalf("expected rollback rotations [0 270] on startup failure, got %v", rotLog)
	}
}

func TestCompositorEvidenceAndTier1NoVsyncSplitArgs(t *testing.T) {
	ev := playerEvidence{width: 1440, height: 1280, compositor: true}
	if ev.observe("INFO: ScreenBridge compositor sink ready") {
		t.Fatalf("should wait for decoded vaapi frame before ready")
	}
	if !ev.observe("INFO: Reinit context to 1440x1280, pix_fmt: vaapi") {
		t.Fatalf("expected compositor evidence ready after vaapi reinit")
	}

	wyse := HardwareProfile{Vendor: "intel", VAAPIDriver: "i965", Codecs: []string{"H.264"}, HardwareDecode: true, MaxBitrateKbps: 32000, LegacyIntelXorg: true}
	args := streamArgumentsWithOptions("192.168.1.10:48989", Profile{Width: 1440, Height: 1280, FPS: 60, Bitrate: 16000, QualityMode: "balanced"}, false, wyse, true, true)
	if !slices.Contains(args, "--no-vsync") || !slices.Contains(args, "--no-frame-pacing") {
		t.Fatalf("expected --no-vsync and --no-frame-pacing when disableVsync=true, got %v", args)
	}
}

func TestCompositorConcurrentStartNoSocketCollisionAndFallbackWaitsRestore(t *testing.T) {
	a := &Agent{
		dataDir: t.TempDir(),
		hwProfile: &HardwareProfile{
			Vendor:          "intel",
			VAAPIDriver:     "i965",
			Codecs:          []string{"H.264"},
			HardwareDecode:  true,
			LegacyIntelXorg: true,
		},
	}
	parent := Display{Connector: "DP1", EDIDHash: "edid-2k", Active: true, Rotation: 270, Current: Mode{Width: 1440, Height: 2560, Rate: 60}}
	top := Display{Connector: "DP1#r1", Parent: "DP1", EDIDHash: "edid-2k", Active: true, X: 0, Y: 0, Current: Mode{Width: 1440, Height: 1280, Rate: 60}}
	bottom := Display{Connector: "DP1#r2", Parent: "DP1", EDIDHash: "edid-2k", Active: true, X: 0, Y: 1280, Current: Mode{Width: 1440, Height: 1280, Rate: 60}}
	a.status.Displays = []Display{parent}

	var mu sync.Mutex
	starts := 0
	rotStarted := make(chan struct{}, 2)
	releaseRestore := make(chan struct{})
	rotCount := 0
	a.rotateScreen = func(d Display, angle int) error {
		mu.Lock()
		rotCount++
		c := rotCount
		mu.Unlock()
		if angle == 270 && c >= 2 {
			rotStarted <- struct{}{}
			<-releaseRestore
		}
		return nil
	}
	a.compositorStarter = func(bin, sockPath string, physX, physY, physW, physH, shaderRot int, noVsync bool, logFn func(string)) (compositorProcess, error) {
		mu.Lock()
		starts++
		mu.Unlock()
		time.Sleep(25 * time.Millisecond)
		return newFakeCompositorProc(sockPath), nil
	}

	// Concurrent starts of top and bottom must spawn ONLY ONE compositor.
	var wg sync.WaitGroup
	wg.Add(2)
	var c0, c1 *outputCompositor
	var s0, s1 int
	go func() {
		defer wg.Done()
		a.mu.Lock()
		c0, s0 = a.ensureCompositorReleasingMuLocked(top, parent, false)
		a.mu.Unlock()
	}()
	go func() {
		defer wg.Done()
		a.mu.Lock()
		c1, s1 = a.ensureCompositorReleasingMuLocked(bottom, parent, false)
		a.mu.Unlock()
	}()
	wg.Wait()
	if starts != 1 || c0 == nil || c1 != c0 || s0 == s1 {
		t.Fatalf("expected exactly 1 compositor shared by distinct slots, got starts=%d c0=%v c1=%v s0=%d s1=%d", starts, c0, c1, s0, s1)
	}

	// Single-slot teardown followed immediately by teardownCompositorLocked(true) MUST still return the in-flight restore chan.
	a.mu.Lock()
	a.releaseCompositorSlotByConnectorLocked("DP1", "DP1#r1")
	a.releaseCompositorSlotByConnectorLocked("DP1", "DP1#r2")
	restoreCh := a.teardownCompositorLocked("DP1", true)
	a.mu.Unlock()
	if restoreCh == nil {
		t.Fatalf("expected in-flight restore channel for fallback wait")
	}
	select {
	case <-rotStarted:
	case <-time.After(2 * time.Second):
		t.Fatalf("timed out waiting for xrandr restore to begin")
	}
	select {
	case <-restoreCh:
		t.Fatalf("restore channel closed prematurely before xrandr finished")
	default:
	}
	close(releaseRestore)
	waitCompositorRestores([]<-chan struct{}{restoreCh}, 2*time.Second)
	select {
	case <-restoreCh:
	default:
		t.Fatalf("expected restore channel to be closed after xrandr completed")
	}
}
