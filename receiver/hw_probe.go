package main

import (
	"context"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"slices"
	"strings"
	"time"
)

// Software decoding has no hardware queue to absorb bursts. Keep its existing
// aggregate safety budget separate from the X11 driver and codec selection.
const softwareDecodePixelLimit int64 = 1920 * 1080 * 60

// HardwareProfile describes the auto-probed video decode capabilities of a Debian/Linux receiver.
type HardwareProfile struct {
	Vendor          string   `json:"vendor"`
	VAAPIDriver     string   `json:"vaapi_driver,omitempty"`
	Codecs          []string `json:"codecs"`
	HardwareDecode  bool     `json:"hardware_decode"`
	MaxBitrateKbps  int      `json:"max_bitrate_kbps"`
	Model           string   `json:"model,omitempty"`
	LegacyIntelXorg bool     `json:"legacy_intel_xorg,omitempty"`
}

func defaultLinuxHardwareProfile() HardwareProfile {
	return HardwareProfile{
		Vendor:         "unknown",
		VAAPIDriver:    "i965",
		Codecs:         []string{"H.264"},
		HardwareDecode: true,
		MaxBitrateKbps: 32000,
	}
}

func (h HardwareProfile) HasCodec(codec string) bool {
	for _, c := range h.Codecs {
		if strings.EqualFold(c, codec) {
			return true
		}
	}
	return false
}

// EnvVars returns graphics / VA-API environment overrides tailored to the probed hardware.
func (h HardwareProfile) EnvVars() []string {
	env := []string{}
	if h.VAAPIDriver != "" {
		env = append(env, "LIBVA_DRIVER_NAME="+h.VAAPIDriver)
	}
	if h.VAAPIDriver == "i965" || h.LegacyIntelXorg {
		env = append(env, "LIBGL_KOPPER_DISABLE=true")
	}
	return env
}

// parseVAInfoCodecs extracts supported hardware video decode codecs from `vainfo` output.
func parseVAInfoCodecs(output string) []string {
	var hasH264, hasHEVC, hasAV1 bool
	for _, raw := range strings.Split(output, "\n") {
		line := strings.TrimSpace(raw)
		if !strings.Contains(line, "VAEntrypointVLD") {
			continue
		}
		switch {
		case strings.Contains(line, "VAProfileH264"):
			hasH264 = true
		case strings.Contains(line, "VAProfileHEVCMain"):
			hasHEVC = true
		case strings.Contains(line, "VAProfileAV1Profile0"):
			hasAV1 = true
		}
	}
	codecs := make([]string, 0, 3)
	if hasH264 {
		codecs = append(codecs, "H.264")
	}
	if hasHEVC {
		codecs = append(codecs, "HEVC")
	}
	if hasAV1 {
		codecs = append(codecs, "AV1")
	}
	return codecs
}

func isCherryViewOrWyse3040(pciDevices []string, dmiProduct string) bool {
	lowerModel := strings.ToLower(dmiProduct)
	if strings.Contains(lowerModel, "wyse 3040") {
		return true
	}
	for _, dev := range pciDevices {
		// Intel Atom x5-Z8350 CherryView / Braswell PCI IDs (8086:22b0..22b3) and BayTrail (8086:0f31)
		switch strings.ToLower(strings.TrimSpace(dev)) {
		case "0x8086:0x22b0", "0x8086:0x22b1", "0x8086:0x22b2", "0x8086:0x22b3", "0x8086:0x0f31":
			return true
		}
	}
	return false
}

func detectGPUVendor(pciDevices []string) string {
	for _, dev := range pciDevices {
		lower := strings.ToLower(strings.TrimSpace(dev))
		switch {
		case strings.HasPrefix(lower, "0x8086:"):
			return "intel"
		case strings.HasPrefix(lower, "0x1002:"):
			return "amd"
		case strings.HasPrefix(lower, "0x10de:"):
			return "nvidia"
		}
	}
	return "unknown"
}

// probeHardwareWithRunner runs pure hardware classification using an injected vainfo runner for deterministic tests.
func probeHardwareWithRunner(
	pciDevices []string,
	dmiProduct string,
	envOverride string,
	runVAInfo func(driver string) (string, error),
) HardwareProfile {
	model := strings.TrimSpace(dmiProduct)
	vendor := detectGPUVendor(pciDevices)
	legacyWyse := isCherryViewOrWyse3040(pciDevices, model)

	// Select i965 on CherryView, but verify H.264 VLD before advertising
	// hardware decoding. Respect overrides and probe each driver at most once.
	var candidates []string
	switch {
	case legacyWyse:
		vendor = "intel"
		candidates = []string{"i965"}
	case vendor == "intel":
		candidates = []string{"iHD", "i965", ""}
	case vendor == "amd":
		candidates = []string{"radeonsi", ""}
	case vendor == "nvidia":
		candidates = []string{"", "nvidia"}
	default:
		candidates = []string{"", "iHD", "radeonsi", "i965"}
	}
	if override := strings.TrimSpace(envOverride); override != "" {
		if strings.EqualFold(override, "software") || strings.EqualFold(override, "none") {
			candidates = nil
		} else {
			candidates = append([]string{override}, slices.DeleteFunc(candidates, func(d string) bool { return d == override })...)
		}
	}

	for _, driver := range candidates {
		out, err := runVAInfo(driver)
		if err != nil {
			continue
		}
		codecs := parseVAInfoCodecs(out)
		if len(codecs) == 0 {
			continue
		}
		resolvedDriver := driver
		if resolvedDriver == "" {
			resolvedDriver = inferVAAPIDriverFromOutput(out)
		}
		maxBr := 80000
		if legacyWyse || resolvedDriver == "i965" {
			// Legacy i965 (Gen7/Gen8) stays locked to H.264 and 32 Mbps.
			if !slices.Contains(codecs, "H.264") {
				continue
			}
			codecs = []string{"H.264"}
			maxBr = 32000
		}
		return HardwareProfile{
			Vendor:          vendor,
			VAAPIDriver:     resolvedDriver,
			Codecs:          codecs,
			HardwareDecode:  true,
			MaxBitrateKbps:  maxBr,
			Model:           model,
			LegacyIntelXorg: legacyWyse,
		}
	}

	// Graceful software fallback when no working VA-API hardware decoder is available.
	return HardwareProfile{
		Vendor:          vendor,
		VAAPIDriver:     "",
		Codecs:          []string{"H.264"},
		HardwareDecode:  false,
		MaxBitrateKbps:  20000,
		Model:           model,
		LegacyIntelXorg: legacyWyse,
	}
}

func inferVAAPIDriverFromOutput(output string) string {
	lower := strings.ToLower(output)
	switch {
	case strings.Contains(lower, "ihd"):
		return "iHD"
	case strings.Contains(lower, "radeonsi") || strings.Contains(lower, "gallium"):
		return "radeonsi"
	case strings.Contains(lower, "i965"):
		return "i965"
	default:
		return ""
	}
}

func readLinuxPCIGPUs() []string {
	matches, _ := filepath.Glob("/sys/class/drm/card[0-9]*/device/vendor")
	slices.Sort(matches)
	var devices []string
	for _, vendorPath := range matches {
		vb, err := os.ReadFile(vendorPath)
		if err != nil {
			continue
		}
		db, err := os.ReadFile(filepath.Join(filepath.Dir(vendorPath), "device"))
		if err != nil {
			continue
		}
		v := strings.TrimSpace(string(vb))
		d := strings.TrimSpace(string(db))
		if v != "" && d != "" {
			devices = append(devices, v+":"+d)
		}
	}
	return devices
}

func readLinuxDMIProduct() string {
	for _, p := range []string{"/sys/class/dmi/id/product_name", "/sys/class/dmi/id/board_name"} {
		b, err := os.ReadFile(p)
		if err == nil {
			s := strings.TrimSpace(string(b))
			if s != "" && !strings.EqualFold(s, "to be filled by o.e.m.") && !strings.EqualFold(s, "default string") {
				return s
			}
		}
	}
	return ""
}

func findRenderNodes() []string {
	matches, _ := filepath.Glob("/dev/dri/renderD*")
	slices.Sort(matches)
	if len(matches) > 0 {
		return matches
	}
	return []string{"/dev/dri/renderD128"}
}

func probeLinuxHardware() HardwareProfile {
	if runtime.GOOS != "linux" {
		return defaultLinuxHardwareProfile()
	}
	envOverride := os.Getenv("SCREENBRIDGE_VAAPI_DRIVER")
	if envOverride == "" {
		envOverride = os.Getenv("LIBVA_DRIVER_NAME")
	}
	nodes := findRenderNodes()
	runner := func(driver string) (string, error) {
		var lastOut string
		var lastErr error
		for _, renderNode := range nodes {
			ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
			cmd := exec.CommandContext(ctx, "vainfo", "--display", "drm", "--device", renderNode)
			env := append([]string{}, os.Environ()...)
			env = append(env, "LC_ALL=C")
			if driver != "" {
				env = append(env, "LIBVA_DRIVER_NAME="+driver)
			}
			cmd.Env = env
			out, err := cmd.CombinedOutput()
			cancel()
			if err == nil && len(parseVAInfoCodecs(string(out))) > 0 {
				return string(out), nil
			}
			lastOut, lastErr = string(out), err
		}
		return lastOut, lastErr
	}
	return probeHardwareWithRunner(readLinuxPCIGPUs(), readLinuxDMIProduct(), envOverride, runner)
}

func hasReceiverIdentityFiles(dir string) bool {
	for _, name := range []string{"agent.json", "tls.crt", "settings.json"} {
		if info, err := os.Stat(filepath.Join(dir, name)); err == nil && info.Mode().IsRegular() && info.Size() > 0 {
			return true
		}
	}
	return false
}

func resolveReceiverDirs(configRoot, dataRoot string) (stateDir, dataDir string) {
	newState := filepath.Join(configRoot, "screenbridge-receiver")
	newData := filepath.Join(dataRoot, "screenbridge-receiver")
	legacyState := filepath.Join(configRoot, "wyse-receiver")
	legacyData := filepath.Join(dataRoot, "wyse-receiver")

	// Select root using actual persisted state files so an empty directory never strands paired credentials.
	if hasReceiverIdentityFiles(newState) {
		return newState, newData
	}
	if hasReceiverIdentityFiles(legacyState) {
		return legacyState, legacyData
	}
	return newState, newData
}
