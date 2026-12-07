package main

import (
	"context"
	"crypto/ed25519"
	"encoding/base64"
	"encoding/json"
	"io"
	"os"
	"time"

	"wyse-receiver/internal/shortpair"
	"wyse-receiver/internal/updatesign"
)

func main() {
	if len(os.Args) == 2 && os.Args[1] == "--verify-update" {
		runVerifyUpdate()
		return
	}
	var request struct {
		Address, Code string
		Expected      shortpair.Identity
	}
	result := shortpair.Result{Error: "INVALID_REQUEST"}
	if json.NewDecoder(io.LimitReader(os.Stdin, 1024)).Decode(&request) == nil {
		ctx, cancel := context.WithTimeout(context.Background(), 16*time.Second)
		defer cancel()
		result = shortpair.Pair(ctx, request.Address, request.Code, request.Expected)
	}
	_ = json.NewEncoder(os.Stdout).Encode(result)
}

func runVerifyUpdate() {
	type verifyReq struct {
		SumsBase64  string `json:"sums_base64"`
		SigBase64   string `json:"sig_base64"`
		PubOverride string `json:"pub_override,omitempty"`
	}
	type verifyResp struct {
		OK      bool              `json:"ok"`
		Entries map[string]string `json:"entries,omitempty"`
		Meta    map[string]string `json:"meta,omitempty"`
		Error   string            `json:"error,omitempty"`
	}
	var req verifyReq
	if err := json.NewDecoder(io.LimitReader(os.Stdin, updatesign.MaxSumsBytes*2)).Decode(&req); err != nil {
		_ = json.NewEncoder(os.Stdout).Encode(verifyResp{Error: "INVALID_REQUEST"})
		return
	}
	sums, err := base64.StdEncoding.DecodeString(req.SumsBase64)
	if err != nil {
		_ = json.NewEncoder(os.Stdout).Encode(verifyResp{Error: updatesign.ErrInvalidSignature.Error()})
		return
	}
	sig, err := base64.StdEncoding.DecodeString(req.SigBase64)
	if err != nil {
		_ = json.NewEncoder(os.Stdout).Encode(verifyResp{Error: updatesign.ErrInvalidSignature.Error()})
		return
	}
	var keys []ed25519.PublicKey
	if req.PubOverride != "" {
		if k, err := updatesign.ParsePublicKey(req.PubOverride); err == nil {
			keys = []ed25519.PublicKey{k}
		}
	} else {
		keys, _ = updatesign.LoadTrustedKeys("", "")
	}
	if err := updatesign.VerifyPayload(sums, sig, keys); err != nil {
		_ = json.NewEncoder(os.Stdout).Encode(verifyResp{Error: updatesign.ErrInvalidSignature.Error()})
		return
	}
	entries, meta, err := updatesign.ParseSHA256Sums(sums)
	if err != nil {
		_ = json.NewEncoder(os.Stdout).Encode(verifyResp{Error: err.Error()})
		return
	}
	_ = json.NewEncoder(os.Stdout).Encode(verifyResp{OK: true, Entries: entries, Meta: meta})
}
