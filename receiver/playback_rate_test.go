package main

import (
	"encoding/json"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestPlaybackRateRequiresSustainedLocalOverload(t *testing.T) {
	start := time.Unix(100, 0)
	marker := videoStatsPrefix + strings.Repeat("a", 32) + " "
	busy := marker + "1001000 60 58 37 0 20 1110000 550000"
	for label, line := range map[string]string{
		"idle":              marker + "1001000 10 10 6 0 4 100000 140000",
		"network loss":      marker + "1001000 50 48 31 10 16 1110000 600000",
		"vsync":             marker + "1001000 60 60 60 0 0 250000 1000000",
		"temporary backlog": marker + "1001000 60 52 46 0 2 120000 110000",
		"wrong process":     strings.Replace(busy, "aaa", "bbb", 1),
		"invalid":           marker + "1001000 60 58 37 0 20 1110000 -1",
		"stalled":           marker + "9000000 60 58 37 0 20 1110000 550000",
	} {
		m := rateMonitor{marker: marker, fps: 60, started: start}
		for i := 1; i <= 20; i++ {
			if _, reduce, _ := m.sample(line, start.Add(time.Duration(i)*time.Second)); reduce {
				t.Fatalf("%s triggered a reconnect", label)
			}
		}
	}
	m := rateMonitor{marker: marker, fps: 60, started: start}
	for i := 1; i <= 9; i++ {
		if _, reduce, stable := m.sample(busy, start.Add(time.Duration(i)*time.Second)); reduce != (i == 9) || stable {
			t.Fatalf("unexpected overload decision in second %d: %v %v", i, reduce, stable)
		}
	}
	for i := 10; i <= 21; i++ {
		if _, reduce, stable := m.sample(marker+"1001000 60 60 59 0 1 210000 420000", start.Add(time.Duration(i)*time.Second)); reduce || stable != (i == 21) {
			t.Fatalf("unexpected stability decision in second %d: %v %v", i, reduce, stable)
		}
	}
}

func TestAdaptiveRateKeepsDisplayAndRequestIdentity(t *testing.T) {
	a, p, _ := wysePanel()
	now := time.Now()
	a.lease.Acquire("host", "127.0.0.1", "lease", now, true)
	s := &outputSession{outputStatus: outputStatus{Connector: "DP1", State: "rendering_unverified", Decoder: "vaapi", Profile: &p},
		owner: "host", peer: "127.0.0.1", leaseID: "lease", display: a.status.Displays[0], cancel: func() {},
		request: outputRequest{Connector: "DP1", EDID: "new", Profile: p}}
	a.outputs = map[string]*outputSession{"DP1": s}
	for _, want := range []int{45, 30, 0} {
		if got := a.nextRateLocked(s, now); got != want {
			t.Fatalf("%d fps -> %d, want %d", p.FPS, got, want)
		}
		p = lowerStreamRate(p, want)
	}
	if p.FPS != 30 || p.Width != 2560 || p.Height != 1440 || p.Bitrate != 10000 || s.request.Profile.FPS != 60 || s.display.Current.Rate != 60 {
		t.Fatalf("wrong negotiated profile %+v or request changed", p)
	}
	s.State = "streaming"
	a.rememberRateLocked(s, now)
	lookup := func() int { return a.hintedRateLocked(s.display, s.request.Profile, now) }
	if lookup() != 30 || a.hintedRateLocked(s.display, s.request.Profile, now.Add(time.Hour)) != 0 {
		t.Fatal("stable rate did not expire correctly")
	}
	toggled := s.request.Profile
	toggled.PerformanceOverlay = true
	if a.hintedRateLocked(s.display, toggled, now) != 30 || !s.display.acceptsOutputProfile(toggled) {
		t.Fatal("overlay invalidated a proven mode")
	}
	s.display.EDIDHash = "other"
	if lookup() != 0 {
		t.Fatal("rate leaked to a different monitor")
	}
	s.display.EDIDHash = "new"
	a.outputs["DP2"] = &outputSession{outputStatus: outputStatus{Profile: &p}, cancel: func() {}}
	if lookup() != 0 {
		t.Fatal("changed sibling load reused the old rate")
	}
	delete(a.outputs, "DP2")
	p = s.request.Profile
	old := *s
	if a.nextRateLocked(&old, now) != 0 || a.nextRateLocked(s, now.Add(time.Hour)) != 0 {
		t.Fatal("stale process or expired lease allowed a restart")
	}
	a.layoutChanges = map[string]*layoutChange{"DP1": {state: "pending"}}
	if a.nextRateLocked(s, now) != 0 {
		t.Fatal("restart invalidated a pending approval")
	}
	a.layoutChanges = nil
	a.status.Generation++
	if a.nextRateLocked(s, now) != 0 {
		t.Fatal("old display generation allowed a restart")
	}
	a.status.Generation--
	a.lease.PowerSequence, a.lease.DisplayPower = 1, "locked"
	if a.nextRateLocked(s, now) != 0 {
		t.Fatal("locked host allowed a restart")
	}
	a.lease.DisplayPower = "on"
	a.platformPlayer = "windows"
	if a.nextRateLocked(s, now) != 0 {
		t.Fatal("Linux fallback leaked to Windows")
	}
}

func TestRateRetryDoesNotWaitForPlayerUnderLock(t *testing.T) {
	a, p, _ := wysePanel()
	a.stateDir = t.TempDir()
	a.lease.Acquire("host", "127.0.0.1", "lease", time.Now(), true)
	done := make(chan struct{})
	cancelled := 0
	s := &outputSession{outputStatus: outputStatus{Connector: "DP1", State: "streaming", Decoder: "vaapi", Profile: &p},
		owner: "host", peer: "127.0.0.1", leaseID: "lease", display: a.status.Displays[0], cancel: func() { cancelled++ }, done: done,
		request: outputRequest{Connector: "DP1", EDID: "new", Profile: p}}
	a.outputs = map[string]*outputSession{"DP1": s}
	returned := make(chan bool, 1)
	go func() {
		a.mu.Lock()
		defer a.mu.Unlock()
		returned <- a.reduceRateLocked(s, "test")
	}()
	select {
	case ok := <-returned:
		if !ok || cancelled != 1 || s.retryFPS != 45 || a.outputStatusLocked(s, time.Now()).State != "starting" {
			t.Fatal("failed to queue one asynchronous retry")
		}
	case <-time.After(2 * time.Second):
		close(done)
		t.Fatal("player shutdown blocked the receiver lock")
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.reduceRateLocked(s, "duplicate") {
		t.Fatal("second retry queued")
	}
	a.lease.ID = "replacement"
	close(done)
	if a.restartAtLowerRateLocked(s) {
		t.Fatal("restarted under another lease")
	}
}

func TestUnverifiedOutputCompatibilityFallback(t *testing.T) {
	for _, code := range []string{"PLAYER_EXIT", "FIRST_FRAME_TIMEOUT"} {
		t.Run(code, func(t *testing.T) {
			a, p, _ := wysePanel()
			a.stateDir = t.TempDir()
			// A missing player makes the attempted restart fail deterministically on every OS.
			a.platformPlayer = filepath.Join(a.stateDir, "missing-player")
			a.lease.Acquire("host", "127.0.0.1", "lease", time.Now(), true)
			done := make(chan struct{})
			s := &outputSession{outputStatus: outputStatus{Connector: "DP1", State: "rendering_unverified", Profile: &p},
				owner: "host", peer: "127.0.0.1", leaseID: "lease", display: a.status.Displays[0], canFallback: true,
				cancel: func() { close(done) }, done: done, expectFirstFrame: true,
				request: outputRequest{Connector: "DP1", EDID: "new", VideoPort: managedVideoPort, Profile: p}}
			a.outputs = map[string]*outputSession{s.Connector: s}
			stale := *s
			a.retryOutputCompatLocked(&stale, code)
			a.lease.ID = "other"
			a.retryOutputCompatLocked(s, code)
			a.lease.ID = s.leaseID
			a.status.Generation++
			a.retryOutputCompatLocked(s, code)
			a.status.Generation--
			s.State = "streaming"
			a.retryOutputCompatLocked(s, code)
			s.State = "rendering_unverified"
			a.retryOutputCompatLocked(s, "VIDEO_PAIR_REQUIRED")
			if !s.canFallback || s.cancel == nil {
				t.Fatal("invalid failure or binding consumed the compatibility retry")
			}
			if code == "FIRST_FRAME_TIMEOUT" {
				a.mu.Lock()
				a.finishOutputPlacementLocked(s)
				s.timer.Reset(0)
				a.mu.Unlock()
				select {
				case <-done:
				case <-time.After(2 * time.Second):
					t.Fatal("first-frame timeout did not stop the unverified player")
				}
				a.mu.Lock()
				defer a.mu.Unlock()
				if s.LastError != code {
					t.Fatal("failed restart lost the timeout reason")
				}
			} else if a.retryOutputCompatLocked(s, code) {
				t.Fatal("missing player reported a successful restart")
			}
			if s.canFallback || s.cancel != nil || a.retryOutputCompatLocked(s, code) {
				t.Fatal("expected one compatibility attempt before the first confirmed frame")
			}
		})
	}
}

func TestWindowTelemetryAndExpiry(t *testing.T) {
	monitor, env := newRateMonitor(60)
	id := strings.TrimPrefix(env, "SCREENBRIDGE_STATS_ID=")
	if len(id) != 32 || monitor.marker != videoStatsPrefix+id+" " {
		t.Fatal("missing pipe identity")
	}
	now := time.Now()
	stats, reduce, _ := monitor.sample(monitor.marker+"1250000 75 70 65 5 4 175000 97500", now)
	if stats == nil || reduce || stats.ReceivedFPS != 60 || stats.DecodedFPS != 56 || stats.RenderedFPS != 52 ||
		*stats.NetworkDropped != 5 || stats.PacerDropped != 4 || *stats.AvgDecodeMs != 2.5 || *stats.AvgRenderMs != 1.5 {
		t.Fatalf("bad stats %+v", stats)
	}
	if stats.live(now.Add(-time.Second)) != stats || stats.live(now.Add(-time.Second-time.Nanosecond)) != nil ||
		stats.live(now.Add(3*time.Second)) != stats || stats.live(now.Add(3*time.Second+time.Nanosecond)) != nil {
		t.Fatal("incorrect telemetry freshness bounds")
	}
	for _, bad := range []string{videoStatsPrefix + "wrong 1250000 75 70 65 5 4 175000 97500", monitor.marker + "1000000 -1 0 0 0 0 0 0", monitor.marker + "0 0 0 0 0 0 0 0", monitor.marker + "1000000 1 1 1 0 0 0"} {
		if sample, _, _ := monitor.sample(bad, now); sample != nil {
			t.Fatal("accepted malformed window")
		}
	}
	empty, _, _ := monitor.sample(monitor.marker+"1000000 1 0 0 0 0 0 0", now)
	if empty == nil || empty.AvgDecodeMs != nil || empty.AvgRenderMs != nil {
		t.Fatal("missing denominator was reported as latency")
	}
	a, p, _ := wysePanel()
	s := &outputSession{outputStatus: outputStatus{Connector: "DP1", State: "streaming", Stats: stats, Profile: &p}, owner: "owner", cancel: func() {}}
	a.outputs = map[string]*outputSession{"DP1": s}
	a.lease.Acquire("owner", "127.0.0.1", "lease", now, true)
	data, _ := json.Marshal(a.statusForLocked("owner"))
	if !strings.Contains(string(data), `"stats":{"received_fps":60`) || !strings.Contains(string(data), `"avg_render_ms":1.5`) {
		t.Fatal("status missing live telemetry")
	}
	a.notifyConfigLocked()
	cursor := a.cursorLocked()
	s.Stats = empty
	a.notifyConfigLocked()
	if a.cursorLocked() != cursor || a.snapshotLocked().Outputs[0].Stats != nil || a.statusForLocked("owner").Outputs[0].Stats != empty {
		t.Fatal("telemetry refreshed config, persisted locally or did not refresh for owner")
	}
	other, _ := json.Marshal(a.statusForLocked("other"))
	if strings.Contains(string(other), `"stats"`) || a.outputStatusLocked(s, now.Add(4*time.Second)).Stats != nil {
		t.Fatal("foreign or stale telemetry leaked")
	}
}

func TestPassiveStatsCannotReduceRate(t *testing.T) {
	for _, fps := range []int{30, 60} {
		a, p, _ := wysePanel()
		p.FPS = fps
		if fps > 30 {
			a.hwProfile.LegacyIntelXorg = false
		}
		start := time.Now()
		a.lease.Acquire("host", "127.0.0.1", "lease", start, true)
		s := &outputSession{outputStatus: outputStatus{Connector: "DP1", State: "streaming", Decoder: "vaapi", Profile: &p},
			owner: "host", peer: "127.0.0.1", leaseID: "lease", display: a.status.Displays[0], cancel: func() { t.Fatal("passive telemetry cancelled video") },
			request: outputRequest{Connector: "DP1", EDID: "new", Profile: p}}
		a.outputs = map[string]*outputSession{"DP1": s}
		m, _ := newRateMonitor(fps)
		for i := 1; i <= 15; i++ {
			a.recordWindow(s, &m, m.marker+"1000000 60 58 37 0 20 1110000 550000", start.Add(time.Duration(i)*time.Second), true)
		}
		if s.Stats == nil || s.retryFPS != 0 {
			t.Fatal("passive telemetry missing or retried")
		}
		old := s.Stats
		delete(a.outputs, "DP1")
		a.recordWindow(s, &m, m.marker+"1000000 20 20 20 0 0 1 1", start, true)
		if s.Stats != old {
			t.Fatal("old player updated retired session")
		}
	}
}

func TestOverlayCapabilityAndStrictDecoding(t *testing.T) {
	for _, a := range []*Agent{{}, {platformPlayer: "player.exe", controlOnly: true}, {androidPlayback: &androidPlayback{}, controlOnly: true}} {
		info := leaseCall(a, "GET", "/v1/info", "", "", nil)
		if !strings.Contains(info.Body.String(), `"performance_overlay":true`) {
			t.Fatal("missing overlay capability")
		}
	}
	for _, field := range []string{`"performance_overlay":true`, `"performance_overlay":1`, `"unknown":true`} {
		var request outputRequest
		r := httptest.NewRequest("PUT", "/v2/output/apply", strings.NewReader(`{"stream_profile":{`+field+`}}`))
		ok := readJSON(httptest.NewRecorder(), r, &request)
		if ok != (field == `"performance_overlay":true`) || request.Profile.PerformanceOverlay != ok {
			t.Fatal("strict profile gate mismatch", field)
		}
	}
}

func TestLegacyTelemetryOnlyOnOwnerStatus(t *testing.T) {
	a, p, _ := wysePanel()
	now := time.Now()
	a.status.Layout = "mirror"
	a.status.Profile = &p
	a.status.State = "streaming"
	a.lease.Acquire("host", "127.0.0.1", "lease", now, true)
	a.legacyOutput = &outputStatus{Connector: "DP1", Profile: &p, Codec: "HEVC", Decoder: "vaapi", Stats: &OutputStats{RenderedFPS: 49, observed: now}}
	if got := a.statusForLocked("host").Outputs; len(got) != 1 || got[0].State != "streaming" || got[0].Stats == nil || got[0].Stats.RenderedFPS != 49 || got[0].Codec != "HEVC" {
		t.Fatal("missing mirror telemetry")
	}
	if len(a.statusForLocked("other").Outputs) != 0 || len(a.snapshotLocked().Outputs) != 0 {
		t.Fatal("leaked mirror output")
	}
	a.stopLocked("waiting_host")
	if a.legacyOutput != nil || len(a.statusForLocked("host").Outputs) != 0 {
		t.Fatal("retained mirror data after stop")
	}
}
