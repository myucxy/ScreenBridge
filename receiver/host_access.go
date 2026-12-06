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

	"wyse-receiver/internal/shortpair"
)

const leaseLifetime = 30 * time.Second
const maxPINAttempts = 5
const leaseHeader = "X-ScreenBridge-Lease"
const clientProtocolHeader = "X-ScreenBridge-Client"

type hostLease struct {
	owner, id, peer string
	expires         time.Time
}

type pendingPair struct {
	mac     []byte
	expires time.Time
}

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
	if a.lease.owner == "" {
		s.Host = ""
	}
	if a.lease.owner != "" {
		s.Usage = "busy"
		if a.lease.owner == owner {
			s.Usage = "owned"
		} else {
			s.Host, s.Profile, s.Outputs, s.RequestID, s.LastError, s.Layout = "", nil, nil, "", "", ""
		}
	}
	return s
}

func (a *Agent) hostAddressLocked() string {
	if a.lease.owner != "" {
		return a.lease.peer
	}
	return a.saved.Host
}

func (a *Agent) releaseLeaseLocked() {
	a.clearOutputsLocked()
	a.stopLocked("waiting_host")
	a.lease = hostLease{}
	a.leaseExplicit = false
	a.hostSleepUntil = time.Time{}
	a.updatePowerLocked()
	a.publishLocked()
}

func (a *Agent) allowIdleSettingLocked(r *http.Request) bool {
	a.expireLeaseLocked(time.Now())
	owner, _ := a.authenticateLocked(r)
	return a.lease.owner == "" && owner != "" && r.Header.Get(leaseHeader) == ""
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
	if a.lease.owner == owner && !a.allowControlLocked(w, r, false, false) {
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
	if a.lease.owner == owner {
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
	if a.lease.owner != "" && !now.Before(a.lease.expires) {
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

func (a *Agent) takeLeaseLocked(owner, peer, id string, now time.Time) {
	if a.lease.owner == "" {
		a.lease = hostLease{owner: owner, peer: peer, id: id}
	}
	a.lease.expires = now.Add(leaseLifetime)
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
	if a.lease.owner != "" && a.lease.owner != owner {
		fail(w, 409, "RECEIVER_IN_USE")
		return false
	}
	if a.lease.owner == "" && legacy && r.Header.Get(leaseHeader) == "" {
		if legacyMayAcquire {
			peer := requestPeer(r)
			if peer == "" {
				fail(w, 400, "INVALID_HOST")
				return false
			}
			a.takeLeaseLocked(owner, peer, hex.EncodeToString(randomBytes(24)), now)
		} else if legacyWhileIdle {
			return true
		}
	}
	id := r.Header.Get(leaseHeader)
	if a.lease.owner == owner && requestPeer(r) == a.lease.peer &&
		(legacy && id == "" && !a.leaseExplicit || subtle.ConstantTimeCompare([]byte(id), []byte(a.lease.id)) == 1) {
		a.lease.expires = now.Add(leaseLifetime)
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
	if a.lease.owner != "" && (a.lease.owner != owner || a.lease.peer != peer || subtle.ConstantTimeCompare([]byte(a.lease.id), []byte(id)) != 1) {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	if a.resumeReserve.Owner == owner {
		a.clearResumeReservationLocked()
	}
	a.takeLeaseLocked(owner, peer, id, now)
	a.leaseExplicit = true
	a.publishLocked()
	reply(w, 200, map[string]string{"lease": a.lease.id})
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
	if !now.Before(a.pinExpiry) {
		a.rotatePINLocked()
		a.publishLocked()
		if route == "POST /v3/pair/finish" {
			fail(w, 409, "PAIR_CODE_EXPIRED")
			return
		}
	}
	if route == "POST /v3/pair/start" {
		if a.attempts >= maxPINAttempts {
			fail(w, 429, "PAIR_RATE_LIMITED")
			return
		}
		a.attempts++
		if a.pairWindow == nil {
			window, err := shortpair.NewWindow(a.pin, a.saved.DeviceID, a.fingerprint)
			if err != nil {
				fail(w, 500, "PAIR_SETUP_FAILED")
				return
			}
			a.pairWindow = window
		}
		out, mac, err := a.pairWindow.Start(in.Message)
		if err != nil {
			fail(w, 400, "INVALID_REQUEST")
			return
		}
		id := hex.EncodeToString(randomBytes(16))
		if a.pendingPairs == nil {
			a.pendingPairs = make(map[string]pendingPair)
		}
		a.pendingPairs[id] = pendingPair{mac: mac, expires: now.Add(20 * time.Second)}
		reply(w, 200, map[string]any{"id": id, "message": out})
		return
	}
	pending, ok := a.pendingPairs[in.ID]
	delete(a.pendingPairs, in.ID)
	if !ok || !now.Before(pending.expires) || a.pairWindow == nil {
		fail(w, 409, "PAIR_CODE_EXPIRED")
		return
	}
	if a.pairWindow.Finish(in.Message, pending.mac) != nil {
		fail(w, 401, "PAIR_CODE_INVALID")
		return
	}
	if len(a.saved.Paired) >= 64 {
		fail(w, 409, "PAIR_LIMIT_REACHED")
		return
	}
	token := hex.EncodeToString(randomBytes(32))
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
