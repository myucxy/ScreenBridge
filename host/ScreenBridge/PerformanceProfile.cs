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
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long LastWriteUtcTicks, StreamingPerformanceMode Mode)> _cache = new(StringComparer.OrdinalIgnoreCase);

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

    internal static StreamingPerformanceMode Read(string settingsFolder)
    {
        try
        {
            var path = Path.Combine(settingsFolder, FileName);
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                _cache.TryRemove(path, out _);
                return StreamingPerformanceMode.Balanced;
            }
            var ticks = info.LastWriteTimeUtc.Ticks;
            if (_cache.TryGetValue(path, out var cached) && cached.LastWriteUtcTicks == ticks)
                return cached.Mode;
            var mode = Parse(File.ReadAllText(path));
            _cache[path] = (ticks, mode);
            return mode;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return StreamingPerformanceMode.Balanced;
        }
    }

    internal static void Save(string settingsFolder, StreamingPerformanceMode mode)
    {
        Directory.CreateDirectory(settingsFolder);
        var path = Path.Combine(settingsFolder, FileName);
        var tmp = path + ".pending";
        try
        {
            File.WriteAllText(tmp, ToWireValue(mode));
            File.Move(tmp, path, overwrite: true);
            _cache.TryRemove(path, out _);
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
            StreamingPerformanceMode.LowLatency => (15, 10, "disabled", "veryfast", "speed"),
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
        // - Isolated display verification only, zero remote audio/keyboard/mouse/controller input
        // - Auto-probe HEVC (0) while AV1 stays disabled (1) until separately verified; Wyse locks H.264 on receiver side.
        lines.AddRange([
            "dd_configuration_option = verify_only",
            "dd_resolution_option = disabled",
            "dd_refresh_rate_option = disabled",
            "keep_display_awake = false",
            "hevc_mode = 0",
            "av1_mode = 1",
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
