using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace ScreenBridge;

static class ReceiverDiscovery
{
    internal sealed record Candidate(IPAddress Address,string DeviceId,string Fingerprint,string? Platform,bool CanPair)
    {
        // Older local pairings may only have the pinned fingerprint. An IP is not a device identity.
        internal bool MatchesSavedIdentity(string? fingerprint, string? deviceId) =>
            !string.IsNullOrEmpty(fingerprint) && StringComparer.OrdinalIgnoreCase.Equals(Fingerprint, fingerprint) &&
            (deviceId is null || StringComparer.OrdinalIgnoreCase.Equals(DeviceId, deviceId));
    }
    static readonly HttpRequestOptionsKey<string> PeerFingerprint = new("ScreenBridge.Discovery.PeerFingerprint");
    static readonly HttpClient DiscoveryHttp = new(new HttpClientHandler
    {
        UseProxy=false,
        AllowAutoRedirect=false,
        ServerCertificateCustomValidationCallback=(request, certificate, _, errors)=>
        {
            if(certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable)!=0)return false;
            request.Options.Set(PeerFingerprint,Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo())));
            return true;
        }
    }){Timeout=TimeSpan.FromMilliseconds(700),MaxResponseContentBufferSize=8_192};

    static readonly string[] VirtualAdapterHints = ["vEthernet", "Hyper-V", "WSL", "Docker", "VMware", "VirtualBox", "Tailscale", "ZeroTier", "TAP-Windows", "WireGuard", "Loopback"];

    internal static bool IsScanCandidateInterface(NetworkInterfaceType type, string name, string description)
    {
        if (type is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Wireless80211))
            return false;
        foreach (var hint in VirtualAdapterHints)
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase) || description.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    public static async Task<Candidate[]> Find(CancellationToken cancellation=default,IProgress<Candidate>? progress=null)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var addresses=await Task.Run(()=>
        {
            var adapters=NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic=>nic.OperationalStatus==OperationalStatus.Up&&IsScanCandidateInterface(nic.NetworkInterfaceType,nic.Name,nic.Description))
                .SelectMany(nic=>nic.GetIPProperties().UnicastAddresses)
                .Where(entry=>entry.Address.AddressFamily==AddressFamily.InterNetwork).ToArray();
            var local=adapters.Select(entry=>entry.Address).ToHashSet();
            return adapters.SelectMany(entry=>Subnet(entry.Address,entry.PrefixLength))
                .Where(address=>!local.Contains(address)).Distinct().Take(762).ToArray();
        },deadline.Token).ConfigureAwait(false);
        var found=new ConcurrentBag<Candidate>();
        try
        {
            await Parallel.ForEachAsync(addresses,new ParallelOptions{MaxDegreeOfParallelism=64,CancellationToken=deadline.Token},async (address,token)=>
            {
                if(await Probe(address,token).ConfigureAwait(false) is not { } candidate)return;
                found.Add(candidate);
                progress?.Report(candidate);
            }).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(!cancellation.IsCancellationRequested) { }
        cancellation.ThrowIfCancellationRequested();
        return found.OrderBy(entry=>entry.Address.ToString(),StringComparer.Ordinal).ToArray();
    }

    internal static async Task<Candidate?> Probe(IPAddress address,CancellationToken cancellation)
    {
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,$"https://{address}:47995/v1/info")
            { Version=HttpVersion.Version11,VersionPolicy=HttpVersionPolicy.RequestVersionExact };
            request.Headers.ConnectionClose=true;
            using var response=await DiscoveryHttp.SendAsync(request,cancellation).ConfigureAwait(false);
            if(response.StatusCode!=HttpStatusCode.OK||!request.Options.TryGetValue(PeerFingerprint,out var peer))return null;
            using var data=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false));
            return ParseCandidate(address,peer,data.RootElement);
        }
        catch(OperationCanceledException) when(!cancellation.IsCancellationRequested) { return null; }
        catch(Exception error) when(error is HttpRequestException or JsonException or IOException or CryptographicException) { return null; }
    }

    internal static Candidate? ParseCandidate(IPAddress address,string peer,JsonElement root)
    {
        if(root.ValueKind!=JsonValueKind.Object || ReadString("protocol") is not ("1.2" or "1.3") ||
            ReadString("device_id") is not { Length:32 } id || !id.All(Uri.IsHexDigit) ||
            peer.Length!=64 || !peer.All(Uri.IsHexDigit) || !StringComparer.OrdinalIgnoreCase.Equals(ReadString("fingerprint"),peer))return null;
        var platform=ReadString("platform");
        return new Candidate(address,id.ToLowerInvariant(),peer.ToLowerInvariant(),platform is "windows" or "linux" or "android" ? platform : null,
            root.TryGetProperty("short_pairing",out var pair) && pair.ValueKind==JsonValueKind.True);

        string? ReadString(string name)=>root.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
    }

    internal static IEnumerable<IPAddress> Subnet(IPAddress local,int prefix)
    {
        var bytes=local.GetAddressBytes();
        if(bytes.Length!=4||prefix is <1 or >30)return [];
        if(!(bytes[0]==10||bytes[0]==172&&bytes[1] is >=16 and <=31||bytes[0]==192&&bytes[1]==168||bytes[0]==169&&bytes[1]==254))return [];
        // Bound very large networks to the current /24. Manual IP works across routed private networks.
        var hostBits=32-Math.Max(24,prefix);
        var mask=(1<<hostBits)-1;
        var network=bytes[3]&~mask;
        return Enumerable.Range(1,mask-1).Where(offset=>network+offset!=bytes[3])
            .Select(offset=>new IPAddress(new byte[]{bytes[0],bytes[1],bytes[2],(byte)(network+offset)}));
    }
}
