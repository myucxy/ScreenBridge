package main

import (
	"errors"
	"net/http"
	"net/http/httptest"
	"os/exec"
	"slices"
	"strconv"
	"strings"
	"testing"
	"time"

	"wyse-receiver/internal/controlcore"
)

func TestOrderedWindowsDisplayPowerPreservesCoverAndLease(t *testing.T) {
	token := strings.Repeat("d", 64)
	owner := digest(token)
	other := digest(strings.Repeat("e", 64))
	lease := &controlcore.Lease{Owner: owner, ID: strings.Repeat("a", 48), Peer: "192.0.2.10", Expires: time.Now().Add(time.Minute)}
	second := &controlcore.Lease{Owner: other, ID: strings.Repeat("b", 48), Peer: "192.0.2.11", Expires: time.Now().Add(time.Minute)}
	monitor := "On"
	a := Agent{stateDir: t.TempDir(), controlOnly: true, platformPlayer: "test-player", saved: Saved{TokenHash: owner},
		leases: map[string]*controlcore.Lease{owner: lease, other: second}}
	// No display I/O or real player is involved. Closed done channels model the two running players.
	done := make(chan struct{})
	close(done)
	a.outputs = map[string]*outputSession{
		"DP1": {owner: owner, outputStatus: outputStatus{Connector: "DP1", State: "streaming"},
			display: Display{Connector: "DP1"}, cancel: func() {}, done: done},
		"DP2": {owner: other, outputStatus: outputStatus{Connector: "DP2", State: "streaming"},
			display: Display{Connector: "DP2"}, cancel: func() {}, done: done},
	}
	a.power.state = "on"
	a.power.run = func(args ...string) (string, error) {
		switch strings.Join(args, " ") {
		case "dpms force off":
			monitor = "Off"
		case "dpms force on":
			monitor = "On"
		}
		return "DPMS is Enabled\nMonitor is " + monitor, nil
	}
	request := func(method, path, body string, headers map[string]string) *httptest.ResponseRecorder {
		r := httptest.NewRequest(method, path, strings.NewReader(body))
		r.RemoteAddr = "192.0.2.10:12345"
		r.Header.Set("Authorization", "Bearer "+token)
		r.Header.Set(leaseHeader, lease.ID)
		r.Header.Set(clientProtocolHeader, "3")
		r.Header.Set(sharingHeader, "per-output")
		for key, value := range headers {
			r.Header.Set(key, value)
		}
		w := httptest.NewRecorder()
		a.handle(w, r)
		return w
	}
	power := func(state, mode string, sequence int) {
		t.Helper()
		headers := map[string]string{powerModeHeader: mode, powerSequenceHeader: strconv.Itoa(sequence)}
		if w := request(http.MethodPut, "/v2/display/host-power", `{"state":"`+state+`"}`, headers); w.Code != 200 {
			t.Fatalf("power %s, %s: %d %s", state, mode, w.Code, w.Body.String())
		}
	}
	power("on", "locked", 1)
	if monitor != "On" || !a.outputs["DP1"].covered || a.outputs["DP1"].cancel != nil || a.outputs["DP2"].cancel == nil {
		t.Fatal("locking should cover only the owning host's output without hardware standby")
	}
	if !a.power.sleepAt.IsZero() {
		t.Fatal("the local idle timer must stay inactive during the Windows lock screen")
	}
	power("off", "off", 2)
	if monitor != "On" || a.sleepingOutputs["DP1"] == nil || a.sleepingOutputs["DP2"] != nil {
		t.Fatal("shared standby affected a sibling output or skipped the covered output")
	}
	future := time.Now().Add(5 * time.Minute)
	lease.Touch(future)
	second.Touch(future)
	a.expireLeaseLocked(future)
	if !a.isOwnerDisplayOffLocked(owner, future) || a.sleepingOutputs["DP1"] == nil {
		t.Fatal("ordinary display-off must last as long as the authenticated lease is kept alive")
	}
	power("on", "locked", 4)
	power("off", "off", 3)
	request(http.MethodPut, "/v2/display/host-power", `{"state":"off"}`, nil)
	if a.statusForRequestLocked(owner, true).HostDisplay != "locked" || a.sleepingOutputs["DP1"] != nil || !a.outputs["DP1"].covered {
		t.Fatal("a stale off changed the state or the wake removed the lock cover")
	}
	if w := request(http.MethodPut, "/v2/output/apply", `{"connector":"DP1"}`, nil); w.Code != 409 || !strings.Contains(w.Body.String(), "HOST_SESSION_LOCKED") {
		t.Fatalf("new video was admitted on a locked screen: %d %s", w.Code, w.Body.String())
	}
	power("on", "on", 5)
	if w := request(http.MethodPost, "/v2/output/stop", `{"connector":"DP1"}`, map[string]string{keepCoverHeader: "1"}); w.Code != 200 || !a.outputs["DP1"].covered {
		t.Fatal("a recovery stop removed the cover before the next player was ready")
	}
	if st := a.statusForRequestLocked(other, true); len(st.Outputs) != 2 || !st.Outputs[0].Occupied {
		t.Fatal("another host can claim a covered output while it is recovering")
	}
	power("off", "suspended", 6)
	a.expireLeaseLocked(lease.Expires)
	if a.leaseForOwnerLocked(owner) != nil || a.outputs["DP1"] != nil || a.sleepingOutputs["DP1"] != nil || a.outputs["DP2"].cancel == nil {
		t.Fatal("expired host resources should be released independently of the other player's lease")
	}
}

func TestConnectorWakeQueuedBeforeNewDisplayOff(t *testing.T) {
	display := Display{Connector: "DP1", EDIDHash: "panel"}
	a := Agent{stateDir: t.TempDir(), sleepingOutputs: map[string]*sleepingOutput{
		"DP1": {Owner: "host", Connector: "DP1", Method: "xrandr", Display: display},
	}, outputs: map[string]*outputSession{
		"DP1": {owner: "host", covered: true, display: display, outputStatus: outputStatus{Connector: "DP1"}},
	}}
	a.displayIOMu.Lock()
	result := make(chan error, 1)
	go func() {
		a.mu.Lock()
		defer a.mu.Unlock()
		result <- a.wakeConnectorSynchronouslyReleasingMuLocked("host", "DP1")
	}()
	deadline := time.Now().Add(2 * time.Second)
	for {
		a.mu.Lock()
		if a.sleepingOutputs["DP1"].Waking {
			// A newer display-off replaces the pending wake while display I/O is busy.
			a.controlOnly = true // The ordering test does not issue real xrandr commands.
			a.sleepOwnerOutputsLocked("host")
			a.mu.Unlock()
			break
		}
		a.mu.Unlock()
		if time.Now().After(deadline) {
			a.displayIOMu.Unlock()
			t.Fatal("wake did not queue for the display I/O lock")
		}
		time.Sleep(time.Millisecond)
	}
	a.displayIOMu.Unlock()
	select {
	case err := <-result:
		if !errors.Is(err, errDisplayWakeSuperseded) {
			t.Fatalf("queued wake was not discarded: %v", err)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("queued wake did not finish")
	}
	a.mu.Lock()
	defer a.mu.Unlock()
	if s := a.sleepingOutputs["DP1"]; s == nil || s.Waking || s.Method != "xrandr" {
		t.Fatal("new display-off must keep the hardware wake method for the still-disabled screen")
	}
}

func TestDisplayPowerIdentityUsesConnectorAndEDID(t *testing.T) {
	saved := Display{Connector: "DP1", EDIDHash: "panel"}
	if !sameDisplayIdentity(saved, saved) || sameDisplayIdentity(Display{Connector: "DP2", EDIDHash: "panel"}, saved) ||
		sameDisplayIdentity(Display{Connector: "DP1", EDIDHash: "replacement"}, saved) {
		t.Fatal("display power should only act on the saved connector and EDID")
	}
}

func TestOutputApplyJoinsPendingConnectorWake(t *testing.T) {
	const connector = "DP1"
	sleep := &sleepingOutput{Owner: "host", Connector: connector, Method: "xrandr", Waking: true, TransitionID: 7}
	a := Agent{stateDir: t.TempDir(), sleepSeq: 7, sleepingOutputs: map[string]*sleepingOutput{connector: sleep}}
	a.displayIOMu.Lock()
	entered := make(chan struct{})
	result := make(chan error, 1)
	go func() {
		a.mu.Lock()
		defer a.mu.Unlock()
		close(entered)
		result <- a.wakeConnectorSynchronouslyReleasingMuLocked("host", connector)
	}()
	<-entered
	a.mu.Lock()
	seq := sleep.TransitionID
	// The already queued hardware wake succeeds before output apply can enter display I/O.
	a.finishConnectorWakeLocked(sleep, nil)
	a.mu.Unlock()
	a.displayIOMu.Unlock()
	select {
	case err := <-result:
		if err != nil || seq != 7 {
			t.Fatalf("output apply superseded the pending wake instead of reusing it: sequence=%d, err=%v", seq, err)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("waiting for the existing connector wake stalled")
	}
}

func TestHostDisplayPowerKeepsActiveSession(t *testing.T) {
	monitor := "On"
	token := strings.Repeat("a", 64)
	a := Agent{stateDir: t.TempDir(), saved: Saved{TokenHash: digest(token)}, proc: &exec.Cmd{}, status: Status{State: "rendering_unverified"}}
	a.power.run = func(args ...string) (string, error) {
		switch strings.Join(args, " ") {
		case "dpms force off":
			monitor = "Off"
		case "dpms force on":
			monitor = "On"
		}
		return "DPMS is Enabled\nMonitor is " + monitor, nil
	}
	a.power.initialize()
	request := func(state string, authorized bool) int {
		r := httptest.NewRequest(http.MethodPut, "/v2/display/host-power", strings.NewReader(`{"state":"`+state+`"}`))
		if authorized {
			r.Header.Add("Authorization", "Bearer "+token)
		}
		w := httptest.NewRecorder()
		a.handle(w, r)
		return w.Code
	}
	if request("off", false) != 401 || monitor != "On" {
		t.Fatal("an unauthenticated command switched off the display")
	}
	if request("off", true) != 200 || monitor != "Off" || a.proc == nil {
		t.Fatal("Windows failed to turn off the active display while retaining its session")
	}
	monitor = "On" // X11 input woke the output while Windows still reports it off.
	a.updatePowerLocked()
	if monitor != "Off" || a.snapshotLocked().HostDisplay != "off" {
		t.Fatal("an active stream overrode the host power state")
	}
	if request("on", true) != 200 || monitor != "On" || a.proc == nil || a.snapshotLocked().HostDisplay != "" {
		t.Fatal("Windows failed to wake the same display session")
	}
}

func TestDisplayPowerSleepsAndWakes(t *testing.T) {
	var commands []string
	monitor := "On"
	power := displayPower{run: func(args ...string) (string, error) {
		command := strings.Join(args, " ")
		commands = append(commands, command)
		switch command {
		case "dpms force off":
			monitor = "Off"
		case "dpms force on":
			monitor = "On"
		case "q":
			return "DPMS is Enabled\nMonitor is " + monitor, nil
		}
		return "", nil
	}}
	now := time.Unix(1700000000, 0)
	power.initialize()
	power.update(now, true, 60)
	if power.state != "on" || !power.sleepAt.Equal(now.Add(time.Minute)) {
		t.Fatalf("incorrect idle countdown: %+v", power)
	}
	power.update(now.Add(59*time.Second), true, 60)
	if slices.Contains(commands, "dpms force off") {
		t.Fatal("display slept before deadline")
	}
	power.update(now.Add(time.Minute), true, 60)
	if power.state != "standby" || monitor != "Off" || !power.sleepAt.IsZero() {
		t.Fatalf("display did not enter standby: %+v", power)
	}
	if err := power.wake(now.Add(2 * time.Minute)); err != nil || power.state != "on" || monitor != "On" {
		t.Fatalf("display did not wake on connection: %+v, %v", power, err)
	}
	for elapsed := 120; elapsed <= 360; elapsed += 10 {
		power.update(now.Add(time.Duration(elapsed)*time.Second), false, 60)
	}
	if power.state != "on" || !power.sleepAt.IsZero() {
		t.Fatal("active or unpaired display should stay awake")
	}
	power.update(now.Add(480*time.Second), true, 60)
	if power.state != "standby" {
		t.Fatal("display should sleep after stopping the stream")
	}
	monitor = "On"
	power.update(now.Add(481*time.Second), true, 60)
	if power.state != "on" || !power.sleepAt.Equal(now.Add(541*time.Second)) {
		t.Fatal("manual wake did not refresh the countdown")
	}
	power.update(now.Add(900*time.Second), true, 0)
	if power.state != "on" || !power.sleepAt.IsZero() {
		t.Fatal("never sleep must clear the countdown")
	}
}

func TestDisplayPowerFailure(t *testing.T) {
	fault := errors.New("DPMS can't reach monitor")
	power := displayPower{run: func(...string) (string, error) { return "", fault }}
	power.initialize()
	if power.state != "unsupported" {
		t.Fatal("unsupported hardware was reported as ready")
	}
	power.state = "standby"
	if !errors.Is(power.wake(time.Now()), fault) || power.state != "standby" {
		t.Fatal("failed wake was reported as success")
	}
}

func TestDisplayPowerTransientFailureRecovers(t *testing.T) {
	failNext := 2
	monitor := "On"
	power := displayPower{run: func(args ...string) (string, error) {
		cmd := strings.Join(args, " ")
		if cmd == "dpms force off" && failNext > 0 {
			failNext--
			return "", errors.New("xset timeout")
		}
		if cmd == "dpms force off" {
			monitor = "Off"
		}
		if cmd == "q" {
			return "DPMS is Enabled\nMonitor is " + monitor, nil
		}
		return "", nil
	}}
	power.initialize()
	if err := power.sleep(); err == nil || power.state == "unsupported" {
		t.Fatalf("first transient sleep error should not permanently disable DPMS: state=%s err=%v", power.state, err)
	}
	if err := power.sleep(); err == nil || power.state == "unsupported" {
		t.Fatalf("second transient sleep error should not permanently disable DPMS: state=%s err=%v", power.state, err)
	}
	if err := power.sleep(); err != nil || power.state != "standby" || power.failures != 0 {
		t.Fatalf("subsequent sleep should recover and reset failures: state=%s failures=%d err=%v", power.state, power.failures, err)
	}
}

func TestHostDisplayPowerOnWakesIdleStandby(t *testing.T) {
	monitor := "Off"
	token := strings.Repeat("c", 64)
	a := Agent{stateDir: t.TempDir(), saved: Saved{TokenHash: digest(token)}, status: Status{State: "waiting_host"}}
	a.power.run = func(args ...string) (string, error) {
		if strings.Join(args, " ") == "dpms force on" {
			monitor = "On"
		}
		return "DPMS is Enabled\nMonitor is " + monitor, nil
	}
	a.power.state = "standby"
	r := httptest.NewRequest(http.MethodPut, "/v2/display/host-power", strings.NewReader(`{"state":"on"}`))
	r.Header.Set("Authorization", "Bearer "+token)
	w := httptest.NewRecorder()
	a.handle(w, r)
	if w.Code != 200 || monitor != "On" || a.power.state != "on" {
		t.Fatalf("host-power on failed to wake idle standby display: code=%d monitor=%s state=%s", w.Code, monitor, a.power.state)
	}
}
