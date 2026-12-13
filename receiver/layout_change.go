package main

import (
	"maps"
	"net/http"
	"slices"
	"strconv"
	"strings"
	"time"

	"wyse-receiver/internal/controlcore"
)

// The proposal is volatile. A client receives only its own routing decision, never
// another controller's lease, claim, address, or pairing identity.
type layoutNotice struct {
	ID          string     `json:"id"`
	Connector   string     `json:"connector"`
	State       string     `json:"state"`
	Plan        *splitPlan `json:"plan,omitempty"`
	Private     bool       `json:"private,omitempty"`
	Requester   bool       `json:"requester,omitempty"`
	Participant bool       `json:"participant,omitempty"`
	Voted       bool       `json:"voted,omitempty"`
	Remaining   int        `json:"remaining"`
	Resume      []string   `json:"resume,omitempty"`
	Previous    []string   `json:"previous,omitempty"`
	Choices     []string   `json:"choices,omitempty"`
	Revision    uint64     `json:"revision"`
	Seconds     int        `json:"seconds"`
}
type layoutBinding struct {
	Owner, Lease, Claim string
	Session             *outputSession
}
type layoutChange struct {
	id, requester, state string
	edit                 configEdit
	before               map[string]layoutBinding
	votes                map[string]bool
	acquired             map[string]bool
	resume               map[string][]string
	choices              map[string][]string
	expires              time.Time
	revision             uint64
}

func onLayout(parent, connector string) bool {
	return parent == connector || strings.HasPrefix(connector, parent+"~")
}
func (a *Agent) layoutBindingsLocked(parent string) (map[string]layoutBinding, bool) {
	if a.proc != nil || a.trial != nil || a.isConnectorBusyByCastLocked(parent) || a.splitPlan != nil && a.splitPlan.Connector != parent {
		return nil, false
	}
	bindings := map[string]layoutBinding{}
	for name := range a.sleepingOutputs {
		if onLayout(parent, name) {
			return nil, false
		}
	}
	for name, c := range a.claims {
		if c.Parent == parent {
			bindings[name] = layoutBinding{Owner: c.Owner, Lease: c.Lease, Claim: c.ClaimID}
		}
	}
	for name, s := range a.outputs {
		if !onLayout(parent, name) || s == nil || s.cancel == nil && !s.covered {
			continue
		}
		b := bindings[name]
		if b.Owner != "" && b.Owner != s.owner {
			return nil, false
		}
		b.Owner = s.owner
		b.Session = s
		bindings[name] = b
	}
	for name, b := range bindings {
		lease := a.leaseForOwnerLocked(b.Owner)
		if lease == nil || lease.ID == "" || lease.Expired(time.Now()) || b.Lease != "" && b.Lease != lease.ID || a.isOwnerDisplayOffLocked(b.Owner, time.Now()) {
			return nil, false
		}
		b.Lease = lease.ID
		bindings[name] = b
	}
	if a.lease.Owner != "" && (len(bindings) == 0 || a.splitPlan != nil && a.splitOwner != a.lease.Owner) {
		return nil, false
	}
	return bindings, true
}
func (a *Agent) layoutNoticesLocked(owner string) []layoutNotice {
	var list []layoutNotice
	for _, c := range a.layoutChanges {
		voted, participant := c.votes[owner]
		if !participant && owner != c.requester {
			continue
		}
		n := layoutNotice{ID: c.id, Connector: c.edit.Connector, Plan: c.edit.Plan, Private: c.edit.Private, State: c.state, Requester: c.requester == owner, Participant: participant, Voted: voted, Resume: c.resume[owner], Revision: c.revision, Seconds: max(0, int(time.Until(c.expires).Seconds())+1)}
		if c.state == "pending" && !voted {
			n.Choices = c.choices[owner]
		}
		for _, yes := range c.votes {
			if !yes {
				n.Remaining++
			}
		}
		for name, b := range c.before {
			if b.Owner == owner {
				n.Previous = append(n.Previous, name)
			}
		}
		slices.Sort(n.Previous)
		list = append(list, n)
	}
	slices.SortFunc(list, func(x, y layoutNotice) int { return strings.Compare(x.Connector, y.Connector) })
	return list
}
func (a *Agent) finishLayoutLocked(c *layoutChange, state string) {
	c.state = state
	for name, b := range c.before {
		b.Session = nil
		c.before[name] = b
	}
	c.expires = time.Now().Add(90 * time.Second)
	a.layoutSequence++
}
func (a *Agent) expireLayoutChangesLocked(now time.Time) {
	for parent, c := range a.layoutChanges {
		if c.state != "pending" {
			if !now.Before(c.expires) {
				delete(a.layoutChanges, parent)
				a.layoutSequence++
			}
			continue
		}
		if !now.Before(c.expires) {
			a.finishLayoutLocked(c, "expired")
			continue
		}
		current, ok := a.layoutBindingsLocked(parent)
		if !ok || !maps.Equal(c.before, current) || c.edit.Epoch != a.saved.Config.Epoch || c.edit.Revision != a.saved.Config.Revision || c.edit.Generation != a.status.Generation || !a.saved.Paired[c.requester] && a.saved.TokenHash != c.requester {
			a.finishLayoutLocked(c, "changed")
		}
	}
}

// A short reservation prevents a third PC from taking an approved user's slot
// between publishing and reconnecting. It ends on acquisition, release or timeout.
func (a *Agent) reservedForOtherLocked(connector, owner string) bool {
	for _, c := range a.layoutChanges {
		if c.state != "applied" || c.acquired[connector] || time.Now().After(c.expires) {
			continue
		}
		for who, targets := range c.resume {
			if who != owner && slices.Contains(targets, connector) {
				lease := a.leaseForOwnerLocked(who)
				if lease == nil || lease.Expired(time.Now()) {
					continue
				}
				for _, prior := range c.before {
					if prior.Owner == who && prior.Lease == lease.ID {
						return true
					}
				}
			}
		}
	}
	return false
}

func (a *Agent) restoringPanelLocked(parent string) bool {
	c := a.layoutChanges[parent]
	if c == nil || c.state != "applied" {
		return false
	}
	for _, targets := range c.resume {
		for _, target := range targets {
			if a.reservedForOtherLocked(target, "") {
				return true
			}
		}
	}
	return false
}
func (a *Agent) consumeReservationLocked(connector, owner string) {
	for _, c := range a.layoutChanges {
		if c.state == "applied" && !c.acquired[connector] && slices.Contains(c.resume[owner], connector) {
			if c.acquired == nil {
				c.acquired = map[string]bool{}
			}
			c.acquired[connector] = true
			a.layoutSequence++
		}
	}
}

func (a *Agent) proposeLayoutLocked(owner string, e configEdit) (*layoutChange, string) {
	if e.Epoch != a.saved.Config.Epoch || e.Revision != a.saved.Config.Revision || e.Generation != a.status.Generation {
		return nil, "CONFIG_CHANGED"
	}
	parent, ok := outputTarget(a.status.Displays, e.Connector, e.EDID)
	if !ok || e.Connector == "" || strings.Contains(e.Connector, "~") || e.Name != nil || e.IdleSeconds != nil || e.Clear == (e.Plan != nil) || !a.supportsSplitPlayback() {
		return nil, "INVALID_REQUEST"
	}
	if a.privateForOther(e.Connector, owner) || a.restoringPanelLocked(e.Connector) {
		return nil, "LAYOUT_IN_USE"
	}
	if pending := a.layoutChanges[e.Connector]; pending != nil && pending.state == "pending" {
		return nil, "LAYOUT_IN_USE"
	}
	bindings, ok := a.layoutBindingsLocked(e.Connector)
	if !ok || len(bindings) == 0 {
		return nil, "DISPLAY_CHANGED"
	}
	c := &layoutChange{id: configID(), state: "pending", edit: e, requester: owner, before: bindings, votes: map[string]bool{}, resume: map[string][]string{}, expires: time.Now().Add(time.Minute)}
	for _, b := range bindings {
		c.votes[b.Owner] = false
	}
	c.choices = map[string][]string{}
	if _, using := c.votes[owner]; e.Private && (len(c.votes) != 1 || !using) {
		return nil, "LAYOUT_IN_USE"
	}
	if e.Clear {
		if len(c.votes) == 1 {
			for who := range c.votes {
				c.resume[who] = []string{e.Connector}
				c.choices[who] = []string{e.Connector}
			}
		}
	} else {
		p := e.Plan
		if p.Connector != parent.Connector || p.EDID != parent.EDIDHash || len(p.Slots) < 2 {
			return nil, "INVALID_REQUEST"
		}
		preview, err := a.publishedPreview(*p, parent.Current)
		if err != nil || preview.MinimumBitrate == 0 || !preview.BudgetFits || slices.ContainsFunc(preview.Regions, func(r splitRegion) bool { return r.Selected && !r.ModeSupported }) {
			return nil, "MODE_UNSUPPORTED"
		}
		var old *splitPlan
		if layout := a.layoutForLocked(e.Connector); layout != nil {
			old = &layout.Plan
		} else if a.splitPlan != nil {
			old = a.splitPlan
		}
		// Do not grant a new connection to the requester. Only keep geometrically
		// identical cells (ratio changes preserve IDs) or map a sole full screen.
		for _, slot := range p.Slots {
			if !slot.Selected {
				continue
			}
			name := e.Connector + "~" + strconv.Itoa(slot.ID)
			if len(c.votes) == 1 {
				for who := range c.votes {
					c.choices[who] = append(c.choices[who], name)
				}
			}
			if previous, whole := bindings[e.Connector]; whole {
				if len(c.resume[previous.Owner]) < a.regionCapacity() {
					c.resume[previous.Owner] = append(c.resume[previous.Owner], name)
				}
			} else if b, found := bindings[name]; found && old != nil && sameLayoutSlot(*old, *p, slot) {
				c.resume[b.Owner] = append(c.resume[b.Owner], name)
				if len(c.votes) > 1 {
					c.choices[b.Owner] = append(c.choices[b.Owner], name)
				}
			}
		}
	}
	return c, ""
}
func sameLayoutSlot(old, next splitPlan, slot splitSlot) bool {
	return old.EDID == next.EDID && len(old.ColumnWeights) == len(next.ColumnWeights) && len(old.RowWeights) == len(next.RowWeights) && slices.ContainsFunc(old.Slots, func(v splitSlot) bool {
		return v.ID == slot.ID && v.Column == slot.Column && v.Row == slot.Row && v.Columns == slot.Columns && v.Rows == slot.Rows
	})
}

func (a *Agent) handleLayoutChangeLocked(w http.ResponseWriter, r *http.Request, owner string, e configEdit) {
	a.expireLayoutChangesLocked(time.Now())
	c := a.layoutChanges[e.Connector]
	if e.Decision == "request" {
		proposal, code := a.proposeLayoutLocked(owner, e)
		if code != "" {
			fail(w, 409, code)
			return
		}
		if a.layoutChanges == nil {
			a.layoutChanges = map[string]*layoutChange{}
		}
		a.layoutChanges[e.Connector] = proposal
		c = proposal
		a.layoutSequence++
	} else {
		if c == nil || c.id != e.ChangeID {
			fail(w, 409, "CONFIG_CHANGED")
			return
		}
		_, using := c.votes[owner]
		if !using && c.requester != owner {
			fail(w, 409, "OUTPUT_IN_USE")
			return
		}
		if c.state == "pending" {
			switch e.Decision {
			case "cancel":
				if owner != c.requester {
					fail(w, 409, "OUTPUT_IN_USE")
					return
				}
				a.finishLayoutLocked(c, "cancelled")
			case "reject", "approve":
				if !using || !a.allowControlInternalLocked(w, r, false, false, e.Decision == "reject") {
					if !using {
						fail(w, 409, "OUTPUT_IN_USE")
					}
					return
				}
				if e.Decision == "reject" {
					a.finishLayoutLocked(c, "rejected")
					break
				}
				if !c.votes[owner] {
					if e.Resume != nil {
						seen := map[string]bool{}
						for _, name := range e.Resume {
							if seen[name] || !slices.Contains(c.choices[owner], name) {
								fail(w, 409, "OUTPUT_IN_USE")
								return
							}
							seen[name] = true
						}
						if len(e.Resume) > a.regionCapacity() {
							fail(w, 409, "OUTPUT_STREAM_LIMIT")
							return
						}
						c.resume[owner] = slices.Clone(e.Resume)
					}
					c.votes[owner] = true
					a.layoutSequence++
				}
				unanimous := true
				for _, yes := range c.votes {
					unanimous = unanimous && yes
				}
				if unanimous {
					// Recheck on the same lock immediately before the durable write.
					a.expireLayoutChangesLocked(time.Now())
					if c.state != "pending" {
						break
					}
					if code := a.layoutLimitErrorLocked(c); code != "" {
						a.finishLayoutLocked(c, "capacity")
						a.notifyConfigLocked()
						fail(w, 409, code)
						return
					}
					c.state = "applying"
					if code := a.commitConfigLocked(c.requester, c.edit, c); code != "" {
						a.finishLayoutLocked(c, "failed")
						a.notifyConfigLocked()
						fail(w, 409, code)
						return
					}
				}
			default:
				fail(w, 400, "INVALID_REQUEST")
				return
			}
		}
	}
	reply(w, 200, a.clientSnapshotLocked(owner, r))
}

// The same budget covers unrelated streams and the newly selected subset. A
// proposal that cannot be resumed must fail before interrupting any display.
func (a *Agent) layoutLimitErrorLocked(c *layoutChange) string {
	_, _, kbps, pixels := a.splitLimits()
	if kbps <= 0 {
		kbps = desktopSplitBitrate
	}
	count := 0
	pixelLimit := pixels
	add := func(m Mode, rate int) {
		count++
		kbps -= max(8000, rate)
		pixels -= int64(m.Width) * int64(m.Height) * int64(splitFrameCount(m.Rate))
	}
	regions := a.publishedDisplaysLocked()
	for name, s := range a.outputs {
		if !onLayout(c.edit.Connector, name) && s != nil && s.cancel != nil && s.Profile != nil {
			add(Mode{s.Profile.Width, s.Profile.Height, float64(s.Profile.FPS)}, s.Profile.Bitrate)
			delete(regions, name)
		}
	}
	for name, d := range regions {
		if d.Parent != c.edit.Connector {
			if _, held := a.claims[name]; held || a.reservedForOtherLocked(name, "") {
				add(d.Current, 8000)
			}
		}
	}
	parent, ok := outputTarget(a.status.Displays, c.edit.Connector, c.edit.EDID)
	if !ok {
		return "DISPLAY_CHANGED"
	}
	modes := map[string]Mode{parent.Connector: parent.Current}
	if p := c.edit.Plan; p != nil {
		preview, err := a.publishedPreview(*p, parent.Current)
		if err != nil {
			return "MODE_UNSUPPORTED"
		}
		for _, r := range preview.Regions {
			if r.Selected {
				modes[parent.Connector+"~"+strconv.Itoa(r.ID)] = Mode{r.Width, r.Height, splitFrameRate(*p, parent.Current)}
			}
		}
	}
	for _, targets := range c.resume {
		for _, name := range targets {
			m, ok := modes[name]
			if !ok {
				return "DISPLAY_CHANGED"
			}
			add(m, 8000)
		}
	}
	return regionLimitError(count, a.regionCapacity(), pixelLimit-pixels, pixelLimit, kbps < 0)
}

// Called with a.mu held, after durable write. A failed write never stops a player.
func (a *Agent) completeLayoutLocked(c *layoutChange) {
	for name := range c.before {
		if s := a.outputs[name]; s != nil {
			a.stopOutputLocked(s, "")
			delete(a.outputs, name)
		}
		delete(a.claims, name)
	}
	if a.splitPlan != nil && a.splitPlan.Connector == c.edit.Connector {
		a.splitOwner = ""
		a.splitPlan = nil
	}
	a.reconcileAndroidLeasesLocked(c.resume)
	c.revision = a.saved.Config.Revision
	a.finishLayoutLocked(c, "applied")
}

func (a *Agent) reconcileAndroidLeasesLocked(resume map[string][]string) {
	if a.perOutputSharingEnabled() {
		return
	}
	published := len(a.publishedDisplaysLocked()) > 0
	if published && a.lease.Owner != "" {
		if a.leases == nil {
			a.leases = make(map[string]*controlcore.Lease)
		}
		prev := a.lease
		a.leases[a.lease.Owner] = &prev
		a.lease = controlcore.Lease{}
		if !a.hostSleepUntil.IsZero() {
			if a.hostSleeps == nil {
				a.hostSleeps = make(map[string]time.Time)
			}
			a.hostSleeps[prev.Owner] = a.hostSleepUntil
			a.hostSleepUntil = time.Time{}
		}
	} else if !published && len(a.leases) > 0 {
		// Reclaim truly idle shared leases that hold no active playback, standby sleep, claim, or approved resume.
		for owner := range a.leases {
			if len(resume[owner]) > 0 || a.ownerHasProtectedResourceLocked(owner) {
				continue
			}
			delete(a.leases, owner)
			delete(a.hostSleeps, owner)
		}
		if len(a.leases) == 1 && a.lease.Owner == "" {
			for owner, shared := range a.leases {
				if len(resume[owner]) > 0 {
					a.lease = *shared
					delete(a.leases, owner)
					if until, ok := a.hostSleeps[owner]; ok {
						a.hostSleepUntil = until
						delete(a.hostSleeps, owner)
					}
				}
			}
		}
	}
}

func (a *Agent) ownerHasProtectedResourceLocked(owner string) bool {
	for _, s := range a.outputs {
		if s != nil && s.owner == owner && (s.cancel != nil || s.covered) {
			return true
		}
	}
	for _, sl := range a.sleepingOutputs {
		if sl != nil && sl.Owner == owner {
			return true
		}
	}
	for _, cl := range a.claims {
		if cl.Owner == owner {
			return true
		}
	}
	return false
}
