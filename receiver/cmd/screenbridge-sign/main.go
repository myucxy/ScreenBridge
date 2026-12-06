package main

import (
	"crypto/ed25519"
	"crypto/rand"
	"encoding/base64"
	"flag"
	"fmt"
	"os"
	"path/filepath"

	"wyse-receiver/internal/updatesign"
)

func main() {
	if len(os.Args) < 2 {
		fmt.Fprintln(os.Stderr, "usage: screenbridge-sign <keygen|sign|verify> [flags]")
		os.Exit(2)
	}
	switch os.Args[1] {
	case "keygen":
		fs := flag.NewFlagSet("keygen", flag.ExitOnError)
		pubOut := fs.String("pub", "", "path to write base64 Ed25519 public key")
		privOut := fs.String("priv", "", "path to write base64 Ed25519 private key (outside repo)")
		_ = fs.Parse(os.Args[2:])
		if *pubOut == "" || *privOut == "" {
			fmt.Fprintln(os.Stderr, "both -pub and -priv are required")
			os.Exit(2)
		}
		pub, priv, err := ed25519.GenerateKey(rand.Reader)
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		if err := os.MkdirAll(filepath.Dir(*pubOut), 0o755); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		if err := os.MkdirAll(filepath.Dir(*privOut), 0o700); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		pubText := base64.StdEncoding.EncodeToString(pub) + "\n"
		privText := base64.StdEncoding.EncodeToString(priv) + "\n"
		if err := os.WriteFile(*pubOut, []byte(pubText), 0o644); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		if err := os.WriteFile(*privOut, []byte(privText), 0o600); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		fmt.Printf("Generated Ed25519 keypair.\nPublic key:  %s\nPrivate key: %s\n", *pubOut, *privOut)

	case "sign":
		fs := flag.NewFlagSet("sign", flag.ExitOnError)
		inPath := fs.String("in", "", "input file to sign (e.g. SHA256SUMS.txt)")
		outPath := fs.String("out", "", "output signature path (e.g. SHA256SUMS.txt.sig)")
		keyFile := fs.String("key-file", "", "optional path to private key file; defaults to SCREENBRIDGE_SIGNING_KEY env var")
		_ = fs.Parse(os.Args[2:])
		if *inPath == "" || *outPath == "" {
			fmt.Fprintln(os.Stderr, "-in and -out are required")
			os.Exit(2)
		}
		keyText := os.Getenv("SCREENBRIDGE_SIGNING_KEY")
		if *keyFile != "" {
			data, err := os.ReadFile(*keyFile)
			if err != nil {
				fmt.Fprintln(os.Stderr, err)
				os.Exit(1)
			}
			keyText = string(data)
		}
		priv, err := updatesign.ParsePrivateKey(keyText)
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		payload, err := os.ReadFile(*inPath)
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		sig := updatesign.SignPayload(priv, payload)
		if err := os.WriteFile(*outPath, []byte(sig), 0o644); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		fmt.Printf("Signed %s -> %s\n", *inPath, *outPath)

	case "verify":
		fs := flag.NewFlagSet("verify", flag.ExitOnError)
		inPath := fs.String("in", "", "input file (e.g. SHA256SUMS.txt)")
		sigPath := fs.String("sig", "", "signature file (e.g. SHA256SUMS.txt.sig)")
		pubFile := fs.String("pub", "", "optional public key file (defaults to embedded key)")
		_ = fs.Parse(os.Args[2:])
		payload, err := os.ReadFile(*inPath)
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		sig, err := os.ReadFile(*sigPath)
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		keys, err := updatesign.LoadTrustedKeys(*pubFile, "")
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		if err := updatesign.VerifyPayload(payload, sig, keys); err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		fmt.Println("Signature OK")

	default:
		fmt.Fprintf(os.Stderr, "unknown command: %s\n", os.Args[1])
		os.Exit(2)
	}
}
