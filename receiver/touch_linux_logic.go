package main

import (
	"encoding/binary"
	"math"
	"slices"
	"strconv"
	"strings"
	"time"
)

// Linux input event constants (from linux/input-event-codes.h).
const (
	evSyn = 0x00
	evKey = 0x01
	evAbs = 0x03

	synReport  = 0x00
	synDropped = 0x03
	btnTouch   = 0x14a

	absX            = 0x00
	absY            = 0x01
	absMTSlot       = 0x2f
	absMTPositionX  = 0x35
	absMTPositionY  = 0x36
	absMTTrackingID = 0x39

	inputPropDirect = 1 // INPUT_PROP_DIRECT: direct touchscreen (rejects touchpads/trackpads)
)

const linuxTouchMoveCoalesce = 8 * time.Millisecond // ~120 Hz max move cadence

type absAxisRange struct {
	Min int32
	Max int32
}

type linuxInputEvent struct {
	Type  uint16
	Code  uint16
	Value int32
}

// decodeLinuxInputEvent parses a 24-byte 64-bit Linux struct input_event (little-endian).
func decodeLinuxInputEvent(raw []byte) (linuxInputEvent, bool) {
	if len(raw) < 24 {
		return linuxInputEvent{}, false
	}
	return linuxInputEvent{
		Type:  binary.LittleEndian.Uint16(raw[16:18]),
		Code:  binary.LittleEndian.Uint16(raw[18:20]),
		Value: int32(binary.LittleEndian.Uint32(raw[20:24])),
	}, true
}

// parseSysfsBitmask parses a Linux sysfs capabilities/properties hex bitmap (space-separated ulong words,
// most-significant word first) and checks whether the given bit index is set.
func parseSysfsBitmask(hexWords string, bit int, wordBits int) bool {
	if bit < 0 || (wordBits != 32 && wordBits != 64) {
		return false
	}
	fields := strings.Fields(strings.TrimSpace(hexWords))
	if len(fields) == 0 {
		return false
	}
	wordIndex := bit / wordBits
	bitInWord := uint(bit % wordBits)
	// sysfs prints the highest word first (index 0 = MSB word, len-1 = LSB word 0).
	pos := len(fields) - 1 - wordIndex
	if pos < 0 || pos >= len(fields) {
		return false
	}
	val, err := strconv.ParseUint(fields[pos], 16, 64)
	if err != nil {
		return false
	}
	return (val & (uint64(1) << bitInWord)) != 0
}

// hasDirectTouchProp verifies INPUT_PROP_DIRECT so touchpads/trackpads are never treated as touchscreens.
func hasDirectTouchProp(propHex string, wordBits int) bool {
	return parseSysfsBitmask(propHex, inputPropDirect, wordBits)
}

// hasMultiTouchAbsCaps reports whether a sysfs capabilities/abs string advertises ABS_MT_POSITION_X and ABS_MT_POSITION_Y.
func hasMultiTouchAbsCaps(absHex string, wordBits int) bool {
	return parseSysfsBitmask(absHex, absMTPositionX, wordBits) &&
		parseSysfsBitmask(absHex, absMTPositionY, wordBits)
}

// hasSingleTouchCaps reports whether sysfs abs/key capabilities advertise a single-touch absolute touchscreen (ABS_X + ABS_Y + BTN_TOUCH).
func hasSingleTouchCaps(absHex, keyHex string, wordBits int) bool {
	return parseSysfsBitmask(absHex, absX, wordBits) &&
		parseSysfsBitmask(absHex, absY, wordBits) &&
		parseSysfsBitmask(keyHex, btnTouch, wordBits)
}

func normalizeAxis(val int32, r absAxisRange) int {
	if r.Max <= r.Min {
		return 0
	}
	clamped := val
	if clamped < r.Min {
		clamped = r.Min
	}
	if clamped > r.Max {
		clamped = r.Max
	}
	norm := float64(clamped-r.Min) / float64(r.Max-r.Min) * 65535.0
	res := int(math.Round(norm))
	if res < 0 {
		return 0
	}
	if res > 65535 {
		return 65535
	}
	return res
}

// Raw evdev coordinates bypass XInput's transform. Invert scanout rotation
// using the XRandR convention in platform_other.go (90 = right, 270 = left).
// Android and Windows already supply coordinates in the oriented viewport.
func orientEvdevContacts(contacts []touchContact, rotation int) {
	for i := range contacts {
		p := &contacts[i]
		switch rotation {
		case 90:
			p.X, p.Y = p.Y, 65535-p.X
		case 180:
			p.X, p.Y = 65535-p.X, 65535-p.Y
		case 270:
			p.X, p.Y = 65535-p.Y, p.X
		}
	}
}

type mtSlotState struct {
	trackingID int32
	contactID  int // stable distinct wire contact ID in [0..31] allocated per trackingID lifetime
	x, y       int32
	active     bool
}

// evdevMTState decodes Linux evdev MT Protocol B (and single-touch fallback) into normalized ScreenBridge touchSnapshots.
type evdevMTState struct {
	rangeX, rangeY absAxisRange
	multitouch     bool

	currentSlot   int
	slots         map[int]*mtSlotState
	nextContactID int

	// Single-touch fallback state
	stDown bool
	stX    int32
	stY    int32

	lastContactIDs []int
	lastEmitAt     time.Time
	dirty          bool
}

func newEvdevMTState(rangeX, rangeY absAxisRange, multitouch bool) *evdevMTState {
	return &evdevMTState{
		rangeX:     rangeX,
		rangeY:     rangeY,
		multitouch: multitouch,
		slots:      make(map[int]*mtSlotState, maxTouchContacts),
	}
}

func (s *evdevMTState) allocContactID() int {
	used := uint32(0)
	for _, st := range s.slots {
		if st.active && st.contactID >= 0 && st.contactID < 32 {
			used |= 1 << st.contactID
		}
	}
	for i := 0; i < 32; i++ {
		cand := (s.nextContactID + i) % 32
		if used&(1<<cand) == 0 {
			s.nextContactID = (cand + 1) % 32
			return cand
		}
	}
	id := s.nextContactID % 32
	s.nextContactID = (id + 1) % 32
	return id
}

func (s *evdevMTState) slot(idx int) *mtSlotState {
	if idx < 0 {
		idx = 0
	}
	if idx >= 32 {
		idx = 31
	}
	st := s.slots[idx]
	if st == nil {
		st = &mtSlotState{trackingID: -1, contactID: -1}
		s.slots[idx] = st
	}
	return st
}

func (s *evdevMTState) resetAll() {
	for _, st := range s.slots {
		st.trackingID = -1
		st.contactID = -1
		st.active = false
	}
	s.stDown = false
	s.dirty = false
	s.lastContactIDs = nil
}

// Feed processes one Linux input_event and returns a touchSnapshot when SYN_REPORT or SYN_DROPPED produces an actionable frame.
// Pure MOVE updates are coalesced to <= 120 Hz while DOWN/UP/SYN_DROPPED transitions emit immediately.
func (s *evdevMTState) Feed(ev linuxInputEvent, now time.Time) (touchSnapshot, bool) {
	switch ev.Type {
	case evAbs:
		switch ev.Code {
		case absMTSlot:
			s.currentSlot = int(ev.Value)
		case absMTTrackingID:
			s.multitouch = true
			st := s.slot(s.currentSlot)
			if ev.Value < 0 {
				st.trackingID = -1
				st.contactID = -1
				st.active = false
			} else {
				if !st.active || st.trackingID != ev.Value {
					// Allocate a fresh wire contact ID whenever tracking ID changes so slot reuse
					// never looks like a continuation of a previous finger on Windows.
					st.contactID = s.allocContactID()
				}
				st.trackingID = ev.Value
				st.active = true
			}
			s.dirty = true
		case absMTPositionX:
			s.multitouch = true
			st := s.slot(s.currentSlot)
			st.x = ev.Value
			s.dirty = true
		case absMTPositionY:
			s.multitouch = true
			st := s.slot(s.currentSlot)
			st.y = ev.Value
			s.dirty = true
		case absX:
			if !s.multitouch {
				s.stX = ev.Value
				s.dirty = true
			}
		case absY:
			if !s.multitouch {
				s.stY = ev.Value
				s.dirty = true
			}
		}
	case evKey:
		if ev.Code == btnTouch && !s.multitouch {
			s.stDown = ev.Value != 0
			s.dirty = true
		}
	case evSyn:
		if ev.Code == synDropped {
			// Kernel evdev ring overrun: cancel any held gesture immediately so Windows never gets stuck down.
			s.resetAll()
			s.lastEmitAt = now
			return touchSnapshot{Contacts: []touchContact{}, Canceled: true}, true
		}
		if ev.Code != synReport || !s.dirty {
			return touchSnapshot{}, false
		}
		s.dirty = false
		return s.emitSnapshot(now)
	}
	return touchSnapshot{}, false
}

func (s *evdevMTState) emitSnapshot(now time.Time) (touchSnapshot, bool) {
	contacts := make([]touchContact, 0, maxTouchContacts)
	if s.multitouch {
		slotKeys := make([]int, 0, len(s.slots))
		for k, st := range s.slots {
			if st.active && st.contactID >= 0 {
				slotKeys = append(slotKeys, k)
			}
		}
		slices.Sort(slotKeys)
		for _, k := range slotKeys {
			if len(contacts) >= maxTouchContacts {
				break
			}
			st := s.slots[k]
			contacts = append(contacts, touchContact{
				ID: st.contactID,
				X:  normalizeAxis(st.x, s.rangeX),
				Y:  normalizeAxis(st.y, s.rangeY),
			})
		}
	} else if s.stDown {
		contacts = append(contacts, touchContact{
			ID: 0,
			X:  normalizeAxis(s.stX, s.rangeX),
			Y:  normalizeAxis(s.stY, s.rangeY),
		})
	}

	ids := make([]int, len(contacts))
	for i, c := range contacts {
		ids[i] = c.ID
	}
	topologyChanged := !slices.Equal(ids, s.lastContactIDs)
	if !topologyChanged {
		if len(contacts) == 0 {
			return touchSnapshot{}, false
		}
		if !s.lastEmitAt.IsZero() && now.Sub(s.lastEmitAt) < linuxTouchMoveCoalesce {
			return touchSnapshot{}, false
		}
	}
	s.lastContactIDs = ids
	s.lastEmitAt = now
	return touchSnapshot{Contacts: contacts}, true
}
