package main

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"testing"
	"time"

	"wyse-receiver/internal/controlcore"
)

func TestAndroidPlaybackLifecycle(t *testing.T) {
	now := time.Now()
	bridge := &androidPlayback{dir: t.TempDir()}
	mode := Mode{Width: 1280, Height: 720, Rate: 60}
	display := Display{Connector: "primary", Active: true, Primary: true, Current: mode, Modes: []Mode{mode}}
	owner := strings.Repeat("a", 64)
	a := Agent{controlOnly: true, androidPlayback: bridge, lease: controlcore.Lease{Owner: owner, Peer: "192.168.1.25"},
		status: Status{Displays: []Display{display}}}
	if a.supportsOutputSessions() {
		t.Fatal("unready Android player advertised playback")
	}
	if err := os.WriteFile(bridge.path("ready"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	if !a.supportsOutputSessions() {
		t.Fatal("ready Android player should advertise playback for the supported mode")
	}
	in := outputRequest{Connector: "primary", VideoPort: managedVideoPort, Profile: Profile{Width: 1280, Height: 720, FPS: 60, Bitrate: 12000}}
	writeReport := func(id, state string) {
		t.Helper()
		payload, err := json.Marshal(androidPlaybackReport{ID: id, State: state})
		if err != nil {
			t.Fatal(err)
		}
		if err = atomicWrite(bridge.path("report"), payload); err != nil {
			t.Fatal(err)
		}
	}
	if err := a.startOutputLocked(owner, a.lease.Peer, a.lease.ID, in, display, "8421"); err != nil {
		t.Fatal(err)
	}
	pairID := bridge.request.ID
	if bridge.request.Host != a.lease.Peer || bridge.request.Peer != owner || a.outputs[in.Connector].State != "video_pairing" {
		t.Fatalf("pairing is not bound to the current lease: %+v", bridge.request)
	}
	writeReport(pairID, "paired")
	a.refreshAndroidPlaybackLocked(now)
	if bridge.request.ID != "" || a.outputs[in.Connector].State != "waiting_host" {
		t.Fatal("Android pairing did not return to waiting")
	}
	for report, code := range map[string]string{
		"pair_transport_failed": "VIDEO_PAIR_TRANSPORT_FAILED",
		"pair_rejected":         "VIDEO_PAIR_REJECTED",
		"pair_storage_failed":   "VIDEO_PAIR_STORAGE_FAILED",
	} {
		if err := a.startOutputLocked(owner, a.lease.Peer, a.lease.ID, in, display, "8421"); err != nil {
			t.Fatal(err)
		}
		writeReport(bridge.request.ID, report)
		a.refreshAndroidPlaybackLocked(now)
		if bridge.request.ID != "" || a.outputs[in.Connector].LastError != code {
			t.Fatalf("pair failure %s did not retain its diagnosis", report)
		}
	}
	for report, code := range map[string]string{
		"pair_required":         "VIDEO_PAIR_REQUIRED",
		"failed":                "PLAYER_EXIT",
		"desktop_unavailable":   "VIDEO_DESKTOP_UNAVAILABLE",
		"desktop_launch_failed": "VIDEO_DESKTOP_LAUNCH_FAILED",
		"decoder_failed":        "VIDEO_DECODER_FAILED",
		"stream_rtsp_failed":    "VIDEO_RTSP_FAILED",
		"stream_video_failed":   "VIDEO_STREAM_SETUP_FAILED",
		"stream_no_video":       "VIDEO_NO_TRAFFIC",
		"stream_no_frame":       "VIDEO_NO_FRAME",
		"stream_terminated":     "VIDEO_STREAM_TERMINATED",
	} {
		if err := a.startOutputLocked(owner, a.lease.Peer, a.lease.ID, in, display, ""); err != nil {
			t.Fatal(err)
		}
		writeReport(bridge.request.ID, report)
		a.refreshAndroidPlaybackLocked(now)
		if bridge.request.ID != "" || a.outputs[in.Connector].LastError != code {
			t.Fatalf("playback failure %s did not retain its diagnosis", report)
		}
	}
	a.coverOwnerOutputsLocked(owner)
	in.Profile.PerformanceOverlay = true
	if err := a.startOutputLocked(owner, a.lease.Peer, a.lease.ID, in, display, ""); err != nil {
		t.Fatal(err)
	}
	writeReport(pairID, "pair_required")
	a.refreshAndroidPlaybackLocked(now)
	if a.outputs[in.Connector].State != "starting" || a.outputs[in.Connector].LastError != "" || bridge.request.ID == "" {
		t.Fatal("stale certificate mismatch invalidated the new playback request")
	}
	writeReport(pairID, "first_frame")
	a.refreshAndroidPlaybackLocked(now)
	if a.outputs[in.Connector].State != "starting" || !a.outputs[in.Connector].covered {
		t.Fatal("stale frame callback changed the active request or removed the cover")
	}
	writeReport(bridge.request.ID, "first_frame")
	a.refreshAndroidPlaybackLocked(now)
	if a.outputs[in.Connector].State != "streaming" || a.outputs[in.Connector].covered {
		t.Fatal("first-frame acknowledgement did not reveal the matching request")
	}
	active := a.outputs[in.Connector]
	if active.Codec != "H.264" || active.Decoder != "MediaCodec" || active.ConnectMs < 1 || !bridge.request.Profile.PerformanceOverlay {
		t.Fatal("missing Android metadata")
	}
	for _, id := range []string{pairID, bridge.request.ID} {
		data := []byte(`{"id":"` + id + `","stats":{"received_fps":55,"decoded_fps":54,"rendered_fps":52,"avg_decode_ms":3.5,"pacer_dropped":2,"idr_requests":1}}`)
		if err := atomicWrite(bridge.path("stats"), data); err != nil {
			t.Fatal(err)
		}
		a.applyAndroidStatsLocked(bridge.readStats())
		if (id == pairID) != (active.Stats == nil) {
			t.Fatal("wrong slot or stale Android report")
		}
	}
	if active.Stats.RenderedFPS != 52 || *active.Stats.IDRRequests != 1 || active.Stats.NetworkDropped != nil {
		t.Fatal("invalid MediaCodec stats")
	}
	a.refreshAndroidPlaybackLocked(now.Add(androidHeartbeat + time.Second))
	if _, err := os.Stat(bridge.path("request")); !os.IsNotExist(err) || a.outputs[in.Connector].LastError != "PLAYER_EXIT" {
		t.Fatal("missing heartbeat did not clear the session")
	}
}

func TestAndroidPlaybackFilesAreBoundedAndStrict(t *testing.T) {
	bridge := &androidPlayback{dir: t.TempDir()}
	write := func(name, data string) {
		t.Helper()
		if err := os.WriteFile(bridge.path(name), []byte(data), 0600); err != nil {
			t.Fatal(err)
		}
	}
	const report = `{"id":"slot","state":"first_frame"}`
	for _, invalid := range []string{report + "{}", report + "!", report + strings.Repeat(" ", 257-len(report)),
		`{"id":"slot","state":"first_frame","other":true}`} {
		write("report", invalid)
		if _, ok := bridge.readReport(&androidPlaybackReport{}); ok {
			t.Fatal("accepted malformed or oversized control report")
		}
	}
	write("report", report+strings.Repeat(" ", 256-len(report)))
	if _, ok := bridge.readReport(&androidPlaybackReport{}); !ok {
		t.Fatal("rejected a valid report at the byte limit")
	}
	for _, field := range []string{`"network_dropped":-1`, `"avg_decode_ms":10001`, `"avg_render_ms":10000.01`, `"extra":1`} {
		write("stats", `{"id":"slot","stats":{"idr_requests":0,`+field+`}}`)
		if len(bridge.readStats()) != 0 {
			t.Fatalf("accepted bad stats field %s", field)
		}
	}
	write("stats", `{"id":"slot","stats":{"idr_requests":0,"avg_decode_ms":10000,"avg_render_ms":null}}`)
	if len(bridge.readStats()) != 1 {
		t.Fatal("rejected a valid latency or missing timing")
	}
}

func TestAndroidHostPresenceBeforePlayback(t *testing.T) {
	const token = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
	const other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
	bridge := &androidPlayback{dir: t.TempDir()}
	mode := Mode{Width: 1080, Height: 1920, Rate: 60.0000038}
	display := Display{Connector: "primary", Active: true, Primary: true, Current: mode, Modes: []Mode{mode}}
	a := &Agent{controlOnly: true, stateDir: t.TempDir(), androidPlayback: bridge,
		platformDisplays: func() []Display { return []Display{display} },
		saved:            Saved{Paired: map[string]bool{digest(token): true, digest(other): true}}}
	a.updateDisplaysLocked([]Display{display})
	if err := os.WriteFile(bridge.path("ready"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	presence := map[string]string{"state": "online"}
	const path = "/v1/host/presence"
	modernPresence := func(token, lease string) *httptest.ResponseRecorder {
		body, _ := json.Marshal(presence)
		r := httptest.NewRequest(http.MethodPut, path, bytes.NewReader(body))
		r.Header.Set(clientProtocolHeader, "3")
		if token != "" {
			r.Header.Set("Authorization", "Bearer "+token)
		}
		if lease != "" {
			r.Header.Set(leaseHeader, lease)
		}
		w := httptest.NewRecorder()
		a.handle(w, r)
		return w
	}
	if response := leaseCall(a, http.MethodPut, path, "", "", presence); response.Code != 401 {
		t.Fatalf("unauthenticated presence returned %d: %s", response.Code, response.Body)
	}
	if response := modernPresence(token, ""); response.Code != 409 {
		t.Fatalf("presence without a lease returned %d: %s", response.Code, response.Body)
	}
	if response := leaseCall(a, http.MethodPut, path, token, "", presence); response.Code != 409 || a.lease.Owner != "" {
		t.Fatalf("presence without protocol header incorrectly acquired a lease: %d %s", response.Code, response.Body)
	}
	if response := leaseCall(a, http.MethodPost, "/v3/lease/acquire", token, "", nil); response.Code != 200 {
		t.Fatal(response.Body.String())
	}
	lease := a.lease.ID
	if response := leaseCall(a, http.MethodPut, path, other, lease, presence); response.Code != 409 {
		t.Fatalf("competing host presence returned %d: %s", response.Code, response.Body)
	}
	if response := modernPresence(token, lease); response.Code != 200 {
		t.Fatalf("receiver rejected the sender's mandatory presence request: %d %s", response.Code, response.Body)
	}
	request := outputRequest{Connector: display.Connector, Generation: a.status.Generation,
		VideoPort: managedVideoPort, Profile: Profile{Width: 1080, Height: 1920, FPS: 60, Bitrate: 20000}}
	if response := leaseCall(a, http.MethodPost, "/v2/output/pair", token, lease, request); response.Code != 202 {
		t.Fatalf("video pairing after presence failed: %d %s", response.Code, response.Body)
	}
	if bridge.request.PIN == "" || a.outputs[display.Connector].State != "video_pairing" {
		t.Fatal("presence did not lead to an Android video-pairing request")
	}
	if response := leaseCall(a, http.MethodPost, "/v2/output/stop", token, lease, map[string]string{"connector": display.Connector}); response.Code != 200 {
		t.Fatal(response.Body.String())
	}
	if response := leaseCall(a, http.MethodPost, "/v3/lease/release", token, lease, nil); response.Code != 200 || a.lease.Owner != "" || bridge.request.ID != "" {
		t.Fatal("failed to release Android playback")
	}
}

func TestAndroidExtendedFHDModes(t *testing.T) {
	bridge := &androidPlayback{dir: t.TempDir()}
	if err := os.WriteFile(bridge.path("ready"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	for _, test := range []struct {
		width, height int
		supported     bool
	}{
		{1080, 2160, true}, {2160, 1080, true}, {1920, 1080, true},
		{1082, 2160, true}, {1080, 2162, true}, {1079, 2160, false},
		{2400, 1080, true}, {1440, 2560, true}, {3842, 2160, false}, {2162, 2162, false},
	} {
		display := Display{Connector: "primary", Active: true, Primary: true, Current: Mode{test.width, test.height, 60}}
		profile := Profile{Width: test.width, Height: test.height, FPS: 60, Bitrate: 16000}
		if (len(bridge.blockers([]Display{display}, time.Now())) == 0) != test.supported || androidProfile(profile) != test.supported {
			t.Errorf("Android display and profile should agree on support for %dx%d: %t", test.width, test.height, test.supported)
		}
	}
}
