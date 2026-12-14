package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/binary"
	"encoding/json"
	"errors"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"testing"
	"time"

	"wyse-receiver/internal/controlcore"
)

func TestProbeHardwareWyse3040LocksI965H264(t *testing.T) {
	var called []string
	hw := probeHardwareWithRunner([]string{"0x8086:0x22b1"}, "Wyse 3040", "", func(driver string) (string, error) {
		called = append(called, driver)
		return "VAProfileH264High : VAEntrypointVLD\nVAProfileHEVCMain : VAEntrypointVLD", nil
	})
	if !slices.Equal(called, []string{"i965"}) {
		t.Fatalf("unexpected VA-API probes: %v", called)
	}
	if hw.Vendor != "intel" || hw.VAAPIDriver != "i965" || !hw.HardwareDecode || hw.MaxBitrateKbps != 32000 || !hw.LegacyIntelXorg {
		t.Fatalf("unexpected Wyse 3040 profile: %+v", hw)
	}
	if !slices.Equal(hw.Codecs, []string{"H.264"}) {
		t.Fatalf("expected H.264 only, got %v", hw.Codecs)
	}
}

func TestWyseRequiresActualH264Decode(t *testing.T) {
	for _, override := range []string{"", "i965", "software"} {
		calls := 0
		hw := probeHardwareWithRunner(nil, "Wyse 3040", override, func(driver string) (string, error) {
			calls++
			return "VAProfileH264High : VAEntrypointEncSlice\nVAProfileHEVCMain : VAEntrypointVLD", nil
		})
		if calls > 1 || hw.HardwareDecode || hw.MaxBitrateKbps != 20000 || hw.VAAPIDriver != "" {
			t.Fatalf("%q: invalid fallback, probes=%d profile=%+v", override, calls, hw)
		}
	}
}

func TestProbeHardwareModernIntelIHDAndAMDAndSoftwareFallback(t *testing.T) {
	ihdOut := "vainfo: Driver version: Intel iHD driver\nVAProfileH264High : VAEntrypointVLD\nVAProfileHEVCMain : VAEntrypointVLD\nVAProfileAV1Profile0 : VAEntrypointVLD\n"
	hwIntel := probeHardwareWithRunner([]string{"0x8086:0x9a49"}, "ThinkCentre M70q", "", func(driver string) (string, error) {
		if driver == "iHD" {
			return ihdOut, nil
		}
		return "", errors.New("unsupported")
	})
	if hwIntel.Vendor != "intel" || hwIntel.VAAPIDriver != "iHD" || !hwIntel.HardwareDecode || hwIntel.MaxBitrateKbps != 80000 || hwIntel.LegacyIntelXorg {
		t.Fatalf("unexpected modern Intel profile: %+v", hwIntel)
	}
	if !hwIntel.HasCodec("H.264") || !hwIntel.HasCodec("HEVC") || !hwIntel.HasCodec("AV1") {
		t.Fatalf("expected H.264/HEVC/AV1, got %v", hwIntel.Codecs)
	}

	amdOut := "vainfo: Driver version: Mesa Gallium driver radeonsi\nVAProfileH264Main : VAEntrypointVLD\nVAProfileHEVCMain : VAEntrypointVLD\n"
	hwAMD := probeHardwareWithRunner([]string{"0x1002:0x1638"}, "MiniPC AMD", "", func(driver string) (string, error) {
		if driver == "radeonsi" {
			return amdOut, nil
		}
		return "", errors.New("unsupported")
	})
	if hwAMD.Vendor != "amd" || hwAMD.VAAPIDriver != "radeonsi" || !hwAMD.HardwareDecode || !hwAMD.HasCodec("HEVC") {
		t.Fatalf("unexpected AMD profile: %+v", hwAMD)
	}

	hwSoft := probeHardwareWithRunner([]string{"0x1234:0x1111"}, "QEMU VM", "", func(driver string) (string, error) {
		return "", errors.New("no dri")
	})
	if hwSoft.HardwareDecode || hwSoft.VAAPIDriver != "" || !slices.Equal(hwSoft.Codecs, []string{"H.264"}) || hwSoft.MaxBitrateKbps != 20000 {
		t.Fatalf("unexpected software fallback profile: %+v", hwSoft)
	}
}

func TestStreamArgumentsWithHardware(t *testing.T) {
	flagVal := func(args []string, flag string) string {
		for i := 0; i+1 < len(args); i++ {
			if args[i] == flag {
				return args[i+1]
			}
		}
		return ""
	}
	ihd := HardwareProfile{Vendor: "intel", VAAPIDriver: "iHD", Codecs: []string{"H.264", "HEVC"}, HardwareDecode: true, MaxBitrateKbps: 80000}
	argsIHD := streamArgumentsWithHardware("192.168.1.5:48989", Profile{Width: 2560, Height: 1440, FPS: 60, Bitrate: 40000}, false, ihd, false)
	if flagVal(argsIHD, "--video-decoder") != "hardware" || flagVal(argsIHD, "--video-codec") != "HEVC" || flagVal(argsIHD, "--bitrate") != "40000" {
		t.Fatalf("unexpected iHD stream args: %v", argsIHD)
	}
	av1 := ihd
	av1.Codecs = []string{"H.264", "HEVC", "AV1"}
	for _, test := range []struct {
		driver, model                       string
		legacy, software, fallback, windows bool
		want                                string
	}{
		{driver: "iHD", want: "auto"}, {driver: "radeonsi", want: "auto"},
		{driver: "i965", want: "H.264"}, {driver: "iHD", model: "Dell Wyse 3040", want: "H.264"},
		{driver: "iHD", model: "Intel CherryView", want: "H.264"},
		{driver: "iHD", legacy: true, want: "H.264"}, {software: true, want: "H.264"},
		{driver: "iHD", fallback: true, want: "H.264"}, {windows: true, want: "auto"}, {windows: true, fallback: true, want: "H.264"},
	} {
		hw := av1
		hw.VAAPIDriver, hw.Model, hw.LegacyIntelXorg, hw.HardwareDecode = test.driver, test.model, test.legacy, !test.software
		for _, overlay := range []bool{true, false} {
			args := streamArgumentsWithHardware("host", Profile{QualityMode: "sharp_text", PerformanceOverlay: overlay}, test.windows, hw, test.fallback)
			if flagVal(args, "--video-codec") != test.want || !slices.Contains(args, "--no-hdr") ||
				(test.want == "H.264" && (!slices.Contains(args, "--no-yuv444") || slices.Contains(args, "--yuv444"))) ||
				slices.Contains(args, "--performance-overlay") != overlay || slices.Contains(args, "--no-performance-overlay") == overlay ||
				(test.windows && flagVal(args, "--video-decoder") != "hardware") {
				t.Fatalf("unsafe negotiation %+v: %v", test, args)
			}
		}
	}
	av1.Codecs = []string{"H.264", "AV1"}
	if linuxVideoCodec(av1) != "auto" {
		t.Fatal("AV1-only modern decoder was not unlocked")
	}
	argsFallback := streamArgumentsWithHardware("192.168.1.5:48989", Profile{Width: 2560, Height: 1440, FPS: 60, Bitrate: 40000}, false, ihd, true)
	if flagVal(argsFallback, "--video-codec") != "H.264" {
		t.Fatalf("expected H.264 fallback, got: %v", argsFallback)
	}

	wyse := HardwareProfile{Vendor: "intel", VAAPIDriver: "i965", Codecs: []string{"H.264"}, HardwareDecode: true, MaxBitrateKbps: 32000, LegacyIntelXorg: true}
	argsWyse := streamArgumentsWithHardware("192.168.1.5:48989", Profile{Width: 2560, Height: 1440, FPS: 60, Bitrate: 40000}, false, wyse, false)
	if flagVal(argsWyse, "--video-codec") != "H.264" || flagVal(argsWyse, "--bitrate") != "32000" {
		t.Fatalf("Wyse must lock H.264 and cap bitrate to 32000, got: %v", argsWyse)
	}

	soft := HardwareProfile{Vendor: "unknown", Codecs: []string{"H.264"}, HardwareDecode: false, MaxBitrateKbps: 20000}
	argsSoft := streamArgumentsWithHardware("192.168.1.5:48989", Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 25000}, false, soft, false)
	if flagVal(argsSoft, "--video-decoder") != "software" || flagVal(argsSoft, "--video-codec") != "H.264" || flagVal(argsSoft, "--bitrate") != "20000" {
		t.Fatalf("unexpected software fallback args: %v", argsSoft)
	}
}

func TestResolveReceiverDirsBackwardCompatibility(t *testing.T) {
	tmp := t.TempDir()
	cfg := filepath.Join(tmp, "cfg")
	data := filepath.Join(tmp, "data")

	// Clean install uses screenbridge-receiver.
	s, d := resolveReceiverDirs(cfg, data)
	if filepath.Base(s) != "screenbridge-receiver" || filepath.Base(d) != "screenbridge-receiver" {
		t.Fatalf("clean install should use screenbridge-receiver, got %s %s", s, d)
	}

	// Empty new directory must NOT shadow populated legacy wyse-receiver identity files.
	if err := os.MkdirAll(filepath.Join(cfg, "screenbridge-receiver"), 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.MkdirAll(filepath.Join(cfg, "wyse-receiver"), 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(cfg, "wyse-receiver", "agent.json"), []byte(`{"device_id":"abc"}`), 0o600); err != nil {
		t.Fatal(err)
	}
	s, d = resolveReceiverDirs(cfg, data)
	if filepath.Base(s) != "wyse-receiver" || filepath.Base(d) != "wyse-receiver" {
		t.Fatalf("populated legacy install must not be shadowed by empty new dir, got %s %s", s, d)
	}
}

func TestEvdevTouchMapsPhysicalPanelToRotatedDesktop(t *testing.T) {
	for _, tc := range []struct {
		angle int
		want  []touchContact
	}{
		{0, []touchContact{{2, 0, 0}, {7, 65535, 65535}, {1, 1200, 2345}}},
		{90, []touchContact{{2, 0, 65535}, {7, 65535, 0}, {1, 2345, 64335}}},
		{180, []touchContact{{2, 65535, 65535}, {7, 0, 0}, {1, 64335, 63190}}},
		{270, []touchContact{{2, 65535, 0}, {7, 0, 65535}, {1, 63190, 1200}}},
	} {
		contacts := []touchContact{{2, 0, 0}, {7, 65535, 65535}, {1, 1200, 2345}}
		orientEvdevContacts(contacts, tc.angle)
		if !slices.Equal(contacts, tc.want) {
			t.Fatalf("rotation %d: got %v want %v", tc.angle, contacts, tc.want)
		}
		orientEvdevContacts(nil, tc.angle)
	}
}

func TestEvdevMultiTouchAndCoalescing(t *testing.T) {
	// INPUT_PROP_DIRECT (bit 1 = 0x2) required; touchpad (INPUT_PROP_POINTER = 0x1) rejected
	if !hasDirectTouchProp("2", 64) {
		t.Fatal("expected INPUT_PROP_DIRECT (0x2) to match")
	}
	if hasDirectTouchProp("1", 64) {
		t.Fatal("touchpad INPUT_PROP_POINTER (0x1) must NOT match direct touchscreen")
	}

	// ABS_MT_POSITION_X=0x35 (bit 53), ABS_MT_POSITION_Y=0x36 (bit 54) => (1<<53)|(1<<54) = 0x60000000000000
	if !hasMultiTouchAbsCaps("60000000000000", 64) {
		t.Fatal("expected 64-bit multitouch sysfs bitmask to match")
	}
	if hasMultiTouchAbsCaps("3", 64) {
		t.Fatal("single-axis ABS_X|ABS_Y should not match multitouch")
	}
	// 24-byte input_event decoding
	raw := make([]byte, 24)
	binary.LittleEndian.PutUint16(raw[16:18], evAbs)
	binary.LittleEndian.PutUint16(raw[18:20], absMTPositionX)
	binary.LittleEndian.PutUint32(raw[20:24], 500)
	ev, ok := decodeLinuxInputEvent(raw)
	if !ok || ev.Type != evAbs || ev.Code != absMTPositionX || ev.Value != 500 {
		t.Fatalf("unexpected decoded event: %+v ok=%v", ev, ok)
	}

	st := newEvdevMTState(absAxisRange{Min: 0, Max: 1000}, absAxisRange{Min: 0, Max: 2000}, true)
	t0 := time.Unix(1700000000, 0)

	// Finger 0 DOWN at (500, 1000) -> normalized (32768, 32768)
	st.Feed(linuxInputEvent{evAbs, absMTSlot, 0}, t0)
	st.Feed(linuxInputEvent{evAbs, absMTTrackingID, 10}, t0)
	st.Feed(linuxInputEvent{evAbs, absMTPositionX, 500}, t0)
	st.Feed(linuxInputEvent{evAbs, absMTPositionY, 1000}, t0)
	snap, emit := st.Feed(linuxInputEvent{evSyn, synReport, 0}, t0)
	if !emit || len(snap.Contacts) != 1 || snap.Contacts[0].ID != 0 || snap.Contacts[0].X != 32768 || snap.Contacts[0].Y != 32768 {
		t.Fatalf("unexpected down snapshot: %+v emit=%v", snap, emit)
	}

	// Pure MOVE 3ms later must be coalesced (suppressed)
	t1 := t0.Add(3 * time.Millisecond)
	st.Feed(linuxInputEvent{evAbs, absMTPositionX, 600}, t1)
	if _, emit := st.Feed(linuxInputEvent{evSyn, synReport, 0}, t1); emit {
		t.Fatal("expected MOVE within 8ms window to be coalesced")
	}

	// Pure MOVE 10ms after down must emit
	t2 := t0.Add(10 * time.Millisecond)
	st.Feed(linuxInputEvent{evAbs, absMTPositionX, 1000}, t2)
	snap, emit = st.Feed(linuxInputEvent{evSyn, synReport, 0}, t2)
	if !emit || len(snap.Contacts) != 1 || snap.Contacts[0].X != 65535 {
		t.Fatalf("expected MOVE after 10ms to emit X=65535, got %+v emit=%v", snap, emit)
	}

	// UP 2ms later MUST emit immediately (topology change bypasses move coalesce)
	t3 := t2.Add(2 * time.Millisecond)
	st.Feed(linuxInputEvent{evAbs, absMTTrackingID, -1}, t3)
	snap, emit = st.Feed(linuxInputEvent{evSyn, synReport, 0}, t3)
	if !emit || len(snap.Contacts) != 0 {
		t.Fatalf("expected immediate empty contacts on UP, got %+v emit=%v", snap, emit)
	}

	// Reusing slot 0 with a new tracking ID must allocate a distinct contact ID and SYN_DROPPED must cancel gesture
	t4 := t3.Add(2 * time.Millisecond)
	st.Feed(linuxInputEvent{evAbs, absMTSlot, 0}, t4)
	st.Feed(linuxInputEvent{evAbs, absMTTrackingID, 11}, t4)
	st.Feed(linuxInputEvent{evAbs, absMTPositionX, 250}, t4)
	st.Feed(linuxInputEvent{evAbs, absMTPositionY, 500}, t4)
	snap, emit = st.Feed(linuxInputEvent{evSyn, synReport, 0}, t4)
	if !emit || len(snap.Contacts) != 1 || snap.Contacts[0].ID == 0 {
		t.Fatalf("slot reuse with new tracking ID must allocate fresh contact ID != 0, got %+v emit=%v", snap, emit)
	}
	snap, emit = st.Feed(linuxInputEvent{evSyn, synDropped, 0}, t4.Add(time.Millisecond))
	if !emit || !snap.Canceled || len(snap.Contacts) != 0 {
		t.Fatalf("SYN_DROPPED must cancel active gesture immediately, got %+v emit=%v", snap, emit)
	}
}

func TestTouchStreamEndpointDeliversNDJSONFrames(t *testing.T) {
	dir := t.TempDir()
	token := "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
	a := &Agent{
		stateDir:       dir,
		dataDir:        dir,
		controlOnly:    true,
		platformPlayer: "fake-player",
		saved:          Saved{DeviceID: "0123456789abcdef0123456789abcdef", Paired: map[string]bool{digest(token): true}},
		lease:          controlcore.Lease{ID: "lease-stream-1", Owner: digest(token), Peer: "127.0.0.1", Explicit: true, Expires: time.Now().Add(time.Minute)},
		outputs:        make(map[string]*outputSession),
	}
	a.status = Status{
		DeviceID:   a.saved.DeviceID,
		Generation: 3,
		Displays:   []Display{{Connector: "DISPLAY1", Active: true, Primary: true, Current: Mode{1920, 1080, 60}}},
	}
	ctxCancel, cancelSession := context.WithCancel(context.Background())
	defer cancelSession()
	a.outputs["DISPLAY1"] = &outputSession{
		outputStatus: outputStatus{Connector: "DISPLAY1", State: "rendering_unverified", Profile: &Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 20000}},
		request:      outputRequest{Connector: "DISPLAY1", Generation: 3, VideoPort: 48989},
		cancel:       cancelSession,
		done:         ctxCancel.Done(),
		playerPID:    1234,
	}

	srv := httptest.NewServer(http.HandlerFunc(a.handle))
	defer srv.Close()

	reqCtx, cancelReq := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancelReq()
	body, _ := json.Marshal(map[string]any{"connector": "DISPLAY1", "video_port": 48989})
	req, _ := http.NewRequestWithContext(reqCtx, http.MethodPost, srv.URL+"/v3/touch/stream", bytes.NewReader(body))
	req.Header.Set("Authorization", "Bearer "+token)
	req.Header.Set(leaseHeader, "lease-stream-1")
	req.RemoteAddr = "192.0.2.5:12345"

	// Inject matching peer into lease since httptest connects from 127.0.0.1.
	a.mu.Lock()
	a.lease.Peer = "127.0.0.1"
	a.mu.Unlock()

	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatalf("stream request failed: %v", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK || !strings.HasPrefix(resp.Header.Get("Content-Type"), "application/x-ndjson") {
		t.Fatalf("unexpected stream response: status=%d content-type=%s", resp.StatusCode, resp.Header.Get("Content-Type"))
	}

	scanner := bufio.NewScanner(resp.Body)
	if !scanner.Scan() {
		t.Fatalf("expected initial epoch handshake line, err=%v", scanner.Err())
	}
	var handshake struct {
		Epoch  string          `json:"epoch"`
		Frames []touchSnapshot `json:"frames"`
	}
	if err := json.Unmarshal(scanner.Bytes(), &handshake); err != nil || handshake.Epoch == "" {
		t.Fatalf("invalid handshake line: %q err=%v", scanner.Text(), err)
	}

	// Push a live touch frame and verify immediate delivery on the open stream.
	a.acceptTouchFrame(touchFrame{
		Epoch:         handshake.Epoch,
		touchSnapshot: touchSnapshot{Contacts: []touchContact{{ID: 1, X: 12345, Y: 54321}}},
	}, time.Now())

	if !scanner.Scan() {
		t.Fatalf("expected streamed touch frame line, err=%v", scanner.Err())
	}
	var msg struct {
		Epoch  string          `json:"epoch"`
		Frames []touchSnapshot `json:"frames"`
	}
	if err := json.Unmarshal(scanner.Bytes(), &msg); err != nil {
		t.Fatalf("invalid touch frame JSON: %v", err)
	}
	if msg.Epoch != handshake.Epoch || len(msg.Frames) != 1 || len(msg.Frames[0].Contacts) != 1 || msg.Frames[0].Contacts[0].X != 12345 {
		t.Fatalf("unexpected streamed touch payload: %+v", msg)
	}
	cancelReq()
}

func TestPlayerEvidenceTelemetryParsing(t *testing.T) {
	evWin := playerEvidence{width: 2560, height: 1440, windows: true}
	// Capability error mentioning AV1 must NOT trigger false-positive AV1 codec telemetry.
	evWin.observe("GPU doesn't support AV1 decoding")
	evWin.observe("Video stream is 2560x1440x60 (format 0x400)")
	evWin.observe("Received first video packet after 18 ms")
	if !evWin.observe("Reinit context to 2560x1440, pix_fmt: d3d11") {
		t.Fatal("expected Win64 playerEvidence to reach ready")
	}
	if evWin.codec != "HEVC 4:4:4" || evWin.decoder != "d3d11" {
		t.Fatalf("unexpected Win64 telemetry: codec=%q decoder=%q", evWin.codec, evWin.decoder)
	}

	evLinux := playerEvidence{width: 1920, height: 1080, windows: false}
	evLinux.observe("Video stream is 1920x1080x60 (format 0x1)")
	evLinux.observe("Wyse pinned output ready")
	if !evLinux.observe("Reinit context to 1920x1080, pix_fmt: vaapi") {
		t.Fatal("expected Linux playerEvidence to reach ready")
	}
	if evLinux.codec != "H.264" || evLinux.decoder != "vaapi" {
		t.Fatalf("unexpected Linux telemetry: codec=%q decoder=%q", evLinux.codec, evLinux.decoder)
	}
}

func TestRefreshDoesNotBlockInfoDuringSlowDisplayProbe(t *testing.T) {
	started := make(chan struct{})
	release := make(chan struct{})
	a := &Agent{
		stateDir: t.TempDir(),
		dataDir:  t.TempDir(),
		platformDisplays: func() []Display {
			close(started)
			<-release
			return []Display{{Connector: "DP1", Active: true, Primary: true, Current: Mode{1920, 1080, 60}}}
		},
	}

	done := make(chan struct{})
	go func() {
		defer close(done)
		a.refresh()
	}()
	<-started

	// While refresh() is blocked inside slow display probing, GET /v1/info must respond immediately without waiting.
	infoDone := make(chan int, 1)
	go func() {
		w := httptest.NewRecorder()
		r := httptest.NewRequest(http.MethodGet, "/v1/info", nil)
		a.handle(w, r)
		infoDone <- w.Code
	}()

	select {
	case code := <-infoDone:
		if code != http.StatusOK {
			t.Fatalf("expected 200 from /v1/info during slow probe, got %d", code)
		}
	case <-time.After(300 * time.Millisecond):
		close(release)
		t.Fatal("/v1/info was blocked by Agent.mu while refresh() probed displays")
	}
	close(release)
	<-done
}
