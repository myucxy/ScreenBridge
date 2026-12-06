package controlcore

import (
	"crypto/rand"
	"crypto/subtle"
	"encoding/hex"
	"fmt"
	"math/big"
	"time"

	"wyse-receiver/internal/shortpair"
)

const MaxPINAttempts = 5

const (
	PairCodeExpired = "PAIR_CODE_EXPIRED"
	PairCodeInvalid = "PAIR_CODE_INVALID"
	PairRateLimited = "PAIR_RATE_LIMITED"
	PairSetupFailed = "PAIR_SETUP_FAILED"
	InvalidRequest  = "INVALID_REQUEST"
)

// Pairing stores one displayed PIN and its short-lived OPAQUE exchanges. The
// receiver owns persistence and serializes access to this value.
type Pairing struct {
	code     string
	expires  time.Time
	attempts int
	window   *shortpair.Window
	pending  map[string]pendingPair
}

type pendingPair struct {
	mac     []byte
	expires time.Time
}

func NewPairing(code string, expires time.Time) Pairing {
	return Pairing{code: code, expires: expires}
}

func (p Pairing) Expired(now time.Time) bool { return !now.Before(p.expires) }

func (p Pairing) Code(now time.Time) string {
	if p.Expired(now) {
		return ""
	}
	return p.code
}

func (p *Pairing) Rotate(now time.Time) {
	for {
		value, err := rand.Int(rand.Reader, big.NewInt(1000000))
		if err != nil {
			panic(err)
		}
		code := fmt.Sprintf("%06d", value.Int64())
		if code != p.code {
			*p = NewPairing(code, now.Add(2*time.Minute))
			return
		}
	}
}

func (p *Pairing) VerifyLegacy(code string, now time.Time) string {
	if p.Expired(now) || p.attempts >= MaxPINAttempts {
		return PairRateLimited
	}
	p.attempts++
	if subtle.ConstantTimeCompare([]byte(code), []byte(p.code)) != 1 {
		return PairCodeInvalid
	}
	return ""
}

func (p *Pairing) Start(now time.Time, device, fingerprint string, message []byte) (id string, reply []byte, failure string) {
	if p.Expired(now) {
		return "", nil, PairCodeExpired
	}
	if p.attempts >= MaxPINAttempts {
		return "", nil, PairRateLimited
	}
	p.attempts++
	if p.window == nil {
		window, err := shortpair.NewWindow(p.code, device, fingerprint)
		if err != nil {
			return "", nil, PairSetupFailed
		}
		p.window = window
	}
	reply, mac, err := p.window.Start(message)
	if err != nil {
		return "", nil, InvalidRequest
	}
	id = hex.EncodeToString(RandomBytes(16))
	if p.pending == nil {
		p.pending = make(map[string]pendingPair)
	}
	p.pending[id] = pendingPair{mac: mac, expires: now.Add(20 * time.Second)}
	return id, reply, ""
}

func (p *Pairing) Finish(now time.Time, id string, message []byte) string {
	pending, ok := p.pending[id]
	delete(p.pending, id)
	if p.Expired(now) || !ok || !now.Before(pending.expires) || p.window == nil {
		return PairCodeExpired
	}
	if p.window.Finish(message, pending.mac) != nil {
		return PairCodeInvalid
	}
	return ""
}

func RandomBytes(n int) []byte {
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		panic(err)
	}
	return b
}
