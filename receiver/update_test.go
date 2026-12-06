package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"wyse-receiver/internal/updatesign"

	"wyse-receiver/internal/controlcore"
)

func TestReceiverUpdateStageApplyAndExclusivity(t *testing.T) {
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	tmp := t.TempDir()
	pubPath := filepath.Join(tmp, "test.pub")
	if err := os.WriteFile(pubPath, []byte(base64.StdEncoding.EncodeToString(pub)+"\n"), 0o644); err != nil {
		t.Fatal(err)
	}
	staging := filepath.Join(tmp, "staging")
	statusDir := filepath.Join(tmp, "status")

	tokenA := strings.Repeat("a", 64)
	tokenB := strings.Repeat("b", 64)
	applyCalled := make(chan struct{}, 1)
	a := &Agent{
		stateDir:              filepath.Join(tmp, "state"),
		dataDir:               filepath.Join(tmp, "data"),
		fingerprint:           strings.Repeat("f", 64),
		updateStagingOverride: staging,
		updateStatusOverride:  statusDir,
		updatePubKeyOverride:  pubPath,
		updateApplyRunner: func() error {
			applyCalled <- struct{}{}
			return nil
		},
		saved: Saved{
			DeviceID: "dev1",
			Paired: map[string]bool{
				digest(tokenA): true,
				digest(tokenB): true,
			},
		},
	}
	if err := os.MkdirAll(a.stateDir, 0o700); err != nil {
		t.Fatal(err)
	}
	a.status.State = "waiting_host"

	debPayload := []byte("!<arch>\nfake-deb-content-for-unit-test")
	sum := sha256.Sum256(debPayload)
	asset := "wyse-3040-receiver_0.2.9-1_amd64.deb"
	sumsBytes := []byte(fmt.Sprintf("%s  %s\n", hex.EncodeToString(sum[:]), asset))
	sigBytes := []byte(updatesign.SignPayload(priv, sumsBytes))

	// 1. Tampered signature must be rejected.
	reqBad := httptest.NewRequest(http.MethodPost, "/v3/update/stage", bytes.NewReader(debPayload))
	reqBad.RemoteAddr = "192.168.9.10:50000"
	reqBad.Header.Set("Authorization", "Bearer "+tokenA)
	reqBad.Header.Set("X-ScreenBridge-Update-Asset", asset)
	reqBad.Header.Set("X-ScreenBridge-Update-Sums", base64.StdEncoding.EncodeToString(sumsBytes))
	reqBad.Header.Set("X-ScreenBridge-Update-Sig", base64.StdEncoding.EncodeToString([]byte("invalid-signature")))
	recBad := httptest.NewRecorder()
	a.handle(recBad, reqBad)
	if recBad.Code != 422 {
		t.Fatalf("expected 422 on bad signature, got %d: %s", recBad.Code, recBad.Body.String())
	}

	// 2. Valid signed stage succeeds and exposes staged_update in /v1/info.
	reqOK := httptest.NewRequest(http.MethodPost, "/v3/update/stage", bytes.NewReader(debPayload))
	reqOK.RemoteAddr = "192.168.9.10:50000"
	reqOK.Header.Set("Authorization", "Bearer "+tokenA)
	reqOK.Header.Set("X-ScreenBridge-Update-Asset", asset)
	reqOK.Header.Set("X-ScreenBridge-Update-Sums", base64.StdEncoding.EncodeToString(sumsBytes))
	reqOK.Header.Set("X-ScreenBridge-Update-Sig", base64.StdEncoding.EncodeToString(sigBytes))
	recOK := httptest.NewRecorder()
	a.handle(recOK, reqOK)
	if recOK.Code != 200 {
		t.Fatalf("expected 200 on valid stage, got %d: %s", recOK.Code, recOK.Body.String())
	}

	recInfo := httptest.NewRecorder()
	a.handle(recInfo, httptest.NewRequest(http.MethodGet, "/v1/info", nil))
	var info map[string]any
	if err := json.Unmarshal(recInfo.Body.Bytes(), &info); err != nil {
		t.Fatal(err)
	}
	if info["update_supported"] != true || info["staged_update"] == nil {
		t.Fatalf("expected update_supported and staged_update in /v1/info, got %v", info)
	}

	// 3. Another host holding the lease blocks immediate apply (409 RECEIVER_IN_USE).
	a.mu.Lock()
	a.lease = controlcore.Lease{Owner: digest(tokenB), Peer: "192.168.9.20", ID: strings.Repeat("1", 48), Expires: time.Now().Add(time.Minute)}
	a.mu.Unlock()
	reqBlocked := httptest.NewRequest(http.MethodPost, "/v3/update/apply", nil)
	reqBlocked.RemoteAddr = "192.168.9.10:50000"
	reqBlocked.Header.Set("Authorization", "Bearer "+tokenA)
	recBlocked := httptest.NewRecorder()
	a.handle(recBlocked, reqBlocked)
	if recBlocked.Code != 409 {
		t.Fatalf("expected 409 RECEIVER_IN_USE when another host holds lease, got %d: %s", recBlocked.Code, recBlocked.Body.String())
	}

	// 4. Lease holder (host B) triggers immediate apply -> 202 Accepted, locks updating=true, writes 60s resume reservation.
	reqApply := httptest.NewRequest(http.MethodPost, "/v3/update/apply", nil)
	reqApply.RemoteAddr = "192.168.9.20:50000"
	reqApply.Header.Set("Authorization", "Bearer "+tokenB)
	recApply := httptest.NewRecorder()
	a.handle(recApply, reqApply)
	if recApply.Code != 202 {
		t.Fatalf("expected 202 on apply by lease owner, got %d: %s", recApply.Code, recApply.Body.String())
	}
	select {
	case <-applyCalled:
	case <-time.After(2 * time.Second):
		t.Fatal("apply runner was not invoked")
	}

	// 5. While updating=true, competing lease acquire gets 503 UPDATE_IN_PROGRESS.
	leaseReq := httptest.NewRequest(http.MethodPost, "/v3/lease/acquire", strings.NewReader(`{"id":"`+strings.Repeat("2", 48)+`"}`))
	leaseReq.RemoteAddr = "192.168.9.10:50000"
	leaseReq.Header.Set("Authorization", "Bearer "+tokenA)
	recLease := httptest.NewRecorder()
	a.handle(recLease, leaseReq)
	if recLease.Code != 503 {
		t.Fatalf("expected 503 UPDATE_IN_PROGRESS while updating, got %d: %s", recLease.Code, recLease.Body.String())
	}

	// 6. Simulate fresh agent boot after reload: resume reservation blocks host A (409) and allows host B (200).
	restarted := &Agent{
		stateDir: a.stateDir,
		dataDir:  a.dataDir,
		saved:    a.saved,
	}
	restarted.loadResumeReservationLocked()

	leaseA := httptest.NewRequest(http.MethodPost, "/v3/lease/acquire", strings.NewReader(`{"id":"`+strings.Repeat("3", 48)+`"}`))
	leaseA.RemoteAddr = "192.168.9.10:50000"
	leaseA.Header.Set("Authorization", "Bearer "+tokenA)
	recLeaseA := httptest.NewRecorder()
	restarted.handle(recLeaseA, leaseA)
	if recLeaseA.Code != 409 {
		t.Fatalf("expected 409 during host B resume reservation, got %d: %s", recLeaseA.Code, recLeaseA.Body.String())
	}

	leaseB := httptest.NewRequest(http.MethodPost, "/v3/lease/acquire", strings.NewReader(`{"id":"`+strings.Repeat("4", 48)+`"}`))
	leaseB.RemoteAddr = "192.168.9.20:50000"
	leaseB.Header.Set("Authorization", "Bearer "+tokenB)
	recLeaseB := httptest.NewRecorder()
	restarted.handle(recLeaseB, leaseB)
	if recLeaseB.Code != 200 {
		t.Fatalf("expected 200 for host B reclaiming reserved lease, got %d: %s", recLeaseB.Code, recLeaseB.Body.String())
	}
}
