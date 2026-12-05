package main

import (
	"context"
	"fmt"
	"log"
	"math"
	"os"
	"os/exec"
	"slices"
	"strings"
	"time"
)

func setRandROutput(args ...string) error {
	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, "xrandr", args...)
	cmd.Env = append(os.Environ(), "LC_ALL=C")
	output, err := cmd.CombinedOutput()
	if err != nil {
		return fmt.Errorf("switch Xorg output: %w: %s", err, output)
	}
	return nil
}

func (a *Agent) numberDisplaysLocked(displays []Display) {
	if a.saved.OutputNumbers == nil {
		a.saved.OutputNumbers = make(map[string]int)
	}
	if a.saved.SharedEDIDs == nil {
		a.saved.SharedEDIDs = make(map[string]bool)
	}
	changed := false
	counts := make(map[string]int)
	for _, output := range displays {
		if output.EDIDHash != "" {
			counts[output.EDIDHash]++
		}
	}
	for hash, count := range counts {
		if count > 1 && !a.saved.SharedEDIDs[hash] {
			a.saved.SharedEDIDs[hash] = true
			changed = true
		}
	}
	keyFor := func(display Display) string {
		if display.EDIDHash != "" && !a.saved.SharedEDIDs[display.EDIDHash] {
			return display.EDIDHash
		}
		return display.EDIDHash + ":" + display.Connector
	}
	ordered := slices.Clone(displays)
	slices.SortFunc(ordered, func(l, r Display) int {
		bw, bh := bestSize(l), bestSize(r)
		if bw != bh {
			return bh - bw
		}
		return strings.Compare(l.Connector, r.Connector)
	})
	for _, output := range ordered {
		if len(output.Modes) == 0 {
			continue
		}
		key := keyFor(output)
		alias := output.EDIDHash + ":" + output.Connector
		if a.saved.OutputNumbers[key] == 0 {
			number := 1
			for _, index := range a.saved.OutputNumbers {
				number = max(number, index+1)
			}
			a.saved.OutputNumbers[key] = number
			changed = true
		}
		if key != alias {
			// Keep only the last known connector alias while the EDID is unique.
			for other := range a.saved.OutputNumbers {
				if other != alias && strings.HasPrefix(other, output.EDIDHash+":") {
					delete(a.saved.OutputNumbers, other)
					changed = true
				}
			}
			if a.saved.OutputNumbers[alias] != a.saved.OutputNumbers[key] {
				a.saved.OutputNumbers[alias] = a.saved.OutputNumbers[key]
				changed = true
			}
		}
	}
	if changed {
		if err := a.persistLocked(); err != nil {
			log.Printf("display IDs: %v", err)
		}
	}
	for i := range displays {
		displays[i].SharedEDID = a.saved.SharedEDIDs[displays[i].EDIDHash]
		displays[i].Number = a.saved.OutputNumbers[keyFor(displays[i])]
	}
}

func bestSize(output Display) int {
	if output.Native != nil {
		return output.Native.Width * output.Native.Height
	}
	if output.Preferred != nil {
		return output.Preferred.Width * output.Preferred.Height
	}
	area := 0
	for _, mode := range output.Modes {
		area = max(area, mode.Width*mode.Height)
	}
	return area
}

func (a *Agent) noteHotplugLocked(displays []Display) bool {
	present := make([]string, 0, len(displays))
	for _, output := range displays {
		present = append(present, fmt.Sprintf("%s:%s:%v:%v", output.Connector, output.EDIDHash, output.Active, output.LinkBad))
	}
	slices.Sort(present)
	key := strings.Join(present, "|")
	changed := key != a.hotplugKey
	a.hotplugKey = key
	return changed && len(displays) > 0 && !a.hostDisplayOff(time.Now())
}

func overlap(l, r Display) bool {
	return l.Active && r.Active && l.X < r.X+r.Current.Width && r.X < l.X+l.Current.Width && l.Y < r.Y+r.Current.Height && r.Y < l.Y+l.Current.Height
}

func (a *Agent) enableStandbyOutputs(displays []Display) ([]Display, bool) {
	var keys []string
	for _, output := range displays {
		keys = append(keys, fmt.Sprintf("%s:%s:%v:%v:%d:%d:%v", output.Connector, output.EDIDHash, output.Active, output.LinkBad, output.X, output.Y, output.Current))
	}
	slices.Sort(keys)
	key := strings.Join(keys, "|")
	if key == a.standbyAttempt && time.Now().Before(a.standbyRetry) {
		return displays, false
	}
	if key != a.standbyAttempt {
		a.standbyFailures = 0
	}
	a.standbyAttempt = key
	ordered := slices.Clone(displays)
	slices.SortStableFunc(ordered, func(l, r Display) int {
		// Keep the positions of existing players whenever possible.
		lr, rr := a.outputs[l.Connector], a.outputs[r.Connector]
		lp := lr != nil && lr.cancel != nil && !l.LinkBad && sameOutputGeometry(l, lr.display)
		rp := rr != nil && rr.cancel != nil && !r.LinkBad && sameOutputGeometry(r, rr.display)
		if lp != rp {
			if lp {
				return -1
			}
			return 1
		}
		return l.Number - r.Number
	})
	var kept, repair []Display
	initialLayout := a.status.Generation == 0
	if initialLayout {
		// On a fresh Xorg session the firmware may have restored mirrored or low-resolution outputs.
		// Lay out the available displays starting with their persistent numbers.
		for _, output := range ordered {
			if len(output.Modes) > 0 {
				repair = append(repair, output)
			}
		}
		var off []string
		for _, output := range repair {
			if output.Active {
				off = append(off, "--output", output.Connector, "--off")
			}
		}
		if len(off) > 0 {
			if err := setRandROutput(off...); err != nil {
				log.Printf("reset initial display layout: %v", err)
			}
		}
	}
	for _, output := range ordered {
		if initialLayout || len(output.Modes) == 0 {
			continue
		}
		if !output.Active || output.LinkBad || output.Current.Rate == 0 || slices.ContainsFunc(kept, func(other Display) bool { return overlap(output, other) }) {
			repair = append(repair, output)
		} else {
			kept = append(kept, output)
		}
	}
	changed := false
	for _, output := range repair {
		right := 0
		for _, d := range kept {
			right = max(right, d.X+d.Current.Width)
		}
		if a.repairOutput(output, right) {
			changed = true
			displays = displaySnapshot()
			if index := slices.IndexFunc(displays, func(d Display) bool { return d.Connector == output.Connector && d.Active && !d.LinkBad }); index >= 0 {
				kept = append(kept, displays[index])
			}
		}
	}
	if len(repair) > 0 {
		if changed {
			a.standbyFailures = 0
			a.standbyRetry = time.Now().Add(3 * time.Second)
		} else {
			a.standbyFailures++
			delay := min(30, 3*(1<<min(a.standbyFailures-1, 4)))
			a.standbyRetry = time.Now().Add(time.Duration(delay) * time.Second)
		}
	}
	if len(ordered) > 0 && len(kept) > 0 {
		primary := kept[0]
		for _, output := range kept[1:] {
			if output.Number > 0 && (primary.Number == 0 || output.Number < primary.Number) {
				primary = output
			}
		}
		if !slices.ContainsFunc(displays, func(d Display) bool { return d.Connector == primary.Connector && d.Primary }) {
			if setRandROutput("--output", primary.Connector, "--primary") == nil {
				displays = displaySnapshot()
			}
		}
		a.standbyOutputs = make(map[string]struct{})
		for _, output := range displays {
			if output.Active && output.Connector != primary.Connector {
				a.standbyOutputs[output.Connector] = struct{}{}
			}
		}
	}
	return displays, changed
}

func (a *Agent) repairOutput(output Display, x int) bool {
	modes := slices.Clone(output.Modes)
	preferred := output.Preferred
	if output.Native != nil {
		preferred = output.Native
		if !slices.Contains(modes, *preferred) {
			name := fmt.Sprintf("%dx%d", preferred.Width, preferred.Height)
			if setRandROutput("--addmode", output.Connector, name) == nil {
				modes = append(modes, *preferred)
			}
		}
	}
	slices.SortStableFunc(modes, func(l, r Mode) int {
		if preferred != nil {
			if l == r {
				return 0
			}
			if l == *preferred {
				return -1
			}
			if r == *preferred {
				return 1
			}
		}
		// Prefer rates close to 60 Hz within each resolution.
		if area := r.Width*r.Height - l.Width*l.Height; area != 0 {
			return area
		}
		ld, rd := math.Abs(l.Rate-60), math.Abs(r.Rate-60)
		if ld < rd {
			return -1
		}
		if ld > rd {
			return 1
		}
		return 0
	})
	var controllers []string
	for _, mode := range modes[:min(len(modes), 4)] {
		args := []string{"--output", output.Connector, "--mode", fmt.Sprintf("%dx%d", mode.Width, mode.Height), "--rate", fmt.Sprintf("%.2f", mode.Rate), "--pos", fmt.Sprintf("%dx0", x)}
		if output.LinkBad {
			args = append(args, "--set", "link-status", "Good")
		}
		apply := func(options []string) bool {
			if err := setRandROutput(options...); err != nil {
				log.Printf("display %s mode %dx%d: %v", output.Connector, mode.Width, mode.Height, err)
				return false
			}
			return slices.ContainsFunc(displaySnapshot(), func(d Display) bool {
				return d.Connector == output.Connector && d.Active && !d.LinkBad && d.X == x && d.Y == 0 && d.Current.Width == mode.Width && d.Current.Height == mode.Height
			})
		}
		if apply(args) {
			return true
		}
		if controllers == nil {
			controllers = freeDisplayControllers(output.Connector)
		}
		for _, id := range controllers {
			if apply(append(slices.Clone(args), "--crtc", id)) {
				return true
			}
		}
	}
	return false
}

func freeDisplayControllers(connector string) []string {
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, "xrandr", "--verbose")
	cmd.Env = append(os.Environ(), "LC_ALL=C")
	out, err := cmd.Output()
	if err != nil {
		return []string{}
	}
	return parseFreeDisplayControllers(string(out), connector)
}

func parseFreeDisplayControllers(text, connector string) []string {
	used := make(map[string]bool)
	var compatible []string
	var current string
	for _, line := range strings.Split(text, "\n") {
		fields := strings.Fields(line)
		if len(fields) < 2 {
			continue
		}
		if line[0] != ' ' && line[0] != '\t' {
			current = fields[0]
			continue
		}
		if fields[0] == "CRTC:" && current != connector {
			used[fields[1]] = true
		}
		if fields[0] == "CRTCs:" && current == connector {
			compatible = fields[1:]
		}
	}
	free := []string{}
	for _, id := range compatible {
		if !used[id] {
			free = append(free, id)
		}
	}
	return free
}

func (a *Agent) disableStandbyOutputs() error {
	if a.supportsOutputSessions() {
		// With the patched player, legacy sessions can pin the primary without turning other outputs off.
		return nil
	}
	if len(a.standbyOutputs) == 0 {
		return nil
	}
	actual := displaySnapshot()
	var args []string
	for _, output := range actual {
		if _, waiting := a.standbyOutputs[output.Connector]; waiting && output.Active {
			args = append(args, "--output", output.Connector, "--off")
		}
	}
	if len(args) > 0 {
		if err := setRandROutput(args...); err != nil {
			log.Printf("release standby displays: %v", err)
			return err
		}
		actual = displaySnapshot()
	}
	if slices.ContainsFunc(actual, func(output Display) bool {
		_, waiting := a.standbyOutputs[output.Connector]
		return waiting && output.Active
	}) {
		err := fmt.Errorf("a standby output remained active before launch")
		log.Print(err)
		return err
	}
	a.updateDisplaysLocked(actual)
	a.standbyOutputs = nil
	a.standbyAttempt = ""
	return nil
}
