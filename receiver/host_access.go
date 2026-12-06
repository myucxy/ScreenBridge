package main

import (
	"crypto/subtle"
	"encoding/hex"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"time"

	"wyse-receiver/internal/controlcore"
	"wyse-receiver/internal/shortpair"
)

const leaseHeader = "X-ScreenBridge-Lease"
const clientProtocolHeader = "X-ScreenBridge-Client"

func (a *Agent) pairedLocked() bool { return a.saved.TokenHash != "" || len(a.saved.Paired) != 0 }

func (a *Agent) authenticateLocked(r *http.Request) (string, bool) {
	token, ok := strings.CutPrefix(r.Header.Get("Authorization"), "Bearer ")
	if !ok || len(token) != 64 {
		return "", false
	}
	key := digest(token)
	if subtle.ConstantTimeCompare([]byte(key), []byte(a.saved.TokenHash)) == 1 {
		return key, true
	}
	_, ok = a.saved.Paired[key]
	if ok {
		return key, false
	}
	return "", false
}

func (a *Agent) statusForLocked(owner string) Status {
	s := a.snapshotLocked()
	s.Usage = "idle"
	if a.lease.Owner == "" {
		s.Host = ""
	}
	if a.lease.Owner != "" {
		s.Usage = "busy"
		if a.lease.Owner == owner {
			s.Usage = "owned"
		} else {
			s.Host, s.Profile, s.Outputs, s.RequestID, s.LastError, s.Layout = "", nil, nil, "", "", ""
		}
	}
	return s
}

func (a *Agent) hostAddressLocked() string {
	if a.lease.Owner != "" {
		return a.lease.Peer
	}
	return a.saved.Host
}

func (a *Agent) releaseLeaseLocked() {
	a.clearOutputsLocked()
	a.stopLocked("waiting_host")
	a.lease = controlcore.Lease{}
	a.hostSleepUntil = time.Time{}
	a.updatePowerLocked()
	a.publishLocked()
}

func (a *Agent) allowIdleSettingLocked(r *http.Request) bool {
	a.expireLeaseLocked(time.Now())
	owner, _ := a.authenticateLocked(r)
	return a.lease.Owner == "" && owner != "" && r.Header.Get(leaseHeader) == ""
}

func (a *Agent) videoRootLocked(owner string) string {
	if owner == "" || owner == a.saved.TokenHash {
		return filepath.Join(a.stateDir, "video-outputs")
	}
	return filepath.Join(a.stateDir, "host-video", owner)
}

func (a *Agent) unpairHostLocked(w http.ResponseWriter, r *http.Request) {
	owner, legacy := a.authenticateLocked(r)
	if owner == "" {
		fail(w, 401, "AUTH_EXPIRED")
		return
	}
	a.expireLeaseLocked(time.Now())
	if a.lease.Owner == owner && !a.allowControlLocked(w, r, false, false) {
		return
	}
	videoPath := a.videoRootLocked(owner)
	if legacy {
		a.saved.TokenHash = ""
	} else {
		delete(a.saved.Paired, owner)
	}
	if err := a.persistLocked(); err != nil {
		if legacy {
			a.saved.TokenHash = owner
		} else {
			a.saved.Paired[owner] = true
		}
		fail(w, 500, "SAVE_FAILED")
		return
	}
	if a.lease.Owner == owner {
		a.releaseLeaseLocked()
	}
	if !a.pairedLocked() {
		a.status.State = "unpaired"
		a.rotatePINLocked()
	}
	_ = os.RemoveAll(videoPath)
	a.updatePowerLocked()
	a.publishLocked()
	reply(w, 200, map[string]bool{"ok": true, "video_authorization_cleanup_required": true})
}

func (a *Agent) expireLeaseLocked(now time.Time) {
	if a.lease.Expired(now) {
		a.releaseLeaseLocked()
	}
}

func requestPeer(r *http.Request) string {
	host, _, _ := net.SplitHostPort(r.RemoteAddr)
	addr := net.ParseIP(host)
	if addr == nil {
		return ""
	}
	return addr.String()
}

// Call only inside the mutation's mutex scope. Legacy tokens can acquire via
// the original start operations, but cannot take over a live lease.
func (a *Agent) allowControlLocked(w http.ResponseWriter, r *http.Request, legacyMayAcquire, legacyWhileIdle bool) bool {
	owner, legacy := a.authenticateLocked(r)
	legacy = legacy && r.Header.Get(clientProtocolHeader) == ""
	if owner == "" {
		fail(w, 401, "AUTH_EXPIRED")
		return false
	}
	now := time.Now()
	a.expireLeaseLocked(now)
	if a.updating {
		fail(w, 503, "UPDATE_IN_PROGRESS")
		return false
	}
	if resOwner := a.activeResumeOwnerLocked(now); resOwner != "" && resOwner != owner {
		fail(w, 409, "RECEIVER_IN_USE")
		return false
	}
	if a.lease.Owner != "" && a.lease.Owner != owner {
		fail(w, 409, "RECEIVER_IN_USE")
		return false
	}
	if a.lease.Owner == "" && legacy && r.Header.Get(leaseHeader) == "" {
		if legacyMayAcquire {
			peer := requestPeer(r)
			if peer == "" {
				fail(w, 400, "INVALID_HOST")
				return false
			}
			a.lease.Acquire(owner, peer, hex.EncodeToString(controlcore.RandomBytes(24)), now, false)
		} else if legacyWhileIdle {
			return true
		}
	}
	id := r.Header.Get(leaseHeader)
	if a.lease.Matches(owner, requestPeer(r), id, legacy) {
		a.lease.Touch(now)
		return true
	}
	fail(w, 409, "SESSION_EXPIRED")
	return false
}

func (a *Agent) handleLeaseLocked(w http.ResponseWriter, r *http.Request, route, id string) {
	if r.Context().Err() != nil {
		return
	}
	if route != "POST /v3/lease/acquire" {
		if !a.allowControlLocked(w, r, false, false) {
			return
		}
		if route == "POST /v3/lease/release" {
			a.releaseLeaseLocked()
		}
		reply(w, 200, map[string]bool{"ok": true})
		return
	}
	owner, _ := a.authenticateLocked(r)
	if owner == "" {
		fail(w, 401, "AUTH_EXPIRED")
		return
	}
	peer := requestPeer(r)
	if peer == "" {
		fail(w, 400, "INVALID_HOST")
		return
	}
	now := time.Now()
	a.expireLeaseLocked(now)
	if a.updating {
		fail(w, 503, "UPDATE_IN_PROGRESS")
		return
	}
	if resOwner := a.activeResumeOwnerLocked(now); resOwner != "" && resOwner != owner {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	if !shortpair.ValidHex(id, 48) {
		fail(w, 422, "INVALID_REQUEST")
		return
	}
	if !a.lease.Acquire(owner, peer, id, now, true) {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	if a.resumeReserve.Owner == owner {
		a.clearResumeReservationLocked()
	}
	a.publishLocked()
	reply(w, 200, map[string]string{"lease": a.lease.ID})
}

func (a *Agent) pairWithCode(w http.ResponseWriter, r *http.Request, route string) {
	var in struct {
		ID      string `json:"id,omitempty"`
		Message []byte `json:"message"`
	}
	if !readJSON(w, r, &in) {
		return
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	now := time.Now()
	if a.pairing.Expired(now) {
		a.rotatePINLocked()
		a.publishLocked()
		if route == "POST /v3/pair/finish" {
			fail(w, 409, "PAIR_CODE_EXPIRED")
			return
		}
	}
	if route == "POST /v3/pair/start" {
		id, out, code := a.pairing.Start(now, a.saved.DeviceID, a.fingerprint, in.Message)
		if code != "" {
			status := http.StatusBadRequest
			switch code {
			case controlcore.PairRateLimited:
				status = http.StatusTooManyRequests
			case controlcore.PairSetupFailed:
				status = http.StatusInternalServerError
			case controlcore.PairCodeExpired:
				status = http.StatusConflict
			}
			fail(w, status, code)
			return
		}
		reply(w, 200, map[string]any{"id": id, "message": out})
		return
	}
	if code := a.pairing.Finish(now, in.ID, in.Message); code != "" {
		if code == controlcore.PairCodeExpired {
			fail(w, 409, code)
		} else {
			fail(w, 401, code)
		}
		return
	}
	if len(a.saved.Paired) >= 64 {
		fail(w, 409, "PAIR_LIMIT_REACHED")
		return
	}
	token := hex.EncodeToString(controlcore.RandomBytes(32))
	key := digest(token)
	if a.saved.Paired == nil {
		a.saved.Paired = make(map[string]bool)
	}
	a.saved.Paired[key] = true
	if err := a.persistLocked(); err != nil {
		delete(a.saved.Paired, key)
		fail(w, 500, "SAVE_FAILED")
		return
	}
	if a.status.State == "unpaired" {
		a.status.State = "waiting_host"
	}
	a.rotatePINLocked()
	a.updatePowerLocked()
	a.publishLocked()
	reply(w, 200, map[string]string{"token": token, "device_id": a.saved.DeviceID})
}
