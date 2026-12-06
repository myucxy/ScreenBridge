package controlcore

import (
	"testing"
	"time"
)

func TestLeaseOwnerPeerAndID(t *testing.T) {
	now := time.Unix(100, 0)
	var lease Lease
	if !lease.Acquire("host", "192.0.2.1", "session", now, false) {
		t.Fatal("initial acquisition failed")
	}
	checks := []struct {
		owner, peer, id string
		legacy, want    bool
	}{
		{"host", "192.0.2.1", "session", false, true},
		{"host", "192.0.2.1", "", true, true},
		{"host", "192.0.2.1", "", false, false},
		{"host", "192.0.2.2", "session", false, false},
		{"other", "192.0.2.1", "session", false, false},
		{"host", "192.0.2.1", "old", true, false},
	}
	for _, tc := range checks {
		if got := lease.Matches(tc.owner, tc.peer, tc.id, tc.legacy); got != tc.want {
			t.Errorf("Matches(%+v) = %v, want %v", tc, got, tc.want)
		}
	}
	before := lease
	if lease.Acquire("other", "192.0.2.2", "session", now.Add(time.Second), true) || lease != before {
		t.Fatal("contending owner changed the live lease")
	}
	if !lease.Acquire("host", "192.0.2.1", "session", now.Add(time.Second), true) || lease.Matches("host", "192.0.2.1", "", true) {
		t.Fatal("an explicit lease accepted a legacy request without a lease ID")
	}
	if lease.Expired(lease.Expires.Add(-time.Nanosecond)) || !lease.Expired(lease.Expires) {
		t.Fatal("lease expiration must include the expiration instant")
	}
}
