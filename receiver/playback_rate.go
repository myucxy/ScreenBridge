package main

import (
	"encoding/hex"
	"fmt"
	"strconv"
	"strings"
	"time"

	"wyse-receiver/internal/controlcore"
)

const videoStatsPrefix = "ScreenBridge video stats "

// One immutable window. Missing timings are unknown, not zero-cost frames.
type OutputStats struct {
	ReceivedFPS    float64  `json:"received_fps"`
	DecodedFPS     float64  `json:"decoded_fps"`
	RenderedFPS    float64  `json:"rendered_fps"`
	NetworkDropped *int64   `json:"network_dropped,omitempty"`
	PacerDropped   int64    `json:"pacer_dropped"`
	AvgDecodeMs    *float64 `json:"avg_decode_ms,omitempty"`
	AvgRenderMs    *float64 `json:"avg_render_ms,omitempty"`
	IDRRequests    *int64   `json:"idr_requests,omitempty"`
	observed       time.Time
}

func (s *OutputStats) live(now time.Time) *OutputStats {
	if s == nil {
		return nil
	}
	if age := now.Sub(s.observed); age < -time.Second || age > 3*time.Second {
		return nil
	}
	return s
}

func averageMs(us, frames int64) *float64 {
	if frames == 0 {
		return nil
	}
	ms := float64(us) / float64(frames) / 1000
	return &ms
}

func newRateMonitor(fps int) (rateMonitor, string) {
	id := hex.EncodeToString(controlcore.RandomBytes(16))
	return rateMonitor{marker: videoStatsPrefix + id + " ", fps: fps, started: time.Now()}, "SCREENBRIDGE_STATS_ID=" + id
}

// The player emits one completed statistics window per second on its own
// process pipe. Only a sustained local bottleneck justifies a reconnect.
type rateMonitor struct {
	marker        string
	fps           int
	started, last time.Time
	busy, healthy int
}

func (m *rateMonitor) sample(line string, now time.Time) (stats *OutputStats, reduce, stable bool) {
	if m.marker == "" || !strings.HasPrefix(line, m.marker) || len(line) > 224 || m.fps <= 0 {
		return nil, false, false
	}
	fields := strings.Fields(line[len(m.marker):])
	var values [8]int64
	if len(fields) != len(values) {
		return nil, false, false
	}
	for i, field := range fields {
		v, err := strconv.ParseUint(field, 10, 32)
		if err != nil {
			return nil, false, false
		}
		values[i] = int64(v)
	}
	duration, received, decoded, rendered := values[0], values[1], values[2], values[3]
	network, dropped, decodeUs, renderUs := values[4], values[5], values[6], values[7]
	fps := int64(m.fps)
	if duration < 900000 || duration > 2000000 || received > 2*fps+4 || decoded > received+8 || rendered > decoded+8 || dropped > decoded+8 {
		m.busy, m.healthy = 0, 0
		return nil, false, false
	}
	scale := 1e6 / float64(duration)
	stats = &OutputStats{ReceivedFPS: float64(received) * scale, DecodedFPS: float64(decoded) * scale, RenderedFPS: float64(rendered) * scale,
		NetworkDropped: &network, PacerDropped: dropped, AvgDecodeMs: averageMs(decodeUs, decoded), AvgRenderMs: averageMs(renderUs, rendered), observed: now}
	gap := now.Sub(m.last)
	m.last = now
	if gap < 750*time.Millisecond || gap > 2500*time.Millisecond {
		m.busy, m.healthy = 0, 0
	}
	// Exclude startup, idle desktops, sparse data, network loss and stalled IPC.
	if gap < 750*time.Millisecond || now.Sub(m.started) < 5*time.Second ||
		received*1000000 < fps*duration*2/3 || decoded == 0 || network*50 > received {
		m.busy, m.healthy = 0, 0
		return stats, false, false
	}
	// Use decoder/presenter cost as corroboration. An idle encoder, or V-sync
	// alone when all frames reach the display, must never reduce the rate.
	slow := decodeUs*fps >= 900000*decoded || rendered > 0 && renderUs*fps >= 900000*rendered
	if rendered*5 <= received*4 && (slow || dropped*5 >= received) {
		m.healthy = 0
		m.busy++
		if m.busy >= 5 {
			m.busy = 0
			return stats, true, false
		}
	} else {
		m.busy = 0
		if rendered*100 >= received*95 && rendered*1000000 >= fps*duration*9/10 {
			m.healthy++
		} else {
			m.healthy = 0
		}
	}
	return stats, false, m.healthy == 12
}

// A stats receipt never confirms playback, changes a lease, or wakes config subscribers.
func (a *Agent) recordWindow(s *outputSession, monitor *rateMonitor, line string, now time.Time, presented bool) {
	stats, reduce, stable := monitor.sample(line, now)
	if !presented {
		monitor.busy, monitor.healthy = 0, 0
	}
	if stats == nil {
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.outputs[s.Connector] != s || s.cancel == nil || s.retryFPS != 0 || s.Profile == nil {
		return
	}
	s.Stats = stats
	if !presented || !a.adaptivePlayback() || s.request.Profile.FPS <= 30 {
		return
	}
	if reduce && s.Profile.FPS > 30 {
		a.reduceRateLocked(s, "sustained decoder or renderer overload")
	} else if stable {
		a.rememberRateLocked(s, now)
	}
}

// A HUD change on reconnect doesn't change decoder load or invalidate a proven rate.
func (p Profile) rateProfile() Profile {
	p.PerformanceOverlay = false
	return p
}

// Keep only proven rates, in memory and for a limited time. Never carry a
// slowdown across a monitor change, different source profile or sibling load.
type rateHint struct {
	edid, region string
	requested    Profile
	other        decoderLoad
	fps          int
	expires      time.Time
}

func (a *Agent) adaptivePlayback() bool {
	hw := a.effectiveHardwareProfile()
	return a.platformPlayer == "" && a.androidPlayback == nil && hw.LegacyIntelXorg && hw.HardwareDecode
}

func (a *Agent) rememberRateLocked(s *outputSession, now time.Time) {
	if a.outputs[s.Connector] != s || s.cancel == nil || s.Profile == nil || s.State != "streaming" || s.Profile.FPS >= s.request.Profile.FPS {
		return
	}
	if a.rateHints == nil {
		a.rateHints = make(map[string]rateHint)
	}
	a.rateHints[s.Connector] = rateHint{edid: s.display.EDIDHash, region: s.display.RegionID, requested: s.request.Profile.rateProfile(),
		other: a.decoderLoadLocked(a.publishedDisplaysLocked(), s.Connector, false), fps: s.Profile.FPS, expires: now.Add(30 * time.Minute)}
}

func (a *Agent) hintedRateLocked(d Display, requested Profile, now time.Time) int {
	h, ok := a.rateHints[d.Connector]
	if ok && now.Before(h.expires) && h.edid == d.EDIDHash && h.region == d.RegionID && h.requested == requested.rateProfile() &&
		h.other == a.decoderLoadLocked(a.publishedDisplaysLocked(), d.Connector, false) {
		return h.fps
	}
	return 0
}

func lowerStreamRate(p Profile, fps int) Profile {
	if fps > 0 && fps < p.FPS {
		p.Bitrate = max(8000, p.Bitrate*fps/p.FPS)
		p.FPS = fps
	}
	return p
}

// A whole screen has no region FPS selector. Keep its native pixel dimensions
// on software decode when a lower supported stream rate fits the CPU budget.
func (a *Agent) wholeStreamFPS(width, height, fps int) int {
	if a.platformPlayer != "" || a.androidPlayback != nil || a.effectiveHardwareProfile().HardwareDecode {
		return fps
	}
	area := int64(width) * int64(height)
	if area*int64(fps) > softwareDecodePixelLimit {
		for _, candidate := range []int{60, 45, 30, 24} {
			if candidate < fps && area*int64(candidate) <= softwareDecodePixelLimit {
				return candidate
			}
		}
	}
	return fps // Admission will reject modes that do not fit at any supported rate.
}

func (a *Agent) nextRateLocked(s *outputSession, now time.Time) int {
	if !a.adaptivePlayback() || a.outputs[s.Connector] != s || s.cancel == nil || s.Profile == nil || s.Profile.FPS <= 30 || s.Decoder != "vaapi" ||
		(s.State != "streaming" && s.State != "rendering_unverified") || s.LastError != "" || s.covered ||
		a.saved.Paused || a.updating || a.sleepingOutputs[s.Connector] != nil || a.status.Generation != s.request.Generation {
		return 0
	}
	lease := a.leaseForOwnerLocked(s.owner)
	if lease == nil || !lease.Explicit || lease.Expired(now) || lease.ID != s.leaseID || lease.Peer != s.peer ||
		a.isOwnerDisplayOffLocked(s.owner, now) || a.ownerDisplayPowerLocked(s.owner, now) == "locked" {
		return 0
	}
	d, ok := a.resolveOutput(a.status.Displays, s.owner, s.Connector, s.request.EDID)
	if !ok || !sameOutputGeometry(d, s.display) {
		return 0
	}
	parent := d.Connector
	if d.Parent != "" {
		parent = d.Parent
		if d.RegionID != "" {
			claim := a.claims[s.Connector]
			if claim.ClaimID != s.request.ClaimID || claim.Lease != lease.ID {
				return 0
			}
		}
	}
	if change := a.layoutChanges[parent]; change != nil && change.state == "pending" {
		return 0
	}
	for _, rate := range []int{60, 45, 30} {
		if rate < s.Profile.FPS {
			return rate
		}
	}
	return 0
}

// Moonlight negotiates FPS at stream start. Only restart this one player;
// keep the original request for idempotence and the host display mode intact.
func (a *Agent) reduceRateLocked(s *outputSession, reason string) bool {
	fps := a.nextRateLocked(s, time.Now())
	if fps == 0 || s.retryFPS != 0 {
		return false
	}
	a.appendPlayerLog(fmt.Sprintf("[%s] %s: %dx%d %d -> %d fps", s.Connector, reason, s.Profile.Width, s.Profile.Height, s.Profile.FPS, fps))
	delete(a.rateHints, s.Connector)
	s.retryFPS = fps
	if s.timer != nil {
		s.timer.Stop()
		s.timer = nil
	}
	// Keep draining the pipe. cmd.Wait completes without the agent lock, and
	// an explicit disconnect, hotplug or lease change can still cancel retry.
	s.cancel()
	a.publishLocked()
	return true
}

// Called only by the wait goroutine after close(s.done), never by the reader.
func (a *Agent) restartAtLowerRateLocked(s *outputSession) bool {
	fps := s.retryFPS
	if fps == 0 || a.nextRateLocked(s, time.Now()) != fps {
		return false
	}
	a.stopOutputLocked(s, "")
	if err := a.startOutputWithFallbackLocked(s.owner, s.peer, s.leaseID, s.request, s.display, "", true, fps); err != nil {
		if a.outputs[s.Connector] == s {
			s.LastError = "PLAYER_START_FAILED"
			if limit, ok := err.(outputLimitError); ok {
				s.LastError = string(limit)
			}
		}
		a.updatePowerLocked()
		a.reconcileCastAsync()
	}
	a.publishLocked()
	return true
}
