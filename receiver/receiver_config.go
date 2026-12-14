package main

import (
	"encoding/hex"
	"encoding/json"
	"maps"
	"math"
	"net/http"
	"slices"
	"strconv"
	"strings"
	"time"
	"unicode"
	"unicode/utf8"

	"wyse-receiver/internal/controlcore"
)

type receiverConfig struct {
	Epoch          string            `json:"epoch"`
	Revision       uint64            `json:"revision"`
	Name           string            `json:"name"`
	Layouts        []publishedLayout `json:"layouts"`
	Directions     []screenDirection `json:"directions"`
	Cursor         string            `json:"cursor,omitempty"`
	Rotating       string            `json:"rotating,omitempty"`
	CanRotate      bool              `json:"can_rotate,omitempty"`
	CanShare       bool              `json:"can_share,omitempty"`
	MaxGridAxis    int               `json:"max_grid_axis,omitempty"`
	RegionCapacity int               `json:"region_capacity,omitempty"`
	LayoutApproval bool              `json:"layout_approval,omitempty"`
	Changes        []layoutNotice    `json:"changes,omitempty"`
}

type publishedLayout struct {
	Private  bool           `json:"private,omitempty"`
	Plan     splitPlan      `json:"plan"`
	IDs      map[int]string `json:"ids"`
	Revision uint64         `json:"revision"`
}

type configEdit struct {
	Private     bool           `json:"private,omitempty"`
	Epoch       string         `json:"epoch"`
	Revision    uint64         `json:"revision"`
	Name        *string        `json:"name,omitempty"`
	IdleSeconds *int           `json:"idle_seconds,omitempty"`
	Generation  uint64         `json:"display_generation,omitempty"`
	Connector   string         `json:"connector,omitempty"`
	EDID        string         `json:"edid,omitempty"`
	Plan        *splitPlan     `json:"plan,omitempty"`
	Clear       bool           `json:"clear,omitempty"`
	Angle       *int           `json:"angle,omitempty"`
	TrialID     string         `json:"trial_id,omitempty"`
	Regions     []regionTarget `json:"regions,omitempty"`
	ChangeID    string         `json:"change_id,omitempty"`
	Decision    string         `json:"decision,omitempty"`
	Resume      []string       `json:"resume,omitempty"`
}

func configID() string { return hex.EncodeToString(controlcore.RandomBytes(16)) }
func configClient(request *http.Request) bool {
	return request.Header.Get("X-ScreenBridge-Config") == "5"
}

func (a *Agent) bumpConfigLocked() {
	if a.saved.Config.Epoch == "" {
		a.saved.Config.Epoch = configID()
	}
	a.saved.Config.Revision++
}

func (a *Agent) notifyConfigLocked() {
	a.expireLayoutChangesLocked(time.Now())
	if a.configRuntime == "" {
		a.configRuntime = configID()
	}
	if a.configChanged == nil {
		a.configChanged = make(chan struct{})
	}
	state := struct {
		Revision, Generation uint64
		Trial                string
		Outputs              []outputStatus
		Claims               map[string]regionClaim
		Paired               int
		Legacy               bool
		LayoutSequence       uint64
		ExclusiveLease       string
		SharedLeases         int
		HasRecovery          bool
		PowerState           string
		Sleeping             []string
	}{
		a.saved.Config.Revision, a.status.Generation, "", a.outputSnapshotLocked(), a.claims, len(a.saved.Paired), a.saved.TokenHash != "", a.layoutSequence,
		a.lease.Owner, len(a.leases), a.saved.Recovery != nil, a.power.state, a.sleepingConnectorsLocked()}
	if a.trial != nil {
		state.Trial = a.trial.ID
	}
	encoded, _ := json.Marshal(state)
	if a.configLast != string(encoded) {
		a.configLast = string(encoded)
		a.configSequence++
		close(a.configChanged)
		a.configChanged = make(chan struct{})
	}
}

func (a *Agent) cursorLocked() string {
	return a.configRuntime + "-" + strconv.FormatUint(a.configSequence, 10)
}

func (a *Agent) layoutForLocked(connector string) *publishedLayout {
	for index := range a.saved.Config.Layouts {
		if a.saved.Config.Layouts[index].Plan.Connector == connector {
			return &a.saved.Config.Layouts[index]
		}
	}
	return nil
}

func (a *Agent) activeLayoutForLocked(displays []Display, connector string) *publishedLayout {
	layout := a.layoutForLocked(connector)
	if layout == nil || len(layout.displays(displays)) == 0 {
		return nil
	}
	return layout
}

func (layout publishedLayout) displays(displays []Display) []Display {
	parent, ok := outputTarget(displays, layout.Plan.Connector, layout.Plan.EDID)
	if !ok {
		return nil
	}
	preview, err := calculateSplit(layout.Plan, parent.Current, 0, 0)
	if err != nil {
		return nil
	}
	var result []Display
	for _, region := range preview.Regions {
		if !region.Selected {
			continue
		}
		if !region.ModeSupported || layout.IDs[region.ID] == "" {
			return nil
		}
		mode := Mode{region.Width, region.Height, splitFrameRate(layout.Plan, parent.Current)}
		result = append(result, Display{Connector: parent.Connector + "~" + strconv.Itoa(region.ID), Parent: parent.Connector, RegionID: layout.IDs[region.ID], Number: region.ID,
			WidthMM: int(math.Round(float64(parent.WidthMM) * float64(region.Width) / float64(parent.Current.Width))), HeightMM: int(math.Round(float64(parent.HeightMM) * float64(region.Height) / float64(parent.Current.Height))),
			EDIDHash: parent.EDIDHash, SharedEDID: true, Current: mode, Modes: []Mode{mode}, X: region.X, Y: region.Y, Active: true, Rotation: parent.Rotation})
	}
	return result
}

func (a *Agent) parentPlayingLocked(parent string) bool {
	for _, session := range a.outputs {
		if session.display.Parent == parent && (session.cancel != nil || session.covered) {
			return true
		}
	}
	for _, sleep := range a.sleepingOutputs {
		if sleep.Display.Parent == parent {
			return true
		}
	}
	return false
}

func (a *Agent) parentBusyLocked(parent string) bool {
	if a.proc != nil || a.isConnectorBusyByCastLocked(parent) || a.parentPlayingLocked(parent) || a.sleepingOutputs[parent] != nil || a.restoringPanelLocked(parent) {
		return true
	}
	if session := a.outputs[parent]; session != nil && (session.cancel != nil || session.covered) {
		return true
	}
	for _, claim := range a.claims {
		if claim.Parent == parent {
			return true
		}
	}
	return false
}

func (a *Agent) clientSnapshotLocked(owner string, request *http.Request) Status {
	if !configClient(request) {
		return a.statusForRequestLocked(owner, a.isSharedRequest(request))
	}
	a.expireClaimsLocked(time.Now())
	a.notifyConfigLocked()
	status := a.projectStatusLocked(owner, a.isSharedRequest(request), true)
	config := a.saved.Config
	config.Cursor = a.cursorLocked()
	config.CanRotate = a.rotateScreen != nil
	config.CanShare = a.supportsSplitPlayback()
	config.LayoutApproval = config.CanShare
	if config.CanShare {
		config.RegionCapacity = a.regionCapacity()
	}
	config.Changes = a.layoutNoticesLocked(owner)
	config.MaxGridAxis = splitMaxAxis
	if a.saved.Recovery != nil && a.trial == nil {
		config.CanRotate = false
	}
	if a.trial != nil {
		config.Rotating = a.trial.Original.Connector
	}
	status.Config = &config
	for _, d := range status.Displays {
		if a.activeLayoutForLocked(status.Displays, d.Connector) != nil {
			continue
		}
		// An exclusive Android stream hides its session details. Still expose the
		// busy parent so another paired PC can ask for a change, not apply it.
		if a.reservedForOtherLocked(d.Connector, owner) || a.lease.Owner != "" && a.lease.Owner != owner && a.parentBusyLocked(d.Connector) {
			status.Outputs = append(status.Outputs, outputStatus{Connector: d.Connector, State: "in_use", Occupied: true})
		}
	}
	for _, layout := range config.Layouts {
		if config.Rotating == layout.Plan.Connector {
			continue
		}
		for _, display := range layout.displays(status.Displays) {
			status.Published = append(status.Published, display)
			if claim, found := a.claims[display.Connector]; found && claim.Owner == owner && !slices.ContainsFunc(status.Outputs, func(o outputStatus) bool { return o.Connector == display.Connector }) {
				status.Outputs = append(status.Outputs, outputStatus{Connector: display.Connector, State: "reserved"})
			}
			if claim, found := a.claims[display.Connector]; found && claim.Owner != owner || a.privateForOther(layout.Plan.Connector, owner) || a.reservedForOtherLocked(display.Connector, owner) {
				status.Outputs = slices.DeleteFunc(slices.Clone(status.Outputs), func(output outputStatus) bool { return output.Connector == display.Connector })
				status.Outputs = append(status.Outputs, outputStatus{Connector: display.Connector, State: "in_use", Occupied: true})
			}
		}
	}
	slices.SortFunc(status.Outputs, func(left, right outputStatus) int { return strings.Compare(left.Connector, right.Connector) })
	if len(status.Published) > 0 && a.lease.Owner == "" && a.leases[owner] == nil {
		available := false
		for _, display := range append(slices.Clone(status.Displays), status.Published...) {
			if display.Active && a.activeLayoutForLocked(status.Displays, display.Connector) == nil && !slices.ContainsFunc(status.Outputs, func(output outputStatus) bool { return output.Connector == display.Connector && output.Occupied }) {
				available = true
				break
			}
		}
		if !available {
			status.Usage = "busy"
		} else if len(a.leases) > 0 {
			status.Usage = "shared"
		}
	}
	return status
}

func (a *Agent) handleReceiverConfig(w http.ResponseWriter, r *http.Request, route string) {
	var edit configEdit
	if r.Method != http.MethodGet && !readJSON(w, r, &edit) {
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	owner, _ := a.authenticateLocked(r)
	if owner == "" {
		fail(w, 401, "AUTH_EXPIRED")
		return
	}
	if !configClient(r) {
		fail(w, 400, "INVALID_REQUEST")
		return
	}
	a.expireLeaseLocked(time.Now())
	a.expireClaimsLocked(time.Now())
	if r.Method == http.MethodGet {
		a.notifyConfigLocked()
		if route == "GET /v5/changes" && r.URL.Query().Get("after") == a.cursorLocked() {
			changed := a.configChanged
			a.mu.Unlock()
			select {
			case <-r.Context().Done():
			case <-changed:
			case <-time.After(12 * time.Second):
			}
			a.mu.Lock()
			if r.Context().Err() != nil {
				return
			}
			if current, _ := a.authenticateLocked(r); current != owner {
				fail(w, 401, "AUTH_EXPIRED")
				return
			}
		}
		if route == "GET /v5/changes" && r.URL.Query().Get("after") == a.cursorLocked() {
			reply(w, 200, map[string]string{"cursor": a.cursorLocked()})
			return
		}
		reply(w, 200, a.clientSnapshotLocked(owner, r))
		return
	}
	if a.updating {
		fail(w, 409, "UPDATE_IN_PROGRESS")
		return
	}
	resOwner := a.activeResumeOwnerLocked(time.Now())
	blockedByResume := resOwner != "" && resOwner != owner
	if route == "POST /v5/layout/change" {
		if blockedByResume && edit.Decision != "reject" && edit.Decision != "cancel" {
			fail(w, 409, "RECEIVER_IN_USE")
			return
		}
		a.handleLayoutChangeLocked(w, r, owner, edit)
		return
	}
	if strings.HasPrefix(route, "POST /v5/regions/") {
		if !a.allowControlLocked(w, r, false, false) {
			return
		}
		a.changeClaimsLocked(w, r, owner, edit, route == "POST /v5/regions/release")
		return
	}
	if route == "POST /v5/screens/confirm" || route == "POST /v5/screens/revert" {
		a.finishRotationLocked(w, r, owner, edit.TrialID, route == "POST /v5/screens/confirm")
		return
	}
	if edit.Epoch != a.saved.Config.Epoch || edit.Revision != a.saved.Config.Revision {
		fail(w, 409, "CONFIG_CHANGED")
		return
	}
	if route == "POST /v5/screens/trial" {
		if blockedByResume {
			fail(w, 409, "RECEIVER_IN_USE")
			return
		}
		a.startRotationLocked(w, r, owner, edit)
		return
	}
	if blockedByResume && (edit.IdleSeconds != nil || edit.Plan != nil || edit.Clear) {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	if code := a.applyConfigLocked(owner, edit); code != "" {
		a.failAdmissionLocked(w, code)
		return
	}
	reply(w, 200, a.clientSnapshotLocked(owner, r))
}

func (a *Agent) privateForOther(connector, owner string) bool {
	return a.saved.PrivateLayouts[connector] != "" && a.saved.PrivateLayouts[connector] != owner
}

func (a *Agent) applyConfigLocked(owner string, edit configEdit) string {
	return a.commitConfigLocked(owner, edit, nil)
}

func (a *Agent) commitConfigLocked(owner string, edit configEdit, approved *layoutChange) string {
	previous := a.saved
	next := previous.Config
	if edit.Name == nil && edit.IdleSeconds == nil && edit.Plan == nil && !edit.Clear {
		return "INVALID_REQUEST"
	}
	if edit.Name != nil {
		name := strings.TrimSpace(*edit.Name)
		if utf8.RuneCountInString(name) > 40 || strings.IndexFunc(name, func(value rune) bool { return unicode.IsControl(value) || unicode.In(value, unicode.Cf) }) >= 0 {
			return "INVALID_REQUEST"
		}
		next.Name = name
	}
	if edit.IdleSeconds != nil {
		if a.hasOtherLeaseLocked(owner) {
			return "RECEIVER_IN_USE"
		}
		if !supportedIdle(*edit.IdleSeconds) {
			return "INVALID_IDLE_TIMEOUT"
		}
		if a.power.state == "" || a.power.state == "unsupported" {
			return "POWER_UNAVAILABLE"
		}
	}
	layoutChange := edit.Plan != nil || edit.Clear
	if layoutChange {
		if a.trial != nil || approved == nil && (a.splitPlan != nil || a.parentBusyLocked(edit.Connector) || a.lease.Owner != "" && a.lease.Owner != owner) || a.privateForOther(edit.Connector, owner) {
			return "LAYOUT_IN_USE"
		}
		parent, ok := outputTarget(a.status.Displays, edit.Connector, edit.EDID)
		if !ok || edit.Generation != a.status.Generation {
			return "DISPLAY_CHANGED"
		}
		old := a.layoutForLocked(edit.Connector)
		next.Layouts = slices.DeleteFunc(slices.Clone(next.Layouts), func(item publishedLayout) bool { return item.Plan.Connector == edit.Connector })
		if edit.Plan != nil {
			plan := *edit.Plan
			if edit.Clear || plan.Connector != parent.Connector || plan.EDID != parent.EDIDHash || len(plan.Slots) < 2 || strings.Contains(parent.Connector, "~") {
				return "INVALID_REQUEST"
			}
			if !a.supportsSplitPlayback() {
				return "PLAYBACK_UNAVAILABLE"
			}
			preview, err := a.publishedPreview(plan, parent.Current)
			if err != nil || preview.MinimumBitrate == 0 {
				return "INVALID_REQUEST"
			}
			if slices.ContainsFunc(preview.Regions, func(region splitRegion) bool { return region.Selected && !region.ModeSupported }) {
				return "MODE_UNSUPPORTED"
			}
			if !preview.BudgetFits {
				if a.regionCapacity() == 0 {
					return "OUTPUT_BUDGET_EXCEEDED"
				}
				return "OUTPUT_PIXEL_LIMIT"
			}
			layout := publishedLayout{Plan: plan, IDs: make(map[int]string), Revision: next.Revision + 1, Private: edit.Private}
			for _, slot := range plan.Slots {
				identity := configID()
				if old != nil && sameLayoutSlot(old.Plan, plan, slot) {
					identity = old.IDs[slot.ID]
				}
				layout.IDs[slot.ID] = identity
			}
			next.Layouts = append(next.Layouts, layout)
		}
		a.saved.PrivateLayouts = maps.Clone(previous.PrivateLayouts)
		delete(a.saved.PrivateLayouts, edit.Connector)
		if edit.Private && !edit.Clear {
			if a.saved.PrivateLayouts == nil {
				a.saved.PrivateLayouts = make(map[string]string)
			}
			a.saved.PrivateLayouts[edit.Connector] = owner
		}
	}
	a.saved.Config = next
	if edit.IdleSeconds != nil {
		a.saved.IdleSeconds = edit.IdleSeconds
	}
	a.bumpConfigLocked()
	if err := a.persistLocked(); err != nil {
		a.saved = previous
		return "SAVE_FAILED"
	}
	if layoutChange {
		a.status.Generation++
		if approved != nil {
			a.completeLayoutLocked(approved)
		} else {
			a.reconcileAndroidLeasesLocked(nil)
		}
	}
	a.updatePowerLocked()
	a.publishLocked()
	a.reconcileCastAsync()
	return ""
}
