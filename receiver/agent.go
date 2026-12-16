package main

import (
	"bufio"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"io"
	"log"
	"maps"
	"math"
	"math/big"
	"net"
	"net/http"
	"os"
	"os/exec"
	"os/signal"
	"path/filepath"
	"regexp"
	"runtime"
	"slices"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"

	"wyse-receiver/internal/controlcore"
)

type Mode struct {
	Width  int     `json:"width"`
	Height int     `json:"height"`
	Rate   float64 `json:"rate"`
}
type Profile struct {
	PerformanceOverlay bool   `json:"performance_overlay,omitempty"`
	Width              int    `json:"width"`
	Height             int    `json:"height"`
	FPS                int    `json:"fps"`
	Bitrate            int    `json:"bitrate_kbps"`
	QualityMode        string `json:"quality_mode,omitempty"`
}
type Display struct {
	Rotation     int    `json:"rotation,omitempty"`
	RegionID     string `json:"region_id,omitempty"`
	Connector    string `json:"connector"`
	WidthMM      int    `json:"width_mm"`
	HeightMM     int    `json:"height_mm"`
	Current      Mode   `json:"current"`
	Modes        []Mode `json:"modes"`
	Preferred    *Mode  `json:"preferred,omitempty"`
	Native       *Mode  `json:"native,omitempty"`
	Active       bool   `json:"active"`
	Primary      bool   `json:"primary"`
	X            int    `json:"x"`
	Y            int    `json:"y"`
	EDIDHash     string `json:"edid_sha256,omitempty"`
	Number       int    `json:"number,omitempty"`
	LinkBad      bool   `json:"link_bad,omitempty"`
	SharedEDID   bool   `json:"shared_edid,omitempty"`
	Sleeping     bool   `json:"sleeping,omitempty"`
	Parent       string `json:"parent,omitempty"`
	DecoderSlots int    `json:"decoder_slots,omitempty"`
}
type Status struct {
	Config                  *receiverConfig   `json:"config,omitempty"`
	Published               []Display         `json:"published,omitempty"`
	SplitPlayback           bool              `json:"split_playback,omitempty"`
	SplitDisplays           []Display         `json:"split_displays,omitempty"`
	SplitMaxWidth           int               `json:"split_max_width,omitempty"`
	SplitMaxHeight          int               `json:"split_max_height,omitempty"`
	SplitBudgetKbps         int               `json:"split_budget_kbps,omitempty"`
	DeviceID                string            `json:"device_id"`
	Generation              uint64            `json:"display_generation"`
	State                   string            `json:"state"`
	Display                 Display           `json:"display"`
	Displays                []Display         `json:"displays"`
	Profile                 *Profile          `json:"stream_profile,omitempty"`
	LastError               string            `json:"last_error,omitempty"`
	Host                    string            `json:"host,omitempty"`
	Paired                  bool              `json:"paired"`
	RequestID               string            `json:"request_id,omitempty"`
	Layout                  string            `json:"layout,omitempty"`
	PowerState              string            `json:"power_state,omitempty"`
	IdleSeconds             *int              `json:"idle_seconds,omitempty"`
	SleepAt                 int64             `json:"sleep_at,omitempty"`
	Outputs                 []outputStatus    `json:"outputs,omitempty"`
	HostDisplay             string            `json:"host_display,omitempty"`
	Usage                   string            `json:"usage,omitempty"`
	PerOutputMaxBitrateKbps int               `json:"per_output_max_bitrate_kbps,omitempty"`
	PlaybackSupported       *bool             `json:"playback_supported,omitempty"`
	PlaybackBlockers        []string          `json:"playback_blockers,omitempty"`
	ExternalCast            *CastStatus       `json:"external_cast,omitempty"`
	Cast                    *CastCapabilities `json:"cast,omitempty"`
}
type Saved struct {
	PrivateLayouts map[string]string `json:"private_layouts,omitempty"`
	Config         receiverConfig    `json:"config,omitempty"`
	Recovery       *rotationRecovery `json:"rotation_recovery,omitempty"`
	DeviceID       string            `json:"device_id"`
	TokenHash      string            `json:"token_hash,omitempty"`
	Paired         map[string]bool   `json:"paired_hosts,omitempty"`
	Host           string            `json:"host,omitempty"`
	Paused         bool              `json:"paused"`
	LastGood       *Profile          `json:"last_good,omitempty"`
	IdleSeconds    *int              `json:"idle_seconds,omitempty"`
	OutputNumbers  map[string]int    `json:"output_numbers,omitempty"`
	SharedEDIDs    map[string]bool   `json:"shared_edids,omitempty"`
}
type Apply struct {
	RequestID  string  `json:"request_id"`
	Generation uint64  `json:"display_generation"`
	Profile    Profile `json:"stream_profile"`
	Layout     string  `json:"layout"`
	VideoPort  int     `json:"video_port,omitempty"`
}

const managedVideoPort = 48989

func videoAddress(host string, port int) (string, bool) {
	switch port {
	case 0:
		return host, true
	case managedVideoPort:
		return net.JoinHostPort(host, strconv.Itoa(port)), true
	default:
		return "", false
	}
}

type Agent struct {
	androidStarted                 chan struct{}
	configChanged                  chan struct{}
	claims                         map[string]regionClaim
	layoutChanges                  map[string]*layoutChange
	layoutSequence                 uint64
	trial                          *rotationTrial
	restoringDirections            bool
	rotateScreen                   func(Display, int) error
	configSequence                 uint64
	configRuntime                  string
	configLast                     string
	splitOwner                     string
	splitPlan                      *splitPlan
	desktopSplitPlayer             string
	desktopFirstFramePlayer        string
	desktopCompositorPlayer        string
	compositorBin                  string
	compositorStarter              func(bin, sockPath string, physX, physY, physW, physH, shaderRot int, noVsync bool, logFn func(string)) (compositorProcess, error)
	compositors                    map[string]*outputCompositor
	compositorPendingRestore       map[string]int
	compositorRestoreDone          map[string]chan struct{}
	compositorDisabled             map[string]bool
	compositorOverlayMu            sync.Mutex // leaf mutex: safe to acquire with or without a.mu held
	compositorLogicalOverlay       map[string]int
	platformRegionPlacement        bool
	mu                             sync.Mutex
	displayIOMu                    sync.Mutex // strictly outer to mu: held only during xrandr/xset/sleep, never acquired while mu is held
	displayCommitSeq               uint64     // incremented under mu on every topology commit to prevent stale probes from overwriting newer commits
	saved                          Saved
	status                         Status
	stateDir, dataDir, fingerprint string
	pairing                        controlcore.Pairing
	lease                          controlcore.Lease
	leases                         map[string]*controlcore.Lease
	controlOnly                    bool
	platformDisplays               func() []Display
	platformPlaybackBlocker        string
	androidPlayback                *androidPlayback
	platformPlayer                 string
	platformWindowMode             string
	proc                           *exec.Cmd
	cancel                         context.CancelFunc
	done                           chan struct{}
	legacyTimer                    *time.Timer
	legacyOutput                   *outputStatus
	job                            uint64
	previous                       Mode
	ready                          bool
	displayKey                     string
	apply                          *Apply
	lastLocal                      string
	power                          displayPower
	standbyOutputs                 map[string]struct{}
	standbyAttempt                 string
	standbyRetry                   time.Time
	standbyFailures                int
	hotplugKey                     string
	manageStandbyOutputs           bool
	outputs                        map[string]*outputSession
	rateHints                      map[string]rateHint
	hostSleepUntil                 time.Time
	hostSleeps                     map[string]time.Time
	sleepingOutputs                map[string]*sleepingOutput
	sleepSeq                       uint64
	logMu                          sync.Mutex
	updating                       bool
	resumeReserve                  updateResumeReservation
	updateStagingOverride          string
	updateStatusOverride           string
	updatePubKeyOverride           string
	updateHTTPClient               *http.Client
	updateApplyRunner              func() error
	receiverRelease                *receiverRelease
	receiverDownload               receiverDownload
	touchGrant                     *touchGrant
	splitTouchGrants               map[string]*touchGrant
	linuxTouch                     *linuxTouchManager
	cast                           *castManager
	externalCast                   *CastStatus
	hwProfile                      *HardwareProfile
	powerKey                       *powerKeyManager
	powerMenu                      *PowerMenuState
}

func (a *Agent) effectiveHardwareProfile() HardwareProfile {
	if a.hwProfile != nil {
		return *a.hwProfile
	}
	return defaultLinuxHardwareProfile()
}

var outputLine = regexp.MustCompile(`^(\S+)\s+connected(?:\s+(primary))?(?:\s+(\d+)x(\d+)([+-]\d+)([+-]\d+))?`)
var compactConnector = regexp.MustCompile(`^([A-Za-z]+)(\d+)$`)
var physicalSize = regexp.MustCompile(`(\d+)mm x (\d+)mm`)
var modeLine = regexp.MustCompile(`^\s+(\d+)x(\d+)\s+(.+)$`)
var rateToken = regexp.MustCompile(`^(\d+\.\d+)([+*]*)$`)
var allowedID = regexp.MustCompile(`^[A-Za-z0-9-]{1,80}$`)

func parseDisplayOutputs(text string) []Display {
	candidates := make([]Display, 0, 2)
	var current *Display
	for _, line := range strings.Split(text, "\n") {
		if len(line) > 0 && line[0] != ' ' && line[0] != '\t' {
			current = nil
			if m := outputLine.FindStringSubmatch(line); m != nil {
				d := Display{Connector: m[1], Primary: m[2] == "primary", Active: m[3] != ""}
				if d.Active {
					fields := strings.Fields(strings.TrimPrefix(line, m[0]))
					if len(fields) > 0 {
						d.Rotation = map[string]int{"right": 90, "inverted": 180, "left": 270}[fields[0]]
					}
					d.Current.Width, _ = strconv.Atoi(m[3])
					d.Current.Height, _ = strconv.Atoi(m[4])
					d.X, _ = strconv.Atoi(m[5])
					d.Y, _ = strconv.Atoi(m[6])
				}
				if size := physicalSize.FindStringSubmatch(line); size != nil {
					d.WidthMM, _ = strconv.Atoi(size[1])
					d.HeightMM, _ = strconv.Atoi(size[2])
				}
				candidates = append(candidates, d)
				current = &candidates[len(candidates)-1]
			}
			continue
		}
		if current == nil {
			continue
		}
		if strings.TrimSpace(line) == "link-status: Bad" {
			current.LinkBad = true
		}
		if m := modeLine.FindStringSubmatch(line); m != nil {
			w, _ := strconv.Atoi(m[1])
			h, _ := strconv.Atoi(m[2])
			for _, field := range strings.Fields(m[3]) {
				if r := rateToken.FindStringSubmatch(field); r != nil {
					rate, _ := strconv.ParseFloat(r[1], 64)
					mode := Mode{w, h, rate}
					if current.Rotation%180 != 0 {
						mode.Width, mode.Height = h, w
					}
					current.Modes = append(current.Modes, mode)
					if current.Active && strings.Contains(r[2], "*") {
						current.Current = mode
					}
					if current.Preferred == nil && strings.Contains(r[2], "+") {
						current.Preferred = &mode
					}
				}
			}
		}
	}
	return candidates
}

func selectSoloDisplay(outputs []Display) Display {
	var selected Display
	for _, output := range outputs {
		if !output.Active {
			continue
		}
		if selected.Active {
			return Display{}
		}
		selected = output
	}
	if len(outputs) == 1 {
		return outputs[0]
	}
	return selected
}

func displaySnapshot() []Display {
	displays, _ := displaySnapshotChecked()
	return displays
}

func displaySnapshotChecked() ([]Display, bool) {
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, "xrandr", "--query", "--prop")
	cmd.Env = append(os.Environ(), "LC_ALL=C")
	out, err := cmd.Output()
	if err != nil {
		return []Display{}, false
	}
	displays := parseDisplayOutputs(string(out))
	for index := range displays {
		display := &displays[index]
		// The Intel DDX often reports 0 mm through RandR even when DRM has EDID.
		name := compactConnector.ReplaceAllString(display.Connector, "$1-$2")
		if strings.HasPrefix(name, "HDMI-") && !strings.HasPrefix(name, "HDMI-A-") {
			name = strings.Replace(name, "HDMI-", "HDMI-A-", 1)
		}
		paths, _ := filepath.Glob(filepath.Join("/sys/class/drm", "card*-"+name, "edid"))
		if len(paths) != 1 {
			continue
		}
		raw, err := os.ReadFile(paths[0])
		if err != nil || !validEDID(raw) {
			continue
		}
		hash := sha256.Sum256(raw)
		display.EDIDHash = hex.EncodeToString(hash[:])
		if display.WidthMM == 0 || display.HeightMM == 0 {
			display.WidthMM, display.HeightMM = edidDimensions(raw)
		}
		display.Native = edidNativeMode(raw)
		if display.Rotation%180 != 0 {
			display.WidthMM, display.HeightMM = display.HeightMM, display.WidthMM
			if display.Native != nil {
				display.Native.Width, display.Native.Height = display.Native.Height, display.Native.Width
			}
		}
	}
	return displays, true
}

func validEDID(raw []byte) bool {
	if len(raw) < 128 || hex.EncodeToString(raw[:8]) != "00ffffffffffff00" {
		return false
	}
	var checksum byte
	for _, v := range raw[:128] {
		checksum += v
	}
	return checksum == 0
}

func edidNativeMode(raw []byte) *Mode {
	if !validEDID(raw) {
		return nil
	}
	clock := (int(raw[54]) + int(raw[55])<<8) * 10000
	w, h := int(raw[56])+(int(raw[58]&0xf0)<<4), int(raw[59])+(int(raw[61]&0xf0)<<4)
	blankW, blankH := int(raw[57])+(int(raw[58]&0x0f)<<8), int(raw[60])+(int(raw[61]&0x0f)<<8)
	if clock == 0 || w == 0 || h == 0 || raw[71]&0x80 != 0 {
		return nil
	}
	rate := float64(clock) / float64((w+blankW)*(h+blankH))
	return &Mode{w, h, math.Round(rate*100) / 100}
}

func edidDimensions(raw []byte) (int, int) {
	if !validEDID(raw) {
		return 0, 0
	}
	for offset := 54; offset+18 <= 126; offset += 18 {
		d := raw[offset : offset+18]
		if d[0] == 0 && d[1] == 0 {
			continue
		}
		w, h := int(d[12])+(int(d[14]&0xf0)<<4), int(d[13])+(int(d[14]&0x0f)<<8)
		if w >= 50 && h >= 50 {
			return w, h
		}
	}
	return int(raw[21]) * 10, int(raw[22]) * 10
}

func displayIdentity(displays []Display) string {
	identity := slices.Clone(displays)
	for index := range identity {
		identity[index].Current = Mode{}
		identity[index].X = 0
		identity[index].Y = 0
		if len(identity) == 1 {
			identity[index].Active = false
		}
	}
	slices.SortFunc(identity, func(a, b Display) int { return strings.Compare(a.Connector, b.Connector) })
	data, _ := json.Marshal(identity)
	return string(data)
}
func (d Display) match(p Profile) (Mode, bool) {
	best := Mode{}
	distance := 1.0
	for _, m := range d.Modes {
		if m.Width == p.Width && m.Height == p.Height && math.Abs(m.Rate-float64(p.FPS)) < distance {
			best = m
			distance = math.Abs(m.Rate - float64(p.FPS))
		}
	}
	return best, distance <= 0.2
}
func (p Profile) valid() bool {
	return ((p.Width == 1920 && p.Height == 1080) || (p.Width == 2560 && p.Height == 1440) || (p.Width == 3840 && p.Height == 2160)) &&
		(p.FPS == 60 || p.FPS == 75) && p.Bitrate >= 8000 && p.Bitrate <= 80000
}
func digest(v string) string { h := sha256.Sum256([]byte(v)); return hex.EncodeToString(h[:]) }
func atomicWrite(name string, data []byte) error {
	tmp, err := os.CreateTemp(filepath.Dir(name), ".pending-")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	if _, err = tmp.Write(data); err == nil {
		err = tmp.Sync()
	}
	if closeErr := tmp.Close(); err == nil {
		err = closeErr
	}
	if err != nil {
		return err
	}
	return os.Rename(tmp.Name(), name)
}
func (a *Agent) persistLocked() error {
	b, e := json.Marshal(a.saved)
	if e != nil {
		return e
	}
	return atomicWrite(filepath.Join(a.stateDir, "agent.json"), b)
}
func (a *Agent) snapshotLocked() Status {
	s := a.status
	s.DeviceID = a.saved.DeviceID
	s.Paired = a.pairedLocked()
	s.Host = a.hostAddressLocked()
	s.PowerState = a.power.state
	if a.hostDisplayOff(time.Now()) {
		s.HostDisplay = "off"
	}
	s.Outputs = a.outputSnapshotLocked()
	if a.controlOnly {
		s.PlaybackBlockers = a.platformPlaybackBlockers(s.Displays)
		playback := len(s.PlaybackBlockers) == 0
		s.PlaybackSupported = &playback
	}
	if s.Layout == "outputs" {
		for _, state := range []string{"streaming", "rendering_unverified", "starting", "video_pairing"} {
			if slices.ContainsFunc(s.Outputs, func(output outputStatus) bool { return output.State == state }) {
				s.State = state
				break
			}
		}
	}
	if a.power.state != "" {
		seconds := a.idleSeconds()
		s.IdleSeconds = &seconds
	}
	if !a.power.sleepAt.IsZero() {
		s.SleepAt = a.power.sleepAt.Unix()
	}
	if a.externalCast != nil {
		copyCast := *a.externalCast
		s.ExternalCast = &copyCast
	}
	if a.cast != nil {
		s.Cast = a.cast.capabilitiesLocked(s.Displays, a.busyStreamConnectorsLocked(), a.proc != nil, a.externalCast)
	}
	return s
}

func (a *Agent) busyStreamConnectorsLocked() map[string]bool {
	busy := make(map[string]bool)
	for _, layout := range a.saved.Config.Layouts {
		if len(layout.displays(a.status.Displays)) != 0 {
			busy[layout.Plan.Connector] = true
		}
	}
	if a.trial != nil {
		busy[a.trial.Original.Connector] = true
	}
	if a.splitPlan != nil {
		busy[a.splitPlan.Connector] = true
	}
	for connector, session := range a.outputs {
		if session != nil && (session.cancel != nil || session.covered) {
			busy[connector] = true
		}
	}
	for connector := range a.sleepingOutputs {
		busy[connector] = true
	}
	return busy
}

func (a *Agent) isConnectorBusyByCastLocked(connector string) bool {
	return a.externalCast != nil && a.externalCast.Connector == connector
}

func (a *Agent) tryBeginExternalCast(cast *CastStatus) bool {
	a.mu.Lock()
	defer a.mu.Unlock()
	if cast == nil || a.proc != nil || a.updating {
		return false
	}
	if a.externalCast != nil && (a.externalCast.Protocol != cast.Protocol || a.externalCast.Connector != cast.Connector) {
		return false
	}
	busy := a.busyStreamConnectorsLocked()
	if busy[cast.Connector] {
		return false
	}
	found := false
	for _, d := range a.status.Displays {
		if d.Connector == cast.Connector && d.Active && !d.LinkBad {
			found = true
			break
		}
	}
	if !found {
		return false
	}
	copyCast := *cast
	a.externalCast = &copyCast
	a.hostSleepUntil = time.Time{}
	_ = a.wakeDisplayLocked()
	a.updatePowerLocked()
	a.publishLocked()
	return true
}

func (a *Agent) setExternalCast(cast *CastStatus) {
	a.mu.Lock()
	if cast == nil {
		a.externalCast = nil
	} else {
		copyCast := *cast
		a.externalCast = &copyCast
		a.hostSleepUntil = time.Time{}
		_ = a.wakeDisplayLocked()
	}
	a.updatePowerLocked()
	a.publishLocked()
	a.mu.Unlock()
}

func (a *Agent) clearExternalCast(protocol string) {
	a.mu.Lock()
	if a.externalCast == nil || (protocol != "" && a.externalCast.Protocol != protocol) {
		a.mu.Unlock()
		return
	}
	a.externalCast = nil
	a.updatePowerLocked()
	a.publishLocked()
	a.mu.Unlock()
	a.reconcileCastAsync()
}

func (a *Agent) castSnapshot() ([]Display, map[string]bool, bool, *CastStatus) {
	a.mu.Lock()
	defer a.mu.Unlock()
	displays := slices.Clone(a.status.Displays)
	busy := a.busyStreamConnectorsLocked()
	legacy := a.proc != nil
	var active *CastStatus
	if a.externalCast != nil {
		copyCast := *a.externalCast
		active = &copyCast
	}
	return displays, busy, legacy, active
}

func (a *Agent) reconcileCastAsync() {
	if a.cast != nil {
		a.cast.requestReconcile()
	}
}

func (a *Agent) idleSeconds() int {
	if a.saved.IdleSeconds != nil && supportedIdle(*a.saved.IdleSeconds) {
		return *a.saved.IdleSeconds
	}
	return defaultIdleSeconds
}

func (a *Agent) updatePowerLocked() {
	now := time.Now()
	if a.hostDisplayOff(now) && a.power.run != nil && a.power.state != "unsupported" {
		if a.powerMenu != nil {
			// A receiver-side menu may light the screen while its host's video remains covered.
			_ = a.power.wake(now)
		} else {
			_ = a.power.sleep()
		}
		return
	}
	idle := a.pairedLocked() && a.proc == nil && !a.hasOutputPlayersLocked() && len(a.sleepingConnectorsLocked()) == 0 &&
		a.externalCast == nil && !a.hasAnyActiveHostSleepLocked(now) && (a.status.State == "paused" || a.status.State == "waiting_host")
	a.power.update(now, idle, a.idleSeconds())
}

func (a *Agent) hostDisplayOff(now time.Time) bool {
	return a.hasAnyActiveHostSleepLocked(now) && a.allLeasesSleepingLocked(now)
}

func (a *Agent) appendPlayerLog(line string) {
	if a.dataDir == "" {
		return
	}
	a.logMu.Lock()
	defer a.logMu.Unlock()
	if err := os.MkdirAll(a.dataDir, 0700); err != nil {
		return
	}
	logPath := filepath.Join(a.dataDir, "player.log")
	if info, err := os.Stat(logPath); err == nil && info.Size() > 512*1024 {
		_ = os.Rename(logPath, logPath+".prev")
	}
	f, err := os.OpenFile(logPath, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0600)
	if err != nil {
		return
	}
	_, _ = fmt.Fprintf(f, "%s %s\n", time.Now().Format(time.RFC3339), line)
	_ = f.Close()
}

func (a *Agent) wakeDisplayLocked() error {
	wasAsleep := a.power.state == "standby"
	if err := a.power.wake(time.Now()); err != nil {
		log.Printf("display wake: %v", err)
		return err
	}
	if wasAsleep {
		if a.manageStandbyOutputs {
			time.Sleep(250 * time.Millisecond)
		}
		a.refreshOutputsLocked()
	}
	return nil
}

type localPlayerInfo struct {
	Connector string `json:"connector"`
	Parent    string `json:"parent,omitempty"`
	Placement string `json:"placement,omitempty"`
	PID       int    `json:"pid"`
	X         int    `json:"x"`
	Y         int    `json:"y"`
	Width     int    `json:"width"`
	Height    int    `json:"height"`
	State     string `json:"state"`
}

func (a *Agent) publishLocked() {
	a.notifyConfigLocked()
	snapshot := a.snapshotLocked()
	if a.lease.Owner != "" {
		snapshot.Usage = "busy"
	} else if len(a.leases) > 1 {
		snapshot.Usage = "shared"
	} else if len(a.leases) == 1 {
		snapshot.Usage = "busy"
	}
	playerPID := 0
	var activePlayers []localPlayerInfo
	for _, output := range a.outputs {
		if output.cancel != nil && output.playerPID != 0 {
			if playerPID == 0 {
				playerPID = output.playerPID
			}
			placement := output.display
			if placement.Parent != "" {
				placement.X += output.parent.X
				placement.Y += output.parent.Y
			}
			activePlayers = append(activePlayers, localPlayerInfo{
				Connector: output.Connector,
				Parent:    placement.Parent,
				Placement: output.placementID,
				PID:       output.playerPID,
				X:         placement.X,
				Y:         placement.Y,
				Width:     output.display.Current.Width,
				Height:    output.display.Current.Height,
				State:     output.State,
			})
		}
	}
	splitParent := ""
	var splitParents []string
	for _, layout := range a.saved.Config.Layouts {
		if a.parentPlayingLocked(layout.Plan.Connector) {
			splitParents = append(splitParents, layout.Plan.Connector)
		}
	}
	if a.splitPlan != nil && a.androidPlayback == nil && len(a.logicalSplitDisplays(a.status.Displays)) > 0 {
		splitParent = a.splitPlan.Connector
		splitParents = append(splitParents, splitParent)
	}
	if len(splitParents) > 0 {
		splitParent = splitParents[0]
	}
	slices.SortFunc(activePlayers, func(l, r localPlayerInfo) int { return strings.Compare(l.Connector, r.Connector) })
	platformName := runtime.GOOS
	if !a.controlOnly {
		platformName = "linux"
	}
	model := ""
	if a.hwProfile != nil {
		model = a.hwProfile.Model
	}
	local := struct {
		Status
		PIN                string            `json:"pin,omitempty"`
		Fingerprint        string            `json:"fingerprint"`
		Pairing            bool              `json:"pairing"`
		CurrentVersion     string            `json:"current_version,omitempty"`
		Platform           string            `json:"platform,omitempty"`
		Model              string            `json:"model,omitempty"`
		StagedUpdate       *StagedUpdateInfo `json:"staged_update,omitempty"`
		Updating           bool              `json:"updating,omitempty"`
		Release            *receiverRelease  `json:"receiver_release,omitempty"`
		Download           receiverDownload  `json:"receiver_download"`
		Touch              *touchTarget      `json:"touch_target,omitempty"`
		SplitTouch         []touchTarget     `json:"split_touch_targets,omitempty"`
		PlayerPID          int               `json:"player_pid,omitempty"`
		ActivePlayers      []localPlayerInfo `json:"active_players,omitempty"`
		SplitParent        string            `json:"split_parent,omitempty"`
		SplitParents       []string          `json:"split_parents,omitempty"`
		ReceiverName       string            `json:"receiver_name,omitempty"`
		Rotating           bool              `json:"rotating,omitempty"`
		SleepingConnectors []string          `json:"sleeping_connectors,omitempty"`
		PowerMenu          *PowerMenuState   `json:"power_menu,omitempty"`
	}{
		Status:             snapshot,
		Fingerprint:        a.fingerprint,
		Pairing:            true,
		CurrentVersion:     agentVersion,
		Platform:           platformName,
		Model:              model,
		StagedUpdate:       a.readStagedUpdate(),
		Updating:           a.updating,
		Release:            a.receiverRelease,
		Download:           a.receiverDownload,
		Touch:              a.localTouchLocked(time.Now()),
		SplitTouch:         a.localSplitTouchLocked(time.Now()),
		PlayerPID:          playerPID,
		ActivePlayers:      activePlayers,
		SplitParent:        splitParent,
		SplitParents:       splitParents,
		ReceiverName:       a.saved.Config.Name,
		Rotating:           a.trial != nil,
		SleepingConnectors: a.sleepingConnectorsLocked(),
		PowerMenu:          a.powerMenu,
	}
	local.PIN = a.pairing.Code(time.Now())
	b, _ := json.Marshal(local)
	if string(b) == a.lastLocal {
		return
	}
	if err := atomicWrite(filepath.Join(a.stateDir, "local.json"), b); err != nil {
		log.Printf("local status: %v", err)
	} else {
		a.lastLocal = string(b)
	}
}
func (a *Agent) rotatePINLocked() { a.pairing.Rotate(time.Now()) }

func ensureTLS(dir string) (tls.Certificate, string, error) {
	certPath, keyPath := filepath.Join(dir, "tls.crt"), filepath.Join(dir, "tls.key")
	if _, err := os.Stat(certPath); errors.Is(err, os.ErrNotExist) {
		key, e := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
		if e != nil {
			return tls.Certificate{}, "", e
		}
		serial, e := rand.Int(rand.Reader, new(big.Int).Lsh(big.NewInt(1), 128))
		if e != nil {
			return tls.Certificate{}, "", e
		}
		now := time.Now()
		template := x509.Certificate{SerialNumber: serial, Subject: pkix.Name{CommonName: "ScreenBridge Receiver"}, NotBefore: now.Add(-time.Hour), NotAfter: now.AddDate(15, 0, 0), KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth}}
		der, e := x509.CreateCertificate(rand.Reader, &template, &template, &key.PublicKey, key)
		if e != nil {
			return tls.Certificate{}, "", e
		}
		priv, e := x509.MarshalPKCS8PrivateKey(key)
		if e != nil {
			return tls.Certificate{}, "", e
		}
		if e = atomicWrite(keyPath, pem.EncodeToMemory(&pem.Block{Type: "PRIVATE KEY", Bytes: priv})); e != nil {
			return tls.Certificate{}, "", e
		}
		if e = atomicWrite(certPath, pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der})); e != nil {
			return tls.Certificate{}, "", e
		}
	}
	pair, e := tls.LoadX509KeyPair(certPath, keyPath)
	if e != nil {
		return pair, "", e
	}
	leaf, e := x509.ParseCertificate(pair.Certificate[0])
	if e != nil {
		return pair, "", e
	}
	hash := sha256.Sum256(leaf.RawSubjectPublicKeyInfo)
	return pair, hex.EncodeToString(hash[:]), nil
}

func localMode(d Display, m Mode) error {
	if d.Connector == "" || m.Width == 0 {
		return errors.New("output unavailable")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 6*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, "xrandr", "--output", d.Connector, "--mode", fmt.Sprintf("%dx%d", m.Width, m.Height), "--rate", fmt.Sprintf("%.2f", m.Rate))
	if err := cmd.Run(); err != nil {
		return err
	}
	index := slices.IndexFunc(displaySnapshot(), func(output Display) bool {
		return output.Connector == d.Connector && output.Current.Width == m.Width && output.Current.Height == m.Height && math.Abs(output.Current.Rate-m.Rate) <= 0.2
	})
	if index < 0 {
		return errors.New("output read-back mismatch")
	}
	return nil
}

func (a *Agent) stopLocked(next string) {
	if a.proc != nil || a.status.State != next {
		a.power.idleFrom = time.Time{}
		a.power.sleepAt = time.Time{}
	}
	a.job++
	a.legacyOutput = nil
	if a.legacyTimer != nil {
		a.legacyTimer.Stop()
		a.legacyTimer = nil
	}
	if a.cancel != nil {
		a.cancel()
	}
	if a.done != nil {
		<-a.done
	}
	a.proc = nil
	a.cancel = nil
	a.done = nil
	a.ready = false
	a.apply = nil
	a.status.State = next
	a.status.Profile = nil
	a.status.RequestID = ""
	a.status.Layout = ""
	a.status.LastError = ""
	a.reconcileCastAsync()
}
func (a *Agent) failLocked(code string) {
	a.stopLocked("waiting_host")
	a.status.LastError = code
	a.publishLocked()
}
func (a *Agent) startLocked(args []string, pair bool) error {
	player := filepath.Join(a.dataDir, "moonlight-6.2.0", "AppRun")
	pinned := !pair && a.supportsOutputSessions()
	if pinned {
		player = a.outputPlayer()
	}
	if _, err := os.Stat(player); err != nil {
		return err
	}
	ctx, cancel := context.WithCancel(context.Background())
	cmd := exec.CommandContext(ctx, player, args...)
	configureChildProcess(cmd)
	cmd.WaitDelay = 3 * time.Second
	cmd.Dir = filepath.Dir(player)
	cmd.Env = append(os.Environ(), "SDL_AUDIODRIVER=dummy")
	cmd.Env = append(cmd.Env, a.effectiveHardwareProfile().EnvVars()...)
	if owner := a.lease.Owner; owner != "" && owner != a.saved.TokenHash {
		config := filepath.Join(a.videoRootLocked(owner), "legacy")
		if err := os.MkdirAll(config, 0700); err != nil {
			cancel()
			return err
		}
		cmd.Env = append(cmd.Env, "XDG_CONFIG_HOME="+config)
	}
	var receipt firstFrameReceipt
	var monitor rateMonitor
	var evidence playerEvidence
	if !pair && a.status.Profile != nil {
		profile := a.status.Profile
		var statsEnv string
		monitor, statsEnv = newRateMonitor(profile.FPS)
		cmd.Env = append(cmd.Env, statsEnv)
		evidence = playerEvidence{width: profile.Width, height: profile.Height, positioned: !pinned, softwareOK: !a.effectiveHardwareProfile().HardwareDecode}
	}
	if pinned {
		d := a.status.Display
		if profile := a.status.Profile; profile != nil {
			receipt = newFirstFrameReceipt(profile.Width, profile.Height)
			cmd.Env = append(cmd.Env, receipt.environment)
		}
		cmd.Env = append(cmd.Env, "SDL_VIDEODRIVER=x11", "WYSE_CONTROLLER=1",
			fmt.Sprintf("WYSE_OUTPUT_RECT=%d,%d,%d,%d", d.X, d.Y, d.Current.Width, d.Current.Height))
	}
	if saved, err := os.ReadFile(filepath.Join(a.stateDir, "language")); err == nil {
		switch strings.TrimSpace(string(saved)) {
		case "en":
			cmd.Env = append(cmd.Env, "LC_ALL=C.UTF-8", "LANGUAGE=en")
		case "zh-CN":
			cmd.Env = append(cmd.Env, "LC_ALL=zh_CN.UTF-8", "LANGUAGE=zh_CN")
		}
	}
	reader, writer, err := os.Pipe()
	if err != nil {
		cancel()
		return err
	}
	cmd.Stdout = writer
	cmd.Stderr = writer
	if err := cmd.Start(); err != nil {
		cancel()
		reader.Close()
		writer.Close()
		return err
	}
	writer.Close()
	a.proc = cmd
	a.cancel = cancel
	done := make(chan struct{})
	a.done = done
	a.job++
	id := a.job
	if !pair && a.status.Profile != nil {
		a.legacyOutput = &outputStatus{Connector: a.status.Display.Connector, Profile: a.status.Profile}
	}
	go func() {
		scanner := bufio.NewScanner(reader)
		scanner.Buffer(make([]byte, 4096), 256*1024)
		presented, ready := false, false
		for scanner.Scan() {
			line := scanner.Text()
			if strings.HasPrefix(line, videoStatsPrefix) {
				if stats, _, _ := monitor.sample(line, time.Now()); stats != nil {
					a.mu.Lock()
					if a.job == id && a.legacyOutput != nil {
						a.legacyOutput.Stats = stats
					}
					a.mu.Unlock()
				}
				continue
			}
			if receipt.matches(line) {
				presented = true
				line = "ScreenBridge first video frame submitted to the display window"
			}
			a.appendPlayerLog("[legacy] " + line)
			if !pair && !ready {
				ready = evidence.observe(line)
			}
			a.mu.Lock()
			if a.job != id {
				a.mu.Unlock()
				continue
			}
			if ready && a.status.State == "starting" && a.legacyOutput != nil {
				a.legacyOutput.Codec, a.legacyOutput.Decoder = evidence.codec, evidence.decoder
				if evidence.codec == "" && linuxVideoCodec(a.effectiveHardwareProfile()) == "H.264" {
					a.legacyOutput.Codec = "H.264"
				}
				a.legacyOutput.ConnectMs = max(int64(1), time.Since(monitor.started).Milliseconds())
				a.ready = true
				a.status.State = "rendering_unverified"
				if a.legacyTimer != nil {
					a.legacyTimer.Stop()
					a.legacyTimer = nil
				}
				if presented {
					a.status.State = "streaming"
				}
				a.publishLocked()
			} else if !pair && presented && a.status.State == "rendering_unverified" && a.status.LastError == "" {
				a.status.State = "streaming"
				a.publishLocked()
			}
			if !pair && a.status.State == "starting" && (strings.Contains(line, "Please open Moonlight to pair") || strings.Contains(line, "未配对")) {
				a.status.LastError = "VIDEO_PAIR_REQUIRED"
				a.publishLocked()
			}
			// Global render stats appear at decoder teardown and cannot prove live presentation.
			a.mu.Unlock()
		}
		reader.Close()
	}()
	go func() {
		err := cmd.Wait()
		close(done)
		a.mu.Lock()
		defer a.mu.Unlock()
		if id != a.job {
			return
		}
		if a.legacyTimer != nil {
			a.legacyTimer.Stop()
			a.legacyTimer = nil
		}
		a.proc = nil
		a.cancel = nil
		a.done = nil
		a.ready = false
		a.apply = nil
		a.legacyOutput = nil
		a.status.Profile = nil
		a.status.Layout = ""
		a.status.State = "waiting_host"
		a.power.idleFrom = time.Time{}
		a.updatePowerLocked()
		if err != nil && a.status.LastError == "" {
			a.status.LastError = "PLAYER_EXIT"
		}
		a.publishLocked()
	}()
	if !pair {
		if a.legacyTimer != nil {
			a.legacyTimer.Stop()
		}
		a.legacyTimer = time.AfterFunc(15*time.Second, func() {
			a.mu.Lock()
			defer a.mu.Unlock()
			if id == a.job && !a.ready {
				previous := a.previous
				d := a.status.Display
				code := a.status.LastError
				if code == "" {
					code = "FIRST_FRAME_TIMEOUT"
				}
				a.failLocked(code)
				if previous.Width != 0 {
					_ = localMode(d, previous)
				}
			}
		})
	}
	return nil
}

func (a *Agent) probeDisplaysUnlocked(platformFn func() []Display) ([]Display, bool) {
	var displays []Display
	ok := true
	if platformFn != nil {
		displays = platformFn()
	} else {
		displays, ok = displaySnapshotChecked()
	}
	if ok && len(displays) > 0 {
		displays = a.applyCompositorLogicalOverlay(displays)
	}
	return displays, ok
}

// wakeAndRefreshReleasingMuLocked runs slow DPMS wake / 250ms settle / xrandr probing WITHOUT holding a.mu,
// preserving the strict lock hierarchy (displayIOMu is only ever acquired while a.mu is released).
// Also handles fresh display probing when already awake so callers never validate against stale topology.
// Callers MUST re-verify lease, updating, hostDisplayOff, generation, and state invariants after this returns.
func (a *Agent) wakeAndRefreshReleasingMuLocked(needWake bool) error {
	wasAsleep := needWake && a.power.state == "standby"
	run := a.power.run
	manage := a.manageStandbyOutputs
	platformFn := a.platformDisplays
	a.mu.Unlock()

	a.displayIOMu.Lock()
	var wakeErr error
	if wasAsleep && run != nil {
		if _, err := run("dpms", "force", "on"); err != nil {
			wakeErr = err
		} else if manage {
			time.Sleep(250 * time.Millisecond)
		}
	}
	var fresh []Display
	var probeOK bool
	if wakeErr == nil {
		fresh, probeOK = a.probeDisplaysUnlocked(platformFn)
	}

	a.mu.Lock()
	defer a.displayIOMu.Unlock()
	if wakeErr != nil {
		log.Printf("display wake: %v", wakeErr)
		return wakeErr
	}
	if wasAsleep && !a.hostDisplayOff(time.Now()) {
		a.power.state = "on"
		a.power.failures = 0
	}
	if !a.hostDisplayOff(time.Now()) {
		a.power.idleFrom = time.Now()
		a.power.sleepAt = time.Time{}
	}
	a.applyDisplaysLocked(fresh, probeOK)
	return nil
}

func (a *Agent) refresh() {
	// Hold displayIOMu across the probe + commit (strictly outer to a.mu) so two probes never
	// commit out of order, while keeping a.mu unlocked during slow xrandr / xset subprocesses.
	a.displayIOMu.Lock()
	defer a.displayIOMu.Unlock()

	a.mu.Lock()
	inStandby := a.power.state == "standby"
	manage := a.manageStandbyOutputs
	platformFn := a.platformDisplays
	powerRun := a.power.run
	needProbe := !inStandby || manage
	seqBefore := a.displayCommitSeq
	android := a.androidPlayback
	a.mu.Unlock()

	samples := android.readStats()
	var probed []Display
	var probeOK bool
	if needProbe {
		probed, probeOK = a.probeDisplaysUnlocked(platformFn)
	}
	var standbyMonitorOn bool
	if inStandby && powerRun != nil {
		if status, err := powerRun("q"); err == nil && strings.Contains(status, "Monitor is On") {
			standbyMonitorOn = true
		}
	}

	a.mu.Lock()
	defer a.mu.Unlock()
	stale := a.displayCommitSeq != seqBefore
	if !stale {
		if inStandby && standbyMonitorOn && a.power.state == "standby" && !a.hostDisplayOff(time.Now()) {
			a.power.state = "on"
			a.power.idleFrom = time.Now()
		}
		if a.power.state != "standby" {
			if needProbe {
				a.applyDisplaysLocked(probed, probeOK)
			}
		} else if a.manageStandbyOutputs {
			if a.noteHotplugLocked(probed) && !a.hostDisplayOff(time.Now()) {
				// Wake from standby on hotplug while releasing a.mu (keeping displayIOMu held).
				run := a.power.run
				a.mu.Unlock()
				var wakeErr error
				if run != nil {
					_, wakeErr = run("dpms", "force", "on")
				}
				if wakeErr == nil {
					time.Sleep(250 * time.Millisecond)
					probed, probeOK = a.probeDisplaysUnlocked(platformFn)
				}
				a.mu.Lock()
				if wakeErr == nil && !a.hostDisplayOff(time.Now()) {
					a.power.state = "on"
					a.power.failures = 0
					a.power.idleFrom = time.Now()
					a.power.sleepAt = time.Time{}
					a.applyDisplaysLocked(probed, probeOK)
				}
			} else if probeOK {
				probed = a.mergeSleepingDisplaysLocked(probed, true)
				a.checkOutputsLocked(probed)
				a.updateDisplaysLocked(probed)
			}
		}
	}
	a.updatePowerLocked()
	a.expireLeaseLocked(time.Now())
	a.expireClaimsLocked(time.Now())
	a.refreshAndroidPlaybackLocked(time.Now())
	a.applyAndroidStatsLocked(samples)
	if a.pairing.Expired(time.Now()) {
		a.rotatePINLocked()
	}
	a.publishLocked()
	a.reconcileCastAsync()
}

func (a *Agent) updateDisplaysLocked(displays []Display) {
	if a.trial == nil && a.saved.Recovery == nil && a.rotateScreen != nil && !a.restoringDirections {
		for _, display := range displays {
			previous, ok := outputTarget(a.status.Displays, display.Connector, display.EDIDHash)
			if !ok || !display.Active || previous.Rotation == display.Rotation {
				continue
			}
			old := a.saved.Config
			oldPrivate := maps.Clone(a.saved.PrivateLayouts)
			a.recordRotationLocked(previous, display.Rotation)
			if err := a.persistLocked(); err != nil {
				a.saved.Config = old
				a.saved.PrivateLayouts = oldPrivate
			}
		}
	}
	a.displayCommitSeq++
	if a.manageStandbyOutputs {
		a.numberDisplaysLocked(displays)
	}
	topology := slices.Clone(displays)
	for index := range topology {
		_, waiting := a.standbyOutputs[topology[index].Connector]
		if waiting || len(topology) > 1 && !topology[index].Active {
			output := topology[index]
			topology[index] = Display{Connector: output.Connector, EDIDHash: output.EDIDHash}
		}
	}
	key := displayIdentity(topology)
	target := selectSoloDisplay(topology)
	if a.displayKey != key {
		a.displayKey = key
		a.status.Generation++
		if a.proc != nil && !a.saved.Paused && displayIdentity([]Display{a.status.Display}) != displayIdentity([]Display{target}) {
			a.stopLocked("waiting_host")
			a.status.LastError = "DISPLAY_CHANGED"
		}
	}
	a.status.Display = target
	a.status.Displays = displays
}
func reply(w http.ResponseWriter, status int, value any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(value)
}
func fail(w http.ResponseWriter, status int, code string) {
	reply(w, status, map[string]string{"error": code})
}
func readJSON(w http.ResponseWriter, r *http.Request, target any) bool {
	r.Body = http.MaxBytesReader(w, r.Body, 8192)
	decoder := json.NewDecoder(r.Body)
	decoder.DisallowUnknownFields()
	if e := decoder.Decode(target); e != nil {
		fail(w, 400, "INVALID_REQUEST")
		return false
	}
	if decoder.Decode(&struct{}{}) != io.EOF {
		fail(w, 400, "INVALID_REQUEST")
		return false
	}
	return true
}
func (a *Agent) auth(r *http.Request) bool {
	owner, _ := a.authenticateLocked(r)
	return owner != ""
}
func (a *Agent) handle(w http.ResponseWriter, r *http.Request) {
	// Bounded requests and exact method/path dispatch keep the LAN interface narrow.
	// Read JSON request bodies before acquiring a.mu so slow network clients cannot block the agent.
	route := r.Method + " " + r.URL.Path
	if route == "GET /v1/info" {
		a.mu.Lock()
		info := map[string]any{
			"protocol":              "1.3",
			"config_sync":           true,
			"shared_regions":        a.supportsSplitPlayback(),
			"display_orientation":   a.rotateScreen != nil,
			"version":               agentVersion,
			"device_id":             a.saved.DeviceID,
			"fingerprint":           a.fingerprint,
			"pairing":               !a.pairedLocked(),
			"alternate_streaming":   true,
			"output_streaming":      a.supportsOutputSessions(),
			"per_output_sharing":    a.perOutputSharingEnabled(),
			"host_display_power":    a.power.run != nil || a.platformPlayer != "" || a.androidPlayback != nil || a.supportsOutputSessions(),
			"display_wake":          !a.controlOnly && a.power.run != nil,
			"exact_output_modes":    true,
			"split_display_preview": true,
			"quality_modes":         true,
			"performance_overlay":   true,
			"short_pairing":         true,
			"exclusive_session":     true,
			"update_supported":      a.updateSupported(),
			"has_bundled_player":    a.hasBundledPlayer(),
			"updating":              a.updating,
			"external_cast":         a.cast != nil,
		}
		if a.controlOnly {
			playback := a.supportsOutputSessions()
			info["platform"] = runtime.GOOS
			info["playback_supported"] = playback
			info["alternate_streaming"] = playback
			info["exact_output_modes"] = playback
			touch := a.touchCapable()
			info["touch_return"] = touch
			info["touch_stream"] = touch
		} else {
			info["platform"] = "linux"
			if a.hwProfile != nil {
				info["hardware"] = a.hwProfile
			}
			touch := a.touchCapable()
			info["touch_return"] = touch
			info["touch_stream"] = touch
			if staged := a.readStagedUpdate(); staged != nil {
				info["staged_update"] = staged
			}
			if last := a.readLastUpdate(); last != nil {
				info["last_update"] = last
			}
		}
		a.mu.Unlock()
		reply(w, 200, info)
		return
	}
	if route == "POST /v3/pair/start" || route == "POST /v3/pair/finish" {
		a.pairWithCode(w, r, route)
		return
	}
	if route == "POST /v4/display/split/preview" {
		a.handleSplitPreview(w, r)
		return
	}
	if route == "PUT /v4/display/split" {
		a.handleSplitApply(w, r)
		return
	}
	if route == "POST /v3/lease/acquire" || route == "POST /v3/lease/keepalive" || route == "POST /v3/lease/release" {
		var in struct {
			ID string `json:"id"`
		}
		if route == "POST /v3/lease/acquire" && !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		a.handleLeaseLocked(w, r, route, in.ID)
		return
	}
	if a.controlOnly && !strings.HasPrefix(r.URL.Path, "/v5/") && route != "GET /v1/status" && route != "POST /v1/unpair" &&
		!((a.platformPlayer != "" || a.androidPlayback != nil) &&
			(route == "PUT /v1/host/presence" || route == "POST /v2/output/pair" || route == "PUT /v2/output/apply" || route == "POST /v2/output/stop" || route == "POST /v1/session/stop" || route == "POST /v3/touch/poll" || route == "POST /v3/touch/stream" || route == "PUT /v2/display/host-power")) {
		a.mu.Lock()
		authorized := a.auth(r)
		a.mu.Unlock()
		if !authorized {
			fail(w, 401, "AUTH_EXPIRED")
		} else {
			fail(w, 501, "PLAYBACK_UNAVAILABLE")
		}
		return
	}
	if route == "POST /v1/pair" {
		var in struct {
			PIN string `json:"pin"`
		}
		if !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if a.pairedLocked() || a.hasAnyLeaseLocked() {
			fail(w, 409, "ALREADY_PAIRED")
			return
		}
		if code := a.pairing.VerifyLegacy(in.PIN, time.Now()); code != "" {
			if code == controlcore.PairRateLimited {
				fail(w, 429, code)
			} else {
				a.publishLocked()
				fail(w, 401, code)
			}
			return
		}
		host, _, e := net.SplitHostPort(r.RemoteAddr)
		if e != nil || net.ParseIP(host) == nil {
			fail(w, 400, "INVALID_HOST")
			return
		}
		token := hex.EncodeToString(controlcore.RandomBytes(32))
		prevHost, prevState := a.saved.Host, a.status.State
		a.saved.TokenHash = digest(token)
		a.saved.Host = host
		a.status.State = "waiting_host"
		if e = a.persistLocked(); e != nil {
			a.saved.TokenHash = ""
			a.saved.Host = prevHost
			a.status.State = prevState
			fail(w, 500, "SAVE_FAILED")
			return
		}
		a.rotatePINLocked()
		a.updatePowerLocked()
		a.publishLocked()
		reply(w, 200, map[string]string{"token": token, "device_id": a.saved.DeviceID})
		return
	}
	a.mu.Lock()
	authorized := a.auth(r)
	a.mu.Unlock()
	if !authorized {
		fail(w, 401, "AUTH_EXPIRED")
		return
	}
	switch route {
	case "GET /v5/config", "GET /v5/changes", "PATCH /v5/config", "POST /v5/layout/change", "POST /v5/regions/claim", "POST /v5/regions/release", "POST /v5/screens/trial", "POST /v5/screens/confirm", "POST /v5/screens/revert":
		a.handleReceiverConfig(w, r, route)
	case "POST /v3/touch/poll":
		a.pollTouch(w, r)
	case "POST /v3/touch/stream":
		a.streamTouch(w, r)
	case "GET /v1/status":
		a.mu.Lock()
		owner, legacy := a.authenticateLocked(r)
		if owner == "" {
			a.mu.Unlock()
			fail(w, 401, "AUTH_EXPIRED")
			return
		}
		now := time.Now()
		a.expireLeaseLocked(now)
		if owner == a.lease.Owner && requestPeer(r) == a.lease.Peer && legacy && !a.lease.Explicit && r.Header.Get(clientProtocolHeader) == "" {
			a.lease.Touch(now)
		}
		snap := a.clientSnapshotLocked(owner, r)
		a.mu.Unlock()
		reply(w, 200, snap)
	case "PUT /v2/display/host-power":
		var in struct {
			State string `json:"state"`
		}
		if !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowControlLocked(w, r, false, true) {
			return
		}
		a.handleHostPowerLocked(w, r, in.State)
	case "POST /v2/output/stop":
		var in struct {
			Connector string `json:"connector"`
		}
		if !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowControlLocked(w, r, false, true) {
			return
		}
		owner, _ := a.authenticateLocked(r)
		if !a.canStopRegionLocked(owner, in.Connector, r.Header.Get("X-ScreenBridge-Claim")) {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		a.handleOutputStopLocked(w, owner, a.isSharedRequest(r), in.Connector, r.Header.Get(keepCoverHeader) == "1")
	case "POST /v2/output/pair", "PUT /v2/output/apply":
		var in outputRequest
		if !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowControlLocked(w, r, true, false) {
			return
		}
		owner, _ := a.authenticateLocked(r)
		a.handleOutputLocked(w, owner, a.isSharedRequest(r), in, route)
	case "PUT /v1/display/power":
		var in struct {
			IdleSeconds *int `json:"idle_seconds"`
		}
		if !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowIdleSettingLocked(r) && !a.allowControlLocked(w, r, false, false) {
			return
		}
		if in.IdleSeconds == nil || !supportedIdle(*in.IdleSeconds) {
			fail(w, 422, "INVALID_IDLE_TIMEOUT")
			return
		}
		if a.power.state == "" || a.power.state == "unsupported" {
			fail(w, 409, "POWER_UNAVAILABLE")
			return
		}
		previous := a.saved.IdleSeconds
		previousConfig := a.saved.Config
		a.bumpConfigLocked()
		a.saved.IdleSeconds = in.IdleSeconds
		if err := a.persistLocked(); err != nil {
			a.saved.Config = previousConfig
			a.saved.IdleSeconds = previous
			fail(w, 500, "SAVE_FAILED")
			return
		}
		a.updatePowerLocked()
		a.publishLocked()
		owner, _ := a.authenticateLocked(r)
		reply(w, 200, a.clientSnapshotLocked(owner, r))
	case "POST /v1/display/wake":
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowIdleSettingLocked(r) && !a.allowControlLocked(w, r, false, true) {
			return
		}
		owner, _ := a.authenticateLocked(r)
		if lease := a.leaseForOwnerLocked(owner); lease != nil && lease.PowerSequence != 0 && a.isOwnerDisplayOffLocked(owner, time.Now()) {
			fail(w, 409, "HOST_DISPLAY_ASLEEP")
			return
		}
		if !a.hasAnyLeaseLocked() || a.lease.Owner == owner {
			a.hostSleepUntil = time.Time{}
		}
		delete(a.hostSleeps, owner)
		a.wakeOwnerOutputsLocked(owner)
		if err := a.wakeDisplayLocked(); err != nil {
			fail(w, 503, "DISPLAY_WAKE_FAILED")
			return
		}
		a.updatePowerLocked()
		a.publishLocked()
		reply(w, 200, a.clientSnapshotLocked(owner, r))
	case "PUT /v1/host/presence":
		var in struct {
			State string `json:"state"`
		}
		if !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowControlLocked(w, r, true, false) {
			return
		}
		owner, _ := a.authenticateLocked(r)
		a.publishLocked()
		reply(w, 200, a.clientSnapshotLocked(owner, r))
	case "POST /v1/video/pair":
		var in struct {
			VideoPort int `json:"video_port"`
		}
		if r.ContentLength != 0 && !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowControlLocked(w, r, true, false) {
			return
		}
		if a.rejectSleepingStreamLocked(w, a.lease.Owner) {
			return
		}
		if len(a.leases) > 0 {
			fail(w, 409, "RECEIVER_IN_USE")
			return
		}
		videoHost, ok := videoAddress(a.hostAddressLocked(), in.VideoPort)
		if !ok {
			fail(w, 422, "INVALID_VIDEO_PORT")
			return
		}
		if a.proc != nil || a.hasOutputPlayersLocked() || a.splitPlan != nil || len(a.saved.Config.Layouts) > 0 || a.trial != nil {
			fail(w, 409, "PLAYER_BUSY")
			return
		}
		if a.externalCast != nil {
			fail(w, 409, "CAST_IN_USE")
			return
		}
		if err := a.wakeDisplayLocked(); err != nil {
			fail(w, 503, "DISPLAY_WAKE_FAILED")
			return
		}
		pin, e := rand.Int(rand.Reader, big.NewInt(10000))
		if e != nil {
			fail(w, 500, "PLAYER_START_FAILED")
			return
		}
		videoPIN := fmt.Sprintf("%04d", pin.Int64())
		if err := a.disableStandbyOutputs(); err != nil {
			fail(w, 503, "OUTPUT_MODE_FAILED")
			return
		}
		if e := a.startLocked([]string{"pair", videoHost, "--pin", videoPIN}, true); e != nil {
			a.failLocked("PLAYER_START_FAILED")
			fail(w, 503, "PLAYER_START_FAILED")
			return
		}
		a.status.State = "video_pairing"
		a.status.LastError = ""
		a.updatePowerLocked()
		a.publishLocked()
		job := a.job
		time.AfterFunc(2*time.Minute, func() {
			a.mu.Lock()
			defer a.mu.Unlock()
			if a.job == job && a.status.State == "video_pairing" {
				a.stopLocked("waiting_host")
				a.publishLocked()
			}
		})
		reply(w, 202, map[string]string{"video_pin": videoPIN})
	case "PUT /v1/session/apply":
		var in Apply
		if !readJSON(w, r, &in) {
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowControlLocked(w, r, true, false) {
			return
		}
		if a.rejectSleepingStreamLocked(w, a.lease.Owner) {
			return
		}
		if len(a.leases) > 0 || a.hasOutputPlayersLocked() || a.splitPlan != nil || len(a.saved.Config.Layouts) > 0 || a.trial != nil {
			fail(w, 409, "RECEIVER_IN_USE")
			return
		}
		if a.externalCast != nil {
			fail(w, 409, "CAST_IN_USE")
			return
		}
		if !allowedID.MatchString(in.RequestID) || !in.Profile.valid() {
			fail(w, 422, "MODE_UNSUPPORTED")
			return
		}
		if in.Layout == "" {
			in.Layout = "extend"
		}
		if in.Layout != "mirror" && in.Layout != "extend" {
			fail(w, 422, "MODE_UNSUPPORTED")
			return
		}
		videoHost, ok := videoAddress(a.hostAddressLocked(), in.VideoPort)
		if !ok {
			fail(w, 422, "INVALID_VIDEO_PORT")
			return
		}
		if in.Generation != a.status.Generation {
			fail(w, 409, "DISPLAY_CHANGED")
			return
		}
		if err := a.wakeDisplayLocked(); err != nil {
			fail(w, 503, "DISPLAY_WAKE_FAILED")
			return
		}
		if in.Generation != a.status.Generation {
			a.updatePowerLocked()
			a.publishLocked()
			fail(w, 409, "DISPLAY_CHANGED")
			return
		}
		if a.status.Display.Connector == "" && len(a.status.Displays) > 1 {
			fail(w, 422, "MULTI_DISPLAY_NEEDS_MAPPING")
			return
		}
		m, ok := a.status.Display.match(in.Profile)
		if !ok {
			fail(w, 422, "MODE_UNSUPPORTED")
			return
		}
		if a.apply != nil && a.apply.Generation == in.Generation && a.apply.Profile == in.Profile && a.apply.Layout == in.Layout && a.apply.VideoPort == in.VideoPort && a.proc != nil {
			reply(w, 200, a.statusForLocked(a.lease.Owner))
			return
		}
		display := a.status.Display
		if err := a.disableStandbyOutputs(); err != nil {
			fail(w, 503, "OUTPUT_MODE_FAILED")
			return
		}
		if a.status.Display.Connector != display.Connector || a.status.Display.EDIDHash != display.EDIDHash {
			a.publishLocked()
			fail(w, 409, "DISPLAY_CHANGED")
			return
		}
		m, ok = a.status.Display.match(in.Profile)
		if !ok {
			a.publishLocked()
			fail(w, 422, "MODE_UNSUPPORTED")
			return
		}
		a.stopLocked("starting")
		a.previous = a.status.Display.Current
		if !a.supportsOutputSessions() {
			if e := localMode(a.status.Display, m); e != nil {
				if a.previous.Width != 0 {
					_ = localMode(a.status.Display, a.previous)
				}
				a.failLocked("OUTPUT_MODE_FAILED")
				fail(w, 503, "OUTPUT_MODE_FAILED")
				return
			}
		}
		prevPaused := a.saved.Paused
		a.saved.Paused = false
		if e := a.persistLocked(); e != nil {
			a.saved.Paused = prevPaused
			if !a.supportsOutputSessions() && a.previous.Width != 0 {
				_ = localMode(a.status.Display, a.previous)
			}
			a.failLocked("SAVE_FAILED")
			fail(w, 500, "SAVE_FAILED")
			return
		}
		a.apply = &in
		a.status.RequestID = in.RequestID
		a.status.Profile = &in.Profile
		a.status.Layout = in.Layout
		a.status.LastError = ""
		args := streamArgumentsWithHardware(videoHost, in.Profile, a.platformPlayer != "", a.effectiveHardwareProfile(), false)
		if e := a.startLocked(args, false); e != nil {
			if a.previous.Width != 0 {
				_ = localMode(a.status.Display, a.previous)
			}
			a.failLocked("PLAYER_START_FAILED")
			fail(w, 503, "PLAYER_START_FAILED")
			return
		}
		a.publishLocked()
		a.reconcileCastAsync()
		reply(w, 202, a.statusForLocked(a.lease.Owner))
	case "POST /v1/session/stop":
		a.mu.Lock()
		defer a.mu.Unlock()
		if !a.allowControlLocked(w, r, false, true) {
			return
		}
		owner, _ := a.authenticateLocked(r)
		shared := a.isSharedRequest(r)
		if a.leases[owner] != nil {
			a.releaseClaimsLocked(owner)
			delete(a.hostSleeps, owner)
			a.wakeOwnerOutputsLocked(owner)
			a.clearOwnerOutputsLocked(owner)
			if !a.hasOtherLeaseLocked(owner) {
				a.saved.Paused = true
				if e := a.persistLocked(); e != nil {
					fail(w, 500, "SAVE_FAILED")
					return
				}
				a.status.State = "paused"
			}
			a.updatePowerLocked()
			a.publishLocked()
			reply(w, 200, a.statusForRequestLocked(owner, shared))
			return
		}
		a.hostSleepUntil = time.Time{}
		a.wakeOwnerOutputsLocked("")
		a.clearOutputsLocked()
		a.stopLocked("paused")
		if !a.lease.Explicit {
			a.lease = controlcore.Lease{}
		}
		a.saved.Paused = true
		if e := a.persistLocked(); e != nil {
			fail(w, 500, "SAVE_FAILED")
			return
		}
		a.updatePowerLocked()
		a.publishLocked()
		reply(w, 200, a.statusForRequestLocked(owner, shared))
	case "POST /v3/update/fetch":
		a.handleUpdateFetch(w, r)
	case "POST /v3/update/stage":
		a.handleUpdateStage(w, r)
	case "POST /v3/update/apply":
		a.handleUpdateApply(w, r)
	case "DELETE /v3/update/stage":
		a.handleUpdateCancel(w, r)
	case "POST /v3/cast/stop":
		a.mu.Lock()
		allowed := a.allowIdleSettingLocked(r) || a.allowControlLocked(w, r, false, true)
		a.mu.Unlock()
		if !allowed {
			return
		}
		if a.cast != nil {
			a.cast.stopActiveCast()
		} else {
			a.setExternalCast(nil)
		}
		a.reconcileCastAsync()
		a.mu.Lock()
		snap := a.statusForLocked(a.lease.Owner)
		a.mu.Unlock()
		reply(w, 200, snap)
	case "POST /v1/unpair":
		a.mu.Lock()
		defer a.mu.Unlock()
		a.unpairHostLocked(w, r)
	default:
		fail(w, 404, "UNKNOWN_ENDPOINT")
	}
}

func main() {
	home, e := os.UserHomeDir()
	if e != nil {
		log.Fatal(e)
	}
	config := os.Getenv("XDG_CONFIG_HOME")
	if config == "" {
		config = filepath.Join(home, ".config")
	}
	data := os.Getenv("XDG_DATA_HOME")
	if data == "" {
		data = filepath.Join(home, ".local", "share")
	}
	stateDir, dataDir := resolveReceiverDirs(config, data)
	a := &Agent{stateDir: stateDir, dataDir: dataDir}
	if e = configurePlatform(a); e != nil {
		log.Fatal(e)
	}
	if !a.controlOnly {
		probed := probeLinuxHardware()
		a.hwProfile = &probed
		log.Printf("ScreenBridge hardware profile: vendor=%s vaapi=%q hw=%v codecs=%v max_bitrate=%d model=%q",
			probed.Vendor, probed.VAAPIDriver, probed.HardwareDecode, probed.Codecs, probed.MaxBitrateKbps, probed.Model)
		a.linuxTouch = newLinuxTouchManager()
	}
	if e = os.MkdirAll(a.stateDir, 0700); e != nil {
		log.Fatal(e)
	}
	statePath := filepath.Join(a.stateDir, "agent.json")
	if b, err := os.ReadFile(statePath); err == nil {
		if e = json.Unmarshal(b, &a.saved); e != nil {
			log.Fatal(e)
		}
	} else if !errors.Is(err, os.ErrNotExist) {
		log.Fatal(err)
	}
	if a.saved.Config.Epoch == "" {
		a.bumpConfigLocked()
		if e = a.persistLocked(); e != nil {
			log.Fatal(e)
		}
	}
	if a.saved.DeviceID == "" {
		a.saved.DeviceID = hex.EncodeToString(controlcore.RandomBytes(16))
		if e = a.persistLocked(); e != nil {
			log.Fatal(e)
		}
	}
	pair, fingerprint, e := ensureTLS(a.stateDir)
	if e != nil {
		log.Fatal(e)
	}
	a.fingerprint = fingerprint
	if !a.controlOnly {
		a.loadResumeReservationLocked()
	}
	a.status.State = "unpaired"
	if a.pairedLocked() {
		a.status.State = "waiting_host"
	}
	if a.saved.Paused {
		a.status.State = "paused"
	}
	a.rotatePINLocked()
	if !a.controlOnly && (os.Getenv("SCREENBRIDGE_MANAGE_DPMS") == "1" || os.Getenv("WYSE_MANAGE_DPMS") == "1") && os.Getenv("DISPLAY") != "" {
		a.power.run = xset
		a.power.initialize()
		a.manageStandbyOutputs = true
		if player := a.outputPlayer(); a.supportsOutputSessions() {
			if supportsX11Regions(player) {
				a.desktopSplitPlayer = player
			}
			if supportsX11FirstFrame(player) {
				a.desktopFirstFramePlayer = player
			}
			if supportsDmabufCompositorPlayer(player) {
				a.desktopCompositorPlayer = player
			}
			a.compositorBin = discoverCompositorBinary(player)
		}
	}
	a.cast = newCastManager(a)
	ctx, stopSignals := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stopSignals()
	address := os.Getenv("SCREENBRIDGE_CONTROL_LISTEN")
	if address == "" {
		address = os.Getenv("WYSE_CONTROL_LISTEN")
	}
	if address == "" {
		address = ":47995"
		if a.controlOnly {
			address = "127.0.0.1:47995"
		}
	}
	if a.androidPlayback != nil {
		a.androidStarted = make(chan struct{}, 1)
		go a.watchAndroidStartup(ctx)
	}
	listener, listenErr := net.Listen("tcp", address)
	if listenErr != nil {
		log.Fatal(listenErr)
	}
	if a.controlOnly {
		// The preview app owns the write end. Its exit closes the agent.
		go func() {
			a.readLocalCommands(ctx, os.Stdin)
			stopSignals()
		}()
	}
	a.refresh()
	a.restoreScreenDirections()
	if !a.controlOnly {
		a.powerKey = newPowerKeyManager(a)
		a.powerKey.Start(ctx)
		go a.watchLocalCommandFile(ctx)
	}
	if !strings.HasPrefix(address, "127.0.0.1:") {
		if a.controlOnly {
			go a.watchReceiverReleases(ctx, runtime.GOOS)
		} else {
			go a.watchReceiverReleases(ctx, "linux")
		}
	}
	refreshDone := make(chan struct{})
	go func() {
		defer close(refreshDone)
		ticker := time.NewTicker(time.Second)
		defer ticker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-ticker.C:
				a.refresh()
			}
		}
	}()
	server := &http.Server{Handler: http.HandlerFunc(a.handle), TLSConfig: &tls.Config{Certificates: []tls.Certificate{pair}, MinVersion: tls.VersionTLS12}, ReadHeaderTimeout: 5 * time.Second, ReadTimeout: 8 * time.Second, WriteTimeout: 25 * time.Second, IdleTimeout: 20 * time.Second, MaxHeaderBytes: 8192}
	shutdownDone := make(chan struct{})
	go func() {
		defer close(shutdownDone)
		<-ctx.Done()
		<-refreshDone
		shutdownCtx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
		defer cancel()
		_ = server.Shutdown(shutdownCtx)
		a.mu.Lock()
		a.clearOutputsLocked()
		restoreChans := a.stopAllCompositorsLocked()
		a.stopLocked("waiting_host")
		a.mu.Unlock()
		waitCompositorRestores(restoreChans, 3*time.Second)
		if a.cast != nil {
			a.cast.shutdown()
		}
	}()
	log.Printf("ScreenBridge control service listening on %s", address)
	e = server.ServeTLS(listener, "", "")
	stopSignals()
	<-refreshDone
	<-shutdownDone
	if e != nil && !errors.Is(e, http.ErrServerClosed) {
		log.Fatal(e)
	}
}
