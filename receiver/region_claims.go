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
			a.failAdmissionLocked(w, code)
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

// Preserve the public error code for older controllers. A newer controller
// can explain the software decoder limit without exposing other hosts' data.
func (a *Agent) failAdmissionLocked(w http.ResponseWriter, code string) {
	if code == "OUTPUT_PIXEL_LIMIT" && a.androidPlayback == nil && a.platformPlayer == "" &&
		!a.effectiveHardwareProfile().HardwareDecode && a.desktopPanelPixels() == softwareDecodePixelLimit {
		reply(w, http.StatusConflict, map[string]string{"error": code, "reason": "software_decode"})
		return
	}
	fail(w, http.StatusConflict, code)
}

type decoderLoad struct {
	streams, kbps int
	pixels        int64
}

func (l *decoderLoad) add(width, height, fps, bitrate int) {
	l.streams++
	l.kbps += max(8000, bitrate)
	l.pixels += int64(width) * int64(height) * int64(fps)
}

func (l *decoderLoad) reserve(m Mode) {
	l.add(m.Width, m.Height, splitFrameCount(m.Rate), 8000)
}

func (a *Agent) reserveWhole(load *decoderLoad, m Mode) {
	load.add(m.Width, m.Height, a.wholeStreamFPS(m.Width, m.Height, splitFrameCount(m.Rate)), 8000)
}

// Account each connector once, in order of precedence: running player (actual
// negotiated rate), valid claim, then a pending restart on a live display.
// An edit replaces all children of one panel. A retry replaces only its route.
func (a *Agent) decoderLoadLocked(regions map[string]Display, skip string, replacePanel bool) decoderLoad {
	var load decoderLoad
	playing := func(name string) bool {
		s := a.outputs[name]
		return s != nil && s.cancel != nil && s.Profile != nil
	}
	excluded := func(name string) bool { return name == skip || replacePanel && onLayout(skip, name) }
	for name, session := range a.outputs {
		if !excluded(name) && playing(name) {
			p := session.Profile
			load.add(p.Width, p.Height, p.FPS, p.Bitrate)
		}
	}
	for name, region := range regions {
		if excluded(name) || playing(name) {
			continue
		}
		claim, claimed := a.claims[name]
		if (claimed && claim.RegionID == region.RegionID) || a.reservedForOtherLocked(name, "") {
			load.reserve(region.Current)
		}
	}
	// Claims exist only for published regions. A whole screen can have a hold
	// only after an approved Clear. Pending edits still use the current routes.
	for name, change := range a.layoutChanges {
		if !change.edit.Clear || excluded(name) || playing(name) || !a.reservedForOtherLocked(name, "") {
			continue
		}
		if panel, ok := outputTarget(a.status.Displays, name, change.edit.EDID); ok {
			a.reserveWhole(&load, panel.Current)
		}
	}
	return load
}

func (a *Agent) checkPublishedLocked(connector string, profile Profile) (Profile, string) {
	_, _, budget, pixelLimit := a.splitLimits()
	if budget <= 0 {
		budget = desktopSplitBitrate
	}
	regions := a.publishedDisplaysLocked()
	load := a.decoderLoadLocked(regions, connector, false)
	if connector != "" {
		if region, ok := regions[connector]; ok {
			count := min(a.regionCapacity(), len(a.layoutForLocked(region.Parent).displays(a.status.Displays)))
			if count > 1 {
				profile.Bitrate = min(profile.Bitrate, budget/count)
			}
		} else {
			profile = lowerStreamRate(profile, a.wholeStreamFPS(profile.Width, profile.Height, profile.FPS))
		}
		profile.Bitrate = min(profile.Bitrate, budget-load.kbps)
		load.add(profile.Width, profile.Height, profile.FPS, profile.Bitrate)
	}
	return profile, regionLimitError(load.streams, a.regionCapacity(), load.pixels, pixelLimit, load.kbps > budget || connector != "" && profile.Bitrate < 8000)
}
