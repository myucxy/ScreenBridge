package controlcore

import (
	"crypto/subtle"
	"time"
)

const LeaseLifetime = 30 * time.Second

// Lease is the receiver-wide owner. Its caller serializes changes with the
// platform session and stops playback before clearing an expired lease.
type Lease struct {
	Owner, ID, Peer string
	Expires         time.Time
	Explicit        bool
	PowerSequence   uint64
	DisplayPower    string
}

func (l Lease) Expired(now time.Time) bool {
	return l.Owner != "" && !now.Before(l.Expires)
}

func (l Lease) Matches(owner, peer, id string, legacy bool) bool {
	return l.Owner != "" && l.Owner == owner && l.Peer == peer &&
		((legacy && id == "" && !l.Explicit) || subtle.ConstantTimeCompare([]byte(l.ID), []byte(id)) == 1)
}

func (l *Lease) Acquire(owner, peer, id string, now time.Time, explicit bool) bool {
	if owner == "" || peer == "" || id == "" {
		return false
	}
	if l.Owner == "" {
		*l = Lease{Owner: owner, ID: id, Peer: peer}
	} else if !l.Matches(owner, peer, id, false) {
		return false
	}
	l.Explicit = l.Explicit || explicit
	l.Touch(now)
	return true
}

func (l *Lease) Touch(now time.Time) { l.Expires = now.Add(LeaseLifetime) }
