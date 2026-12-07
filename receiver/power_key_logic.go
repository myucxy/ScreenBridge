package main

import (
	"encoding/binary"
	"time"
)

const (
	evSynType          = 0
	synDroppedCode     = 3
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
	pressed       bool
	pressedAt     time.Time
	holdConsumed  bool // true once the current press already triggered open-menu or confirm
	menuVisible   bool
	selected      int
	menuExpiresAt time.Time
	generation    uint64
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
		Visible:    true,
		Selected:   sm.selected,
		Options:    append([]string(nil), powerMenuOptions...),
		ExpiresAt:  sm.menuExpiresAt.UnixMilli(),
		Generation: sm.generation,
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
			sm.generation++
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
			sm.generation++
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
		sm.selected = (sm.selected + 1) % len(powerMenuOptions)
		sm.menuExpiresAt = now.Add(powerMenuTimeout)
		return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
	}
	if held >= powerKeyOpenHold {
		sm.menuVisible = true
		sm.generation++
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
	sm.generation++
	sm.selected = 0
	sm.menuExpiresAt = now.Add(powerMenuTimeout)
	return powerKeyEventResult{Menu: sm.snapshot(now), Changed: true}
}

type parsedEvdevEvent struct {
	IsPowerKey bool
	IsDropped  bool
	Value      int32
	Timestamp  time.Time
}

// parseEvdevPowerEvent parses a 24-byte (64-bit) or 16-byte (32-bit) Linux input_event
// including its kernel timestamp, KEY_POWER transitions, and EV_SYN/SYN_DROPPED loss markers.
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
	var ts time.Time
	if sec > 0 && usec >= 0 && usec < 1_000_000 {
		ts = time.Unix(sec, usec*1000)
	}
	if evType == evSynType && code == synDroppedCode {
		return parsedEvdevEvent{IsDropped: true, Timestamp: ts}
	}
	if evType == evKeyType && code == keyPowerCode {
		return parsedEvdevEvent{IsPowerKey: true, Value: value, Timestamp: ts}
	}
	return parsedEvdevEvent{}
}

// parsePowerKeyEvent retains compatibility for unit tests checking KEY_POWER parsing.
func parsePowerKeyEvent(raw []byte) (bool, int32) {
	ev := parseEvdevPowerEvent(raw)
	return ev.IsPowerKey, ev.Value
}
