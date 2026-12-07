package shortpair

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
)

func TestPairingChecksSelectedIdentityBeforeSendingOPAQUE(t *testing.T) {
	device := strings.Repeat("a", 32)
	var starts atomic.Int32
	var certificateHash atomic.Pointer[string]
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/v1/info":
			_ = json.NewEncoder(w).Encode(map[string]any{"device_id": device, "short_pairing": true,
				"fingerprint": *certificateHash.Load(), "protocol": "1.3"})
		case "/v3/pair/start":
			starts.Add(1)
			w.WriteHeader(http.StatusTooManyRequests)
			_ = json.NewEncoder(w).Encode(Result{Error: "PAIR_RATE_LIMITED"})
		default:
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	defer server.Close()
	key := sha256.Sum256(server.Certificate().RawSubjectPublicKeyInfo)
	fingerprint := hex.EncodeToString(key[:])
	certificateHash.Store(&fingerprint)
	for _, selected := range []Identity{{Device: device, Fingerprint: strings.Repeat("b", 64)}, {Device: strings.Repeat("b", 32), Fingerprint: fingerprint}} {
		got := pairEndpoint(context.Background(), server.URL, "072416", selected)
		if got.Error != "PAIR_TARGET_CHANGED" || starts.Load() != 0 || got.Token != "" {
			t.Fatalf("changed endpoint reached the pairing flow: %+v, starts=%d", got, starts.Load())
		}
	}
	got := pairEndpoint(context.Background(), server.URL, "072416", Identity{Device: device, Fingerprint: fingerprint})
	if got.Error != "PAIR_RATE_LIMITED" || starts.Load() != 1 {
		t.Fatalf("verified target did not reach the normal pairing flow: %+v, starts=%d", got, starts.Load())
	}
}
