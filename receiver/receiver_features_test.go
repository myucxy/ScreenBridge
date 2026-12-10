package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"wyse-receiver/internal/updatesign"
)

type receiverTestTransport func(*http.Request) (*http.Response, error)

func (fn receiverTestTransport) RoundTrip(r *http.Request) (*http.Response, error) { return fn(r) }

func TestReceiverDownloadPublishesOnlyVerifiedFile(t *testing.T) {
	dir := t.TempDir()
	const bytes = "signed receiver artifact"
	digest := sha256.Sum256([]byte(bytes))
	release := receiverRelease{Tag: "v0.2.14", asset: "ScreenBridge-Receiver-0.2.14-Android-arm64.apk", checksum: hex.EncodeToString(digest[:])}
	content := "tampered"
	client := &http.Client{Transport: receiverTestTransport(func(r *http.Request) (*http.Response, error) {
		if r.URL.String() != releasePage+"download/"+release.Tag+"/"+release.asset {
			t.Fatalf("unexpected URL %s", r.URL)
		}
		return &http.Response{StatusCode: 200, Body: io.NopCloser(strings.NewReader(content))}, nil
	})}
	if err := downloadReceiverRelease(context.Background(), client, dir, release); !errors.Is(err, updatesign.ErrInvalidChecksum) {
		t.Fatalf("tampered download: %v", err)
	}
	if entries, err := os.ReadDir(dir); err != nil || len(entries) != 0 {
		t.Fatalf("partial artifact exposed: %v, %v", entries, err)
	}
	content = bytes
	if err := downloadReceiverRelease(context.Background(), client, dir, release); err != nil {
		t.Fatal(err)
	}
	final := filepath.Join(dir, release.asset)
	if data, err := os.ReadFile(final); err != nil || string(data) != bytes {
		t.Fatalf("invalid downloaded artifact: %q, %v", data, err)
	}
	if err := os.WriteFile(final, []byte("existing file"), 0600); err != nil {
		t.Fatal(err)
	}
	if err := downloadReceiverRelease(context.Background(), client, dir, release); !errors.Is(err, errReceiverDownloadExists) {
		t.Fatalf("unexpected disposition of existing file: %v", err)
	}
	if data, err := os.ReadFile(final); err != nil || string(data) != "existing file" {
		t.Fatalf("existing file was overwritten: %q, %v", data, err)
	}
}

func TestReceiverReleaseRequiresSignedPlatformPackage(t *testing.T) {
	key, secret, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	sums := []byte(strings.Repeat("a", 64) + "  ScreenBridge-Receiver-0.2.14-Android-arm64.apk\n")
	sig := []byte(updatesign.SignPayload(secret, sums))
	if update, err := validateReceiverRelease("v0.2.14", "android", sums, sig, key); err != nil || update.Tag != "v0.2.14" {
		t.Fatalf("valid Android release: %v, %v", update, err)
	}
	if _, err = validateReceiverRelease("v0.2.14", "windows", sums, sig, key); !errors.Is(err, updatesign.ErrInvalidAsset) {
		t.Fatalf("wrong platform accepted: %v", err)
	}
	if _, err = validateReceiverRelease("v0.2.15", "android", sums, sig, key); !errors.Is(err, updatesign.ErrInvalidAsset) {
		t.Fatalf("wrong version accepted: %v", err)
	}
	sums[0] = 'b'
	if _, err = validateReceiverRelease("v0.2.14", "android", sums, sig, key); !errors.Is(err, updatesign.ErrInvalidSignature) {
		t.Fatalf("tampered manifest accepted: %v", err)
	}
	for _, raw := range []string{releasePage + "tag/v0.2.14-rc1", releasePage + "tag/v0.2.14?other=x", "https://example.org/v0.2.14"} {
		target, _ := url.Parse(raw)
		if _, err := receiverReleaseTag(target); err == nil {
			t.Fatalf("invalid redirect accepted: %s", raw)
		}
	}
}

func TestReceiverCandidateChecksNextStableRelease(t *testing.T) {
	for _, tc := range []struct {
		installed, latest string
		checkManifest     bool
	}{
		{"0.4.2~rc.1-1", "v0.4.1", false},
		{"0.4.2~rc.1-1", "v0.4.2", true},
		{"0.4.2~rc.1", "v0.4.2", true},
		{"0.4.2-1", "v0.4.2", false},
		{"0.4.2", "v0.4.2", false},
	} {
		t.Run(tc.installed+"_"+tc.latest, func(t *testing.T) {
			checked := false
			client := &http.Client{Transport: receiverTestTransport(func(r *http.Request) (*http.Response, error) {
				switch r.URL.String() {
				case releasePage + "latest":
					return &http.Response{StatusCode: 302, Header: http.Header{"Location": {releasePage + "tag/" + tc.latest}}, Body: http.NoBody}, nil
				case releasePage + "download/" + tc.latest + "/SHA256SUMS.txt":
					checked = true
					return &http.Response{StatusCode: 404, Body: http.NoBody}, nil
				default:
					t.Fatalf("unexpected URL %s", r.URL)
					return nil, nil
				}
			})}
			release, err := checkReceiverRelease(context.Background(), client, tc.installed, "android")
			if checked != tc.checkManifest || (err != nil) != tc.checkManifest || release != nil {
				t.Fatalf("manifest check = %v, release = %v, error = %v", checked, release, err)
			}
		})
	}
}

func TestTouchRequiresCurrentExplicitLeaseAndPlayback(t *testing.T) {
	now := time.Now()
	const token = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
	const other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
	const receiverDisplay = "primary"
	a := &Agent{stateDir: t.TempDir(), controlOnly: true, androidPlayback: &androidPlayback{},
		saved: Saved{Paired: map[string]bool{digest(token): true, digest(other): true}}}
	a.lease.Acquire(digest(token), "192.0.2.1", "test-lease", now, true)
	leaseExpiry := a.lease.Expires
	a.status.Displays = []Display{{Connector: receiverDisplay, Active: true, Primary: true}}
	a.status.Generation = 12
	session := &outputSession{outputStatus: outputStatus{State: "starting", Profile: &Profile{Width: 1920, Height: 1080}},
		request: outputRequest{Connector: receiverDisplay, VideoPort: managedVideoPort, Generation: 12}, cancel: func() {}}
	a.outputs = map[string]*outputSession{receiverDisplay: session}
	poll := func(key, lease, peer string) *httptest.ResponseRecorder {
		data, _ := json.Marshal(map[string]any{"connector": receiverDisplay, "video_port": managedVideoPort})
		r := httptest.NewRequest(http.MethodPost, "/v3/touch/poll", bytes.NewReader(data))
		r.RemoteAddr = peer + ":10101"
		r.Header.Set("Authorization", "Bearer "+key)
		r.Header.Set(leaseHeader, lease)
		w := httptest.NewRecorder()
		a.handle(w, r)
		return w
	}
	if got := poll(token, "test-lease", "192.0.2.1"); got.Code != http.StatusConflict || a.touchGrant != nil {
		t.Fatalf("pre-frame touch accepted: %d %s", got.Code, got.Body)
	}
	session.State = "streaming"
	for _, args := range [][3]string{{other, "test-lease", "192.0.2.1"}, {token, "old-lease", "192.0.2.1"}, {token, "test-lease", "192.0.2.2"}} {
		if got := poll(args[0], args[1], args[2]); got.Code != http.StatusConflict || a.touchGrant != nil {
			t.Fatalf("incorrect lease, peer or owner accepted: %d %s", got.Code, got.Body)
		}
	}
	if got := poll(token, "test-lease", "192.0.2.1"); got.Code != http.StatusOK || a.touchGrant == nil {
		t.Fatalf("authorized touch refused: %d %s", got.Code, got.Body)
	}
	if a.lease.Expires != leaseExpiry {
		t.Fatal("touch unexpectedly extended the lease")
	}
	epoch := a.touchGrant.Epoch
	a.touchGrant.polling = true
	if got := poll(token, "test-lease", "192.0.2.1"); got.Code != http.StatusConflict || !strings.Contains(got.Body.String(), "TOUCH_POLL_BUSY") {
		t.Fatalf("parallel poll was accepted: %d %s", got.Code, got.Body)
	}
	a.touchGrant.polling = false
	// Simulate the app-private pipe and verify listener input is passed through the exact same parser.
	a.readLocalCommands(context.Background(), strings.NewReader(`{"epoch":"wrong","contacts":[{"id":1,"x":2,"y":3}]}`+"\n"+
		`{"epoch":"`+epoch+`","contacts":[{"id":1,"x":-1,"y":3}]}`+"\n"+
		`{"epoch":"`+epoch+`","contacts":[{"id":1,"x":2,"y":3},{"id":2,"x":65535,"y":0}]}`+"\n"+
		`{"epoch":"`+epoch+`","contacts":[],"canceled":true}`+"\n"))
	var result struct {
		Epoch  string
		Frames []touchSnapshot
	}
	got := poll(token, "test-lease", "192.0.2.1")
	if err := json.Unmarshal(got.Body.Bytes(), &result); err != nil || result.Epoch != epoch || len(result.Frames) != 2 ||
		len(result.Frames[0].Contacts) != 2 || !result.Frames[1].Canceled {
		t.Fatalf("unexpected touch stream: %s, %v", got.Body, err)
	}
	a.acceptTouchFrame(touchFrame{Epoch: epoch, touchSnapshot: touchSnapshot{Contacts: []touchContact{{ID: 1, X: 2, Y: 3}}}}, time.Now().Add(-time.Second))
	if got := poll(token, "test-lease", "192.0.2.1"); got.Code != http.StatusConflict || a.touchGrant != nil {
		t.Fatalf("old frames were replayed: %d %s", got.Code, got.Body)
	}
	if got := poll(token, "test-lease", "192.0.2.1"); got.Code != http.StatusOK || a.touchGrant == nil || a.touchGrant.Epoch == epoch {
		t.Fatalf("fresh gesture epoch was not issued: %d %s", got.Code, got.Body)
	}
	a.status.Generation++
	if got := poll(token, "test-lease", "192.0.2.1"); got.Code != http.StatusConflict || a.localTouchLocked(time.Now()) != nil {
		t.Fatalf("touch survived a display topology change: %d %s", got.Code, got.Body)
	}
}
