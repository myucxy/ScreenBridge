package main

import (
	"context"
	"fmt"
	"log"
	"math"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"slices"
	"strconv"
	"strings"
	"time"
)

// sleepingOutput tracks a single display that was put to sleep independently
// while another host continues using a different display on the same receiver.
type sleepingOutput struct {
	Owner        string  `json:"-"`
	Connector    string  `json:"connector"`
	Display      Display `json:"-"`
	Method       string  `json:"method"` // "ddc", "xrandr", or "blackout"
	BusNum       int     `json:"-"`
	TransitionID uint64  `json:"-"`
}

func (a *Agent) sleepingConnectorsLocked() []string {
	if len(a.sleepingOutputs) == 0 {
		return nil
	}
	list := make([]string, 0, len(a.sleepingOutputs))
	for conn := range a.sleepingOutputs {
		list = append(list, conn)
	}
	slices.Sort(list)
	return list
}

func (a *Agent) mergeSleepingDisplaysLocked(live []Display) []Display {
	if len(a.sleepingOutputs) == 0 {
		return live
	}
	liveByConn := make(map[string]int, len(live))
	for i, d := range live {
		liveByConn[d.Connector] = i
	}
	// Invalidate stale sleeping reservations if the monitor was physically unplugged or replaced.
	for conn, sleep := range a.sleepingOutputs {
		idx, present := liveByConn[conn]
		if !present {
			delete(a.sleepingOutputs, conn)
			continue
		}
		if sleep.Display.EDIDHash != "" && live[idx].EDIDHash != "" && live[idx].EDIDHash != sleep.Display.EDIDHash {
			delete(a.sleepingOutputs, conn)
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

// resolveConnectorDDCBus resolves the exact Linux i2c bus number bound to a DRM connector
// via /sys/class/drm/card*-<connector>/ddc so ddcutil never addresses the wrong monitor.
func resolveConnectorDDCBus(connector string) (int, bool) {
	if runtime.GOOS != "linux" || connector == "" {
		return 0, false
	}
	name := compactConnector.ReplaceAllString(connector, "$1-$2")
	if strings.HasPrefix(name, "HDMI-") && !strings.HasPrefix(name, "HDMI-A-") {
		name = strings.Replace(name, "HDMI-", "HDMI-A-", 1)
	}
	paths, err := filepath.Glob(filepath.Join("/sys/class/drm", "card*-"+name, "ddc"))
	if err != nil || len(paths) != 1 {
		return 0, false
	}
	target, err := os.Readlink(paths[0])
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
// Order: 1) DDC/CI via exact DRM-verified I2C bus (VCP 0xD6 = 0x04), 2) atomic xrandr --off using a fresh
// hardware snapshot excluding reserved sleepers, 3) pure-black software overlay fallback ("blackout").
func sleepOutputHardware(target Display, reservedSleepers map[string]bool) (string, int) {
	if runtime.GOOS != "linux" || os.Getenv("DISPLAY") == "" {
		return "blackout", -1
	}
	// Tier 1: Exact connector-bound DDC/CI VCP 0xD6 (DPMS Standby = 0x04).
	if ddcPath, err := exec.LookPath("ddcutil"); err == nil {
		if bus, ok := resolveConnectorDDCBus(target.Connector); ok {
			ctx, cancel := context.WithTimeout(context.Background(), 2500*time.Millisecond)
			cmd := exec.CommandContext(ctx, ddcPath, "--bus", strconv.Itoa(bus), "setvcp", "D6", "04")
			err := cmd.Run()
			cancel()
			if err == nil {
				log.Printf("ScreenBridge per-display sleep: %s entered DDC/CI standby on i2c-%d", target.Connector, bus)
				return "ddc", bus
			}
		}
	}
	// Tier 2: Build atomic xrandr --off from a FRESH hardware snapshot, explicitly excluding all reserved sleepers.
	live := displaySnapshot()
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
			after := displaySnapshot()
			intact := true
			for _, sib := range siblings {
				idx := slices.IndexFunc(after, func(d Display) bool { return d.Connector == sib.Connector })
				if idx < 0 || !after[idx].Active || after[idx].X != sib.X || after[idx].Y != sib.Y ||
					after[idx].Current.Width != sib.Current.Width || after[idx].Current.Height != sib.Current.Height ||
					math.Abs(after[idx].Current.Rate-sib.Current.Rate) > 0.25 {
					intact = false
					break
				}
			}
			if intact {
				log.Printf("ScreenBridge per-display sleep: %s turned off via atomic xrandr (siblings preserved)", target.Connector)
				return "xrandr", -1
			}
			// Driver shifted a sibling coordinate or refresh rate — restore target + siblings and fall back to blackout.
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
			_ = rcmd.Run()
			rcancel()
		}
	}
	return "blackout", -1
}

func wakeOutputHardware(target Display, method string, busNum int) error {
	if runtime.GOOS != "linux" || os.Getenv("DISPLAY") == "" {
		return nil
	}
	switch method {
	case "ddc":
		if ddcPath, err := exec.LookPath("ddcutil"); err == nil && busNum >= 0 {
			ctx, cancel := context.WithTimeout(context.Background(), 2500*time.Millisecond)
			defer cancel()
			return exec.CommandContext(ctx, ddcPath, "--bus", strconv.Itoa(busNum), "setvcp", "D6", "01").Run()
		}
	case "xrandr":
		if target.Current.Width <= 0 || target.Current.Height <= 0 {
			return nil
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
	}
	return nil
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
	for conn, s := range a.outputs {
		if s != nil && s.owner == owner && s.cancel != nil {
			a.stopOutputLocked(s, "")
			a.sleepSeq++
			seq := a.sleepSeq
			if a.sleepingOutputs == nil {
				a.sleepingOutputs = make(map[string]*sleepingOutput)
			}
			a.sleepingOutputs[conn] = &sleepingOutput{
				Owner:        owner,
				Connector:    conn,
				Display:      s.display,
				Method:       "blackout",
				BusNum:       -1,
				TransitionID: seq,
			}
			jobs = append(jobs, sleepJob{target: s.display, seq: seq})
		}
	}
	if len(jobs) == 0 {
		return
	}
	a.publishLocked()
	a.reconcileCastAsync()

	// Upgrade blackout to hardware sleep asynchronously under displayIOMu.
	// If the output was woken or superseded while hardware sleep ran, immediately run compensating wake.
	if !a.controlOnly {
		go func(owner string, jobs []sleepJob) {
			a.displayIOMu.Lock()
			defer a.displayIOMu.Unlock()
			for _, job := range jobs {
				a.mu.Lock()
				cur, still := a.sleepingOutputs[job.target.Connector]
				valid := still && cur.Owner == owner && cur.TransitionID == job.seq
				reserved := make(map[string]bool, len(a.sleepingOutputs))
				for c := range a.sleepingOutputs {
					reserved[c] = true
				}
				a.mu.Unlock()
				if !valid {
					continue
				}
				method, bus := sleepOutputHardware(job.target, reserved)
				a.mu.Lock()
				cur, still = a.sleepingOutputs[job.target.Connector]
				if still && cur.Owner == owner && cur.TransitionID == job.seq {
					cur.Method = method
					cur.BusNum = bus
					a.publishLocked()
					a.mu.Unlock()
					continue
				}
				a.mu.Unlock()
				// Superseded while hardware sleep was in-flight: immediately compensate under displayIOMu.
				if method != "blackout" {
					if err := wakeOutputHardware(job.target, method, bus); err != nil {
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
	item := *s
	delete(a.sleepingOutputs, connector)
	a.publishLocked()
	a.reconcileCastAsync()
	a.dispatchHardwareWake([]sleepingOutput{item})
}

func (a *Agent) wakeOwnerOutputsLocked(owner string) {
	if len(a.sleepingOutputs) == 0 {
		return
	}
	var toWake []sleepingOutput
	for conn, s := range a.sleepingOutputs {
		if owner == "" || s.Owner == owner {
			toWake = append(toWake, *s)
			delete(a.sleepingOutputs, conn)
		}
	}
	if len(toWake) == 0 {
		return
	}
	a.publishLocked()
	a.reconcileCastAsync()
	a.dispatchHardwareWake(toWake)
}

func (a *Agent) dispatchHardwareWake(items []sleepingOutput) {
	if a.controlOnly || len(items) == 0 {
		return
	}
	go func(items []sleepingOutput) {
		a.displayIOMu.Lock()
		defer a.displayIOMu.Unlock()
		for _, item := range items {
			if item.Method != "blackout" {
				if err := wakeOutputHardware(item.Display, item.Method, item.BusNum); err != nil {
					log.Printf("ScreenBridge per-display wake failed for %s: %v", item.Connector, err)
				}
			}
		}
	}(items)
}
