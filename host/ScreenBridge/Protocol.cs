using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenBridge;

public sealed record Profile(int Width, int Height, int Fps, int BitrateKbps,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? QualityMode = null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool PerformanceOverlay = false)
{
    // Older receivers reject unknown request fields, even when set to false.
    internal Profile ForReceiver(BoxInfo? info, bool enabled) =>
        this with { PerformanceOverlay = enabled && info?.PerformanceOverlay == true };
}
public sealed record ExternalCastInfo(string Protocol, string Connector, string State, string? Title = null, long StartedAt = 0);
public sealed record CastCapabilityInfo(bool Airplay = false, bool Dlna = false, bool Available = false, string? Target = null, string? Reason = null);
public sealed record BoxStatus(string DeviceId, long DisplayGeneration, string State, DisplayInfo Display, Profile? StreamProfile,
    string? LastError, string? Host, bool Paired, string? RequestId, string? Layout, DisplayInfo[]? Displays=null,
    string? PowerState=null, int? IdleSeconds=null, OutputStatus[]? Outputs=null, string? HostDisplay=null, string? Usage=null,
    bool? PlaybackSupported=null, string[]? PlaybackBlockers=null, ExternalCastInfo? ExternalCast=null, CastCapabilityInfo? Cast=null,
    int PerOutputMaxBitrateKbps=0, bool SplitPlayback=false,DisplayInfo[]? SplitDisplays=null,
    int SplitMaxWidth=0,int SplitMaxHeight=0,int SplitBudgetKbps=0,ReceiverConfig? Config=null,DisplayInfo[]? Published=null)
{
    internal bool UsesPublishedLayout => Config?.Layouts is {Length:>0};
    internal bool HasActivePublishedLayout(DisplayInfo display) =>
        Published?.Any(region => region.Parent == display.Connector &&
            StringComparer.OrdinalIgnoreCase.Equals(region.EdidSha256 ?? "", display.EdidSha256 ?? "")) == true;
    internal DisplayInfo[] SelectableDisplays => !UsesPublishedLayout ? Displays??[] : (Displays??[])
        .Where(display=>!HasActivePublishedLayout(display))
        .Concat(Published??[]).ToArray();
    internal int SplitWidthLimit=>SplitMaxWidth>0?SplitMaxWidth:1920;
    internal int SplitHeightLimit=>SplitMaxHeight>0?SplitMaxHeight:1920;
}
public sealed record StagedUpdateInfo(string Version, string Asset, string Sha256, string StagedAt, string Source, string? JobId = null);
public sealed record LastUpdateResult(string? JobId, string? Version, string Status, string? Error, string At);
public sealed record UpdateStageResponse(bool Ok, StagedUpdateInfo? StagedUpdate);
public sealed record UpdateApplyResponse(bool Ok, string JobId, string Version);
public sealed record HardwareProfileInfo(string? Vendor = null, string? VaapiDriver = null, string[]? Codecs = null, bool HardwareDecode = true, int MaxBitrateKbps = 0, string? Model = null, bool LegacyIntelXorg = false);
public sealed record BoxInfo(string DeviceId, string Fingerprint, bool Pairing, bool AlternateStreaming = false, bool OutputStreaming = false, bool HostDisplayPower=false, bool ExactOutputModes=false,
    bool ShortPairing=false, bool ExclusiveSession=false, string? Version=null, bool UpdateSupported=false, bool HasBundledPlayer=false, bool Updating=false,
    StagedUpdateInfo? StagedUpdate=null, LastUpdateResult? LastUpdate=null, string? Platform=null, bool? PlaybackSupported=null, bool TouchReturn=false, bool QualityModes=false,
    HardwareProfileInfo? Hardware=null, bool TouchStream=false, bool PerOutputSharing=false, bool SplitDisplayPreview=false,
    bool ConfigSync=false,bool SharedRegions=false,bool DisplayOrientation=false,bool? DisplayWake=null, bool PerformanceOverlay=false);
public sealed record OutputStatus(string Connector, string State, Profile? StreamProfile = null, string? LastError = null,
    string? Codec = null, string? Decoder = null, long ConnectMs = 0, bool Occupied = false, string? PowerState = null, OutputStats? Stats = null);
public sealed record VideoPairing(string VideoPin);

public static class Profiles
{
    public static readonly Profile Baseline = new(1920, 1080, 60, 20000);
    public static readonly Profile[] Catalog = [
        new(3840,2160,60,60000),
        new(2560,1440,75,40000),
        new(2560,1440,60,30000),
        new(1920,1080,75,25000),
        Baseline
    ];
    public static bool Supports(Mode mode, Profile profile) => mode.Width == profile.Width && mode.Height == profile.Height &&
        (Math.Abs(mode.Rate-profile.Fps)<=0.2 || (profile.Fps==60 && Math.Abs(mode.Rate-59)<=0.2) || (profile.Fps==59 && Math.Abs(mode.Rate-60)<=0.2));
    public static Profile[] Available(DisplayInfo display, IEnumerable<Mode> windows, bool experimental) => Catalog.Where(profile =>
        (experimental || profile.Fps <= 60) && (display.Modes ?? []).Any(m => Supports(m,profile)) && windows.Any(m => Supports(m,profile))).ToArray();
    public static int? RecommendDpi(DisplayInfo display, Profile profile)
    {
        var minSize=display.Parent is null?50:10;
        if(display.WidthMm < minSize || display.WidthMm > 2500 || display.HeightMm < minSize || display.HeightMm > 2500) return null;
        var ppi = Math.Sqrt((double)profile.Width*profile.Width+(double)profile.Height*profile.Height) /
            (Math.Sqrt((double)display.WidthMm*display.WidthMm+(double)display.HeightMm*display.HeightMm)/25.4);
        return ppi switch { <100=>100, <120=>125, <155=>150, <200=>175, _=>200 };
    }
}

public sealed partial class BoxClient : IDisposable
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower };
    readonly HttpClient _http;
    readonly string _token;
    readonly object _leaseLock=new();
    Lease? _lease;
    long _powerSequence;
    sealed record Lease(string Id,CancellationTokenSource Stop,bool Shared);
    const string LeaseHeader="X-ScreenBridge-Lease";
    internal System.Net.IPAddress Address { get; }
    internal string Fingerprint { get; }
    internal string PairingToken => _token;
    public BoxClient(string ip, string fingerprint, string token="")
    {
        if(!System.Net.IPAddress.TryParse(ip,out var address) || address.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork) throw new ArgumentException(UiLanguage.Text("请输入接收端的 IPv4 地址。", "Enter the receiver IPv4 address."));
        fingerprint=string.Concat(fingerprint.Where(c=>!char.IsWhiteSpace(c)&&c!=':')).ToLowerInvariant();
        if(fingerprint.Length!=64 || !fingerprint.All(Uri.IsHexDigit)) throw new ArgumentException(UiLanguage.Text("请从接收端屏幕核对完整的 64 位指纹。", "Verify the full 64-character fingerprint on the receiver display."));
        var expected=Convert.FromHexString(fingerprint);
        var handler=new HttpClientHandler { UseProxy=false, AllowAutoRedirect=false, ServerCertificateCustomValidationCallback=(_,cert,_,_)=>
            cert!=null && CryptographicOperations.FixedTimeEquals(expected,SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo())) };
        _http=new HttpClient(handler) { BaseAddress=new Uri($"https://{address}:47995"), Timeout=Timeout.InfiniteTimeSpan };
        _token=token;
        Address=address;
        Fingerprint=fingerprint;
    }
    internal BoxClient AtAddress(System.Net.IPAddress address)=>new(address.ToString(),Fingerprint,_token);
    internal static bool IsIdentityMismatch(Exception error)
    {
        var current=error;
        for(var depth=0;depth<8&&current is not null;depth++,current=current.InnerException)
            if(current is System.Security.Authentication.AuthenticationException)return true;
        return false;
    }
    internal static string? ResponseError(JsonElement body)
    {
        if(body.ValueKind!=JsonValueKind.Object || !body.TryGetProperty("error",out var error) || error.ValueKind!=JsonValueKind.String) return null;
        var code=error.GetString();
        return code=="OUTPUT_PIXEL_LIMIT" && body.TryGetProperty("reason",out var reason) &&
            reason.ValueKind==JsonValueKind.String && reason.ValueEquals("software_decode") ? "OUTPUT_SOFTWARE_PIXEL_LIMIT" : code;
    }
    async Task<T> Send<T>(HttpMethod method,string path,object? payload=null,CancellationToken cancellation=default,string? leaseOverride=null,TimeSpan? timeout=null,bool includeSharing=true,
        (string Name,string Value)[]? headers=null)
    {
        using var request=new HttpRequestMessage(method,path);
        if(_token.Length!=0) request.Headers.Authorization=new("Bearer",_token);
        request.Headers.Add("X-ScreenBridge-Client","3");
        request.Headers.Add("X-ScreenBridge-Config","5");
        string? lease;
        bool leaseShared;
        lock(_leaseLock){ lease=leaseOverride??_lease?.Id; leaseShared=_lease?.Shared??true; }
        if(includeSharing&&(leaseShared||path=="/v3/lease/acquire")) request.Headers.Add("X-ScreenBridge-Sharing","per-output");
        if(lease is not null)request.Headers.Add(LeaseHeader,lease);
        if(headers is not null)foreach(var (name,value) in headers)request.Headers.Add(name,value);
        if(payload!=null) request.Content=JsonContent.Create(payload, options:Json);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout??TimeSpan.FromSeconds(23));
        using var response=await _http.SendAsync(request,deadline.Token).ConfigureAwait(false);
        if(!response.IsSuccessStatusCode)
        {
            var body=await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            string? code=null;
            try
            {
                using var doc=JsonDocument.Parse(body);
                code=ResponseError(doc.RootElement);
            }
            catch(JsonException) { }
            throw new BoxRequestException(string.IsNullOrWhiteSpace(code) ? $"HTTP {(int)response.StatusCode}" : code);
        }
        return (await response.Content.ReadFromJsonAsync<T>(Json,deadline.Token).ConfigureAwait(false)) ?? throw new InvalidOperationException(UiLanguage.Text("接收端未返回有效数据。", "The receiver returned no valid data."));
    }
    public Task<BoxInfo> Info(CancellationToken cancellation=default)=>Send<BoxInfo>(HttpMethod.Get,"/v1/info",cancellation:cancellation);
    internal Task<SplitPreview> PreviewSplit(long generation,DisplaySplitPlan plan,CancellationToken cancellation=default)=>
        Send<SplitPreview>(HttpMethod.Post,"/v4/display/split/preview",new {display_generation=generation,plan=plan with {Edid=plan.Edid??""}},cancellation);
    internal Task<BoxStatus> ApplySplit(long generation,DisplaySplitPlan? plan,CancellationToken cancellation=default)=>
        Send<BoxStatus>(HttpMethod.Put,"/v4/display/split",new {display_generation=generation,plan=plan is null?null:plan with {Edid=plan.Edid??""}},cancellation);
    public async Task<string> Pair(string pin,CancellationToken cancellation=default)
    {
        if(pin.Length!=6||!pin.All(char.IsAsciiDigit)) throw new ArgumentException(UiLanguage.Text("请输入六位连接码。", "Enter the six-digit pairing code."));
        var response=await Send<Dictionary<string,string>>(HttpMethod.Post,"/v1/pair",new{pin},cancellation);
        if(!response.TryGetValue("token",out var token)||string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException(UiLanguage.Text("接收端未返回有效配对凭据。", "The receiver did not return a valid pairing token."));
        return token;
    }
    public Task<BoxStatus> Status(CancellationToken cancellation=default)=>Send<BoxStatus>(HttpMethod.Get,"/v1/status",cancellation:cancellation);
    public Task<BoxStatus> WakeDisplay(CancellationToken cancellation=default)=>Send<BoxStatus>(HttpMethod.Post,"/v1/display/wake",cancellation:cancellation);
    public Task<BoxStatus> SetIdleTimeout(int seconds,CancellationToken cancellation=default)=>Send<BoxStatus>(HttpMethod.Put,"/v1/display/power",new {idle_seconds=seconds},cancellation:cancellation);
    internal Task<BoxStatus> HostDisplayPower(HostDisplayState power,string leaseId,CancellationToken cancellation=default)
    {
        bool shared;
        lock(_leaseLock)
        {
            if(_lease is not { } lease || lease.Id!=leaseId)throw new BoxRequestException("SESSION_EXPIRED");
            shared=lease.Shared;
        }
        // Older receivers enforce the original JSON schema and ignore new headers.
        var state=power is HostDisplayState.Off or HostDisplayState.Suspended ? "off" : "on";
        var mode=power switch { HostDisplayState.Locked=>"locked", HostDisplayState.Suspended=>"suspended", _=>state };
        var sequence=Interlocked.Increment(ref _powerSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Send<BoxStatus>(HttpMethod.Put,"/v2/display/host-power",new {state},cancellation,leaseOverride:leaseId,includeSharing:shared,
            headers:[("X-ScreenBridge-Power-Sequence",sequence),("X-ScreenBridge-Power-Mode",mode)]);
    }
    public Task<BoxStatus> Presence(string state,CancellationToken cancellation=default)=>Send<BoxStatus>(HttpMethod.Put,"/v1/host/presence",new{state},cancellation);
    public Task<VideoPairing> VideoPair(int videoPort=0,CancellationToken cancellation=default)=>Send<VideoPairing>(HttpMethod.Post,"/v1/video/pair",videoPort==0?null:new{video_port=videoPort},cancellation);
    internal Task<VideoPairing> PairOutput(long generation, DisplayLayoutPlan.Route route,CancellationToken cancellation=default) =>
        Send<VideoPairing>(HttpMethod.Post, "/v2/output/pair", new OutputRequest(route.Connector, route.Edid ?? "", generation, route.VideoPort,ClaimId:ClaimId(route.Connector)),cancellation);
    // Use the same capability snapshot for every route in this apply batch.
    internal Task<BoxStatus> ApplyOutput(long generation, DisplayLayoutPlan.Route route, CancellationToken cancellation, bool overlaySupported)
    {
        var profile = route.Profile with { PerformanceOverlay = overlaySupported };
        return Send<BoxStatus>(HttpMethod.Put, "/v2/output/apply", new OutputRequest(route.Connector, route.Edid ?? "", generation, route.VideoPort, profile, ClaimId(route.Connector)), cancellation);
    }
    internal Task<BoxStatus> StopOutput(string connector,CancellationToken cancellation=default,bool keepCover=false) =>
        Send<BoxStatus>(HttpMethod.Post, "/v2/output/stop", new { connector },cancellation,
            headers:StopHeaders(connector,keepCover));
    public Task<BoxStatus> Apply(long generation,Profile profile,string layout="extend",int videoPort=0,CancellationToken cancellation=default,bool overlay=false,BoxInfo? info=null)
    {
        var wireProfile = profile.ForReceiver(info, overlay);
        var request=new ApplyRequest(Guid.NewGuid().ToString("N"),generation,wireProfile,layout,videoPort);
        return Send<BoxStatus>(HttpMethod.Put,"/v1/session/apply",request,cancellation);
    }

    sealed record ApplyRequest(string RequestId,long DisplayGeneration,Profile StreamProfile,string Layout,
        [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] int VideoPort);
    sealed record OutputRequest(string Connector, string EdidSha256, long DisplayGeneration, int VideoPort,
        [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Profile? StreamProfile = null,
        [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? ClaimId = null);
    public Task<BoxStatus> Stop(CancellationToken cancellation=default)=>Send<BoxStatus>(HttpMethod.Post,"/v1/session/stop",cancellation:cancellation);
    public Task<Dictionary<string,object>> Unpair(CancellationToken cancellation=default)=>Send<Dictionary<string,object>>(HttpMethod.Post,"/v1/unpair",cancellation:cancellation);
    internal Task<UpdateStageResponse> FetchReceiverUpdate(string tag,string asset,string? version=null,CancellationToken cancellation=default)=>
        Send<UpdateStageResponse>(HttpMethod.Post,"/v3/update/fetch",new {tag,asset,version},cancellation,timeout:TimeSpan.FromSeconds(45));
    internal async Task<UpdateStageResponse> StageReceiverUpdate(string debPath,string assetName,string? version,byte[] sumsBytes,byte[] sigBytes,CancellationToken cancellation=default)
    {
        await using var file=File.OpenRead(debPath);
        using var request=new HttpRequestMessage(HttpMethod.Post,"/v3/update/stage");
        if(_token.Length!=0) request.Headers.Authorization=new("Bearer",_token);
        request.Headers.Add("X-ScreenBridge-Client","3");
        request.Headers.Add("X-ScreenBridge-Sharing","per-output");
        request.Headers.Add("X-ScreenBridge-Update-Asset",assetName);
        if(!string.IsNullOrWhiteSpace(version))request.Headers.Add("X-ScreenBridge-Update-Version",version);
        request.Headers.Add("X-ScreenBridge-Update-Sums",Convert.ToBase64String(sumsBytes));
        request.Headers.Add("X-ScreenBridge-Update-Sig",Convert.ToBase64String(sigBytes));
        request.Content=new StreamContent(file);
        request.Content.Headers.ContentType=new("application/octet-stream");
        using var uploadTimeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        uploadTimeout.CancelAfter(TimeSpan.FromSeconds(85));
        using var response=await _http.SendAsync(request,uploadTimeout.Token).ConfigureAwait(false);
        if(!response.IsSuccessStatusCode)
        {
            var body=await response.Content.ReadAsStringAsync(uploadTimeout.Token).ConfigureAwait(false);
            string? code=null;
            try
            {
                using var doc=JsonDocument.Parse(body);
                if(doc.RootElement.ValueKind==JsonValueKind.Object&&doc.RootElement.TryGetProperty("error",out var err)&&err.ValueKind==JsonValueKind.String)
                    code=err.GetString();
            }
            catch(JsonException) { }
            throw new BoxRequestException(string.IsNullOrWhiteSpace(code) ? $"HTTP {(int)response.StatusCode}" : code);
        }
        return (await response.Content.ReadFromJsonAsync<UpdateStageResponse>(Json,uploadTimeout.Token).ConfigureAwait(false))
            ?? throw new InvalidOperationException(UiLanguage.Text("接收端未返回有效数据。","The receiver returned no valid data."));
    }
    internal Task<UpdateApplyResponse> ApplyReceiverUpdate(CancellationToken cancellation=default)=>
        Send<UpdateApplyResponse>(HttpMethod.Post,"/v3/update/apply",cancellation:cancellation);
    internal Task<Dictionary<string,bool>> CancelStagedReceiverUpdate(CancellationToken cancellation=default)=>
        Send<Dictionary<string,bool>>(HttpMethod.Delete,"/v3/update/stage",cancellation:cancellation);
    internal bool HasLease { get { lock(_leaseLock)return _lease is not null; } }

    internal string? TouchLeaseId { get { lock(_leaseLock)return _lease?.Id; } }

    internal Task<ReceiverTouchBatch> PollTouch(string connector,int videoPort,string leaseId,CancellationToken cancellation) =>
        Send<ReceiverTouchBatch>(HttpMethod.Post,"/v3/touch/poll",new {connector,video_port=videoPort},cancellation,leaseId,TimeSpan.FromMilliseconds(900));

    internal async IAsyncEnumerable<ReceiverTouchBatch> StreamTouchAsync(
        string connector,
        int videoPort,
        string leaseId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v3/touch/stream")
        {
            Content = JsonContent.Create(new { connector, video_port = videoPort }, options: Json)
        };
        if (_token.Length != 0) request.Headers.Authorization = new("Bearer", _token);
        if (!string.IsNullOrEmpty(leaseId)) request.Headers.Add("X-ScreenBridge-Lease", leaseId);

        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectTimeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            try
            {
                var body = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>(Json, connectTimeout.Token).ConfigureAwait(false);
                if (body is not null) body.TryGetValue("error", out code);
            }
            catch (JsonException) { }
            throw new BoxRequestException(string.IsNullOrWhiteSpace(code) ? $"HTTP {(int)response.StatusCode}" : code);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096);
        while (!cancellation.IsCancellationRequested)
        {
            using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            readDeadline.CancelAfter(TimeSpan.FromSeconds(3));
            var line = await ReadBoundedLineAsync(reader, maxChars: 65_536, readDeadline.Token).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            var batch = JsonSerializer.Deserialize<ReceiverTouchBatch>(line, Json);
            if (batch is null) continue;
            yield return batch;
        }
    }

    static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxChars, CancellationToken cancellation)
    {
        var sb = new System.Text.StringBuilder(256);
        var buf = new char[1];
        while (true)
        {
            var n = await reader.ReadAsync(buf.AsMemory(), cancellation).ConfigureAwait(false);
            if (n == 0) return sb.Length == 0 ? null : sb.ToString();
            var ch = buf[0];
            if (ch == '\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }
            if (sb.Length >= maxChars)
                throw new InvalidOperationException("Touch stream frame exceeded maximum allowed size.");
            sb.Append(ch);
        }
    }

    internal async Task AcquireLease(CancellationToken cancellation,bool shared=true)
    {
        cancellation.ThrowIfCancellationRequested();
        Lease? existing;
        lock(_leaseLock)existing=_lease;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        if(existing is not null && existing.Shared == shared)
        {
            await Send<Dictionary<string,bool>>(HttpMethod.Post,"/v3/lease/keepalive",cancellation:timeout.Token,leaseOverride:existing.Id,includeSharing:existing.Shared);
            return;
        }
        if(existing is not null)
        {
            await ReleaseLease(timeout.Token).ConfigureAwait(false);
        }
        var id=Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        try
        {
            var data=await Send<Dictionary<string,string>>(HttpMethod.Post,"/v3/lease/acquire",new {id},timeout.Token,includeSharing:shared);
            if(!data.TryGetValue("lease",out var acknowledged)||acknowledged!=id)throw new BoxRequestException("SESSION_EXPIRED");
            cancellation.ThrowIfCancellationRequested();
        }
        catch(Exception error) when(error is not BoxRequestException {Code:"RECEIVER_IN_USE" or "AUTH_EXPIRED"})
        {
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await Send<Dictionary<string,bool>>(HttpMethod.Post,"/v3/lease/release",cancellation:cleanup.Token,leaseOverride:id,includeSharing:shared); }
            catch(Exception cleanupError) when(cleanupError is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or JsonException) { }
            throw;
        }
        Lease newLease;
        lock(_leaseLock)
        {
            if(_lease?.Id==id)return;
            _lease?.Stop.Cancel();
            _lease=newLease=new(id,new CancellationTokenSource(),shared);
        }
        _=KeepLeaseAlive(newLease);
    }

    // An approved whole-screen/split transition keeps its reservation. Switching
    // modes by releasing first would briefly expose the approved slot to others.
    internal async Task SwitchLayoutLease(bool shared,CancellationToken cancellation)
    {
        Lease? current;
        lock(_leaseLock)current=_lease;
        if(current is null)throw new BoxRequestException("SESSION_EXPIRED");
        if(current.Shared==shared)return;
        var reply=await Send<Dictionary<string,string>>(HttpMethod.Post,"/v3/lease/acquire",new {id=current.Id},
            cancellation,leaseOverride:current.Id,timeout:TimeSpan.FromSeconds(5),includeSharing:shared).ConfigureAwait(false);
        if(reply.GetValueOrDefault("lease")!=current.Id)throw new BoxRequestException("SESSION_EXPIRED");
        Lease next;
        lock(_leaseLock)
        {
            if(_lease!=current)throw new BoxRequestException("SESSION_EXPIRED");
            _lease=next=new(current.Id,new CancellationTokenSource(),shared);
            current.Stop.Cancel();
        }
        _=KeepLeaseAlive(next);
    }

    async Task KeepLeaseAlive(Lease lease)
    {
        var alive=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while(!lease.Stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(4),lease.Stop.Token).ConfigureAwait(false);
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(lease.Stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    await Send<Dictionary<string,bool>>(HttpMethod.Post,"/v3/lease/keepalive",cancellation:deadline.Token,leaseOverride:lease.Id,includeSharing:lease.Shared).ConfigureAwait(false);
                    alive.Restart();
                }
                catch(BoxRequestException error) when(error.Code is "SESSION_EXPIRED" or "RECEIVER_IN_USE" or "AUTH_EXPIRED") { break; }
                catch(Exception error) when(error is HttpRequestException or OperationCanceledException or IOException or JsonException or InvalidOperationException)
                {
                    if(alive.Elapsed>=TimeSpan.FromSeconds(30))break;
                }
            }
        }
        catch(OperationCanceledException) when(lease.Stop.IsCancellationRequested) { }
        finally
        {
            lock(_leaseLock)
            {
                if(_lease==lease){_lease=null;_regionClaims.Clear();}
                lease.Stop.Dispose();
            }
        }
    }

    internal async Task ReleaseLease(CancellationToken cancellation=default)
    {
        var ended=EndLease();
        if(ended is null)return;
        await Send<Dictionary<string,bool>>(HttpMethod.Post,"/v3/lease/release",cancellation:cancellation,leaseOverride:ended).ConfigureAwait(false);
    }

    internal void ClearLocalLease()=>EndLease();

    string? EndLease()
    {
        lock(_leaseLock)
        {
            var ended=_lease;
            _lease=null;
            _regionClaims.Clear();
            ended?.Stop.Cancel();
            return ended?.Id;
        }
    }

    public void Dispose(){EndLease();_http.Dispose();}
}
