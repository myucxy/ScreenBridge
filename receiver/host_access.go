package main

import (
	"crypto/subtle"
	"encoding/hex"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"time"

	"wyse-receiver/internal/controlcore"
	"wyse-receiver/internal/shortpair"
)

const leaseHeader = "X-ScreenBridge-Lease"
const clientProtocolHeader = "X-ScreenBridge-Client"
const sharingHeader = "X-ScreenBridge-Sharing"

func (a *Agent) pairedLocked() bool { return a.saved.TokenHash != "" || len(a.saved.Paired) != 0 }

func (a *Agent) perOutputSharingEnabled() bool {
	return !a.controlOnly || a.platformPlayer != ""
}

func (a *Agent) isSharedRequest(r *http.Request) bool {
	return r != nil && (a.perOutputSharingEnabled() || a.androidPlayback != nil && configClient(r) && len(a.saved.Config.Layouts) > 0) && strings.EqualFold(strings.TrimSpace(r.Header.Get(sharingHeader)), "per-output")
}

func (a *Agent) hasAnyLeaseLocked() bool {
	return a.lease.Owner != "" || len(a.leases) > 0
}

func (a *Agent) hasOtherLeaseLocked(owner string) bool {
	if a.lease.Owner != "" && a.lease.Owner != owner {
		return true
	}
	for k := range a.leases {
		if k != owner {
			return true
		}
	}
	return false
}

func (a *Agent) leaseForOwnerLocked(owner string) *controlcore.Lease {
	if owner == "" {
		return nil
	}
	if l, ok := a.leases[owner]; ok && l != nil && l.Owner == owner {
		return l
	}
	if a.lease.Owner == owner {
		return &a.lease
	}
	return nil
}

func (a *Agent) peerForOwnerLocked(owner string) string {
	if l := a.leaseForOwnerLocked(owner); l != nil && l.Peer != "" {
		return l.Peer
	}
	return a.hostAddressLocked()
}

func (a *Agent) isOwnerDisplayOffLocked(owner string, now time.Time) bool {
	state := a.ownerDisplayPowerLocked(owner, now)
	return state == "off" || state == "suspended"
}

func (a *Agent) ownerDisplayPowerLocked(owner string, now time.Time) string {
	if lease := a.leaseForOwnerLocked(owner); lease != nil && lease.PowerSequence != 0 && !lease.Expired(now) {
		return lease.DisplayPower
	}
	if owner != "" {
		if until, ok := a.hostSleeps[owner]; ok && now.Before(until) {
			return "off"
		}
		if a.lease.Owner == owner && now.Before(a.hostSleepUntil) {
			return "off"
		}
		return ""
	}
	if now.Before(a.hostSleepUntil) {
		return "off"
	}
	return ""
}

func (a *Agent) hasAnyActiveHostSleepLocked(now time.Time) bool {
	if now.Before(a.hostSleepUntil) {
		return true
	}
	if a.lease.Owner != "" && a.isOwnerDisplayOffLocked(a.lease.Owner, now) {
		return true
	}
	for owner := range a.leases {
		if a.isOwnerDisplayOffLocked(owner, now) {
			return true
		}
	}
	return false
}

func (a *Agent) allLeasesSleepingLocked(now time.Time) bool {
	if a.externalCast != nil {
		return false
	}
	if a.lease.Owner != "" {
		return a.isOwnerDisplayOffLocked(a.lease.Owner, now)
	}
	if len(a.leases) == 0 {
		return now.Before(a.hostSleepUntil)
	}
	for owner := range a.leases {
		if !a.isOwnerDisplayOffLocked(owner, now) {
			return false
		}
	}
	return true
}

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
	return a.statusForRequestLocked(owner, false)
}

func (a *Agent) statusForRequestLocked(owner string, sharedClient bool) Status {
	return a.projectStatusLocked(owner, sharedClient, false)
}

func (a *Agent) projectStatusLocked(owner string, sharedClient, regions bool) Status {
	s := a.snapshotLocked()
	if !regions && len(a.leases) == 0 {
		for _, layout := range a.saved.Config.Layouts {
			if len(layout.displays(s.Displays)) != 0 {
				s.Outputs = append(s.Outputs, outputStatus{Connector: layout.Plan.Connector, Occupied: true, State: "in_use"})
			}
		}
	}
	s.SplitPlayback = a.supportsSplitPlayback()
	if s.SplitPlayback {
		s.SplitMaxWidth, s.SplitMaxHeight, s.SplitBudgetKbps, _ = a.splitLimits()
	}
	if a.splitOwner == owner && owner != "" {
		s.SplitDisplays = a.logicalSplitDisplays(a.status.Displays)
	}
	now := time.Now()
	s.Usage = "idle"
	if !a.hasAnyLeaseLocked() {
		s.Host = ""
		return s
	}
	// The local snapshot deliberately omits telemetry to keep configuration cursors
	// and local state files stable. Shared projections below rebuild their own list.
	if owner != "" && (a.lease.Owner == owner || !sharedClient && len(a.leases) == 1 && a.leases[owner] != nil) {
		for i := range s.Outputs {
			out := &s.Outputs[i]
			if session := a.outputs[out.Connector]; session != nil && session.owner == owner && !out.Occupied && session.cancel != nil && session.retryFPS == 0 {
				out.Stats = session.Stats.live(now)
			}
		}
	}
	// Exclusive legacy lease active.
	if a.lease.Owner != "" {
		s.Usage = "busy"
		if a.lease.Owner == owner {
			s.Usage = "owned"
			// Mirror/legacy playback has no entry in the shared output map.
			if a.legacyOutput != nil && s.Profile != nil && s.Layout != "outputs" {
				output := *a.legacyOutput
				output.State, output.LastError, output.Stats = s.State, s.LastError, output.Stats.live(now)
				s.Outputs = append(s.Outputs, output)
			}
			s.HostDisplay = a.ownerDisplayPowerLocked(owner, now)
		} else {
			s.Host, s.Profile, s.Outputs, s.RequestID, s.LastError, s.Layout = "", nil, nil, "", "", ""
		}
		return s
	}
	// Shared per-output leases active (len(a.leases) > 0).
	if !sharedClient {
		if l := a.leases[owner]; l != nil && len(a.leases) == 1 {
			s.Usage = "owned"
			s.Host = l.Peer
			s.HostDisplay = a.ownerDisplayPowerLocked(owner, now)
			return s
		}
		s.Usage = "busy"
		s.Host, s.Profile, s.Outputs, s.RequestID, s.LastError, s.Layout = "", nil, nil, "", "", ""
		return s
	}

	// Shared client view: own outputs in full, other hosts' active/sleeping outputs sanitized as occupied.
	outputs := make([]outputStatus, 0, len(a.outputs)+len(a.sleepingOutputs))
	occupiedByOther := make(map[string]bool)
	otherActiveStreams := 0
	ownHasOutput := false
	seenConn := make(map[string]bool)

	for conn, session := range a.outputs {
		if session == nil {
			continue
		}
		if session.owner == owner {
			st := a.outputStatusLocked(session, now)
			st.Occupied = false
			outputs = append(outputs, st)
			seenConn[conn] = true
			if session.cancel != nil || session.covered {
				ownHasOutput = true
			}
		} else if session.cancel != nil || session.covered {
			if session.display.Parent != "" && (!regions || a.layoutForLocked(session.display.Parent) == nil) {
				conn = session.display.Parent
			}
			if !seenConn[conn] {
				outputs = append(outputs, outputStatus{Connector: conn, State: "in_use", Occupied: true})
				seenConn[conn] = true
			}
			occupiedByOther[conn] = true
			if session.cancel != nil {
				otherActiveStreams++
			}
		}
	}
	for conn, sleep := range a.sleepingOutputs {
		if sleep == nil || sleep.Owner == owner {
			continue
		}
		if sleep.Display.Parent != "" && (!regions || a.layoutForLocked(sleep.Display.Parent) == nil) {
			conn = sleep.Display.Parent
		}
		occupiedByOther[conn] = true
		if !seenConn[conn] {
			outputs = append(outputs, outputStatus{
				Connector: conn,
				State:     "in_use",
				Occupied:  true,
			})
			seenConn[conn] = true
		}
	}
	if a.splitPlan != nil && a.splitOwner != owner {
		connector := a.splitPlan.Connector
		occupiedByOther[connector] = true
		if !seenConn[connector] {
			outputs = append(outputs, outputStatus{Connector: connector, State: "in_use", Occupied: true})
		}
	}
	for _, layout := range a.saved.Config.Layouts {
		if !regions && len(layout.displays(s.Displays)) != 0 {
			conn := layout.Plan.Connector
			occupiedByOther[conn] = true
			if !seenConn[conn] {
				outputs = append(outputs, outputStatus{Connector: conn, State: "in_use", Occupied: true})
			}
		}
	}
	slices.SortFunc(outputs, func(l, r outputStatus) int { return strings.Compare(l.Connector, r.Connector) })
	s.Outputs = outputs

	if l := a.leases[owner]; l != nil {
		s.Host = l.Peer
	} else {
		s.Host = ""
		s.Profile, s.RequestID, s.LastError = nil, "", ""
	}
	s.HostDisplay = a.ownerDisplayPowerLocked(owner, now)

	// Recompute overall State strictly from owner's own outputs so another host's stream does not mislead this host.
	if s.Layout == "outputs" {
		s.State = "waiting_host"
		if a.saved.Paused && !ownHasOutput {
			s.State = "paused"
		}
		for _, state := range []string{"streaming", "rendering_unverified", "starting", "video_pairing"} {
			if slices.ContainsFunc(s.Outputs, func(o outputStatus) bool { return !o.Occupied && o.State == state }) {
				s.State = state
				break
			}
		}
	}

	activeDisplaySet := make(map[string]bool, len(s.Displays))
	for _, d := range s.Displays {
		if d.Active && !d.LinkBad {
			activeDisplaySet[d.Connector] = true
		}
	}
	occupiedActiveCount := 0
	for conn := range occupiedByOther {
		if activeDisplaySet[conn] {
			occupiedActiveCount++
		}
	}
	ownLease := a.leases[owner] != nil
	if ownLease {
		// Always report "owned" to an authenticated lease holder so host poll loops never mistake
		// a coexisting second host for lease loss; occupied sibling outputs are marked per-connector.
		s.Usage = "owned"
	} else if len(activeDisplaySet) > 0 && occupiedActiveCount >= len(activeDisplaySet) {
		s.Usage = "busy"
	} else {
		s.Usage = "shared"
	}

	if !a.controlOnly && (otherActiveStreams > 0 || len(a.leases) > 1) {
		if hwMax := a.effectiveHardwareProfile().MaxBitrateKbps; hwMax > 0 {
			ownActiveStreams := 0
			for _, o := range s.Outputs {
				if !o.Occupied && o.State != "waiting_host" && o.State != "paused" {
					ownActiveStreams++
				}
			}
			// Stabilize divisor across transient restarts using at least len(a.leases) so coexisting
			// hosts never see PerOutputMaxBitrateKbps flip-flop between 0 and hwMax/2.
			totalStreams := max(len(a.leases), otherActiveStreams+max(1, ownActiveStreams))
			perOutput := hwMax / totalStreams
			if perOutput < 8000 {
				perOutput = 8000
			}
			s.PerOutputMaxBitrateKbps = perOutput
		}
	}
	return s
}

func (a *Agent) hostAddressLocked() string {
	if a.lease.Owner != "" {
		return a.lease.Peer
	}
	if len(a.leases) == 1 {
		for _, l := range a.leases {
			if l != nil {
				return l.Peer
			}
		}
	}
	return a.saved.Host
}

func (a *Agent) releaseLeaseLocked() {
	a.claims = nil
	a.clearOutputsLocked()
	a.splitOwner, a.splitPlan = "", nil
	a.wakeOwnerOutputsLocked("")
	a.stopLocked("waiting_host")
	a.lease = controlcore.Lease{}
	a.leases = nil
	a.hostSleepUntil = time.Time{}
	a.hostSleeps = nil
	a.updatePowerLocked()
	a.publishLocked()
}

func (a *Agent) releaseOwnerLeaseLocked(owner string) {
	if owner == "" {
		return
	}
	if _, ok := a.leases[owner]; ok {
		a.releaseClaimsLocked(owner)
		a.clearOwnerOutputsLocked(owner)
		if a.splitOwner == owner {
			a.splitOwner, a.splitPlan = "", nil
		}
		a.wakeOwnerOutputsLocked(owner)
		delete(a.hostSleeps, owner)
		delete(a.leases, owner)
		if len(a.leases) == 0 {
			a.leases = nil
			a.hostSleepUntil = time.Time{}
			if a.proc == nil && !a.hasOutputPlayersLocked() && a.status.Layout == "outputs" {
				a.status.Layout = ""
				a.status.State = "waiting_host"
			}
		}
		a.updatePowerLocked()
		a.publishLocked()
		return
	}
	if a.lease.Owner == owner {
		a.releaseLeaseLocked()
	}
}

func (a *Agent) allowIdleSettingLocked(r *http.Request) bool {
	a.expireLeaseLocked(time.Now())
	owner, _ := a.authenticateLocked(r)
	return !a.hasAnyLeaseLocked() && owner != "" && r.Header.Get(leaseHeader) == ""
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
	if a.leaseForOwnerLocked(owner) != nil && !a.allowControlLocked(w, r, false, false) {
		return
	}
	videoPath := a.videoRootLocked(owner)
	previousConfig := a.saved.Config
	previousPrivate := a.saved.PrivateLayouts
	if len(previousPrivate) > 0 {
		remaining := make(map[string]string)
		for connector, holder := range previousPrivate {
			if holder != owner {
				remaining[connector] = holder
			}
		}
		if len(remaining) != len(previousPrivate) {
			a.saved.Config.Layouts = slices.DeleteFunc(slices.Clone(a.saved.Config.Layouts), func(layout publishedLayout) bool { return previousPrivate[layout.Plan.Connector] == owner })
			a.saved.PrivateLayouts = remaining
			a.bumpConfigLocked()
		}
	}
	if legacy {
		a.saved.TokenHash = ""
	} else {
		delete(a.saved.Paired, owner)
	}
	if err := a.persistLocked(); err != nil {
		a.saved.Config = previousConfig
		a.saved.PrivateLayouts = previousPrivate
		if legacy {
			a.saved.TokenHash = owner
		} else {
			a.saved.Paired[owner] = true
		}
		fail(w, 500, "SAVE_FAILED")
		return
	}
	if a.leaseForOwnerLocked(owner) != nil {
		a.releaseOwnerLeaseLocked(owner)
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
	if len(a.leases) > 0 {
		var expired []string
		for owner, l := range a.leases {
			if l == nil || l.Expired(now) {
				expired = append(expired, owner)
			}
		}
		for _, owner := range expired {
			a.releaseOwnerLeaseLocked(owner)
		}
	}
	if len(a.hostSleeps) > 0 {
		var woke []string
		for owner, until := range a.hostSleeps {
			if !now.Before(until) {
				woke = append(woke, owner)
			}
		}
		for _, owner := range woke {
			delete(a.hostSleeps, owner)
			a.wakeOwnerOutputsLocked(owner)
		}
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
	return a.allowControlInternalLocked(w, r, legacyMayAcquire, legacyWhileIdle, false)
}

func (a *Agent) allowControlInternalLocked(w http.ResponseWriter, r *http.Request, legacyMayAcquire, legacyWhileIdle, allowDuringResume bool) bool {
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
	if !allowDuringResume {
		if resOwner := a.activeResumeOwnerLocked(now); resOwner != "" && resOwner != owner {
			fail(w, 409, "RECEIVER_IN_USE")
			return false
		}
	}
	// Check shared per-output lease first when this owner holds one in a.leases.
	if l := a.leases[owner]; l != nil {
		id := r.Header.Get(leaseHeader)
		if l.Matches(owner, requestPeer(r), id, false) {
			l.Touch(now)
			return true
		}
		fail(w, 409, "SESSION_EXPIRED")
		return false
	}
	if a.lease.Owner != "" && a.lease.Owner != owner {
		fail(w, 409, "RECEIVER_IN_USE")
		return false
	}
	if len(a.leases) > 0 {
		// Another host holds a shared lease while this caller does not hold one.
		if !a.isSharedRequest(r) {
			fail(w, 409, "RECEIVER_IN_USE")
			return false
		}
		fail(w, 409, "SESSION_EXPIRED")
		return false
	}
	if a.lease.Owner == "" && legacy && r.Header.Get(leaseHeader) == "" {
		if legacyMayAcquire {
			if len(a.saved.Config.Layouts) > 0 || a.trial != nil {
				fail(w, 409, "RECEIVER_IN_USE")
				return false
			}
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
	owner, _ := a.authenticateLocked(r)
	if route != "POST /v3/lease/acquire" {
		if !a.allowControlLocked(w, r, false, false) {
			return
		}
		if route == "POST /v3/lease/release" {
			a.releaseOwnerLeaseLocked(owner)
		}
		reply(w, 200, map[string]bool{"ok": true})
		return
	}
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
	if a.isSharedRequest(r) {
		// Shared per-output lease cannot coexist with a legacy exclusive lease or legacy single-stream player.
		if (a.lease.Owner != "" && a.lease.Owner != owner) || a.proc != nil {
			fail(w, 409, "RECEIVER_IN_USE")
			return
		}
		// Require matching peer and lease ID before migrating a live exclusive lease to shared mode.
		if a.lease.Owner == owner {
			if !a.lease.Matches(owner, peer, id, false) {
				fail(w, 409, "RECEIVER_IN_USE")
				return
			}
			if a.leases == nil {
				a.leases = make(map[string]*controlcore.Lease)
			}
			previous := a.lease
			a.leases[owner] = &previous
			a.lease = controlcore.Lease{}
			if !a.hostSleepUntil.IsZero() {
				if a.hostSleeps == nil {
					a.hostSleeps = make(map[string]time.Time)
				}
				a.hostSleeps[owner] = a.hostSleepUntil
				a.hostSleepUntil = time.Time{}
			}
		}
		if a.leases == nil {
			a.leases = make(map[string]*controlcore.Lease)
		}
		l := a.leases[owner]
		if l == nil {
			l = &controlcore.Lease{}
			a.leases[owner] = l
		}
		if !l.Acquire(owner, peer, id, now, true) {
			fail(w, 409, "RECEIVER_IN_USE")
			return
		}
		if a.resumeReserve.Owner == owner {
			a.clearResumeReservationLocked()
		}
		a.publishLocked()
		reply(w, 200, map[string]string{"lease": l.ID})
		return
	}
	// Legacy / exclusive lease acquire: cannot preempt another owner's shared lease.
	if len(a.publishedDisplaysLocked()) > 0 || a.trial != nil {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	if a.hasOtherLeaseLocked(owner) {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	if existing, ok := a.leases[owner]; ok {
		if !existing.Matches(owner, peer, id, false) {
			fail(w, 409, "RECEIVER_IN_USE")
			return
		}
		a.lease = *existing
		delete(a.leases, owner)
		if until, ok := a.hostSleeps[owner]; ok {
			a.hostSleepUntil = until
			delete(a.hostSleeps, owner)
		}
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
