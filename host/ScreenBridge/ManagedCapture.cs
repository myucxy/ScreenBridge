using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

sealed class ManagedCapture(string settingsFolder) : IDisposable
{
    public const int VideoPort = 48989;

    public sealed record VerifiedHost(string Sha256, string PrimaryMonitorId, Guid PrimaryOutputId,
        string VirtualDeviceId, string VirtualMonitorId, Guid VirtualOutputId);

    string BindingPath => File.Exists(Path.Combine(settingsFolder,"capture-binding.json"))
        ? Path.Combine(settingsFolder,"capture-binding.json") : Path.Combine(settingsFolder,"verified-capture.json");
    readonly string _root = Path.Combine(settingsFolder, "capture");
    Process? _process;
    int _servicePort;
    IntPtr _job;
    string? _layout;
    VerifiedHost? _record;
    bool _disposed;

    public bool Available => File.Exists(BindingPath);
    public string LogPath => _servicePort != 0 && File.Exists(CaptureService.SlotLogPath(_servicePort))
        ? CaptureService.SlotLogPath(_servicePort)
        : Path.Combine(_root,"config","sunshine.log");
    public ManagedVideoPairing Pairing => new(Path.Combine(_root,"config"), VideoPort,
        _servicePort != 0 && File.Exists(CaptureService.SlotCertPath(_servicePort)) ? CaptureService.SlotCertPath(_servicePort) : null);
    public bool IsReady(string layout) => _layout == layout && Running;
    internal bool ServiceBacked => _servicePort != 0;

    VerifiedHost ReadVerification() => JsonSerializer.Deserialize<VerifiedHost>(File.ReadAllText(BindingPath)) ??
        throw new InvalidOperationException(Text("Sunshine 验收记录无效。", "The Sunshine verification record is invalid."));

    public void VerifyDisplay(string layout) => ResolveOutput(_record ?? ReadVerification(), layout);

    static Guid ResolveOutput(VerifiedHost verification, string layout)
    {
        if (verification.PrimaryOutputId == Guid.Empty || verification.VirtualOutputId == verification.PrimaryOutputId)
            throw new InvalidOperationException(Text("验收记录中的主屏和副屏标识无效。", "The verified primary and secondary display identifiers are invalid."));

        if (layout == "mirror")
        {
            if (!string.IsNullOrWhiteSpace(verification.PrimaryMonitorId) &&
                StringComparer.OrdinalIgnoreCase.Equals(WindowsDisplay.PrimaryMonitorId(), verification.PrimaryMonitorId))
                return verification.PrimaryOutputId;
            throw new InvalidOperationException(Text("Windows 主屏身份已变化，请重新验收采集。", "The Windows primary display changed. Verify capture again."));
        }

        var display = WindowsDisplay.Find();
        if (display is not null && verification.VirtualOutputId!=Guid.Empty && !string.IsNullOrWhiteSpace(verification.VirtualMonitorId) &&
            StringComparer.OrdinalIgnoreCase.Equals(display.Id, verification.VirtualDeviceId) &&
            StringComparer.OrdinalIgnoreCase.Equals(display.MonitorId, verification.VirtualMonitorId))
            return verification.VirtualOutputId;
        throw new InvalidOperationException(Text("已验收的 Windows 虚拟副屏不可用。", "The verified Windows virtual secondary display is unavailable."));
    }

    public async Task EnsureStarted(string layout, IPAddress? receiver,CancellationToken cancellation=default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsReady(layout))
        {
            VerifyDisplay(layout);
            return;
        }

        var verification = ReadVerification();
        var output = ResolveOutput(verification, layout);
        await Start(output, verification.Sha256, receiver, VideoPort, _root,cancellation);
        try
        {
            _record = verification;
            _layout = layout;
            VerifyDisplay(layout);
        }
        catch
        {
            Stop();
            throw;
        }
    }

    internal bool Running => _servicePort != 0 ? CaptureService.TryIsRunning(_servicePort) : _process is { HasExited: false };

    internal async Task Start(Guid output, string sha256, IPAddress? receiver, int videoPort, string root,CancellationToken cancellation=default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var executable = Path.Combine(root, "sunshine.exe");
        if (!File.Exists(executable))
            throw new InvalidOperationException(Text("缺少已验收的 Sunshine 组件。", "The verified Sunshine component is missing."));
        if (!SetupPayload.Matches(executable, sha256))
            throw new InvalidOperationException(Text("Sunshine 已变化，请重新验收采集。", "The Sunshine executable changed. Verify capture again."));

        Stop();
        var config = Path.Combine(root, "config");
        Directory.CreateDirectory(config);
        var apps = Path.Combine(config, "wyse-apps.json");
        File.WriteAllText(apps, """{"env":{},"apps":[{"name":"Desktop"}]}""");
        var settings = Path.Combine(config, "wyse-sunshine.conf");
        File.WriteAllText(settings, $"""
            port = {videoPort}
            file_apps = {apps}
            dd_configuration_option = verify_only
            dd_resolution_option = disabled
            dd_refresh_rate_option = disabled
            hevc_mode = 1
            av1_mode = 1
            stream_audio = disabled
            keyboard = disabled
            mouse = disabled
            controller = disabled
            address_family = ipv4
            origin_web_ui_allowed = pc
            upnp = disabled
            lan_encryption_mode = 2
            wan_encryption_mode = 2
            """);
        var name = $"Wyse-{Guid.NewGuid():N}";
        var start = new ProcessStartInfo(executable) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(settings);
        start.ArgumentList.Add($"output_name={output:B}");
        start.ArgumentList.Add($"sunshine_name={name}");
        try
        {
            var pairing = new ManagedVideoPairing(config, videoPort);
            await pairing.Prepare(executable,settings);
            cancellation.ThrowIfCancellationRequested();
            if (videoPort != VideoPort) pairing.PersistIdentity();
            ObjectDisposedException.ThrowIf(_disposed,this);
            // Prefer LocalSystem CaptureService so Win+L (Winlogon secure desktop) never interrupts DXGI capture.
            var startedByService = await CaptureService.TryStartAsync(videoPort, config, output, name, cancellation);
            Process? process = null;
            if (startedByService)
            {
                _servicePort = videoPort;
            }
            else
            {
                process = Process.Start(start) ?? throw new InvalidOperationException(Text("无法启动串流组件。", "Could not start the streaming component."));
                _process = process;
                AttachKillOnCloseJob(process);
            }
            var timer = Stopwatch.StartNew();
            do
            {
                var address = HostComponents.LocalAddress(receiver) ?? IPAddress.Loopback;
                if (await HostComponents.SunshineResponds(address, videoPort, name) && (startedByService || !process!.HasExited))
                    return;
                await Task.Delay(300,cancellation);
            } while ((startedByService || !process!.HasExited) && timer.Elapsed < TimeSpan.FromSeconds(18));
            throw new InvalidOperationException(Text("串流组件未就绪，请查看 Sunshine 日志。", "The streaming component did not become ready. Check the Sunshine log."));
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop(throwOnTimeout: false);
    }

    public void Stop() => Stop(throwOnTimeout: true);

    void Stop(bool throwOnTimeout)
    {
        if (_servicePort != 0)
        {
            var port = _servicePort;
            _servicePort = 0;
            try { CaptureService.TryStopAsync(port).GetAwaiter().GetResult(); }
            catch { }
        }
        if (_process is { } process)
        {
            try
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
                    if (!process.WaitForExit(4_000) && throwOnTimeout)
                        throw new InvalidOperationException(Text("Sunshine 停止超时。", "Timed out stopping Sunshine."));
                }
            }
            catch (InvalidOperationException) when (!throwOnTimeout) { }
            finally
            {
                process.Dispose();
                _process = null;
            }
        }
        CloseJob();
        _layout = null;
        _record = null;
    }

    void AttachKillOnCloseJob(Process process)
    {
        CloseJob();
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return;
        try
        {
            var info = new JobObjectExtendedLimitInformation();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, 9, ptr, (uint)size) || !AssignProcessToJobObject(job, process.Handle))
                {
                    CloseHandle(job);
                    return;
                }
            }
            finally { Marshal.FreeHGlobal(ptr); }
            _job = job;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            CloseHandle(job);
        }
    }

    void CloseJob()
    {
        if (_job != IntPtr.Zero)
        {
            CloseHandle(_job);
            _job = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr hObject);
}
