package main

import (
	"context"
	"strings"
	"testing"
)

func TestDebianFirstFrameReceiptIsSessionAndSizeSpecific(t *testing.T) {
	first := newFirstFrameReceipt(960, 1080)
	second := newFirstFrameReceipt(960, 1080)
	if !first.matches(first.marker) || first.matches(second.marker) ||
		first.matches(strings.Replace(first.marker, "960x1080", "960x1088", 1)) ||
		(firstFrameReceipt{}).matches(first.marker) {
		t.Fatal("first-frame receipt was not restricted to the player and visible stream size")
	}
	if id := strings.TrimPrefix(first.environment, firstFrameReceiptEnv); len(id) != 32 || !strings.Contains(first.marker, " "+id+" ") {
		t.Fatal("player environment and expected receipt do not match")
	}
}

func TestDebianFirstFrameOnlyUpdatesTheCurrentOutput(t *testing.T) {
	_, cancel := context.WithCancel(context.Background())
	defer cancel()
	left := &outputSession{outputStatus: outputStatus{Connector: "DP-1~1", State: "rendering_unverified"}, cancel: cancel}
	right := &outputSession{outputStatus: outputStatus{Connector: "DP-1~2", State: "rendering_unverified"}, cancel: cancel}
	stale := *left
	a := &Agent{outputs: map[string]*outputSession{left.Connector: left, right.Connector: right}}
	if a.confirmOutputFrameLocked(&stale) || left.State != "rendering_unverified" {
		t.Fatal("replaced process changed the new session")
	}
	if !a.confirmOutputFrameLocked(left) || a.confirmOutputFrameLocked(left) || right.State != "rendering_unverified" {
		t.Fatal("confirmation was repeated or leaked to the sibling region")
	}
	right.LastError = "DISPLAY_CHANGED"
	if a.confirmOutputFrameLocked(right) {
		t.Fatal("a failed output accepted a first-frame receipt")
	}
	right.LastError = ""
	right.cancel = nil
	if a.confirmOutputFrameLocked(right) {
		t.Fatal("a stopped output accepted a first-frame receipt")
	}
}

func TestFirstFramePresentationTimerArmedAndClearedOnConfirm(t *testing.T) {
	_, cancel := context.WithCancel(context.Background())
	defer cancel()
	s := &outputSession{
		outputStatus:     outputStatus{Connector: "DP-1", State: "starting"},
		cancel:           cancel,
		expectFirstFrame: true,
	}
	a := &Agent{outputs: map[string]*outputSession{"DP-1": s}}
	a.finishOutputPlacementLocked(s)
	if s.State != "rendering_unverified" || s.timer == nil {
		t.Fatalf("expected rendering_unverified with armed presentation timer, got state=%q timer=%v", s.State, s.timer)
	}
	if !a.confirmOutputFrameLocked(s) || s.State != "streaming" || s.timer != nil {
		t.Fatalf("confirmOutputFrameLocked must transition to streaming and stop timer: state=%q timer=%v", s.State, s.timer)
	}
}
