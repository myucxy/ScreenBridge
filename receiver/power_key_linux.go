//go:build linux

package main

import (
	"context"
	"log"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"time"
	"unsafe"
)

type powerDevEvent struct {
	dev  string
	val  int32
	at   time.Time
	lost bool
}

type powerLocalCmd struct {
	action     string
	generation uint64
}

type powerKeyManager struct {
	sm      powerKeyStateMachine
	agent   *Agent
	runner  func(action string) error
	localCh chan powerLocalCmd
	devices []string
}

func newPowerKeyManager(a *Agent) *powerKeyManager {
	return &powerKeyManager{
		agent:   a,
		localCh: make(chan powerLocalCmd, 16),
		runner: func(action string) error {
			switch action {
			case "reboot":
				return exec.Command("sudo", "-n", "/usr/bin/systemctl", "reboot").Run()
			case "poweroff":
				return exec.Command("sudo", "-n", "/usr/bin/systemctl", "poweroff").Run()
			default:
				return nil
			}
		},
	}
}

// hasPowerKeyCapability verifies /sys/class/input/eventX/device/capabilities/key advertises KEY_POWER (116)
// and does NOT advertise standard alphanumeric keyboard keys (e.g. KEY_Q=16, KEY_A=30, KEY_SPACE=57).
func hasPowerKeyCapability(sysPath string) bool {
	nameBytes, err := os.ReadFile(filepath.Join(sysPath, "device", "name"))
	if err != nil {
		return false
	}
	lower := strings.ToLower(strings.TrimSpace(string(nameBytes)))
	if !strings.Contains(lower, "power button") && !strings.Contains(lower, "pwrbtn") {
		return false
	}
	raw, err := os.ReadFile(filepath.Join(sysPath, "device", "capabilities", "key"))
	if err != nil {
		return false
	}
	fields := strings.Fields(strings.TrimSpace(string(raw)))
	if len(fields) == 0 {
		return false
	}
	bitsPerWord := int(unsafe.Sizeof(uint(0))) * 8
	hasBit := func(code int) bool {
		wordFromRight := code / bitsPerWord
		bitInWord := uint(code % bitsPerWord)
		idx := len(fields) - 1 - wordFromRight
		if idx < 0 || idx >= len(fields) {
			return false
		}
		word, err := strconv.ParseUint(fields[idx], 16, 64)
		return err == nil && (word&(1<<bitInWord)) != 0
	}
	if !hasBit(keyPowerCode) {
		return false
	}
	if hasBit(16) || hasBit(30) || hasBit(57) {
		return false
	}
	return true
}

func discoverPowerKeyDevices() []string {
	entries, err := filepath.Glob("/sys/class/input/event*")
	if err != nil {
		return nil
	}
	var out []string
	for _, sysPath := range entries {
		if !hasPowerKeyCapability(sysPath) {
			continue
		}
		devPath := filepath.Join("/dev/input", filepath.Base(sysPath))
		if f, err := os.OpenFile(devPath, os.O_RDONLY|syscall.O_NONBLOCK, 0); err == nil {
			_ = f.Close()
			out = append(out, devPath)
		}
	}
	return out
}

func (m *powerKeyManager) Start(ctx context.Context) {
	if m == nil {
		return
	}
	evCh := make(chan powerDevEvent, 32)
	devs := discoverPowerKeyDevices()
	if len(devs) == 0 {
		log.Printf("ScreenBridge power key: no readable power button evdev device found (OSD menu still available)")
	} else {
		m.devices = devs
		log.Printf("ScreenBridge power key: monitoring %v", devs)
		for _, dev := range devs {
			go m.readDevice(ctx, dev, evCh)
		}
	}
	go m.loop(ctx, evCh)
}

func (m *powerKeyManager) readDevice(ctx context.Context, path string, out chan<- powerDevEvent) {
	eventSize := int(unsafe.Sizeof(syscall.Timeval{})) + 8
	buf := make([]byte, eventSize*8)
	sysPath := filepath.Join("/sys/class/input", filepath.Base(path))
	emit := func(ev powerDevEvent) {
		select {
		case out <- ev:
		case <-ctx.Done():
		}
	}
	for ctx.Err() == nil {
		// Revalidate identity and KEY_POWER-only capability on every open/reopen.
		if !hasPowerKeyCapability(sysPath) {
			select {
			case <-ctx.Done():
				return
			case <-time.After(3 * time.Second):
				continue
			}
		}
		f, err := os.OpenFile(path, os.O_RDONLY|syscall.O_NONBLOCK, 0)
		if err != nil {
			select {
			case <-ctx.Done():
				return
			case <-time.After(3 * time.Second):
				continue
			}
		}
		for ctx.Err() == nil {
			n, err := f.Read(buf)
			if err != nil {
				if os.IsTimeout(err) || err == syscall.EAGAIN || err == syscall.EWOULDBLOCK {
					select {
					case <-ctx.Done():
						_ = f.Close()
						return
					case <-time.After(30 * time.Millisecond):
						continue
					}
				}
				emit(powerDevEvent{dev: path, lost: true})
				break
			}
			for offset := 0; offset+eventSize <= n; offset += eventSize {
				ev := parseEvdevPowerEvent(buf[offset : offset+eventSize])
				if ev.IsDropped {
					// SYN_DROPPED: kernel event buffer overflowed — cancel any in-flight press immediately.
					emit(powerDevEvent{dev: path, lost: true})
				} else if ev.IsPowerKey {
					at := ev.Timestamp
					if at.IsZero() {
						at = time.Now()
					}
					emit(powerDevEvent{dev: path, val: ev.Value, at: at})
				}
			}
		}
		_ = f.Close()
		select {
		case <-ctx.Done():
			return
		case <-time.After(2 * time.Second):
		}
	}
}

func (m *powerKeyManager) loop(ctx context.Context, evCh <-chan powerDevEvent) {
	ticker := time.NewTicker(80 * time.Millisecond)
	defer ticker.Stop()
	activeDev := ""
	handleDevEvent := func(ev powerDevEvent) {
		inStandby := m.isInStandby()
		if ev.lost {
			if activeDev == ev.dev {
				activeDev = ""
				m.sm.pressed = false
				m.sm.holdConsumed = false
			}
			return
		}
		now := ev.at
		if now.IsZero() {
			now = time.Now()
		}
		var res powerKeyEventResult
		switch ev.val {
		case 1:
			if activeDev == "" {
				activeDev = ev.dev
				res = m.sm.OnPress(now, inStandby)
			}
		case 0:
			if activeDev == ev.dev || activeDev == "" {
				activeDev = ""
				res = m.sm.OnRelease(now, inStandby)
			}
		}
		m.applyResult(res)
	}
	for {
		select {
		case <-ctx.Done():
			return
		case ev := <-evCh:
			handleDevEvent(ev)
		case cmd := <-m.localCh:
			now := time.Now()
			var res powerKeyEventResult
			switch cmd.action {
			case "open":
				activeDev = ""
				res = m.sm.OpenMenu(now)
			case "cancel":
				res = m.sm.CloseMenu()
			case "reboot", "poweroff":
				// Strictly require matching active menu generation and unexpired deadline.
				if m.sm.menuVisible && cmd.generation == m.sm.generation && now.Before(m.sm.menuExpiresAt) {
					res = m.sm.CloseMenu()
					res.Action = cmd.action
					res.Changed = true
				}
			}
			m.applyResult(res)
		case now := <-ticker.C:
			// Drain any queued evdev release/loss events BEFORE evaluating hold timers so a queued
			// release can never be beaten by a timer-based destructive confirmation.
			drained := false
			for !drained {
				select {
				case ev := <-evCh:
					handleDevEvent(ev)
				default:
					drained = true
				}
			}
			inStandby := m.isInStandby()
			res := m.sm.OnTick(now, inStandby)
			m.applyResult(res)
		}
	}
}

func (m *powerKeyManager) HandleLocalAction(action string, generation uint64) {
	if m == nil || m.localCh == nil {
		return
	}
	select {
	case m.localCh <- powerLocalCmd{action: action, generation: generation}:
	default:
	}
}

func (m *powerKeyManager) isInStandby() bool {
	if m.agent == nil {
		return false
	}
	m.agent.mu.Lock()
	defer m.agent.mu.Unlock()
	return m.agent.power.state == "standby"
}

func (m *powerKeyManager) applyResult(res powerKeyEventResult) {
	if m.agent == nil || (!res.Changed && !res.WakeScreen && res.Action == "") {
		return
	}
	if res.WakeScreen {
		m.agent.mu.Lock()
		m.agent.hostSleepUntil = time.Time{}
		m.agent.hostSleeps = nil
		m.agent.wakeOwnerOutputsLocked("")
		m.agent.powerMenu = res.Menu
		m.agent.publishLocked()
		_ = m.agent.wakeAndRefreshReleasingMuLocked(true)
		m.agent.updatePowerLocked()
		m.agent.publishLocked()
		m.agent.mu.Unlock()
	} else if res.Changed {
		m.agent.mu.Lock()
		m.agent.powerMenu = res.Menu
		m.agent.publishLocked()
		m.agent.mu.Unlock()
	}
	if res.Action == "reboot" || res.Action == "poweroff" {
		log.Printf("ScreenBridge power key confirmed action: %s", res.Action)
		if m.runner != nil {
			go func(act string) {
				if err := m.runner(act); err != nil {
					log.Printf("ScreenBridge power action %s failed: %v", act, err)
				}
			}(res.Action)
		}
	}
}
