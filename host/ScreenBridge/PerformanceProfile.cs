namespace ScreenBridge;

enum StreamingPerformanceMode
{
    Balanced,
    LowLatency,
    SharpText
}

static class StreamingPerformanceStore
{
    const string FileName = "performance-mode.txt";
    const string OverlayFile = "performance-overlay.txt";
    const string PrivacyScreenCoverFile = "privacy-screen-cover.txt";
    static readonly object SettingsLock = new();
    static readonly Dictionary<string, (long LastWriteUtcTicks, StreamingPerformanceMode Value)> Modes = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, (long LastWriteUtcTicks, bool Value)> Overlays = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, (long LastWriteUtcTicks, bool Value)> PrivacyCovers = new(StringComparer.OrdinalIgnoreCase);

    internal static string ToWireValue(StreamingPerformanceMode mode) => mode switch
    {
        StreamingPerformanceMode.LowLatency => "low_latency",
        StreamingPerformanceMode.SharpText => "sharp_text",
        _ => "balanced"
    };

    internal static string? ToProfileHint(StreamingPerformanceMode mode) => mode switch
    {
        StreamingPerformanceMode.LowLatency => "low_latency",
        StreamingPerformanceMode.SharpText => "sharp_text",
        _ => null
    };

    internal static StreamingPerformanceMode Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "low_latency" => StreamingPerformanceMode.LowLatency,
        "sharp_text" => StreamingPerformanceMode.SharpText,
        _ => StreamingPerformanceMode.Balanced
    };

    internal static StreamingPerformanceMode Read(string settingsFolder) =>
        ReadSetting(Path.Combine(settingsFolder, FileName), Modes, Parse, StreamingPerformanceMode.Balanced);

    internal static bool ReadOverlay(string settingsFolder) =>
        ReadSetting(Path.Combine(settingsFolder, OverlayFile), Overlays, raw => bool.TryParse(raw, out var enabled) && enabled, false);

    internal static bool ReadPrivacyScreenCover(string settingsFolder) =>
        ReadSetting(Path.Combine(settingsFolder, PrivacyScreenCoverFile), PrivacyCovers,
            raw => bool.TryParse(raw.Trim(), out var enabled) ? enabled : true, true);

    static T ReadSetting<T>(string path, Dictionary<string, (long LastWriteUtcTicks, T Value)> cache, Func<string, T> parse, T fallback)
    {
        lock (SettingsLock)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    var ticks = info.LastWriteTimeUtc.Ticks;
                    if (cache.TryGetValue(path, out var cached) && cached.LastWriteUtcTicks == ticks)
                        return cached.Value;
                    using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
                    var value = parse(reader.ReadToEnd());
                    cache[path] = (ticks, value);
                    return value;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            cache.Remove(path);
            return fallback;
        }
    }

    internal static void SaveOverlay(string settingsFolder, bool enabled) =>
        SaveSetting(settingsFolder, OverlayFile, enabled ? "true" : "false");

    internal static void SavePrivacyScreenCover(string settingsFolder, bool enabled) =>
        SaveSetting(settingsFolder, PrivacyScreenCoverFile, enabled ? "true" : "false");

    internal static void Save(string settingsFolder, StreamingPerformanceMode mode) =>
        SaveSetting(settingsFolder, FileName, ToWireValue(mode));

    static void SaveSetting(string settingsFolder, string fileName, string value)
    {
        Directory.CreateDirectory(settingsFolder);
        var path = Path.Combine(settingsFolder, fileName);
        var tmp = $"{path}.{Guid.NewGuid():N}.pending";
        try
        {
            File.WriteAllText(tmp, value);
            lock (SettingsLock)
            {
                File.Move(tmp, path, overwrite: true);
                Modes.Remove(path);
                Overlays.Remove(path);
                PrivacyCovers.Remove(path);
            }
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch (IOException) { }
        }
    }
}

// Single authoritative Sunshine configuration builder shared by both user-mode ManagedCapture
// and LocalSystem CaptureService so both paths obey identical security invariants and tuning.
static class SunshineConfigBuilder
{
    internal static string Build(
        int videoPort,
        string appsPath,
        StreamingPerformanceMode mode,
        string? stateFile = null,
        string? pkeyFile = null,
        string? certFile = null,
        string? logFile = null)
    {
        var (minFpsTarget, fecPercentage, nvencTwoPass, qsvPreset, amdQuality) = mode switch
        {
            StreamingPerformanceMode.LowLatency => (15, 5, "disabled", "veryfast", "speed"),
            StreamingPerformanceMode.SharpText => (10, 20, "quarter_res", "medium", "balanced"),
            _ => (10, 20, "quarter_res", "medium", "balanced")
        };

        var lines = new List<string>
        {
            $"port = {videoPort}",
            $"file_apps = {appsPath}"
        };
        if (!string.IsNullOrWhiteSpace(stateFile))
        {
            lines.Add($"file_state = {stateFile}");
            lines.Add($"credentials_file = {stateFile}");
        }
        if (!string.IsNullOrWhiteSpace(pkeyFile)) lines.Add($"pkey = {pkeyFile}");
        if (!string.IsNullOrWhiteSpace(certFile)) lines.Add($"cert = {certFile}");
        if (!string.IsNullOrWhiteSpace(logFile)) lines.Add($"log_path = {logFile}");

        // Security invariants (never relaxed by any performance mode):
        // - Mandatory LAN & WAN encryption (lan_encryption_mode = 2, wan_encryption_mode = 2)
        // - Windows owns the topology; the pinned capture verifies its target GUID.
        // - Probe HEVC and AV1. The receiver enforces the Wyse H.264 lock.
        lines.AddRange([
            "dd_configuration_option = disabled",
            "dd_resolution_option = disabled",
            "dd_refresh_rate_option = disabled",
            "keep_display_awake = false",
            "hevc_mode = 0",
            "av1_mode = 0",
            $"minimum_fps_target = {minFpsTarget}",
            $"fec_percentage = {fecPercentage}",
            $"nvenc_twopass = {nvencTwoPass}",
            $"qsv_preset = {qsvPreset}",
            $"amd_quality = {amdQuality}",
            "stream_audio = disabled",
            "keyboard = disabled",
            "mouse = disabled",
            "controller = disabled",
            "address_family = ipv4",
            "origin_web_ui_allowed = pc",
            "upnp = disabled",
            "lan_encryption_mode = 2",
            "wan_encryption_mode = 2"
        ]);
        return string.Join(Environment.NewLine, lines) + Environment.NewLine;
    }
}
