package main

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
)

func configurePlatform(a *Agent) error {
	state := os.Getenv("SCREENBRIDGE_RECEIVER_STATE")
	if !filepath.IsAbs(state) {
		return errors.New("Android receiver requires an absolute app-private state path")
	}
	a.stateDir, a.dataDir = state, state
	a.controlOnly = true
	a.platformPlaybackBlocker = "PREVIEW_ANDROID_CONTROL_ONLY"
	if os.Getenv("SCREENBRIDGE_ANDROID_PLAYBACK") == "1" {
		a.rotateScreen = func(display Display, angle int) error {
			data, err := json.Marshal(map[string]any{"angle": angle, "id": configID()})
			if err != nil {
				return err
			}
			return atomicWrite(filepath.Join(state, "orientation.json"), data)
		}
		a.androidPlayback = &androidPlayback{dir: filepath.Join(state, "playback"), secondary: &androidPlayback{dir: filepath.Join(state, "playback", "secondary")}}
		if err := a.androidPlayback.reset(); err != nil {
			return err
		}
	}
	a.platformDisplays = func() []Display { return androidDisplay(filepath.Join(state, "display.json")) }
	return nil
}

func androidDisplay(path string) []Display {
	data, err := os.ReadFile(path)
	if err != nil || len(data) > 512 {
		return nil
	}
	var physical struct {
		Mode
		Rotation     int `json:"rotation"`
		WidthMM      int `json:"width_mm"`
		HeightMM     int `json:"height_mm"`
		DecoderSlots int `json:"decoder_slots"`
	}
	if json.Unmarshal(data, &physical) != nil || physical.Width < 1 || physical.Width > 16384 || physical.Height < 1 || physical.Height > 16384 || physical.Rate < 1 || physical.Rate > 360 {
		return nil
	}
	width, height := physical.WidthMM, physical.HeightMM
	if width < 30 || height < 30 || width > 2500 || height > 2500 {
		width, height = 0, 0
	}
	return []Display{{Connector: "primary", WidthMM: width, HeightMM: height, Current: physical.Mode, Modes: []Mode{physical.Mode}, Active: true, Primary: true, Number: 1, Rotation: physical.Rotation, DecoderSlots: physical.DecoderSlots}}
}
