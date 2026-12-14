package main

import (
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
			if reduce, _ := m.sample(line, start.Add(time.Duration(i)*time.Second)); reduce {
				t.Fatalf("%s triggered a reconnect", label)
			}
		}
	}
	m := rateMonitor{marker: marker, fps: 60, started: start}
	for i := 1; i <= 9; i++ {
		if reduce, stable := m.sample(busy, start.Add(time.Duration(i)*time.Second)); reduce != (i == 9) || stable {
			t.Fatalf("unexpected overload decision in second %d: %v %v", i, reduce, stable)
		}
	}
	for i := 10; i <= 21; i++ {
		if reduce, stable := m.sample(marker+"1001000 60 60 59 0 1 210000 420000", start.Add(time.Duration(i)*time.Second)); reduce || stable != (i == 21) {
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
