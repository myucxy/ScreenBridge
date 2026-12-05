package main

import (
	"slices"
	"testing"
)

func TestHotplugMonitorNumberAndGeometry(t *testing.T) {
	displays := parseDisplayOutputs("DP3 connected primary 1920x1080+0+0\n   1920x1080 60.00*+\n" +
		"HDMI1 connected 1366x768+1920+0\n   1366x768 59.79*+\n")
	displays[0].EDIDHash = "larger"
	displays[1].EDIDHash = "smaller"
	a := Agent{stateDir: t.TempDir()}
	a.numberDisplaysLocked(displays)
	if displays[0].Number != 1 || displays[1].Number != 2 {
		t.Fatalf("unexpected initial numbers: %+v", displays)
	}
	moved := displays[1]
	moved.Connector = "DP1"
	moved.Primary = true
	moved.X = 0
	a.numberDisplaysLocked([]Display{moved})
	movedList := []Display{moved, displays[0]}
	a.numberDisplaysLocked(movedList)
	if movedList[0].Number != 2 || movedList[1].Number != 1 || !overlap(movedList[0], movedList[1]) {
		t.Fatalf("the screen identity or clone detection changed: %+v", movedList)
	}
	if !a.noteHotplugLocked(displays) || a.noteHotplugLocked(displays) || !a.noteHotplugLocked(movedList) {
		t.Fatal("incorrect hotplug detection")
	}
}

func TestChooseFreeDisplayController(t *testing.T) {
	controllers := parseFreeDisplayControllers("DP1 connected\n  CRTC: 1\n  CRTCs: 1 2 3\nDP3 connected\n  CRTC: 0\n  CRTCs: 0\nDP4 connected\n  CRTC: 3\n  CRTCs: 1 2 3\n", "DP1")
	if !slices.Equal(controllers, []string{"1", "2"}) {
		t.Fatalf("must skip the controller used by the healthy output: %v", controllers)
	}
}

func TestIdenticalEDIDRetainsIndependentPortNumbers(t *testing.T) {
	a := Agent{stateDir: t.TempDir()}
	a.saved.OutputNumbers = map[string]int{"shared": 2, "shared:DP1": 2}
	displays := []Display{{Connector: "DP1", EDIDHash: "shared", Modes: []Mode{{1366, 768, 59.79}}}, {Connector: "DP2", EDIDHash: "shared", Modes: []Mode{{1366, 768, 59.79}}}}
	a.numberDisplaysLocked(displays)
	if displays[0].Number != 2 || displays[1].Number == 2 || !displays[0].SharedEDID || !displays[1].SharedEDID {
		t.Fatalf("duplicate output identity: %+v", displays)
	}
	number := displays[1].Number
	a.numberDisplaysLocked(displays[1:])
	if displays[1].Number != number || !displays[1].SharedEDID {
		t.Fatal("an unplugged sibling must not change the survivor's identity")
	}
}

func TestNativeTimingInFirstEdidDescriptor(t *testing.T) {
	raw := make([]byte, 128)
	copy(raw, []byte{0, 255, 255, 255, 255, 255, 255, 0})
	copy(raw[54:], []byte{0x66, 0x21, 0x56, 0xaa, 0x51, 0x00, 0x1e, 0x30, 0x46, 0x8f, 0x33, 0x00, 0x9a, 0xe6, 0x10, 0x00, 0x00, 0x1e})
	var checksum byte
	for _, b := range raw {
		checksum += b
	}
	raw[127] = -checksum
	if native := edidNativeMode(raw); native == nil || *native != (Mode{1366, 768, 59.79}) {
		t.Fatalf("native timing must be known even when RandR drops the mode: %+v", native)
	}
}
