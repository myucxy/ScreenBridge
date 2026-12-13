using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed class ManagedVideoPairing(string config, int videoPort = ManagedCapture.VideoPort, string? certOverride = null)
{
    const string Username = "wysehost";
    readonly string _credential = Path.Combine(config, "wyse-local-auth.dat");
    readonly string _cert = certOverride ?? Path.Combine(config, "credentials", "cacert.pem");
    public bool Configured => File.Exists(_credential) && File.Exists(_cert);

    public async Task Prepare(string executable, string settings)
    {
        var state = Path.Combine(config, "sunshine_state.json");
        if (File.Exists(state))
        {
            if (ReadState(state) is not null)
            {
                if (File.Exists(_credential)) return;
            }
            else File.Move(state, state + ".corrupt-" + Guid.NewGuid().ToString("N"));
        }
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { settings, "--creds", Username, password })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw PairingFailed();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(1000); } } catch { }
            throw PairingFailed();
        }
        if (process.ExitCode != 0) throw PairingFailed();
        if (!File.Exists(state) || ReadState(state) is null) throw PairingFailed();
        var temporary = $"{_credential}.{Guid.NewGuid():N}.pending";
        try
        {
            File.WriteAllText(temporary, MainWindow.Protect(password));
            File.Move(temporary, _credential, overwrite: true);
        }
        finally { if (File.Exists(temporary)) try { File.Delete(temporary); } catch (IOException) { } }
    }

    internal void PersistIdentity()
    {
        var state = Path.Combine(config, "sunshine_state.json");
        if (!File.Exists(state)) throw PairingFailed();
        var document = ReadState(state) ?? throw PairingFailed();
        if (document["root"] is not JsonObject identity)
        {
            identity = new JsonObject();
            document["root"] = identity;
        }
        if (identity["uniqueid"] is not null) return;
        identity["uniqueid"] = Guid.NewGuid().ToString("D");
        var temporary = $"{state}.{Guid.NewGuid():N}.pending";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, state, overwrite: true);
        }
        finally { if (File.Exists(temporary)) try { File.Delete(temporary); } catch (IOException) { } }
    }

    static JsonObject? ReadState(string path)
    {
        try { return JsonNode.Parse(File.ReadAllText(path)) as JsonObject; }
        catch (JsonException) { return null; }
    }

    HttpClient Open()
    {
        using var localCertificate = X509CertificateLoader.LoadCertificateFromFile(_cert);
        var hash = SHA256.HashData(localCertificate.RawData);
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Username}:{MainWindow.Unprotect(File.ReadAllText(_credential))}"));
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate is not null &&
                CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(certificate.RawData))
        };
        var sunshine = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{videoPort + 1}/api/"),
            Timeout = TimeSpan.FromSeconds(16)
        };
        sunshine.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        return sunshine;
    }

    public Task Ensure(BoxClient client, IPAddress receiver, string deviceId, CancellationToken cancellation=default) =>
        Ensure(receiver, deviceId, () => client.VideoPair(videoPort,cancellation),cancellation);

    internal async Task Ensure(IPAddress receiver, string deviceId, Func<Task<VideoPairing>> requestPairing,
        CancellationToken cancellation=default, bool replaceStaleAuthorization=false)
    {
        using var sunshine = Open();
        var name = $"ScreenBridge {deviceId}";
        var legacyName = $"Wyse {deviceId}";
        using var clients = await Get(sunshine, "clients/list",cancellation);
        var matching = clients.RootElement.GetProperty("named_certs").EnumerateArray()
            .Where(entry => entry.GetProperty("name").GetString() is var n && (n == name || n == legacyName)).ToArray();
        if (!replaceStaleAuthorization && matching.Any(entry => entry.GetProperty("enabled").GetBoolean()))
            return;

        using var csrf = await Get(sunshine, "csrf-token",cancellation);
        var token = csrf.RootElement.GetProperty("csrf_token").GetString() ?? throw PairingFailed();
        if (replaceStaleAuthorization) await RevokeEntries(sunshine, matching, token, cancellation);
        var pairing = await requestPairing();
        var timer = Stopwatch.StartNew();
        var pollMs = 75;
        do
        {
            using var pending = await Get(sunshine, "pin",cancellation);
            var requests = pending.RootElement.GetProperty("pairings").EnumerateArray().Where(entry =>
                IPAddress.TryParse(entry.GetProperty("address").GetString(), out var address) && address.MapToIPv4().Equals(receiver)).ToArray();
            if (requests.Length > 1) throw PairingFailed();
            if (requests.Length == 1)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "pin")
                {
                    Content = JsonContent.Create(new { pairing_id = requests[0].GetProperty("id").GetString(), pin = pairing.VideoPin, name })
                };
                request.Headers.Add("X-CSRF-Token", token);
                using var response = await sunshine.SendAsync(request,cancellation);
                if (!response.IsSuccessStatusCode) throw PairingFailed();
                using var result = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellation);
                if (result?.RootElement.GetProperty("status").GetBoolean() != true) throw PairingFailed();
                // Poll clients/list with fast backoff instead of blind 800 ms sleep.
                var confirm = Stopwatch.StartNew();
                var confirmMs = 50;
                while (confirm.Elapsed < TimeSpan.FromSeconds(2))
                {
                    using var updated = await Get(sunshine, "clients/list", cancellation);
                    if (updated.RootElement.GetProperty("named_certs").EnumerateArray().Any(entry =>
                        entry.GetProperty("name").GetString() == name && entry.GetProperty("enabled").GetBoolean()))
                        return;
                    await Task.Delay(confirmMs, cancellation);
                    confirmMs = Math.Min(150, confirmMs * 2);
                }
                throw PairingFailed();
            }
            await Task.Delay(pollMs,cancellation);
            pollMs = Math.Min(150, pollMs * 2);
        } while (timer.Elapsed < TimeSpan.FromSeconds(24));
        throw new InvalidOperationException(Text("等待接收端发起视频配对超时。请检查接收端播放器和版本；若串流端口不可达，请检查局域网设置。",
            "Timed out waiting for the receiver to start video pairing. Check the receiver player and version. If the streaming ports are unreachable, check the LAN settings."));
    }

    public async Task Revoke(string deviceId)
    {
        using var sunshine=Open();
        using var clients=await Get(sunshine,"clients/list");
        var entries=clients.RootElement.GetProperty("named_certs").EnumerateArray()
            .Where(entry=>entry.GetProperty("name").GetString() is var n && (n==$"ScreenBridge {deviceId}" || n==$"Wyse {deviceId}")).ToArray();
        if(entries.Length==0)return;
        using var csrf=await Get(sunshine,"csrf-token");
        var token=csrf.RootElement.GetProperty("csrf_token").GetString()??throw PairingFailed();
        await RevokeEntries(sunshine,entries,token,CancellationToken.None);
    }

    static async Task RevokeEntries(HttpClient sunshine, JsonElement[] entries, string token, CancellationToken cancellation)
    {
        foreach(var entry in entries)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"clients/unpair")
            {
                Content=JsonContent.Create(new{uuid=entry.GetProperty("uuid").GetString()})
            };
            request.Headers.Add("X-CSRF-Token",token);
            using var response=await sunshine.SendAsync(request,cancellation);
            if(!response.IsSuccessStatusCode)
                throw new InvalidOperationException(Text("无法撤销串流授权，请重试。", "Could not revoke streaming access. Try again."));
            using var result=await response.Content.ReadFromJsonAsync<JsonDocument>(cancellation);
            if(result?.RootElement.GetProperty("status").GetBoolean()!=true)
                throw new InvalidOperationException(Text("无法撤销串流授权，请重试。", "Could not revoke streaming access. Try again."));
        }
    }

    static async Task<JsonDocument> Get(HttpClient sunshine, string path,CancellationToken cancellation=default)
    {
        using var response = await sunshine.GetAsync(path,cancellation);
        if (!response.IsSuccessStatusCode) throw PairingFailed();
        return await response.Content.ReadFromJsonAsync<JsonDocument>(cancellation) ?? throw PairingFailed();
    }

    static InvalidOperationException PairingFailed() => new(Text("Sunshine 视频配对失败，请在 Windows 重试。", "Sunshine video pairing failed. Retry on Windows."));
}
