package updatesign

import (
	"crypto/ed25519"
	"crypto/rand"
	"net"
	"testing"
)

func TestSignAndVerify(t *testing.T) {
	pub, priv, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	otherPub, _, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	payload := []byte("# min_capture_version: 2026.914.233613\n" +
		"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  wyse-3040-receiver_0.2.2-1_amd64.deb\n")
	sig := []byte(SignPayload(priv, payload))

	if err := VerifyPayload(payload, sig, []ed25519.PublicKey{pub}); err != nil {
		t.Fatalf("expected valid signature, got %v", err)
	}
	if err := VerifyPayload(append(payload, 'x'), sig, []ed25519.PublicKey{pub}); err == nil {
		t.Fatal("tampered payload must fail verification")
	}
	if err := VerifyPayload(payload, sig, []ed25519.PublicKey{otherPub}); err == nil {
		t.Fatal("wrong public key must fail verification")
	}
	entries, meta, err := ParseSHA256Sums(payload)
	if err != nil {
		t.Fatalf("parse failed: %v", err)
	}
	if entries["wyse-3040-receiver_0.2.2-1_amd64.deb"] != "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" {
		t.Fatalf("unexpected entry: %+v", entries)
	}
	if meta["min_capture_version"] != "2026.914.233613" {
		t.Fatalf("unexpected meta: %+v", meta)
	}
}

func TestValidationAndSSRFGuards(t *testing.T) {
	if err := ValidateTag("v0.2.2"); err != nil {
		t.Fatalf("valid tag rejected: %v", err)
	}
	if err := ValidateTag("v0.2.2-dev1"); err != nil {
		t.Fatalf("valid prerelease tag rejected: %v", err)
	}
	for _, bad := range []string{"../evil", "v0.2.2/../../x", "v0.2.2?x=1", "0.2.2"} {
		if err := ValidateTag(bad); err == nil {
			t.Fatalf("bad tag %q should be rejected", bad)
		}
	}
	if err := ValidateDebAsset("wyse-3040-receiver_0.2.2-1_amd64.deb"); err != nil {
		t.Fatalf("valid deb asset rejected: %v", err)
	}
	if err := ValidateDebAsset("screenbridge-receiver_0.3.0-1_amd64.deb"); err != nil {
		t.Fatalf("valid screenbridge-receiver deb asset rejected: %v", err)
	}
	for _, bad := range []string{"../other.deb", "evil_0.2.2_amd64.deb", "wyse-3040-receiver_0.2.2_amd64.deb?x=1"} {
		if err := ValidateDebAsset(bad); err == nil {
			t.Fatalf("bad asset %q should be rejected", bad)
		}
	}

	if !IsPublicIP(net.ParseIP("140.82.112.4")) {
		t.Fatal("public GitHub IP should be allowed")
	}
	for _, nonPublic := range []string{
		"127.0.0.1", "10.0.0.1", "172.16.5.2", "192.168.9.18",
		"169.254.10.1", "100.64.0.1", "0.0.0.0", "224.0.0.1",
		"::1", "::ffff:127.0.0.1", "::ffff:192.168.9.18", "fe80::1",
	} {
		if IsPublicIP(net.ParseIP(nonPublic)) {
			t.Fatalf("non-public IP %s must be blocked", nonPublic)
		}
	}
	if err := ValidateAllowedURL("https://github.com/myucxy/ScreenBridge/releases/download/v0.2.2/SHA256SUMS.txt"); err != nil {
		t.Fatalf("valid GitHub URL rejected: %v", err)
	}
	for _, badURL := range []string{
		"http://github.com/myucxy/ScreenBridge/releases/download/v0.2.2/SHA256SUMS.txt",
		"https://evil.example.com/update.deb",
		"https://github.com:8443/foo",
	} {
		if err := ValidateAllowedURL(badURL); err == nil {
			t.Fatalf("disallowed URL %q accepted", badURL)
		}
	}
}

func TestCompareDebianVersions(t *testing.T) {
	cases := []struct {
		a, b string
		want int
	}{
		{"0.2.1~dev4-1", "0.2.1-1", -1},
		{"0.2.1~dev4-1", "0.2.1~dev10-1", -1},
		{"0.2.1-1", "0.2.1-1", 0},
		{"0.2.2-1", "0.2.1-1", 1},
		{"0.4.1-1", "0.4.2~rc.1-1", -1},
		{"0.4.2~rc.1-1", "0.4.2~rc.2-1", -1},
		{"0.4.2~rc.2-1", "0.4.2-1", -1},
		{"0.4.2~rc.3-1", "0.4.2-1", -1},
		{"0.4.2~rc.1-1", "0.4.2", -1},
		{"0.4.2~rc.1-1", "0.4.2-1", -1},
		{"1:0.1.0-1", "0.9.9-1", 1},
	}
	for _, tc := range cases {
		if got := CompareDebianVersions(tc.a, tc.b); got != tc.want {
			t.Fatalf("CompareDebianVersions(%q, %q) = %d, want %d", tc.a, tc.b, got, tc.want)
		}
	}
}

func TestDebianAssetVersion(t *testing.T) {
	for asset, want := range map[string]string{
		"screenbridge-receiver_0.4.2.rc.1-1_amd64.deb": "0.4.2~rc.1-1",
		"screenbridge-receiver_0.4.2.rc.2-1_amd64.deb": "0.4.2~rc.2-1",
		"screenbridge-receiver_0.4.2~rc.1-1_amd64.deb": "0.4.2~rc.1-1",
		"screenbridge-receiver_0.4.2-1_amd64.deb":      "0.4.2-1",
		"wyse-3040-receiver_0.2.1.dev4-1_amd64.deb":    "0.2.1~dev4-1",
	} {
		if got := DebianAssetVersion(asset); got != want {
			t.Errorf("DebianAssetVersion(%q) = %q, want %q", asset, got, want)
		}
	}
}
