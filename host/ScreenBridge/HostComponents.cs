using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Xml;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

static class HostComponents
{
    static readonly HttpClient ProbeClient = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(2),
    };

    internal sealed record Readiness(bool Sunshine, WindowsDisplay.Target? Display, bool DriverPresent, IPAddress? Address)
    {
        public string Describe()
        {
            var address = Address?.ToString() ?? Text("未检测到", "Unavailable");
            var service = Sunshine ? Text("Sunshine 已就绪", "Sunshine is ready") : Text("Sunshine 尚未响应", "Sunshine is not responding");
            var screen = Display is not null
                ? Text($"虚拟副屏已启用（{Display.Name}）", $"Virtual secondary display is active ({Display.Name})")
                : DriverPresent
                    ? Text("驱动已安装。请在「显示设置」中启用虚拟副屏。", "The driver is installed. Enable its virtual secondary display in Display settings.")
                    : Text("请先用虚拟显示驱动管理工具安装驱动。", "Install the virtual display driver with Virtual Driver Control first.");
            return $"{service} · {Text("Windows 地址", "Windows address")} {address}\n{screen}";
        }
    }

    public static async Task<Readiness> CheckAsync(IPAddress? receiver, int port=47989)
    {
        var address = LocalAddress(receiver);
        var sunshine = await SunshineResponds(address ?? IPAddress.Loopback, port);
        return new(sunshine, WindowsDisplay.Find(), WindowsDisplay.DriverPresent(), address);
    }

    public static async Task<Readiness> StartAndCheckAsync(IPAddress? receiver, bool enableSecondary = true)
    {
        var status = await CheckAsync(receiver);
        if (!status.Sunshine)
        {
            var result = await StartServiceAsync(elevate: false);
            if (result == 5)
                result = await StartServiceAsync(elevate: true);
            if (result == 1060)
                throw new InvalidOperationException(Text("本机还没有安装 Sunshine。请先安装一次。", "Install Sunshine once on this computer."));
            if (result is not (0 or 1056))
                throw new InvalidOperationException(Text($"Sunshine 服务启动失败（Windows 错误 {result}）。", $"Sunshine could not start (Windows error {result})."));

            var deadline = Stopwatch.StartNew();
            do
            {
                await Task.Delay(400);
                status = await CheckAsync(receiver);
            } while (!status.Sunshine && deadline.Elapsed < TimeSpan.FromSeconds(18));
        }

        if (enableSecondary && status.Display is null && WindowsDisplay.TryEnableSecondary())
            status = await CheckAsync(receiver);
        return status;
    }

    internal static bool IsSunshineResponse(Stream response, string? expectedName=null)
    {
        using var reader = XmlReader.Create(response, new XmlReaderSettings { MaxCharactersInDocument = 32768, DtdProcessing = DtdProcessing.Prohibit });
        reader.MoveToContent();
        if (reader.LocalName != "root" || reader.GetAttribute("status_code") != "200")
            return false;
        return expectedName is null || reader.ReadToDescendant("hostname") && reader.ReadElementContentAsString() == expectedName;
    }

    internal static async Task<bool> SunshineResponds(IPAddress address, int port, string? expectedName=null, CancellationToken cancellation=default)
    {
        try
        {
            using var response = await ProbeClient.GetAsync($"http://{address}:{port}/serverinfo", cancellation);
            if (response.StatusCode != HttpStatusCode.OK)
                return false;
            using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            return IsSunshineResponse(stream,expectedName);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or XmlException)
        {
            return false;
        }
    }

    internal static IPAddress? LocalAddress(IPAddress? receiver)
    {
        if (receiver is { AddressFamily: AddressFamily.InterNetwork })
        {
            if (IPAddress.IsLoopback(receiver)) return IPAddress.Loopback;
            try
            {
                using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                route.Connect(receiver, 47995);
                if (route.LocalEndPoint is IPEndPoint bound)
                    return bound.Address;
            }
            catch (SocketException) { }
        }

        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && address.GetAddressBytes()[0] != 169);
    }

    static async Task<int> StartServiceAsync(bool elevate)
    {
        var command = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = elevate,
            CreateNoWindow = !elevate,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        if (elevate) command.Verb = "runas";
        command.ArgumentList.Add("start");
        command.ArgumentList.Add("SunshineService");
        try
        {
            using var process = Process.Start(command) ?? throw new InvalidOperationException(Text("无法发出 Sunshine 启动请求。", "Could not request Sunshine startup."));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await process.WaitForExitAsync(timeout.Token);
            return process.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException(Text("Sunshine 启动需要管理员确认。", "Approve the administrator prompt to start Sunshine."), ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new InvalidOperationException(Text("等待 Sunshine 启动超时。", "Timed out waiting for Sunshine to start."), ex);
        }
    }
}
