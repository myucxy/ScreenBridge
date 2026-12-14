//go:build linux

package main

import (
	"context"
	"errors"
	"log"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"syscall"
	"time"
	"unsafe"
)

type linuxTouchDevice struct {
	EventPath  string
	Name       string
	Multitouch bool
}

type linuxTouchManager struct {
	mu      sync.Mutex
	devices []linuxTouchDevice
	cancel  context.CancelFunc
	epoch   string
	done    chan struct{}
}

// linux input_absinfo struct for EVIOCGABS ioctl.
type inputAbsInfo struct {
	Value      int32
	Minimum    int32
	Maximum    int32
	Fuzz       int32
	Flat       int32
	Resolution int32
}

func ioctlEVIOCGABS(axis uintptr) uintptr {
	// _IOR('E', 0x40 + axis, struct input_absinfo) => (2 << 30) | (24 << 16) | ('E' << 8) | (0x40 + axis)
	return (2 << 30) | (unsafe.Sizeof(inputAbsInfo{}) << 16) | (uintptr('E') << 8) | (0x40 + axis)
}

// readAbsAxisRangeNonBlocking queries EVIOCGABS via SyscallConn().Control so the os.File
// remains non-blocking and integrated with Go's runtime netpoller (avoiding f.Fd() blocking fallback).
func readAbsAxisRangeNonBlocking(f *os.File, axis uintptr) (absAxisRange, bool) {
	raw, err := f.SyscallConn()
	if err != nil {
		return absAxisRange{}, false
	}
	var info inputAbsInfo
	var errno syscall.Errno
	ctrlErr := raw.Control(func(fd uintptr) {
		_, _, errno = syscall.Syscall(syscall.SYS_IOCTL, fd, ioctlEVIOCGABS(axis), uintptr(unsafe.Pointer(&info)))
	})
	if ctrlErr != nil || errno != 0 || info.Maximum <= info.Minimum {
		return absAxisRange{}, false
	}
	return absAxisRange{Min: info.Minimum, Max: info.Maximum}, true
}

func detectLinuxTouchDevices() []linuxTouchDevice {
	matches, _ := filepath.Glob("/sys/class/input/event*")
	slices.Sort(matches)
	wordBits := int(unsafe.Sizeof(uintptr(0)) * 8)
	var found []linuxTouchDevice
	for _, sysDir := range matches {
		evName := filepath.Base(sysDir)
		devPath := filepath.Join("/dev/input", evName)
		// Require INPUT_PROP_DIRECT so laptop touchpads/trackpads are strictly excluded.
		propBytes, err := os.ReadFile(filepath.Join(sysDir, "device", "properties"))
		if err != nil || !hasDirectTouchProp(string(propBytes), wordBits) {
			continue
		}
		absBytes, err := os.ReadFile(filepath.Join(sysDir, "device", "capabilities", "abs"))
		if err != nil {
			continue
		}
		absHex := string(absBytes)
		mt := hasMultiTouchAbsCaps(absHex, wordBits)
		st := false
		if !mt {
			keyBytes, err := os.ReadFile(filepath.Join(sysDir, "device", "capabilities", "key"))
			if err == nil {
				st = hasSingleTouchCaps(absHex, string(keyBytes), wordBits)
			}
		}
		if !mt && !st {
			continue
		}
		// Verify current user can actually open the event node before advertising touch capability.
		f, err := os.OpenFile(devPath, os.O_RDONLY|syscall.O_NONBLOCK, 0)
		if err != nil {
			continue
		}
		_ = f.Close()
		nameBytes, _ := os.ReadFile(filepath.Join(sysDir, "device", "name"))
		found = append(found, linuxTouchDevice{
			EventPath:  devPath,
			Name:       strings.TrimSpace(string(nameBytes)),
			Multitouch: mt,
		})
	}
	return found
}

func newLinuxTouchManager() *linuxTouchManager {
	devices := detectLinuxTouchDevices()
	if len(devices) == 1 {
		log.Printf("ScreenBridge Linux direct touchscreen detected: %s (%s)", devices[0].Name, devices[0].EventPath)
	} else if len(devices) > 1 {
		log.Printf("ScreenBridge Linux touch: %d direct touchscreens detected; disabling automatic binding to avoid ambiguous output routing", len(devices))
	}
	return &linuxTouchManager{devices: devices}
}

// HasDevice returns true only when exactly one unambiguous direct touchscreen is present.
func (m *linuxTouchManager) HasDevice() bool {
	if m == nil {
		return false
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	return len(m.devices) == 1
}

func (m *linuxTouchManager) StartForGrant(agent *Agent, epoch string, rotation int) {
	if m == nil {
		return
	}
	m.mu.Lock()
	if len(m.devices) != 1 {
		m.mu.Unlock()
		return
	}
	if m.epoch == epoch && m.cancel != nil {
		m.mu.Unlock()
		return
	}
	prevCancel, prevDone := m.detachLocked()
	dev := m.devices[0]
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	m.cancel = cancel
	m.epoch = epoch
	m.done = done
	m.mu.Unlock()

	if prevCancel != nil {
		prevCancel()
	}
	go func() {
		if prevDone != nil {
			<-prevDone
		}
		m.readLoop(ctx, done, agent, dev, epoch, rotation)
	}()
}

func (m *linuxTouchManager) Stop() {
	if m == nil {
		return
	}
	m.mu.Lock()
	cancel, _ := m.detachLocked()
	m.mu.Unlock()
	if cancel != nil {
		cancel()
	}
}

func (m *linuxTouchManager) detachLocked() (context.CancelFunc, chan struct{}) {
	cancel, done := m.cancel, m.done
	m.cancel = nil
	m.done = nil
	m.epoch = ""
	return cancel, done
}

func (m *linuxTouchManager) clearIfOwner(epoch string, done chan struct{}) {
	m.mu.Lock()
	if m.epoch == epoch && m.done == done {
		m.cancel = nil
		m.done = nil
		m.epoch = ""
	}
	m.mu.Unlock()
}

func (m *linuxTouchManager) readLoop(ctx context.Context, done chan struct{}, agent *Agent, dev linuxTouchDevice, epoch string, rotation int) {
	defer close(done)
	defer m.clearIfOwner(epoch, done)

	// Open explicitly non-blocking so Go's poller handles SetReadDeadline + prompt cancellation.
	f, err := os.OpenFile(dev.EventPath, os.O_RDONLY|syscall.O_NONBLOCK, 0)
	if err != nil {
		log.Printf("ScreenBridge Linux touch open %s: %v", dev.EventPath, err)
		agent.acceptTouchFrame(touchFrame{Epoch: epoch, touchSnapshot: touchSnapshot{Contacts: []touchContact{}, Canceled: true}}, time.Now())
		return
	}
	defer f.Close()

	var rangeX, rangeY absAxisRange
	if dev.Multitouch {
		if rx, ok := readAbsAxisRangeNonBlocking(f, absMTPositionX); ok {
			rangeX = rx
		}
		if ry, ok := readAbsAxisRangeNonBlocking(f, absMTPositionY); ok {
			rangeY = ry
		}
	}
	if rangeX.Max <= rangeX.Min {
		if rx, ok := readAbsAxisRangeNonBlocking(f, absX); ok {
			rangeX = rx
		}
	}
	if rangeY.Max <= rangeY.Min {
		if ry, ok := readAbsAxisRangeNonBlocking(f, absY); ok {
			rangeY = ry
		}
	}
	if rangeX.Max <= rangeX.Min || rangeY.Max <= rangeY.Min {
		log.Printf("ScreenBridge Linux touch %s: invalid axis ranges", dev.EventPath)
		agent.acceptTouchFrame(touchFrame{Epoch: epoch, touchSnapshot: touchSnapshot{Contacts: []touchContact{}, Canceled: true}}, time.Now())
		return
	}

	state := newEvdevMTState(rangeX, rangeY, dev.Multitouch)
	buf := make([]byte, 24*16)
	for {
		if ctx.Err() != nil {
			return
		}
		_ = f.SetReadDeadline(time.Now().Add(150 * time.Millisecond))
		n, readErr := f.Read(buf)
		if readErr != nil {
			if errors.Is(readErr, os.ErrDeadlineExceeded) {
				continue
			}
			if ctx.Err() == nil {
				// Terminal evdev error (e.g. USB touchscreen unplugged): cancel any held touch immediately.
				agent.acceptTouchFrame(touchFrame{Epoch: epoch, touchSnapshot: touchSnapshot{Contacts: []touchContact{}, Canceled: true}}, time.Now())
			}
			return
		}
		now := time.Now()
		for off := 0; off+24 <= n; off += 24 {
			ev, ok := decodeLinuxInputEvent(buf[off : off+24])
			if !ok {
				continue
			}
			if snap, emit := state.Feed(ev, now); emit {
				orientEvdevContacts(snap.Contacts, rotation)
				agent.acceptTouchFrame(touchFrame{Epoch: epoch, touchSnapshot: snap}, now)
			}
		}
	}
}
