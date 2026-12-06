package main

import (
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/hex"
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
var receiverAssetName = regexp.MustCompile(`^ScreenBridge-Receiver-[0-9]+\.[0-9]+\.[0-9]+-(Windows-x64-Preview\.exe|Android-arm64\.apk)$`)
var errReceiverDownloadExists = errors.New("receiver update destination already contains another file")

type receiverRelease struct {
	Tag      string `json:"tag"`
	asset    string
	checksum string
}

type receiverDownload struct {
	Tag   string `json:"tag"`
	State string `json:"state"`
}

func checkReceiverRelease(ctx context.Context, client *http.Client, current, platform string) (*receiverRelease, error) {
	if !stableReleaseTag.MatchString("v" + current) {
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
	var suffix string
	switch platform {
	case "windows":
		suffix = "-Windows-x64-Preview.exe"
	case "android":
		suffix = "-Android-arm64.apk"
	default:
		return nil, errors.New("unsupported receiver release platform")
	}
	if err := updatesign.VerifyPayload(sums, sig, []ed25519.PublicKey{key}); err != nil {
		return nil, err
	}
	entries, _, err := updatesign.ParseSHA256Sums(sums)
	if err != nil {
		return nil, err
	}
	asset := "ScreenBridge-Receiver-" + tag[1:] + suffix
	checksum, exists := entries[asset]
	if !exists {
		return nil, updatesign.ErrInvalidAsset
	}
	return &receiverRelease{Tag: tag, asset: asset, checksum: checksum}, nil
}

func (a *Agent) startReceiverDownload(ctx context.Context, tag string) {
	dir := os.Getenv("SCREENBRIDGE_RECEIVER_DOWNLOAD_DIR")
	if !filepath.IsAbs(dir) {
		return
	}
	a.mu.Lock()
	release := a.receiverRelease
	if release == nil || tag != release.Tag || a.lease.Owner != "" || a.receiverDownload.State == "downloading" {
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
		if err := downloadReceiverRelease(deadline, client, dir, *release); err != nil {
			state = "failed"
			if errors.Is(err, errReceiverDownloadExists) {
				state = "conflict"
			}
		}
		a.mu.Lock()
		if a.receiverRelease != nil && a.receiverRelease.Tag == tag {
			a.receiverDownload = receiverDownload{Tag: tag, State: state}
		} else {
			a.receiverDownload = receiverDownload{}
		}
		a.publishLocked()
		a.mu.Unlock()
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
	var version string
	switch platform {
	case "windows":
		version = strings.TrimSuffix(agentVersion, "-receiver-preview")
	case "android":
		version = strings.TrimSuffix(agentVersion, "-android")
	default:
		return
	}
	if !stableReleaseTag.MatchString("v" + version) {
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
