package main

import (
	"encoding/binary"
	"time"
)

const (
	evSynType                 = 0
	synReportCode             = 0
	synDroppedCode            = 3
	evKeyType                 = 1
	keyPowerCode              = 116 // Linux KEY_POWER
	powerKeyOpenHold          = 600 * time.Millisecond
	powerKeyConfirm           = 700 * time.Millisecond
	powerKeyDoubleTap         = 450 * time.Millisecond
	powerKeyReleaseDebounce   = 80 * time.Millisecond
	powerMenuTimeout          = 5 * time.Second
	defaultPowerMenuSelection = 2 // "cancel" — safe default against accidental bumps
)

var powerMenuOptions = []string{"reboot", "poweroff", "cancel"}

// PowerMenuState is published in local.json so the standby UI renders the OSD overlay.
type PowerMenuState struct {
	Visible    bool     `json:"visible"`
	Selected   int      `json:"selected"`
	Options    []string `json:"options"`
	ExpiresAt  int64    `json:"expires_at,omitempty"`
	Generation uint64   `json:"generation,omitempty"`
}

// powerKeyEventResult describes the side-effect emitted by the pure power-key state machine.
type powerKeyEventResult struct {
	WakeScreen bool
	Action     string // "", "reboot", "poweroff"
	Menu       *PowerMenuState
	Changed    bool
}

type powerKeyStateMachine struct {
	pressed            bool
	pressedDev         string
	pressedAt          time.Time
	pressedIsDoubleTap bool
	lastReleaseAt      time.Time
	ignoredBounce      bool
	holdConsumed       bool // true once the current press already triggered open-menu
	pendingTap         bool // waiting to distinguish single-tap (switch) vs double-tap (confirm)
	pendingTapDev      string
	pendingTapGen      uint64
	pendingTapDeadline time.Time
	menuVisible        bool
	selected           int
	menuExpiresAt      time.Time
	generation         uint64
}

func (sm *powerKeyStateMachine) snapshot(now time.Time) *PowerMenuState {
	if !sm.menuVisible {
		return nil
	}
	if !sm.menuExpiresAt.IsZero() && !now.Before(sm.menuExpiresAt) {
		sm.clearMenu()
		return nil
	}
	return &PowerMenuState{
		Visible:    true,
		Selected:   sm.selected,
		Options:    append([]string(nil), powerMenuOptions...),
		ExpiresAt:  sm.menuExpiresAt.UnixMilli(),
		Generation: sm.generation,
	}
}

func (sm *powerKeyStateMachine) clearMenu() {
	sm.menuVisible = false
	sm.menuExpiresAt = time.Time{}
	sm.pendingTap = false
	sm.pendingTapDev = ""
	sm.pendingTapGen = 0
	sm.pendingTapDeadline = time.Time{}
	sm.pressedIsDoubleTap = false
}

func (sm *powerKeyStateMachine) openMenuAt(now time.Time) {
	sm.menuVisible = true
	sm.generation++
	sm.selected = defaultPowerMenuSelection
	sm.menuExpiresAt = now.Add(powerMenuTimeout)
	sm.pendingTap = false
	sm.pendingTapDev = ""
	sm.pendingTapGen = 0
	sm.pendingTapDeadline = time.Time{}
	sm.pressedIsDoubleTap = false
}

func (sm *powerKeyStateMachine) confirmSelection() powerKeyEventResult {
	chosen := powerMenuOptions[sm.selected]
	sm.clearMenu()
	res := powerKeyEventResult{Changed: true}
	if chosen == "reboot" || chosen == "poweroff" {
		res.Action = chosen
	}
	return res
}

// resolveDue settles any expired menu deadline or due pending single-tap BEFORE handling a new edge or tick.
func (sm *powerKeyStateMachine) resolveDue(now time.Time) powerKeyEventResult {
	if !sm.menuVisible {
		return powerKeyEventResult{}
	}
	// Resolve due single-tap first if the menu was still alive at pendingTapDeadline.
	if sm.pendingTap && !sm.pressed && !now.Before(sm.pendingTapDeadline) {
		if sm.menuExpiresAt.IsZero() || sm.pendingTapDeadline.Before(sm.menuExpiresAt) {
			sm.pendingTap = false
			sm.pendingTapDev = ""
			sm.pendingTapGen = 0
			sm.pendingTapDeadline = time.Time{}
			sm.selected = (sm.selected + 1) % len(powerMenuOptions)
			sm.menuExpiresAt = now.Add(powerMenuTimeout)
			return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
		}
	}
	if !sm.pressed && !sm.menuExpiresAt.IsZero() && !now.Before(sm.menuExpiresAt) {
		sm.clearMenu()
		return powerKeyEventResult{Menu: nil, Changed: true}
	}
	return powerKeyEventResult{}
}

func (sm *powerKeyStateMachine) OnPress(now time.Time, inStandby bool) powerKeyEventResult {
	return sm.OnPressDev("", now, inStandby)
}

func (sm *powerKeyStateMachine) OnPressDev(dev string, now time.Time, inStandby bool) powerKeyEventResult {
	_ = inStandby
	if sm.pressed {
		return powerKeyEventResult{}
	}
	// Resolve any expired menu or elapsed single-tap BEFORE evaluating the new press edge.
	due := sm.resolveDue(now)
	// Debounce contact bounce / dual-node duplicate edges measured from the previous RELEASE.
	if !sm.lastReleaseAt.IsZero() && now.Sub(sm.lastReleaseAt) < powerKeyReleaseDebounce {
		sm.ignoredBounce = true
		return due
	}
	sm.ignoredBounce = false
	sm.pressed = true
	sm.pressedDev = dev
	sm.pressedAt = now
	sm.holdConsumed = false
	sm.pressedIsDoubleTap = false
	if sm.menuVisible {
		// Arm double-tap ONLY if this second press comes from the SAME device & menu generation
		// within the double-tap window; actual confirmation happens strictly on complete release.
		if sm.pendingTap && sm.pendingTapDev == dev && sm.pendingTapGen == sm.generation && now.Before(sm.pendingTapDeadline) {
			sm.pendingTap = false
			sm.pendingTapDev = ""
			sm.pendingTapGen = 0
			sm.pendingTapDeadline = time.Time{}
			sm.pressedIsDoubleTap = true
			return due
		}
		sm.menuExpiresAt = now.Add(powerMenuTimeout)
		return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
	}
	return due
}

func (sm *powerKeyStateMachine) OnTick(now time.Time, inStandby bool) powerKeyEventResult {
	if due := sm.resolveDue(now); due.Changed {
		return due
	}
	// Open-menu (non-destructive) may respond on hold tick for immediate visual feedback on GPIO buttons.
	// Destructive confirmation NEVER runs on timer tick — it strictly requires a complete press->release pair.
	if sm.pressed && !sm.holdConsumed && !sm.menuVisible {
		if now.Sub(sm.pressedAt) >= powerKeyOpenHold {
			sm.holdConsumed = true
			sm.openMenuAt(now)
			return powerKeyEventResult{
				WakeScreen: inStandby,
				Menu:       sm.snapshot(now),
				Changed:    true,
			}
		}
	}
	return powerKeyEventResult{}
}

func (sm *powerKeyStateMachine) OnRelease(now time.Time, inStandby bool) powerKeyEventResult {
	return sm.OnReleaseDev("", now, inStandby)
}

func (sm *powerKeyStateMachine) OnReleaseDev(dev string, now time.Time, inStandby bool) powerKeyEventResult {
	if sm.ignoredBounce {
		sm.ignoredBounce = false
		return powerKeyEventResult{}
	}
	if !sm.pressed || (dev != "" && sm.pressedDev != "" && sm.pressedDev != dev) {
		return powerKeyEventResult{}
	}
	held := now.Sub(sm.pressedAt)
	consumed := sm.holdConsumed
	isDoubleTap := sm.pressedIsDoubleTap
	sm.pressed = false
	sm.pressedDev = ""
	sm.holdConsumed = false
	sm.pressedIsDoubleTap = false
	sm.lastReleaseAt = now
	if consumed {
		return powerKeyEventResult{}
	}
	// Note: Do NOT drop short/zero-duration releases; x86 ACPI drivers/acpi/button.c emits
	// KEY_POWER=1 followed immediately (<1ms) by KEY_POWER=0 on a physical press.
	if inStandby && !sm.menuVisible {
		if held >= powerKeyOpenHold {
			sm.openMenuAt(now)
			return powerKeyEventResult{WakeScreen: true, Menu: sm.snapshot(now), Changed: true}
		}
		return powerKeyEventResult{WakeScreen: true, Changed: true}
	}
	if sm.menuVisible {
		// Check if menu expired while pressed before confirming any destructive action.
		if !sm.menuExpiresAt.IsZero() && !now.Before(sm.menuExpiresAt) {
			sm.clearMenu()
			return powerKeyEventResult{Menu: nil, Changed: true}
		}
		if isDoubleTap && held < powerKeyConfirm {
			return sm.confirmSelection()
		}
		if held >= powerKeyConfirm {
			return sm.confirmSelection()
		}
		sm.pendingTap = true
		sm.pendingTapDev = dev
		sm.pendingTapGen = sm.generation
		sm.pendingTapDeadline = now.Add(powerKeyDoubleTap)
		sm.menuExpiresAt = now.Add(powerMenuTimeout)
		return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
	}
	// While screen is awake and menu is closed, pressing the physical power button opens the safe OSD menu.
	sm.openMenuAt(now)
	return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
}

func (sm *powerKeyStateMachine) OnDeviceLost(dev string) {
	if dev == "" || sm.pressedDev == dev {
		sm.pressed = false
		sm.pressedDev = ""
		sm.holdConsumed = false
		sm.ignoredBounce = false
		sm.pressedIsDoubleTap = false
	}
	if dev == "" || sm.pendingTapDev == dev {
		sm.pendingTap = false
		sm.pendingTapDev = ""
		sm.pendingTapGen = 0
		sm.pendingTapDeadline = time.Time{}
	}
}

func (sm *powerKeyStateMachine) ResetPress() {
	sm.OnDeviceLost("")
}

func (sm *powerKeyStateMachine) SelectOption(now time.Time, index int, generation uint64) powerKeyEventResult {
	if due := sm.resolveDue(now); due.Changed {
		return due
	}
	if !sm.menuVisible || generation != sm.generation || index < 0 || index >= len(powerMenuOptions) {
		return powerKeyEventResult{}
	}
	sm.pendingTap = false
	sm.pendingTapDev = ""
	sm.pendingTapGen = 0
	sm.pendingTapDeadline = time.Time{}
	sm.selected = index
	sm.menuExpiresAt = now.Add(powerMenuTimeout)
	return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
}

func (sm *powerKeyStateMachine) ConfirmLocalAction(now time.Time, action string, generation uint64) powerKeyEventResult {
	if due := sm.resolveDue(now); due.Changed {
		return due
	}
	if !sm.menuVisible || generation != sm.generation {
		return powerKeyEventResult{}
	}
	sm.ResetPress()
	if action == "cancel" {
		sm.clearMenu()
		return powerKeyEventResult{Menu: nil, Changed: true}
	}
	if (action == "reboot" || action == "poweroff") && powerMenuOptions[sm.selected] == action {
		return sm.confirmSelection()
	}
	return powerKeyEventResult{}
}

func (sm *powerKeyStateMachine) CloseMenu() powerKeyEventResult {
	if !sm.menuVisible {
		return powerKeyEventResult{}
	}
	sm.ResetPress()
	sm.clearMenu()
	return powerKeyEventResult{Menu: nil, Changed: true}
}

func (sm *powerKeyStateMachine) OpenMenu(now time.Time) powerKeyEventResult {
	sm.ResetPress()
	sm.openMenuAt(now)
	return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
}

type parsedEvdevEvent struct {
	IsPowerKey  bool
	IsDropped   bool
	IsSynReport bool
	Value       int32
	RawSec      int64
	RawUsec     int64
}

// parseEvdevPowerEvent parses a 24-byte (64-bit) or 16-byte (32-bit) Linux input_event
// including its raw timestamp, KEY_POWER transitions, EV_SYN/SYN_DROPPED, and EV_SYN/SYN_REPORT.
func parseEvdevPowerEvent(raw []byte) parsedEvdevEvent {
	var sec, usec int64
	var evType, code uint16
	var value int32
	switch len(raw) {
	case 24:
		sec = int64(binary.LittleEndian.Uint64(raw[0:8]))
		usec = int64(binary.LittleEndian.Uint64(raw[8:16]))
		evType = binary.LittleEndian.Uint16(raw[16:18])
		code = binary.LittleEndian.Uint16(raw[18:20])
		value = int32(binary.LittleEndian.Uint32(raw[20:24]))
	case 16:
		sec = int64(int32(binary.LittleEndian.Uint32(raw[0:4])))
		usec = int64(int32(binary.LittleEndian.Uint32(raw[4:8])))
		evType = binary.LittleEndian.Uint16(raw[8:10])
		code = binary.LittleEndian.Uint16(raw[10:12])
		value = int32(binary.LittleEndian.Uint32(raw[12:16]))
	default:
		return parsedEvdevEvent{}
	}
	if evType == evSynType && code == synDroppedCode {
		return parsedEvdevEvent{IsDropped: true, RawSec: sec, RawUsec: usec}
	}
	if evType == evSynType && code == synReportCode {
		return parsedEvdevEvent{IsSynReport: true, RawSec: sec, RawUsec: usec}
	}
	if evType == evKeyType && code == keyPowerCode {
		return parsedEvdevEvent{IsPowerKey: true, Value: value, RawSec: sec, RawUsec: usec}
	}
	return parsedEvdevEvent{}
}

// parsePowerKeyEvent retains compatibility for unit tests checking KEY_POWER parsing.
func parsePowerKeyEvent(raw []byte) (bool, int32) {
	ev := parseEvdevPowerEvent(raw)
	return ev.IsPowerKey, ev.Value
}
