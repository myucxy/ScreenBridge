package main

import (
	"errors"
	"net/http"
	"net/http/httptest"
	"os/exec"
	"slices"
	"strings"
	"testing"
	"time"
)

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
