package main

import (
	"bufio"
	"context"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"math"
	"math/big"
	"net"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"time"

	"wyse-receiver/internal/controlcore"
)

const outputPortInterval = 32

type outputRequest struct {
	ClaimID    string  `json:"claim_id,omitempty"`
	Connector  string  `json:"connector"`
	EDID       string  `json:"edid_sha256"`
	Generation uint64  `json:"display_generation"`
	VideoPort  int     `json:"video_port"`
	Profile    Profile `json:"stream_profile,omitempty"`
}

type outputStatus struct {
	Stats      *OutputStats `json:"stats,omitempty"`
	Connector  string       `json:"connector"`
	State      string       `json:"state"`
	Profile    *Profile     `json:"stream_profile,omitempty"`
	LastError  string       `json:"last_error,omitempty"`
	Codec      string       `json:"codec,omitempty"`
	Decoder    string       `json:"decoder,omitempty"`
	ConnectMs  int64        `json:"connect_ms,omitempty"`
	Occupied   bool         `json:"occupied,omitempty"`
	PowerState string       `json:"power_state,omitempty"`
}

type outputSession struct {
	androidPlayer *androidPlayback
	outputStatus
	owner            string
	peer             string
	leaseID          string
	request          outputRequest
	display          Display
	parent           Display
	placementID      string
	cancel           context.CancelFunc
	done             <-chan struct{}
	timer            *time.Timer
	restorePairing   func()
	playerPID        int
	retryFPS         int
	covered          bool
	canFallback      bool
	expectFirstFrame bool
	compositorParent string
	compositorSlot   int
	startedAt        time.Time
}

func validQualityMode(mode string) bool {
	return mode == "" || mode == "balanced" || mode == "low_latency" || mode == "sharp_text"
}

func outputVideoPort(port int) bool {
	return port >= managedVideoPort && port <= 65514 && (port-managedVideoPort)%outputPortInterval == 0
}

func (p Profile) validOutput() bool {
	return validQualityMode(p.QualityMode) && (p.valid() || (p.Width == 1280 && p.Height == 720 && p.FPS == 60 && p.Bitrate >= 8000 && p.Bitrate <= 20000))
}

func (d Display) acceptsOutputProfile(p Profile) bool {
	if !validQualityMode(p.QualityMode) {
		return false
	}
	rateMatches := math.Abs(d.Current.Rate-float64(p.FPS)) <= .51 || (p.FPS == 60 && math.Abs(d.Current.Rate-59) <= .2)
	longSide, shortSide := max(p.Width, p.Height), min(p.Width, p.Height)
	exact := p.Width == d.Current.Width && p.Height == d.Current.Height && rateMatches &&
		p.Width >= 640 && p.Height >= 480 && longSide <= 3840 && shortSide <= 2160 && p.Width%2 == 0 && p.Height%2 == 0 &&
		p.FPS >= 24 && p.FPS <= 75 && p.Bitrate >= 8000 && p.Bitrate <= 80000
	if exact || d.Parent != "" {
		return exact
	}
	// Keep the existing API usable for already installed Windows clients.
	_, matches := d.match(p)
	compatible := p.Width == 1280 && p.Height == 720 && p.FPS == 60 && d.Current.Width >= 1024 && d.Current.Height >= 720 &&
		(math.Abs(d.Current.Rate-60) <= .3 || math.Abs(d.Current.Rate-59) <= .2)
	return p.validOutput() && (matches || compatible)
}

func (a *Agent) outputPlayer() string {
	if a.platformPlayer != "" {
		return a.platformPlayer
	}
	const installed = "/usr/lib/screenbridge/moonlight-output"
	if _, err := os.Stat(installed); err == nil {
		return installed
	}
	if _, err := os.Stat(preservedOutputPlayer); err == nil {
		return preservedOutputPlayer
	}
	return filepath.Join(a.dataDir, "moonlight-6.2.0-output", "AppRun")
}

func (a *Agent) supportsOutputSessions() bool {
	if a.controlOnly {
		return len(a.platformPlaybackBlockers(a.status.Displays)) == 0
	}
	info, err := os.Stat(a.outputPlayer())
	return a.manageStandbyOutputs && err == nil && info.Mode().IsRegular() && info.Mode().Perm()&0100 != 0
}

func (a *Agent) platformPlaybackBlockers(displays []Display) []string {
	if a.androidPlayback != nil {
		return a.androidPlayback.blockers(displays, time.Now())
	}
	if a.platformPlaybackBlocker != "" {
		return []string{a.platformPlaybackBlocker}
	}
	var blockers []string
	if info, err := os.Stat(a.platformPlayer); err != nil || !info.Mode().IsRegular() {
		blockers = append(blockers, "PREVIEW_PLAYER_UNAVAILABLE")
	}
	primary := slices.IndexFunc(displays, func(d Display) bool { return d.Active && d.Primary })
	if primary < 0 {
		return append(blockers, "PREVIEW_PRIMARY_DISPLAY_REQUIRED")
	}
	hasValidDisplay := false
	hasValidRes := false
	hasValidRate := false
	for _, d := range displays {
		if !d.Active {
			continue
		}
		m := d.Current
		resOK := m.Width >= 640 && m.Height >= 480 && max(m.Width, m.Height) <= 3840 && min(m.Width, m.Height) <= 2160 && m.Width%2 == 0 && m.Height%2 == 0
		rateOK := m.Rate >= 24 && m.Rate <= 75
		if resOK {
			hasValidRes = true
		}
		if rateOK {
			hasValidRate = true
		}
		if resOK && rateOK {
			hasValidDisplay = true
		}
	}
	if !hasValidDisplay {
		if !hasValidRes {
			blockers = append(blockers, "PREVIEW_RESOLUTION_UNSUPPORTED")
		}
		if !hasValidRate {
			blockers = append(blockers, "PREVIEW_REFRESH_UNSUPPORTED")
		}
		if hasValidRes && hasValidRate {
			blockers = append(blockers, "PREVIEW_RESOLUTION_UNSUPPORTED")
		}
	}
	return blockers
}

func (a *Agent) outputSnapshotLocked() []outputStatus {
	statuses := make([]outputStatus, 0, len(a.outputs))
	now := time.Now()
	for _, session := range a.outputs {
		// The ordering/configuration snapshot is also persisted by the local shell.
		// Attach volatile windows only to the requesting player's owner view.
		status := a.outputStatusLocked(session, now)
		status.Stats = nil
		statuses = append(statuses, status)
	}
	slices.SortFunc(statuses, func(l, r outputStatus) int { return strings.Compare(l.Connector, r.Connector) })
	return statuses
}

func (a *Agent) outputStatusLocked(session *outputSession, now time.Time) outputStatus {
	status := session.outputStatus
	status.Stats = status.Stats.live(now)
	if status.State == "placing" || session.retryFPS != 0 {
		status.State = "starting"
		status.Stats = nil
	}
	sleep := a.sleepingOutputs[session.Connector]
	switch {
	case sleep != nil && sleep.LastError != "":
		status.PowerState = "wake_failed"
	case sleep != nil && sleep.Waking:
		status.PowerState = "waking"
	case sleep != nil && (sleep.Method != "blackout" || a.power.state == "standby"):
		status.PowerState = "standby"
	case sleep != nil:
		status.PowerState = "blackout"
	case session.covered && a.ownerDisplayPowerLocked(session.owner, now) == "locked":
		status.PowerState = "locked"
	case session.covered:
		status.PowerState = "waking"
	}
	return status
}

func (a *Agent) hasOutputPlayersLocked() bool {
	for _, session := range a.outputs {
		if session.cancel != nil {
			return true
		}
	}
	return false
}

func (a *Agent) stopOutputLocked(session *outputSession, code string) {
	if claim, ok := a.claims[session.Connector]; ok && claim.Owner == session.owner && claim.ClaimID == session.request.ClaimID && session.cancel != nil && (session.State == "streaming" || session.State == "rendering_unverified") {
		claim.Deadline = time.Now().Add(30 * time.Second)
		a.claims[session.Connector] = claim
	}
	if a.touchGrant != nil && a.touchGrant.session == session {
		a.clearTouchLocked()
	}
	if grant := a.splitTouchGrants[session.request.Connector]; grant != nil && grant.session == session {
		a.removeTouchGrantLocked(grant)
	}
	if session.timer != nil {
		session.timer.Stop()
		session.timer = nil
	}
	if session.cancel != nil {
		session.cancel()
		<-session.done
		session.cancel = nil
	}
	a.releaseCompositorSlotLocked(session)
	if session.restorePairing != nil {
		session.restorePairing()
		session.restorePairing = nil
	}
	session.State, session.LastError, session.Profile, session.retryFPS = "waiting_host", code, nil, 0
	session.Codec, session.Decoder, session.ConnectMs, session.Stats = "", "", 0, nil
}

func (a *Agent) coverOwnerOutputsLocked(owner string) {
	var stopping []*outputSession
	for _, session := range a.outputs {
		if session.owner == owner {
			session.covered = true
			if session.cancel != nil {
				session.cancel()
				stopping = append(stopping, session)
			}
		}
	}
	for _, session := range stopping {
		a.stopOutputLocked(session, "")
	}
}

func (a *Agent) clearOwnerOutputsLocked(owner string) {
	if owner == "" {
		a.clearOutputsLocked()
		return
	}
	var matching []*outputSession
	for _, session := range a.outputs {
		if session != nil && session.owner == owner {
			if session.timer != nil {
				session.timer.Stop()
				session.timer = nil
			}
			if session.cancel != nil {
				session.cancel()
			}
			matching = append(matching, session)
		}
	}
	for _, session := range matching {
		a.stopOutputLocked(session, "")
		delete(a.outputs, session.Connector)
	}
	if len(a.outputs) == 0 {
		a.outputs = nil
		if a.status.Layout == "outputs" {
			a.power.idleFrom, a.power.sleepAt = time.Time{}, time.Time{}
			a.standbyAttempt = ""
			if a.power.state != "standby" {
				a.refreshOutputsLocked()
			}
		}
	}
	a.reconcileCastAsync()
}

func (a *Agent) clearOutputsLocked() {
	for _, session := range a.outputs {
		if session.timer != nil {
			session.timer.Stop()
			session.timer = nil
		}
		if session.cancel != nil {
			session.cancel()
		}
	}
	for _, session := range a.outputs {
		a.stopOutputLocked(session, "")
	}
	a.outputs = nil
	if a.status.Layout == "outputs" {
		a.power.idleFrom, a.power.sleepAt = time.Time{}, time.Time{}
		a.standbyAttempt = ""
		if a.power.state != "standby" {
			a.refreshOutputsLocked()
		}
	}
	a.reconcileCastAsync()
}

func outputTarget(displays []Display, connector, edid string) (Display, bool) {
	index := slices.IndexFunc(displays, func(d Display) bool { return d.Connector == connector })
	if index < 0 {
		return Display{}, false
	}
	d := displays[index]
	if !d.Active || d.LinkBad || d.Current.Width <= 0 || d.Current.Height <= 0 || d.EDIDHash != edid {
		return Display{}, false
	}
	for i, other := range displays {
		if i != index && other.Active && d.X < other.X+other.Current.Width && other.X < d.X+d.Current.Width &&
			d.Y < other.Y+other.Current.Height && other.Y < d.Y+d.Current.Height {
			return Display{}, false
		}
	}
	return d, true
}

func sameOutputGeometry(left, right Display) bool {
	return left.X == right.X && left.Y == right.Y && left.Current == right.Current && left.Rotation == right.Rotation && left.RegionID == right.RegionID
}

func (a *Agent) checkOutputsLocked(displays []Display) {
	for _, session := range a.outputs {
		if session.cancel == nil {
			continue
		}
		actual, ok := a.resolveOutput(displays, session.owner, session.request.Connector, session.request.EDID)
		if ok && session.parent.Connector != "" {
			parent, _, placed := splitDesktopPlacement(displays, actual)
			ok = placed && sameOutputGeometry(parent, session.parent)
		}
		if !ok || !sameOutputGeometry(actual, session.display) {
			a.stopOutputLocked(session, "DISPLAY_CHANGED")
		}
	}
}

func (a *Agent) startOutputLocked(owner, peer, leaseID string, in outputRequest, display Display, pin string) error {
	return a.startOutputWithFallbackLocked(owner, peer, leaseID, in, display, pin, false, 0)
}

type outputLimitError string

func (e outputLimitError) Error() string { return string(e) }

// The caller holds a.mu, so an additional stream cannot reserve the same remaining budget concurrently.
func (a *Agent) checkOutputLocked(connector string, profile Profile) (Profile, string) {
	// Linux uses one decoder pool for whole panels and independent regions.
	// Neither a saved layout for a disconnected display nor its removal changes
	// that policy. Keep the v4 all-at-once player on its separate reservation path.
	linux := a.androidPlayback == nil && a.platformPlayer == ""
	if a.splitPlan == nil && (linux || len(a.publishedDisplaysLocked()) != 0) {
		return a.checkPublishedLocked(connector, profile)
	}
	if a.platformPlayer != "" && a.splitPlan == nil {
		return profile, ""
	}
	budget := a.effectiveHardwareProfile().MaxBitrateKbps
	if a.androidPlayback != nil || a.splitPlan != nil {
		_, _, budget, _ = a.splitLimits()
	}
	if budget <= 0 {
		return profile, ""
	}
	active := 0
	for conn, session := range a.outputs {
		if conn != connector && session != nil && session.cancel != nil && session.Profile != nil {
			budget -= session.Profile.Bitrate
			active++
		}
	}
	if a.splitPlan != nil {
		// Reserve a decoder and the minimum bitrate for each selected region before it starts.
		_, _, _, pixelBudget := a.splitLimits()
		pixels := int64(profile.Width) * int64(profile.Height) * int64(profile.FPS)
		reserved := make(map[string]bool, legacySplitLimit)
		for _, d := range a.logicalSplitDisplays(a.status.Displays) {
			reserved[d.Connector] = true
			if d.Connector == connector {
				continue
			}
			pixels += int64(d.Current.Width) * int64(d.Current.Height) * int64(splitFrameCount(d.Current.Rate))
			if s := a.outputs[d.Connector]; s == nil || s.cancel == nil || s.Profile == nil {
				budget -= 8000
				active++
			}
		}
		for conn, s := range a.outputs {
			if conn != connector && !reserved[conn] && s != nil && s.cancel != nil && s.Profile != nil {
				pixels += int64(s.Profile.Width) * int64(s.Profile.Height) * int64(s.Profile.FPS)
			}
		}
		if code := regionLimitError(active+1, legacySplitLimit, pixels, pixelBudget, budget < 8000); code != "" {
			return profile, code
		}
	}
	if budget < 8000 {
		return profile, "OUTPUT_BUDGET_EXCEEDED"
	}
	profile.Bitrate = min(profile.Bitrate, budget)
	return profile, ""
}

func (a *Agent) startOutputWithFallbackLocked(owner, peer, leaseID string, in outputRequest, display Display, pin string, fallbackCompat bool, fpsLimit int) error {
	if a.androidPlayback != nil {
		if pin == "" {
			var code string
			in.Profile, code = a.checkOutputLocked(in.Connector, in.Profile)
			if code != "" {
				return outputLimitError(code)
			}
		}
		return a.startAndroidOutputLocked(owner, peer, in, display, pin)
	}
	pairing := pin != ""
	var parent Display
	placement := display
	var placementID string
	if display.Parent != "" && !pairing {
		var ok bool
		parent, placement, ok = splitDesktopPlacement(a.status.Displays, display)
		if !ok || !a.supportsSplitPlayback() {
			return errors.New("split output placement unavailable")
		}
		if a.platformPlayer != "" {
			placementID = hex.EncodeToString(controlcore.RandomBytes(16))
		}
		hw := a.effectiveHardwareProfile()
		if a.platformPlayer != "" || hw.LegacyIntelXorg || !hw.HasCodec("HEVC") {
			fallbackCompat = true // Legacy Intel/Wyse and non-HEVC hosts stay on H.264 4:2:0.
		}
	}
	targetParentConn := display.Connector
	if display.Parent != "" {
		targetParentConn = parent.Connector
	}
	var comp *outputCompositor
	compSlot := -1
	if !pairing && a.platformPlayer == "" && a.androidPlayback == nil && a.compositors != nil {
		if existing := a.compositors[targetParentConn]; existing != nil {
			if ref, ok := existing.slots[in.Connector]; ok {
				comp = existing
				compSlot = ref.slot
			}
		}
	}
	usingCompositor := comp != nil && compSlot >= 0
	effectiveProfile := in.Profile
	if !pairing {
		var code string
		if fpsLimit == 0 && a.adaptivePlayback() {
			fpsLimit = a.hintedRateLocked(display, in.Profile, time.Now())
		}
		effectiveProfile, code = a.checkOutputLocked(in.Connector, lowerStreamRate(in.Profile, fpsLimit))
		if code != "" {
			return outputLimitError(code)
		}
	}
	config := filepath.Join(a.videoRootLocked(owner), strconv.Itoa(in.VideoPort))
	if err := os.MkdirAll(config, 0700); err != nil {
		return err
	}
	settings := filepath.Join(config, "Moonlight Game Streaming Project", "Moonlight.conf")
	if a.platformPlayer != "" {
		if err := os.WriteFile(filepath.Join(config, "portable.dat"), nil, 0600); err != nil {
			return err
		}
		settings = filepath.Join(config, "Moonlight Game Streaming Project", "Moonlight.ini")
	}
	backup := settings + ".before-pair"
	backedUp := false
	if pairing {
		// Each port has its own profile. Remove stale host discovery before an explicit pairing attempt.
		if err := os.Rename(settings, backup); err == nil {
			backedUp = true
		} else if !errors.Is(err, os.ErrNotExist) {
			return err
		}
	}
	restoreBackup := func() {
		if !backedUp {
			return
		}
		if _, err := os.Stat(settings); a.platformPlayer != "" || errors.Is(err, os.ErrNotExist) {
			_ = os.Rename(backup, settings)
		}
	}
	videoHost := net.JoinHostPort(peer, strconv.Itoa(in.VideoPort))
	args := []string{"pair", videoHost, "--pin", pin}
	state := "video_pairing"
	if !pairing {
		disableVsync := effectiveProfile.QualityMode == "low_latency" || display.Parent != "" || usingCompositor
		args = streamArgumentsWithOptions(videoHost, effectiveProfile, a.platformPlayer != "", a.effectiveHardwareProfile(), fallbackCompat, disableVsync)
		state = "starting"
	}
	ctx, cancel := context.WithCancel(context.Background())
	player := a.outputPlayer()
	cmd := exec.CommandContext(ctx, player, args...)
	cmd.Dir = filepath.Dir(player)
	var receipt firstFrameReceipt
	var monitor rateMonitor
	if a.platformPlayer != "" {
		cmd.Dir = config
		if !pairing {
			// Bind SDL2 window creation directly to the target monitor's origin so Moonlight
			// never flashes on a sibling monitor before the receiver shell verifies bounds.
			cmd.Env = append(os.Environ(), fmt.Sprintf("SDL_VIDEO_WINDOW_POS=%d,%d", placement.X, placement.Y))
			// The touch window is composed over the SDL client area in Windows.
			mode := "borderless"
			if a.platformWindowMode == "windowed" || placement.Parent != "" {
				mode = "windowed"
			}
			for i, arg := range cmd.Args {
				if arg == "--display-mode" {
					cmd.Args[i+1] = mode
					break
				}
			}
		}
	} else {
		videoDriver := "x11"
		if usingCompositor {
			videoDriver = "dummy"
		}
		cmd.Env = append(os.Environ(), "XDG_CONFIG_HOME="+config,
			"SDL_AUDIODRIVER=dummy", "SDL_VIDEODRIVER="+videoDriver, "LC_ALL=C.UTF-8", "LANGUAGE=en", "WYSE_CONTROLLER=1")
		cmd.Env = append(cmd.Env, a.effectiveHardwareProfile().EnvVars()...)
		if !pairing {
			if a.desktopFirstFramePlayer != "" && a.desktopFirstFramePlayer == a.outputPlayer() {
				receipt = newFirstFrameReceipt(effectiveProfile.Width, effectiveProfile.Height)
				cmd.Env = append(cmd.Env, receipt.environment)
			}
			var statsEnv string
			monitor, statsEnv = newRateMonitor(effectiveProfile.FPS)
			cmd.Env = append(cmd.Env, statsEnv)
			if usingCompositor {
				cmd.Env = append(cmd.Env,
					"SCREENBRIDGE_COMPOSITOR_SOCK="+comp.proc.SocketPath(),
					"SCREENBRIDGE_COMPOSITOR_SLOT="+strconv.Itoa(compSlot))
			} else {
				output := placement
				if placement.Parent != "" {
					cmd.Env = append(cmd.Env, fmt.Sprintf("WYSE_REGION_RECT=%d,%d,%d,%d", placement.X, placement.Y, placement.Current.Width, placement.Current.Height))
					output = parent
				}
				cmd.Env = append(cmd.Env, fmt.Sprintf("WYSE_OUTPUT_RECT=%d,%d,%d,%d", output.X, output.Y, output.Current.Width, output.Current.Height))
			}
		}
	}
	configureChildProcess(cmd)
	cmd.WaitDelay = 3 * time.Second
	reader, writer, err := os.Pipe()
	if err != nil {
		restoreBackup()
		cancel()
		return err
	}
	cmd.Stdout, cmd.Stderr = writer, writer
	err = cmd.Start()
	writer.Close()
	if err != nil {
		restoreBackup()
		reader.Close()
		cancel()
		return err
	}
	done := make(chan struct{})
	session := &outputSession{
		outputStatus: outputStatus{Connector: in.Connector, State: state},
		owner:        owner, peer: peer, leaseID: leaseID,
		request: in, display: display, parent: parent, placementID: placementID, cancel: cancel, done: done,
		expectFirstFrame: receipt.marker != "",
		compositorSlot:   -1,
		startedAt:        time.Now(),
	}
	if usingCompositor {
		session.compositorParent = targetParentConn
		session.compositorSlot = compSlot
	}
	if previous := a.outputs[in.Connector]; previous != nil && previous.owner == owner {
		session.covered = previous.covered
	}
	if !pairing {
		session.Profile = &effectiveProfile
		session.canFallback = usingCompositor || (!fallbackCompat && (a.platformPlayer != "" || linuxVideoCodec(a.effectiveHardwareProfile()) != "H.264"))
		if a.platformPlayer != "" {
			session.playerPID = cmd.Process.Pid
		}
	} else if a.platformPlayer != "" {
		session.restorePairing = restoreBackup
	}
	if a.outputs == nil {
		a.outputs = make(map[string]*outputSession)
	}
	a.outputs[in.Connector] = session
	a.status.Layout = "outputs"
	a.status.State = "waiting_host"
	logPrefix := fmt.Sprintf("[%s:%d] ", in.Connector, in.VideoPort)
	go func() {
		defer reader.Close()
		scanner := bufio.NewScanner(reader)
		scanner.Buffer(make([]byte, 4096), 256*1024)
		evidence := playerEvidence{width: in.Profile.Width, height: in.Profile.Height, windows: a.platformPlayer != "", region: placementID == "" && display.Parent != "", compositor: usingCompositor, softwareOK: a.platformPlayer == "" && !a.effectiveHardwareProfile().HardwareDecode}
		ready, presented := false, false
		for scanner.Scan() {
			line := scanner.Text()
			complete := ready && (receipt.marker == "" || presented)
			if strings.HasPrefix(line, videoStatsPrefix) {
				a.recordWindow(session, &monitor, line, time.Now(), complete)
				continue // Never persist session-specific statistics receipts.
			}
			if receipt.matches(line) {
				presented = true
				line = "ScreenBridge first video frame submitted to the display window"
			}
			a.appendPlayerLog(logPrefix + line)
			if pairing || complete {
				continue
			}
			if !ready && (strings.Contains(line, "Please open Moonlight to pair") || strings.Contains(line, "未配对")) {
				a.mu.Lock()
				if a.outputs[in.Connector] == session && session.State == "starting" {
					session.LastError = "VIDEO_PAIR_REQUIRED"
					a.publishLocked()
				}
				a.mu.Unlock()
			}
			if !ready && evidence.observe(line) {
				ready = true
				elapsedMs := max(int64(1), time.Since(session.startedAt).Milliseconds())
				a.mu.Lock()
				if a.outputs[in.Connector] == session && session.State == "starting" {
					session.State = "rendering_unverified"
					if evidence.codec != "" {
						session.Codec = evidence.codec
					} else if !session.canFallback {
						session.Codec = "H.264"
					}
					if evidence.decoder != "" {
						session.Decoder = evidence.decoder
					}
					session.ConnectMs = elapsedMs
					if session.placementID == "" {
						a.finishOutputPlacementLocked(session)
					} else {
						// The Windows shell reveals it after validating the exact client rectangle.
						session.State = "placing"
					}
					if presented {
						a.confirmOutputFrameLocked(session)
					}
					a.publishLocked()
				}
				a.mu.Unlock()
			} else if ready && presented {
				a.mu.Lock()
				if a.confirmOutputFrameLocked(session) {
					a.publishLocked()
				}
				a.mu.Unlock()
			}
		}
	}()
	go func() {
		waitErr := cmd.Wait()
		close(done)
		a.mu.Lock()
		defer a.mu.Unlock()
		if a.outputs[in.Connector] != session || session.cancel == nil {
			return
		}
		if session.retryFPS != 0 && a.restartAtLowerRateLocked(session) {
			return
		}
		code := session.LastError
		if code == "" {
			if pairing {
				if waitErr != nil {
					if session.restorePairing == nil {
						restoreBackup()
					}
					code = "VIDEO_PAIR_REQUIRED"
				} else if a.platformPlayer != "" {
					session.restorePairing = nil
					if backedUp {
						_ = os.Remove(backup)
					}
				}
			} else {
				code = "PLAYER_EXIT"
			}
		} else if pairing && session.restorePairing == nil {
			restoreBackup()
		}
		if a.retryOutputCompatLocked(session, code) {
			return
		}
		a.stopOutputLocked(session, code)
		a.updatePowerLocked()
		a.publishLocked()
		a.reconcileCastAsync()
	}()
	timeout := 18 * time.Second
	if pairing {
		timeout = time.Minute
	} else if usingCompositor {
		// Fail fast on unexpected GPU/DMA-BUF quirks so automatic classic-X11 fallback
		// completes well within the controller's connection timeout.
		timeout = 7 * time.Second
	}
	session.timer = time.AfterFunc(timeout, func() {
		a.mu.Lock()
		defer a.mu.Unlock()
		if a.outputs[in.Connector] == session && (session.State == state || session.State == "placing") {
			code := session.LastError
			if code == "" {
				code = "FIRST_FRAME_TIMEOUT"
				if pairing {
					code = "VIDEO_PAIR_REQUIRED"
				}
			}
			if a.retryOutputCompatLocked(session, code) {
				return
			}
			restoreLegacy := pairing && session.restorePairing == nil
			a.stopOutputLocked(session, code)
			if restoreLegacy {
				restoreBackup()
			}
			a.updatePowerLocked()
			a.publishLocked()
			a.reconcileCastAsync()
		}
	})
	return nil
}

// Only an unconfirmed original player can retry. The compatibility player is
// created with canFallback=false, even if it exits before its first frame.
func (a *Agent) retryOutputCompatLocked(s *outputSession, code string) bool {
	if !s.canFallback || a.outputs[s.Connector] != s || s.cancel == nil || s.retryFPS != 0 ||
		(s.State != "starting" && s.State != "rendering_unverified") ||
		(code != "PLAYER_EXIT" && code != "FIRST_FRAME_TIMEOUT") || a.status.Generation != s.request.Generation {
		return false
	}
	lease := a.leaseForOwnerLocked(s.owner)
	if lease == nil || !lease.Explicit || lease.Expired(time.Now()) || !lease.Matches(s.owner, s.peer, s.leaseID, false) {
		return false
	}
	actual, ok := a.resolveOutput(a.status.Displays, s.owner, s.Connector, s.request.EDID)
	if !ok || !sameOutputGeometry(actual, s.display) {
		return false
	}
	s.canFallback = false
	compParent := s.compositorParent
	a.stopOutputLocked(s, "")
	if lease.Expired(time.Now()) {
		return false
	}
	if compParent != "" {
		restoreDone := a.teardownCompositorLocked(compParent, true)
		a.appendPlayerLog(fmt.Sprintf("[%s:%d] %s: auto-fallback from zero-copy compositor to classic X11 window", s.Connector, s.request.VideoPort, code))
		if restoreDone != nil {
			owner, peer, leaseID, req := s.owner, s.peer, s.leaseID, s.request
			go func() {
				select {
				case <-restoreDone:
				case <-time.After(3 * time.Second):
				}
				a.mu.Lock()
				defer a.mu.Unlock()
				if a.outputs[req.Connector] != s || s.cancel != nil || a.status.Generation != req.Generation {
					return
				}
				l := a.leaseForOwnerLocked(owner)
				if l == nil || !l.Explicit || l.Expired(time.Now()) || !l.Matches(owner, peer, leaseID, false) {
					return
				}
				disp, ok := a.resolveOutput(a.status.Displays, owner, req.Connector, req.EDID)
				if !ok {
					return
				}
				if err := a.startOutputWithFallbackLocked(owner, peer, leaseID, req, disp, "", true, 0); err != nil {
					s.LastError = code
				}
				a.publishLocked()
			}()
			return true
		}
	} else {
		a.appendPlayerLog(fmt.Sprintf("[%s:%d] %s: auto-fallback to H.264 4:2:0 decode", s.Connector, s.request.VideoPort, code))
	}
	if err := a.startOutputWithFallbackLocked(s.owner, s.peer, s.leaseID, s.request, actual, "", true, 0); err != nil {
		return false
	}
	a.publishLocked()
	return true
}

func (a *Agent) finishOutputPlacementLocked(session *outputSession) {
	session.State = "rendering_unverified"
	session.covered = false
	if session.timer != nil {
		session.timer.Stop()
		session.timer = nil
	}
	if session.expectFirstFrame {
		connector := session.Connector
		session.timer = time.AfterFunc(15*time.Second, func() {
			a.mu.Lock()
			defer a.mu.Unlock()
			if a.outputs[connector] == session && session.State == "rendering_unverified" && session.cancel != nil {
				if a.adaptivePlayback() && session.Profile != nil && session.Profile.FPS > 30 && a.reduceRateLocked(session, "decoded but no first frame") {
					return
				}
				code := session.LastError
				if code == "" {
					code = "FIRST_FRAME_TIMEOUT"
				}
				if a.retryOutputCompatLocked(session, code) {
					return
				}
				a.stopOutputLocked(session, code)
				a.updatePowerLocked()
				a.publishLocked()
				a.reconcileCastAsync()
			}
		})
	}
}

// Only the local Windows receiver shell can acknowledge a specific player's client rectangle.
func (a *Agent) updateLocalPlacement(id string, placed bool) {
	a.mu.Lock()
	defer a.mu.Unlock()
	for _, s := range a.outputs {
		if s.placementID != id || s.cancel == nil {
			continue
		}
		if !placed {
			a.stopOutputLocked(s, "DISPLAY_CHANGED")
			a.updatePowerLocked()
			a.publishLocked()
			return
		}
		if s.State == "placing" {
			a.finishOutputPlacementLocked(s)
			a.publishLocked()
		}
		return
	}
}

var reinitContextPattern = regexp.MustCompile(`Reinit context to (\d+)x(\d+)\b`)

func matchesAlignedDimension(coded, expected int) bool {
	if coded <= 0 || expected <= 0 {
		return false
	}
	if coded == expected {
		return true
	}
	for _, align := range []int{8, 16, 32, 64} {
		if coded == ((expected+align-1)/align)*align {
			return true
		}
	}
	return false
}

// matchesDecodedFrameSize matches FFmpeg "Reinit context to WxH" output against the requested
// display resolution, accounting for H.264/HEVC/AV1 codec block alignment (e.g. 1366x768 -> 1376x768 or 1368x768).
func matchesDecodedFrameSize(line string, expectedWidth, expectedHeight int) bool {
	if expectedWidth <= 0 || !strings.Contains(line, "Reinit context to ") {
		return false
	}
	m := reinitContextPattern.FindStringSubmatch(line)
	if m == nil {
		return false
	}
	w, errW := strconv.Atoi(m[1])
	h, errH := strconv.Atoi(m[2])
	if errW != nil || errH != nil {
		return false
	}
	if !matchesAlignedDimension(w, expectedWidth) {
		return false
	}
	if expectedHeight > 0 && !matchesAlignedDimension(h, expectedHeight) {
		return false
	}
	return true
}

var videoStreamFormatPattern = regexp.MustCompile(`Video stream is \d+x\d+x\d+ \(format 0x([0-9a-fA-F]+)\)`)

func codecFromMoonlightFormat(format uint64) string {
	switch format {
	case 0x0001:
		return "H.264"
	case 0x0002:
		return "H.264 4:4:4"
	case 0x0100:
		return "HEVC"
	case 0x0200:
		return "HEVC 10-bit"
	case 0x0400:
		return "HEVC 4:4:4"
	case 0x0800:
		return "HEVC 10-bit 4:4:4"
	case 0x1000:
		return "AV1"
	case 0x2000:
		return "AV1 10-bit"
	case 0x4000:
		return "AV1 4:4:4"
	case 0x8000:
		return "AV1 10-bit 4:4:4"
	default:
		return ""
	}
}

func decoderFromReinitLine(line string) string {
	switch {
	case strings.Contains(line, "pix_fmt: vaapi"):
		return "vaapi"
	case strings.Contains(line, "pix_fmt: d3d11"):
		return "d3d11"
	case strings.Contains(line, "pix_fmt: dxva2_vld"):
		return "dxva2"
	case strings.Contains(line, "pix_fmt: vulkan"):
		return "vulkan"
	case strings.Contains(line, "pix_fmt: yuv420p") || strings.Contains(line, "pix_fmt: yuv444p"):
		return "software"
	default:
		return ""
	}
}

type playerEvidence struct {
	width, height      int
	windows            bool
	region             bool
	compositor         bool
	softwareOK         bool
	positioned, frames bool
	codec, decoder     string
}

func (e *playerEvidence) observe(line string) bool {
	// Parse negotiated codec strictly from Moonlight's authoritative session.cpp format line
	// ("Video stream is WxHxFPS (format 0x...)") so capability/error logs never cause false positives.
	if m := videoStreamFormatPattern.FindStringSubmatch(line); m != nil {
		if fmtVal, err := strconv.ParseUint(m[1], 16, 64); err == nil {
			if name := codecFromMoonlightFormat(fmtVal); name != "" {
				e.codec = name
			}
		}
	}
	if e.windows {
		// Stock Moonlight does not report presentation on a particular monitor.
		// A live packet plus the expected hardware decode format is provisional.
		e.positioned = e.positioned || strings.Contains(line, "Received first video packet after ")
		if !e.frames && matchesDecodedFrameSize(line, e.width, e.height) {
			if dec := decoderFromReinitLine(line); dec == "d3d11" || dec == "dxva2" || dec == "vulkan" {
				e.decoder = dec
				e.frames = true
			}
		}
	} else {
		marker := "Wyse pinned output ready"
		if e.compositor {
			marker = "ScreenBridge compositor sink ready"
		} else if e.region {
			marker = "ScreenBridge pinned region ready"
		}
		e.positioned = e.positioned || strings.Contains(line, marker)
		if !e.frames && matchesDecodedFrameSize(line, e.width, e.height) {
			dec := decoderFromReinitLine(line)
			if dec == "vaapi" || (e.softwareOK && dec != "") {
				e.decoder = dec
				e.frames = true
			}
		}
	}
	return e.positioned && e.frames
}

func streamArguments(videoHost string, profile Profile, isWindows bool, fallbackCompat bool) []string {
	return streamArgumentsWithHardware(videoHost, profile, isWindows, defaultLinuxHardwareProfile(), fallbackCompat)
}

func linuxVideoCodec(hw HardwareProfile) string {
	if !hw.HardwareDecode || hw.LegacyIntelXorg || strings.EqualFold(hw.VAAPIDriver, "i965") ||
		isCherryViewOrWyse3040(nil, hw.Model) || strings.Contains(strings.ToLower(hw.Model), "cherryview") {
		return "H.264"
	}
	if hw.HasCodec("AV1") {
		return "auto"
	}
	// Qt's auto mode only deprioritizes AV1. FORCE_HEVC excludes it entirely.
	if hw.HasCodec("HEVC") {
		return "HEVC"
	}
	return "H.264"
}

func streamArgumentsWithHardware(videoHost string, profile Profile, isWindows bool, hw HardwareProfile, fallbackCompat bool) []string {
	return streamArgumentsWithOptions(videoHost, profile, isWindows, hw, fallbackCompat, false)
}

func streamArgumentsWithOptions(videoHost string, profile Profile, isWindows bool, hw HardwareProfile, fallbackCompat bool, disableVsync bool) []string {
	decoder := "hardware"
	if !isWindows && !hw.HardwareDecode {
		decoder = "software"
	}
	bitrate := profile.Bitrate
	if !isWindows && hw.MaxBitrateKbps > 0 && bitrate > hw.MaxBitrateKbps {
		bitrate = hw.MaxBitrateKbps
	}
	args := []string{"stream", videoHost, "Desktop", "--resolution", fmt.Sprintf("%dx%d", profile.Width, profile.Height),
		"--fps", strconv.Itoa(profile.FPS), "--bitrate", strconv.Itoa(bitrate),
		"--video-decoder", decoder, "--display-mode", "fullscreen", "--capture-system-keys", "never", "--audio-on-host", "--no-game-optimization"}
	if profile.PerformanceOverlay {
		args = append(args, "--performance-overlay")
	} else {
		args = append(args, "--no-performance-overlay")
	}
	if !isWindows {
		codec := linuxVideoCodec(hw)
		if fallbackCompat {
			codec = "H.264"
		}
		args = append(args, "--video-codec", codec, "--no-yuv444", "--no-hdr")
		if disableVsync || profile.QualityMode == "low_latency" {
			args = append(args, "--no-vsync", "--no-frame-pacing")
		}
		return args
	}
	if fallbackCompat {
		args = append(args, "--video-codec", "H.264", "--no-yuv444", "--no-hdr")
		return args
	}
	// Win64 uses Qt hardware-only SDR negotiation (H.264, HEVC, AV1)
	// and optional YUV 4:4:4 in sharp_text mode with single-attempt automatic fallback above.
	args = append(args, "--video-codec", "auto", "--no-hdr")
	switch profile.QualityMode {
	case "sharp_text":
		args = append(args, "--yuv444")
	case "low_latency":
		args = append(args, "--no-yuv444", "--no-vsync", "--no-frame-pacing")
	default:
		args = append(args, "--no-yuv444")
	}
	return args
}

func (a *Agent) handleOutputStopLocked(w http.ResponseWriter, owner string, shared bool, connector string, keepCover bool) {
	if session := a.outputs[connector]; session != nil {
		if session.owner != "" && owner != "" && session.owner != owner {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		a.stopOutputLocked(session, "")
		if !keepCover || !session.covered {
			delete(a.outputs, connector)
		}
		a.updatePowerLocked()
		a.publishLocked()
		a.reconcileCastAsync()
	}
	if sleep := a.sleepingOutputs[connector]; sleep != nil && !keepCover {
		if sleep.Owner != "" && owner != "" && sleep.Owner != owner {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		a.wakeConnectorLocked(owner, connector)
	}
	reply(w, 200, a.statusForRequestLocked(owner, shared))
}

func (a *Agent) handleOutputLocked(w http.ResponseWriter, owner string, shared bool, in outputRequest, route string) {
	if a.rejectSleepingStreamLocked(w, owner) {
		return
	}
	if !a.supportsOutputSessions() {
		if a.androidPlayback != nil {
			fail(w, 503, "PLAYBACK_UNAVAILABLE")
		} else {
			fail(w, 503, "MULTI_DISPLAY_NEEDS_MAPPING")
		}
		return
	}
	if a.proc != nil {
		fail(w, 409, "PLAYER_BUSY")
		return
	}
	if a.isConnectorBusyByCastLocked(in.Connector) {
		fail(w, 409, "CAST_IN_USE")
		return
	}
	if existing := a.outputs[in.Connector]; existing != nil && (existing.cancel != nil || existing.covered) && existing.owner != "" && existing.owner != owner {
		fail(w, 409, "OUTPUT_IN_USE")
		return
	}
	if sleep := a.sleepingOutputs[in.Connector]; sleep != nil && sleep.Owner != "" && sleep.Owner != owner {
		fail(w, 409, "OUTPUT_IN_USE")
		return
	}
	lease := a.leaseForOwnerLocked(owner)
	peer := a.peerForOwnerLocked(owner)
	if !outputVideoPort(in.VideoPort) || net.ParseIP(peer) == nil {
		fail(w, 422, "INVALID_VIDEO_PORT")
		return
	}
	if in.Generation != a.status.Generation {
		fail(w, 409, "DISPLAY_CHANGED")
		return
	}
	leaseID := ""
	if lease != nil {
		leaseID = lease.ID
	}
	if sleep := a.sleepingOutputs[in.Connector]; sleep != nil && sleep.Owner == owner {
		if err := a.wakeConnectorSynchronouslyReleasingMuLocked(owner, in.Connector); err != nil {
			if errors.Is(err, errDisplayWakeSuperseded) {
				fail(w, 409, "DISPLAY_CHANGED")
				return
			}
			fail(w, 503, "DISPLAY_WAKE_FAILED")
			return
		}
	}
	// Always perform a fresh display probe (and DPMS wake if in standby) outside a.mu so stale
	// cached bindings are rejected without blocking control/touch traffic on xrandr/xset.
	if err := a.wakeAndRefreshReleasingMuLocked(true); err != nil {
		fail(w, 503, "DISPLAY_WAKE_FAILED")
		return
	}
	// Re-verify all admission invariants after releasing a.mu during display wake/probe.
	if a.updating {
		fail(w, 409, "UPDATE_IN_PROGRESS")
		return
	}
	lease = a.leaseForOwnerLocked(owner)
	if lease == nil || lease.ID != leaseID || lease.Expired(time.Now()) {
		fail(w, 409, "SESSION_EXPIRED")
		return
	}
	peer = lease.Peer
	if a.rejectSleepingStreamLocked(w, owner) {
		return
	}
	if a.proc != nil {
		fail(w, 409, "PLAYER_BUSY")
		return
	}
	if a.isConnectorBusyByCastLocked(in.Connector) {
		fail(w, 409, "CAST_IN_USE")
		return
	}
	if existing := a.outputs[in.Connector]; existing != nil && (existing.cancel != nil || existing.covered) && existing.owner != "" && existing.owner != owner {
		fail(w, 409, "OUTPUT_IN_USE")
		return
	}
	if sleep := a.sleepingOutputs[in.Connector]; sleep != nil && sleep.Owner != "" && sleep.Owner != owner {
		fail(w, 409, "OUTPUT_IN_USE")
		return
	}
	if a.controlOnly && !a.supportsOutputSessions() {
		fail(w, 409, "DISPLAY_CHANGED")
		return
	}
	if a.reservedForOtherLocked(in.Connector, owner) {
		fail(w, 409, "OUTPUT_IN_USE")
		return
	}
	display, ok := a.resolveOutput(a.status.Displays, owner, in.Connector, in.EDID)
	if ok && display.RegionID != "" && (in.ClaimID == "" || !shared || !a.canStopRegionLocked(owner, in.Connector, in.ClaimID)) {
		fail(w, 409, "OUTPUT_IN_USE")
		return
	}
	if !ok || in.Generation != a.status.Generation {
		fail(w, 409, "DISPLAY_CHANGED")
		return
	}
	for connector, player := range a.outputs {
		if connector != in.Connector && player.cancel != nil && player.owner == owner && player.request.VideoPort == in.VideoPort {
			fail(w, 409, "PLAYER_BUSY")
			return
		}
	}
	pair := route == "POST /v2/output/pair"
	if !pair {
		if !display.acceptsOutputProfile(in.Profile) || a.androidPlayback != nil && !androidProfile(in.Profile) {
			fail(w, 422, "MODE_UNSUPPORTED")
			return
		}
	}
	if current := a.outputs[in.Connector]; current != nil && current.cancel != nil {
		if !pair && current.State != "video_pairing" && current.request == in {
			reply(w, 200, a.statusForRequestLocked(owner, shared))
			return
		}
		if current.State == "video_pairing" && !pair {
			fail(w, 409, "PLAYER_BUSY")
			return
		}
	}
	if !pair {
		if _, code := a.checkOutputLocked(in.Connector, in.Profile); code != "" {
			a.failAdmissionLocked(w, code)
			return
		}
	}
	if current := a.outputs[in.Connector]; current != nil && current.cancel != nil {
		a.stopOutputLocked(current, "")
	}
	var compParentConn string
	if !pair {
		var parent Display
		if display.Parent != "" {
			if p, _, located := splitDesktopPlacement(a.status.Displays, display); located {
				parent = p
			}
		}
		if comp, slot := a.ensureCompositorReleasingMuLocked(display, parent, in.Profile.QualityMode == "low_latency"); comp != nil && slot >= 0 {
			compParentConn = comp.parentConnector
			// Re-verify admission invariants after releasing a.mu during compositor setup.
			lease = a.leaseForOwnerLocked(owner)
			if a.updating || lease == nil || lease.ID != leaseID || lease.Expired(time.Now()) || in.Generation != a.status.Generation {
				a.releaseCompositorSlotByConnectorLocked(compParentConn, in.Connector)
				fail(w, 409, "SESSION_EXPIRED")
				return
			}
			var resolvedOK bool
			display, resolvedOK = a.resolveOutput(a.status.Displays, owner, in.Connector, in.EDID)
			if !resolvedOK {
				a.releaseCompositorSlotByConnectorLocked(compParentConn, in.Connector)
				fail(w, 409, "DISPLAY_CHANGED")
				return
			}
		}
	}
	var pin string
	if pair {
		value, err := rand.Int(rand.Reader, big.NewInt(10000))
		if err != nil {
			fail(w, 503, "PLAYER_START_FAILED")
			return
		}
		pin = fmt.Sprintf("%04d", value.Int64())
	}
	if a.saved.Paused {
		a.saved.Paused = false
		if err := a.persistLocked(); err != nil {
			a.saved.Paused = true
			if compParentConn != "" {
				a.releaseCompositorSlotByConnectorLocked(compParentConn, in.Connector)
			}
			fail(w, 500, "SAVE_FAILED")
			return
		}
	}
	if err := a.startOutputLocked(owner, peer, leaseID, in, display, pin); err != nil {
		if compParentConn != "" {
			a.releaseCompositorSlotByConnectorLocked(compParentConn, in.Connector)
		}
		var limit outputLimitError
		if errors.As(err, &limit) {
			a.failAdmissionLocked(w, string(limit))
			return
		}
		fail(w, 503, "PLAYER_START_FAILED")
		return
	}
	if !pair {
		a.consumeReservationLocked(in.Connector, owner)
	}
	a.updatePowerLocked()
	a.publishLocked()
	a.reconcileCastAsync()
	if pair {
		reply(w, 202, map[string]string{"video_pin": pin})
		return
	}
	reply(w, 202, a.statusForRequestLocked(owner, shared))
}

func (a *Agent) refreshOutputsLocked() {
	displays, ok := a.probeDisplaysUnlocked(a.platformDisplays)
	a.applyDisplaysLocked(displays, ok)
}

func (a *Agent) applyDisplaysLocked(displays []Display, probeOK bool) {
	displays = a.mergeSleepingDisplaysLocked(displays, probeOK)
	if probeOK {
		for conn, session := range a.outputs {
			if session.covered {
				if session.display.Parent != "" {
					actual, ok := a.resolveOutput(displays, session.owner, conn, session.display.EDIDHash)
					session.covered = ok && sameOutputGeometry(actual, session.display)
					if session.covered && session.parent.Connector != "" {
						parent, _, located := splitDesktopPlacement(displays, actual)
						session.covered = located && sameOutputGeometry(parent, session.parent)
					}
				} else {
					session.covered = slices.ContainsFunc(displays, func(d Display) bool {
						return d.Connector == conn && sameDisplayIdentity(d, session.display)
					})
				}
			}
		}
	}
	if a.platformDisplays != nil {
		if a.platformPlayer != "" && len(a.platformPlaybackBlockers(displays)) != 0 {
			a.checkOutputsLocked(nil)
		} else {
			a.checkOutputsLocked(displays)
		}
		a.updateDisplaysLocked(displays)
		return
	}
	if a.manageStandbyOutputs {
		if a.noteHotplugLocked(displays) && a.power.state == "on" {
			a.power.idleFrom = time.Now()
		}
		a.numberDisplaysLocked(displays)
	}
	if a.manageStandbyOutputs && (a.proc == nil || a.supportsOutputSessions()) {
		var changed bool
		displays, changed = a.enableStandbyOutputs(displays)
		if changed {
			a.power.idleFrom = time.Now()
		}
	}
	a.checkOutputsLocked(displays)
	a.updateDisplaysLocked(displays)
}
