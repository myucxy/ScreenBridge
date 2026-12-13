package main

import (
	"errors"
	"math"
	"net/http"
	"slices"
	"time"
)

type screenDirection struct {
	Connector string `json:"connector"`
	EDID      string `json:"edid"`
	Angle     int    `json:"angle"`
}

type rotationRecovery struct {
	Original Display   `json:"original"`
	Siblings []Display `json:"siblings,omitempty"`
}
type rotationTrial struct {
	ID, Owner string
	Original  Display
	Siblings  []Display
	Angle     int
	Until     time.Time
}

func rotatePlan(plan splitPlan, delta int) splitPlan {
	plan.Slots = slices.Clone(plan.Slots)
	for turns := (delta + 360) % 360 / 90; turns > 0; turns-- {
		columns := slices.Clone(plan.RowWeights)
		slices.Reverse(columns)
		for index, item := range plan.Slots {
			item.Column, item.Row = len(columns)-item.Row-item.Rows, item.Column
			item.Columns, item.Rows = item.Rows, item.Columns
			plan.Slots[index] = item
		}
		plan.ColumnWeights, plan.RowWeights = columns, plan.ColumnWeights
	}
	return plan
}

func activeSiblings(displays []Display, connector string) []Display {
	var siblings []Display
	for _, d := range displays {
		if d.Connector != connector && d.Active {
			siblings = append(siblings, d)
		}
	}
	return siblings
}

func (a *Agent) rotateAndProbe(original Display, angle int, expectedSiblings []Display) error {
	a.displayIOMu.Lock()
	defer a.displayIOMu.Unlock()
	before, ok := a.probeDisplaysUnlocked(a.platformDisplays)
	current, valid := outputTarget(before, original.Connector, original.EDIDHash)
	if !ok || !valid {
		return errors.New("display changed")
	}
	if expectedSiblings == nil {
		expectedSiblings = activeSiblings(before, original.Connector)
	}
	if current.Rotation != angle {
		if err := a.rotateScreen(current, angle); err != nil {
			return err
		}
	}
	width, height := original.Current.Width, original.Current.Height
	if (original.Rotation-angle)%180 != 0 {
		width, height = height, width
	}
	deadline := time.Now().Add(4 * time.Second)
	for {
		displays, available := a.probeDisplaysUnlocked(a.platformDisplays)
		actual, found := outputTarget(displays, original.Connector, original.EDIDHash)
		rateOK := original.Current.Rate <= 0 || math.Abs(actual.Current.Rate-original.Current.Rate) <= 0.51
		originOK := angle != original.Rotation || (actual.X == original.X && actual.Y == original.Y)
		if available && found && actual.Rotation == angle && actual.Current.Width == width && actual.Current.Height == height && rateOK && originOK {
			for _, sibling := range expectedSiblings {
				if sibling.Connector != original.Connector && sibling.Active {
					after, present := outputTarget(displays, sibling.Connector, sibling.EDIDHash)
					if !present || !sameOutputGeometry(sibling, after) {
						return errors.New("sibling display changed")
					}
				}
			}
			a.mu.Lock()
			a.updateDisplaysLocked(displays)
			a.mu.Unlock()
			return nil
		}
		if time.Now().After(deadline) {
			return errors.New("orientation was not accepted")
		}
		time.Sleep(150 * time.Millisecond)
	}
}

func (a *Agent) startRotationLocked(w http.ResponseWriter, r *http.Request, owner string, edit configEdit) {
	if a.rotateScreen == nil || edit.Angle == nil || *edit.Angle < 0 || *edit.Angle > 270 || *edit.Angle%90 != 0 {
		fail(w, 422, "ORIENTATION_UNSUPPORTED")
		return
	}
	parent, ok := outputTarget(a.status.Displays, edit.Connector, edit.EDID)
	if !ok || edit.Generation != a.status.Generation {
		fail(w, 409, "DISPLAY_CHANGED")
		return
	}
	if a.lease.Owner != "" && a.lease.Owner != owner {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	if a.trial != nil || a.saved.Recovery != nil || a.splitPlan != nil || a.parentBusyLocked(edit.Connector) || a.power.state == "standby" || a.privateForOther(edit.Connector, owner) {
		fail(w, 409, "LAYOUT_IN_USE")
		return
	}
	if layout := a.activeLayoutForLocked(a.status.Displays, edit.Connector); layout != nil {
		mode := parent.Current
		if (*edit.Angle-parent.Rotation)%180 != 0 {
			mode.Width, mode.Height = mode.Height, mode.Width
		}
		preview, err := a.publishedPreview(rotatePlan(layout.Plan, *edit.Angle-parent.Rotation), mode)
		if err != nil || !preview.BudgetFits || slices.ContainsFunc(preview.Regions, func(region splitRegion) bool { return region.Selected && !region.ModeSupported }) {
			fail(w, 422, "MODE_UNSUPPORTED")
			return
		}
	}
	siblings := activeSiblings(a.status.Displays, parent.Connector)
	trial := &rotationTrial{ID: configID(), Owner: owner, Original: parent, Siblings: siblings, Angle: *edit.Angle}
	a.saved.Recovery = &rotationRecovery{Original: parent, Siblings: siblings}
	if err := a.persistLocked(); err != nil {
		a.saved.Recovery = nil
		fail(w, 500, "SAVE_FAILED")
		return
	}
	a.trial = trial
	a.publishLocked()
	a.mu.Unlock()
	err := a.rotateAndProbe(parent, trial.Angle, trial.Siblings)
	a.mu.Lock()
	current, _ := a.authenticateLocked(r)
	if err != nil || current != owner || r.Context().Err() != nil {
		code := "ORIENTATION_UNSUPPORTED"
		if !a.rollbackRotationLocked(trial) {
			code = "ORIENTATION_RESTORE_FAILED"
		}
		fail(w, 409, code)
		return
	}
	trial.Until = time.Now().Add(15 * time.Second)
	time.AfterFunc(15*time.Second, func() {
		a.mu.Lock()
		defer a.mu.Unlock()
		if a.trial == trial && !trial.Until.IsZero() {
			a.rollbackRotationLocked(trial)
		}
	})
	reply(w, 200, map[string]any{"trial_id": trial.ID, "seconds": 15, "angle": trial.Angle})
}

func (a *Agent) rollbackRotationLocked(trial *rotationTrial) bool {
	trial.Until = time.Time{}
	expectedSiblings := trial.Siblings
	a.mu.Unlock()
	err := a.rotateAndProbe(trial.Original, trial.Original.Rotation, expectedSiblings)
	a.mu.Lock()
	if err == nil {
		prevRecovery := a.saved.Recovery
		a.saved.Recovery = nil
		if err = a.persistLocked(); err != nil {
			a.saved.Recovery = prevRecovery
		}
	}
	a.trial = nil
	if err != nil {
		a.status.LastError = "ORIENTATION_RESTORE_FAILED"
	}
	a.publishLocked()
	return err == nil
}

func (a *Agent) recordRotationLocked(original Display, angle int) {
	previous := a.saved.Config
	a.saved.Config.Directions = slices.DeleteFunc(slices.Clone(previous.Directions), func(item screenDirection) bool { return item.Connector == original.Connector })
	a.saved.Config.Directions = append(a.saved.Config.Directions, screenDirection{original.Connector, original.EDIDHash, angle})
	a.saved.Config.Layouts = slices.Clone(previous.Layouts)
	a.bumpConfigLocked()
	if layout := a.layoutForLocked(original.Connector); layout != nil && layout.Plan.EDID == original.EDIDHash {
		layout.Plan = rotatePlan(layout.Plan, angle-original.Rotation)
		layout.Revision = a.saved.Config.Revision
	}
}

func (a *Agent) finishRotationLocked(w http.ResponseWriter, r *http.Request, owner, id string, confirm bool) {
	trial := a.trial
	if trial == nil || trial.Owner != owner || trial.ID != id || !time.Now().Before(trial.Until) {
		fail(w, 409, "TRIAL_EXPIRED")
		return
	}
	parent, ok := outputTarget(a.status.Displays, trial.Original.Connector, trial.Original.EDIDHash)
	if !confirm || !ok || parent.Rotation != trial.Angle {
		if !a.rollbackRotationLocked(trial) {
			fail(w, 409, "ORIENTATION_RESTORE_FAILED")
			return
		}
		if confirm {
			fail(w, 409, "DISPLAY_CHANGED")
			return
		}
	} else {
		previous := a.saved
		a.recordRotationLocked(trial.Original, trial.Angle)
		a.saved.Recovery = nil
		if err := a.persistLocked(); err != nil {
			a.saved = previous
			a.rollbackRotationLocked(trial)
			fail(w, 500, "SAVE_FAILED")
			return
		}
		a.trial = nil
		a.publishLocked()
	}
	reply(w, 200, a.clientSnapshotLocked(owner, r))
}

func (a *Agent) restoreScreenDirections() {
	if a.rotateScreen == nil {
		return
	}
	// The persisted grid is already expressed in the saved orientation. Do not
	// interpret replaying that orientation on launch as a new layout edit.
	a.mu.Lock()
	a.restoringDirections = true
	var recovery *rotationRecovery
	if a.saved.Recovery != nil {
		copyRec := *a.saved.Recovery
		copyRec.Siblings = slices.Clone(a.saved.Recovery.Siblings)
		recovery = &copyRec
	}
	directions := slices.Clone(a.saved.Config.Directions)
	a.mu.Unlock()
	defer func() { a.mu.Lock(); a.restoringDirections = false; a.mu.Unlock() }()
	if recovery != nil {
		if a.rotateAndProbe(recovery.Original, recovery.Original.Rotation, recovery.Siblings) != nil {
			return
		}
		a.mu.Lock()
		prev := a.saved.Recovery
		a.saved.Recovery = nil
		if err := a.persistLocked(); err != nil {
			a.saved.Recovery = prev
		}
		a.mu.Unlock()
	}
	for _, direction := range directions {
		a.mu.Lock()
		displays := slices.Clone(a.status.Displays)
		a.mu.Unlock()
		if parent, ok := outputTarget(displays, direction.Connector, direction.EDID); ok && parent.Rotation != direction.Angle {
			siblings := activeSiblings(displays, parent.Connector)
			if a.rotateAndProbe(parent, direction.Angle, siblings) != nil {
				_ = a.rotateAndProbe(parent, parent.Rotation, siblings)
			}
		}
	}
}
