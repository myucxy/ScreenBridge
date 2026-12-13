package main

import (
	"context"
	"errors"
	"math"
	"net/http"
	"os/exec"
	"reflect"
	"slices"
	"strconv"
	"strings"
	"time"
)

type splitSlot struct {
	ID       int  `json:"id"`
	Column   int  `json:"column"`
	Row      int  `json:"row"`
	Columns  int  `json:"columns"`
	Rows     int  `json:"rows"`
	Selected bool `json:"selected"`
}

// The original v4 split player starts the complete selection as one unit.
const legacySplitLimit = 2
const splitMaxAxis = 8
const splitMaxSlots = splitMaxAxis * splitMaxAxis
const desktopSplitBitrate = 32000

// Published regions are independent. Count actual playback workers, then apply
// the aggregate bitrate and pixel checks at claim time, not at publication.
func (a *Agent) regionCapacity() int {
	_, _, budget, _ := a.splitLimits()
	if budget <= 0 {
		budget = desktopSplitBitrate
	}
	limit := min(splitMaxSlots, budget/8000)
	if a.androidPlayback != nil {
		workers := 1
		if a.androidPlayback.secondary != nil {
			workers++
		}
		if len(a.status.Displays) == 1 && a.status.Displays[0].DecoderSlots > 0 {
			workers = min(workers, a.status.Displays[0].DecoderSlots)
		}
		limit = min(limit, workers)
	} else if a.platformPlayer == "" {
		hw := a.effectiveHardwareProfile()
		if hw.LegacyIntelXorg || !hw.HardwareDecode {
			limit = min(limit, 2)
		}
	}
	return limit
}

func (a *Agent) publishedPreview(plan splitPlan, mode Mode) (splitPreview, error) {
	preview, err := a.playbackSplitPreview(plan, mode)
	if err != nil {
		return preview, err
	}
	_, _, _, pixels := a.splitLimits()
	preview.BudgetFits = a.regionCapacity() > 0
	for _, region := range preview.Regions {
		if region.Selected && int64(region.Width)*int64(region.Height)*int64(splitFrameCount(splitFrameRate(plan, mode))) > pixels {
			preview.BudgetFits = false
		}
	}
	return preview, nil
}

func (a *Agent) supportsSplitPlayback() bool {
	if a.androidPlayback != nil {
		return a.androidPlayback.secondary != nil
	}
	return (a.desktopSplitPlayer != "" && a.desktopSplitPlayer == a.outputPlayer() ||
		a.platformPlayer != "" && a.platformRegionPlacement && a.platformWindowMode != "windowed") && a.supportsOutputSessions()
}

func supportsX11Regions(player string) bool {
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	result, err := exec.CommandContext(ctx, player, "--screenbridge-region-version").Output()
	return err == nil && strings.TrimSpace(string(result)) == "screenbridge-x11-region 1"
}

func supportsX11FirstFrame(player string) bool {
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	result, err := exec.CommandContext(ctx, player, "--screenbridge-first-frame-version").Output()
	return err == nil && strings.TrimSpace(string(result)) == "screenbridge-x11-first-frame 1"
}

// Use the active display topology as the upper bound for independent regions.
// Decoder throughput on legacy and software-only X11 is still constrained by
// the hardware profile, independently of the size of the attached monitor.
func (a *Agent) desktopPanelPixels() int64 {
	var total int64
	for _, d := range a.status.Displays {
		m := d.Current
		if !d.Active || d.Parent != "" || d.LinkBad || m.Width <= 0 || m.Height <= 0 || m.Rate < 24 {
			continue
		}
		total += int64(m.Width) * int64(m.Height) * int64(min(75, splitFrameCount(m.Rate)))
	}
	if a.platformPlayer == "" {
		hw := a.effectiveHardwareProfile()
		if hw.LegacyIntelXorg || !hw.HardwareDecode {
			total = min(total, legacyDecodePixelLimit)
		}
	}
	return total
}

func (a *Agent) splitLimits() (width, height, budget int, pixelsPerSecond int64) {
	switch {
	case a.androidPlayback != nil:
		// Recompute on every admission from the active, decoder-negotiated mode.
		// Regions share one surface, so their total workload cannot exceed its
		// area times the negotiated frame rate. Do not assume a panel aspect ratio.
		if len(a.status.Displays) != 1 || !a.status.Displays[0].Active {
			return 0, 0, androidBitrateBudget, 0
		}
		m := a.status.Displays[0].Current
		if !androidVideoSize(m.Width, m.Height) || m.Rate < 24 {
			return 0, 0, androidBitrateBudget, 0
		}
		fps := min(androidPlayerMaxFPS, splitFrameCount(m.Rate))
		return m.Width, m.Height, androidBitrateBudget, int64(m.Width) * int64(m.Height) * int64(fps)
	case a.platformPlayer != "":
		return 3840, 2160, desktopSplitBitrate, a.desktopPanelPixels()
	default:
		return 3840, 2160, a.effectiveHardwareProfile().MaxBitrateKbps, a.desktopPanelPixels()
	}
}

func (a *Agent) playbackSplitPreview(plan splitPlan, mode Mode) (splitPreview, error) {
	width, height, budget, pixelBudget := a.splitLimits()
	if a.androidPlayback != nil && mode.Width == height && mode.Height == width {
		width, height = height, width
	}
	result, err := calculateSplit(plan, mode, a.status.Generation, budget)
	if err != nil {
		return result, err
	}
	rate := splitFrameRate(plan, mode)
	var pixels int64
	selected := 0
	for i := range result.Regions {
		r := &result.Regions[i]
		r.ModeSupported = r.ModeSupported && max(r.Width, r.Height) <= max(width, height) && min(r.Width, r.Height) <= min(width, height)
		if a.androidPlayback != nil {
			r.ModeSupported = r.ModeSupported && androidVideoSize(r.Width, r.Height)
		}
		if r.Selected {
			selected++
			pixels += int64(r.Width) * int64(r.Height) * int64(splitFrameCount(rate))
		}
	}
	result.BudgetFits = result.BudgetFits && selected <= legacySplitLimit && pixels <= pixelBudget
	return result, nil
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
	computed, err := a.playbackSplitPreview(plan, parent.Current)
	if err != nil || !computed.BudgetFits {
		return nil
	}
	var outputs []Display
	for _, region := range computed.Regions {
		if !region.Selected {
			continue
		}
		if !region.ModeSupported {
			return nil
		}
		mode := Mode{region.Width, region.Height, splitFrameRate(plan, parent.Current)}
		outputs = append(outputs, Display{Connector: parent.Connector + "~" + strconv.Itoa(region.ID), Parent: parent.Connector,
			WidthMM:  int(math.Round(float64(parent.WidthMM) * float64(region.Width) / float64(parent.Current.Width))),
			HeightMM: int(math.Round(float64(parent.HeightMM) * float64(region.Height) / float64(parent.Current.Height))),
			EDIDHash: parent.EDIDHash, Current: mode, Modes: []Mode{mode}, X: region.X, Y: region.Y, Active: true, Number: region.ID, SharedEDID: true})
	}
	return outputs
}

// Protocol coordinates are relative to the parent. Only the desktop player sees the desktop origin.
func splitDesktopPlacement(displays []Display, region Display) (Display, Display, bool) {
	parent, ok := outputTarget(displays, region.Parent, region.EDIDHash)
	if !ok || region.X < 0 || region.Y < 0 || region.Current.Width <= 0 || region.Current.Height <= 0 ||
		region.Current.Width > parent.Current.Width-region.X || region.Current.Height > parent.Current.Height-region.Y {
		return Display{}, Display{}, false
	}
	region.X += parent.X
	region.Y += parent.Y
	return parent, region, true
}

func (a *Agent) resolveOutput(displays []Display, owner, connector, edid string) (Display, bool) {
	if a.activeLayoutForLocked(displays, connector) != nil || a.trial != nil && a.trial.Original.Connector == connector {
		return Display{}, false
	}
	for _, layout := range a.saved.Config.Layouts {
		if !strings.HasPrefix(connector, layout.Plan.Connector+"~") {
			continue
		}
		claim, ok := a.claims[connector]
		if !ok || claim.Owner != owner || a.trial != nil && a.trial.Original.Connector == layout.Plan.Connector {
			return Display{}, false
		}
		region, valid := outputTarget(layout.displays(displays), connector, edid)
		return region, valid && region.RegionID == claim.RegionID
	}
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
	if a.trial != nil || len(a.saved.Config.Layouts) > 0 {
		fail(w, 409, "LAYOUT_IN_USE")
		return
	}
	if in.Plan != nil && !a.supportsSplitPlayback() {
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
	if in.Plan != nil && a.androidPlayback != nil && a.hasOtherLeaseLocked(owner) || a.splitOwner != "" && a.splitOwner != owner {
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
		if a.proc != nil || a.isConnectorBusyByCastLocked(parent.Connector) {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		if existing := a.outputs[parent.Connector]; existing != nil && existing.owner != owner && (existing.cancel != nil || existing.covered) {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		if sleep := a.sleepingOutputs[parent.Connector]; sleep != nil && sleep.Owner != owner {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		preview, err := a.playbackSplitPreview(*in.Plan, parent.Current)
		if err != nil {
			fail(w, 422, "INVALID_REQUEST")
			return
		}
		selected := 0
		var pixels int64
		fps := splitFrameCount(splitFrameRate(*in.Plan, parent.Current))
		for _, region := range preview.Regions {
			if !region.Selected {
				continue
			}
			selected++
			pixels += int64(region.Width) * int64(region.Height) * int64(fps)
			if !region.ModeSupported {
				fail(w, 422, "MODE_UNSUPPORTED")
				return
			}
		}
		if selected == 0 {
			fail(w, 422, "INVALID_REQUEST")
			return
		}
		_, _, budget, pixelBudget := a.splitLimits()
		bitrate := preview.MinimumBitrate
		for _, session := range a.outputs {
			if session != nil && session.owner != owner && session.cancel != nil && session.Profile != nil {
				selected++
				bitrate += session.Profile.Bitrate
				pixels += int64(session.Profile.Width) * int64(session.Profile.Height) * int64(session.Profile.FPS)
			}
		}
		if code := regionLimitError(selected, legacySplitLimit, pixels, pixelBudget, budget > 0 && bitrate > budget); code != "" {
			fail(w, 409, code)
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
	if length < 2 || length > 32768 || len(weights) < 1 || len(weights) > splitMaxAxis {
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

func splitFrameRate(plan splitPlan, mode Mode) float64 {
	if plan.PlaybackFPS != 0 {
		return min(mode.Rate, float64(plan.PlaybackFPS))
	}
	return mode.Rate
}

func splitFrameCount(rate float64) int {
	fps := int(math.Round(rate))
	if fps == 59 && math.Abs(rate-59) <= .2 {
		return 60
	}
	return fps
}

func splitModeSupported(width, height int, rate float64) bool {
	fps := splitFrameCount(rate)
	longSide, shortSide := max(width, height), min(width, height)
	return width >= 640 && height >= 480 && longSide <= 3840 && shortSide <= 2160 &&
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
	if err != nil || len(plan.Slots) < 1 || len(plan.Slots) > splitMaxSlots {
		return splitPreview{}, errInvalidSplit
	}
	cols, rows := len(x)-1, len(y)-1
	var used [splitMaxAxis][splitMaxAxis]bool
	var ids [splitMaxSlots + 1]bool
	rate := splitFrameRate(plan, mode)
	result := splitPreview{DisplayGeneration: generation, ParentWidth: mode.Width, ParentHeight: mode.Height,
		RefreshRate: mode.Rate, Budget: budget, Regions: make([]splitRegion, 0, len(plan.Slots))}
	for _, s := range plan.Slots {
		if s.ID < 1 || s.ID > splitMaxSlots || ids[s.ID] || s.Column < 0 || s.Row < 0 || s.Columns < 1 || s.Rows < 1 ||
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
		result.Regions = append(result.Regions, splitRegion{s.ID, x[s.Column], y[s.Row], width, height, s.Selected, splitModeSupported(width, height, rate)})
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
	var result splitPreview
	var err error
	if a.supportsSplitPlayback() {
		result, err = a.playbackSplitPreview(in.Plan, parent.Current)
	} else {
		_, _, budget, _ := a.splitLimits()
		result, err = calculateSplit(in.Plan, parent.Current, a.status.Generation, budget)
	}
	if err != nil {
		fail(w, 422, "INVALID_REQUEST")
		return
	}
	reply(w, 200, result)
}
