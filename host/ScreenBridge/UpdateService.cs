using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed record UpdatePreferences(
    bool AutoCheckUpdates = true,
    bool IncludePrereleases = false,
    DateTimeOffset? LastCheckUtc = null);

sealed record ReleaseAssetInfo(string Name, string DownloadUrl, long Size);

sealed record ReleaseInfo(
    string TagName,
    string Name,
    string Body,
    string HtmlUrl,
    bool Prerelease,
    DateTimeOffset PublishedAt,
    ReleaseAssetInfo? WindowsAsset,
    ReleaseAssetInfo? ReceiverAsset,
    ReleaseAssetInfo? ChecksumsAsset,
    ReleaseAssetInfo? SignatureAsset,
    ReleaseAssetInfo? WindowsReceiverAsset = null,
    ReleaseAssetInfo? AndroidReceiverAsset = null)
{
    internal string CleanVersion => TagName.TrimStart('v', 'V');
    internal string? ReceiverDebVersion => ReceiverAsset is null ? null : UpdateVersion.ExtractDebVersion(ReceiverAsset.Name);
}

sealed record VerifiedDownload(
    string FilePath,
    string AssetName,
    string Sha256,
    byte[] SumsBytes,
    byte[] SigBytes,
    Dictionary<string, string> Meta);

sealed record PendingClientUpdate(
    string Version,
    string AssetName,
    string FilePath,
    string Sha256,
    string SumsPath,
    string SigPath,
    bool ApplyOnExit,
    bool BundledDowngradeNotice);

sealed record ResumeAfterUpdatePlan(string ReceiverAddress, DateTimeOffset ExpiresUtc);

static class UpdateVersion
{
    internal static string CurrentWindowsVersion()
    {
        var attr = typeof(UpdateVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(attr))
        {
            var plus = attr.IndexOf('+');
            return (plus >= 0 ? attr[..plus] : attr).TrimStart('v', 'V');
        }
        var v = typeof(UpdateVersion).Assembly.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    internal static bool IsPrereleaseVersion(string version) => version.Contains('-', StringComparison.Ordinal);

    internal static string ExtractDebVersion(string assetName)
    {
        var trimmed = assetName;
        if (trimmed.StartsWith("screenbridge-receiver_", StringComparison.Ordinal))
            trimmed = trimmed["screenbridge-receiver_".Length..];
        else if (trimmed.StartsWith("wyse-3040-receiver_", StringComparison.Ordinal))
            trimmed = trimmed["wyse-3040-receiver_".Length..];
        if (trimmed.EndsWith("_amd64.deb", StringComparison.Ordinal))
            trimmed = trimmed[..^"_amd64.deb".Length];
        return NormalizeDebianAssetVersion(trimmed);
    }

    static string NormalizeDebianAssetVersion(string version) =>
        // GitHub asset names replace '~' with '.'. Keep the package's original version for comparison.
        System.Text.RegularExpressions.Regex.Replace(
            version.Replace(".dev", "~dev", StringComparison.Ordinal),
            @"^([0-9]+\.[0-9]+\.[0-9]+)\.(rc\.[0-9]+)(-[0-9]+)$", "$1~$2$3");

    internal static string ReceiverVersionLabel(string? platform, string version)
    {
        var label = version.Trim().TrimStart('v','V');
        if (platform is "windows" or "android") return $"v{ReceiverSemVer(platform,label)}";

        label = NormalizeDebianAssetVersion(label);
        var dash = label.LastIndexOf('-');
        if (dash > 0 && int.TryParse(label.AsSpan(dash+1),System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,out var revision))
        {
            var packageRevision=revision>1?$" · r{revision}":"";
            return $"v{label[..dash].Replace('~','-')}{packageRevision}";
        }
        return $"v{label.Replace('~','-')}";
    }

    internal static string ReceiverSemVer(string? platform, string version) => platform switch
    {
        "windows" when version.EndsWith("-receiver-preview", StringComparison.Ordinal) => version[..^"-receiver-preview".Length],
        "android" when version.EndsWith("-android", StringComparison.Ordinal) => version[..^"-android".Length],
        _ => version
    };

    internal static int CompareSemVer(string? a, string? b)
    {
        var (aCore, aPre) = SplitSemVer(a ?? "");
        var (bCore, bPre) = SplitSemVer(b ?? "");
        for (var i = 0; i < 3; i++)
        {
            var av = i < aCore.Length ? aCore[i] : 0;
            var bv = i < bCore.Length ? bCore[i] : 0;
            if (av != bv) return av.CompareTo(bv);
        }
        if (aPre.Length == 0 && bPre.Length == 0) return 0;
        if (aPre.Length == 0) return 1;
        if (bPre.Length == 0) return -1;
        var max = Math.Max(aPre.Length, bPre.Length);
        for (var i = 0; i < max; i++)
        {
            if (i >= aPre.Length) return -1;
            if (i >= bPre.Length) return 1;
            var aNum = int.TryParse(aPre[i], out var ai);
            var bNum = int.TryParse(bPre[i], out var bi);
            if (aNum && bNum)
            {
                if (ai != bi) return ai.CompareTo(bi);
            }
            else if (aNum != bNum)
            {
                return aNum ? -1 : 1;
            }
            else
            {
                var cmp = CompareAlphaNum(aPre[i], bPre[i]);
                if (cmp != 0) return cmp;
            }
        }
        return 0;
    }

    static int CompareAlphaNum(string a, string b)
    {
        int ia = 0, ib = 0;
        while (ia < a.Length && ib < b.Length)
        {
            if (char.IsAsciiDigit(a[ia]) && char.IsAsciiDigit(b[ib]))
            {
                int ja = ia, jb = ib;
                while (ja < a.Length && char.IsAsciiDigit(a[ja])) ja++;
                while (jb < b.Length && char.IsAsciiDigit(b[jb])) jb++;
                var sa = a[ia..ja].TrimStart('0');
                var sb = b[ib..jb].TrimStart('0');
                if (sa.Length != sb.Length) return sa.Length.CompareTo(sb.Length);
                var cmp = string.CompareOrdinal(sa, sb);
                if (cmp != 0) return cmp;
                ia = ja; ib = jb;
            }
            else
            {
                if (a[ia] != b[ib]) return a[ia].CompareTo(b[ib]);
                ia++; ib++;
            }
        }
        return a.Length.CompareTo(b.Length);
    }

    static (int[] Core, string[] Pre) SplitSemVer(string v)
    {
        v = v.Trim().TrimStart('v', 'V');
        var plus = v.IndexOf('+');
        if (plus >= 0) v = v[..plus];
        var dash = v.IndexOf('-');
        var corePart = dash >= 0 ? v[..dash] : v;
        var prePart = dash >= 0 ? v[(dash + 1)..] : "";
        var core = corePart.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var pre = prePart.Length == 0 ? [] : prePart.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return (core, pre);
    }

    internal static int CompareDebian(string? a, string? b)
    {
        var (ea, ua, ra) = SplitDebian(a ?? "");
        var (eb, ub, rb) = SplitDebian(b ?? "");
        if (ea != eb) return ea.CompareTo(eb);
        var cmp = CompareDebianPart(ua, ub);
        return cmp != 0 ? cmp : CompareDebianPart(ra, rb);
    }

    static (int Epoch, string Upstream, string Revision) SplitDebian(string v)
    {
        v = v.Trim();
        var epoch = 0;
        var colon = v.IndexOf(':');
        if (colon > 0 && int.TryParse(v[..colon], out var parsed))
        {
            epoch = parsed;
            v = v[(colon + 1)..];
        }
        var dash = v.LastIndexOf('-');
        return dash >= 0 ? (epoch, v[..dash], v[(dash + 1)..]) : (epoch, v, "");
    }

    static int CompareDebianPart(string a, string b)
    {
        int ia = 0, ib = 0;
        while (ia < a.Length || ib < b.Length)
        {
            while ((ia < a.Length && !char.IsAsciiDigit(a[ia])) || (ib < b.Length && !char.IsAsciiDigit(b[ib])))
            {
                var ca = ia < a.Length && !char.IsAsciiDigit(a[ia]) ? DebianCharOrder(a[ia++]) : 0;
                var cb = ib < b.Length && !char.IsAsciiDigit(b[ib]) ? DebianCharOrder(b[ib++]) : 0;
                if (ca != cb) return ca.CompareTo(cb);
            }
            while (ia < a.Length && a[ia] == '0') ia++;
            while (ib < b.Length && b[ib] == '0') ib++;
            int ja = ia, jb = ib;
            while (ja < a.Length && char.IsAsciiDigit(a[ja])) ja++;
            while (jb < b.Length && char.IsAsciiDigit(b[jb])) jb++;
            var la = ja - ia;
            var lb = jb - ib;
            if (la != lb) return la.CompareTo(lb);
            var cmp = string.CompareOrdinal(a[ia..ja], b[ib..jb]);
            if (cmp != 0) return cmp;
            ia = ja; ib = jb;
        }
        return 0;
    }

    static int DebianCharOrder(char c) => c == '~' ? -1 : char.IsAsciiLetter(c) ? c : c + 256;
}

sealed class UpdateService : IDisposable
{
    const string ReleasesEndpoint = "https://api.github.com/repos/myucxy/ScreenBridge/releases?per_page=15";
    const string CurrentCaptureVersion = "2026.914.233613";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    static readonly HashSet<string> AllowedReleaseHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com"
    };

    readonly string _settingsFolder;
    readonly string _updatesDir;
    readonly HttpClient _http;

    sealed record CachedReleases(string? ETag, DateTimeOffset CheckedAtUtc, ReleaseInfo[] Releases);

    internal UpdateService(string settingsFolder)
    {
        _settingsFolder = settingsFolder;
        _updatesDir = Path.Combine(settingsFolder, "updates");
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ScreenBridge/{UpdateVersion.CurrentWindowsVersion()}");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    internal static bool IsAllowedReleaseUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Port != 443 && !uri.IsDefaultPort) return false;
        return AllowedReleaseHosts.Contains(uri.Host);
    }

    internal static bool IsSafeAssetName(string name) =>
        !string.IsNullOrWhiteSpace(name) &&
        Path.GetFileName(name) == name &&
        !name.Contains("..", StringComparison.Ordinal) &&
        !name.Contains('/') &&
        !name.Contains('\\');

    internal static bool LookupChecksum(Dictionary<string, string>? entries, string assetName, out string hash)
    {
        hash = "";
        if (entries is null) return false;
        if (entries.TryGetValue(assetName, out var exact)) { hash = exact; return true; }
        if (entries.TryGetValue(assetName.Replace("~", ".", StringComparison.Ordinal), out var dot)) { hash = dot; return true; }
        if (entries.TryGetValue(assetName.Replace(".dev", "~dev", StringComparison.Ordinal), out var tilde)) { hash = tilde; return true; }
        return false;
    }

    async Task<HttpResponseMessage> SendSafeGitHubAsync(string url, string? etag, HttpCompletionOption completion, CancellationToken cancellation)
    {
        var current = url;
        for (var hop = 0; hop <= 3; hop++)
        {
            if (!IsAllowedReleaseUrl(current))
                throw new InvalidOperationException(Text("更新地址不在官方 GitHub Release 允许列表中。", "Update URL is outside the trusted GitHub Releases allowlist."));
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (hop == 0 && !string.IsNullOrWhiteSpace(etag))
                request.Headers.IfNoneMatch.TryParseAdd(etag);
            var response = await _http.SendAsync(request, completion, cancellation).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } loc)
            {
                var next = loc.IsAbsoluteUri ? loc.ToString() : new Uri(new Uri(current), loc).ToString();
                response.Dispose();
                current = next;
                continue;
            }
            return response;
        }
        throw new InvalidOperationException(Text("更新下载重定向次数过多。", "Too many redirects while downloading update."));
    }

    string PrefsPath => Path.Combine(_updatesDir, "preferences.json");
    string CachePath => Path.Combine(_updatesDir, "releases-cache.json");
    internal string PendingDir => Path.Combine(_updatesDir, "pending");
    string PendingClientPath => Path.Combine(PendingDir, "pending-client.json");
    string ResumePlanPath => Path.Combine(_updatesDir, "resume-after-update.json");

    internal UpdatePreferences ReadPreferences()
    {
        try
        {
            if (File.Exists(PrefsPath))
            {
                var loaded = JsonSerializer.Deserialize<UpdatePreferences>(File.ReadAllText(PrefsPath), Json);
                if (loaded is not null) return loaded;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new UpdatePreferences(
            AutoCheckUpdates: true,
            IncludePrereleases: UpdateVersion.IsPrereleaseVersion(UpdateVersion.CurrentWindowsVersion()));
    }

    internal void SavePreferences(UpdatePreferences prefs)
    {
        Directory.CreateDirectory(_updatesDir);
        AtomicWriteText(PrefsPath, JsonSerializer.Serialize(prefs, Json));
    }

    internal PendingClientUpdate? ReadPendingClientUpdate()
    {
        try
        {
            if (!File.Exists(PendingClientPath)) return null;
            var pending = JsonSerializer.Deserialize<PendingClientUpdate>(File.ReadAllText(PendingClientPath), Json);
            if (pending is null || !File.Exists(pending.FilePath)) return null;
            // If we already upgraded to this version or newer, clean up stale pending file.
            if (UpdateVersion.CompareSemVer(UpdateVersion.CurrentWindowsVersion(), pending.Version) >= 0)
            {
                ClearPendingClientUpdate();
                return null;
            }
            return pending;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void SavePendingClientUpdate(PendingClientUpdate pending)
    {
        Directory.CreateDirectory(PendingDir);
        AtomicWriteText(PendingClientPath, JsonSerializer.Serialize(pending, Json));
    }

    internal void ClearPendingClientUpdate()
    {
        try
        {
            if (Directory.Exists(PendingDir)) Directory.Delete(PendingDir, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal void SaveResumeAfterUpdate(string receiverAddress)
    {
        Directory.CreateDirectory(_updatesDir);
        var plan = new ResumeAfterUpdatePlan(receiverAddress, DateTimeOffset.UtcNow.AddMinutes(2));
        AtomicWriteText(ResumePlanPath, JsonSerializer.Serialize(plan, Json));
    }

    internal string? ConsumeResumeAfterUpdate()
    {
        try
        {
            if (!File.Exists(ResumePlanPath)) return null;
            var plan = JsonSerializer.Deserialize<ResumeAfterUpdatePlan>(File.ReadAllText(ResumePlanPath), Json);
            File.Delete(ResumePlanPath);
            if (plan is not null && DateTimeOffset.UtcNow <= plan.ExpiresUtc && !string.IsNullOrWhiteSpace(plan.ReceiverAddress))
                return plan.ReceiverAddress;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    internal static bool IsAllowedReleasePageUrl(string? rawUrl) =>
        !string.IsNullOrWhiteSpace(rawUrl) &&
        Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
        (uri.Port == 443 || uri.IsDefaultPort) &&
        uri.AbsolutePath.StartsWith("/myucxy/ScreenBridge/releases/", StringComparison.OrdinalIgnoreCase);

    static ReleaseAssetInfo? ValidateCachedAsset(ReleaseAssetInfo? asset) =>
        asset is not null && IsSafeAssetName(asset.Name) && IsAllowedReleaseUrl(asset.DownloadUrl) ? asset : null;

    static ReleaseInfo[] ValidateCachedReleases(ReleaseInfo[]? raw)
    {
        if (raw is null || raw.Length == 0) return [];
        var valid = new List<ReleaseInfo>(raw.Length);
        foreach (var rel in raw)
        {
            if (rel is null || string.IsNullOrWhiteSpace(rel.TagName)) continue;
            var htmlUrl = IsAllowedReleasePageUrl(rel.HtmlUrl) ? rel.HtmlUrl : "";
            valid.Add(rel with
            {
                HtmlUrl = htmlUrl,
                WindowsAsset = ValidateCachedAsset(rel.WindowsAsset),
                ReceiverAsset = ValidateCachedAsset(rel.ReceiverAsset),
                ChecksumsAsset = ValidateCachedAsset(rel.ChecksumsAsset),
                SignatureAsset = ValidateCachedAsset(rel.SignatureAsset),
                WindowsReceiverAsset = ValidateCachedAsset(rel.WindowsReceiverAsset),
                AndroidReceiverAsset = ValidateCachedAsset(rel.AndroidReceiverAsset)
            });
        }
        return [.. valid];
    }

    internal ReleaseInfo? ReadCachedLatestRelease(bool includePrereleases)
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            var cached = JsonSerializer.Deserialize<CachedReleases>(File.ReadAllText(CachePath), Json);
            if (cached is null) return null;
            return SelectLatest(ValidateCachedReleases(cached.Releases), includePrereleases);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal async Task<ReleaseInfo?> CheckLatestReleaseAsync(bool includePrereleases, bool forceNetwork, CancellationToken cancellation = default)
    {
        CachedReleases? cached = null;
        try
        {
            if (File.Exists(CachePath))
                cached = JsonSerializer.Deserialize<CachedReleases>(File.ReadAllText(CachePath), Json);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }

        if (!forceNetwork && cached is not null && DateTimeOffset.UtcNow - cached.CheckedAtUtc < TimeSpan.FromHours(12))
            return SelectLatest(cached.Releases, includePrereleases);

        using var apiTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        apiTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await SendSafeGitHubAsync(ReleasesEndpoint, cached?.ETag, HttpCompletionOption.ResponseContentRead, apiTimeout.Token).ConfigureAwait(false);
        ReleaseInfo[] releases;
        string? etag = cached?.ETag;
        if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
        {
            releases = cached.Releases;
        }
        else
        {
            response.EnsureSuccessStatusCode();
            etag = response.Headers.ETag?.Tag ?? etag;
            using var stream = await response.Content.ReadAsStreamAsync(apiTimeout.Token).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: apiTimeout.Token).ConfigureAwait(false);
            releases = ParseReleasesJson(doc.RootElement);
        }

        try
        {
            Directory.CreateDirectory(_updatesDir);
            AtomicWriteText(CachePath, JsonSerializer.Serialize(new CachedReleases(etag, DateTimeOffset.UtcNow, releases), Json));
            var prefs = ReadPreferences();
            SavePreferences(prefs with { LastCheckUtc = DateTimeOffset.UtcNow });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        return SelectLatest(releases, includePrereleases);
    }

    internal static ReleaseInfo[] ParseReleasesJson(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) return [];
        var list = new List<ReleaseInfo>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var tag = item.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            if (tag.Length == 0) continue;
            var cleanVer = tag.TrimStart('v', 'V');
            var expectedWindowsSetup = $"ScreenBridge-{cleanVer}-Setup-x64.exe";
            var expectedWindowsPortable = $"ScreenBridge-{cleanVer}-Windows-x64.exe";
            var expectedWindowsReceiver = $"ScreenBridge-Receiver-{cleanVer}-Windows-x64-Preview.exe";
            var expectedAndroidReceiver = $"ScreenBridge-Receiver-{cleanVer}-Android-arm64.apk";
            var name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tag : tag;
            var body = item.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
            var htmlUrl = item.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() ?? "" : "";
            if (!IsAllowedReleasePageUrl(htmlUrl)) htmlUrl = "";
            var prerelease = item.TryGetProperty("prerelease", out var preEl) && preEl.GetBoolean();
            var published = item.TryGetProperty("published_at", out var pubEl) && pubEl.TryGetDateTimeOffset(out var dt)
                ? dt : DateTimeOffset.MinValue;
            ReleaseAssetInfo? winSetup = null, winPortable = null, deb = null, sums = null, sig = null, winRecv = null, androidRecv = null;
            if (item.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var aName = a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                    var aUrl = a.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? "" : "";
                    var aSize = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : 0;
                    if (!IsSafeAssetName(aName) || !IsAllowedReleaseUrl(aUrl)) continue;
                    var info = new ReleaseAssetInfo(aName, aUrl, aSize);
                    if (aName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sums = info;
                    else if (aName.Equals("SHA256SUMS.txt.sig", StringComparison.OrdinalIgnoreCase)) sig = info;
                    else if (aName.Equals(expectedWindowsSetup, StringComparison.OrdinalIgnoreCase)) winSetup = info;
                    else if (aName.Equals(expectedWindowsPortable, StringComparison.OrdinalIgnoreCase)) winPortable = info;
                    else if (aName.Equals(expectedWindowsReceiver, StringComparison.OrdinalIgnoreCase)) winRecv = info;
                    else if (aName.Equals(expectedAndroidReceiver, StringComparison.OrdinalIgnoreCase)) androidRecv = info;
                    else if ((aName.StartsWith("screenbridge-receiver_", StringComparison.OrdinalIgnoreCase) || aName.StartsWith("wyse-3040-receiver_", StringComparison.OrdinalIgnoreCase)) && aName.EndsWith("_amd64.deb", StringComparison.OrdinalIgnoreCase)) deb = info;
                }
            }
            var win = winSetup ?? winPortable;
            list.Add(new ReleaseInfo(tag, name, body, htmlUrl, prerelease, published, win, deb, sums, sig, winRecv, androidRecv));
        }
        return [.. list];
    }

    internal static ReleaseInfo? SelectLatest(ReleaseInfo[] releases, bool includePrereleases)
    {
        return releases
            .Where(r => includePrereleases || !r.Prerelease)
            .OrderByDescending(r => r.CleanVersion, Comparer<string>.Create(UpdateVersion.CompareSemVer))
            .FirstOrDefault();
    }

    internal async Task<VerifiedDownload> DownloadAndVerifyAssetAsync(
        ReleaseInfo release,
        ReleaseAssetInfo asset,
        string destinationFolder,
        IProgress<int>? progress,
        CancellationToken cancellation)
    {
        if (!IsSafeAssetName(asset.Name) || !IsAllowedReleaseUrl(asset.DownloadUrl))
            throw new InvalidOperationException(Text("安装包文件名或下载地址无效。", "Invalid update package filename or URL."));

        if (release.ChecksumsAsset is null || release.SignatureAsset is null)
            throw new InvalidOperationException(Text(
                "该版本缺少 Ed25519 签名文件（SHA256SUMS.txt.sig），为安全起见拒绝自动安装。",
                "This release does not include a signed SHA256SUMS.txt.sig manifest and cannot be installed automatically."));

        progress?.Report(5);
        var sumsBytes = await DownloadBytesAsync(release.ChecksumsAsset.DownloadUrl, 64 * 1024, null, cancellation).ConfigureAwait(false);
        var sigBytes = await DownloadBytesAsync(release.SignatureAsset.DownloadUrl, 4096, null, cancellation).ConfigureAwait(false);
        var verified = await ShortPairing.VerifyUpdateSignature(_settingsFolder, sumsBytes, sigBytes, cancellation: cancellation).ConfigureAwait(false);

        if (!LookupChecksum(verified.Entries, asset.Name, out var expectedHash))
            throw new InvalidOperationException(Text("签名校验清单中未包含目标安装包。", "The signed checksum manifest does not list the target package."));

        if (asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            SetupPayload.Bundled &&
            verified.Meta is not null &&
            verified.Meta.TryGetValue("min_capture_version", out var minCapture) &&
            UpdateVersion.CompareSemVer(CurrentCaptureVersion, minCapture) < 0)
        {
            throw new InvalidOperationException(Text(
                $"新版需要采集组件 {minCapture} 及以上，请下载完整离线一体包。",
                $"This update requires capture runtime {minCapture} or newer. Download the offline all-in-one package."));
        }

        Directory.CreateDirectory(destinationFolder);
        var targetFile = Path.Combine(destinationFolder, asset.Name);
        var tempFile = targetFile + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var downloadDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            downloadDeadline.CancelAfter(TimeSpan.FromMinutes(5));
            using var response = await SendSafeGitHubAsync(asset.DownloadUrl, null, HttpCompletionOption.ResponseHeadersRead, downloadDeadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? asset.Size;
            const long maxBytes = 150L * 1024 * 1024;
            if (total > maxBytes)
                throw new InvalidOperationException(Text("安装包超出允许大小上限。", "The update package exceeds the size limit."));

            await using var remote = await response.Content.ReadAsStreamAsync(downloadDeadline.Token).ConfigureAwait(false);
            await using var local = File.Open(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long written = 0;
            int lastPercent = 10;
            while (true)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(downloadDeadline.Token);
                stall.CancelAfter(TimeSpan.FromSeconds(30));
                var read = await remote.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (read <= 0) break;
                written += read;
                if (written > maxBytes)
                    throw new InvalidOperationException(Text("安装包超出允许大小上限。", "The update package exceeds the size limit."));
                hasher.AppendData(buffer, 0, read);
                await local.WriteAsync(buffer.AsMemory(0, read), downloadDeadline.Token).ConfigureAwait(false);
                if (total > 0)
                {
                    var pct = Math.Clamp(10 + (int)(written * 85 / total), 10, 95);
                    if (pct != lastPercent)
                    {
                        lastPercent = pct;
                        progress?.Report(pct);
                    }
                }
            }
            await local.FlushAsync(cancellation).ConfigureAwait(false);
            local.Close();

            var actualHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Text("下载文件的 SHA-256 校验失败，已中止更新。", "SHA-256 verification failed for the downloaded file."));

            File.Move(tempFile, targetFile, overwrite: true);
            progress?.Report(100);
            return new VerifiedDownload(targetFile, asset.Name, actualHash, sumsBytes, sigBytes, verified.Meta ?? []);
        }
        catch
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
            throw;
        }
    }

    async Task<byte[]> DownloadBytesAsync(string url, int maxBytes, IProgress<int>? progress, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await SendSafeGitHubAsync(url, null, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidOperationException("UPDATE_MANIFEST_TOO_LARGE");
            ms.Write(buffer, 0, read);
        }
        progress?.Report(100);
        return ms.ToArray();
    }

    static void AtomicWriteText(string path, string content)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    public void Dispose() => _http.Dispose();
}

static class SelfUpdateManager
{
    internal const string ApplySwitch = "--apply-self-update";
    internal const string SetupApplySwitch = "--run-setup-update";

    // Must run at the VERY START of Program.Main() BEFORE acquiring the single-instance Mutex.
    internal static int? TryRunSelfUpdate(string[] args)
    {
        if (args.Length >= 7 && args[0] == SetupApplySwitch)
        {
            var eventName = args[1];
            if (!int.TryParse(args[2], out var parentPid) || parentPid <= 0) return 6;
            var setupPath = args[3];
            var expectedSha = args[4];
            var installDir = args[5];
            var relaunch = args[6] == "1";
            var frontendPid = args.Length >= 8 && int.TryParse(args[7], out var parsedFrontend) && parsedFrontend > 0 ? parsedFrontend : 0;
            return ExecuteSetupHelper(eventName, parentPid, setupPath, expectedSha, installDir, relaunch, frontendPid);
        }
        if (args.Length < 6 || args[0] != ApplySwitch) return null;
        var legacyEventName = args[1];
        var targetExe = args[2];
        var stagedExe = args[3];
        var legacySha = args[4];
        var legacyRelaunch = args[5] == "1";
        var deelevate = args.Length >= 7 && args[6] == "1";
        return ExecuteSwap(legacyEventName, targetExe, stagedExe, legacySha, legacyRelaunch, deelevate, requireSelfPath: true);
    }

    internal static int ExecuteSetupHelper(string eventName, int parentPid, string setupPath, string expectedSha, string installDir, bool relaunch, int frontendPid = 0)
    {
        try
        {
            if (!Path.IsPathFullyQualified(setupPath) || !Path.IsPathFullyQualified(installDir) ||
                !Path.GetFileName(setupPath).EndsWith("-Setup-x64.exe", StringComparison.OrdinalIgnoreCase))
                return 6;

            // 1. Wait for parent ScreenBridge.exe to finish cleaning up leases/streams and signal exit.
            try
            {
                using var gate = EventWaitHandle.OpenExisting(eventName);
                gate.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (WaitHandleCannotBeOpenedException) { }

            // 2. Wait for both the host PID and Avalonia frontend PID (when launched via desktop session) to exit.
            foreach (var pid in new[] { parentPid, frontendPid })
            {
                if (pid <= 0) continue;
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    if (!proc.WaitForExit(15_000)) return 5;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }

            if (!File.Exists(setupPath)) return 2;

            // 3. Hold read-only FileShare.Read lock across SHA-256 verification and Setup launch.
            int setupExitCode;
            using (var locked = new FileStream(setupPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var actualSha = Convert.ToHexString(SHA256.HashData(locked)).ToLowerInvariant();
                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    return 3;

                var needsElevation = Directory.Exists(installDir) && !CanWriteDirectory(installDir);
                var psi = new ProcessStartInfo(setupPath)
                {
                    Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /DIR=\"{installDir}\"",
                    UseShellExecute = needsElevation,
                    Verb = needsElevation ? "runas" : "",
                    CreateNoWindow = !needsElevation
                };
                using var setupProc = Process.Start(psi);
                if (setupProc is null) return 4;
                setupProc.WaitForExit(180_000);
                setupExitCode = setupProc.HasExited ? setupProc.ExitCode : 4;
            }
            if (setupExitCode != 0) return setupExitCode;

            // 4. Relaunch directly from this original unelevated desktop user session so DPAPI credentials work.
            if (relaunch)
            {
                var launchedExe = Path.Combine(installDir, "ScreenBridge.exe");
                if (File.Exists(launchedExe))
                {
                    Process.Start(new ProcessStartInfo(launchedExe)
                    {
                        WorkingDirectory = installDir,
                        UseShellExecute = false
                    });
                }
            }
            return 0;
        }
        catch
        {
            return 5;
        }
    }

    internal static string ResolveSetupInstallDir(string currentExe)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\ScreenBridge");
            var registered = key?.GetValue("InstallDir") as string;
            if (!string.IsNullOrWhiteSpace(registered) && Path.IsPathFullyQualified(registered))
                return registered;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }

        if (string.Equals(Path.GetFileName(currentExe), "ScreenBridge.exe", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(currentExe);
            if (!string.IsNullOrEmpty(dir) && Path.GetFileName(dir).Equals("WindowsHost",StringComparison.OrdinalIgnoreCase) &&
                Directory.GetParent(dir) is {} root && File.Exists(Path.Combine(root.FullName,"ScreenBridge.Desktop.dll")))
                return root.FullName;
            if (!string.IsNullOrWhiteSpace(dir)) return dir;
        }
        // Portable executables (e.g. run from Downloads) migrate cleanly into the standard per-user Programs folder.
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ScreenBridge");
    }

    internal static int ExecuteSwap(string eventName, string targetExe, string stagedExe, string expectedSha, bool relaunch, bool deelevate, bool requireSelfPath = true)
    {
        try
        {
            // Prevent arbitrary file overwrite / elevation abuse:
            // 1) Target must be a fully-qualified ScreenBridge.exe path.
            // 2) Staged binary must be the currently executing signed/verified ScreenBridge binary itself.
            if (!Path.IsPathFullyQualified(targetExe) ||
                !string.Equals(Path.GetFileName(targetExe), "ScreenBridge.exe", StringComparison.OrdinalIgnoreCase))
                return 6;
            if (!Path.IsPathFullyQualified(stagedExe)) return 6;
            if (requireSelfPath)
            {
                var selfPath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(selfPath) ||
                    !string.Equals(Path.GetFullPath(stagedExe), Path.GetFullPath(selfPath), StringComparison.OrdinalIgnoreCase))
                    return 7;
            }

            // Wait for parent process to release the single-instance mutex and signal exit (eliminates PID reuse race).
            try
            {
                using var gate = EventWaitHandle.OpenExisting(eventName);
                gate.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (WaitHandleCannotBeOpenedException) { }

            if (!File.Exists(stagedExe)) return 2;
            var stagedHash = ComputeSha256(stagedExe);
            if (!string.Equals(stagedHash, expectedSha, StringComparison.OrdinalIgnoreCase)) return 3;

            var backup = targetExe + ".bak";
            var swapped = false;
            for (var attempt = 0; attempt < 15; attempt++)
            {
                try
                {
                    if (File.Exists(backup)) File.Delete(backup);
                    if (File.Exists(targetExe)) File.Move(targetExe, backup);
                    File.Copy(stagedExe, targetExe, overwrite: true);
                    if (!string.Equals(ComputeSha256(targetExe), expectedSha, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Copied target SHA-256 verification failed.");
                    swapped = true;
                    break;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Always restore backup cleanly (even overwriting a partial/corrupt target copy).
                    if (File.Exists(backup))
                    {
                        try { File.Move(backup, targetExe, overwrite: true); } catch { }
                    }
                    Thread.Sleep(Math.Min(1000, 120 * (attempt + 1)));
                }
            }

            if (!swapped) return 4;

            // Remove backup while still holding write/elevated permission if possible.
            try { if (File.Exists(backup)) File.Delete(backup); } catch { }

            if (relaunch)
            {
                if (deelevate)
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{targetExe}\"") { UseShellExecute = true });
                }
                else
                {
                    Process.Start(new ProcessStartInfo(targetExe)
                    {
                        WorkingDirectory = Path.GetDirectoryName(targetExe) ?? Environment.CurrentDirectory,
                        UseShellExecute = false
                    });
                }
            }
            return 0;
        }
        catch
        {
            return 5;
        }
    }

    internal static async Task VerifyPendingBeforeLaunchAsync(string settingsFolder, PendingClientUpdate pending, CancellationToken cancellation = default)
    {
        if (!File.Exists(pending.FilePath) || !File.Exists(pending.SumsPath) || !File.Exists(pending.SigPath))
            throw new FileNotFoundException(Text("暂存的更新包或签名清单不完整，请重新下载。", "Staged update binary or signature manifest is missing. Please download again."));
        var sums = await File.ReadAllBytesAsync(pending.SumsPath, cancellation).ConfigureAwait(false);
        var sig = await File.ReadAllBytesAsync(pending.SigPath, cancellation).ConfigureAwait(false);
        var verified = await ShortPairing.VerifyUpdateSignature(settingsFolder, sums, sig, cancellation: cancellation).ConfigureAwait(false);
        if (!UpdateService.LookupChecksum(verified.Entries, pending.AssetName, out var expectedHash))
            throw new InvalidOperationException(Text("签名清单中缺少该安装包条目。", "Staged package missing from signed manifest."));
        var actualHash = ComputeSha256(pending.FilePath);
        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(actualHash, pending.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Text("暂存安装包校验失败（可能已被修改），已中止更新。", "Staged update package checksum mismatch; aborting update."));
    }

    internal static EventWaitHandle LaunchStagedUpdater(PendingClientUpdate pending, bool relaunch)
    {
        var currentExe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate current executable path.");
        if (!File.Exists(pending.FilePath))
            throw new FileNotFoundException(Text("暂存的新版本安装包不存在。", "Staged update binary is missing."), pending.FilePath);
        // Hold a read-only lock (FileShare.Read denies concurrent writes/renames/deletes on Windows)
        // across SHA-256 verification and Process.Start to eliminate the pre-launch TOCTOU window.
        using var lockedBinary = new FileStream(pending.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var actualHash = Convert.ToHexString(SHA256.HashData(lockedBinary)).ToLowerInvariant();
        if (!string.Equals(actualHash, pending.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Text("暂存安装包校验失败，已拒绝启动更新。", "Staged update binary failed SHA-256 verification."));

        var eventName = $"Local\\ScreenBridge-SelfUpdate-{Guid.NewGuid():N}";
        var gate = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        try
        {
            var installDir = Path.GetDirectoryName(currentExe) ?? ".";
            if (pending.AssetName.EndsWith("-Setup-x64.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Spawn an unelevated temporary copy of ScreenBridge.exe in the original desktop user session
                // to wait for exact parent PID exit, run Setup-x64.exe silently, check exit code, and relaunch unelevated.
                var targetDir = ResolveSetupInstallDir(currentExe);
                var helperPath = Path.Combine(Path.GetTempPath(), $"ScreenBridge-SetupHelper-{Guid.NewGuid():N}.exe");
                File.Copy(currentExe, helperPath, overwrite: true);
                var helperStart = new ProcessStartInfo(helperPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                helperStart.ArgumentList.Add(SetupApplySwitch);
                helperStart.ArgumentList.Add(eventName);
                helperStart.ArgumentList.Add(Environment.ProcessId.ToString());
                helperStart.ArgumentList.Add(pending.FilePath);
                helperStart.ArgumentList.Add(pending.Sha256);
                helperStart.ArgumentList.Add(targetDir);
                helperStart.ArgumentList.Add(relaunch ? "1" : "0");
                if (int.TryParse(Environment.GetEnvironmentVariable("SCREENBRIDGE_DESKTOP_PID"), out var frontendPid) && frontendPid > 0)
                    helperStart.ArgumentList.Add(frontendPid.ToString());
                if (Process.Start(helperStart) is null)
                    throw new InvalidOperationException(Text("无法启动安装更新程序。", "Could not start the setup updater."));
                return gate;
            }
            var needsElevation = !CanWriteDirectory(installDir);
            var start = new ProcessStartInfo(pending.FilePath)
            {
                Arguments = $"\"{ApplySwitch}\" \"{eventName}\" \"{currentExe}\" \"{pending.FilePath}\" \"{pending.Sha256}\" \"{(relaunch ? "1" : "0")}\" \"{(needsElevation ? "1" : "0")}\"",
                UseShellExecute = needsElevation,
                Verb = needsElevation ? "runas" : "",
                CreateNoWindow = !needsElevation
            };
            if (Process.Start(start) is null)
                throw new InvalidOperationException(Text("无法启动自更新程序。", "Could not start the self-updater."));
            return gate;
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    internal static void CleanupBackupAfterBoot()
    {
        try
        {
            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(currentExe)) return;
            var backup = currentExe + ".bak";
            if (File.Exists(backup)) File.Delete(backup);
            foreach (var helper in Directory.GetFiles(Path.GetTempPath(), "ScreenBridge-SetupHelper-*.exe"))
            {
                try { File.Delete(helper); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    static bool CanWriteDirectory(string directory)
    {
        var probe = Path.Combine(directory, $".sb-write-probe-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
