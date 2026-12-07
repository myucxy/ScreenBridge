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
        if (File.Exists(_credential) && File.Exists(state)) return;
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
        var temporary = _credential + ".pending";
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
        var document = JsonNode.Parse(File.ReadAllText(state))?.AsObject() ?? throw PairingFailed();
        if (document["root"] is not JsonObject identity)
        {
            identity = new JsonObject();
            document["root"] = identity;
        }
        if (identity["uniqueid"] is not null) return;
        identity["uniqueid"] = Guid.NewGuid().ToString("D");
        var temporary = state + ".pending";
        try
        {
            File.WriteAllText(temporary, document.ToJsonString());
            File.Move(temporary, state, overwrite: true);
        }
        finally { if (File.Exists(temporary)) try { File.Delete(temporary); } catch (IOException) { } }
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

    internal async Task Ensure(IPAddress receiver, string deviceId, Func<Task<VideoPairing>> requestPairing,CancellationToken cancellation=default)
    {
        using var sunshine = Open();
        var name = $"ScreenBridge {deviceId}";
        var legacyName = $"Wyse {deviceId}";
        using var clients = await Get(sunshine, "clients/list",cancellation);
        if (clients.RootElement.GetProperty("named_certs").EnumerateArray().Any(entry =>
            (entry.GetProperty("name").GetString() is var n && (n == name || n == legacyName)) && entry.GetProperty("enabled").GetBoolean()))
            return;

        using var csrf = await Get(sunshine, "csrf-token",cancellation);
        var token = csrf.RootElement.GetProperty("csrf_token").GetString() ?? throw PairingFailed();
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
                return;
            }
            await Task.Delay(pollMs,cancellation);
            pollMs = Math.Min(150, pollMs * 2);
        } while (timer.Elapsed < TimeSpan.FromSeconds(24));
        throw new InvalidOperationException(Text("接收端无法连接 Windows 串流端口。请检查两端是否在同一局域网，或打开「高级设置 → 允许专用网络连接」。",
            "The receiver could not reach the Windows streaming ports. Check the local network or select Advanced → Allow private LAN."));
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
        foreach(var entry in entries)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"clients/unpair")
            {
                Content=JsonContent.Create(new{uuid=entry.GetProperty("uuid").GetString()})
            };
            request.Headers.Add("X-CSRF-Token",token);
            using var response=await sunshine.SendAsync(request);
            if(!response.IsSuccessStatusCode)
                throw new InvalidOperationException(Text("无法撤销串流授权，请重试。", "Could not revoke streaming access. Try again."));
            using var result=await response.Content.ReadFromJsonAsync<JsonDocument>();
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
