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
    long _captureGeneration;
    volatile bool _serviceRunning;
    long _serviceRunningCheckedTick;
    int _serviceProbeInFlight;
    IntPtr _job;
    string? _layout;
    VerifiedHost? _record;
    bool _disposed;
    const long ServiceStatusCacheTtlMs = 1_500;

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

    internal bool Running
    {
        get
        {
            var port = Volatile.Read(ref _servicePort);
            if (port == 0) return _process is { HasExited: false };
            var now = Environment.TickCount64;
            if (now - Volatile.Read(ref _serviceRunningCheckedTick) >= ServiceStatusCacheTtlMs &&
                Interlocked.CompareExchange(ref _serviceProbeInFlight, 1, 0) == 0)
            {
                var gen = Volatile.Read(ref _captureGeneration);
                _ = RefreshServiceRunningAsync(port, gen);
            }
            return _serviceRunning;
        }
    }

    internal async Task<bool> CheckRunningAsync(CancellationToken cancellation = default, bool requireConfirmation = false)
    {
        var port = Volatile.Read(ref _servicePort);
        if (port == 0) return _process is { HasExited: false };
        var gen = Volatile.Read(ref _captureGeneration);
        var state = await CaptureService.TryCheckRunningAsync(port, cancellation).ConfigureAwait(false);
        if (state is { } confirmed && Volatile.Read(ref _servicePort) == port && Volatile.Read(ref _captureGeneration) == gen)
        {
            _serviceRunning = confirmed;
            Volatile.Write(ref _serviceRunningCheckedTick, Environment.TickCount64);
            return confirmed;
        }
        // On transient pipe unavailability, avoid falsely tearing down an active stream.
        return !requireConfirmation && (state ?? _serviceRunning);
    }

    async Task RefreshServiceRunningAsync(int port, long generation)
    {
        try
        {
            var state = await CaptureService.TryCheckRunningAsync(port, CancellationToken.None).ConfigureAwait(false);
            if (state is { } confirmed && !_disposed &&
                Volatile.Read(ref _servicePort) == port && Volatile.Read(ref _captureGeneration) == generation)
            {
                _serviceRunning = confirmed;
                Volatile.Write(ref _serviceRunningCheckedTick, Environment.TickCount64);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _serviceProbeInFlight, 0);
        }
    }

    internal async Task Start(Guid output, string sha256, IPAddress? receiver, int videoPort, string root,CancellationToken cancellation=default,Func<Task>? verifySecondary=null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var executable = Path.Combine(root, "sunshine.exe");
        if (!File.Exists(executable))
            throw new InvalidOperationException(Text("缺少已验收的 Sunshine 组件。", "The verified Sunshine component is missing."));
        if (!SetupPayload.Matches(executable, sha256))
            throw new InvalidOperationException(Text("Sunshine 已变化，请重新验收采集。", "The Sunshine executable changed. Verify capture again."));

        await StopAsync(throwOnTimeout: true, cancellation).ConfigureAwait(false);
        var config = Path.Combine(root, "config");
        Directory.CreateDirectory(config);
        var apps = Path.Combine(config, "wyse-apps.json");
        File.WriteAllText(apps, """{"env":{},"apps":[{"name":"Desktop"}]}""");
        var settings = Path.Combine(config, "wyse-sunshine.conf");
        var mode = StreamingPerformanceStore.Read(settingsFolder);
        File.WriteAllText(settings, SunshineConfigBuilder.Build(videoPort, apps, mode));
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
            if(verifySecondary is not null)await verifySecondary();
            var startedByService = await CaptureService.TryStartAsync(videoPort, config, output, name, cancellation, mode);
            Process? process = null;
            if (startedByService)
            {
                Interlocked.Increment(ref _captureGeneration);
                Volatile.Write(ref _servicePort, videoPort);
                _serviceRunning = true;
                Volatile.Write(ref _serviceRunningCheckedTick, Environment.TickCount64);
            }
            else
            {
                process = Process.Start(start) ?? throw new InvalidOperationException(Text("无法启动串流组件。", "Could not start the streaming component."));
                _process = process;
                AttachKillOnCloseJob(process);
            }
            var address = HostComponents.LocalAddress(receiver) ?? IPAddress.Loopback;
            var log = startedByService ? CaptureService.SlotLogPath(videoPort) : Path.Combine(config, "sunshine.log");
            var timer = Stopwatch.StartNew();
            var delayMs = 50;
            do
            {
                cancellation.ThrowIfCancellationRequested();
                if(verifySecondary is not null && WindowsDisplay.VirtualPrimary())await verifySecondary();
                if (await HostComponents.SunshineResponds(address, videoPort, name, cancellation) && (startedByService || !process!.HasExited))
                {
                    if (CheckVideoStartup(log, name) == VideoStartup.Ready)
                    {
                        if(verifySecondary is not null)await verifySecondary();
                        return;
                    }
                }
                await Task.Delay(delayMs, cancellation);
                delayMs = Math.Min(200, delayMs * 2);
            } while ((startedByService || !process!.HasExited) && timer.Elapsed < TimeSpan.FromSeconds(18));
            CheckVideoStartup(log, name, timedOut:true);
            throw new InvalidOperationException(Text("串流组件未就绪，请查看 Sunshine 日志。", "The streaming component did not become ready. Check the Sunshine log."));
        }
        catch
        {
            await StopAsync(throwOnTimeout: false, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    internal enum VideoStartup { Pending, Ready, TargetUnavailable, DxgiUnavailable, EncoderUnavailable }

    internal sealed class TargetUnavailableException() : InvalidOperationException(Text(
        "Sunshine 启动时找不到指定的 Windows 采集屏，请重新连接该输出。",
        "Sunshine lost the selected Windows capture display during startup. Reconnect this output."));

    internal static VideoStartup ReadVideoStartup(TextReader reader, string name, bool timedOut = false)
    {
        var ours = false;
        var targetMissing = false;
        var dxgiUnavailable = false;
        var identity = $"config: 'sunshine_name' = {name}";
        while (reader.ReadLine() is { } line)
        {
            if (!ours) { ours = line.EndsWith(identity, StringComparison.Ordinal); continue; }
            if (line.Contains("Configured capture target unavailable; skipping encoder probe", StringComparison.Ordinal)) targetMissing = true;
            if (line.Contains("DuplicateOutput", StringComparison.OrdinalIgnoreCase) && line.Contains("0x887A0022", StringComparison.OrdinalIgnoreCase)) dxgiUnavailable = true;
            if (line.Contains("Found H.264 encoder:", StringComparison.Ordinal)) return VideoStartup.Ready;
            if (line.Contains("Unable to find display or encoder during startup", StringComparison.Ordinal) || line.Contains("Video failed to find working encoder", StringComparison.Ordinal))
                return targetMissing ? VideoStartup.TargetUnavailable : dxgiUnavailable ? VideoStartup.DxgiUnavailable : VideoStartup.EncoderUnavailable;
        }
        return timedOut && dxgiUnavailable ? VideoStartup.DxgiUnavailable : VideoStartup.Pending;
    }

    static VideoStartup CheckVideoStartup(string path, string name, bool timedOut = false)
    {
        VideoStartup state;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            state = ReadVideoStartup(reader,name,timedOut);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return VideoStartup.Pending; }
        return state switch
        {
            VideoStartup.TargetUnavailable => throw new TargetUnavailableException(),
            VideoStartup.DxgiUnavailable => throw new InvalidOperationException(Text("Windows DXGI 桌面采集资源不足，请减少同时连接的显示器或分区，再重试。",
                "Windows has insufficient DXGI desktop capture resources. Reduce the number of simultaneous displays or regions and retry.")),
            VideoStartup.EncoderUnavailable => throw new InvalidOperationException(Text("Sunshine 无法为指定屏幕初始化视频采集或编码器，请查看该输出的日志。",
                "Sunshine could not initialize capture or an encoder for the selected display. Check this output's log.")),
            _ => state
        };
    }

    public void Dispose()
    {
        _disposed = true;
        Stop(throwOnTimeout: false);
    }

    public void Stop() => Stop(throwOnTimeout: true);

    internal Task StopAsync(CancellationToken cancellation = default) =>
        StopAsync(throwOnTimeout: false, cancellation);

    async Task StopAsync(bool throwOnTimeout, CancellationToken cancellation)
    {
        Interlocked.Increment(ref _captureGeneration);
        var port = Interlocked.Exchange(ref _servicePort, 0);
        _serviceRunning = false;
        Volatile.Write(ref _serviceRunningCheckedTick, 0);
        if (port != 0)
        {
            try { await CaptureService.TryStopAsync(port, cancellation).ConfigureAwait(false); }
            catch { }
        }
        StopLocalProcess(throwOnTimeout);
    }

    void Stop(bool throwOnTimeout)
    {
        Interlocked.Increment(ref _captureGeneration);
        var port = Interlocked.Exchange(ref _servicePort, 0);
        _serviceRunning = false;
        Volatile.Write(ref _serviceRunningCheckedTick, 0);
        if (port != 0)
        {
            try { CaptureService.TryStopAsync(port).GetAwaiter().GetResult(); }
            catch { }
        }
        StopLocalProcess(throwOnTimeout);
    }

    void StopLocalProcess(bool throwOnTimeout)
    {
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
