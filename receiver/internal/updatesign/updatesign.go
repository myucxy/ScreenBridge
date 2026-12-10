package updatesign

import (
	"bufio"
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	_ "embed"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/netip"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"time"
)

//go:embed release-signing.pub
var embeddedPublicKeyText string

const (
	RepoOwner          = "myucxy"
	RepoName           = "ScreenBridge"
	MaxPackageBytes    = 32 * 1024 * 1024
	MaxSumsBytes       = 64 * 1024
	MaxSigBytes        = 4096
	MaxRedirectHops    = 3
	DefaultFetchTTL    = 25 * time.Second
	DefaultDialTimeout = 5 * time.Second
)

var (
	ErrInvalidSignature   = errors.New("UPDATE_SIGNATURE_INVALID")
	ErrInvalidChecksum    = errors.New("UPDATE_CHECKSUM_MISMATCH")
	ErrInvalidVersion     = errors.New("UPDATE_VERSION_INVALID")
	ErrInvalidAsset       = errors.New("UPDATE_ASSET_INVALID")
	ErrDownloadFailed     = errors.New("UPDATE_DOWNLOAD_UNAVAILABLE")
	ErrPackageTooLarge    = errors.New("UPDATE_PACKAGE_TOO_LARGE")
	ErrDisallowedRedirect = errors.New("UPDATE_REDIRECT_BLOCKED")

	tagPattern   = regexp.MustCompile(`^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$`)
	debAssetRe   = regexp.MustCompile(`^(?:wyse-3040-receiver|screenbridge-receiver)_[0-9A-Za-z.+~-]+_amd64\.deb$`)
	sha256HexRe  = regexp.MustCompile(`^[0-9a-fA-F]{64}$`)
	allowedHosts = map[string]bool{
		"github.com":                           true,
		"objects.githubusercontent.com":        true,
		"release-assets.githubusercontent.com": true,
	}
)

// EmbeddedPublicKey parses the compiled-in Ed25519 release signing public key.
func EmbeddedPublicKey() (ed25519.PublicKey, error) {
	return ParsePublicKey(embeddedPublicKeyText)
}

// ParsePublicKey parses a base64-encoded 32-byte raw Ed25519 public key.
func ParsePublicKey(text string) (ed25519.PublicKey, error) {
	raw := strings.TrimSpace(text)
	if raw == "" {
		return nil, fmt.Errorf("%w: empty public key", ErrInvalidSignature)
	}
	decoded, err := base64.StdEncoding.DecodeString(raw)
	if err != nil || len(decoded) != ed25519.PublicKeySize {
		return nil, fmt.Errorf("%w: malformed ed25519 public key", ErrInvalidSignature)
	}
	return ed25519.PublicKey(decoded), nil
}

// ParsePrivateKey parses a base64-encoded 64-byte raw Ed25519 private key or 32-byte seed.
func ParsePrivateKey(text string) (ed25519.PrivateKey, error) {
	raw := strings.TrimSpace(text)
	decoded, err := base64.StdEncoding.DecodeString(raw)
	if err != nil {
		return nil, fmt.Errorf("invalid base64 private key: %w", err)
	}
	switch len(decoded) {
	case ed25519.SeedSize:
		return ed25519.NewKeyFromSeed(decoded), nil
	case ed25519.PrivateKeySize:
		return ed25519.PrivateKey(decoded), nil
	default:
		return nil, fmt.Errorf("unexpected ed25519 private key length %d", len(decoded))
	}
}

// SignPayload signs arbitrary bytes (typically SHA256SUMS.txt) and returns base64 signature text.
func SignPayload(privateKey ed25519.PrivateKey, payload []byte) string {
	sig := ed25519.Sign(privateKey, payload)
	return base64.StdEncoding.EncodeToString(sig) + "\n"
}

// VerifyPayload verifies a base64-encoded (or raw 64-byte) Ed25519 signature against any trusted key.
func VerifyPayload(payload []byte, sigBytes []byte, keys []ed25519.PublicKey) error {
	if len(payload) == 0 || len(payload) > MaxSumsBytes {
		return fmt.Errorf("%w: invalid payload size", ErrInvalidSignature)
	}
	if len(sigBytes) == 0 || len(sigBytes) > MaxSigBytes {
		return fmt.Errorf("%w: invalid signature size", ErrInvalidSignature)
	}
	var sig []byte
	if len(sigBytes) == ed25519.SignatureSize {
		sig = sigBytes
	} else {
		trimmed := strings.TrimSpace(string(sigBytes))
		decoded, err := base64.StdEncoding.DecodeString(trimmed)
		if err != nil || len(decoded) != ed25519.SignatureSize {
			return fmt.Errorf("%w: malformed signature encoding", ErrInvalidSignature)
		}
		sig = decoded
	}
	for _, key := range keys {
		if len(key) == ed25519.PublicKeySize && ed25519.Verify(key, payload, sig) {
			return nil
		}
	}
	return ErrInvalidSignature
}

// LoadTrustedKeys returns the embedded public key plus any valid *.pub files in extraDir (if non-empty).
// In extraDir, symlinks and group/world-writable files are skipped.
func LoadTrustedKeys(primaryPath string, extraDir string) ([]ed25519.PublicKey, error) {
	var keys []ed25519.PublicKey
	if primaryPath != "" {
		if data, err := os.ReadFile(primaryPath); err == nil {
			if key, err := ParsePublicKey(string(data)); err == nil {
				keys = append(keys, key)
			}
		}
	}
	if len(keys) == 0 {
		if key, err := EmbeddedPublicKey(); err == nil {
			keys = append(keys, key)
		}
	}
	if extraDir != "" {
		entries, err := os.ReadDir(extraDir)
		if err == nil {
			for _, entry := range entries {
				if entry.IsDir() || !strings.HasSuffix(entry.Name(), ".pub") {
					continue
				}
				full := filepath.Join(extraDir, entry.Name())
				info, err := os.Lstat(full)
				if err != nil || !info.Mode().IsRegular() || info.Mode().Perm()&0o022 != 0 {
					continue
				}
				data, err := os.ReadFile(full)
				if err != nil {
					continue
				}
				if key, err := ParsePublicKey(string(data)); err == nil {
					keys = append(keys, key)
				}
			}
		}
	}
	if len(keys) == 0 {
		return nil, fmt.Errorf("%w: no trusted public keys available", ErrInvalidSignature)
	}
	return keys, nil
}

// ParseSHA256Sums parses standard sha256sum output ("<64hex>  <filename>").
// Optional metadata comment lines ("# min_capture_version: ...") are ignored.
func ParseSHA256Sums(data []byte) (map[string]string, map[string]string, error) {
	entries := make(map[string]string)
	meta := make(map[string]string)
	scanner := bufio.NewScanner(bytes.NewReader(data))
	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" {
			continue
		}
		if strings.HasPrefix(line, "#") {
			comment := strings.TrimSpace(strings.TrimPrefix(line, "#"))
			if k, v, ok := strings.Cut(comment, ":"); ok {
				meta[strings.ToLower(strings.TrimSpace(k))] = strings.TrimSpace(v)
			}
			continue
		}
		fields := strings.Fields(line)
		if len(fields) < 2 {
			continue
		}
		hash := strings.ToLower(fields[0])
		name := strings.TrimPrefix(fields[1], "*")
		if !sha256HexRe.MatchString(hash) {
			continue
		}
		if strings.ContainsAny(name, `/\`) || strings.Contains(name, "..") {
			return nil, nil, fmt.Errorf("%w: unsafe filename in SHA256SUMS", ErrInvalidAsset)
		}
		entries[name] = hash
	}
	if err := scanner.Err(); err != nil {
		return nil, nil, err
	}
	if len(entries) == 0 {
		return nil, nil, fmt.Errorf("%w: no checksum entries", ErrInvalidChecksum)
	}
	return entries, meta, nil
}

// LookupChecksum resolves an asset filename in parsed SHA256SUMS entries, normalizing Debian '~dev' <-> GitHub '.dev'.
func LookupChecksum(entries map[string]string, assetName string) (string, bool) {
	if h, ok := entries[assetName]; ok {
		return h, true
	}
	if h, ok := entries[strings.ReplaceAll(assetName, "~", ".")]; ok {
		return h, true
	}
	if h, ok := entries[strings.ReplaceAll(assetName, ".dev", "~dev")]; ok {
		return h, true
	}
	return "", false
}

// VerifyFileHash verifies that the SHA-256 of reader matches expectedHex.
func VerifyFileHash(r io.Reader, expectedHex string) (string, int64, error) {
	if !sha256HexRe.MatchString(expectedHex) {
		return "", 0, ErrInvalidChecksum
	}
	h := sha256.New()
	n, err := io.Copy(h, r)
	if err != nil {
		return "", n, err
	}
	actual := hex.EncodeToString(h.Sum(nil))
	if !strings.EqualFold(actual, expectedHex) {
		return actual, n, ErrInvalidChecksum
	}
	return actual, n, nil
}

// ValidateTag validates a GitHub Release tag (e.g. v0.2.1 or v0.2.1-dev1).
func ValidateTag(tag string) error {
	if !tagPattern.MatchString(tag) || strings.Contains(tag, "..") {
		return ErrInvalidVersion
	}
	return nil
}

// ValidateDebAsset validates a receiver .deb filename.
func ValidateDebAsset(asset string) error {
	if !debAssetRe.MatchString(asset) || strings.Contains(asset, "..") {
		return ErrInvalidAsset
	}
	return nil
}

var normalizedRCAssetVersion = regexp.MustCompile(`^([0-9]+\.[0-9]+\.[0-9]+)\.(rc\.[0-9]+)(-[0-9]+)$`)

// DebianAssetVersion reads the version from a validated package asset name, restoring GitHub's normalized tilde.
func DebianAssetVersion(asset string) string {
	version := strings.TrimPrefix(asset, "screenbridge-receiver_")
	version = strings.TrimPrefix(version, "wyse-3040-receiver_")
	version = strings.TrimSuffix(version, "_amd64.deb")
	version = strings.ReplaceAll(version, ".dev", "~dev")
	return normalizedRCAssetVersion.ReplaceAllString(version, `${1}~${2}${3}`)
}

// ReleaseDownloadURL builds the fixed GitHub Release download URL for an asset after strict validation.
func ReleaseDownloadURL(tag string, filename string) (string, error) {
	if err := ValidateTag(tag); err != nil {
		return "", err
	}
	if filename != "SHA256SUMS.txt" && filename != "SHA256SUMS.txt.sig" {
		if err := ValidateDebAsset(filename); err != nil {
			return "", err
		}
	}
	return fmt.Sprintf("https://github.com/%s/%s/releases/download/%s/%s", RepoOwner, RepoName, tag, filename), nil
}

// IsPublicIP returns true only for globally routable unicast IPs (rejects loopback, private,
// link-local, multicast, unspecified, and IPv4-mapped IPv6 equivalents).
func IsPublicIP(ip net.IP) bool {
	if ip == nil {
		return false
	}
	addr, ok := netip.AddrFromSlice(ip)
	if !ok {
		return false
	}
	addr = addr.Unmap()
	if !addr.IsValid() || addr.IsLoopback() || addr.IsPrivate() || addr.IsLinkLocalUnicast() ||
		addr.IsLinkLocalMulticast() || addr.IsMulticast() || addr.IsUnspecified() ||
		addr.IsInterfaceLocalMulticast() {
		return false
	}
	// Also block CGNAT 100.64.0.0/10 and RFC 5737/benchmark/reserved ranges.
	if addr.Is4() {
		b := addr.As4()
		if b[0] == 100 && (b[1]&0xC0) == 64 {
			return false
		}
		if b[0] == 0 || b[0] >= 240 {
			return false
		}
		if b[0] == 192 && b[1] == 0 && b[2] == 2 {
			return false
		}
		if b[0] == 198 && (b[1] == 18 || b[1] == 19) {
			return false
		}
		if b[0] == 198 && b[1] == 51 && b[2] == 100 {
			return false
		}
		if b[0] == 203 && b[1] == 0 && b[2] == 113 {
			return false
		}
	}
	return true
}

// ValidateAllowedURL checks scheme == https and host is in the GitHub release allowlist.
func ValidateAllowedURL(rawURL string) error {
	u, err := url.Parse(rawURL)
	if err != nil {
		return ErrDisallowedRedirect
	}
	if !strings.EqualFold(u.Scheme, "https") {
		return ErrDisallowedRedirect
	}
	host := strings.ToLower(u.Hostname())
	if !allowedHosts[host] {
		return ErrDisallowedRedirect
	}
	if port := u.Port(); port != "" && port != "443" {
		return ErrDisallowedRedirect
	}
	return nil
}

// NewSafeReleaseHTTPClient builds an HTTP client that prevents SSRF and DNS rebinding:
// - Resolves DNS in DialContext, filters all non-public IPs, and dials the validated IP directly.
// - Restricts redirects to <= 3 hops over HTTPS to GitHub release asset hosts only.
func NewSafeReleaseHTTPClient(dialTimeout time.Duration, totalTimeout time.Duration) *http.Client {
	if dialTimeout <= 0 {
		dialTimeout = DefaultDialTimeout
	}
	if totalTimeout <= 0 {
		totalTimeout = DefaultFetchTTL
	}
	dialer := &net.Dialer{Timeout: dialTimeout, KeepAlive: 15 * time.Second}
	transport := &http.Transport{
		Proxy:               nil, // Do not honor untrusted proxy env vars for SSRF safety.
		TLSHandshakeTimeout: dialTimeout,
		DialContext: func(ctx context.Context, network, address string) (net.Conn, error) {
			host, port, err := net.SplitHostPort(address)
			if err != nil {
				return nil, err
			}
			if port != "443" {
				return nil, ErrDisallowedRedirect
			}
			if !allowedHosts[strings.ToLower(host)] {
				return nil, ErrDisallowedRedirect
			}
			ips, err := net.DefaultResolver.LookupIPAddr(ctx, host)
			if err != nil {
				return nil, err
			}
			var lastErr error
			for _, ip := range ips {
				if !IsPublicIP(ip.IP) {
					continue
				}
				conn, err := dialer.DialContext(ctx, network, net.JoinHostPort(ip.IP.String(), port))
				if err == nil {
					return conn, nil
				}
				lastErr = err
			}
			if lastErr != nil {
				return nil, lastErr
			}
			return nil, ErrDisallowedRedirect
		},
	}
	return &http.Client{
		Timeout:   totalTimeout,
		Transport: transport,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) >= MaxRedirectHops {
				return ErrDisallowedRedirect
			}
			return ValidateAllowedURL(req.URL.String())
		},
	}
}

// DownloadLimited downloads rawURL using client up to maxBytes.
func DownloadLimited(ctx context.Context, client *http.Client, rawURL string, maxBytes int64) ([]byte, error) {
	if err := ValidateAllowedURL(rawURL); err != nil {
		return nil, err
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, rawURL, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("User-Agent", "ScreenBridge-Receiver-Updater/1.0")
	resp, err := client.Do(req)
	if err != nil {
		return nil, fmt.Errorf("%w: %v", ErrDownloadFailed, err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil, fmt.Errorf("%w: HTTP %d", ErrDownloadFailed, resp.StatusCode)
	}
	if resp.ContentLength > maxBytes {
		return nil, ErrPackageTooLarge
	}
	limited := io.LimitReader(resp.Body, maxBytes+1)
	data, err := io.ReadAll(limited)
	if err != nil {
		return nil, fmt.Errorf("%w: %v", ErrDownloadFailed, err)
	}
	if int64(len(data)) > maxBytes {
		return nil, ErrPackageTooLarge
	}
	return data, nil
}

// CompareDebianVersions compares two Debian version strings (supports epoch:upstream-revision and '~' tilde sorting).
// Returns -1 if a < b, 0 if a == b, +1 if a > b.
func CompareDebianVersions(a, b string) int {
	ea, ua, ra := splitDebianVersion(strings.TrimSpace(a))
	eb, ub, rb := splitDebianVersion(strings.TrimSpace(b))
	if ea != eb {
		if ea < eb {
			return -1
		}
		return 1
	}
	if cmp := compareDebianPart(ua, ub); cmp != 0 {
		return cmp
	}
	return compareDebianPart(ra, rb)
}

func splitDebianVersion(v string) (int, string, string) {
	epoch := 0
	if idx := strings.IndexByte(v, ':'); idx >= 0 {
		if n, err := strconv.Atoi(v[:idx]); err == nil {
			epoch = n
			v = v[idx+1:]
		}
	}
	revision := ""
	if idx := strings.LastIndexByte(v, '-'); idx >= 0 {
		revision = v[idx+1:]
		v = v[:idx]
	}
	return epoch, v, revision
}

func compareDebianPart(a, b string) int {
	ia, ib := 0, 0
	for ia < len(a) || ib < len(b) {
		// Compare non-digit prefix character by character with '~' sorting before everything (including end-of-string).
		for (ia < len(a) && !isDigit(a[ia])) || (ib < len(b) && !isDigit(b[ib])) {
			var ca, cb int
			if ia < len(a) && !isDigit(a[ia]) {
				ca = debianOrder(a[ia])
				ia++
			}
			if ib < len(b) && !isDigit(b[ib]) {
				cb = debianOrder(b[ib])
				ib++
			}
			if ca != cb {
				if ca < cb {
					return -1
				}
				return 1
			}
		}
		// Compare numeric segments.
		for ia < len(a) && a[ia] == '0' {
			ia++
		}
		for ib < len(b) && b[ib] == '0' {
			ib++
		}
		ja, jb := ia, ib
		for ja < len(a) && isDigit(a[ja]) {
			ja++
		}
		for jb < len(b) && isDigit(b[jb]) {
			jb++
		}
		la, lb := ja-ia, jb-ib
		if la != lb {
			if la < lb {
				return -1
			}
			return 1
		}
		if a[ia:ja] != b[ib:jb] {
			if a[ia:ja] < b[ib:jb] {
				return -1
			}
			return 1
		}
		ia, ib = ja, jb
	}
	return 0
}

func isDigit(c byte) bool { return c >= '0' && c <= '9' }

func debianOrder(c byte) int {
	if c == '~' {
		return -1
	}
	if (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') {
		return int(c)
	}
	return int(c) + 256
}
