package main

import (
	"encoding/hex"
	"fmt"

	"wyse-receiver/internal/controlcore"
)

const firstFrameReceiptEnv = "SCREENBRIDGE_FIRST_FRAME_ID="

type firstFrameReceipt struct {
	environment string
	marker      string
}

func newFirstFrameReceipt(width, height int) firstFrameReceipt {
	id := hex.EncodeToString(controlcore.RandomBytes(16))
	return firstFrameReceipt{firstFrameReceiptEnv + id, fmt.Sprintf("ScreenBridge first frame %s %dx%d", id, width, height)}
}

func (r firstFrameReceipt) matches(line string) bool { return r.marker != "" && r.marker == line }

func (a *Agent) confirmOutputFrameLocked(session *outputSession) bool {
	if a.outputs[session.Connector] != session || session.cancel == nil || session.State != "rendering_unverified" || session.LastError != "" {
		return false
	}
	if session.timer != nil {
		session.timer.Stop()
		session.timer = nil
	}
	session.State = "streaming"
	return true
}
