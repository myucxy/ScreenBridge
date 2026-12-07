package main

import (
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"

	"wyse-receiver/internal/updatesign"
)

const (
	stagingDir           = "/var/lib/screenbridge/staging"
	statusDir            = "/var/lib/screenbridge/status"
	workRoot             = "/run/screenbridge-updater"
	lockPath             = "/run/screenbridge-apply.lock"
	primaryPubKeyPath    = "/usr/share/screenbridge/release-signing.pub"
	extraPubKeysDir      = "/etc/screenbridge/trusted-keys.d"
	packagedPlayerPath   = "/usr/lib/screenbridge/moonlight-output"
	preservedPlayerPath  = "/usr/local/lib/screenbridge/moonlight-output"
	sessionPIDFile       = "/run/screenbridge-session.pid"
	expectedPackageName  = "wyse-3040-receiver"
	nextPackageName      = "screenbridge-receiver"
	expectedArchitecture = "amd64"
)

type stagedManifest struct {
	Version  string `json:"version"`
	Asset    string `json:"asset"`
	SHA256   string `json:"sha256"`
	StagedAt string `json:"staged_at"`
	Source   string `json:"source"`
	JobID    string `json:"job_id,omitempty"`
}

type updateResult struct {
	JobID   string `json:"job_id,omitempty"`
	Version string `json:"version,omitempty"`
	Status  string `json:"status"`
	Error   string `json:"error,omitempty"`
	At      string `json:"at"`
}

func main() {
	boot := flag.Bool("boot", false, "apply staged update during boot before Xorg starts")
	now := flag.Bool("now", false, "apply staged update immediately and signal session reload")
	flag.Parse()

	if (*boot && *now) || (!*boot && !*now) || flag.NArg() != 0 {
		fmt.Fprintln(os.Stderr, "usage: apply-update (--boot | --now)")
		os.Exit(2)
	}

	unlock, err := acquireExclusiveLock(lockPath)
	if err != nil {
		log.Fatalf("could not acquire update lock: %v", err)
	}
	defer unlock()

	if err := runApply(*now); err != nil {
		log.Printf("update failed: %v", err)
		// In --boot mode never block system startup even on update error.
		if *now {
			os.Exit(1)
		}
	}
}

func runApply(reloadSession bool) error {
	manifestData, err := readStagingFileSafe(stagingDir, "manifest.json", updatesign.MaxSumsBytes)
	if err != nil {
		if errors.Is(err, os.ErrNotExist) {
			return nil
		}
		writeStatus(updateResult{Status: "failed", Error: "MANIFEST_READ_FAILED"})
		return err
	}
	var manifest stagedManifest
	if err := json.Unmarshal(manifestData, &manifest); err != nil || manifest.Version == "" || manifest.Asset == "" {
		writeStatus(updateResult{Status: "failed", Error: "MANIFEST_INVALID"})
		cleanupStagingFixedFiles(stagingDir)
		return fmt.Errorf("invalid manifest.json")
	}

	failWith := func(code string, err error) error {
		writeStatus(updateResult{JobID: manifest.JobID, Version: manifest.Version, Status: "failed", Error: code})
		cleanupStagingFixedFiles(stagingDir)
		return fmt.Errorf("%s: %w", code, err)
	}

	if err := updatesign.ValidateDebAsset(manifest.Asset); err != nil {
		return failWith("UPDATE_ASSET_INVALID", err)
	}

	// Ensure root-private working directory on /run and verify available tmpfs space.
	_ = os.RemoveAll(workRoot)
	if err := os.MkdirAll(workRoot, 0o700); err != nil {
		return failWith("WORK_DIR_FAILED", err)
	}
	defer os.RemoveAll(workRoot)

	if err := checkDirFreeSpace(workRoot, uint64(updatesign.MaxPackageBytes)+32*1024*1024); err != nil {
		return failWith("TMPFS_SPACE_LOW", err)
	}
	debPath := filepath.Join(workRoot, "update.deb")
	sumsData, err := readStagingFileSafe(stagingDir, "SHA256SUMS.txt", updatesign.MaxSumsBytes)
	if err != nil {
		return failWith("SUMS_READ_FAILED", err)
	}
	sigData, err := readStagingFileSafe(stagingDir, "SHA256SUMS.txt.sig", updatesign.MaxSigBytes)
	if err != nil {
		return failWith("SIG_READ_FAILED", err)
	}
	if _, err := copyStagingDebSafe(stagingDir, "update.deb", debPath, updatesign.MaxPackageBytes); err != nil {
		return failWith("DEB_COPY_FAILED", err)
	}

	// 1. Mandatory Ed25519 signature verification against root-owned public keys.
	keys, err := updatesign.LoadTrustedKeys(primaryPubKeyPath, extraPubKeysDir)
	if err != nil {
		return failWith("TRUSTED_KEY_MISSING", err)
	}
	if err := updatesign.VerifyPayload(sumsData, sigData, keys); err != nil {
		return failWith("UPDATE_SIGNATURE_INVALID", err)
	}
	entries, _, err := updatesign.ParseSHA256Sums(sumsData)
	if err != nil {
		return failWith("SUMS_PARSE_FAILED", err)
	}
	expectedHash, ok := updatesign.LookupChecksum(entries, manifest.Asset)
	if !ok {
		return failWith("UPDATE_ASSET_NOT_SIGNED", errors.New("asset missing in signed SHA256SUMS"))
	}
	debFile, err := os.Open(debPath)
	if err != nil {
		return failWith("DEB_OPEN_FAILED", err)
	}
	actualHash, _, hashErr := updatesign.VerifyFileHash(debFile, expectedHash)
	_ = debFile.Close()
	if hashErr != nil || !strings.EqualFold(actualHash, manifest.SHA256) {
		return failWith("UPDATE_CHECKSUM_MISMATCH", fmt.Errorf("hash mismatch"))
	}

	// 2. Audit .deb metadata (Package, Architecture, Version, no downgrade).
	pkgName, pkgArch, pkgVer, err := inspectDebControl(debPath)
	if err != nil {
		return failWith("DEB_CONTROL_INVALID", err)
	}
	if (pkgName != expectedPackageName && pkgName != nextPackageName) || pkgArch != expectedArchitecture {
		return failWith("DEB_PACKAGE_MISMATCH", fmt.Errorf("got %s/%s", pkgName, pkgArch))
	}
	installedPkg := nextPackageName
	installedVer := queryInstalledVersion(nextPackageName)
	if installedVer == "" {
		installedPkg = expectedPackageName
		installedVer = queryInstalledVersion(expectedPackageName)
	}
	if installedVer != "" {
		cmp := exec.Command("dpkg", "--compare-versions", pkgVer, "lt", installedVer)
		if cmp.Run() == nil {
			return failWith("UPDATE_DOWNGRADE_BLOCKED", fmt.Errorf("%s < %s", pkgVer, installedVer))
		}
	}

	// 3. Audit archive contents: forbid SUID/SGID/device nodes/traversal paths & detect bundled player.
	newHasPlayer, err := auditDebContents(debPath)
	if err != nil {
		return failWith("DEB_CONTENT_AUDIT_FAILED", err)
	}

	// 4. Offline dependency dry-run via native APT solver so dpkg never leaves half-configured state.
	dryRun := exec.Command("apt-get", "install", "-s", "--no-download", "-o", "Dir::Etc::sourcelist=/dev/null", "-o", "Dir::Etc::sourceparts=-", debPath)
	dryRun.Env = append(os.Environ(), "DEBIAN_FRONTEND=noninteractive", "LC_ALL=C")
	if out, err := dryRun.CombinedOutput(); err != nil {
		return failWith("OFFLINE_DEPENDS_UNSATISFIED", fmt.Errorf("%v: %s", err, strings.TrimSpace(string(out))))
	}

	// 5. Preserve existing bundled moonlight-output if incoming public .deb omits it.
	if !newHasPlayer {
		if info, err := os.Stat(packagedPlayerPath); err == nil && info.Mode().IsRegular() {
			if err := preserveBinaryAtomic(packagedPlayerPath, preservedPlayerPath); err != nil {
				return failWith("PLAYER_PRESERVE_FAILED", err)
			}
		}
	}

	// 6. Install package with dpkg --force-confold (or offline apt-get when transitioning package names).
	var install *exec.Cmd
	if installedVer != "" && installedPkg != pkgName {
		install = exec.Command("apt-get", "install", "-y", "--no-download",
			"-o", "Dpkg::Options::=--force-confold",
			"-o", "Dir::Etc::sourcelist=/dev/null",
			"-o", "Dir::Etc::sourceparts=-",
			debPath)
	} else {
		install = exec.Command("dpkg", "-i", "--force-confold", debPath)
	}
	install.Env = append(os.Environ(), "DEBIAN_FRONTEND=noninteractive", "LC_ALL=C")
	if out, err := install.CombinedOutput(); err != nil {
		return failWith("DPKG_INSTALL_FAILED", fmt.Errorf("%v: %s", err, strings.TrimSpace(string(out))))
	}

	// Clean obsolete fallback if the newly installed package ships its own moonlight-output.
	if newHasPlayer {
		_ = os.Remove(preservedPlayerPath)
	}

	cleanupStagingFixedFiles(stagingDir)
	writeStatus(updateResult{JobID: manifest.JobID, Version: pkgVer, Status: "ok"})

	if reloadSession {
		signalSessionReload()
	}
	return nil
}

func inspectDebControl(debPath string) (pkg, arch, ver string, err error) {
	cmd := exec.Command("dpkg-deb", "-f", debPath, "Package", "Architecture", "Version")
	cmd.Env = append(os.Environ(), "LC_ALL=C")
	out, err := cmd.Output()
	if err != nil {
		return "", "", "", err
	}
	for _, line := range strings.Split(string(out), "\n") {
		k, v, ok := strings.Cut(line, ":")
		if !ok {
			continue
		}
		switch strings.TrimSpace(k) {
		case "Package":
			pkg = strings.TrimSpace(v)
		case "Architecture":
			arch = strings.TrimSpace(v)
		case "Version":
			ver = strings.TrimSpace(v)
		}
	}
	if pkg == "" || arch == "" || ver == "" {
		return "", "", "", errors.New("missing required control fields")
	}
	return pkg, arch, ver, nil
}

func queryInstalledVersion(pkg string) string {
	cmd := exec.Command("dpkg-query", "-W", "-f=${Version}", pkg)
	out, err := cmd.Output()
	if err != nil {
		return ""
	}
	return strings.TrimSpace(string(out))
}

func auditDebContents(debPath string) (hasPlayer bool, err error) {
	cmd := exec.Command("dpkg-deb", "-c", debPath)
	cmd.Env = append(os.Environ(), "LC_ALL=C")
	out, err := cmd.Output()
	if err != nil {
		return false, err
	}
	for _, raw := range strings.Split(string(out), "\n") {
		line := strings.TrimSpace(raw)
		if line == "" {
			continue
		}
		fields := strings.Fields(line)
		if len(fields) < 6 {
			continue
		}
		mode := fields[0]
		if len(mode) >= 10 {
			// Reject device nodes, FIFOs, and SUID/SGID bits.
			if mode[0] == 'b' || mode[0] == 'c' || mode[0] == 'p' {
				return false, fmt.Errorf("disallowed entry type: %s", line)
			}
			if strings.ContainsAny(mode[1:10], "sS") {
				return false, fmt.Errorf("disallowed suid/sgid entry: %s", line)
			}
		}
		name := fields[5]
		if strings.Contains(name, "..") || strings.HasPrefix(name, "/") {
			return false, fmt.Errorf("unsafe archive path: %s", name)
		}
		clean := strings.TrimPrefix(name, "./")
		if clean == "usr/lib/screenbridge/moonlight-output" {
			hasPlayer = true
		}
	}
	return hasPlayer, nil
}

func preserveBinaryAtomic(src, dst string) error {
	if err := os.MkdirAll(filepath.Dir(dst), 0o755); err != nil {
		return err
	}
	in, err := os.Open(src)
	if err != nil {
		return err
	}
	defer in.Close()
	tmp, err := os.CreateTemp(filepath.Dir(dst), ".moonlight-output-*")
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
	if _, err := io.Copy(tmp, in); err != nil {
		_ = tmp.Close()
		return err
	}
	if err := tmp.Chmod(0o755); err != nil {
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
	if err := os.Rename(tmpName, dst); err != nil {
		return err
	}
	ok = true
	return nil
}

func writeStatus(res updateResult) {
	res.At = time.Now().UTC().Format(time.RFC3339)
	_ = os.MkdirAll(statusDir, 0o755)
	b, err := json.MarshalIndent(res, "", "  ")
	if err != nil {
		return
	}
	tmp, err := os.CreateTemp(statusDir, ".last-update-*")
	if err != nil {
		return
	}
	tmpName := tmp.Name()
	if _, err := tmp.Write(b); err != nil {
		_ = tmp.Close()
		_ = os.Remove(tmpName)
		return
	}
	_ = tmp.Chmod(0o644)
	_ = tmp.Sync()
	_ = tmp.Close()
	_ = os.Rename(tmpName, filepath.Join(statusDir, "last-update.json"))
}

func signalSessionReload() {
	for _, pid := range findReceiverSessionPIDs() {
		_ = sendReloadSignal(pid)
	}
}
