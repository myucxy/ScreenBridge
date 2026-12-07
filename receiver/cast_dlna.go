package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/xml"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

func isDisallowedCastIP(ip net.IP) bool {
	if ip == nil {
		return true
	}
	if v4 := ip.To4(); v4 != nil {
		ip = v4
	}
	return ip.IsLoopback() || ip.IsUnspecified() || ip.IsMulticast() || ip.IsLinkLocalUnicast() || ip.IsLinkLocalMulticast()
}

func isLANClientIP(ip net.IP) bool {
	if ip == nil {
		return false
	}
	if v4 := ip.To4(); v4 != nil {
		ip = v4
	}
	return ip.IsPrivate() || ip.IsLinkLocalUnicast()
}

// isNonCanonicalIPv4Host detects octal/hex/integer IPv4 notations (e.g., 0x7f000001, 2130706433, 0177.0.0.1)
// that net.ParseIP rejects as hostnames but OS resolvers or FFmpeg/libcurl may interpret as loopback IPs.
func isNonCanonicalIPv4Host(host string) bool {
	if host == "" {
		return false
	}
	if _, err := strconv.ParseUint(host, 0, 64); err == nil {
		return true
	}
	parts := strings.Split(host, ".")
	if len(parts) >= 2 && len(parts) <= 4 {
		allNumeric := true
		hasLeadingZeroOrHex := false
		for _, p := range parts {
			if p == "" {
				allNumeric = false
				break
			}
			if strings.HasPrefix(p, "0x") || strings.HasPrefix(p, "0X") || (len(p) > 1 && p[0] == '0') {
				hasLeadingZeroOrHex = true
			}
			if _, err := strconv.ParseUint(p, 0, 32); err != nil {
				allNumeric = false
				break
			}
		}
		if allNumeric && (hasLeadingZeroOrHex || len(parts) < 4) {
			return true
		}
	}
	return false
}

// validateDLNAMediaURL strictly allows only safe http/https URLs for mpv playback.
func validateDLNAMediaURL(raw string) (string, error) {
	trimmed := strings.TrimSpace(raw)
	if trimmed == "" || len(trimmed) > 4096 {
		return "", fmt.Errorf("empty or overly long media URL")
	}
	if strings.HasPrefix(trimmed, "-") {
		return "", fmt.Errorf("invalid prefix in media URL")
	}
	for i := 0; i < len(trimmed); i++ {
		if trimmed[i] < 0x20 || trimmed[i] == 0x7f {
			return "", fmt.Errorf("control characters in media URL")
		}
	}
	u, err := url.Parse(trimmed)
	if err != nil {
		return "", err
	}
	scheme := strings.ToLower(u.Scheme)
	if scheme != "http" && scheme != "https" {
		return "", fmt.Errorf("unsupported scheme %q", u.Scheme)
	}
	if u.Host == "" {
		return "", fmt.Errorf("missing host")
	}
	host := strings.ToLower(strings.TrimSuffix(u.Hostname(), "."))
	if host == "" || host == "localhost" || strings.HasSuffix(host, ".localhost") {
		return "", fmt.Errorf("loopback host rejected")
	}
	if isNonCanonicalIPv4Host(host) {
		return "", fmt.Errorf("non-canonical numeric host rejected")
	}
	if ip := net.ParseIP(host); ip != nil {
		if isDisallowedCastIP(ip) {
			return "", fmt.Errorf("loopback, link-local, or special IP rejected")
		}
	}
	if u.Port() == "47995" {
		return "", fmt.Errorf("receiver control port rejected")
	}
	return u.String(), nil
}

// validateDLNAMediaURLResolved performs validateDLNAMediaURL plus DNS resolution checks to prevent
// DNS rebinding / nip.io / localtest.me SSRF against loopback or link-local endpoints.
func validateDLNAMediaURLResolved(ctx context.Context, raw string) (string, error) {
	safeURL, err := validateDLNAMediaURL(raw)
	if err != nil {
		return "", err
	}
	u, err := url.Parse(safeURL)
	if err != nil {
		return "", err
	}
	host := u.Hostname()
	if net.ParseIP(host) != nil {
		return safeURL, nil
	}
	resolveCtx, cancel := context.WithTimeout(ctx, 2*time.Second)
	defer cancel()
	addrs, err := net.DefaultResolver.LookupIPAddr(resolveCtx, host)
	if err != nil || len(addrs) == 0 {
		return "", fmt.Errorf("host resolution failed")
	}
	for _, a := range addrs {
		if isDisallowedCastIP(a.IP) {
			return "", fmt.Errorf("resolved IP %s rejected", a.IP)
		}
	}
	return safeURL, nil
}

// extractXMLElement parses XML/SOAP payloads properly (supporting CDATA, entities, and namespace prefixes)
// and returns the text content of the first element whose local name matches localName (case-insensitively).
func extractXMLElement(doc, localName string) (string, bool) {
	dec := xml.NewDecoder(strings.NewReader(doc))
	dec.Strict = false
	for {
		tok, err := dec.Token()
		if err != nil {
			return "", false
		}
		se, ok := tok.(xml.StartElement)
		if !ok {
			continue
		}
		if strings.EqualFold(se.Name.Local, localName) {
			var content string
			if err := dec.DecodeElement(&content, &se); err != nil {
				return "", false
			}
			return content, true
		}
	}
}

func truncateRunes(s string, max int) string {
	runes := []rune(s)
	if len(runes) <= max {
		return s
	}
	return string(runes[:max])
}

type dlnaRenderer struct {
	agent   *Agent
	manager *castManager
	mpvPath string
	udn     string

	ctx    context.Context
	cancel context.CancelFunc

	httpListener net.Listener
	httpServer   *http.Server
	httpPort     int

	playMu sync.Mutex
	ipcSeq atomic.Uint64

	mu           sync.Mutex
	available    bool
	target       Display
	friendlyName string
	currentURI   string
	currentTitle string
	state        string // "STOPPED", "PLAYING", "PAUSED_PLAYBACK"
	volume       int
	muted        bool

	proc    *exec.Cmd
	procEnd chan struct{}
	ipcPath string
}

func newDLNARenderer(a *Agent, cm *castManager, mpvPath string) *dlnaRenderer {
	sum := sha256.Sum256([]byte("screenbridge-dlna:" + a.saved.DeviceID))
	h := hex.EncodeToString(sum[:16])
	udn := fmt.Sprintf("uuid:%s-%s-%s-%s-%s", h[0:8], h[8:12], h[12:16], h[16:20], h[20:32])

	ln, err := net.Listen("tcp4", ":0")
	if err != nil {
		log.Printf("dlna http listen: %v", err)
		return nil
	}
	port := ln.Addr().(*net.TCPAddr).Port
	ctx, cancel := context.WithCancel(context.Background())

	r := &dlnaRenderer{
		agent:        a,
		manager:      cm,
		mpvPath:      mpvPath,
		udn:          udn,
		ctx:          ctx,
		cancel:       cancel,
		httpListener: ln,
		httpPort:     port,
		friendlyName: "ScreenBridge",
		state:        "STOPPED",
		volume:       80,
	}
	mux := http.NewServeMux()
	mux.HandleFunc("/description.xml", r.handleDescription)
	mux.HandleFunc("/avtransport.xml", r.handleAVTransportSCPD)
	mux.HandleFunc("/rendering.xml", r.handleRenderingSCPD)
	mux.HandleFunc("/upnp/control/avtransport", r.handleAVTransportControl)
	mux.HandleFunc("/upnp/control/rendering", r.handleRenderingControl)
	r.httpServer = &http.Server{
		Handler:           mux,
		ReadHeaderTimeout: 5 * time.Second,
		ReadTimeout:       10 * time.Second,
		WriteTimeout:      10 * time.Second,
		MaxHeaderBytes:    8192,
	}
	go func() { _ = r.httpServer.Serve(ln) }()
	go r.ssdpLoop()
	return r
}

func (r *dlnaRenderer) setAvailable(avail bool, target Display, friendlyName string) {
	if r == nil {
		return
	}
	r.mu.Lock()
	wasAvailable := r.available
	oldName := r.friendlyName
	r.available = avail
	r.target = target
	if friendlyName != "" {
		r.friendlyName = friendlyName
	}
	newName := r.friendlyName
	r.mu.Unlock()

	if !avail && wasAvailable {
		r.stopPlayback()
		r.sendSSDPNotify("ssdp:byebye")
	} else if avail && (!wasAvailable || newName != oldName) {
		r.sendSSDPNotify("ssdp:alive")
	}
}

func (r *dlnaRenderer) shutdown() {
	if r == nil {
		return
	}
	r.stopPlayback()
	r.sendSSDPNotify("ssdp:byebye")
	r.cancel()
	shutdownCtx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	_ = r.httpServer.Shutdown(shutdownCtx)
}

func (r *dlnaRenderer) locationURL() string {
	ip := preferredLANIPv4()
	if ip == "" {
		return ""
	}
	return fmt.Sprintf("http://%s:%d/description.xml", ip, r.httpPort)
}

func preferredLANIPv4() string {
	ifaces, err := net.Interfaces()
	if err != nil {
		return ""
	}
	for _, iface := range ifaces {
		if iface.Flags&net.FlagUp == 0 || iface.Flags&net.FlagLoopback != 0 {
			continue
		}
		addrs, err := iface.Addrs()
		if err != nil {
			continue
		}
		for _, addr := range addrs {
			ipNet, ok := addr.(*net.IPNet)
			if !ok {
				continue
			}
			ip4 := ipNet.IP.To4()
			if ip4 == nil || ip4.IsLoopback() || ip4.IsLinkLocalUnicast() {
				continue
			}
			return ip4.String()
		}
	}
	return ""
}

func (r *dlnaRenderer) ssdpLoop() {
	addr, err := net.ResolveUDPAddr("udp4", "239.255.255.250:1900")
	if err != nil {
		return
	}
	conn, err := net.ListenMulticastUDP("udp4", nil, addr)
	if err != nil {
		log.Printf("dlna ssdp multicast: %v", err)
		return
	}
	defer conn.Close()
	go func() {
		<-r.ctx.Done()
		_ = conn.Close()
	}()

	go func() {
		ticker := time.NewTicker(30 * time.Second)
		defer ticker.Stop()
		for {
			select {
			case <-r.ctx.Done():
				return
			case <-ticker.C:
				r.mu.Lock()
				avail := r.available
				r.mu.Unlock()
				if avail {
					r.sendSSDPNotify("ssdp:alive")
				}
			}
		}
	}()

	buf := make([]byte, 2048)
	lastByIP := make(map[string]time.Time)
	windowStart := time.Now()
	windowCount := 0
	for {
		n, remote, err := conn.ReadFromUDP(buf)
		if err != nil {
			if r.ctx.Err() != nil {
				return
			}
			continue
		}
		if remote == nil || !isLANClientIP(remote.IP) {
			continue
		}
		r.mu.Lock()
		avail := r.available
		r.mu.Unlock()
		if !avail {
			continue
		}
		msg := string(buf[:n])
		if !strings.HasPrefix(msg, "M-SEARCH ") {
			continue
		}
		st := extractHeader(msg, "ST")
		if st == "" {
			continue
		}
		now := time.Now()
		if now.Sub(windowStart) >= time.Second {
			windowStart = now
			windowCount = 0
			if len(lastByIP) > 64 {
				clear(lastByIP)
			}
		}
		if windowCount >= 20 {
			continue
		}
		ipKey := remote.IP.String()
		if now.Sub(lastByIP[ipKey]) < 500*time.Millisecond {
			continue
		}
		lastByIP[ipKey] = now
		windowCount++
		r.respondMSearch(remote, st)
	}
}

func extractHeader(msg, name string) string {
	prefix := strings.ToLower(name) + ":"
	for _, line := range strings.Split(msg, "\n") {
		trimmed := strings.TrimSpace(line)
		if strings.HasPrefix(strings.ToLower(trimmed), prefix) {
			return strings.TrimSpace(trimmed[len(prefix):])
		}
	}
	return ""
}

func (r *dlnaRenderer) ssdpTypes() []string {
	return []string{
		"upnp:rootdevice",
		r.udn,
		"urn:schemas-upnp-org:device:MediaRenderer:1",
		"urn:schemas-upnp-org:service:AVTransport:1",
		"urn:schemas-upnp-org:service:RenderingControl:1",
	}
}

func (r *dlnaRenderer) respondMSearch(remote *net.UDPAddr, st string) {
	loc := r.locationURL()
	if loc == "" {
		return
	}
	var targets []string
	if st == "ssdp:all" {
		targets = r.ssdpTypes()
	} else {
		for _, t := range r.ssdpTypes() {
			if strings.EqualFold(st, t) {
				targets = append(targets, t)
			}
		}
	}
	if len(targets) == 0 {
		return
	}
	conn, err := net.DialUDP("udp4", nil, remote)
	if err != nil {
		return
	}
	defer conn.Close()
	date := time.Now().UTC().Format(http.TimeFormat)
	for _, t := range targets {
		usn := r.udn
		if t != r.udn {
			usn = r.udn + "::" + t
		}
		resp := fmt.Sprintf(
			"HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=120\r\nDATE: %s\r\nEXT:\r\nLOCATION: %s\r\nSERVER: Linux/6.12 UPnP/1.0 ScreenBridge/1.0\r\nST: %s\r\nUSN: %s\r\n\r\n",
			date, loc, t, usn)
		_, _ = conn.Write([]byte(resp))
	}
}

func (r *dlnaRenderer) sendSSDPNotify(nts string) {
	loc := r.locationURL()
	if loc == "" && nts == "ssdp:alive" {
		return
	}
	dst, err := net.ResolveUDPAddr("udp4", "239.255.255.250:1900")
	if err != nil {
		return
	}
	conn, err := net.DialUDP("udp4", nil, dst)
	if err != nil {
		return
	}
	defer conn.Close()
	for _, t := range r.ssdpTypes() {
		usn := r.udn
		if t != r.udn {
			usn = r.udn + "::" + t
		}
		var msg string
		if nts == "ssdp:alive" {
			msg = fmt.Sprintf(
				"NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nCACHE-CONTROL: max-age=120\r\nLOCATION: %s\r\nNT: %s\r\nNTS: ssdp:alive\r\nSERVER: Linux/6.12 UPnP/1.0 ScreenBridge/1.0\r\nUSN: %s\r\n\r\n",
				loc, t, usn)
		} else {
			msg = fmt.Sprintf(
				"NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nNT: %s\r\nNTS: ssdp:byebye\r\nUSN: %s\r\n\r\n",
				t, usn)
		}
		_, _ = conn.Write([]byte(msg))
	}
}

func (r *dlnaRenderer) handleDescription(w http.ResponseWriter, req *http.Request) {
	r.mu.Lock()
	name := r.friendlyName
	r.mu.Unlock()
	w.Header().Set("Content-Type", "text/xml; charset=utf-8")
	var b strings.Builder
	_ = xml.EscapeText(&b, []byte(name))
	_, _ = fmt.Fprintf(w, `<?xml version="1.0" encoding="utf-8"?>
<root xmlns="urn:schemas-upnp-org:device-1-0">
  <specVersion><major>1</major><minor>0</minor></specVersion>
  <device>
    <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
    <friendlyName>%s</friendlyName>
    <manufacturer>ScreenBridge</manufacturer>
    <modelName>ScreenBridge Receiver</modelName>
    <modelNumber>1.0</modelNumber>
    <UDN>%s</UDN>
    <serviceList>
      <service>
        <serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
        <serviceId>urn:upnp-org:serviceId:AVTransport</serviceId>
        <SCPDURL>/avtransport.xml</SCPDURL>
        <controlURL>/upnp/control/avtransport</controlURL>
        <eventSubURL>/upnp/event/avtransport</eventSubURL>
      </service>
      <service>
        <serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>
        <serviceId>urn:upnp-org:serviceId:RenderingControl</serviceId>
        <SCPDURL>/rendering.xml</SCPDURL>
        <controlURL>/upnp/control/rendering</controlURL>
        <eventSubURL>/upnp/event/rendering</eventSubURL>
      </service>
    </serviceList>
  </device>
</root>`, b.String(), r.udn)
}

func (r *dlnaRenderer) handleAVTransportSCPD(w http.ResponseWriter, _ *http.Request) {
	w.Header().Set("Content-Type", "text/xml; charset=utf-8")
	_, _ = io.WriteString(w, `<?xml version="1.0" encoding="utf-8"?>
<scpd xmlns="urn:schemas-upnp-org:service-1-0">
  <specVersion><major>1</major><minor>0</minor></specVersion>
  <actionList>
    <action><name>SetAVTransportURI</name></action>
    <action><name>Play</name></action>
    <action><name>Pause</name></action>
    <action><name>Stop</name></action>
    <action><name>GetTransportInfo</name></action>
    <action><name>GetPositionInfo</name></action>
    <action><name>GetMediaInfo</name></action>
  </actionList>
</scpd>`)
}

func (r *dlnaRenderer) handleRenderingSCPD(w http.ResponseWriter, _ *http.Request) {
	w.Header().Set("Content-Type", "text/xml; charset=utf-8")
	_, _ = io.WriteString(w, `<?xml version="1.0" encoding="utf-8"?>
<scpd xmlns="urn:schemas-upnp-org:service-1-0">
  <specVersion><major>1</major><minor>0</minor></specVersion>
  <actionList>
    <action><name>GetVolume</name></action>
    <action><name>SetVolume</name></action>
    <action><name>GetMute</name></action>
    <action><name>SetMute</name></action>
  </actionList>
</scpd>`)
}

func (r *dlnaRenderer) handleAVTransportControl(w http.ResponseWriter, req *http.Request) {
	if req.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	bodyBytes, err := io.ReadAll(io.LimitReader(req.Body, 64*1024))
	if err != nil {
		http.Error(w, "bad request", http.StatusBadRequest)
		return
	}
	body := string(bodyBytes)
	action := strings.Trim(req.Header.Get("SOAPACTION"), `"`)
	if idx := strings.LastIndex(action, "#"); idx >= 0 {
		action = action[idx+1:]
	}
	switch action {
	case "SetAVTransportURI":
		rawURI, ok := extractXMLElement(body, "CurrentURI")
		if !ok {
			writeSOAPFault(w, 402, "Invalid Args")
			return
		}
		mediaURL, err := validateDLNAMediaURLResolved(req.Context(), rawURI)
		if err != nil {
			writeSOAPFault(w, 716, "Resource not found")
			return
		}
		title := "DLNA"
		if meta, ok := extractXMLElement(body, "CurrentURIMetaData"); ok {
			if t, ok := extractXMLElement(meta, "title"); ok {
				if trimmed := strings.TrimSpace(t); trimmed != "" {
					title = truncateRunes(trimmed, 80)
				}
			}
		}
		r.mu.Lock()
		avail := r.available
		if avail {
			r.currentURI = mediaURL
			r.currentTitle = title
		}
		r.mu.Unlock()
		if !avail {
			writeSOAPFault(w, 701, "Transition not available")
			return
		}
		writeSOAPOK(w, "urn:schemas-upnp-org:service:AVTransport:1", "SetAVTransportURI", "")

	case "Play":
		r.mu.Lock()
		avail := r.available
		target := r.target
		uri := r.currentURI
		title := r.currentTitle
		paused := r.state == "PAUSED_PLAYBACK" && r.proc != nil
		ipc := r.ipcPath
		r.mu.Unlock()
		if !avail || uri == "" {
			writeSOAPFault(w, 701, "Transition not available")
			return
		}
		if paused && ipc != "" {
			r.sendMPVCommand(ipc, `{"command":["set_property","pause",false]}`)
			r.mu.Lock()
			r.state = "PLAYING"
			r.mu.Unlock()
			writeSOAPOK(w, "urn:schemas-upnp-org:service:AVTransport:1", "Play", "")
			return
		}
		if !r.startPlayback(req.Context(), target, uri, title) {
			writeSOAPFault(w, 701, "Transition not available")
			return
		}
		writeSOAPOK(w, "urn:schemas-upnp-org:service:AVTransport:1", "Play", "")

	case "Pause":
		r.mu.Lock()
		ipc := r.ipcPath
		if r.proc != nil {
			r.state = "PAUSED_PLAYBACK"
		}
		r.mu.Unlock()
		if ipc != "" {
			r.sendMPVCommand(ipc, `{"command":["set_property","pause",true]}`)
		}
		writeSOAPOK(w, "urn:schemas-upnp-org:service:AVTransport:1", "Pause", "")

	case "Stop":
		r.stopPlayback()
		writeSOAPOK(w, "urn:schemas-upnp-org:service:AVTransport:1", "Stop", "")

	case "GetTransportInfo":
		r.mu.Lock()
		st := r.state
		r.mu.Unlock()
		writeSOAPOK(w, "urn:schemas-upnp-org:service:AVTransport:1", "GetTransportInfo",
			fmt.Sprintf("<CurrentTransportState>%s</CurrentTransportState><CurrentTransportStatus>OK</CurrentTransportStatus><CurrentSpeed>1</CurrentSpeed>", st))

	case "GetPositionInfo":
		r.mu.Lock()
		uri := r.currentURI
		r.mu.Unlock()
		var esc strings.Builder
		_ = xml.EscapeText(&esc, []byte(uri))
		writeSOAPOK(w, "urn:schemas-upnp-org:service:AVTransport:1", "GetPositionInfo",
			fmt.Sprintf("<Track>1</Track><TrackDuration>00:00:00</TrackDuration><TrackMetaData></TrackMetaData><TrackURI>%s</TrackURI><RelTime>00:00:00</RelTime><AbsTime>00:00:00</AbsTime><RelCount>0</RelCount><AbsCount>0</AbsCount>", esc.String()))

	case "GetMediaInfo":
		r.mu.Lock()
		uri := r.currentURI
		r.mu.Unlock()
		var esc strings.Builder
		_ = xml.EscapeText(&esc, []byte(uri))
		writeSOAPOK(w, "urn:schemas-upnp-org:service:AVTransport:1", "GetMediaInfo",
			fmt.Sprintf("<NrTracks>1</NrTracks><MediaDuration>00:00:00</MediaDuration><CurrentURI>%s</CurrentURI><CurrentURIMetaData></CurrentURIMetaData><NextURI></NextURI><NextURIMetaData></NextURIMetaData><PlayMedium>NETWORK</PlayMedium><RecordMedium>NOT_IMPLEMENTED</RecordMedium><WriteStatus>NOT_IMPLEMENTED</WriteStatus>", esc.String()))

	default:
		writeSOAPFault(w, 401, "Invalid Action")
	}
}

func (r *dlnaRenderer) handleRenderingControl(w http.ResponseWriter, req *http.Request) {
	if req.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	bodyBytes, err := io.ReadAll(io.LimitReader(req.Body, 16*1024))
	if err != nil {
		http.Error(w, "bad request", http.StatusBadRequest)
		return
	}
	body := string(bodyBytes)
	action := strings.Trim(req.Header.Get("SOAPACTION"), `"`)
	if idx := strings.LastIndex(action, "#"); idx >= 0 {
		action = action[idx+1:]
	}
	switch action {
	case "GetVolume":
		r.mu.Lock()
		vol := r.volume
		r.mu.Unlock()
		writeSOAPOK(w, "urn:schemas-upnp-org:service:RenderingControl:1", "GetVolume", fmt.Sprintf("<CurrentVolume>%d</CurrentVolume>", vol))
	case "SetVolume":
		if raw, ok := extractXMLElement(body, "DesiredVolume"); ok {
			if v, err := strconv.Atoi(strings.TrimSpace(raw)); err == nil && v >= 0 && v <= 100 {
				r.mu.Lock()
				r.volume = v
				ipc := r.ipcPath
				r.mu.Unlock()
				if ipc != "" {
					r.sendMPVCommand(ipc, fmt.Sprintf(`{"command":["set_property","volume",%d]}`, v))
				}
			}
		}
		writeSOAPOK(w, "urn:schemas-upnp-org:service:RenderingControl:1", "SetVolume", "")
	case "GetMute":
		r.mu.Lock()
		muted := 0
		if r.muted {
			muted = 1
		}
		r.mu.Unlock()
		writeSOAPOK(w, "urn:schemas-upnp-org:service:RenderingControl:1", "GetMute", fmt.Sprintf("<CurrentMute>%d</CurrentMute>", muted))
	case "SetMute":
		if raw, ok := extractXMLElement(body, "DesiredMute"); ok {
			trimmed := strings.TrimSpace(raw)
			if trimmed == "1" || trimmed == "0" || strings.EqualFold(trimmed, "true") || strings.EqualFold(trimmed, "false") {
				muted := trimmed == "1" || strings.EqualFold(trimmed, "true")
				r.mu.Lock()
				r.muted = muted
				ipc := r.ipcPath
				r.mu.Unlock()
				if ipc != "" {
					r.sendMPVCommand(ipc, fmt.Sprintf(`{"command":["set_property","mute",%v]}`, muted))
				}
			}
		}
		writeSOAPOK(w, "urn:schemas-upnp-org:service:RenderingControl:1", "SetMute", "")
	default:
		writeSOAPFault(w, 401, "Invalid Action")
	}
}

func (r *dlnaRenderer) startPlayback(reqCtx context.Context, target Display, mediaURL, title string) bool {
	r.playMu.Lock()
	defer r.playMu.Unlock()

	safeURL, err := validateDLNAMediaURLResolved(reqCtx, mediaURL)
	if err != nil {
		return false
	}

	// Atomically verify target display is still idle (not extending Windows and not AirPlay active).
	if !r.agent.tryBeginExternalCast(&CastStatus{
		Protocol:  "dlna",
		Connector: target.Connector,
		State:     "active",
		Title:     title,
		StartedAt: time.Now().Unix(),
	}) {
		return false
	}
	r.stopMPVOnlyLocked()

	// Note active target and request coalesced reconcile to pause AirPlay while DLNA plays.
	if r.manager != nil {
		r.manager.noteActiveTarget(target)
		r.manager.requestReconcile()
	}

	seq := r.ipcSeq.Add(1)
	ipcPath := filepath.Join(r.agent.stateDir, fmt.Sprintf("dlna-mpv-%d.sock", seq))
	_ = os.Remove(ipcPath)
	geom := fmt.Sprintf("%dx%d+%d+%d", target.Current.Width, target.Current.Height, target.X, target.Y)

	r.mu.Lock()
	vol := r.volume
	muted := r.muted
	r.mu.Unlock()

	args := []string{
		"--no-terminal",
		"--no-config",
		"--ytdl=no",
		"--load-scripts=no",
		"--load-auto-profiles=no",
		"--demuxer-lavf-o=protocol_whitelist=http,https,tcp,tls,crypto",
		"--hwdec=vaapi",
		"--vo=gpu",
		"--no-border",
		"--ontop",
		"--force-window=immediate",
		"--geometry=" + geom,
		"--volume=" + strconv.Itoa(vol),
		"--input-ipc-server=" + ipcPath,
	}
	if muted {
		args = append(args, "--mute=yes")
	}
	args = append(args, "--", safeURL)

	cmd := exec.CommandContext(r.ctx, r.mpvPath, args...)
	cmd.Env = append(os.Environ(), "LC_ALL=C.UTF-8")
	cmd.Env = append(cmd.Env, r.agent.effectiveHardwareProfile().EnvVars()...)
	configureChildProcess(cmd)
	cmd.WaitDelay = 3 * time.Second
	if err := cmd.Start(); err != nil {
		log.Printf("dlna mpv start: %v", err)
		r.agent.clearExternalCast("dlna")
		return false
	}
	done := make(chan struct{})
	r.mu.Lock()
	r.proc = cmd
	r.procEnd = done
	r.ipcPath = ipcPath
	r.state = "PLAYING"
	r.mu.Unlock()

	go func() {
		_ = cmd.Wait()
		_ = os.Remove(ipcPath)
		close(done)
		wasCurrent := false
		r.mu.Lock()
		if r.proc == cmd {
			wasCurrent = true
			r.proc = nil
			r.procEnd = nil
			r.ipcPath = ""
			r.state = "STOPPED"
		}
		r.mu.Unlock()
		if wasCurrent {
			r.agent.clearExternalCast("dlna")
		}
	}()
	return true
}

func (r *dlnaRenderer) stopMPVOnlyLocked() {
	r.mu.Lock()
	proc := r.proc
	done := r.procEnd
	ipc := r.ipcPath
	r.proc = nil
	r.procEnd = nil
	r.ipcPath = ""
	r.state = "STOPPED"
	r.mu.Unlock()

	if ipc != "" {
		r.sendMPVCommand(ipc, `{"command":["quit"]}`)
	}
	if proc != nil && proc.Process != nil {
		select {
		case <-done:
		case <-time.After(1200 * time.Millisecond):
			_ = proc.Process.Kill()
			<-done
		}
	}
	if ipc != "" {
		_ = os.Remove(ipc)
	}
}

func (r *dlnaRenderer) stopPlayback() {
	if r == nil {
		return
	}
	r.playMu.Lock()
	r.stopMPVOnlyLocked()
	r.playMu.Unlock()
	r.agent.clearExternalCast("dlna")
}

func (r *dlnaRenderer) sendMPVCommand(ipcPath, jsonCmd string) {
	conn, err := net.DialTimeout("unix", ipcPath, 500*time.Millisecond)
	if err != nil {
		return
	}
	defer conn.Close()
	_ = conn.SetWriteDeadline(time.Now().Add(500 * time.Millisecond))
	_, _ = conn.Write([]byte(jsonCmd + "\n"))
}

func writeSOAPOK(w http.ResponseWriter, serviceType, action, inner string) {
	w.Header().Set("Content-Type", "text/xml; charset=utf-8")
	_, _ = fmt.Fprintf(w, `<?xml version="1.0" encoding="utf-8"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:%sResponse xmlns:u="%s">%s</u:%sResponse></s:Body></s:Envelope>`,
		action, serviceType, inner, action)
}

func writeSOAPFault(w http.ResponseWriter, code int, desc string) {
	w.Header().Set("Content-Type", "text/xml; charset=utf-8")
	w.WriteHeader(http.StatusInternalServerError)
	_, _ = fmt.Fprintf(w, `<?xml version="1.0" encoding="utf-8"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail><UPnPError xmlns="urn:schemas-upnp-org:control-1-0"><errorCode>%d</errorCode><errorDescription>%s</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>`,
		code, desc)
}
