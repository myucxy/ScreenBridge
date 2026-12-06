package main

import (
	"encoding/json"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
	"unicode/utf8"
)

func TestSelectCastTargetDisplayIdleFirstArbitration(t *testing.T) {
	dp1 := Display{Connector: "DP1", Primary: true, Active: true, Number: 1, X: 0, Y: 0, Current: Mode{1920, 1080, 60}}
	dp2 := Display{Connector: "DP2", Primary: false, Active: true, Number: 2, X: 1920, Y: 0, Current: Mode{2560, 1440, 60}}
	displays := []Display{dp1, dp2}

	// 1. All idle -> prefer primary display.
	target, ok := selectCastTargetDisplay(displays, map[string]bool{}, false)
	if !ok || target.Connector != "DP1" {
		t.Fatalf("expected primary DP1 when all idle, got %q ok=%v", target.Connector, ok)
	}

	// 2. Primary extending Windows + secondary idle -> route cast to idle secondary DP2.
	target, ok = selectCastTargetDisplay(displays, map[string]bool{"DP1": true}, false)
	if !ok || target.Connector != "DP2" {
		t.Fatalf("expected idle secondary DP2 when DP1 extending, got %q ok=%v", target.Connector, ok)
	}

	// 3. Secondary extending Windows + primary idle -> route cast to idle primary DP1.
	target, ok = selectCastTargetDisplay(displays, map[string]bool{"DP2": true}, false)
	if !ok || target.Connector != "DP1" {
		t.Fatalf("expected idle primary DP1 when DP2 extending, got %q ok=%v", target.Connector, ok)
	}

	// 4. All online displays extending Windows -> pause casting (ok=false).
	if _, ok = selectCastTargetDisplay(displays, map[string]bool{"DP1": true, "DP2": true}, false); ok {
		t.Fatal("expected no cast target when all displays are extending Windows")
	}

	// 5. Legacy single-display Windows stream active -> pause casting.
	if _, ok = selectCastTargetDisplay(displays, map[string]bool{}, true); ok {
		t.Fatal("expected no cast target during legacy Windows streaming")
	}

	// 6. Primary extending, secondary LinkBad or inactive -> pause casting.
	badDP2 := dp2
	badDP2.LinkBad = true
	if _, ok = selectCastTargetDisplay([]Display{dp1, badDP2}, map[string]bool{"DP1": true}, false); ok {
		t.Fatal("expected LinkBad display to be skipped")
	}
	inactiveDP2 := dp2
	inactiveDP2.Active = false
	if _, ok = selectCastTargetDisplay([]Display{dp1, inactiveDP2}, map[string]bool{"DP1": true}, false); ok {
		t.Fatal("expected inactive display to be skipped")
	}
}

func TestCastAdvertisedResolutionCap(t *testing.T) {
	uhd := Display{Current: Mode{3840, 2160, 60}}
	if w, h := castAdvertisedResolution(uhd, false); w != 3840 || h != 2160 {
		t.Fatalf("solo UHD display should keep 3840x2160, got %dx%d", w, h)
	}
	if w, h := castAdvertisedResolution(uhd, true); w != 1920 || h != 1080 {
		t.Fatalf("concurrent Windows stream should cap cast hint to 1920x1080, got %dx%d", w, h)
	}
	hd := Display{Current: Mode{1366, 768, 60}}
	if w, h := castAdvertisedResolution(hd, true); w != 1366 || h != 768 {
		t.Fatalf("smaller display should retain native 1366x768, got %dx%d", w, h)
	}
}

func TestValidateDLNAMediaURL(t *testing.T) {
	valid := []string{
		"http://192.168.1.50:8080/media/movie.mp4",
		"https://cdn.example.com/live/stream.m3u8?token=abc&quality=1080",
	}
	for _, raw := range valid {
		if _, err := validateDLNAMediaURL(raw); err != nil {
			t.Fatalf("expected valid URL %q, got error: %v", raw, err)
		}
	}

	rejected := []string{
		"",
		"   ",
		"file:///etc/passwd",
		"pipe://1",
		"ftp://192.168.1.5/video.mp4",
		"--script=/tmp/evil.lua",
		"http://192.168.1.5/a\nb",
		"http://192.168.1.5/a\x00b",
		"http://localhost:8080/video.mp4",
		"http://sub.localhost/video.mp4",
		"http://127.0.0.1:8080/video.mp4",
		"http://[::1]:8080/video.mp4",
		"http://0.0.0.0:8080/video.mp4",
		"http://169.254.169.254/latest/meta-data",
		"http://[fe80::1]:8080/video.mp4",
		"http://0x7f000001/video.mp4",
		"http://2130706433/video.mp4",
		"http://0177.0.0.1/video.mp4",
		"http://127.1/video.mp4",
		"https://192.168.1.20:47995/v1/status",
		"http://192.168.1.5/" + strings.Repeat("a", 4100),
	}
	for _, raw := range rejected {
		if got, err := validateDLNAMediaURL(raw); err == nil {
			t.Fatalf("expected URL %q to be rejected, but got %q", raw, got)
		}
	}

	if !isLANClientIP(net.ParseIP("192.168.1.25")) || !isLANClientIP(net.ParseIP("10.0.0.5")) {
		t.Fatal("private LAN IP should be accepted for SSDP")
	}
	if isLANClientIP(net.ParseIP("8.8.8.8")) || isLANClientIP(net.ParseIP("127.0.0.1")) {
		t.Fatal("public or loopback IP should be rejected for SSDP")
	}
}

func TestDLNAHTTPSOAPEndpoints(t *testing.T) {
	r := &dlnaRenderer{
		udn:          "uuid:12345678-1234-1234-1234-1234567890ab",
		friendlyName: "ScreenBridge (DP2)",
		available:    true,
		state:        "STOPPED",
		volume:       80,
	}

	// Description XML
	w := httptest.NewRecorder()
	r.handleDescription(w, httptest.NewRequest(http.MethodGet, "/description.xml", nil))
	if w.Code != http.StatusOK || !strings.Contains(w.Body.String(), "MediaRenderer:1") || !strings.Contains(w.Body.String(), "ScreenBridge (DP2)") {
		t.Fatalf("unexpected description response: code=%d body=%s", w.Code, w.Body.String())
	}

	// SetAVTransportURI rejects unsafe scheme
	badBody := `<CurrentURI>file:///etc/shadow</CurrentURI>`
	req := httptest.NewRequest(http.MethodPost, "/upnp/control/avtransport", strings.NewReader(badBody))
	req.Header.Set("SOAPACTION", `"urn:schemas-upnp-org:service:AVTransport:1#SetAVTransportURI"`)
	w = httptest.NewRecorder()
	r.handleAVTransportControl(w, req)
	if w.Code != http.StatusInternalServerError || !strings.Contains(w.Body.String(), "<errorCode>716</errorCode>") {
		t.Fatalf("expected UPnP 716 fault for unsafe URL, got code=%d body=%s", w.Code, w.Body.String())
	}

	// SetAVTransportURI accepts valid URL with CDATA, namespace prefix, and long UTF-8 Chinese title
	longChinese := strings.Repeat("测试中文投屏标题", 15) // 120 runes > 80
	goodBody := `<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><u:SetAVTransportURI xmlns:u="urn:schemas-upnp-org:service:AVTransport:1"><u:CurrentURI><![CDATA[http://192.168.1.88:9000/v.mp4?a=1&b=2]]></u:CurrentURI><u:CurrentURIMetaData>&lt;DIDL-Lite&gt;&lt;item&gt;&lt;dc:title&gt;` + longChinese + `&lt;/dc:title&gt;&lt;/item&gt;&lt;/DIDL-Lite&gt;</u:CurrentURIMetaData></u:SetAVTransportURI></s:Body></s:Envelope>`
	req = httptest.NewRequest(http.MethodPost, "/upnp/control/avtransport", strings.NewReader(goodBody))
	req.Header.Set("SOAPACTION", `"urn:schemas-upnp-org:service:AVTransport:1#SetAVTransportURI"`)
	w = httptest.NewRecorder()
	r.handleAVTransportControl(w, req)
	if w.Code != http.StatusOK {
		t.Fatalf("expected 200 OK for valid SetAVTransportURI, got code=%d body=%s", w.Code, w.Body.String())
	}
	if r.currentURI != "http://192.168.1.88:9000/v.mp4?a=1&b=2" {
		t.Fatalf("unexpected parsed URI: %q", r.currentURI)
	}
	if !utf8.ValidString(r.currentTitle) || len([]rune(r.currentTitle)) != 80 {
		t.Fatalf("expected valid 80-rune UTF-8 title, got len=%d valid=%v title=%q", len([]rune(r.currentTitle)), utf8.ValidString(r.currentTitle), r.currentTitle)
	}

	// Unavailable renderer rejects SetAVTransportURI with 701
	r.available = false
	req = httptest.NewRequest(http.MethodPost, "/upnp/control/avtransport", strings.NewReader(goodBody))
	req.Header.Set("SOAPACTION", `"urn:schemas-upnp-org:service:AVTransport:1#SetAVTransportURI"`)
	w = httptest.NewRecorder()
	r.handleAVTransportControl(w, req)
	if w.Code != http.StatusInternalServerError || !strings.Contains(w.Body.String(), "<errorCode>701</errorCode>") {
		t.Fatalf("expected UPnP 701 when all displays busy, got code=%d body=%s", w.Code, w.Body.String())
	}

	// RenderingControl GetVolume / SetVolume / SetMute
	req = httptest.NewRequest(http.MethodPost, "/upnp/control/rendering", strings.NewReader(`<DesiredVolume>55</DesiredVolume>`))
	req.Header.Set("SOAPACTION", `"urn:schemas-upnp-org:service:RenderingControl:1#SetVolume"`)
	w = httptest.NewRecorder()
	r.handleRenderingControl(w, req)
	if w.Code != http.StatusOK || r.volume != 55 {
		t.Fatalf("SetVolume failed: code=%d vol=%d", w.Code, r.volume)
	}
	req = httptest.NewRequest(http.MethodPost, "/upnp/control/rendering", strings.NewReader(`<DesiredMute>1</DesiredMute>`))
	req.Header.Set("SOAPACTION", `"urn:schemas-upnp-org:service:RenderingControl:1#SetMute"`)
	w = httptest.NewRecorder()
	r.handleRenderingControl(w, req)
	if w.Code != http.StatusOK || !r.muted {
		t.Fatalf("SetMute failed: code=%d muted=%v", w.Code, r.muted)
	}
}

func TestAgentCastArbitrationConflictsAndPower(t *testing.T) {
	dp1 := Display{Connector: "DP1", Primary: true, Active: true, EDIDHash: "edid-1", Number: 1, X: 0, Y: 0, Current: Mode{1920, 1080, 60}, Modes: []Mode{{1920, 1080, 60}}}
	dp2 := Display{Connector: "DP2", Primary: false, Active: true, EDIDHash: "edid-2", Number: 2, X: 1920, Y: 0, Current: Mode{1920, 1080, 60}, Modes: []Mode{{1920, 1080, 60}}}
	token := strings.Repeat("b", 64)
	done1 := make(chan struct{})
	a := Agent{
		stateDir: t.TempDir(),
		saved:    Saved{DeviceID: "dev-1", TokenHash: digest(token), Host: "192.168.1.10"},
		status: Status{
			State:      "waiting_host",
			Generation: 3,
			Display:    dp1,
			Displays:   []Display{dp1, dp2},
		},
		outputs: map[string]*outputSession{
			"DP1": {
				outputStatus: outputStatus{Connector: "DP1", State: "streaming"},
				request:      outputRequest{Connector: "DP1", EDID: "edid-1"},
				display:      dp1,
				done:         done1,
				cancel:       func() { close(done1) },
			},
		},
		power: displayPower{state: "on", run: func(...string) (string, error) { return "", nil }},
	}

	// Cannot cast onto DP1 while Windows is extending DP1.
	if a.tryBeginExternalCast(&CastStatus{Protocol: "dlna", Connector: "DP1", State: "active"}) {
		t.Fatal("external cast must not preempt active Windows extended display DP1")
	}

	// CAN cast onto idle DP2 concurrently with Windows on DP1.
	if !a.tryBeginExternalCast(&CastStatus{Protocol: "dlna", Connector: "DP2", State: "active", Title: "Clip 1"}) {
		t.Fatal("external cast should be allowed on idle online display DP2")
	}

	// Same protocol on same connector can update (e.g. next episode in DLNA).
	if !a.tryBeginExternalCast(&CastStatus{Protocol: "dlna", Connector: "DP2", State: "active", Title: "Clip 2"}) {
		t.Fatal("same protocol on same connector should allow switching media")
	}

	// Another protocol (airplay) cannot preempt active DLNA cast.
	if a.tryBeginExternalCast(&CastStatus{Protocol: "airplay", Connector: "DP2", State: "active"}) {
		t.Fatal("airplay must not preempt active DLNA cast")
	}

	// Power manager must stay awake while externalCast is active (even if Windows outputs stop).
	delete(a.outputs, "DP1")
	a.power.idleFrom = time.Now().Add(-10 * time.Minute)
	a.updatePowerLocked()
	if !a.power.sleepAt.IsZero() {
		t.Fatal("display must not schedule idle sleep while external cast is active")
	}

	// Windows trying to extend onto cast-occupied DP2 must receive 409 CAST_IN_USE.
	a.controlOnly = true
	a.platformPlayer = t.TempDir() + "/fake"
	a.platformPlaybackBlocker = ""
	// Bypass platform player stat via handleOutputLocked directly by setting controlOnly=false and fake executable.
	a.controlOnly = false
	a.manageStandbyOutputs = true
	fakePlayer := t.TempDir() + "/player"
	if err := atomicWrite(fakePlayer, []byte("ok")); err != nil {
		t.Fatal(err)
	}
	a.platformPlayer = fakePlayer
	// Directly test isConnectorBusyByCastLocked + handleOutputLocked conflict path via legacy /v1/session/apply too.
	reqLegacy := httptest.NewRequest(http.MethodPut, "/v1/session/apply", strings.NewReader(`{"request_id":"req-1","display_generation":3,"stream_profile":{"width":1920,"height":1080,"fps":60,"bitrate_kbps":20000},"layout":"extend"}`))
	reqLegacy.Header.Set("Authorization", "Bearer "+token)
	reqLegacy.RemoteAddr = "192.168.1.10:55555"
	w := httptest.NewRecorder()
	a.handle(w, reqLegacy)
	if w.Code != http.StatusConflict || !strings.Contains(w.Body.String(), "CAST_IN_USE") {
		t.Fatalf("expected 409 CAST_IN_USE on legacy apply during cast, got code=%d body=%s", w.Code, w.Body.String())
	}

	// Unauthenticated POST /v3/cast/stop rejected with 401.
	w = httptest.NewRecorder()
	a.handle(w, httptest.NewRequest(http.MethodPost, "/v3/cast/stop", nil))
	if w.Code != http.StatusUnauthorized {
		t.Fatalf("expected 401 for unauthenticated /v3/cast/stop, got %d", w.Code)
	}

	// Authenticated POST /v3/cast/stop clears active cast.
	reqStop := httptest.NewRequest(http.MethodPost, "/v3/cast/stop", nil)
	reqStop.Header.Set("Authorization", "Bearer "+token)
	reqStop.RemoteAddr = "192.168.1.10:55555"
	w = httptest.NewRecorder()
	a.handle(w, reqStop)
	if w.Code != http.StatusOK {
		t.Fatalf("expected 200 on authenticated /v3/cast/stop, got code=%d body=%s", w.Code, w.Body.String())
	}
	var st Status
	if err := json.Unmarshal(w.Body.Bytes(), &st); err != nil {
		t.Fatal(err)
	}
	if st.ExternalCast != nil || a.externalCast != nil {
		t.Fatalf("expected ExternalCast cleared after /v3/cast/stop, got %+v", st.ExternalCast)
	}
}

func TestOutputApplyRejectsCastInUse(t *testing.T) {
	dp := Display{Connector: "DP2", Primary: true, Active: true, EDIDHash: "edid-2", Number: 1, X: 0, Y: 0, Current: Mode{1920, 1080, 60}, Modes: []Mode{{1920, 1080, 60}}}
	token := strings.Repeat("c", 64)
	fakePlayer := t.TempDir() + "/player"
	if err := atomicWrite(fakePlayer, []byte("ok")); err != nil {
		t.Fatal(err)
	}
	a := Agent{
		stateDir:       t.TempDir(),
		controlOnly:    true,
		platformPlayer: fakePlayer,
		saved:          Saved{DeviceID: "dev-2", TokenHash: digest(token), Host: "192.168.1.10"},
		status: Status{
			State:      "waiting_host",
			Generation: 5,
			Display:    dp,
			Displays:   []Display{dp},
		},
		externalCast: &CastStatus{Protocol: "airplay", Connector: "DP2", State: "active"},
	}

	body := `{"connector":"DP2","edid_sha256":"edid-2","display_generation":5,"video_port":48989,"stream_profile":{"width":1920,"height":1080,"fps":60,"bitrate_kbps":20000}}`
	req := httptest.NewRequest(http.MethodPut, "/v2/output/apply", strings.NewReader(body))
	req.Header.Set("Authorization", "Bearer "+token)
	req.RemoteAddr = "192.168.1.10:55556"
	w := httptest.NewRecorder()
	a.handle(w, req)
	if w.Code != http.StatusConflict || !strings.Contains(w.Body.String(), "CAST_IN_USE") {
		t.Fatalf("expected 409 CAST_IN_USE on /v2/output/apply, got code=%d body=%s", w.Code, w.Body.String())
	}
}
