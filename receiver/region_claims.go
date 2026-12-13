package main

import (
	"net/http"
	"time"

	"wyse-receiver/internal/shortpair"
)

type regionTarget struct {
	Connector string `json:"connector"`
	RegionID  string `json:"region_id"`
	ClaimID   string `json:"claim_id"`
}

type regionClaim struct {
	regionTarget
	Parent, Owner, Lease string
	Deadline             time.Time
}

func (a *Agent) releaseClaimsLocked(owner string) {
	for connector, claim := range a.claims {
		if claim.Owner == owner {
			delete(a.claims, connector)
		}
	}
}

func (a *Agent) expireClaimsLocked(now time.Time) {
	for connector, claim := range a.claims {
		lease := a.leaseForOwnerLocked(claim.Owner)
		if lease == nil || lease.ID != claim.Lease || lease.Expired(now) {
			delete(a.claims, connector)
			continue
		}
		if session := a.outputs[connector]; session != nil && session.owner == claim.Owner && (session.cancel != nil || session.covered) {
			continue
		}
		if sleep := a.sleepingOutputs[connector]; sleep != nil && sleep.Owner == claim.Owner {
			continue
		}
		if !now.Before(claim.Deadline) {
			delete(a.claims, connector)
			if session := a.outputs[connector]; session != nil && session.cancel == nil && !session.covered {
				delete(a.outputs, connector)
			}
		}
	}
}

func (a *Agent) canStopRegionLocked(owner, connector, id string) bool {
	a.expireClaimsLocked(time.Now())
	claim, found := a.claims[connector]
	if !found {
		return id == ""
	}
	return owner == claim.Owner && id == claim.ClaimID
}

func (a *Agent) publishedDisplaysLocked() map[string]Display {
	result := map[string]Display{}
	for _, layout := range a.saved.Config.Layouts {
		for _, region := range layout.displays(a.status.Displays) {
			result[region.Connector] = region
		}
	}
	return result
}

func (a *Agent) changeClaimsLocked(w http.ResponseWriter, r *http.Request, owner string, edit configEdit, release bool) {
	if len(edit.Regions) == 0 || len(edit.Regions) > splitMaxSlots {
		fail(w, 422, "INVALID_REQUEST")
		return
	}
	lease := a.leases[owner]
	if lease == nil || !a.isSharedRequest(r) {
		fail(w, 409, "SESSION_EXPIRED")
		return
	}
	if !release && (edit.Generation != a.status.Generation || edit.Epoch != a.saved.Config.Epoch) {
		fail(w, 409, "DISPLAY_CHANGED")
		return
	}
	if a.claims == nil {
		a.claims = make(map[string]regionClaim)
	}
	regions := a.publishedDisplaysLocked()
	seen := make(map[string]bool)
	var added []regionClaim
	for _, target := range edit.Regions {
		if seen[target.Connector] || !shortpair.ValidHex(target.ClaimID, 32) {
			fail(w, 422, "INVALID_REQUEST")
			return
		}
		seen[target.Connector] = true
		if existing, ok := a.claims[target.Connector]; ok {
			if existing.Owner != owner || existing.Lease != lease.ID || existing.regionTarget != target {
				fail(w, 409, "OUTPUT_IN_USE")
				return
			}
			if release {
				continue
			}
		} else if release {
			continue
		}
		region, ok := regions[target.Connector]
		if a.privateForOther(region.Parent, owner) || a.reservedForOtherLocked(target.Connector, owner) {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		if !ok || region.RegionID != target.RegionID {
			fail(w, 409, "DISPLAY_CHANGED")
			return
		}
		if a.trial != nil && a.trial.Original.Connector == region.Parent || a.isConnectorBusyByCastLocked(region.Parent) {
			fail(w, 409, "LAYOUT_IN_USE")
			return
		}
		if session := a.outputs[target.Connector]; session != nil && session.owner != owner && (session.cancel != nil || session.covered) {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		if sleep := a.sleepingOutputs[target.Connector]; sleep != nil && sleep.Owner != owner {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		if _, exists := a.claims[target.Connector]; !exists {
			added = append(added, regionClaim{regionTarget: target, Owner: owner, Lease: lease.ID, Parent: region.Parent, Deadline: time.Now().Add(90 * time.Second)})
		}
	}
	if release {
		for connector := range seen {
			if _, ok := a.claims[connector]; !ok {
				continue
			}
			if session := a.outputs[connector]; session != nil && session.owner == owner {
				a.stopOutputLocked(session, "")
				delete(a.outputs, connector)
			}
			a.wakeConnectorLocked(owner, connector)
			delete(a.claims, connector)
		}
	} else {
		for _, claim := range added {
			a.claims[claim.Connector] = claim
		}
		if _, code := a.checkPublishedLocked("", Profile{}); code != "" {
			for _, claim := range added {
				delete(a.claims, claim.Connector)
			}
			fail(w, 409, code)
			return
		}
		for _, claim := range added {
			a.consumeReservationLocked(claim.Connector, owner)
			if session := a.outputs[claim.Connector]; session != nil && session.cancel == nil && !session.covered {
				delete(a.outputs, claim.Connector)
			}
		}
	}
	a.updatePowerLocked()
	a.publishLocked()
	reply(w, 200, a.clientSnapshotLocked(owner, r))
}

func (a *Agent) fitPublishedLocked(connector string, profile Profile) (Profile, bool) {
	adjusted, code := a.checkPublishedLocked(connector, profile)
	return adjusted, code == ""
}

func regionLimitError(count, capacity int, pixels, limit int64, bitrateExceeded bool) string {
	switch {
	case count > capacity:
		return "OUTPUT_STREAM_LIMIT"
	case pixels > limit:
		return "OUTPUT_PIXEL_LIMIT"
	case bitrateExceeded:
		return "OUTPUT_BUDGET_EXCEEDED"
	default:
		return ""
	}
}

func (a *Agent) checkPublishedLocked(connector string, profile Profile) (Profile, string) {
	_, _, budget, pixelLimit := a.splitLimits()
	if budget <= 0 {
		budget = desktopSplitBitrate
	}
	regions := a.publishedDisplaysLocked()
	active := 0
	var pixels int64
	account := func(mode Mode, bitrate int) {
		active++
		budget -= bitrate
		pixels += int64(mode.Width) * int64(mode.Height) * int64(splitFrameCount(mode.Rate))
	}
	for name, claim := range a.claims {
		if name == connector {
			continue
		}
		region, found := regions[name]
		if !found || region.RegionID != claim.RegionID {
			continue
		}
		bitrate := 8000
		if session := a.outputs[name]; session != nil && session.Profile != nil {
			bitrate = max(bitrate, session.Profile.Bitrate)
		}
		account(region.Current, bitrate)
	}
	for name, session := range a.outputs {
		if name == connector || session.cancel == nil || session.Profile == nil {
			continue
		}
		if _, reserved := a.claims[name]; !reserved {
			account(Mode{session.Profile.Width, session.Profile.Height, float64(session.Profile.FPS)}, session.Profile.Bitrate)
		}
	}
	// Reconnection holds count against the same decoder pool as live claims.
	for name, region := range regions {
		if name != connector && a.reservedForOtherLocked(name, "") {
			if _, claimed := a.claims[name]; !claimed {
				account(region.Current, 8000)
			}
		}
	}
	if connector != "" {
		if region, ok := regions[connector]; ok {
			count := min(a.regionCapacity(), len(a.layoutForLocked(region.Parent).displays(a.status.Displays)))
			_, _, limit, _ := a.splitLimits()
			if count > 1 && limit > 0 {
				budget = min(budget, limit/count)
			}
		}
		profile.Bitrate = min(budget, profile.Bitrate)
		account(Mode{profile.Width, profile.Height, float64(profile.FPS)}, profile.Bitrate)
	}
	return profile, regionLimitError(active, a.regionCapacity(), pixels, pixelLimit, budget < 0 || connector != "" && profile.Bitrate < 8000)
}
