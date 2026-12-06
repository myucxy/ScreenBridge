package main

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"
	"wyse-receiver/internal/controlcore"
	"wyse-receiver/internal/shortpair"
)

func leaseCall(a *Agent, method, path, token, lease string, body any) *httptest.ResponseRecorder {
	if path == "/v3/lease/acquire" && body == nil {
		body = map[string]string{"id": strings.Repeat(token[:1], 48)}
	}
	var input []byte
	if body != nil {
		input, _ = json.Marshal(body)
	}
	r := httptest.NewRequest(method, path, bytes.NewReader(input))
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

func TestCodePairsAdditionalHostWithoutInterruptingOwner(t *testing.T) {
	legacy := strings.Repeat("a", 64)
	a := &Agent{stateDir: t.TempDir(), saved: Saved{DeviceID: strings.Repeat("b", 32), TokenHash: digest(legacy)},
		fingerprint: strings.Repeat("c", 64), pairing: controlcore.NewPairing("004215", time.Now().Add(time.Minute)), status: Status{State: "waiting_host"}}
	w := leaseCall(a, "POST", "/v3/lease/acquire", legacy, "", nil)
	if w.Code != 200 {
		t.Fatal(w.Body.String())
	}
	lease := a.lease
	a.status.State = "rendering_unverified"
	var pairStart struct {
		ID      string `json:"id"`
		Message []byte `json:"message"`
	}
	begin := func(code, fingerprint string) *shortpair.Client {
		t.Helper()
		client, ke1, err := shortpair.Start(code, a.saved.DeviceID, fingerprint)
		if err != nil {
			t.Fatal(err)
		}
		x := leaseCall(a, http.MethodPost, "/v3/pair/start", "", "", map[string][]byte{"message": ke1})
		if x.Code != 200 || json.Unmarshal(x.Body.Bytes(), &pairStart) != nil {
			t.Fatal(x.Body.String())
		}
		return client
	}
	if _, err := begin("999999", a.fingerprint).Finish(pairStart.Message); err == nil {
		t.Fatal("wrong code authenticated")
	}
	if _, err := begin(a.pairing.Code(time.Now()), strings.Repeat("d", 64)).Finish(pairStart.Message); err == nil {
		t.Fatal("different TLS public key authenticated")
	}
	client := begin(a.pairing.Code(time.Now()), a.fingerprint)
	proof, err := client.Finish(pairStart.Message)
	if err != nil {
		t.Fatal(err)
	}
	finish := map[string]any{"id": pairStart.ID, "message": proof}
	w = leaseCall(a, "POST", "/v3/pair/finish", "", "", finish)
	var paired map[string]string
	if w.Code != 200 || json.Unmarshal(w.Body.Bytes(), &paired) != nil || len(paired["token"]) != 64 {
		t.Fatalf("new pairing failed: HTTP %d", w.Code)
	}
	other := paired["token"]
	if a.lease != lease || a.status.State != "rendering_unverified" || a.saved.TokenHash != digest(legacy) || !a.saved.Paired[digest(other)] {
		t.Fatal("pairing changed the existing owner or replaced an existing authorization")
	}
	if again := leaseCall(a, "POST", "/v3/pair/finish", "", "", finish); again.Code != 409 {
		t.Fatal("pairing proof was reusable")
	}
	controls := []struct {
		method, path string
		body         any
	}{
		{"POST", "/v3/lease/acquire", nil}, {"PUT", "/v1/host/presence", map[string]string{"state": "online"}},
		{"POST", "/v1/session/stop", nil}, {"POST", "/v1/display/wake", nil},
		{"PUT", "/v2/display/host-power", map[string]string{"state": "off"}},
		{"POST", "/v2/output/stop", map[string]string{"connector": "DP1"}},
	}
	for _, cmd := range controls {
		x := leaseCall(a, cmd.method, cmd.path, other, lease.ID, cmd.body)
		if x.Code != 409 || !strings.Contains(x.Body.String(), "RECEIVER_IN_USE") {
			t.Fatalf("competing client was not refused for %s: %s", cmd.path, x.Body)
		}
	}
	if status := leaseCall(a, "GET", "/v1/status", other, "", nil); status.Code != 200 || !strings.Contains(status.Body.String(), `"usage":"busy"`) {
		t.Fatalf("paired secondary client could not see receiver usage: %s", status.Body)
	}
	if w := leaseCall(a, "POST", "/v1/unpair", other, "", nil); w.Code != 200 || a.lease.Owner != digest(legacy) || a.status.State != "rendering_unverified" {
		t.Fatal("unpairing an idle client touched the active output")
	}
}

func TestPairAttemptsDoNotHidePINAndResetAtExpiry(t *testing.T) {
	a := &Agent{stateDir: t.TempDir(), pairing: controlcore.NewPairing("004215", time.Now().Add(time.Minute)),
		saved: Saved{DeviceID: strings.Repeat("d", 32)}, fingerprint: strings.Repeat("f", 64)}
	_, message, err := shortpair.Start(a.pairing.Code(time.Now()), a.saved.DeviceID, a.fingerprint)
	if err != nil {
		t.Fatal(err)
	}
	body := map[string][]byte{"message": message}
	for range controlcore.MaxPINAttempts {
		if w := leaseCall(a, "POST", "/v3/pair/start", "", "", body); w.Code != 200 {
			t.Fatal(w.Body.String())
		}
	}
	if w := leaseCall(a, "POST", "/v3/pair/start", "", "", body); w.Code != 429 {
		t.Fatal("short-code attempt limit was not applied")
	}
	a.publishLocked()
	if !strings.Contains(a.lastLocal, `"pin":"004215"`) {
		t.Fatal("the display stopped showing the current code at the attempt limit")
	}
	a.pairing = controlcore.NewPairing("004215", time.Now().Add(-time.Second))
	if w := leaseCall(a, "POST", "/v3/pair/start", "", "", body); w.Code != 200 || a.pairing.Code(time.Now()) == "004215" {
		t.Fatal("a new window did not clear the old code, attempts and pending exchanges")
	}
}

func TestLegacyCredentialRequiresExplicitLeaseForModernClients(t *testing.T) {
	token := strings.Repeat("a", 64)
	a := &Agent{stateDir: t.TempDir(), saved: Saved{TokenHash: digest(token)}}
	presence := func(modern bool) *httptest.ResponseRecorder {
		r := httptest.NewRequest("PUT", "/v1/host/presence", bytes.NewBufferString(`{"state":"online"}`))
		r.Header.Set("Authorization", "Bearer "+token)
		if modern {
			r.Header.Set(clientProtocolHeader, "3")
		}
		w := httptest.NewRecorder()
		a.handle(w, r)
		return w
	}
	if w := presence(true); w.Code != 409 || a.lease.Owner != "" {
		t.Fatal("upgraded Windows acquired an implicit session using its old credential")
	}
	if w := presence(false); w.Code != 200 || a.lease.Owner != digest(token) {
		t.Fatal("legacy Windows could not start an implicit session with its existing credential")
	}
	if w := presence(true); w.Code != 409 || !strings.Contains(w.Body.String(), "SESSION_EXPIRED") {
		t.Fatal("upgraded Windows controlled a legacy session without its lease ID")
	}
}

func TestConcurrentAcquireAndStaleRelease(t *testing.T) {
	first, second := strings.Repeat("a", 64), strings.Repeat("b", 64)
	a := &Agent{stateDir: t.TempDir(), saved: Saved{Paired: map[string]bool{digest(first): true, digest(second): true}}}
	var wg sync.WaitGroup
	responses := make(chan int, 2)
	for _, token := range []string{first, second} {
		wg.Add(1)
		go func() { defer wg.Done(); responses <- leaseCall(a, "POST", "/v3/lease/acquire", token, "", nil).Code }()
	}
	wg.Wait()
	x, y := <-responses, <-responses
	if !((x == 200 && y == 409) || (x == 409 && y == 200)) {
		t.Fatalf("concurrent acquire: %d and %d", x, y)
	}
	old, new := first, second
	if a.lease.Owner == digest(second) {
		old, new = second, first
	}
	oldID := a.lease.ID
	a.lease.Expires = time.Now().Add(-time.Second)
	if w := leaseCall(a, "POST", "/v3/lease/acquire", new, "", nil); w.Code != 200 || a.lease.ID == oldID {
		t.Fatal("expired lease was not replaced")
	}
	if w := leaseCall(a, "POST", "/v3/lease/release", old, oldID, nil); w.Code != 409 || a.lease.Owner != digest(new) {
		t.Fatal("a stale release evicted the new owner")
	}
	newID := a.lease.ID
	if w := leaseCall(a, "POST", "/v3/lease/release", new, newID, nil); w.Code != 200 || a.lease.Owner != "" {
		t.Fatal("current lease could not be released")
	}
}
