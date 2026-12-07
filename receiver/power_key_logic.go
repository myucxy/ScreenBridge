package main

import (
	"encoding/binary"
	"time"
)

const (
	evKeyType          = 1
	keyPowerCode       = 116 // Linux KEY_POWER
	powerKeyOpenHold   = 600 * time.Millisecond
	powerKeyConfirm    = 700 * time.Millisecond
	powerMenuTimeout   = 5 * time.Second
	powerKeyMinBounce  = 35 * time.Millisecond
)

var powerMenuOptions = []string{"reboot", "poweroff", "cancel"}

// PowerMenuState is published in local.json so the standby UI renders the OSD overlay.
type PowerMenuState struct {
	Visible   bool     `json:"visible"`
	Selected  int      `json:"selected"`
	Options   []string `json:"options"`
	ExpiresAt int64    `json:"expires_at,omitempty"`
}

// powerKeyEventResult describes the side-effect emitted by the pure power-key state machine.
type powerKeyEventResult struct {
	WakeScreen bool
	Action     string // "", "reboot", "poweroff"
	Menu       *PowerMenuState
	Changed    bool
}

type powerKeyStateMachine struct {
	pressed         bool
	pressedAt       time.Time
	holdConsumed    bool // true once the current press already triggered open-menu or confirm
	menuVisible     bool
	selected        int
	menuExpiresAt   time.Time
}

func (sm *powerKeyStateMachine) snapshot(now time.Time) *PowerMenuState {
	if !sm.menuVisible {
		return nil
	}
	if !sm.menuExpiresAt.IsZero() && !now.Before(sm.menuExpiresAt) {
		sm.menuVisible = false
		sm.menuExpiresAt = time.Time{}
		return nil
	}
	return &PowerMenuState{
		Visible:   true,
		Selected:  sm.selected,
		Options:   append([]string(nil), powerMenuOptions...),
		ExpiresAt: sm.menuExpiresAt.UnixMilli(),
	}
}

func (sm *powerKeyStateMachine) OnPress(now time.Time, inStandby bool) powerKeyEventResult {
	_ = inStandby
	if sm.pressed {
		return powerKeyEventResult{}
	}
	sm.pressed = true
	sm.pressedAt = now
	sm.holdConsumed = false
	if sm.menuVisible {
		// Keep menu alive while the user is actively holding down to confirm.
		sm.menuExpiresAt = now.Add(powerMenuTimeout)
		return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
	}
	return powerKeyEventResult{}
}

func (sm *powerKeyStateMachine) OnTick(now time.Time, inStandby bool) powerKeyEventResult {
	var res powerKeyEventResult
	if sm.pressed && !sm.holdConsumed {
		held := now.Sub(sm.pressedAt)
		if !sm.menuVisible && held >= powerKeyOpenHold {
			sm.holdConsumed = true
			sm.menuVisible = true
			sm.selected = 0
			sm.menuExpiresAt = now.Add(powerMenuTimeout)
			res.WakeScreen = inStandby
			res.Menu = sm.snapshot(now)
			res.Changed = true
			return res
		}
		if sm.menuVisible && held >= powerKeyConfirm {
			sm.holdConsumed = true
			chosen := powerMenuOptions[sm.selected]
			sm.menuVisible = false
			sm.menuExpiresAt = time.Time{}
			res.Changed = true
			if chosen == "reboot" || chosen == "poweroff" {
				res.Action = chosen
			}
			return res
		}
	}
	if sm.menuVisible && !sm.pressed && !sm.menuExpiresAt.IsZero() && !now.Before(sm.menuExpiresAt) {
		sm.menuVisible = false
		sm.menuExpiresAt = time.Time{}
		res.Menu = nil
		res.Changed = true
	}
	return res
}

func (sm *powerKeyStateMachine) OnRelease(now time.Time, inStandby bool) powerKeyEventResult {
	if !sm.pressed {
		return powerKeyEventResult{}
	}
	held := now.Sub(sm.pressedAt)
	consumed := sm.holdConsumed
	sm.pressed = false
	sm.holdConsumed = false
	if consumed || held < powerKeyMinBounce {
		return powerKeyEventResult{}
	}
	if inStandby && !sm.menuVisible {
		if held >= powerKeyOpenHold {
			sm.menuVisible = true
			sm.selected = 0
			sm.menuExpiresAt = now.Add(powerMenuTimeout)
			return powerKeyEventResult{WakeScreen: true, Menu: sm.snapshot(now), Changed: true}
		}
		return powerKeyEventResult{WakeScreen: true, Changed: true}
	}
	if sm.menuVisible {
		if held >= powerKeyConfirm {
			chosen := powerMenuOptions[sm.selected]
			sm.menuVisible = false
			sm.menuExpiresAt = time.Time{}
			res := powerKeyEventResult{Changed: true}
			if chosen == "reboot" || chosen == "poweroff" {
				res.Action = chosen
			}
			return res
		}
		// Short press while menu is open: cycle selection and reset 5-second countdown.
		sm.selected = (sm.selected + 1) % len(powerMenuOptions)
		sm.menuExpiresAt = now.Add(powerMenuTimeout)
		return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
	}
	if held >= powerKeyOpenHold {
		sm.menuVisible = true
		sm.selected = 0
		sm.menuExpiresAt = now.Add(powerMenuTimeout)
		return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
	}
	return powerKeyEventResult{}
}

func (sm *powerKeyStateMachine) CloseMenu() powerKeyEventResult {
	if !sm.menuVisible {
		return powerKeyEventResult{}
	}
	sm.menuVisible = false
	sm.menuExpiresAt = time.Time{}
	return powerKeyEventResult{Menu: nil, Changed: true}
}

func (sm *powerKeyStateMachine) OpenMenu(now time.Time) powerKeyEventResult {
	sm.pressed = false
	sm.holdConsumed = false
	sm.menuVisible = true
	sm.selected = 0
	sm.menuExpiresAt = now.Add(powerMenuTimeout)
	return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
}

// parsePowerKeyEvent parses a 24-byte (64-bit) or 16-byte (32-bit) Linux input_event
// and returns (isPowerKey, value) where value is 1=press, 0=release, 2=autorepeat.
func parsePowerKeyEvent(raw []byte) (bool, int32) {
	var evType, code uint16
	var value int32
	switch len(raw) {
	case 24:
		evType = binary.LittleEndian.Uint16(raw[16:18])
		code = binary.LittleEndian.Uint16(raw[18:20])
		value = int32(binary.LittleEndian.Uint32(raw[20:24]))
	case 16:
		evType = binary.LittleEndian.Uint16(raw[8:10])
		code = binary.LittleEndian.Uint16(raw[10:12])
		value = int32(binary.LittleEndian.Uint32(raw[12:16]))
	default:
		return false, 0
	}
	if evType == evKeyType && code == keyPowerCode {
		return true, value
	}
	return false, 0
}
