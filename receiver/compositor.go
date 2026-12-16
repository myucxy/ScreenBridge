package main

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

var compositorSockSeq atomic.Uint64

const (
	compositorMaxSlots    = 4
	compositorVersionLine = "screenbridge-compositor 1"
	compositorPlayerLine  = "screenbridge-dmabuf-compositor 1"
)

type compositorProcess interface {
	SocketPath() string
	SetSlot(slot int, x, y, w, h int) error
	ClearSlot(slot int) error
	Stop()
	WaitDone() <-chan struct{}
}

type compositorSlotRef struct {
	connector string
	slot      int
	rectX     int
	rectY     int
	rectW     int
	rectH     int
}

type outputCompositor struct {
	parentConnector string
	parentEDID      string
	logicalRotation int
	unrotated       bool
	physW, physH    int
	physX, physY    int
	proc            compositorProcess
	slots           map[string]compositorSlotRef // keyed by output/region connector
	usedSlots       [compositorMaxSlots]bool
}

type execCompositorProcess struct {
	sockPath string
	cmd      *exec.Cmd
	stdin    io.WriteCloser
	cancel   context.CancelFunc
	done     chan struct{}
	mu       sync.Mutex
	closed   bool
}

func (p *execCompositorProcess) SocketPath() string { return p.sockPath }
func (p *execCompositorProcess) WaitDone() <-chan struct{} { return p.done }

func (p *execCompositorProcess) sendLine(line string) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.closed || p.stdin == nil {
		return errors.New("compositor closed")
	}
	_, err := io.WriteString(p.stdin, line)
	return err
}

func (p *execCompositorProcess) SetSlot(slot, x, y, w, h int) error {
	return p.sendLine(fmt.Sprintf("SLOT %d %d %d %d %d\n", slot, x, y, w, h))
}

func (p *execCompositorProcess) ClearSlot(slot int) error {
	return p.sendLine(fmt.Sprintf("CLEAR %d\n", slot))
}

func (p *execCompositorProcess) Stop() {
	p.mu.Lock()
	if !p.closed {
		p.closed = true
		if p.stdin != nil {
			_, _ = io.WriteString(p.stdin, "QUIT\n")
			_ = p.stdin.Close()
			p.stdin = nil
		}
	}
	p.mu.Unlock()
	select {
	case <-p.done:
	case <-time.After(1500 * time.Millisecond):
		if p.cancel != nil {
			p.cancel()
		}
		select {
		case <-p.done:
		case <-time.After(1500 * time.Millisecond):
		}
	}
	_ = os.Remove(p.sockPath)
}

func supportsDmabufCompositorPlayer(player string) bool {
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	out, err := exec.CommandContext(ctx, player, "--screenbridge-compositor-version").Output()
	return err == nil && strings.TrimSpace(string(out)) == compositorPlayerLine
}

func discoverCompositorBinary(player string) string {
	candidates := []string{
		os.Getenv("SCREENBRIDGE_COMPOSITOR_BIN"),
		filepath.Join(filepath.Dir(player), "screenbridge-compositor"),
		"/usr/lib/screenbridge/screenbridge-compositor",
		"/usr/bin/screenbridge-compositor",
	}
	for _, candidate := range candidates {
		if candidate == "" {
			continue
		}
		info, err := os.Stat(candidate)
		if err != nil || info.IsDir() || (runtime.GOOS != "windows" && info.Mode()&0111 == 0) {
			continue
		}
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		out, err := exec.CommandContext(ctx, candidate, "--version").Output()
		cancel()
		if err == nil && strings.TrimSpace(string(out)) == compositorVersionLine {
			return candidate
		}
	}
	return ""
}

func defaultStartCompositorProcess(bin, sockPath string, physX, physY, physW, physH, shaderRotation int, noVsync bool, hwEnv []string, logFn func(string)) (compositorProcess, error) {
	if bin == "" {
		return nil, errors.New("compositor binary unavailable")
	}
	_ = os.MkdirAll(filepath.Dir(sockPath), 0700)
	_ = os.Remove(sockPath)

	ctx, cancel := context.WithCancel(context.Background())
	args := []string{
		"--socket", sockPath,
		"--output-rect", fmt.Sprintf("%d,%d,%d,%d", physX, physY, physW, physH),
		"--rotation", strconv.Itoa(shaderRotation),
	}
	if noVsync {
		args = append(args, "--no-vsync")
	}
	cmd := exec.CommandContext(ctx, bin, args...)
	cmd.Env = append(os.Environ(), "LC_ALL=C.UTF-8")
	cmd.Env = append(cmd.Env, hwEnv...)
	configureChildProcess(cmd)
	cmd.WaitDelay = 2 * time.Second

	stdin, err := cmd.StdinPipe()
	if err != nil {
		cancel()
		return nil, err
	}
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		_ = stdin.Close()
		cancel()
		return nil, err
	}
	stderr, err := cmd.StderrPipe()
	if err != nil {
		_ = stdin.Close()
		_ = stdout.Close()
		cancel()
		return nil, err
	}

	if err := cmd.Start(); err != nil {
		_ = stdin.Close()
		cancel()
		return nil, err
	}

	go func() {
		scanner := bufio.NewScanner(stderr)
		for scanner.Scan() {
			if logFn != nil {
				logFn("[compositor] " + scanner.Text())
			}
		}
	}()

	readyCh := make(chan error, 1)
	go func() {
		scanner := bufio.NewScanner(stdout)
		for scanner.Scan() {
			line := strings.TrimSpace(scanner.Text())
			if strings.HasPrefix(line, "READY ") {
				readyCh <- nil
				return
			}
		}
		readyCh <- errors.New("compositor exited before READY")
	}()

	done := make(chan struct{})
	go func() {
		_ = cmd.Wait()
		close(done)
	}()

	select {
	case err := <-readyCh:
		if err != nil {
			cancel()
			<-done
			_ = os.Remove(sockPath)
			return nil, err
		}
	case <-time.After(3 * time.Second):
		cancel()
		<-done
		_ = os.Remove(sockPath)
		return nil, errors.New("compositor READY timeout")
	}

	return &execCompositorProcess{
		sockPath: sockPath,
		cmd:      cmd,
		stdin:    stdin,
		cancel:   cancel,
		done:     done,
	}, nil
}

func (a *Agent) compositorEligibleLocked(display, parent Display) bool {
	if os.Getenv("SCREENBRIDGE_DISABLE_COMPOSITOR") == "1" {
		return false
	}
	if a.androidPlayback != nil || a.platformPlayer != "" {
		return false
	}
	if !a.effectiveHardwareProfile().HardwareDecode {
		return false
	}
	if a.compositorStarter == nil && (a.compositorBin == "" || a.desktopCompositorPlayer == "" || a.desktopCompositorPlayer != a.outputPlayer()) {
		return false
	}
	target := display
	if display.Parent != "" {
		target = parent
	}
	if a.compositorDisabled != nil && a.compositorDisabled[target.Connector] {
		return false
	}
	// Activate zero-copy single-pass compositor for split regions OR rotated panels (90/180/270 deg).
	return display.Parent != "" || target.Rotation != 0
}

func (a *Agent) compositorSocketPath(connector string) string {
	dir := os.Getenv("XDG_RUNTIME_DIR")
	if dir == "" {
		dir = a.dataDir
	}
	if dir == "" {
		dir = os.TempDir()
	}
	safe := strings.Map(func(r rune) rune {
		if (r >= 'a' && r <= 'z') || (r >= 'A' && r <= 'Z') || (r >= '0' && r <= '9') || r == '-' || r == '_' {
			return r
		}
		return '_'
	}, connector)
	seq := compositorSockSeq.Add(1)
	return filepath.Join(dir, fmt.Sprintf("screenbridge-comp-%s-%d-%d.sock", safe, os.Getpid(), seq))
}

func (a *Agent) setCompositorOverlay(connector string, logicalRotation int) {
	a.compositorOverlayMu.Lock()
	if logicalRotation == 0 {
		delete(a.compositorLogicalOverlay, connector)
	} else {
		if a.compositorLogicalOverlay == nil {
			a.compositorLogicalOverlay = make(map[string]int)
		}
		a.compositorLogicalOverlay[connector] = logicalRotation
	}
	a.compositorOverlayMu.Unlock()
}

// applyCompositorLogicalOverlay preserves the logical orientation/dimensions of
// any output temporarily un-rotated to physical 0-deg for zero-copy DRI3 scanout.
// Uses only the leaf compositorOverlayMu so it is safe whether or not a.mu is held.
func (a *Agent) applyCompositorLogicalOverlay(displays []Display) []Display {
	a.compositorOverlayMu.Lock()
	if len(a.compositorLogicalOverlay) == 0 {
		a.compositorOverlayMu.Unlock()
		return displays
	}
	overrides := make(map[string]int, len(a.compositorLogicalOverlay))
	for conn, rot := range a.compositorLogicalOverlay {
		overrides[conn] = rot
	}
	a.compositorOverlayMu.Unlock()
	out := make([]Display, len(displays))
	copy(out, displays)
	for i := range out {
		rot, ok := overrides[out[i].Connector]
		if !ok || out[i].Parent != "" {
			continue
		}
		if out[i].Rotation == 0 && (rot == 90 || rot == 270) {
			out[i].Current.Width, out[i].Current.Height = out[i].Current.Height, out[i].Current.Width
		}
		out[i].Rotation = rot
	}
	return out
}

// ensureCompositorReleasingMuLocked prepares (or reuses) the zero-copy compositor
// for targetParent while strictly preserving the displayIOMu -> mu lock order.
// Returns the active compositor and slot assignment, or (nil, -1) if unavailable.
func (a *Agent) ensureCompositorReleasingMuLocked(display, parent Display, noVsync bool) (*outputCompositor, int) {
	if !a.compositorEligibleLocked(display, parent) {
		return nil, -1
	}
	target := display
	if display.Parent != "" {
		target = parent
	}
	if a.compositors == nil {
		a.compositors = make(map[string]*outputCompositor)
	}
	if comp := a.compositors[target.Connector]; comp != nil {
		slot, ok := comp.allocateSlot(display.Connector, display, target)
		if !ok {
			return nil, -1
		}
		if err := comp.proc.SetSlot(slot, comp.slots[display.Connector].rectX, comp.slots[display.Connector].rectY, comp.slots[display.Connector].rectW, comp.slots[display.Connector].rectH); err != nil {
			a.teardownCompositorLocked(target.Connector, true)
			return nil, -1
		}
		return comp, slot
	}

	// Starting a brand-new compositor may temporarily un-rotate a sole active display
	// to physical 0-deg for zero-copy DRI3 hardware page flipping. Release a.mu before
	// acquiring displayIOMu to strictly obey the displayIOMu -> mu lock hierarchy.
	canUnrotate := target.Rotation != 0 && a.rotateScreen != nil && len(activeSiblings(a.status.Displays, target.Connector)) == 0
	logicalRot := target.Rotation
	physX, physY := target.X, target.Y
	physW, physH := target.Current.Width, target.Current.Height
	shaderRot := 0
	if canUnrotate {
		shaderRot = logicalRot
		if logicalRot == 90 || logicalRot == 270 {
			physW, physH = physH, physW
		}
	}
	sockPath := a.compositorSocketPath(target.Connector)
	bin := a.compositorBin
	starter := a.compositorStarter
	rotateFn := a.rotateScreen
	hwEnv := a.effectiveHardwareProfile().EnvVars()

	a.mu.Unlock()
	a.displayIOMu.Lock()

	// Re-check under displayIOMu -> mu whether a concurrent caller already spawned
	// a compositor for this parent while we waited on displayIOMu.
	a.mu.Lock()
	if existing := a.compositors[target.Connector]; existing != nil {
		slot, ok := existing.allocateSlot(display.Connector, display, target)
		if !ok {
			a.mu.Unlock()
			a.displayIOMu.Unlock()
			a.mu.Lock()
			return nil, -1
		}
		ref := existing.slots[display.Connector]
		err := existing.proc.SetSlot(slot, ref.rectX, ref.rectY, ref.rectW, ref.rectH)
		if err != nil {
			a.teardownCompositorLocked(target.Connector, true)
			a.mu.Unlock()
			a.displayIOMu.Unlock()
			a.mu.Lock()
			return nil, -1
		}
		a.mu.Unlock()
		a.displayIOMu.Unlock()
		a.mu.Lock()
		return existing, slot
	}
	a.mu.Unlock()

	unrotated := false
	if canUnrotate && rotateFn != nil {
		// Install logical overlay BEFORE calling xrandr --rotate normal so concurrent
		// display probes never observe a transient 0-deg flip.
		a.setCompositorOverlay(target.Connector, logicalRot)
		if err := rotateFn(target, 0); err == nil {
			unrotated = true
		} else {
			a.setCompositorOverlay(target.Connector, 0)
			// Fall back to keeping current Xorg rotation (shaderRot = 0), still eliminating dual VSync.
			physW, physH = target.Current.Width, target.Current.Height
			shaderRot = 0
		}
	}

	var proc compositorProcess
	var startErr error
	if starter != nil {
		proc, startErr = starter(bin, sockPath, physX, physY, physW, physH, shaderRot, noVsync, a.appendPlayerLog)
	} else {
		proc, startErr = defaultStartCompositorProcess(bin, sockPath, physX, physY, physW, physH, shaderRot, noVsync, hwEnv, a.appendPlayerLog)
	}
	if startErr != nil && unrotated && rotateFn != nil {
		_ = rotateFn(target, logicalRot)
		a.setCompositorOverlay(target.Connector, 0)
		unrotated = false
	}

	a.mu.Lock()
	if startErr != nil {
		a.displayIOMu.Unlock()
		a.appendPlayerLog(fmt.Sprintf("[%s] zero-copy compositor unavailable (%v); using classic X11 window", target.Connector, startErr))
		return nil, -1
	}

	if a.compositorPendingRestore != nil {
		delete(a.compositorPendingRestore, target.Connector)
	}

	comp := &outputCompositor{
		parentConnector: target.Connector,
		parentEDID:      target.EDIDHash,
		logicalRotation: logicalRot,
		unrotated:       unrotated,
		physW:           physW,
		physH:           physH,
		physX:           physX,
		physY:           physY,
		proc:            proc,
		slots:           make(map[string]compositorSlotRef),
	}
	a.compositors[target.Connector] = comp
	a.displayIOMu.Unlock()

	slot, ok := comp.allocateSlot(display.Connector, display, target)
	if !ok {
		a.teardownCompositorLocked(target.Connector, false)
		return nil, -1
	}
	ref := comp.slots[display.Connector]
	if err := comp.proc.SetSlot(slot, ref.rectX, ref.rectY, ref.rectW, ref.rectH); err != nil {
		a.teardownCompositorLocked(target.Connector, true)
		return nil, -1
	}
	a.appendPlayerLog(fmt.Sprintf("[%s] zero-copy compositor active (%dx%d physical, shader_rot=%d, unrotated=%v)",
		target.Connector, physW, physH, shaderRot, unrotated))
	return comp, slot
}

func (c *outputCompositor) allocateSlot(outputConnector string, display, parent Display) (int, bool) {
	if existing, ok := c.slots[outputConnector]; ok {
		return existing.slot, true
	}
	slot := -1
	for i := 0; i < compositorMaxSlots; i++ {
		if !c.usedSlots[i] {
			slot = i
			break
		}
	}
	if slot < 0 {
		return -1, false
	}
	rx, ry, rw, rh := 0, 0, parent.Current.Width, parent.Current.Height
	if display.Parent != "" {
		rx = display.X - parent.X
		ry = display.Y - parent.Y
		rw = display.Current.Width
		rh = display.Current.Height
		if rx < 0 {
			rx = 0
		}
		if ry < 0 {
			ry = 0
		}
	}
	c.usedSlots[slot] = true
	c.slots[outputConnector] = compositorSlotRef{
		connector: outputConnector,
		slot:      slot,
		rectX:     rx,
		rectY:     ry,
		rectW:     rw,
		rectH:     rh,
	}
	return slot, true
}

func (a *Agent) releaseCompositorSlotLocked(session *outputSession) {
	if session == nil || session.compositorParent == "" {
		return
	}
	parentConn := session.compositorParent
	session.compositorParent = ""
	session.compositorSlot = -1
	a.releaseCompositorSlotByConnectorLocked(parentConn, session.Connector)
}

func (a *Agent) releaseCompositorSlotByConnectorLocked(parentConn, outputConnector string) {
	comp := a.compositors[parentConn]
	if comp == nil {
		return
	}
	if ref, ok := comp.slots[outputConnector]; ok {
		delete(comp.slots, outputConnector)
		if ref.slot >= 0 && ref.slot < compositorMaxSlots {
			comp.usedSlots[ref.slot] = false
			_ = comp.proc.ClearSlot(ref.slot)
		}
	}
	if len(comp.slots) == 0 {
		a.teardownCompositorLocked(parentConn, false)
	}
}

func (a *Agent) teardownCompositorLocked(parentConnector string, disableFuture bool) <-chan struct{} {
	if disableFuture {
		if a.compositorDisabled == nil {
			a.compositorDisabled = make(map[string]bool)
		}
		a.compositorDisabled[parentConnector] = true
	}
	comp := a.compositors[parentConnector]
	if comp == nil {
		if a.compositorRestoreDone != nil {
			return a.compositorRestoreDone[parentConnector]
		}
		return nil
	}
	delete(a.compositors, parentConnector)
	proc := comp.proc
	unrotated := comp.unrotated
	logicalRot := comp.logicalRotation
	target := Display{Connector: comp.parentConnector, EDIDHash: comp.parentEDID}

	needRestore := unrotated && logicalRot != 0 && a.rotateScreen != nil
	if needRestore {
		if a.compositorPendingRestore == nil {
			a.compositorPendingRestore = make(map[string]int)
		}
		a.compositorPendingRestore[parentConnector] = logicalRot
	}
	done := make(chan struct{})
	if a.compositorRestoreDone == nil {
		a.compositorRestoreDone = make(map[string]chan struct{})
	}
	a.compositorRestoreDone[parentConnector] = done
	go func() {
		defer func() {
			a.mu.Lock()
			if a.compositorRestoreDone[parentConnector] == done {
				delete(a.compositorRestoreDone, parentConnector)
			}
			a.mu.Unlock()
			close(done)
		}()
		if proc != nil {
			proc.Stop()
		}
		if needRestore {
			a.restoreCompositorRotationAsync(target, logicalRot)
		}
	}()
	return done
}

func (a *Agent) restoreCompositorRotationAsync(target Display, logicalRot int) {
	a.displayIOMu.Lock()
	defer a.displayIOMu.Unlock()

	a.mu.Lock()
	if a.compositors[target.Connector] != nil || a.compositorPendingRestore[target.Connector] != logicalRot {
		a.mu.Unlock()
		return
	}
	rotateFn := a.rotateScreen
	a.mu.Unlock()

	if rotateFn != nil {
		if err := rotateFn(target, logicalRot); err != nil {
			a.appendPlayerLog(fmt.Sprintf("[%s] failed to restore logical rotation %d after compositor exit: %v", target.Connector, logicalRot, err))
		}
	}

	a.mu.Lock()
	if a.compositorPendingRestore[target.Connector] == logicalRot {
		delete(a.compositorPendingRestore, target.Connector)
		a.setCompositorOverlay(target.Connector, 0)
	}
	a.mu.Unlock()
}

func (a *Agent) stopAllCompositorsLocked() []<-chan struct{} {
	var pending []<-chan struct{}
	for conn := range a.compositors {
		if ch := a.teardownCompositorLocked(conn, false); ch != nil {
			pending = append(pending, ch)
		}
	}
	for _, ch := range a.compositorRestoreDone {
		if ch != nil {
			pending = append(pending, ch)
		}
	}
	return pending
}

func waitCompositorRestores(chans []<-chan struct{}, timeout time.Duration) {
	if len(chans) == 0 {
		return
	}
	deadline := time.NewTimer(timeout)
	defer deadline.Stop()
	for _, ch := range chans {
		select {
		case <-ch:
		case <-deadline.C:
			return
		}
	}
}
