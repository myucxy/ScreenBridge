package main

import (
	"errors"
	"math"
	"net/http"
	"reflect"
	"slices"
	"strconv"
)

type splitSlot struct {
	ID       int  `json:"id"`
	Column   int  `json:"column"`
	Row      int  `json:"row"`
	Columns  int  `json:"columns"`
	Rows     int  `json:"rows"`
	Selected bool `json:"selected"`
}

func (a *Agent) logicalSplitDisplays(displays []Display) []Display {
	if a.splitPlan == nil {
		return nil
	}
	plan := *a.splitPlan
	parent, ok := outputTarget(displays, plan.Connector, plan.EDID)
	if !ok {
		return nil
	}
	computed, err := calculateSplit(plan, parent.Current, a.status.Generation, androidBitrateBudget)
	if err != nil || !computed.BudgetFits {
		return nil
	}
	var outputs []Display
	for _, region := range computed.Regions {
		if !region.Selected {
			continue
		}
		if !region.ModeSupported || region.Width > 1920 || region.Height > 1920 {
			return nil
		}
		mode := Mode{region.Width, region.Height, parent.Current.Rate}
		if plan.PlaybackFPS != 0 {
			mode.Rate = min(mode.Rate, float64(plan.PlaybackFPS))
		}
		outputs = append(outputs, Display{Connector: parent.Connector + "~" + strconv.Itoa(region.ID), Parent: parent.Connector,
			WidthMM:  int(math.Round(float64(parent.WidthMM) * float64(region.Width) / float64(parent.Current.Width))),
			HeightMM: int(math.Round(float64(parent.HeightMM) * float64(region.Height) / float64(parent.Current.Height))),
			EDIDHash: parent.EDIDHash, Current: mode, Modes: []Mode{mode}, X: region.X, Y: region.Y, Active: true, Number: region.ID, SharedEDID: true})
	}
	return outputs
}

func (a *Agent) resolveOutput(displays []Display, owner, connector, edid string) (Display, bool) {
	if a.splitPlan != nil {
		if connector == a.splitPlan.Connector {
			return Display{}, false
		}
		if owner == a.splitOwner {
			if logical, ok := outputTarget(a.logicalSplitDisplays(displays), connector, edid); ok {
				return logical, true
			}
		}
	}
	return outputTarget(displays, connector, edid)
}

func (a *Agent) handleSplitApply(w http.ResponseWriter, r *http.Request) {
	var in struct {
		Generation uint64     `json:"display_generation"`
		Plan       *splitPlan `json:"plan"`
	}
	if !readJSON(w, r, &in) {
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if !a.allowControlLocked(w, r, false, false) {
		return
	}
	owner, _ := a.authenticateLocked(r)
	if a.androidPlayback == nil || a.androidPlayback.secondary == nil {
		fail(w, 501, "PLAYBACK_UNAVAILABLE")
		return
	}
	if in.Plan != nil && !a.supportsOutputSessions() {
		fail(w, 409, "PLAYBACK_UNAVAILABLE")
		return
	}
	if a.rejectSleepingStreamLocked(w, owner) {
		return
	}
	if in.Generation != a.status.Generation {
		fail(w, 409, "DISPLAY_CHANGED")
		return
	}
	if a.hasOtherLeaseLocked(owner) || (a.splitOwner != "" && a.splitOwner != owner) {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	if reflect.DeepEqual(a.splitPlan, in.Plan) {
		reply(w, 200, a.statusForRequestLocked(owner, a.isSharedRequest(r)))
		return
	}
	if in.Plan != nil {
		parent, ok := outputTarget(a.status.Displays, in.Plan.Connector, in.Plan.EDID)
		if !ok {
			fail(w, 409, "DISPLAY_CHANGED")
			return
		}
		preview, err := calculateSplit(*in.Plan, parent.Current, a.status.Generation, androidBitrateBudget)
		if err != nil {
			fail(w, 422, "INVALID_REQUEST")
			return
		}
		selected := 0
		for _, region := range preview.Regions {
			if !region.Selected {
				continue
			}
			selected++
			if !region.ModeSupported || region.Width > 1920 || region.Height > 1920 {
				fail(w, 422, "MODE_UNSUPPORTED")
				return
			}
		}
		if selected == 0 || selected > 2 || !preview.BudgetFits {
			fail(w, 409, "OUTPUT_BUDGET_EXCEEDED")
			return
		}
	}
	a.clearOwnerOutputsLocked(owner)
	a.wakeOwnerOutputsLocked(owner)
	a.splitPlan = in.Plan
	a.status.Generation++
	a.splitOwner = ""
	if in.Plan != nil {
		a.splitOwner = owner
	}
	a.publishLocked()
	reply(w, 200, a.statusForRequestLocked(owner, a.isSharedRequest(r)))
}

type splitPlan struct {
	Connector     string      `json:"connector"`
	EDID          string      `json:"edid"`
	ColumnWeights []int       `json:"column_weights"`
	RowWeights    []int       `json:"row_weights"`
	Slots         []splitSlot `json:"slots"`
	PlaybackFPS   int         `json:"playback_fps,omitempty"`
}

type splitRegion struct {
	ID            int  `json:"id"`
	X             int  `json:"x"`
	Y             int  `json:"y"`
	Width         int  `json:"width"`
	Height        int  `json:"height"`
	Selected      bool `json:"selected"`
	ModeSupported bool `json:"mode_supported"`
}

type splitPreview struct {
	DisplayGeneration uint64        `json:"display_generation"`
	ParentWidth       int           `json:"parent_width"`
	ParentHeight      int           `json:"parent_height"`
	RefreshRate       float64       `json:"refresh_rate"`
	Regions           []splitRegion `json:"regions"`
	MinimumBitrate    int           `json:"minimum_bitrate_kbps"`
	Budget            int           `json:"budget_kbps"`
	BudgetFits        bool          `json:"budget_fits"`
}

var errInvalidSplit = errors.New("invalid split layout")

// Edges are relative to the parent output; shared even boundaries avoid independent rounding gaps.
func splitEdges(length int, weights []int) ([]int, error) {
	if length < 2 || length > 32768 || len(weights) < 1 || len(weights) > 3 {
		return nil, errInvalidSplit
	}
	var total, soFar int64
	for _, weight := range weights {
		if weight < 1 || weight > 32768 {
			return nil, errInvalidSplit
		}
		total += int64(weight)
	}
	usable := length - length%2
	edges := make([]int, len(weights)+1)
	edges[len(weights)] = usable
	for i := 1; i < len(weights); i++ {
		soFar += int64(weights[i-1])
		numerator, divisor := int64(usable)*soFar, 2*total
		units := numerator / divisor
		if 2*(numerator%divisor) > divisor {
			units++
		}
		edges[i] = int(2 * units)
	}
	for i := 1; i < len(edges); i++ {
		if edges[i] <= edges[i-1] {
			return nil, errInvalidSplit
		}
	}
	return edges, nil
}

func splitModeSupported(width, height int, rate float64) bool {
	fps := int(math.Round(rate))
	if fps == 59 && math.Abs(rate-59) <= .2 {
		fps = 60
	}
	return width >= 640 && width <= 3840 && height >= 480 && height <= 2160 &&
		width%2 == 0 && height%2 == 0 && fps >= 24 && fps <= 75
}

func calculateSplit(plan splitPlan, mode Mode, generation uint64, budget int) (splitPreview, error) {
	if plan.PlaybackFPS != 0 && plan.PlaybackFPS != 30 && plan.PlaybackFPS != 45 && plan.PlaybackFPS != 60 {
		return splitPreview{}, errInvalidSplit
	}
	x, err := splitEdges(mode.Width, plan.ColumnWeights)
	if err != nil {
		return splitPreview{}, err
	}
	y, err := splitEdges(mode.Height, plan.RowWeights)
	if err != nil || len(plan.Slots) < 1 || len(plan.Slots) > 9 {
		return splitPreview{}, errInvalidSplit
	}
	cols, rows := len(x)-1, len(y)-1
	var used [3][3]bool
	var ids [10]bool
	result := splitPreview{DisplayGeneration: generation, ParentWidth: mode.Width, ParentHeight: mode.Height,
		RefreshRate: mode.Rate, Budget: budget, Regions: make([]splitRegion, 0, len(plan.Slots))}
	for _, s := range plan.Slots {
		if s.ID < 1 || s.ID > 9 || ids[s.ID] || s.Column < 0 || s.Row < 0 || s.Columns < 1 || s.Rows < 1 ||
			s.Column >= cols || s.Row >= rows || s.Columns > cols-s.Column || s.Rows > rows-s.Row {
			return splitPreview{}, errInvalidSplit
		}
		ids[s.ID] = true
		for row := s.Row; row < s.Row+s.Rows; row++ {
			for col := s.Column; col < s.Column+s.Columns; col++ {
				if used[row][col] {
					return splitPreview{}, errInvalidSplit
				}
				used[row][col] = true
			}
		}
		width := x[s.Column+s.Columns] - x[s.Column]
		height := y[s.Row+s.Rows] - y[s.Row]
		result.Regions = append(result.Regions, splitRegion{s.ID, x[s.Column], y[s.Row], width, height, s.Selected, splitModeSupported(width, height, mode.Rate)})
		if s.Selected {
			result.MinimumBitrate += 8000
		}
	}
	for row := 0; row < rows; row++ {
		for col := 0; col < cols; col++ {
			if !used[row][col] {
				return splitPreview{}, errInvalidSplit
			}
		}
	}
	slices.SortFunc(result.Regions, func(a, b splitRegion) int { return a.ID - b.ID })
	result.BudgetFits = budget == 0 || result.MinimumBitrate <= budget
	return result, nil
}

// The preview endpoint never claims an output or changes its display mode. Playback has a separate capability.
func (a *Agent) handleSplitPreview(w http.ResponseWriter, r *http.Request) {
	var in struct {
		Generation uint64    `json:"display_generation"`
		Plan       splitPlan `json:"plan"`
	}
	if !readJSON(w, r, &in) {
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if !a.auth(r) {
		fail(w, 401, "AUTH_EXPIRED")
		return
	}
	if in.Generation != a.status.Generation {
		fail(w, 409, "DISPLAY_CHANGED")
		return
	}
	var parent *Display
	for index := range a.status.Displays {
		display := &a.status.Displays[index]
		if display.Connector != in.Plan.Connector || display.EDIDHash != in.Plan.EDID || !display.Active || display.LinkBad {
			continue
		}
		if parent != nil {
			fail(w, 409, "DISPLAY_CHANGED")
			return
		}
		parent = display
	}
	if parent == nil {
		fail(w, 409, "DISPLAY_CHANGED")
		return
	}
	budget := 0 // Windows has no measured split decoder budget yet.
	if !a.controlOnly {
		budget = a.effectiveHardwareProfile().MaxBitrateKbps
	} else if a.androidPlayback != nil {
		budget = androidBitrateBudget
	}
	result, err := calculateSplit(in.Plan, parent.Current, a.status.Generation, budget)
	if err != nil {
		fail(w, 422, "INVALID_REQUEST")
		return
	}
	reply(w, 200, result)
}
