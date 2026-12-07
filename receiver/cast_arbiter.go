package main

import (
	"bufio"
	"context"
	"fmt"
	"log"
	"os"
	"os/exec"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"
)

// CastStatus describes an active external cast session (AirPlay or Android/Xiaomi DLNA).
type CastStatus struct {
	Protocol  string `json:"protocol"`
	Connector string `json:"connector"`
	State     string `json:"state"`
	Title     string `json:"title,omitempty"`
	StartedAt int64  `json:"started_at,omitempty"`
}

// CastCapabilities reports whether AirPlay and DLNA casting are installed and currently available.
type CastCapabilities struct {
	AirPlay   bool   `json:"airplay"`
	DLNA      bool   `json:"dlna"`
	Available bool   `json:"available"`
	Target    string `json:"target,omitempty"`
	Reason    string `json:"reason,omitempty"`
}

// selectCastTargetDisplay chooses the preferred online idle display for external casting.
// Rules:
//   - Never preempts an active Windows extended display (multi-output or legacy single-display).
//   - If one display is extending Windows and another online active display is idle, selects the idle display.
//   - If all displays are idle, prefers the primary display (then lowest persistent number, then connector name).
//   - If zero idle online displays exist, returns ok=false so external casting pauses advertising.
func selectCastTargetDisplay(displays []Display, busyConnectors map[string]bool, legacyStreaming bool) (Display, bool) {
	if legacyStreaming {
		return Display{}, false
	}
	var idle []Display
	for _, d := range displays {
		if !d.Active || d.LinkBad || d.Current.Width <= 0 || d.Current.Height <= 0 {
			continue
		}
		if busyConnectors[d.Connector] {
			continue
		}
		idle = append(idle, d)
	}
	if len(idle) == 0 {
		return Display{}, false
	}
	slices.SortStableFunc(idle, func(l, r Display) int {
		if l.Primary != r.Primary {
			if l.Primary {
				return -1
			}
			return 1
		}
		ln, rn := l.Number, r.Number
		if ln == 0 {
			ln = 999
		}
		if rn == 0 {
			rn = 999
		}
		if ln != rn {
			return ln - rn
		}
		return strings.Compare(l.Connector, r.Connector)
	})
	return idle[0], true
}

func castAdvertisedResolution(target Display, concurrentWindowsStream bool) (int, int) {
	w, h := target.Current.Width, target.Current.Height
	if w <= 0 || h <= 0 {
		return 1920, 1080
	}
	if concurrentWindowsStream && (w > 1920 || h > 1080) {
		return 1920, 1080
	}
	return w, h
}

type castManager struct {
	agent       *Agent
	uxplayPath  string
	mpvPath     string
	xdotoolPath string
	xpropPath   string

	reconcileCh chan struct{}
	stopCh      chan struct{}
	workerDone  chan struct{}

	reconcileMu  sync.Mutex
	closed       bool
	activeTarget *Display

	mu                  sync.Mutex
	airplayProc         *exec.Cmd
	airplayStop         context.CancelFunc
	airplayDone         chan struct{}
	airplayKey          string
	airplayStartedAt    time.Time
	airplayBackoffUntil time.Time

	dlna *dlnaRenderer
}

func newCastManager(a *Agent) *castManager {
	if a.controlOnly || os.Getenv("DISPLAY") == "" || os.Getenv("SCREENBRIDGE_DISABLE_CAST") == "1" || os.Getenv("WYSE_DISABLE_CAST") == "1" {
		return nil
	}
	uxplay, _ := exec.LookPath("uxplay")
	mpv, _ := exec.LookPath("mpv")
	xdotool, _ := exec.LookPath("xdotool")
	xprop, _ := exec.LookPath("xprop")
	if uxplay == "" && mpv == "" {
		return nil
	}
	cm := &castManager{
		agent:       a,
		uxplayPath:  uxplay,
		mpvPath:     mpv,
		xdotoolPath: xdotool,
		xpropPath:   xprop,
		reconcileCh: make(chan struct{}, 1),
		stopCh:      make(chan struct{}),
		workerDone:  make(chan struct{}),
	}
	if mpv != "" {
		cm.dlna = newDLNARenderer(a, cm, mpv)
	}
	go cm.reconcileLoop()
	log.Printf("cast manager ready: airplay=%v dlna=%v", uxplay != "", mpv != "")
	return cm
}

func (cm *castManager) requestReconcile() {
	if cm == nil {
		return
	}
	select {
	case cm.reconcileCh <- struct{}{}:
	default:
	}
}

func (cm *castManager) reconcileLoop() {
	defer close(cm.workerDone)
	for {
		select {
		case <-cm.stopCh:
			return
		case <-cm.reconcileCh:
			displays, busy, legacy, active := cm.agent.castSnapshot()
			cm.reconcile(displays, busy, legacy, active)
		}
	}
}

func (cm *castManager) noteActiveTarget(target Display) {
	cm.reconcileMu.Lock()
	copyTarget := target
	cm.activeTarget = &copyTarget
	cm.reconcileMu.Unlock()
}

func (cm *castManager) capabilitiesLocked(displays []Display, busy map[string]bool, legacy bool, active *CastStatus) *CastCapabilities {
	if cm == nil {
		return nil
	}
	cap := &CastCapabilities{
		AirPlay: cm.uxplayPath != "",
		DLNA:    cm.mpvPath != "",
	}
	if active != nil {
		cap.Available = true
		cap.Target = active.Connector
		return cap
	}
	target, ok := selectCastTargetDisplay(displays, busy, legacy)
	if ok {
		cap.Available = true
		cap.Target = target.Connector
	} else {
		cap.Available = false
		if len(busy) > 0 || legacy {
			cap.Reason = "ALL_DISPLAYS_EXTENDING"
		} else {
			cap.Reason = "NO_ACTIVE_DISPLAY"
		}
	}
	return cap
}

func (cm *castManager) reconcile(displays []Display, busy map[string]bool, legacy bool, active *CastStatus) {
	if cm == nil {
		return
	}
	cm.reconcileMu.Lock()
	defer cm.reconcileMu.Unlock()
	if cm.closed {
		return
	}

	// If an external cast is currently active, verify its display is still online, healthy,
	// and has unchanged geometry; keep the other external cast protocol paused.
	if active != nil {
		stillHealthy := false
		for _, d := range displays {
			if d.Connector == active.Connector && d.Active && !d.LinkBad && !busy[d.Connector] && !legacy {
				if cm.activeTarget == nil || sameOutputGeometry(d, *cm.activeTarget) {
					stillHealthy = true
				}
				break
			}
		}
		if !stillHealthy {
			cm.stopActiveCastLocked()
			return
		}
		if active.Protocol == "dlna" {
			cm.stopAirPlay()
		} else if active.Protocol == "airplay" && cm.dlna != nil {
			cm.dlna.setAvailable(false, Display{}, "")
		}
		return
	}

	cm.activeTarget = nil
	target, ok := selectCastTargetDisplay(displays, busy, legacy)
	if !ok {
		cm.stopAirPlay()
		if cm.dlna != nil {
			cm.dlna.setAvailable(false, Display{}, "")
		}
		return
	}

	concurrent := len(busy) > 0
	friendlyName := "ScreenBridge"
	if concurrent {
		friendlyName = "ScreenBridge (" + target.Connector + ")"
	}
	w, h := castAdvertisedResolution(target, concurrent)

	if cm.uxplayPath != "" {
		cm.ensureAirPlay(target, friendlyName, w, h)
	}
	if cm.dlna != nil {
		cm.dlna.setAvailable(true, target, friendlyName)
	}
}

func (cm *castManager) stopActiveCast() {
	if cm == nil {
		return
	}
	cm.reconcileMu.Lock()
	defer cm.reconcileMu.Unlock()
	cm.stopActiveCastLocked()
}

func (cm *castManager) stopActiveCastLocked() {
	cm.activeTarget = nil
	cm.stopAirPlay()
	if cm.dlna != nil {
		cm.dlna.stopPlayback()
	}
	cm.agent.setExternalCast(nil)
}

func (cm *castManager) shutdown() {
	if cm == nil {
		return
	}
	cm.reconcileMu.Lock()
	if cm.closed {
		cm.reconcileMu.Unlock()
		return
	}
	cm.closed = true
	cm.activeTarget = nil
	close(cm.stopCh)
	cm.stopAirPlay()
	if cm.dlna != nil {
		cm.dlna.shutdown()
	}
	cm.reconcileMu.Unlock()
	<-cm.workerDone
}

func (cm *castManager) ensureAirPlay(target Display, name string, width, height int) {
	key := fmt.Sprintf("%s|%s|%d,%d,%d,%d|%dx%d", target.Connector, name, target.X, target.Y, target.Current.Width, target.Current.Height, width, height)
	now := time.Now()
	cm.mu.Lock()
	if cm.airplayProc != nil && cm.airplayKey == key {
		cm.mu.Unlock()
		return
	}
	if cm.airplayProc == nil && cm.airplayKey == "" && now.Before(cm.airplayBackoffUntil) {
		cm.mu.Unlock()
		return
	}
	cm.mu.Unlock()

	cm.stopAirPlay()

	ctx, cancel := context.WithCancel(context.Background())
	args := []string{
		"-n", name,
		"-s", fmt.Sprintf("%dx%d@60", width, height),
		"-nohold",
		"-vs", "autovideosink",
	}
	cmd := exec.CommandContext(ctx, cm.uxplayPath, args...)
	cmd.Env = append(os.Environ(),
		"GST_VAAPI_ALL_DRIVERS=1",
		"LC_ALL=C.UTF-8",
	)
	cmd.Env = append(cmd.Env, cm.agent.effectiveHardwareProfile().EnvVars()...)
	configureChildProcess(cmd)
	cmd.WaitDelay = 3 * time.Second

	reader, writer, err := os.Pipe()
	if err != nil {
		cancel()
		log.Printf("airplay pipe: %v", err)
		return
	}
	cmd.Stdout, cmd.Stderr = writer, writer
	if err := cmd.Start(); err != nil {
		writer.Close()
		reader.Close()
		cancel()
		cm.mu.Lock()
		cm.airplayBackoffUntil = time.Now().Add(5 * time.Second)
		cm.mu.Unlock()
		log.Printf("airplay start: %v", err)
		return
	}
	writer.Close()
	done := make(chan struct{})
	startedAt := time.Now()

	cm.mu.Lock()
	cm.airplayProc = cmd
	cm.airplayStop = cancel
	cm.airplayDone = done
	cm.airplayKey = key
	cm.airplayStartedAt = startedAt
	cm.airplayBackoffUntil = time.Time{}
	cm.mu.Unlock()

	go func() {
		defer reader.Close()
		scanner := bufio.NewScanner(reader)
		scanner.Buffer(make([]byte, 4096), 128*1024)
		var sessionActive bool
		var pinStop chan struct{}
		stopPin := func() {
			if pinStop != nil {
				close(pinStop)
				pinStop = nil
			}
		}
		defer stopPin()
		for scanner.Scan() {
			line := scanner.Text()
			lower := strings.ToLower(line)
			if strings.Contains(lower, "raop_rtp_mirror starting") ||
				strings.Contains(lower, "begin streaming") ||
				strings.Contains(lower, "connection established") ||
				strings.Contains(lower, "mirroring started") {
				if sessionActive {
					continue
				}
				if !cm.agent.tryBeginExternalCast(&CastStatus{
					Protocol:  "airplay",
					Connector: target.Connector,
					State:     "active",
					Title:     "AirPlay",
					StartedAt: time.Now().Unix(),
				}) {
					// Target display was claimed by Windows or another cast; drop this AirPlay session.
					go cm.stopAirPlay()
					return
				}
				sessionActive = true
				cm.noteActiveTarget(target)
				cm.requestReconcile()
				stopPin()
				pinStop = make(chan struct{})
				go cm.pinAirPlayWindowLoop(ctx, pinStop, target)
			} else if strings.Contains(lower, "connection closed") ||
				strings.Contains(lower, "raop_rtp_mirror finished") ||
				strings.Contains(lower, "client disconnected") ||
				strings.Contains(lower, "mirroring stopped") {
				if !sessionActive {
					continue
				}
				sessionActive = false
				stopPin()
				cm.agent.clearExternalCast("airplay")
			}
		}
	}()

	go func() {
		_ = cmd.Wait()
		close(done)
		wasCurrent := false
		cm.mu.Lock()
		if cm.airplayProc == cmd {
			wasCurrent = true
			cm.airplayProc = nil
			cm.airplayStop = nil
			cm.airplayDone = nil
			cm.airplayKey = ""
			if time.Since(cm.airplayStartedAt) < 3*time.Second {
				cm.airplayBackoffUntil = time.Now().Add(5 * time.Second)
			}
		}
		cm.mu.Unlock()
		if wasCurrent {
			cm.agent.clearExternalCast("airplay")
		}
	}()
}

func (cm *castManager) stopAirPlay() {
	cm.mu.Lock()
	stop := cm.airplayStop
	done := cm.airplayDone
	cm.airplayProc = nil
	cm.airplayStop = nil
	cm.airplayDone = nil
	cm.airplayKey = ""
	cm.mu.Unlock()
	if stop != nil {
		stop()
	}
	if done != nil {
		select {
		case <-done:
		case <-time.After(3 * time.Second):
		}
	}
}

// pinAirPlayWindowLoop continuously keeps GStreamer/UxPlay video windows borderless and pinned
// strictly to target's X11 geometry, handling orientation changes and window recreations.
func (cm *castManager) pinAirPlayWindowLoop(ctx context.Context, stop <-chan struct{}, target Display) {
	if cm.xdotoolPath == "" {
		return
	}
	ticker := time.NewTicker(400 * time.Millisecond)
	defer ticker.Stop()
	lastPinned := ""
	for {
		select {
		case <-ctx.Done():
			return
		case <-stop:
			return
		case <-ticker.C:
		}
		out, err := exec.CommandContext(ctx, cm.xdotoolPath, "search", "--onlyvisible", "--name", "UxPlay|GStreamer|gst-").Output()
		if err != nil {
			continue
		}
		ids := strings.Fields(string(out))
		if len(ids) == 0 {
			continue
		}
		winID := ids[len(ids)-1]
		if winID != lastPinned && cm.xpropPath != "" {
			// Strip Openbox window decorations so the video fills the exact target monitor rect.
			_ = exec.CommandContext(ctx, cm.xpropPath, "-id", winID, "-f", "_MOTIF_WM_HINTS", "32c", "-set", "_MOTIF_WM_HINTS", "2, 0, 0, 0, 0").Run()
			lastPinned = winID
		}
		_ = exec.CommandContext(ctx, cm.xdotoolPath,
			"windowmove", "--sync", winID, strconv.Itoa(target.X), strconv.Itoa(target.Y),
			"windowsize", "--sync", winID, strconv.Itoa(target.Current.Width), strconv.Itoa(target.Current.Height),
			"windowraise", winID,
		).Run()
	}
}
