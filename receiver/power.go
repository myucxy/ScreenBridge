package main

import (
	"context"
	"fmt"
	"log"
	"os"
	"os/exec"
	"strings"
	"time"
)

const defaultIdleSeconds = 120

type displayPower struct {
	run      func(...string) (string, error)
	state    string
	idleFrom time.Time
	sleepAt  time.Time
	failures int
}

func supportedIdle(seconds int) bool {
	switch seconds {
	case 0, 60, 120, 300, 600:
		return true
	default:
		return false
	}
}

func xset(args ...string) (string, error) {
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, "xset", args...)
	cmd.Env = append(os.Environ(), "LC_ALL=C")
	out, err := cmd.CombinedOutput()
	if err != nil {
		return "", fmt.Errorf("xset %s: %w: %s", strings.Join(args, " "), err, strings.TrimSpace(string(out)))
	}
	return string(out), nil
}

func (p *displayPower) configure() error {
	for _, args := range [][]string{{"s", "off"}, {"+dpms"}, {"dpms", "0", "0", "0"}} {
		if _, err := p.run(args...); err != nil {
			return err
		}
	}
	status, err := p.run("q")
	if err != nil {
		return err
	}
	if !strings.Contains(status, "DPMS is Enabled") {
		return fmt.Errorf("Xorg did not enable DPMS")
	}
	return nil
}

func (p *displayPower) unavailable(err error) {
	p.state = "unsupported"
	p.sleepAt = time.Time{}
	log.Printf("display standby unavailable: %v", err)
}

func (p *displayPower) initialize() {
	if p.run == nil {
		return
	}
	if err := p.configure(); err != nil {
		p.unavailable(err)
		return
	}
	p.state = "on"
}

func (p *displayPower) wake(now time.Time) error {
	if p.state == "standby" {
		if _, err := p.run("dpms", "force", "on"); err != nil {
			return err
		}
		p.state = "on"
		p.failures = 0
	}
	p.idleFrom = now
	p.sleepAt = time.Time{}
	return nil
}

func (p *displayPower) update(now time.Time, idle bool, seconds int) {
	if p.state == "" || p.state == "unsupported" {
		return
	}
	if !idle || seconds == 0 {
		if err := p.wake(now); err != nil {
			log.Printf("display wake: %v", err)
		}
		return
	}
	if p.state == "standby" {
		// Input can wake an enabled DPMS output even with all idle timers disabled.
		if status, err := p.run("q"); err == nil && strings.Contains(status, "Monitor is On") {
			p.state = "on"
			p.idleFrom = now
		} else {
			return
		}
	}
	if p.idleFrom.IsZero() {
		p.idleFrom = now
	}
	p.sleepAt = p.idleFrom.Add(time.Duration(seconds) * time.Second)
	if now.Before(p.sleepAt) {
		return
	}
	_ = p.sleep()
}

func (p *displayPower) recordTransientFailure(err error) {
	p.failures++
	if p.failures >= 3 {
		p.unavailable(err)
	} else {
		log.Printf("display standby attempt %d failed: %v", p.failures, err)
	}
}

func (p *displayPower) sleep() error {
	if p.state == "standby" {
		status, err := p.run("q")
		if err == nil && strings.Contains(status, "Monitor is Off") {
			p.failures = 0
			return nil
		}
	} else if err := p.configure(); err != nil {
		p.recordTransientFailure(err)
		return err
	}
	if _, err := p.run("dpms", "force", "off"); err != nil {
		p.recordTransientFailure(err)
		return err
	}
	p.failures = 0
	p.state = "standby"
	p.sleepAt = time.Time{}
	return nil
}
