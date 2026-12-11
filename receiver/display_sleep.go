package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"log"
	"math"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"slices"
	"strconv"
	"strings"
	"time"
)

const powerSequenceHeader = "X-ScreenBridge-Power-Sequence"
const powerModeHeader = "X-ScreenBridge-Power-Mode"
const keepCoverHeader = "X-ScreenBridge-Keep-Cover"

var errDisplayWakeSuperseded = errors.New("display wake was superseded")

func (a *Agent) rejectSleepingStreamLocked(w http.ResponseWriter, owner string) bool {
	switch a.ownerDisplayPowerLocked(owner, time.Now()) {
	case "off", "suspended":
		fail(w, 409, "HOST_DISPLAY_ASLEEP")
	case "locked":
		fail(w, 409, "HOST_SESSION_LOCKED")
	default:
		return false
	}
	return true
}

func (a *Agent) handleHostPowerLocked(w http.ResponseWriter, r *http.Request, state string) {
	owner, _ := a.authenticateLocked(r)
	shared := a.isSharedRequest(r)
	now := time.Now()
	lease := a.leaseForOwnerLocked(owner)
	mode := r.Header.Get(powerModeHeader)
	if state != "on" && state != "off" {
		fail(w, 422, "INVALID_REQUEST")
		return
	}
	var sequence uint64
	if value := r.Header.Get(powerSequenceHeader); value != "" {
		var err error
		sequence, err = strconv.ParseUint(value, 10, 64)
		if err != nil || sequence == 0 {
			fail(w, 422, "INVALID_REQUEST")
			return
		}
	}
	ordered := sequence != 0
	if mode != "" && !(ordered && (mode == state || state == "on" && mode == "locked" || state == "off" && mode == "suspended")) {
		fail(w, 422, "INVALID_REQUEST")
		return
	}
	if ordered && lease == nil {
		fail(w, 409, "SESSION_EXPIRED")
		return
	}
	if lease != nil && lease.PowerSequence != 0 && sequence <= lease.PowerSequence {
		reply(w, 200, a.statusForRequestLocked(owner, shared))
		return
	}
	canDPMS := a.power.run != nil && a.power.state != "unsupported"
	if !canDPMS && a.platformPlayer == "" && a.androidPlayback == nil && (!ordered || a.controlOnly) {
		fail(w, 409, "POWER_UNAVAILABLE")
		return
	}
	wasOff := a.isOwnerDisplayOffLocked(owner, now)
	if ordered {
		lease.PowerSequence = sequence
		if mode == "" {
			mode = state
		}
		lease.DisplayPower = ""
		if mode != "on" {
			lease.DisplayPower = mode
		}
	}
	delete(a.hostSleeps, owner)
	if a.lease.Owner == owner || !a.hasAnyLeaseLocked() {
		a.hostSleepUntil = time.Time{}
	}
	if ordered && (state == "off" || mode == "locked") {
		a.coverOwnerOutputsLocked(owner)
		if a.lease.Owner == owner && a.proc != nil {
			a.stopLocked("waiting_host")
		}
	}
	if state == "off" {
		perOutput := ordered || a.leases[owner] != nil || !canDPMS
		if !ordered {
			if perOutput {
				if a.hostSleeps == nil {
					a.hostSleeps = make(map[string]time.Time)
				}
				a.hostSleeps[owner] = now.Add(75 * time.Second)
			} else {
				a.hostSleepUntil = now.Add(75 * time.Second)
			}
		}
		if perOutput {
			a.sleepOwnerOutputsLocked(owner)
		} else if err := a.power.sleep(); err != nil {
			a.hostSleepUntil = time.Time{}
			fail(w, 503, "POWER_UNAVAILABLE")
			return
		}
	} else {
		if canDPMS && (wasOff || a.power.state == "standby") {
			if err := a.wakeDisplayLocked(); err != nil {
				a.publishLocked()
				fail(w, 503, "DISPLAY_WAKE_FAILED")
				return
			}
		}
		a.wakeOwnerOutputsLocked(owner)
	}
	a.updatePowerLocked()
	a.publishLocked()
	reply(w, 200, a.statusForRequestLocked(owner, shared))
}

// sleepingOutput tracks a single display that was put to sleep independently
// while another host continues using a different display on the same receiver.
type sleepingOutput struct {
	Owner        string  `json:"-"`
	Connector    string  `json:"connector"`
	Display      Display `json:"-"`
	Method       string  `json:"method"` // "ddc", "xrandr", or "blackout"
	Waking       bool    `json:"waking,omitempty"`
	LastError    string  `json:"last_error,omitempty"`
	TransitionID uint64  `json:"-"`
}

func (a *Agent) sleepingConnectorsLocked() []string {
	var list []string
	for conn := range a.sleepingOutputs {
		list = append(list, conn)
	}
	for conn, session := range a.outputs {
		if session != nil && session.covered && a.sleepingOutputs[conn] == nil {
			list = append(list, conn)
		}
	}
	slices.Sort(list)
	return list
}

func (a *Agent) mergeSleepingDisplaysLocked(live []Display, probeOK bool) []Display {
	if len(a.sleepingOutputs) == 0 {
		return live
	}
	// Only invalidate reservations when a live probe SUCCEEDED (a transient xrandr error returns empty live).
	if probeOK {
		liveByConn := make(map[string]int, len(live))
		for i, d := range live {
			liveByConn[d.Connector] = i
		}
		for conn, sleep := range a.sleepingOutputs {
			if sleep.Display.Parent != "" {
				region, ok := a.resolveOutput(live, sleep.Owner, conn, sleep.Display.EDIDHash)
				if !ok || !sameOutputGeometry(region, sleep.Display) {
					delete(a.sleepingOutputs, conn)
				}
				continue
			}
			idx, present := liveByConn[conn]
			if !present {
				delete(a.sleepingOutputs, conn)
				continue
			}
			if sleep.Display.EDIDHash != "" && live[idx].EDIDHash != "" && live[idx].EDIDHash != sleep.Display.EDIDHash {
				delete(a.sleepingOutputs, conn)
			}
		}
	}
	if len(a.sleepingOutputs) == 0 {
		return live
	}
	merged := slices.Clone(live)
	for i := range merged {
		if sleep, ok := a.sleepingOutputs[merged[i].Connector]; ok {
			// Preserve geometry/mode/EDID while the output is intentionally sleeping via xrandr --off
			// so the owning host does not mistake per-display sleep for a cable unplug.
			if !merged[i].Active && sleep.Display.Active {
				saved := sleep.Display
				saved.Sleeping = true
				merged[i] = saved
			} else {
				merged[i].Sleeping = true
			}
		}
	}
	return merged
}

// resolveVerifiedConnectorDDCBus validates connector connected status, optional EDID hash,
// and resolves the exact Linux i2c bus bound to that DRM connector right before every DDC command.
func resolveVerifiedConnectorDDCBus(connector, expectedEDID string) (int, bool) {
	if runtime.GOOS != "linux" || connector == "" {
		return 0, false
	}
	name := compactConnector.ReplaceAllString(connector, "$1-$2")
	if strings.HasPrefix(name, "HDMI-") && !strings.HasPrefix(name, "HDMI-A-") {
		name = strings.Replace(name, "HDMI-", "HDMI-A-", 1)
	}
	connDirs, err := filepath.Glob(filepath.Join("/sys/class/drm", "card*-"+name))
	if err != nil || len(connDirs) != 1 {
		return 0, false
	}
	connDir := connDirs[0]
	statusRaw, err := os.ReadFile(filepath.Join(connDir, "status"))
	if err != nil || strings.TrimSpace(string(statusRaw)) != "connected" {
		return 0, false
	}
	if expectedEDID != "" {
		edidRaw, err := os.ReadFile(filepath.Join(connDir, "edid"))
		if err != nil || !validEDID(edidRaw) {
			return 0, false
		}
		sum := sha256.Sum256(edidRaw)
		if hex.EncodeToString(sum[:]) != expectedEDID {
			return 0, false
		}
	}
	target, err := os.Readlink(filepath.Join(connDir, "ddc"))
	if err != nil {
		return 0, false
	}
	base := filepath.Base(target)
	numStr, ok := strings.CutPrefix(base, "i2c-")
	if !ok {
		return 0, false
	}
	bus, err := strconv.Atoi(numStr)
	if err != nil || bus < 0 {
		return 0, false
	}
	return bus, true
}

// sleepOutputHardware attempts per-display hardware sleep on Linux without disturbing other active monitors.
// Order: 1) DDC/CI via live DRM-verified I2C bus + EDID (VCP 0xD6 = 0x04), 2) atomic xrandr --off using a fresh
// hardware snapshot excluding reserved sleepers, 3) pure-black software overlay fallback ("blackout").
func sleepOutputHardware(target Display, reservedSleepers map[string]bool, previousMethod string) string {
	if runtime.GOOS != "linux" || os.Getenv("DISPLAY") == "" {
		return "blackout"
	}
	// Tier 1: Exact connector+EDID verified DDC/CI VCP 0xD6 (DPMS Standby = 0x04).
	if ddcPath, err := exec.LookPath("ddcutil"); err == nil {
		if bus, ok := resolveVerifiedConnectorDDCBus(target.Connector, target.EDIDHash); ok {
			ctx, cancel := context.WithTimeout(context.Background(), 2500*time.Millisecond)
			cmd := exec.CommandContext(ctx, ddcPath, "--bus", strconv.Itoa(bus), "setvcp", "D6", "04")
			err := cmd.Run()
			cancel()
			if err == nil {
				log.Printf("ScreenBridge per-display sleep: %s entered DDC/CI standby on i2c-%d", target.Connector, bus)
				return "ddc"
			}
		}
	}
	// Tier 2: Build atomic xrandr --off from a FRESH hardware snapshot, explicitly excluding all reserved sleepers.
	live, ok := displaySnapshotChecked()
	if !ok {
		if previousMethod == "xrandr" {
			// Keep the wake method for a possibly still disabled output until we can probe again.
			return previousMethod
		}
		return "blackout"
	}
	index := slices.IndexFunc(live, func(d Display) bool { return sameDisplayIdentity(d, target) })
	if index == -1 {
		return "blackout"
	}
	if !live[index].Active {
		if previousMethod == "xrandr" {
			return previousMethod
		}
		return "blackout"
	}
	var siblings []Display
	for _, d := range live {
		if d.Connector == target.Connector || reservedSleepers[d.Connector] {
			continue
		}
		if d.Active && d.Current.Width > 0 && d.Current.Height > 0 {
			siblings = append(siblings, d)
		}
	}
	if len(siblings) > 0 {
		args := []string{"--output", target.Connector, "--off"}
		for _, sib := range siblings {
			args = append(args,
				"--output", sib.Connector,
				"--mode", fmt.Sprintf("%dx%d", sib.Current.Width, sib.Current.Height),
				"--rate", fmt.Sprintf("%.2f", sib.Current.Rate),
				"--pos", fmt.Sprintf("%dx%d", sib.X, sib.Y),
			)
		}
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		cmd := exec.CommandContext(ctx, "xrandr", args...)
		cmd.Env = append(os.Environ(), "LC_ALL=C")
		err := cmd.Run()
		cancel()
		if err == nil {
			after, afterOK := displaySnapshotChecked()
			targetIdx := slices.IndexFunc(after, func(d Display) bool { return d.Connector == target.Connector })
			intact := afterOK && (targetIdx < 0 || !after[targetIdx].Active)
			if intact {
				for _, sib := range siblings {
					idx := slices.IndexFunc(after, func(d Display) bool { return d.Connector == sib.Connector })
					if idx < 0 || !after[idx].Active || after[idx].X != sib.X || after[idx].Y != sib.Y ||
						after[idx].Current.Width != sib.Current.Width || after[idx].Current.Height != sib.Current.Height ||
						math.Abs(after[idx].Current.Rate-sib.Current.Rate) > 0.25 {
						intact = false
						break
					}
				}
			}
			if intact {
				log.Printf("ScreenBridge per-display sleep: %s turned off via atomic xrandr (siblings preserved)", target.Connector)
				return "xrandr"
			}
			// Driver shifted a sibling or left target active — restore full layout and fall back to blackout.
			restoreArgs := []string{
				"--output", target.Connector,
				"--mode", fmt.Sprintf("%dx%d", target.Current.Width, target.Current.Height),
				"--rate", fmt.Sprintf("%.2f", target.Current.Rate),
				"--pos", fmt.Sprintf("%dx%d", target.X, target.Y),
			}
			for _, sib := range siblings {
				restoreArgs = append(restoreArgs,
					"--output", sib.Connector,
					"--mode", fmt.Sprintf("%dx%d", sib.Current.Width, sib.Current.Height),
					"--rate", fmt.Sprintf("%.2f", sib.Current.Rate),
					"--pos", fmt.Sprintf("%dx%d", sib.X, sib.Y),
				)
			}
			rctx, rcancel := context.WithTimeout(context.Background(), 3*time.Second)
			rcmd := exec.CommandContext(rctx, "xrandr", restoreArgs...)
			rcmd.Env = append(os.Environ(), "LC_ALL=C")
			if rerr := rcmd.Run(); rerr != nil {
				log.Printf("ScreenBridge xrandr rollback failed for %s: %v", target.Connector, rerr)
			}
			rcancel()
		}
	}
	return "blackout"
}

func wakeOutputHardware(target Display, method string) error {
	if runtime.GOOS != "linux" || os.Getenv("DISPLAY") == "" {
		return nil
	}
	switch method {
	case "ddc":
		ddcPath, err := exec.LookPath("ddcutil")
		if err != nil {
			return fmt.Errorf("ddcutil unavailable for wake %s: %w", target.Connector, err)
		}
		bus, ok := resolveVerifiedConnectorDDCBus(target.Connector, target.EDIDHash)
		if !ok {
			return fmt.Errorf("verified DDC bus unavailable for %s", target.Connector)
		}
		ctx, cancel := context.WithTimeout(context.Background(), 2500*time.Millisecond)
		defer cancel()
		if err := exec.CommandContext(ctx, ddcPath, "--bus", strconv.Itoa(bus), "setvcp", "D6", "01").Run(); err != nil {
			return fmt.Errorf("ddc wake %s (i2c-%d): %w", target.Connector, bus, err)
		}
	case "xrandr":
		if target.Current.Width <= 0 || target.Current.Height <= 0 {
			return nil
		}
		live, ok := displaySnapshotChecked()
		if !ok || !slices.ContainsFunc(live, func(d Display) bool { return sameDisplayIdentity(d, target) }) {
			return fmt.Errorf("display identity changed before waking %s", target.Connector)
		}
		args := []string{
			"--output", target.Connector,
			"--mode", fmt.Sprintf("%dx%d", target.Current.Width, target.Current.Height),
			"--rate", fmt.Sprintf("%.2f", target.Current.Rate),
			"--pos", fmt.Sprintf("%dx%d", target.X, target.Y),
		}
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		defer cancel()
		cmd := exec.CommandContext(ctx, "xrandr", args...)
		cmd.Env = append(os.Environ(), "LC_ALL=C")
		out, err := cmd.CombinedOutput()
		if err != nil {
			return fmt.Errorf("xrandr wake %s: %w: %s", target.Connector, err, strings.TrimSpace(string(out)))
		}
		after, ok := displaySnapshotChecked()
		idx := slices.IndexFunc(after, func(d Display) bool { return sameDisplayIdentity(d, target) })
		if !ok || idx < 0 || !after[idx].Active || after[idx].X != target.X || after[idx].Y != target.Y ||
			after[idx].Current.Width != target.Current.Width || after[idx].Current.Height != target.Current.Height ||
			math.Abs(after[idx].Current.Rate-target.Current.Rate) > .25 {
			return fmt.Errorf("xrandr wake read-back did not restore %s", target.Connector)
		}
	}
	return nil
}

func sameDisplayIdentity(current, saved Display) bool {
	return current.Connector == saved.Connector && current.EDIDHash == saved.EDIDHash
}

func (a *Agent) sleepOwnerOutputsLocked(owner string) {
	if owner == "" {
		return
	}
	type sleepJob struct {
		target Display
		seq    uint64
	}
	var jobs []sleepJob
	changed := false
	for conn, s := range a.outputs {
		sleep := a.sleepingOutputs[conn]
		if s != nil && s.owner == owner && (s.cancel != nil || s.covered) && (sleep == nil || sleep.Waking || sleep.LastError != "") {
			a.stopOutputLocked(s, "")
			a.sleepSeq++
			seq := a.sleepSeq
			if a.sleepingOutputs == nil {
				a.sleepingOutputs = make(map[string]*sleepingOutput)
			}
			method := "blackout"
			if sleep != nil {
				method = sleep.Method
			}
			a.sleepingOutputs[conn] = &sleepingOutput{
				Owner:        owner,
				Connector:    conn,
				Display:      s.display,
				Method:       method,
				TransitionID: seq,
			}
			changed = true
			if s.display.Parent == "" {
				jobs = append(jobs, sleepJob{target: s.display, seq: seq})
			}
		}
	}
	if !changed {
		return
	}
	a.publishLocked()
	a.reconcileCastAsync()

	// Upgrade blackout to hardware sleep asynchronously under displayIOMu.
	// If the output was woken or superseded while hardware sleep ran, immediately run compensating wake.
	if !a.controlOnly && len(jobs) > 0 {
		go func(owner string, jobs []sleepJob) {
			a.displayIOMu.Lock()
			defer a.displayIOMu.Unlock()
			for _, job := range jobs {
				a.mu.Lock()
				cur, still := a.sleepingOutputs[job.target.Connector]
				valid := still && !cur.Waking && cur.Owner == owner && cur.TransitionID == job.seq
				if !valid {
					a.mu.Unlock()
					continue
				}
				previousMethod := cur.Method
				reserved := make(map[string]bool, len(a.sleepingOutputs))
				for c := range a.sleepingOutputs {
					reserved[c] = true
				}
				a.mu.Unlock()
				method := sleepOutputHardware(job.target, reserved, previousMethod)
				a.mu.Lock()
				cur, still = a.sleepingOutputs[job.target.Connector]
				if still && !cur.Waking && cur.Owner == owner && cur.TransitionID == job.seq {
					cur.Method = method
					a.publishLocked()
					a.mu.Unlock()
					continue
				}
				a.mu.Unlock()
				// Superseded while hardware sleep was in-flight: immediately compensate under displayIOMu.
				if method != "blackout" {
					if err := wakeOutputHardware(job.target, method); err != nil {
						log.Printf("ScreenBridge compensating wake failed for %s: %v", job.target.Connector, err)
					}
				}
			}
		}(owner, jobs)
	}
}

func (a *Agent) wakeConnectorLocked(owner, connector string) {
	if connector == "" || len(a.sleepingOutputs) == 0 {
		return
	}
	s, ok := a.sleepingOutputs[connector]
	if !ok || (owner != "" && s.Owner != owner) {
		return
	}
	a.beginWakeEntriesLocked([]*sleepingOutput{s})
}

func (a *Agent) wakeOwnerOutputsLocked(owner string) {
	if len(a.sleepingOutputs) == 0 {
		return
	}
	var targets []*sleepingOutput
	for _, s := range a.sleepingOutputs {
		if owner == "" || s.Owner == owner {
			targets = append(targets, s)
		}
	}
	a.beginWakeEntriesLocked(targets)
}

func (a *Agent) beginWakeEntriesLocked(targets []*sleepingOutput) {
	if len(targets) == 0 {
		return
	}
	type wakeJob struct {
		connector string
		owner     string
		display   Display
		method    string
		seq       uint64
	}
	var hwJobs []wakeJob
	for _, s := range targets {
		if s.Waking {
			continue
		}
		if a.controlOnly || s.Method == "blackout" {
			delete(a.sleepingOutputs, s.Connector)
			continue
		}
		// Keep reservation and blackout cover active in "waking" state until hardware recovery is verified.
		a.sleepSeq++
		s.TransitionID = a.sleepSeq
		s.Waking = true
		s.LastError = ""
		hwJobs = append(hwJobs, wakeJob{
			connector: s.Connector,
			owner:     s.Owner,
			display:   s.Display,
			method:    s.Method,
			seq:       s.TransitionID,
		})
	}
	a.publishLocked()
	a.reconcileCastAsync()
	if len(hwJobs) == 0 {
		return
	}
	go func(jobs []wakeJob) {
		a.displayIOMu.Lock()
		defer a.displayIOMu.Unlock()
		for _, job := range jobs {
			a.mu.Lock()
			current := a.sleepingOutputs[job.connector]
			wanted := current != nil && current.Waking && current.TransitionID == job.seq
			a.mu.Unlock()
			if !wanted {
				continue
			}
			err := wakeOutputHardware(job.display, job.method)
			a.mu.Lock()
			if a.sleepingOutputs[job.connector] == current && current.TransitionID == job.seq {
				a.finishConnectorWakeLocked(current, err)
			}
			a.mu.Unlock()
			a.reconcileCastAsync()
		}
	}(hwJobs)
}

func (a *Agent) finishConnectorWakeLocked(s *sleepingOutput, err error) {
	s.Waking = false
	if err == nil {
		delete(a.sleepingOutputs, s.Connector)
	} else {
		log.Printf("ScreenBridge per-display wake failed for %s: %v", s.Connector, err)
		s.LastError = "DISPLAY_WAKE_FAILED"
	}
	a.publishLocked()
}

// wakeConnectorSynchronouslyReleasingMuLocked wakes a single sleeping connector synchronously under
// displayIOMu (releasing a.mu while I/O runs) so callers like /v2/output/apply never race hardware wake.
func (a *Agent) wakeConnectorSynchronouslyReleasingMuLocked(owner, connector string) error {
	s, ok := a.sleepingOutputs[connector]
	if !ok || (owner != "" && s.Owner != owner) {
		return nil
	}
	if a.controlOnly || s.Method == "blackout" {
		delete(a.sleepingOutputs, connector)
		a.publishLocked()
		a.reconcileCastAsync()
		return nil
	}
	if !s.Waking {
		a.sleepSeq++
		s.TransitionID = a.sleepSeq
		s.Waking = true
		s.LastError = ""
		a.publishLocked()
	}
	seq := s.TransitionID
	display, method := s.Display, s.Method

	a.mu.Unlock()
	a.displayIOMu.Lock()
	a.mu.Lock()
	defer a.displayIOMu.Unlock()
	current := a.sleepingOutputs[connector]
	if current == nil && s.TransitionID == seq && !s.Waking && s.LastError == "" {
		return nil // A queued wake for this display completed while we waited for display I/O.
	}
	if current != s || s.TransitionID != seq {
		return errDisplayWakeSuperseded
	}
	if !s.Waking {
		return errors.New(s.LastError)
	}
	a.mu.Unlock()
	wakeErr := wakeOutputHardware(display, method)
	a.mu.Lock()

	if a.sleepingOutputs[connector] == s && s.TransitionID == seq {
		a.finishConnectorWakeLocked(s, wakeErr)
		a.reconcileCastAsync()
	} else {
		return errDisplayWakeSuperseded
	}
	return wakeErr
}
