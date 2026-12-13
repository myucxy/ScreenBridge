package main

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"unsafe"

	"golang.org/x/sys/windows"
)

var (
	user32              = windows.NewLazySystemDLL("user32.dll")
	enumDisplayDevices  = user32.NewProc("EnumDisplayDevicesW")
	enumDisplaySettings = user32.NewProc("EnumDisplaySettingsW")
)

func configurePlatform(a *Agent) error {
	if os.Getenv("SCREENBRIDGE_RECEIVER_PREVIEW") != "1" {
		return nil
	}
	stateDir := os.Getenv("SCREENBRIDGE_RECEIVER_STATE")
	if !filepath.IsAbs(stateDir) {
		return errors.New("Windows receiver preview requires an absolute per-user state path")
	}
	a.stateDir, a.dataDir = stateDir, stateDir
	a.controlOnly = true
	a.platformDisplays = windowsDisplays
	if player := os.Getenv("SCREENBRIDGE_RECEIVER_PLAYER"); filepath.IsAbs(player) && strings.EqualFold(filepath.Base(player), "Moonlight.exe") {
		if info, err := os.Stat(player); err == nil && info.Mode().IsRegular() {
			a.platformPlayer = player
			a.platformWindowMode = os.Getenv("SCREENBRIDGE_RECEIVER_WINDOW_MODE")
			if a.platformWindowMode != "windowed" {
				a.rotateScreen = rotateWindowsScreen
			}
			a.platformRegionPlacement = os.Getenv("SCREENBRIDGE_RECEIVER_REGION_PROTOCOL") == "1"
		}
	}
	return nil
}

func rotateWindowsScreen(display Display, angle int) error {
	name, err := windows.UTF16PtrFromString(`\\.\` + display.Connector)
	if err != nil {
		return err
	}
	var mode windowsDisplayMode
	mode.Size = uint16(unsafe.Sizeof(mode))
	if result, _, _ := enumDisplaySettings.Call(uintptr(unsafe.Pointer(name)), 0xffffffff, uintptr(unsafe.Pointer(&mode))); result == 0 {
		return errors.New("display unavailable")
	}
	if (display.Rotation-angle)%180 != 0 {
		mode.Width, mode.Height = mode.Height, mode.Width
	}
	mode.Orientation = uint32((360 - angle) % 360 / 90)
	mode.Fields = (mode.Fields & (0x40000 | 0x400000)) | 0x80 | 0x80000 | 0x100000
	change := user32.NewProc("ChangeDisplaySettingsExW")
	for _, flags := range []uintptr{2, 0} {
		if result, _, _ := change.Call(uintptr(unsafe.Pointer(name)), uintptr(unsafe.Pointer(&mode)), 0, flags, 0); result != 0 {
			return errors.New("rotation unsupported")
		}
	}
	return nil
}

type windowsDisplayDevice struct {
	Size        uint32
	Name        [32]uint16
	Description [128]uint16
	Flags       uint32
	DeviceID    [128]uint16
	DeviceKey   [128]uint16
}

// DEVMODEW uses a 16-byte printer/display union. Only the display fields that
// describe the active desktop are consumed here.
type windowsDisplayMode struct {
	Name                           [32]uint16
	Spec, Driver, Size, Extra      uint16
	Fields                         uint32
	X, Y                           int32
	Orientation, FixedOutput       uint32
	Color, Duplex, YResolution     int16
	TTOption, Collate              int16
	FormName                       [32]uint16
	LogPixels                      uint16
	Bits, Width, Height, Flags, Hz uint32
	ICMMethod, ICMIntent           uint32
	MediaType, Dither, Reserved1   uint32
	Reserved2, PanningW, PanningH  uint32
}

var (
	_ [220 - unsafe.Sizeof(windowsDisplayMode{})]byte
	_ [unsafe.Sizeof(windowsDisplayMode{}) - 220]byte
)

func windowsDisplays() []Display {
	const attached, primary, mirror, remote = 0x01, 0x04, 0x08, 0x04000000
	const currentSettings = 0xffffffff
	const modeWidth, modeHeight, modeFrequency = 0x80000, 0x100000, 0x400000
	var outputs []Display
	for index := uint32(0); ; index++ {
		var device windowsDisplayDevice
		device.Size = uint32(unsafe.Sizeof(device))
		found, _, _ := enumDisplayDevices.Call(0, uintptr(index), uintptr(unsafe.Pointer(&device)), 0)
		if found == 0 {
			break
		}
		if device.Flags&attached == 0 || device.Flags&(mirror|remote) != 0 {
			continue
		}
		var mode windowsDisplayMode
		mode.Size = uint16(unsafe.Sizeof(mode))
		active, _, _ := enumDisplaySettings.Call(uintptr(unsafe.Pointer(&device.Name[0])), currentSettings, uintptr(unsafe.Pointer(&mode)))
		if active == 0 || mode.Fields&(modeWidth|modeHeight) != modeWidth|modeHeight || mode.Width == 0 || mode.Height == 0 {
			continue
		}
		output := Mode{Width: int(mode.Width), Height: int(mode.Height)}
		if mode.Fields&modeFrequency != 0 && mode.Hz > 1 {
			output.Rate = float64(mode.Hz)
		}
		name := strings.TrimPrefix(windows.UTF16ToString(device.Name[:]), `\\.\`)
		outputs = append(outputs, Display{
			Connector: name, Current: output, Modes: []Mode{output}, Active: true, Rotation: (360 - int(mode.Orientation)*90) % 360,
			Primary: device.Flags&primary != 0, X: int(mode.X), Y: int(mode.Y), Number: int(index) + 1,
		})
	}
	return outputs
}
