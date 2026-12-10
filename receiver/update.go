package main

import (
	"bytes"
	"context"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"log"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"wyse-receiver/internal/controlcore"
	"wyse-receiver/internal/updatesign"
)

const (
	defaultUpdateStagingDir = "/var/lib/screenbridge/staging"
	defaultUpdateStatusDir  = "/var/lib/screenbridge/status"
	defaultTrustedKeyPath   = "/usr/share/screenbridge/release-signing.pub"
	defaultTrustedKeysDir   = "/etc/screenbridge/trusted-keys.d"
	preservedOutputPlayer   = "/usr/local/lib/screenbridge/moonlight-output"
	resumeReserveTTL        = 60 * time.Second
)

// Injected at build time via -ldflags "-X main.agentVersion=...".
var agentVersion = "0.4.2~rc.1-1"

type StagedUpdateInfo struct {
	Version  string `json:"version"`
	Asset    string `json:"asset"`
	SHA256   string `json:"sha256"`
	StagedAt string `json:"staged_at"`
	Source   string `json:"source"`
	JobID    string `json:"job_id,omitempty"`
}

type LastUpdateResult struct {
	JobID   string `json:"job_id,omitempty"`
	Version string `json:"version,omitempty"`
	Status  string `json:"status"`
	Error   string `json:"error,omitempty"`
	At      string `json:"at"`
}

type updateResumeReservation struct {
	Owner   string    `json:"owner"`
	Expires time.Time `json:"expires"`
}

func (a *Agent) updateStagingDir() string {
	if a.updateStagingOverride != "" {
		return a.updateStagingOverride
	}
	if dir := os.Getenv("SCREENBRIDGE_UPDATE_STAGING_DIR"); dir != "" {
		return dir
	}
	return defaultUpdateStagingDir
}

func (a *Agent) updateStatusDir() string {
	if a.updateStatusOverride != "" {
		return a.updateStatusOverride
	}
	if dir := os.Getenv("SCREENBRIDGE_UPDATE_STATUS_DIR"); dir != "" {
		return dir
	}
	return defaultUpdateStatusDir
}

func (a *Agent) updateSupported() bool {
	if a.controlOnly {
		return false
	}
	if a.updateApplyRunner != nil {
		return true
	}
	if _, err := os.Stat("/usr/lib/screenbridge/apply-update"); err != nil {
		return false
	}
	info, err := os.Stat(a.updateStagingDir())
	return err == nil && info.IsDir()
}

func (a *Agent) hasBundledPlayer() bool {
	if a.controlOnly {
		return false
	}
	for _, p := range []string{"/usr/lib/screenbridge/moonlight-output", preservedOutputPlayer} {
		if info, err := os.Stat(p); err == nil && info.Mode().IsRegular() && info.Mode().Perm()&0100 != 0 {
			return true
		}
	}
	return false
}

func (a *Agent) readStagedUpdate() *StagedUpdateInfo {
	manifestPath := filepath.Join(a.updateStagingDir(), "manifest.json")
	debPath := filepath.Join(a.updateStagingDir(), "update.deb")
	if _, err := os.Stat(debPath); err != nil {
		return nil
	}
	data, err := os.ReadFile(manifestPath)
	if err != nil {
		return nil
	}
	var m StagedUpdateInfo
	if json.Unmarshal(data, &m) != nil || m.Version == "" || m.SHA256 == "" {
		return nil
	}
	return &m
}

func (a *Agent) readLastUpdate() *LastUpdateResult {
	path := filepath.Join(a.updateStatusDir(), "last-update.json")
	data, err := os.ReadFile(path)
	if err != nil {
		return nil
	}
	var r LastUpdateResult
	if json.Unmarshal(data, &r) != nil || r.Status == "" {
		return nil
	}
	return &r
}

func (a *Agent) loadResumeReservationLocked() {
	path := filepath.Join(a.stateDir, "update-resume.json")
	data, err := os.ReadFile(path)
	if err != nil {
		return
	}
	var res updateResumeReservation
	if json.Unmarshal(data, &res) == nil && res.Owner != "" && time.Now().Before(res.Expires) {
		a.resumeReserve = res
	} else {
		_ = os.Remove(path)
	}
}

func (a *Agent) saveResumeReservationLocked(owner string) {
	res := updateResumeReservation{Owner: owner, Expires: time.Now().Add(resumeReserveTTL)}
	a.resumeReserve = res
	b, err := json.Marshal(res)
	if err == nil {
		_ = atomicWrite(filepath.Join(a.stateDir, "update-resume.json"), b)
	}
}

func (a *Agent) clearResumeReservationLocked() {
	a.resumeReserve = updateResumeReservation{}
	_ = os.Remove(filepath.Join(a.stateDir, "update-resume.json"))
}

func (a *Agent) activeResumeOwnerLocked(now time.Time) string {
	if a.resumeReserve.Owner != "" && now.Before(a.resumeReserve.Expires) {
		return a.resumeReserve.Owner
	}
	if a.resumeReserve.Owner != "" {
		a.clearResumeReservationLocked()
	}
	return ""
}

func (a *Agent) trustedUpdateKeys() ([]byte, []string, error) {
	// Helper unused directly; use updatesign.LoadTrustedKeys.
	return nil, nil, nil
}

func (a *Agent) verifyAndStageUpdate(debBytes, sumsBytes, sigBytes []byte, assetName, declaredVersion, source string) (*StagedUpdateInfo, error) {
	if len(debBytes) == 0 || int64(len(debBytes)) > updatesign.MaxPackageBytes {
		return nil, updatesign.ErrPackageTooLarge
	}
	if err := updatesign.ValidateDebAsset(assetName); err != nil {
		return nil, err
	}
	pubPath := defaultTrustedKeyPath
	if a.updatePubKeyOverride != "" {
		pubPath = a.updatePubKeyOverride
	}
	keys, err := updatesign.LoadTrustedKeys(pubPath, defaultTrustedKeysDir)
	if err != nil {
		return nil, err
	}
	if err := updatesign.VerifyPayload(sumsBytes, sigBytes, keys); err != nil {
		return nil, updatesign.ErrInvalidSignature
	}
	entries, _, err := updatesign.ParseSHA256Sums(sumsBytes)
	if err != nil {
		return nil, err
	}
	expectedHash, ok := updatesign.LookupChecksum(entries, assetName)
	if !ok {
		return nil, updatesign.ErrInvalidAsset
	}
	actualHash, _, err := updatesign.VerifyFileHash(bytes.NewReader(debBytes), expectedHash)
	if err != nil {
		return nil, updatesign.ErrInvalidChecksum
	}
	// Always derive version strictly from the validated asset filename (never trust untrusted header/body text).
	trimmed := strings.TrimPrefix(assetName, "screenbridge-receiver_")
	trimmed = strings.TrimPrefix(trimmed, "wyse-3040-receiver_")
	trimmed = strings.TrimSuffix(trimmed, "_amd64.deb")
	version := strings.ReplaceAll(trimmed, ".dev", "~dev")
	_ = declaredVersion
	if updatesign.CompareDebianVersions(version, agentVersion) < 0 {
		return nil, errors.New("UPDATE_DOWNGRADE_BLOCKED")
	}
	stagingDir := a.updateStagingDir()
	if err := os.MkdirAll(stagingDir, 0o755); err != nil {
		return nil, err
	}
	if err := atomicWriteMode(filepath.Join(stagingDir, "update.deb"), debBytes, 0o644); err != nil {
		return nil, err
	}
	if err := atomicWriteMode(filepath.Join(stagingDir, "SHA256SUMS.txt"), sumsBytes, 0o644); err != nil {
		return nil, err
	}
	if err := atomicWriteMode(filepath.Join(stagingDir, "SHA256SUMS.txt.sig"), sigBytes, 0o644); err != nil {
		return nil, err
	}
	manifest := &StagedUpdateInfo{
		Version:  version,
		Asset:    assetName,
		SHA256:   actualHash,
		StagedAt: time.Now().UTC().Format(time.RFC3339),
		Source:   source,
	}
	manifestBytes, err := json.MarshalIndent(manifest, "", "  ")
	if err != nil {
		return nil, err
	}
	if err := atomicWriteMode(filepath.Join(stagingDir, "manifest.json"), manifestBytes, 0o644); err != nil {
		return nil, err
	}
	return manifest, nil
}

func atomicWriteMode(path string, content []byte, mode os.FileMode) error {
	dir := filepath.Dir(path)
	tmp, err := os.CreateTemp(dir, ".stage-*")
	if err != nil {
		return err
	}
	tmpName := tmp.Name()
	ok := false
	defer func() {
		if !ok {
			_ = os.Remove(tmpName)
		}
	}()
	if _, err := tmp.Write(content); err != nil {
		_ = tmp.Close()
		return err
	}
	if err := tmp.Chmod(mode); err != nil {
		_ = tmp.Close()
		return err
	}
	if err := tmp.Sync(); err != nil {
		_ = tmp.Close()
		return err
	}
	if err := tmp.Close(); err != nil {
		return err
	}
	if err := os.Rename(tmpName, path); err != nil {
		return err
	}
	ok = true
	return nil
}

func (a *Agent) clearStagedUpdate() error {
	dir := a.updateStagingDir()
	for _, name := range []string{"manifest.json", "update.deb", "SHA256SUMS.txt", "SHA256SUMS.txt.sig"} {
		p := filepath.Join(dir, name)
		if err := os.Remove(p); err != nil && !errors.Is(err, os.ErrNotExist) {
			return err
		}
	}
	return nil
}

func (a *Agent) handleUpdateFetch(w http.ResponseWriter, r *http.Request) {
	rc := http.NewResponseController(w)
	_ = rc.SetWriteDeadline(time.Now().Add(45 * time.Second))
	var in struct {
		Tag     string `json:"tag"`
		Asset   string `json:"asset"`
		Version string `json:"version,omitempty"`
	}
	if !readJSON(w, r, &in) {
		return
	}
	if err := updatesign.ValidateTag(in.Tag); err != nil {
		fail(w, 422, "UPDATE_VERSION_INVALID")
		return
	}
	if err := updatesign.ValidateDebAsset(in.Asset); err != nil {
		fail(w, 422, "UPDATE_ASSET_INVALID")
		return
	}
	a.mu.Lock()
	if a.updating {
		a.mu.Unlock()
		fail(w, 503, "UPDATE_IN_PROGRESS")
		return
	}
	if !a.updateSupported() {
		a.mu.Unlock()
		fail(w, 501, "UPDATE_UNSUPPORTED")
		return
	}
	a.mu.Unlock()

	sumsURL, err := updatesign.ReleaseDownloadURL(in.Tag, "SHA256SUMS.txt")
	if err != nil {
		fail(w, 422, err.Error())
		return
	}
	sigURL, err := updatesign.ReleaseDownloadURL(in.Tag, "SHA256SUMS.txt.sig")
	if err != nil {
		fail(w, 422, err.Error())
		return
	}
	debURL, err := updatesign.ReleaseDownloadURL(in.Tag, in.Asset)
	if err != nil {
		fail(w, 422, err.Error())
		return
	}

	client := a.updateHTTPClient
	if client == nil {
		client = updatesign.NewSafeReleaseHTTPClient(updatesign.DefaultDialTimeout, updatesign.DefaultFetchTTL)
	}
	ctx, cancel := context.WithTimeout(r.Context(), 30*time.Second)
	defer cancel()

	sumsBytes, err := updatesign.DownloadLimited(ctx, client, sumsURL, updatesign.MaxSumsBytes)
	if err != nil {
		fail(w, 503, "UPDATE_DOWNLOAD_UNAVAILABLE")
		return
	}
	sigBytes, err := updatesign.DownloadLimited(ctx, client, sigURL, updatesign.MaxSigBytes)
	if err != nil {
		fail(w, 503, "UPDATE_DOWNLOAD_UNAVAILABLE")
		return
	}
	debBytes, err := updatesign.DownloadLimited(ctx, client, debURL, updatesign.MaxPackageBytes)
	if err != nil {
		if errors.Is(err, updatesign.ErrPackageTooLarge) {
			fail(w, 413, "UPDATE_PACKAGE_TOO_LARGE")
			return
		}
		fail(w, 503, "UPDATE_DOWNLOAD_UNAVAILABLE")
		return
	}

	a.mu.Lock()
	defer a.mu.Unlock()
	if a.updating {
		fail(w, 503, "UPDATE_IN_PROGRESS")
		return
	}
	staged, err := a.verifyAndStageUpdate(debBytes, sumsBytes, sigBytes, in.Asset, in.Version, "receiver_fetch")
	if err != nil {
		fail(w, 422, err.Error())
		return
	}
	a.publishLocked()
	reply(w, 200, map[string]any{"ok": true, "staged_update": staged})
}

func (a *Agent) handleUpdateStage(w http.ResponseWriter, r *http.Request) {
	rc := http.NewResponseController(w)
	_ = rc.SetReadDeadline(time.Now().Add(90 * time.Second))
	_ = rc.SetWriteDeadline(time.Now().Add(120 * time.Second))

	a.mu.Lock()
	if a.updating {
		a.mu.Unlock()
		fail(w, 503, "UPDATE_IN_PROGRESS")
		return
	}
	if !a.updateSupported() {
		a.mu.Unlock()
		fail(w, 501, "UPDATE_UNSUPPORTED")
		return
	}
	a.mu.Unlock()

	asset := strings.TrimSpace(r.Header.Get("X-ScreenBridge-Update-Asset"))
	declaredVer := strings.TrimSpace(r.Header.Get("X-ScreenBridge-Update-Version"))
	sumsB64 := strings.TrimSpace(r.Header.Get("X-ScreenBridge-Update-Sums"))
	sigB64 := strings.TrimSpace(r.Header.Get("X-ScreenBridge-Update-Sig"))

	if err := updatesign.ValidateDebAsset(asset); err != nil {
		fail(w, 422, "UPDATE_ASSET_INVALID")
		return
	}
	sumsBytes, err := base64.StdEncoding.DecodeString(sumsB64)
	if err != nil || len(sumsBytes) == 0 || len(sumsBytes) > updatesign.MaxSumsBytes {
		fail(w, 422, "UPDATE_SIGNATURE_INVALID")
		return
	}
	sigBytes, err := base64.StdEncoding.DecodeString(sigB64)
	if err != nil || len(sigBytes) == 0 || len(sigBytes) > updatesign.MaxSigBytes {
		fail(w, 422, "UPDATE_SIGNATURE_INVALID")
		return
	}
	if r.ContentLength > updatesign.MaxPackageBytes {
		fail(w, 413, "UPDATE_PACKAGE_TOO_LARGE")
		return
	}
	debBytes, err := io.ReadAll(io.LimitReader(r.Body, updatesign.MaxPackageBytes+1))
	if err != nil {
		fail(w, 400, "INVALID_REQUEST")
		return
	}
	_ = rc.SetWriteDeadline(time.Now().Add(30 * time.Second))
	if int64(len(debBytes)) > updatesign.MaxPackageBytes {
		fail(w, 413, "UPDATE_PACKAGE_TOO_LARGE")
		return
	}

	a.mu.Lock()
	defer a.mu.Unlock()
	if a.updating {
		fail(w, 503, "UPDATE_IN_PROGRESS")
		return
	}
	staged, err := a.verifyAndStageUpdate(debBytes, sumsBytes, sigBytes, asset, declaredVer, "client_upload")
	if err != nil {
		fail(w, 422, err.Error())
		return
	}
	a.publishLocked()
	reply(w, 200, map[string]any{"ok": true, "staged_update": staged})
}

func (a *Agent) handleUpdateCancel(w http.ResponseWriter, r *http.Request) {
	a.mu.Lock()
	defer a.mu.Unlock()
	if a.updating {
		fail(w, 503, "UPDATE_IN_PROGRESS")
		return
	}
	if err := a.clearStagedUpdate(); err != nil {
		fail(w, 500, "UPDATE_CLEAR_FAILED")
		return
	}
	a.publishLocked()
	reply(w, 200, map[string]bool{"ok": true})
}

func (a *Agent) handleUpdateApply(w http.ResponseWriter, r *http.Request) {
	a.mu.Lock()
	defer a.mu.Unlock()
	owner, _ := a.authenticateLocked(r)
	if owner == "" {
		fail(w, 401, "AUTH_EXPIRED")
		return
	}
	now := time.Now()
	a.expireLeaseLocked(now)
	if a.updating {
		fail(w, 503, "UPDATE_IN_PROGRESS")
		return
	}
	if !a.updateSupported() {
		fail(w, 501, "UPDATE_UNSUPPORTED")
		return
	}
	// Block immediate upgrade if another paired host actively holds a lease.
	if a.hasOtherLeaseLocked(owner) {
		fail(w, 409, "RECEIVER_IN_USE")
		return
	}
	jobID, stagedVersion, ok := a.startStagedApplyLocked(owner)
	if !ok {
		fail(w, 409, "NO_STAGED_UPDATE")
		return
	}
	reply(w, 202, map[string]any{"ok": true, "job_id": jobID, "version": stagedVersion})
}

func (a *Agent) startStagedApplyLocked(owner string) (string, string, bool) {
	staged := a.readStagedUpdate()
	if staged == nil {
		return "", "", false
	}

	jobID := hex.EncodeToString(controlcore.RandomBytes(12))
	staged.JobID = jobID
	manifestBytes, err := json.MarshalIndent(staged, "", "  ")
	if err != nil {
		return "", "", false
	}
	if err := atomicWriteMode(filepath.Join(a.updateStagingDir(), "manifest.json"), manifestBytes, 0o644); err != nil {
		log.Printf("persist update job manifest failed: %v", err)
		return "", "", false
	}

	// Lock out any competing lease/stream attempts while upgrade runs,
	// stop active streams cleanly, and reserve 60s priority reconnect window for initiating host.
	a.updating = true
	a.clearOutputsLocked()
	a.stopLocked("waiting_host")
	if owner != "" {
		a.saveResumeReservationLocked(owner)
	}
	a.publishLocked()

	runner := a.updateApplyRunner
	if runner == nil {
		runner = func() error {
			cmd := exec.Command("sudo", "-n", "/usr/bin/systemctl", "start", "--no-block", "screenbridge-apply-now.service")
			return cmd.Run()
		}
	}

	go func() {
		clearFailure := func() {
			a.mu.Lock()
			a.updating = false
			a.clearResumeReservationLocked()
			if a.receiverDownload.State == "applying" {
				a.receiverDownload.State = "failed"
			}
			a.publishLocked()
			a.mu.Unlock()
		}
		// Brief yield so any 202 HTTP response flushes before systemd triggers the upgrade/reload.
		time.Sleep(150 * time.Millisecond)
		if err := runner(); err != nil {
			log.Printf("trigger receiver update failed: %v", err)
			clearFailure()
			return
		}
		// Watchdog: if apply-update finishes without reloading this agent, clear a.updating cleanly.
		deadline := time.Now().Add(125 * time.Second)
		for time.Now().Before(deadline) {
			time.Sleep(500 * time.Millisecond)
			last := a.readLastUpdate()
			if last != nil && last.JobID == jobID && last.Status != "" {
				if last.Status != "ok" {
					clearFailure()
					return
				}
				// Apply succeeded; give systemd reload up to 5s to stop this old process before clearing applying state.
				time.Sleep(5 * time.Second)
				a.mu.Lock()
				a.updating = false
				a.clearResumeReservationLocked()
				if a.receiverDownload.State == "applying" {
					a.receiverDownload.State = "staged"
				}
				a.publishLocked()
				a.mu.Unlock()
				return
			}
		}
		clearFailure()
	}()
	return jobID, staged.Version, true
}
