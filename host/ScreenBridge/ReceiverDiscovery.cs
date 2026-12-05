using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;

namespace ScreenBridge;

static class ReceiverDiscovery
{
    internal sealed record Candidate(IPAddress Address,string DeviceId,bool Pairing);
    static readonly HttpClient DiscoveryHttp = new(new HttpClientHandler
    {
        UseProxy=false,
        AllowAutoRedirect=false,
        ServerCertificateCustomValidationCallback=(_, certificate, _, errors)=>certificate is not null&&
            (errors & SslPolicyErrors.RemoteCertificateNotAvailable)==0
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

    public static async Task<Candidate[]> Find()
    {
        var addresses=NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic=>nic.OperationalStatus==OperationalStatus.Up&&IsScanCandidateInterface(nic.NetworkInterfaceType,nic.Name,nic.Description))
            .SelectMany(nic=>nic.GetIPProperties().UnicastAddresses)
            .Where(entry=>entry.Address.AddressFamily==AddressFamily.InterNetwork)
            .SelectMany(entry=>Subnet(entry.Address,entry.PrefixLength)).Distinct().Take(762).ToArray();
        var found=new ConcurrentBag<Candidate>();
        await Parallel.ForEachAsync(addresses,new ParallelOptions{MaxDegreeOfParallelism=64},async (address,token)=>
        {
            try
            {
                using var response=await DiscoveryHttp.GetAsync($"https://{address}:47995/v1/info",token);
                if(!response.IsSuccessStatusCode)return;
                using var data=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                var root=data.RootElement;
                if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("protocol",out var protocol)||protocol.ValueKind!=JsonValueKind.String||
                    protocol.GetString()!="1.2"||!root.TryGetProperty("device_id",out var id)||id.ValueKind!=JsonValueKind.String||
                    id.GetString() is not {Length:32} device||!device.All(Uri.IsHexDigit)||
                    !root.TryGetProperty("fingerprint",out var fingerprint)||fingerprint.ValueKind!=JsonValueKind.String||
                    fingerprint.GetString() is not {Length:64} pin||!pin.All(Uri.IsHexDigit)||
                    !root.TryGetProperty("pairing",out var paired)||paired.ValueKind is not (JsonValueKind.True or JsonValueKind.False))return;
                found.Add(new Candidate(address,device,paired.GetBoolean()));
            }
            catch(Exception error) when(error is HttpRequestException or OperationCanceledException or JsonException or IOException){}
        });
        return found.OrderBy(entry=>entry.Address.ToString(),StringComparer.Ordinal).ToArray();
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
