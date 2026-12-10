package main

import (
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"time"

	"wyse-receiver/internal/updatesign"
)

const releasePage = "https://github.com/" + updatesign.RepoOwner + "/" + updatesign.RepoName + "/releases/"

var stableReleaseTag = regexp.MustCompile(`^v(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$`)
var installedReceiverVersion = regexp.MustCompile(`^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(~[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?(-[0-9]+)?$`)
var receiverAssetName = regexp.MustCompile(`^ScreenBridge-Receiver-[0-9]+\.[0-9]+\.[0-9]+-(Windows-x64-Preview\.exe|Android-arm64\.apk)$`)
var errReceiverDownloadExists = errors.New("receiver update destination already contains another file")

type receiverRelease struct {
	Tag       string `json:"tag"`
	Asset     string `json:"asset,omitempty"`
	Checksum  string `json:"checksum,omitempty"`
	asset     string
	checksum  string
	sumsBytes []byte
	sigBytes  []byte
}

type receiverDownload struct {
	Tag   string `json:"tag"`
	State string `json:"state"`
	Path  string `json:"path,omitempty"`
}

func checkReceiverRelease(ctx context.Context, client *http.Client, current, platform string) (*receiverRelease, error) {
	if !installedReceiverVersion.MatchString(current) {
		return nil, nil
	}
	// GitHub's stable release endpoint redirects to a tag on the same repository.
	// Inspect that redirect locally without making a request to its target.
	probe := *client
	probe.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, releasePage+"latest", nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("User-Agent", "ScreenBridge-Receiver-Updater/1.0")
	response, err := probe.Do(req)
	if err != nil {
		return nil, err
	}
	response.Body.Close()
	redirect, err := response.Location()
	if err != nil || response.StatusCode < 300 || response.StatusCode >= 400 {
		return nil, updatesign.ErrDownloadFailed
	}
	tag, err := receiverReleaseTag(redirect)
	if err != nil || updatesign.CompareDebianVersions(tag[1:], current) <= 0 {
		return nil, err
	}
	sums, err := updatesign.DownloadLimited(ctx, client, releasePage+"download/"+tag+"/SHA256SUMS.txt", updatesign.MaxSumsBytes)
	if err != nil {
		return nil, err
	}
	sig, err := updatesign.DownloadLimited(ctx, client, releasePage+"download/"+tag+"/SHA256SUMS.txt.sig", updatesign.MaxSigBytes)
	if err != nil {
		return nil, err
	}
	key, err := updatesign.EmbeddedPublicKey()
	if err != nil {
		return nil, err
	}
	return validateReceiverRelease(tag, platform, sums, sig, key)
}

func receiverReleaseTag(target *url.URL) (string, error) {
	tag, ok := strings.CutPrefix(target.String(), releasePage+"tag/")
	if !ok || !stableReleaseTag.MatchString(tag) {
		return "", updatesign.ErrInvalidVersion
	}
	return tag, nil
}

func validateReceiverRelease(tag, platform string, sums, sig []byte, key ed25519.PublicKey) (*receiverRelease, error) {
	if !stableReleaseTag.MatchString(tag) {
		return nil, updatesign.ErrInvalidVersion
	}
	if err := updatesign.VerifyPayload(sums, sig, []ed25519.PublicKey{key}); err != nil {
		return nil, err
	}
	entries, _, err := updatesign.ParseSHA256Sums(sums)
	if err != nil {
		return nil, err
	}
	var candidates []string
	switch platform {
	case "windows":
		candidates = []string{"ScreenBridge-Receiver-" + tag[1:] + "-Windows-x64-Preview.exe"}
	case "android":
		candidates = []string{"ScreenBridge-Receiver-" + tag[1:] + "-Android-arm64.apk"}
	case "linux":
		candidates = []string{
			"screenbridge-receiver_" + tag[1:] + "-1_amd64.deb",
			"wyse-3040-receiver_" + tag[1:] + "-1_amd64.deb",
		}
	default:
		return nil, errors.New("unsupported receiver release platform")
	}
	for _, asset := range candidates {
		if checksum, exists := entries[asset]; exists {
			return &receiverRelease{
				Tag:       tag,
				Asset:     asset,
				Checksum:  checksum,
				asset:     asset,
				checksum:  checksum,
				sumsBytes: append([]byte(nil), sums...),
				sigBytes:  append([]byte(nil), sig...),
			}, nil
		}
	}
	return nil, updatesign.ErrInvalidAsset
}

func (a *Agent) startLinuxSelfUpdate(ctx context.Context, tag string) {
	a.mu.Lock()
	release := a.receiverRelease
	if release == nil || tag != release.Tag || a.updating || a.receiverDownload.State == "downloading" || a.receiverDownload.State == "applying" {
		a.mu.Unlock()
		return
	}
	if !a.updateSupported() || len(release.sumsBytes) == 0 || len(release.sigBytes) == 0 {
		a.receiverDownload = receiverDownload{Tag: tag, State: "failed"}
		a.publishLocked()
		a.mu.Unlock()
		return
	}
	relCopy := *release
	a.receiverDownload = receiverDownload{Tag: tag, State: "downloading"}
	a.publishLocked()
	a.mu.Unlock()

	go func() {
		deadline, cancel := context.WithTimeout(ctx, 4*time.Minute)
		defer cancel()
		client := a.updateHTTPClient
		if client == nil {
			client = receiverReleaseHTTPClient()
			client.Timeout = 4 * time.Minute
		}
		debURL, err := updatesign.ReleaseDownloadURL(relCopy.Tag, relCopy.asset)
		if err != nil {
			a.setReceiverDownloadState(tag, "failed", "")
			return
		}
		debBytes, err := updatesign.DownloadLimited(deadline, client, debURL, updatesign.MaxPackageBytes)
		if err != nil {
			a.setReceiverDownloadState(tag, "failed", "")
			return
		}
		a.mu.Lock()
		defer a.mu.Unlock()
		if a.updating {
			if a.receiverDownload.State == "downloading" {
				a.receiverDownload = receiverDownload{Tag: tag, State: "failed"}
				a.publishLocked()
			}
			return
		}
		if _, err := a.verifyAndStageUpdate(debBytes, relCopy.sumsBytes, relCopy.sigBytes, relCopy.asset, "", "local_ui"); err != nil {
			a.receiverDownload = receiverDownload{Tag: tag, State: "failed"}
			a.publishLocked()
			return
		}
		if a.hasAnyLeaseLocked() || a.externalCast != nil {
			// Another PC is actively connected or casting; keep staged cleanly for next reboot.
			a.receiverDownload = receiverDownload{Tag: tag, State: "staged"}
			a.publishLocked()
			return
		}
		a.receiverDownload = receiverDownload{Tag: tag, State: "applying"}
		_, _, ok := a.startStagedApplyLocked("")
		if !ok {
			a.receiverDownload = receiverDownload{Tag: tag, State: "failed"}
			a.publishLocked()
		}
	}()
}

func (a *Agent) setReceiverDownloadState(tag, state, path string) {
	a.mu.Lock()
	if a.receiverRelease != nil && a.receiverRelease.Tag == tag {
		a.receiverDownload = receiverDownload{Tag: tag, State: state, Path: path}
	} else {
		a.receiverDownload = receiverDownload{}
	}
	a.publishLocked()
	a.mu.Unlock()
}

func (a *Agent) startReceiverDownload(ctx context.Context, tag string) {
	dir := os.Getenv("SCREENBRIDGE_RECEIVER_DOWNLOAD_DIR")
	if !filepath.IsAbs(dir) {
		return
	}
	a.mu.Lock()
	release := a.receiverRelease
	if release == nil || tag != release.Tag || a.receiverDownload.State == "downloading" {
		a.mu.Unlock()
		return
	}
	if a.hasAnyLeaseLocked() {
		a.receiverDownload = receiverDownload{Tag: tag, State: "busy"}
		a.publishLocked()
		a.mu.Unlock()
		return
	}
	a.receiverDownload = receiverDownload{Tag: tag, State: "downloading"}
	a.publishLocked()
	a.mu.Unlock()
	go func() {
		deadline, cancel := context.WithTimeout(ctx, 5*time.Minute)
		defer cancel()
		client := receiverReleaseHTTPClient()
		client.Timeout = 5 * time.Minute
		state := "ready"
		finalPath := filepath.Join(dir, release.asset)
		if err := downloadReceiverRelease(deadline, client, dir, *release); err != nil {
			state = "failed"
			finalPath = ""
			if errors.Is(err, errReceiverDownloadExists) {
				state = "conflict"
			}
		}
		a.setReceiverDownloadState(tag, state, finalPath)
	}()
}

func downloadReceiverRelease(ctx context.Context, client *http.Client, dir string, release receiverRelease) error {
	const maxBytes = 192 * 1024 * 1024
	if !stableReleaseTag.MatchString(release.Tag) || !receiverAssetName.MatchString(release.asset) ||
		!strings.HasPrefix(release.asset, "ScreenBridge-Receiver-"+release.Tag[1:]+"-") {
		return updatesign.ErrInvalidAsset
	}
	if err := os.MkdirAll(dir, 0700); err != nil {
		return err
	}
	final := filepath.Join(dir, release.asset)
	if existing, err := os.Open(final); err == nil {
		defer existing.Close()
		info, err := existing.Stat()
		if err != nil || !info.Mode().IsRegular() || info.Size() > maxBytes {
			return errReceiverDownloadExists
		}
		_, _, err = updatesign.VerifyFileHash(existing, release.checksum)
		if errors.Is(err, updatesign.ErrInvalidChecksum) {
			return errReceiverDownloadExists
		}
		return err
	} else if !errors.Is(err, os.ErrNotExist) {
		return err
	}
	source := releasePage + "download/" + release.Tag + "/" + release.asset
	if err := updatesign.ValidateAllowedURL(source); err != nil {
		return err
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, source, nil)
	if err != nil {
		return err
	}
	req.Header.Set("User-Agent", "ScreenBridge-Receiver-Updater/1.0")
	resp, err := client.Do(req)
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK || resp.ContentLength > maxBytes {
		return updatesign.ErrDownloadFailed
	}
	file, err := os.CreateTemp(dir, ".screenbridge-update-*.part")
	if err != nil {
		return err
	}
	defer os.Remove(file.Name())
	defer file.Close()
	digest := sha256.New()
	n, err := io.Copy(io.MultiWriter(file, digest), io.LimitReader(resp.Body, maxBytes+1))
	if err != nil {
		return err
	}
	if n > maxBytes || hex.EncodeToString(digest.Sum(nil)) != release.checksum {
		return updatesign.ErrInvalidChecksum
	}
	if err := file.Sync(); err != nil {
		return err
	}
	if err := file.Close(); err != nil {
		return err
	}
	return publishReceiverDownload(file.Name(), final)
}

func receiverReleaseHTTPClient() *http.Client {
	// This client only visits fixed GitHub endpoints and approved HTTPS asset
	// hosts. Normal TLS DNS and proxy behavior also works on managed networks.
	return &http.Client{
		Timeout: 10 * time.Second,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) >= updatesign.MaxRedirectHops || req.URL.User != nil {
				return updatesign.ErrDisallowedRedirect
			}
			return updatesign.ValidateAllowedURL(req.URL.String())
		},
	}
}

func (a *Agent) watchReceiverReleases(ctx context.Context, platform string) {
	version := strings.TrimPrefix(agentVersion, "v")
	switch platform {
	case "windows":
		version = strings.Replace(strings.TrimSuffix(version, "-receiver-preview"), "-", "~", 1)
	case "android":
		version = strings.Replace(strings.TrimSuffix(version, "-android"), "-", "~", 1)
	case "linux":
	default:
		return
	}
	if !installedReceiverVersion.MatchString(version) {
		return
	}
	client := receiverReleaseHTTPClient()
	for {
		check, cancel := context.WithTimeout(ctx, 20*time.Second)
		available, err := checkReceiverRelease(check, client, version, platform)
		cancel()
		delay := 12 * time.Hour
		if err == nil && ctx.Err() == nil {
			a.mu.Lock()
			a.receiverRelease = available
			a.publishLocked()
			a.mu.Unlock()
		} else {
			delay = time.Hour
		}
		timer := time.NewTimer(delay)
		select {
		case <-ctx.Done():
			timer.Stop()
			return
		case <-timer.C:
		}
	}
}

// watchLocalCommandFile drains queued local UI command files under <stateDir>/local-cmds/
// (plus legacy local-cmd.json) so rapid clicks never overwrite each other and no LAN listener is exposed.
func (a *Agent) watchLocalCommandFile(ctx context.Context) {
	queueDir := filepath.Join(a.stateDir, "local-cmds")
	legacyPath := filepath.Join(a.stateDir, "local-cmd.json")
	processFile := func(path string) {
		info, err := os.Lstat(path)
		if err != nil || !info.Mode().IsRegular() || info.Size() <= 0 || info.Size() > 4096 {
			if err == nil && info.Mode().IsRegular() && info.Size() > 4096 {
				_ = os.Remove(path)
			}
			return
		}
		claimed := path + ".proc"
		if err := os.Rename(path, claimed); err != nil {
			return
		}
		data, err := os.ReadFile(claimed)
		_ = os.Remove(claimed)
		if err != nil || len(data) > 4096 {
			return
		}
		var cmd struct {
			Action     string `json:"action"`
			Tag        string `json:"tag,omitempty"`
			Command    string `json:"command,omitempty"`
			Index      int    `json:"index,omitempty"`
			Generation uint64 `json:"generation,omitempty"`
		}
		if json.Unmarshal(data, &cmd) != nil {
			return
		}
		switch cmd.Action {
		case "update":
			if cmd.Tag != "" {
				a.startLinuxSelfUpdate(ctx, cmd.Tag)
			}
		case "power_menu":
			if a.powerKey != nil && cmd.Command != "" {
				a.powerKey.HandleLocalAction(cmd.Command, cmd.Index, cmd.Generation)
			}
		}
	}
	ticker := time.NewTicker(120 * time.Millisecond)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			if entries, err := os.ReadDir(queueDir); err == nil {
				for _, entry := range entries {
					if entry.IsDir() || strings.HasPrefix(entry.Name(), ".") {
						continue
					}
					processFile(filepath.Join(queueDir, entry.Name()))
				}
			}
			processFile(legacyPath)
		}
	}
}
