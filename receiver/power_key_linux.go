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

const (
	// EVIOCSCLOCKID = _IOW('E', 0xa0, int) = 0x400445a0 (identical on Linux amd64 & arm64)
	eviocSClockID  = 0x400445a0
	clockMonotonic = int32(1)
)

type powerDevEvent struct {
	dev  string
	val  int32
	at   time.Time
	lost bool
}

type powerLocalCmd struct {
	action     string
	index      int
	generation uint64
}

type powerKeyManager struct {
	sm      powerKeyStateMachine
	agent   *Agent
	runner  func(action string) error
	localCh chan powerLocalCmd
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

func capBitmapAllZero(sysPath, capName string) bool {
	raw, err := os.ReadFile(filepath.Join(sysPath, "device", "capabilities", capName))
	if err != nil {
		return true
	}
	for _, field := range strings.Fields(strings.TrimSpace(string(raw))) {
		v, err := strconv.ParseUint(field, 16, 64)
		if err != nil || v != 0 {
			return false
		}
	}
	return true
}

// hasPowerKeyCapability verifies /sys/class/input/eventX is a dedicated ACPI/platform power button
// with KEY_POWER (116), zero pointer/touch axes (rel/abs == 0), and zero standard keyboard keys (1..88).
func hasPowerKeyCapability(sysPath string) bool {
	nameBytes, err := os.ReadFile(filepath.Join(sysPath, "device", "name"))
	if err != nil {
		return false
	}
	lowerName := strings.ToLower(strings.TrimSpace(string(nameBytes)))
	physBytes, _ := os.ReadFile(filepath.Join(sysPath, "device", "phys"))
	lowerPhys := strings.ToLower(strings.TrimSpace(string(physBytes)))
	isTrustedACPI := (lowerName == "power button" || strings.Contains(lowerName, "pwrbtn")) &&
		(strings.HasPrefix(lowerPhys, "lnxpwrbn/") || strings.HasPrefix(lowerPhys, "pnp0c0c/"))
	isPureGPIO := lowerName == "gpio-keys"
	if !isTrustedACPI && !isPureGPIO {
		return false
	}
	// Reject any device advertising relative/absolute pointer or touch axes.
	if !capBitmapAllZero(sysPath, "rel") || !capBitmapAllZero(sysPath, "abs") {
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
	// Reject any node advertising standard keyboard keys (KEY_ESC=1 .. KEY_F12=88).
	for code := 1; code <= 88; code++ {
		if hasBit(code) {
			return false
		}
	}
	return true
}

func discoverPowerKeyDevices() (readable []string, unreadable []string) {
	entries, err := filepath.Glob("/sys/class/input/event*")
	if err != nil {
		return nil, nil
	}
	for _, sysPath := range entries {
		if !hasPowerKeyCapability(sysPath) {
			continue
		}
		devPath := filepath.Join("/dev/input", filepath.Base(sysPath))
		if f, err := os.OpenFile(devPath, os.O_RDONLY|syscall.O_NONBLOCK, 0); err == nil {
			_ = f.Close()
			readable = append(readable, devPath)
		} else {
			unreadable = append(unreadable, devPath)
		}
	}
	return readable, unreadable
}

func (m *powerKeyManager) Start(ctx context.Context) {
	if m == nil {
		return
	}
	evCh := make(chan powerDevEvent, 32)
	go m.holdLogindInhibitor(ctx)
	go m.watchDevices(ctx, evCh)
	go m.loop(ctx, evCh)
}

// holdLogindInhibitor holds a runtime handle-power-key inhibitor bound to a pipe owned by this process.
// Because `cat` blocks on stdin, both graceful context cancellation AND SIGKILL close the pipe write end
// immediately, causing `cat` and `systemd-inhibit` to exit with zero orphan lock left behind.
func (m *powerKeyManager) holdLogindInhibitor(ctx context.Context) {
	inhibitBin, err := exec.LookPath("systemd-inhibit")
	if err != nil {
		log.Printf("ScreenBridge power key: systemd-inhibit not found (relying on logind.conf.d)")
		return
	}
	catBin, err := exec.LookPath("cat")
	if err != nil {
		catBin = "/bin/cat"
	}
	for ctx.Err() == nil {
		pr, pw, err := os.Pipe()
		if err != nil {
			select {
			case <-ctx.Done():
				return
			case <-time.After(10 * time.Second):
				continue
			}
		}
		cmd := exec.CommandContext(ctx, inhibitBin,
			"--what=handle-power-key",
			"--who=ScreenBridge",
			"--why=Physical power key wake and power menu",
			"--mode=block",
			catBin,
		)
		cmd.Stdin = pr
		if err := cmd.Start(); err != nil {
			_ = pr.Close()
			_ = pw.Close()
			log.Printf("ScreenBridge power key: failed to acquire logind inhibitor: %v", err)
			select {
			case <-ctx.Done():
				return
			case <-time.After(15 * time.Second):
				continue
			}
		}
		_ = pr.Close() // child owns read end; parent keeps pw open until exit or SIGKILL
		done := make(chan error, 1)
		go func() { done <- cmd.Wait() }()
		select {
		case <-ctx.Done():
			_ = pw.Close()
			<-done
			return
		case waitErr := <-done:
			_ = pw.Close()
			if ctx.Err() == nil {
				log.Printf("ScreenBridge power key: logind inhibitor exited (%v), retrying", waitErr)
				select {
				case <-ctx.Done():
					return
				case <-time.After(15 * time.Second):
				}
			}
		}
	}
}

func (m *powerKeyManager) watchDevices(ctx context.Context, evCh chan<- powerDevEvent) {
	watched := make(map[string]bool)
	warned := false
	scan := func() {
		readable, unreadable := discoverPowerKeyDevices()
		for _, dev := range readable {
			if watched[dev] {
				continue
			}
			watched[dev] = true
			nameBytes, _ := os.ReadFile(filepath.Join("/sys/class/input", filepath.Base(dev), "device", "name"))
			log.Printf("ScreenBridge power key: monitoring %s (%s)", dev, strings.TrimSpace(string(nameBytes)))
			go m.readDevice(ctx, dev, evCh)
		}
		if len(watched) == 0 && !warned {
			warned = true
			if len(unreadable) > 0 {
				log.Printf("ScreenBridge power key: found %v but lacked read permission (check screenbridge-update group / udev)", unreadable)
			} else {
				log.Printf("ScreenBridge power key: no physical power button evdev device found yet")
			}
		}
	}
	scan()
	ticker := time.NewTicker(10 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			scan()
		}
	}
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
		// Switch kernel evdev timestamps to CLOCK_MONOTONIC so wall-clock/NTP jumps can never forge a hold.
		clk := clockMonotonic
		_, _, errno := syscall.Syscall(syscall.SYS_IOCTL, f.Fd(), uintptr(eviocSClockID), uintptr(unsafe.Pointer(&clk)))
		monoOK := errno == 0
		var anchorGo time.Time
		var anchorKernel time.Duration
		dropping := false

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
			readNow := time.Now()
			for offset := 0; offset+eventSize <= n; offset += eventSize {
				ev := parseEvdevPowerEvent(buf[offset : offset+eventSize])
				if ev.IsDropped {
					// SYN_DROPPED: discard remaining corrupted events until next SYN_REPORT and reset gesture.
					dropping = true
					emit(powerDevEvent{dev: path, lost: true})
					continue
				}
				if dropping {
					if ev.IsSynReport {
						dropping = false
					}
					continue
				}
				if ev.IsPowerKey {
					at := readNow
					if monoOK && ev.RawSec >= 0 && ev.RawUsec >= 0 && ev.RawUsec < 1_000_000 {
						kDur := time.Duration(ev.RawSec)*time.Second + time.Duration(ev.RawUsec)*time.Microsecond
						if anchorGo.IsZero() {
							anchorGo = readNow
							anchorKernel = kDur
						}
						at = anchorGo.Add(kDur - anchorKernel)
						// Re-anchor if monotonic drift exceeds 500ms (e.g., suspend/resume gap).
						if readNow.Sub(at) > 500*time.Millisecond || at.Sub(readNow) > 500*time.Millisecond {
							anchorGo = readNow
							anchorKernel = kDur
							at = readNow
						}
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
	handleDevEvent := func(ev powerDevEvent) {
		inStandby := m.isInStandby()
		if ev.lost {
			m.sm.OnDeviceLost(ev.dev)
			return
		}
		now := ev.at
		if now.IsZero() {
			now = time.Now()
		}
		var res powerKeyEventResult
		switch ev.val {
		case 1:
			res = m.sm.OnPressDev(ev.dev, now, inStandby)
		case 0:
			res = m.sm.OnReleaseDev(ev.dev, now, inStandby)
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
			case "select":
				res = m.sm.SelectOption(now, cmd.index, cmd.generation)
			case "cancel", "reboot", "poweroff":
				res = m.sm.ConfirmLocalAction(now, cmd.action, cmd.generation)
			}
			m.applyResult(res)
		case now := <-ticker.C:
			// Drain queued evdev events before evaluating non-destructive timers.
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

func (m *powerKeyManager) HandleLocalAction(action string, index int, generation uint64) {
	if m == nil || m.localCh == nil {
		return
	}
	select {
	case m.localCh <- powerLocalCmd{action: action, index: index, generation: generation}:
	default:
	}
}

func (m *powerKeyManager) isInStandby() bool {
	if m.agent == nil {
		return false
	}
	m.agent.mu.Lock()
	defer m.agent.mu.Unlock()
	if m.agent.power.state == "standby" {
		return true
	}
	return len(m.agent.sleepingOutputs) > 0 && len(m.agent.outputs) == 0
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
