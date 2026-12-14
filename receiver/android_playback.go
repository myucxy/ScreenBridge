package main

import (
	"bytes"
	"context"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net/netip"
	"os"
	"path/filepath"
	"time"

	"wyse-receiver/internal/controlcore"
)

const androidHeartbeat = 4 * time.Second
const androidBitrateBudget = 20000
const androidPlayerMaxFPS = 60

type androidPlayback struct {
	dir       string
	request   androidPlaybackRequest
	deadline  time.Time
	secondary *androidPlayback
}

type androidPlaybackRequest struct {
	ID      string                 `json:"id"`
	Host    string                 `json:"host"`
	Peer    string                 `json:"peer"`
	Port    int                    `json:"port"`
	PIN     string                 `json:"pin,omitempty"`
	Profile Profile                `json:"profile"`
	Output  string                 `json:"output,omitempty"`
	Region  *androidPlaybackRegion `json:"region,omitempty"`
}

type androidPlaybackRegion struct {
	X            int `json:"x"`
	Y            int `json:"y"`
	Width        int `json:"width"`
	Height       int `json:"height"`
	ParentWidth  int `json:"parent_width"`
	ParentHeight int `json:"parent_height"`
}

type androidPlaybackReport struct {
	ID    string `json:"id"`
	State string `json:"state"`
}

func (p *androidPlayback) path(name string) string { return filepath.Join(p.dir, name+".json") }

func (p *androidPlayback) reset() error {
	if err := os.MkdirAll(p.dir, 0700); err != nil {
		return err
	}
	for _, name := range []string{"request", "report", "ready", "stats", "stats.pending"} {
		if err := os.Remove(p.path(name)); err != nil && !errors.Is(err, os.ErrNotExist) {
			return err
		}
	}
	if p.secondary != nil {
		return p.secondary.reset()
	}
	return nil
}

func (p *androidPlayback) blockers(displays []Display, now time.Time) []string {
	if len(displays) != 1 || !displays[0].Active || !displays[0].Primary {
		return []string{"PREVIEW_SINGLE_DISPLAY_REQUIRED"}
	}
	mode := displays[0].Current
	if !androidVideoSize(mode.Width, mode.Height) {
		return []string{"PREVIEW_ANDROID_MODE_UNSUPPORTED"}
	}
	if mode.Rate < 24 || mode.Rate > androidPlayerMaxFPS+.5 {
		return []string{"PREVIEW_ANDROID_MODE_UNSUPPORTED"}
	}
	ready, err := os.Stat(p.path("ready"))
	if err != nil || now.Sub(ready.ModTime()) > androidHeartbeat {
		return []string{"PREVIEW_ANDROID_PLAYER_UNAVAILABLE"}
	}
	return nil
}

func androidProfile(profile Profile) bool {
	return androidVideoSize(profile.Width, profile.Height) && profile.FPS >= 24 && profile.FPS <= androidPlayerMaxFPS
}

func androidVideoSize(width, height int) bool {
	// Match the transport envelope in both orientations. Actual display modes
	// must also pass the app's MediaCodec query and the output's exact mode check.
	return width >= 640 && height >= 480 && max(width, height) <= 3840 && min(width, height) <= 2160 && width%2 == 0 && height%2 == 0
}

func (a *Agent) startAndroidOutputLocked(owner, peerAddr string, in outputRequest, display Display, pin string) error {
	p := a.androidPlayback
	peer, err := netip.ParseAddr(peerAddr)
	if err != nil || !peer.Unmap().Is4() || len(owner) != 64 {
		return errors.New("Android playback requires an active IPv4 lease and an idle player")
	}
	request := androidPlaybackRequest{ID: hex.EncodeToString(controlcore.RandomBytes(16)), Host: peer.Unmap().String(),
		Peer: owner, Port: in.VideoPort, PIN: pin, Profile: in.Profile}
	if display.Parent != "" {
		request.Output = in.Connector
		for _, parent := range a.status.Displays {
			if parent.Connector == display.Parent {
				request.Region = &androidPlaybackRegion{display.X, display.Y, display.Current.Width, display.Current.Height, parent.Current.Width, parent.Current.Height}
				break
			}
		}
		if request.Region == nil {
			return errors.New("split display parent not found")
		}
		if p.request.ID != "" {
			p = p.secondary
		}
	}
	if p == nil || p.request.ID != "" {
		return errors.New("Android player slots are occupied")
	}
	data, err := json.Marshal(request)
	if err != nil {
		return err
	}
	if err = atomicWrite(p.path("request"), data); err != nil {
		return err
	}
	p.request, p.deadline = request, time.Now().Add(22*time.Second)
	state := "starting"
	var profile *Profile
	if pin != "" {
		state, p.deadline = "video_pairing", time.Now().Add(40*time.Second)
	} else {
		profile = &in.Profile
	}
	done := make(chan struct{})
	close(done)
	if a.outputs == nil {
		a.outputs = make(map[string]*outputSession)
	}
	previous := a.outputs[in.Connector]
	a.outputs[in.Connector] = &outputSession{
		outputStatus: outputStatus{Connector: in.Connector, State: state, Profile: profile},
		owner:        owner, peer: peer.Unmap().String(),
		request: in, display: display, done: done,
		androidPlayer: p,
		startedAt:     time.Now(),
		covered:       previous != nil && previous.owner == owner && previous.covered,
		cancel: func() {
			if p.request.ID == request.ID {
				_ = os.Remove(p.path("request"))
				p.request = androidPlaybackRequest{}
			}
		},
	}
	a.status.Layout, a.status.State = "outputs", "waiting_host"
	if a.androidStarted != nil {
		select {
		case a.androidStarted <- struct{}{}:
		default:
		}
	}
	return nil
}

// Only during startup: look for a receipt without refreshing EDID, network,
// updates or power. Report I/O runs outside the lock and is identity checked
// again before applying a state transition.
func (a *Agent) watchAndroidStartup(ctx context.Context) {
	for {
		select {
		case <-ctx.Done():
			return
		case <-a.androidStarted:
		}
		for {
			select {
			case <-ctx.Done():
				return
			case <-time.After(75 * time.Millisecond):
			}
			if !a.pollAndroidStartup() {
				break
			}
		}
	}
}

func (a *Agent) pollAndroidStartup() bool {
	a.mu.Lock()
	var pending []*outputSession
	for _, s := range a.outputs {
		if s.androidPlayer != nil && s.cancel != nil && (s.State == "starting" || s.State == "video_pairing") {
			pending = append(pending, s)
		}
	}
	a.mu.Unlock()
	for _, s := range pending {
		var report androidPlaybackReport
		if _, ok := s.androidPlayer.readReport(&report); !ok {
			continue
		}
		a.mu.Lock()
		if a.outputs[s.Connector] == s && s.cancel != nil && s.androidPlayer.request.ID == report.ID && (s.State == "starting" || s.State == "video_pairing") {
			before := s.State
			a.refreshAndroidPlaybackLocked(time.Now())
			if s.State != before {
				a.publishLocked()
			}
		}
		a.mu.Unlock()
	}
	return len(pending) > 0
}

func (a *Agent) refreshAndroidPlaybackLocked(now time.Time) {
	p := a.androidPlayback
	if p == nil {
		return
	}
	for _, session := range a.outputs {
		worker := session.androidPlayer
		if session.cancel == nil || worker == nil || worker.request.ID == "" {
			continue
		}
		if len(p.blockers(a.status.Displays, now)) != 0 {
			a.stopOutputLocked(session, "PLAYER_EXIT")
			continue
		}
		var report androidPlaybackReport
		if reported, ok := worker.readReport(&report); ok && report.ID == worker.request.ID {
			switch report.State {
			case "first_frame":
				if session.State == "starting" && !reported.After(worker.deadline) {
					session.State = "streaming"
					session.Codec, session.Decoder = "H.264", "MediaCodec"
					session.ConnectMs = max(int64(1), reported.Sub(session.startedAt).Milliseconds())
					session.covered = false
				}
			case "paired":
				if session.State == "video_pairing" && !reported.After(worker.deadline) {
					a.stopOutputLocked(session, "")
					continue
				}
			case "pair_failed", "pair_required", "pair_transport_failed", "pair_rejected", "pair_storage_failed", "desktop_unavailable", "desktop_launch_failed", "decoder_failed", "stream_rtsp_failed", "stream_video_failed", "stream_no_video", "stream_no_frame", "stream_setup_failed", "stream_terminated", "failed", "stopped":
				code := "PLAYER_EXIT"
				if session.State == "video_pairing" || report.State == "pair_required" {
					code = "VIDEO_PAIR_REQUIRED"
				}
				if session.State == "video_pairing" {
					switch report.State {
					case "pair_transport_failed":
						code = "VIDEO_PAIR_TRANSPORT_FAILED"
					case "pair_rejected":
						code = "VIDEO_PAIR_REJECTED"
					case "pair_storage_failed":
						code = "VIDEO_PAIR_STORAGE_FAILED"
					}
				}
				switch report.State {
				case "desktop_unavailable":
					code = "VIDEO_DESKTOP_UNAVAILABLE"
				case "desktop_launch_failed":
					code = "VIDEO_DESKTOP_LAUNCH_FAILED"
				case "decoder_failed":
					code = "VIDEO_DECODER_FAILED"
				case "stream_rtsp_failed":
					code = "VIDEO_RTSP_FAILED"
				case "stream_video_failed", "stream_setup_failed":
					code = "VIDEO_STREAM_SETUP_FAILED"
				case "stream_no_video":
					code = "VIDEO_NO_TRAFFIC"
				case "stream_no_frame":
					code = "VIDEO_NO_FRAME"
				case "stream_terminated":
					code = "VIDEO_STREAM_TERMINATED"
				}
				a.stopOutputLocked(session, code)
				continue
			}
		}
		if session.State != "streaming" && !now.Before(worker.deadline) {
			code := "FIRST_FRAME_TIMEOUT"
			if session.State == "video_pairing" {
				code = "VIDEO_PAIR_REQUIRED"
			}
			a.stopOutputLocked(session, code)
		}
	}
}

// Poll each slot on the existing refresh tick. Statistics are independent of
// control reports, so a late sample can never hide a failure or confirm video.
type androidStats struct {
	ID    string       `json:"id"`
	Stats *OutputStats `json:"stats"`
}

func (p *androidPlayback) readStats() (results []androidStats) {
	for ; p != nil; p = p.secondary {
		var sample androidStats
		stamp, ok := p.readPlaybackFile("stats", 1024, &sample)
		s := sample.Stats
		if !ok || sample.ID == "" || s == nil || stamp.After(time.Now()) || s.PacerDropped < 0 || s.IDRRequests == nil || *s.IDRRequests < 0 ||
			s.ReceivedFPS < 0 || s.DecodedFPS < 0 || s.RenderedFPS < 0 || max(s.ReceivedFPS, s.DecodedFPS, s.RenderedFPS) > 240 ||
			s.NetworkDropped != nil && *s.NetworkDropped < 0 ||
			s.AvgDecodeMs != nil && (*s.AvgDecodeMs < 0 || *s.AvgDecodeMs > 10000) ||
			s.AvgRenderMs != nil && (*s.AvgRenderMs < 0 || *s.AvgRenderMs > 10000) {
			continue
		}
		s.observed = stamp
		results = append(results, sample)
	}
	return results
}

func (a *Agent) applyAndroidStatsLocked(samples []androidStats) {
	for _, s := range a.outputs {
		if s.androidPlayer == nil || s.cancel == nil || s.State != "streaming" {
			continue
		}
		for _, sample := range samples {
			if sample.ID == s.androidPlayer.request.ID {
				s.Stats = sample.Stats
			}
		}
	}
}

func (p *androidPlayback) readReport(report *androidPlaybackReport) (time.Time, bool) {
	return p.readPlaybackFile("report", 256, report)
}

func (p *androidPlayback) readPlaybackFile(name string, limit int64, target any) (time.Time, bool) {
	file, err := os.Open(p.path(name))
	if err != nil {
		return time.Time{}, false
	}
	defer file.Close()
	info, err := file.Stat()
	if err != nil || !info.Mode().IsRegular() || info.Size() > limit {
		return time.Time{}, false
	}
	data, err := io.ReadAll(io.LimitReader(file, limit+1))
	if err != nil || int64(len(data)) > limit {
		return time.Time{}, false
	}
	decoder := json.NewDecoder(bytes.NewReader(data))
	decoder.DisallowUnknownFields()
	if decoder.Decode(target) != nil || decoder.Decode(new(any)) != io.EOF {
		return time.Time{}, false
	}
	return info.ModTime(), true
}
