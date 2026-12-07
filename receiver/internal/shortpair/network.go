package shortpair

import (
	"bytes"
	"context"
	"crypto/sha256"
	"crypto/tls"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/netip"
	"strings"
	"time"
)

type Result struct {
	Fingerprint string `json:"fingerprint,omitempty"`
	Token       string `json:"token,omitempty"`
	Device      string `json:"device_id,omitempty"`
	Error       string `json:"error,omitempty"`
}

type Identity struct {
	Device      string `json:"device_id"`
	Fingerprint string `json:"fingerprint"`
}

func ValidHex(value string, n int) bool {
	if len(value) != n {
		return false
	}
	_, err := hex.DecodeString(value)
	return err == nil
}

func CertificateFingerprint(state tls.ConnectionState) string {
	if len(state.PeerCertificates) == 0 {
		return ""
	}
	hash := sha256.Sum256(state.PeerCertificates[0].RawSubjectPublicKeyInfo)
	return hex.EncodeToString(hash[:])
}

func newConnection(fingerprint string) *http.Client {
	tlsConfig := &tls.Config{MinVersion: tls.VersionTLS13, InsecureSkipVerify: true} // Bootstrap is authenticated by OPAQUE.
	if fingerprint != "" {
		tlsConfig.VerifyConnection = func(state tls.ConnectionState) error {
			if CertificateFingerprint(state) != fingerprint {
				return errKeyChanged
			}
			return nil
		}
	}
	return &http.Client{
		Transport: &http.Transport{TLSClientConfig: tlsConfig},
		Timeout:   7 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error {
			return http.ErrUseLastResponse
		},
	}
}

var errKeyChanged = errors.New("receiver key changed")

func exchange(ctx context.Context, client *http.Client, method, endpoint string, in, out any) (string, string) {
	var body io.Reader
	if in != nil {
		encoded, err := json.Marshal(in)
		if err != nil {
			return "", "INVALID_REQUEST"
		}
		body = bytes.NewReader(encoded)
	}
	request, err := http.NewRequestWithContext(ctx, method, endpoint, body)
	if err != nil {
		return "", "INVALID_REQUEST"
	}
	if body != nil {
		request.Header.Set("Content-Type", "application/json")
	}
	response, err := client.Do(request)
	if err != nil {
		if errors.Is(ctx.Err(), context.DeadlineExceeded) || errors.Is(err, context.DeadlineExceeded) {
			return "", "PAIR_TIMEOUT"
		}
		if errors.Is(ctx.Err(), context.Canceled) {
			return "", "PAIR_CANCELED"
		}
		if errors.Is(err, errKeyChanged) {
			return "", "PAIR_TARGET_CHANGED"
		}
		return "", "PAIR_RECEIVER_UNAVAILABLE"
	}
	defer response.Body.Close()
	decoder := json.NewDecoder(io.LimitReader(response.Body, 8192))
	if response.StatusCode != http.StatusOK {
		var failed Result
		if decoder.Decode(&failed) == nil {
			switch failed.Error {
			case "PAIR_CODE_INVALID", "PAIR_CODE_EXPIRED", "PAIR_RATE_LIMITED", "PAIR_LIMIT_REACHED", "SAVE_FAILED":
				return "", failed.Error
			}
		}
		return "", "PAIR_SETUP_FAILED"
	}
	if response.TLS == nil || decoder.Decode(out) != nil {
		return "", "PAIR_SETUP_FAILED"
	}
	return CertificateFingerprint(*response.TLS), ""
}

func Pair(ctx context.Context, ip, code string, expected Identity) Result {
	address, err := netip.ParseAddr(ip)
	if err != nil || !address.Is4() {
		return Result{Error: "INVALID_HOST"}
	}
	if len(code) != 6 {
		return Result{Error: "PAIR_CODE_INVALID"}
	}
	for _, c := range code {
		if c < '0' || c > '9' {
			return Result{Error: "PAIR_CODE_INVALID"}
		}
	}
	if (expected != Identity{}) && (!ValidHex(expected.Device, 32) || !ValidHex(expected.Fingerprint, 64)) {
		return Result{Error: "INVALID_REQUEST"}
	}
	return pairEndpoint(ctx, "https://"+address.String()+":47995", code, expected)
}

func pairEndpoint(ctx context.Context, base, code string, expected Identity) Result {
	bootstrap := newConnection(strings.ToLower(expected.Fingerprint))
	defer bootstrap.CloseIdleConnections()
	var info struct {
		Device      string `json:"device_id"`
		Fingerprint string `json:"fingerprint"`
		Protocol    string `json:"protocol"`
		Short       bool   `json:"short_pairing"`
	}
	fingerprint, failure := exchange(ctx, bootstrap, http.MethodGet, base+"/v1/info", nil, &info)
	if failure != "" {
		return Result{Error: failure}
	}
	if expected.Device != "" {
		if !strings.EqualFold(info.Device, expected.Device) || !strings.EqualFold(info.Fingerprint, fingerprint) {
			return Result{Error: "PAIR_TARGET_CHANGED"}
		}
		if info.Protocol != "1.2" && info.Protocol != "1.3" {
			return Result{Error: "PAIR_UPDATE_RECEIVER"}
		}
	}
	if !info.Short {
		return Result{Error: "PAIR_UPDATE_RECEIVER"}
	}
	if !ValidHex(info.Device, 32) || !ValidHex(fingerprint, 64) {
		return Result{Error: "PAIR_SETUP_FAILED"}
	}
	client := newConnection(fingerprint)
	defer client.CloseIdleConnections()
	peer, ke1, err := Start(code, info.Device, fingerprint)
	if err != nil {
		return Result{Error: "PAIR_SETUP_FAILED"}
	}
	var start struct {
		ID      string `json:"id"`
		Message []byte `json:"message"`
	}
	startFingerprint, failure := exchange(ctx, client, http.MethodPost, base+"/v3/pair/start", map[string][]byte{"message": ke1}, &start)
	if failure != "" {
		return Result{Error: failure}
	}
	if startFingerprint != fingerprint || !ValidHex(start.ID, 32) {
		return Result{Error: "PAIR_SETUP_FAILED"}
	}
	ke3, err := peer.Finish(start.Message)
	if err != nil {
		return Result{Error: "PAIR_CODE_INVALID"}
	}
	var final Result
	finishFingerprint, failure := exchange(ctx, client, http.MethodPost, base+"/v3/pair/finish", map[string]any{"id": start.ID, "message": ke3}, &final)
	if failure != "" {
		return Result{Error: failure}
	}
	if finishFingerprint != fingerprint || !strings.EqualFold(final.Device, info.Device) {
		return Result{Error: "PAIR_TARGET_CHANGED"}
	}
	if !ValidHex(final.Token, 64) {
		return Result{Error: "PAIR_SETUP_FAILED"}
	}
	return Result{Fingerprint: fingerprint, Token: final.Token, Device: final.Device}
}
