package main

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"wyse-receiver/internal/controlcore"
)

func TestVideoAddress(t *testing.T) {
	host := "192.168.9.40"
	if address, ok := videoAddress(host, 0); !ok || address != host {
		t.Fatal("existing clients must keep using the default GameStream endpoint")
	}
	if address, ok := videoAddress(host, managedVideoPort); !ok || address != "192.168.9.40:48989" {
		t.Fatal("the managed port must stay on the paired Windows address")
	}
	if _, ok := videoAddress(host, 22); ok {
		t.Fatal("an arbitrary video port must be rejected")
	}
}

func TestDisplayCapabilities(t *testing.T) {
	d := selectSoloDisplay(parseDisplayOutputs("DP-1 disconnected\nDP-3 connected primary 1920x1080+0+0 normal 476mm x 256mm\n   1920x1080   60.00*+ 59.94\n   1280x720 60.00\n"))
	if d.Connector != "DP-3" || d.WidthMM != 476 || d.Current.Width != 1920 || len(d.Modes) != 3 {
		t.Fatalf("unexpected display: %+v", d)
	}
	if m, ok := d.match(Profile{Width: 1920, Height: 1080, FPS: 60, Bitrate: 20000}); !ok || m.Rate != 60 {
		t.Fatalf("match: %+v %v", m, ok)
	}
	if _, ok := d.match(Profile{Width: 2560, Height: 1440, FPS: 60, Bitrate: 30000}); ok {
		t.Fatal("unsupported resolution accepted")
	}
	if d := selectSoloDisplay(parseDisplayOutputs("DP-1 connected 1920x1080+0+0\nDP-2 connected 1920x1080+1920+0\n")); d.Connector != "" {
		t.Fatal("ambiguous output selected")
	}
}

func TestTwoPhysicalOutputs(t *testing.T) {
	outputs := parseDisplayOutputs("DP1 connected primary 2560x1440+0+0 normal 597mm x 336mm\n" +
		"   2560x1440  59.95*+ 74.97\n" +
		"DP2 disconnected\n" +
		"DP3 connected 1920x1080-1920+200 normal 477mm x 268mm\n" +
		"   1920x1080  60.00* 59.94+\n   1280x720 60.00\n")
	if len(outputs) != 2 || !outputs[0].Primary || !outputs[1].Active || outputs[1].X != -1920 || outputs[1].Y != 200 {
		t.Fatalf("lost independent display topology: %+v", outputs)
	}
	if outputs[0].WidthMM != 597 || outputs[1].WidthMM != 477 || outputs[1].Current.Rate != 60 || outputs[1].Preferred == nil || outputs[1].Preferred.Rate != 59.94 {
		t.Fatalf("lost per-display modes or physical size: %+v", outputs)
	}
	key := displayIdentity(outputs)
	if key != displayIdentity([]Display{outputs[1], outputs[0]}) {
		t.Fatal("enumeration order unexpectedly changed the topology identity")
	}
	outputs[1].Current.Rate = 59.94
	if key != displayIdentity(outputs) {
		t.Fatal("changing a selected mode invalidated the same physical topology")
	}
	outputs[1].Active = false
	if key == displayIdentity(outputs) || selectSoloDisplay(outputs).Connector != "DP1" {
		t.Fatal("disabling one screen did not preserve and identify the remaining display")
	}
	singleKey := displayIdentity(outputs[:1])
	outputs[0].Active = false
	if singleKey != displayIdentity(outputs[:1]) {
		t.Fatal("waking the single connected display should not invalidate its identity")
	}
}

func TestEDIDDimensions(t *testing.T) {
	data := make([]byte, 128)
	copy(data, []byte{0, 255, 255, 255, 255, 255, 255, 0})
	data[21] = 60
	data[22] = 34
	var sum byte
	for _, b := range data[:127] {
		sum += b
	}
	data[127] = 0 - sum
	w, h := edidDimensions(data)
	if w != 600 || h != 340 {
		t.Fatalf("incorrect size %d %d", w, h)
	}
	data[21]++
	if w, h = edidDimensions(data); w != 0 || h != 0 {
		t.Fatal("invalid EDID checksum accepted")
	}
}

func TestPairAndAuthorization(t *testing.T) {
	a := &Agent{stateDir: t.TempDir(), saved: Saved{DeviceID: "test-box"}, pairing: controlcore.NewPairing("123456", time.Now().Add(time.Minute)), status: Status{State: "unpaired", Generation: 8}}
	call := func(method, path, body, token string) *httptest.ResponseRecorder {
		r := httptest.NewRequest(method, path, strings.NewReader(body))
		if token != "" {
			r.Header.Set("Authorization", "Bearer "+token)
		}
		w := httptest.NewRecorder()
		a.handle(w, r)
		return w
	}
	if w := call(http.MethodGet, "/v1/status", "", ""); w.Code != 401 {
		t.Fatal(w.Code)
	}
	if w := call(http.MethodPost, "/v1/pair", `{"pin":"111111"}`, ""); w.Code != 401 {
		t.Fatal(w.Code)
	}
	w := call(http.MethodPost, "/v1/pair", `{"pin":"123456"}`, "")
	if w.Code != 200 {
		t.Fatal(w.Code, w.Body.String())
	}
	var data map[string]string
	_ = json.Unmarshal(w.Body.Bytes(), &data)
	token := data["token"]
	if len(token) != 64 || a.saved.TokenHash == token {
		t.Fatal("bad token persistence")
	}
	if w := call(http.MethodPost, "/v1/pair", `{"pin":"123456"}`, ""); w.Code != 409 {
		t.Fatal(w.Code)
	}
	if w := call(http.MethodPut, "/v1/session/apply", `{"request_id":"a","display_generation":7,"stream_profile":{"width":1920,"height":1080,"fps":60,"bitrate_kbps":20000}}`, token); w.Code != 409 {
		t.Fatal(w.Code, w.Body.String())
	}
	if w := call(http.MethodPost, "/v1/session/stop", "", token); w.Code != 200 || a.status.State != "paused" {
		t.Fatal(w.Code)
	}
	if w := call(http.MethodPut, "/v1/host/presence", `{"state":"online"}`, token); w.Code != 200 || a.status.State != "paused" {
		t.Fatal("presence changed pause state")
	}
	if w := call(http.MethodPost, "/v1/unpair", "", token); w.Code != 200 {
		t.Fatal(w.Code)
	}
	if w := call(http.MethodGet, "/v1/status", "", token); w.Code != 401 {
		t.Fatal("revoked token accepted")
	}
}

func TestPairRateLimitAndTLS(t *testing.T) {
	dir := t.TempDir()
	_, pin1, e := ensureTLS(dir)
	if e != nil || len(pin1) != 64 {
		t.Fatal(e)
	}
	_, pin2, e := ensureTLS(dir)
	if e != nil || pin1 != pin2 {
		t.Fatal("identity changed on existing installation")
	}
	a := &Agent{stateDir: dir, saved: Saved{DeviceID: "test-box"}, pairing: controlcore.NewPairing("123456", time.Now().Add(time.Minute))}
	for i := 0; i < 6; i++ {
		w := httptest.NewRecorder()
		a.handle(w, httptest.NewRequest("POST", "/v1/pair", strings.NewReader(`{"pin":"000000"}`)))
		if i < 5 && w.Code != 401 {
			t.Fatal(w.Code)
		}
		if i == 5 && w.Code != 429 {
			t.Fatal(w.Code)
		}
	}
}

func TestAuthRequiresBearerPrefix(t *testing.T) {
	token := strings.Repeat("b", 64)
	a := &Agent{stateDir: t.TempDir(), saved: Saved{DeviceID: "test-box", TokenHash: digest(token)}}
	bare := httptest.NewRequest(http.MethodGet, "/v1/status", nil)
	bare.Header.Set("Authorization", token)
	w := httptest.NewRecorder()
	a.handle(w, bare)
	if w.Code != 401 {
		t.Fatalf("bare token without Bearer prefix must be rejected, got %d", w.Code)
	}
	valid := httptest.NewRequest(http.MethodGet, "/v1/status", nil)
	valid.Header.Set("Authorization", "Bearer "+token)
	w = httptest.NewRecorder()
	a.handle(w, valid)
	if w.Code != 200 {
		t.Fatalf("valid Bearer token rejected with %d", w.Code)
	}
}

func TestPairPersistFailureRollsBackState(t *testing.T) {
	dir := t.TempDir()
	// Block atomic rename to agent.json by placing a non-empty directory at that path.
	block := filepath.Join(dir, "agent.json")
	if err := os.Mkdir(block, 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(block, "keep"), []byte("x"), 0600); err != nil {
		t.Fatal(err)
	}
	a := &Agent{stateDir: dir, saved: Saved{DeviceID: "test-box"}, pairing: controlcore.NewPairing("654321", time.Now().Add(time.Minute)), status: Status{State: "unpaired"}}
	w := httptest.NewRecorder()
	a.handle(w, httptest.NewRequest(http.MethodPost, "/v1/pair", strings.NewReader(`{"pin":"654321"}`)))
	if w.Code != 500 {
		t.Fatalf("expected 500 on persist failure, got %d", w.Code)
	}
	if a.saved.TokenHash != "" || a.saved.Host != "" || a.status.State != "unpaired" {
		t.Fatalf("state not rolled back after persist failure: saved=%+v state=%s", a.saved, a.status.State)
	}
}

func TestPlayerLogAppends(t *testing.T) {
	dir := t.TempDir()
	a := &Agent{dataDir: dir}
	a.appendPlayerLog("[DP1:49021] Wyse pinned output ready")
	b, err := os.ReadFile(filepath.Join(dir, "player.log"))
	if err != nil || !strings.Contains(string(b), "Wyse pinned output ready") {
		t.Fatalf("player log missing expected content: err=%v body=%q", err, string(b))
	}
}
