package main

import (
	"bufio"
	"context"
	"encoding/hex"
	"encoding/json"
	"io"
	"net/http"
	"slices"
	"strings"
	"time"

	"wyse-receiver/internal/controlcore"
)

const touchGrantLifetime = 2 * time.Second
const touchFrameLifetime = 350 * time.Millisecond
const maxTouchContacts = 10

type touchContact struct {
	ID int `json:"id"`
	X  int `json:"x"`
	Y  int `json:"y"`
}

type touchFrame struct {
	Epoch string `json:"epoch"`
	touchSnapshot
}

type touchSnapshot struct {
	Contacts []touchContact `json:"contacts"`
	Canceled bool           `json:"canceled,omitempty"`
}

type touchTarget struct {
	Epoch     string `json:"epoch"`
	Connector string `json:"connector,omitempty"`
	PlayerPID int    `json:"player_pid,omitempty"`
	Width     int    `json:"width"`
	Height    int    `json:"height"`
}

type touchGrant struct {
	touchTarget
	session  *outputSession
	owner    string
	leaseID  string
	until    time.Time
	queuedAt time.Time
	frames   []touchSnapshot
	changed  chan struct{}
	polling  bool
}

func (a *Agent) touchCapable() bool {
	if a.controlOnly {
		return a.androidPlayback != nil || a.platformPlayer != ""
	}
	return a.linuxTouch != nil && a.linuxTouch.HasDevice()
}

func (a *Agent) activeTouchGrantLocked(now time.Time) *touchGrant {
	return a.validateTouchGrantLocked(a.touchGrant, now)
}

func (a *Agent) validateTouchGrantLocked(g *touchGrant, now time.Time) *touchGrant {
	if g == nil || !now.Before(g.until) || (a.touchGrant != g && a.splitTouchGrants[g.Connector] != g) {
		return nil
	}
	lease := a.leaseForOwnerLocked(g.owner)
	if lease == nil || lease.ID != g.leaseID || lease.Expired(now) ||
		a.isOwnerDisplayOffLocked(g.owner, now) || a.touchOutputLocked(g.owner, g.session.request.Connector, g.session.request.VideoPort) != g.session {
		return nil
	}
	return g
}

func (a *Agent) touchOutputLocked(owner, connector string, port int) *outputSession {
	s := a.outputs[connector]
	lease := a.leaseForOwnerLocked(owner)
	if !a.touchCapable() || lease == nil || !lease.Explicit || s == nil || s.cancel == nil || s.Profile == nil || s.request.VideoPort != port ||
		(s.owner != "" && s.owner != owner) ||
		s.request.Generation != a.status.Generation || len(a.status.Displays) != 1 || !a.status.Displays[0].Active || s.covered {
		return nil
	}
	parent := a.status.Displays[0].Connector
	if connector != parent {
		if a.androidPlayback == nil || s.display.Parent != parent {
			return nil
		}
		actual, ok := a.resolveOutput(a.status.Displays, owner, connector, s.display.EDIDHash)
		if !ok || !sameOutputGeometry(actual, s.display) {
			return nil
		}
	}
	if a.controlOnly {
		if a.androidPlayback != nil && s.State == "streaming" || s.playerPID != 0 && s.State == "rendering_unverified" {
			return s
		}
		return nil
	}
	// Linux Debian receiver with unambiguous single direct touchscreen + single active display.
	if s.State == "streaming" || s.State == "rendering_unverified" {
		return s
	}
	return nil
}

func (a *Agent) clearTouchLocked() {
	if a.linuxTouch != nil {
		a.linuxTouch.Stop()
	}
	if a.touchGrant != nil {
		close(a.touchGrant.changed)
		a.touchGrant = nil
	}
}

func (a *Agent) grantForTouchLocked(s *outputSession, owner, leaseID string, now time.Time) *touchGrant {
	connector := s.request.Connector
	var g *touchGrant
	if s.display.Parent == "" {
		g = a.touchGrant
	} else {
		g = a.splitTouchGrants[connector]
	}
	if a.validateTouchGrantLocked(g, now) != nil && g.session == s {
		return g
	}
	if g != nil {
		a.removeTouchGrantLocked(g)
	}
	g = &touchGrant{touchTarget: touchTarget{Epoch: hex.EncodeToString(controlcore.RandomBytes(16)), Connector: connector,
		PlayerPID: s.playerPID, Width: s.Profile.Width, Height: s.Profile.Height}, session: s,
		owner: owner, leaseID: leaseID, changed: make(chan struct{})}
	if s.display.Parent == "" {
		a.touchGrant = g
	} else {
		if a.splitTouchGrants == nil {
			a.splitTouchGrants = make(map[string]*touchGrant)
		}
		a.splitTouchGrants[connector] = g
	}
	return g
}

func (a *Agent) removeTouchGrantLocked(g *touchGrant) {
	if a.touchGrant == g {
		a.clearTouchLocked()
	} else if a.splitTouchGrants[g.Connector] == g {
		close(g.changed)
		delete(a.splitTouchGrants, g.Connector)
	}
}

func (a *Agent) localSplitTouchLocked(now time.Time) []touchTarget {
	var targets []touchTarget
	for _, g := range a.splitTouchGrants {
		if a.validateTouchGrantLocked(g, now) == nil {
			a.removeTouchGrantLocked(g)
			continue
		}
		targets = append(targets, g.touchTarget)
	}
	slices.SortFunc(targets, func(a, b touchTarget) int { return strings.Compare(a.Connector, b.Connector) })
	return targets
}

func (a *Agent) localTouchLocked(now time.Time) *touchTarget {
	if g := a.activeTouchGrantLocked(now); g != nil {
		return &g.touchTarget
	}
	a.clearTouchLocked()
	return nil
}

func (a *Agent) pollTouch(w http.ResponseWriter, r *http.Request) {
	var in struct {
		Connector string `json:"connector"`
		Port      int    `json:"video_port"`
	}
	if !readJSON(w, r, &in) {
		return
	}
	a.mu.Lock()
	now := time.Now()
	owner, _ := a.authenticateLocked(r)
	if owner == "" {
		a.mu.Unlock()
		fail(w, http.StatusUnauthorized, "AUTH_EXPIRED")
		return
	}
	lease := a.leaseForOwnerLocked(owner)
	if lease == nil || !lease.Explicit || lease.Expired(now) || !lease.Matches(owner, requestPeer(r), r.Header.Get(leaseHeader), false) {
		a.mu.Unlock()
		fail(w, http.StatusConflict, "SESSION_EXPIRED")
		return
	}
	s := a.touchOutputLocked(owner, in.Connector, in.Port)
	if s == nil || a.isOwnerDisplayOffLocked(owner, now) {
		a.mu.Unlock()
		fail(w, http.StatusConflict, "TOUCH_NOT_READY")
		return
	}
	g := a.grantForTouchLocked(s, owner, lease.ID, now)
	if g.polling {
		a.mu.Unlock()
		fail(w, http.StatusConflict, "TOUCH_POLL_BUSY")
		return
	}
	g.polling = true
	defer func() {
		a.mu.Lock()
		g.polling = false
		a.mu.Unlock()
	}()
	g.until = now.Add(touchGrantLifetime)
	if a.linuxTouch != nil && a.linuxTouch.HasDevice() {
		a.linuxTouch.StartForGrant(a, g.Epoch, s.request.Connector)
	}
	a.publishLocked()
	changed := g.changed
	wait := len(g.frames) == 0
	a.mu.Unlock()
	if wait {
		timer := time.NewTimer(250 * time.Millisecond)
		defer timer.Stop()
		select {
		case <-changed:
		case <-timer.C:
		case <-r.Context().Done():
			return
		}
	}
	a.mu.Lock()
	if r.Context().Err() != nil {
		a.mu.Unlock()
		return
	}
	if a.validateTouchGrantLocked(g, time.Now()) != g {
		a.mu.Unlock()
		fail(w, http.StatusConflict, "TOUCH_NOT_READY")
		return
	}
	if time.Since(g.queuedAt) > touchFrameLifetime && len(g.frames) != 0 {
		// Loss of continuity ends the gesture. Require a fresh down sequence.
		a.removeTouchGrantLocked(g)
		a.publishLocked()
		a.mu.Unlock()
		fail(w, http.StatusConflict, "TOUCH_NOT_READY")
		return
	}
	frames := g.frames
	g.frames = nil
	a.mu.Unlock()
	reply(w, http.StatusOK, struct {
		Epoch  string          `json:"epoch"`
		Frames []touchSnapshot `json:"frames"`
	}{g.Epoch, frames})
}

// streamTouch serves a persistent TLS NDJSON touch stream (POST /v3/touch/stream) over the existing
// control connection, eliminating long-poll round-trip latency while preserving identical auth/lease checks.
func (a *Agent) streamTouch(w http.ResponseWriter, r *http.Request) {
	var in struct {
		Connector string `json:"connector"`
		Port      int    `json:"video_port"`
	}
	if !readJSON(w, r, &in) {
		return
	}
	a.mu.Lock()
	now := time.Now()
	owner, _ := a.authenticateLocked(r)
	if owner == "" {
		a.mu.Unlock()
		fail(w, http.StatusUnauthorized, "AUTH_EXPIRED")
		return
	}
	lease := a.leaseForOwnerLocked(owner)
	if lease == nil || !lease.Explicit || lease.Expired(now) || !lease.Matches(owner, requestPeer(r), r.Header.Get(leaseHeader), false) {
		a.mu.Unlock()
		fail(w, http.StatusConflict, "SESSION_EXPIRED")
		return
	}
	s := a.touchOutputLocked(owner, in.Connector, in.Port)
	if s == nil || a.isOwnerDisplayOffLocked(owner, now) {
		a.mu.Unlock()
		fail(w, http.StatusConflict, "TOUCH_NOT_READY")
		return
	}
	g := a.grantForTouchLocked(s, owner, lease.ID, now)
	if g.polling {
		a.mu.Unlock()
		fail(w, http.StatusConflict, "TOUCH_POLL_BUSY")
		return
	}
	g.polling = true
	g.until = now.Add(touchGrantLifetime)
	if a.linuxTouch != nil && a.linuxTouch.HasDevice() {
		a.linuxTouch.StartForGrant(a, g.Epoch, s.request.Connector)
	}
	a.publishLocked()
	a.mu.Unlock()

	defer func() {
		a.mu.Lock()
		g.polling = false
		a.removeTouchGrantLocked(g)
		a.publishLocked()
		a.mu.Unlock()
	}()

	rc := http.NewResponseController(w)
	_ = rc.SetWriteDeadline(time.Time{})
	w.Header().Set("Content-Type", "application/x-ndjson")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(http.StatusOK)
	_ = rc.Flush()

	heartbeat := time.NewTicker(900 * time.Millisecond)
	defer heartbeat.Stop()

	type batchMsg struct {
		Epoch  string          `json:"epoch"`
		Frames []touchSnapshot `json:"frames"`
	}
	writeBatch := func(frames []touchSnapshot) error {
		b, err := json.Marshal(batchMsg{Epoch: g.Epoch, Frames: frames})
		if err != nil {
			return err
		}
		b = append(b, '\n')
		// Bound each individual write/flush so a stalled client cannot block revocation or shutdown.
		_ = rc.SetWriteDeadline(time.Now().Add(2 * time.Second))
		if _, err := w.Write(b); err != nil {
			return err
		}
		return rc.Flush()
	}

	// Send initial epoch handshake immediately so the host confirms stream readiness without waiting.
	if err := writeBatch(nil); err != nil {
		return
	}

	for {
		a.mu.Lock()
		now := time.Now()
		if a.validateTouchGrantLocked(g, now) != g {
			a.mu.Unlock()
			return
		}
		g.until = now.Add(touchGrantLifetime)
		if len(g.frames) > 0 {
			if time.Since(g.queuedAt) > touchFrameLifetime {
				a.removeTouchGrantLocked(g)
				a.publishLocked()
				a.mu.Unlock()
				return
			}
			frames := g.frames
			g.frames = nil
			a.mu.Unlock()
			if err := writeBatch(frames); err != nil {
				return
			}
			continue
		}
		changed := g.changed
		a.mu.Unlock()

		select {
		case <-changed:
		case <-heartbeat.C:
			if err := writeBatch(nil); err != nil {
				return
			}
		case <-r.Context().Done():
			return
		}
	}
}

func (a *Agent) acceptTouchFrame(frame touchFrame, now time.Time) {
	if frame.Contacts == nil || len(frame.Contacts) > maxTouchContacts || frame.Canceled && len(frame.Contacts) != 0 {
		return
	}
	var seen uint32
	for _, contact := range frame.Contacts {
		if contact.ID < 0 || contact.ID > 31 || contact.X < 0 || contact.X > 65535 || contact.Y < 0 || contact.Y > 65535 || seen&(1<<contact.ID) != 0 {
			return
		}
		seen |= 1 << contact.ID
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	g := a.activeTouchGrantLocked(now)
	if g == nil || g.Epoch != frame.Epoch {
		g = nil
		for _, candidate := range a.splitTouchGrants {
			if candidate.Epoch == frame.Epoch {
				g = a.validateTouchGrantLocked(candidate, now)
				break
			}
		}
	}
	if g == nil || g.Epoch != frame.Epoch {
		return
	}
	if len(g.frames) >= 32 {
		a.removeTouchGrantLocked(g)
		a.publishLocked()
		return
	}
	if len(g.frames) == 0 {
		g.queuedAt = now
	}
	g.frames = append(g.frames, frame.touchSnapshot)
	close(g.changed)
	g.changed = make(chan struct{})
}

func (a *Agent) readLocalCommands(ctx context.Context, source io.Reader) {
	scanner := bufio.NewScanner(source)
	scanner.Buffer(make([]byte, 1024), 4096)
	for scanner.Scan() {
		var command struct {
			touchFrame
			Download        string `json:"download_release"`
			PowerMenuAction string `json:"power_menu_action"`
			Placement       string `json:"playback_placement"`
			Placed          bool   `json:"placed"`
		}
		if json.Unmarshal(scanner.Bytes(), &command) == nil {
			if command.Download != "" {
				a.startReceiverDownload(ctx, command.Download)
			} else if command.PowerMenuAction != "" {
				if a.powerKey != nil {
					a.powerKey.HandleLocalAction(command.PowerMenuAction, 0, 0)
				}
			} else if a.platformPlayer != "" && len(command.Placement) == 32 {
				a.updateLocalPlacement(command.Placement, command.Placed)
			} else {
				a.acceptTouchFrame(command.touchFrame, time.Now())
			}
		}
	}
}
