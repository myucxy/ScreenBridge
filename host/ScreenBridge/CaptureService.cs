using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScreenBridge;

// LocalSystem Windows Service that launches SHA-256-verified Sunshine capture instances inside the
// active interactive console session (WinSta0\Default / WinSta0\Winlogon) so Win+L lock screen
// transitions never interrupt DXGI Desktop Duplication or Moonlight streaming.
// All SYSTEM-written files (binaries, configs, state, certs, logs) stay strictly inside
// Admin-only Program Files directories — SYSTEM never writes to user-writable paths.
static partial class CaptureService
{
    internal const string ServiceName = "ScreenBridgeCapture";
    internal const string DisplayName = "ScreenBridge Capture Service";
    internal const string ServiceSwitch = "--capture-service";
    internal const string UninstallSwitch = "--uninstall-capture-service";
    internal const string PipeName = "ScreenBridgeCaptureV1";

    const int MaxRequestBytes = 131_072;

    static readonly string InstallRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ScreenBridge", "CaptureService");
    internal static string ServiceExecutablePath => Path.Combine(InstallRoot, "ScreenBridgeService.exe");
    internal static string RuntimeDirectory => Path.Combine(InstallRoot, "runtime");
    internal static string RuntimeSunshinePath => Path.Combine(RuntimeDirectory, "sunshine.exe");
    internal static string RuntimeAppsPath => Path.Combine(RuntimeDirectory, "wyse-apps.json");
    static readonly string SlotsDirectory = Path.Combine(InstallRoot, "slots");

    internal static string SlotDirectory(int videoPort) =>
        Path.Combine(SlotsDirectory, videoPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
    internal static string SlotCertPath(int videoPort) =>
        Path.Combine(SlotDirectory(videoPort), "credentials", "cacert.pem");
    internal static string SlotLogPath(int videoPort) =>
        Path.Combine(SlotDirectory(videoPort), "sunshine.log");

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    sealed record PipeRequest(string Cmd, int VideoPort = 0, string? Output = null, string? Name = null, string? StateJson = null, string? PerformanceMode = null);
    sealed record PipeResponse(bool Ok, bool Running = false, string? Error = null);

    [GeneratedRegex(@"^Wyse-[0-9a-fA-F]{32}$")]
    private static partial Regex ValidNameRegex();

    internal static bool IsValidVideoPort(int port) =>
        port >= ManagedCapture.VideoPort && port <= 65514 &&
        (port - ManagedCapture.VideoPort) % DisplayLayoutPlan.PortInterval == 0;

    static bool HasReparsePoint(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static bool IsInstalled()
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == 0) return false;
        try
        {
            var svc = OpenServiceW(scm, ServiceName, ServiceQueryStatus);
            if (svc == 0) return false;
            CloseServiceHandle(svc);
            return true;
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static bool HasCurrentRuntime() => IsInstalled() && SetupPayload.Matches(RuntimeSunshinePath, SetupPayload.CaptureHash);

    internal static bool InstallOrUpdate(string sourceExecutable)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return false;
        if (string.IsNullOrWhiteSpace(sourceExecutable) || !File.Exists(sourceExecutable)) return false;
        if (!SetupPayload.Bundled) return false;

        try
        {
            var sbRoot = Path.GetDirectoryName(InstallRoot)!;
            if (HasReparsePoint(sbRoot)) return false;
            Directory.CreateDirectory(InstallRoot);
            if (HasReparsePoint(InstallRoot)) return false;
            Directory.CreateDirectory(RuntimeDirectory);
            Directory.CreateDirectory(SlotsDirectory);
            if (HasReparsePoint(RuntimeDirectory) || HasReparsePoint(SlotsDirectory)) return false;

            StopExistingServiceIfRunning();

            var exeTemp = ServiceExecutablePath + ".pending";
            try
            {
                File.Copy(sourceExecutable, exeTemp, overwrite: true);
                File.Move(exeTemp, ServiceExecutablePath, overwrite: true);
            }
            finally { if (File.Exists(exeTemp)) try { File.Delete(exeTemp); } catch (IOException) { } }

            if (!SetupPayload.Matches(RuntimeSunshinePath, SetupPayload.CaptureHash) || !Directory.Exists(Path.Combine(RuntimeDirectory, "assets")))
            {
                var staging = Path.Combine(InstallRoot, "staging-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    using var payload = SetupPayload.Read("Capture");
                    using var archive = new ZipArchive(payload);
                    archive.ExtractToDirectory(staging);
                    if (!SetupPayload.Matches(Path.Combine(staging, "sunshine.exe"), SetupPayload.CaptureHash))
                        return false;
                    foreach (var src in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(staging, src);
                        var dst = Path.Combine(RuntimeDirectory, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                        var tmp = dst + ".pending";
                        try
                        {
                            File.Copy(src, tmp, overwrite: true);
                            File.Move(tmp, dst, overwrite: true);
                        }
                        finally { if (File.Exists(tmp)) try { File.Delete(tmp); } catch (IOException) { } }
                    }
                }
                finally { try { Directory.Delete(staging, recursive: true); } catch { } }
            }

            File.WriteAllText(RuntimeAppsPath, """{"env":{},"apps":[{"name":"Desktop"}]}""");
            DriverSetup.ConfigureServiceFirewall(RuntimeSunshinePath);

            var binPath = $"\"{ServiceExecutablePath}\" {ServiceSwitch}";
            var scm = OpenSCManagerW(null, null, ScManagerAllAccess);
            if (scm == 0) return false;
            try
            {
                var svc = OpenServiceW(scm, ServiceName, ServiceAllAccess);
                if (svc == 0)
                {
                    svc = CreateServiceW(scm, ServiceName, DisplayName, ServiceAllAccess,
                        ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal,
                        binPath, null, 0, null, null, null);
                }
                else
                {
                    ChangeServiceConfigW(svc, ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal,
                        binPath, null, 0, null, null, null, DisplayName);
                }
                if (svc == 0) return false;
                try
                {
                    if (!StartServiceW(svc, 0, 0))
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err != 1056) return false;
                    }
                    return true;
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }
        catch { return false; }
    }

    internal static int Uninstall()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 5;
        StopExistingServiceIfRunning();
        var scm = OpenSCManagerW(null, null, ScManagerAllAccess);
        if (scm != 0)
        {
            try
            {
                var svc = OpenServiceW(scm, ServiceName, ServiceAllAccess);
                if (svc != 0)
                {
                    try { DeleteService(svc); }
                    finally { CloseServiceHandle(svc); }
                }
            }
            finally { CloseServiceHandle(scm); }
        }
        try { if (Directory.Exists(InstallRoot)) Directory.Delete(InstallRoot, recursive: true); } catch { }
        return 0;
    }

    static void StopExistingServiceIfRunning()
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == 0) return;
        try
        {
            var svc = OpenServiceW(scm, ServiceName, ServiceStop | ServiceQueryStatus);
            if (svc == 0) return;
            try
            {
                var status = new ServiceStatus();
                ControlService(svc, ServiceControlStop, ref status);
                var deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < TimeSpan.FromSeconds(8))
                {
                    if (!QueryServiceStatus(svc, ref status) || status.CurrentState == ServiceStopped) break;
                    Thread.Sleep(200);
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    // ---- Client IPC helpers (called from user-mode ScreenBridge.exe) ----

    internal static async Task<bool> TryStartAsync(int videoPort, string userConfigDir, Guid output, string name, CancellationToken cancellation = default, StreamingPerformanceMode mode = StreamingPerformanceMode.Balanced)
    {
        string? stateJson = null;
        try
        {
            var userState = Path.Combine(userConfigDir, "sunshine_state.json");
            if (File.Exists(userState) && new FileInfo(userState).Length <= 98_304)
                stateJson = File.ReadAllText(userState, Encoding.UTF8);
        }
        catch { }
        var resp = await SendAsync(new PipeRequest("start-pinned", videoPort, output.ToString("B"), name, stateJson, StreamingPerformanceStore.ToWireValue(mode)), timeoutMs: 5000, cancellation).ConfigureAwait(false);
        return resp is { Ok: true };
    }

    internal static async Task<bool> TryStopAsync(int videoPort, CancellationToken cancellation = default)
    {
        var resp = await SendAsync(new PipeRequest("stop", videoPort), timeoutMs: 2500, cancellation).ConfigureAwait(false);
        return resp is { Ok: true };
    }

    internal static async Task<bool> TryRevokeDeviceAsync(string? deviceId, CancellationToken cancellation = default)
    {
        if (deviceId is not { Length: 32 } || !deviceId.All(Uri.IsHexDigit)) return false;
        var resp = await SendAsync(new PipeRequest("revoke", Name: deviceId), timeoutMs: 2500, cancellation).ConfigureAwait(false);
        return resp is { Ok: true };
    }

    internal static async Task<bool?> TryCheckRunningAsync(int videoPort, CancellationToken cancellation = default)
    {
        try
        {
            var resp = await SendAsync(new PipeRequest("status", videoPort), timeoutMs: 600, cancellation).ConfigureAwait(false);
            if (resp is null || !resp.Ok) return null;
            return resp.Running;
        }
        catch { return null; }
    }

    internal static async Task<bool> TryIsRunningAsync(int videoPort, CancellationToken cancellation = default) =>
        await TryCheckRunningAsync(videoPort, cancellation).ConfigureAwait(false) == true;

    internal static bool TryIsRunning(int videoPort) =>
        TryIsRunningAsync(videoPort, CancellationToken.None).GetAwaiter().GetResult();

    static async Task<PipeResponse?> SendAsync(PipeRequest request, int timeoutMs, CancellationToken cancellation)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(timeoutMs);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Json) + "\n");
            await pipe.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            var line = await ReadBoundedLineAsync(pipe, 8192, timeout.Token).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(line) ? null : JsonSerializer.Deserialize<PipeResponse>(line, Json);
        }
        catch { return null; }
    }

    static async Task<string?> ReadBoundedLineAsync(Stream stream, int maxBytes, CancellationToken cancellation)
    {
        var buffer = new byte[Math.Min(4096, maxBytes)];
        using var ms = new MemoryStream();
        while (ms.Length < maxBytes)
        {
            var toRead = (int)Math.Min(buffer.Length, maxBytes - ms.Length);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellation).ConfigureAwait(false);
            if (read == 0) break;
            var nl = Array.IndexOf(buffer, (byte)'\n', 0, read);
            if (nl >= 0)
            {
                ms.Write(buffer, 0, nl);
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).TrimEnd('\r');
            }
            ms.Write(buffer, 0, read);
        }
        return ms.Length > 0 && ms.Length < maxBytes ? Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).TrimEnd('\r') : null;
    }

    // ---- Windows Service host implementation (runs as LocalSystem in Session 0) ----

    static readonly ManualResetEventSlim StopEvent = new(false);
    static readonly SemaphoreSlim PipeConcurrency = new(8, 8);
    static nint _statusHandle;
    static ServiceStatus _serviceStatus;
    static ServiceMainDelegate? _serviceMainDelegate;
    static HandlerExDelegate? _handlerExDelegate;

    sealed class ManagedChild : IDisposable
    {
        public required Process Process { get; init; }
        public required nint OwnerHandle { get; init; }
        public required int VideoPort { get; init; }
        public bool OwnerExited => OwnerHandle == 0 || WaitForSingleObject(OwnerHandle, 0) == 0;
        public void Dispose()
        {
            try { Process.Dispose(); } catch { }
            if (OwnerHandle != 0) CloseHandle(OwnerHandle);
        }
    }

    static readonly object OperationsLock = new();
    static readonly Dictionary<int, ManagedChild> Children = [];

    internal static int RunServiceHost()
    {
        _serviceMainDelegate = ServiceMain;
        var table = new ServiceTableEntry[]
        {
            new() { ServiceName = ServiceName, ServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMainDelegate) },
            new() { ServiceName = null, ServiceProc = 0 }
        };
        return StartServiceCtrlDispatcherW(table) ? 0 : Marshal.GetLastWin32Error();
    }

    static void ServiceMain(uint argc, nint argv)
    {
        _handlerExDelegate = ServiceControlHandler;
        _statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, _handlerExDelegate, 0);
        if (_statusHandle == 0) return;

        ReportStatus(ServiceStartPending, 0, 3000);
        StopEvent.Reset();

        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(() => RunPipeServerLoop(cts.Token));
        var reaperTask = Task.Run(() => RunOwnerReaperLoop(cts.Token));

        ReportStatus(ServiceRunning, 0, 0);
        StopEvent.Wait();

        ReportStatus(ServiceStopPending, 0, 5000);
        cts.Cancel();
        StopAllChildren();
        try { Task.WaitAll([serverTask, reaperTask], TimeSpan.FromSeconds(3)); } catch { }
        ReportStatus(ServiceStopped, 0, 0);
    }

    static uint ServiceControlHandler(uint control, uint eventType, nint eventData, nint context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                ReportStatus(ServiceStopPending, 0, 5000);
                StopEvent.Set();
                return 0;
            case ServiceControlInterrogate:
                ReportStatus(_serviceStatus.CurrentState, 0, 0);
                return 0;
            default:
                return 120;
        }
    }

    static void ReportStatus(uint state, uint win32ExitCode, uint waitHint)
    {
        _serviceStatus = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == ServiceStartPending ? 0u : (ServiceAcceptStop | ServiceAcceptShutdown),
            Win32ExitCode = win32ExitCode,
            WaitHint = waitHint
        };
        SetServiceStatus(_statusHandle, ref _serviceStatus);
    }

    static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    static void RunPipeServerLoop(CancellationToken cancellation)
    {
        var security = CreatePipeSecurity();
        while (!cancellation.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                PipeConcurrency.Wait(cancellation);
                pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 4096, 4096, security);
                pipe.WaitForConnectionAsync(cancellation).GetAwaiter().GetResult();
                var connected = pipe;
                pipe = null;
                _ = Task.Run(async () =>
                {
                    try { await HandleClientConnectionAsync(connected, cancellation).ConfigureAwait(false); }
                    finally { PipeConcurrency.Release(); }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                if (pipe is not null) { pipe.Dispose(); PipeConcurrency.Release(); }
                break;
            }
            catch
            {
                if (pipe is not null) pipe.Dispose();
                try { PipeConcurrency.Release(); } catch { }
                Thread.Sleep(250);
            }
        }
    }

    static async Task HandleClientConnectionAsync(NamedPipeServerStream pipe, CancellationToken serviceCancellation)
    {
        using (pipe)
        {
            try
            {
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var clientPid) || clientPid == 0)
                    return;
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(serviceCancellation);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                var line = await ReadBoundedLineAsync(pipe, MaxRequestBytes, readTimeout.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line)) return;
                var req = JsonSerializer.Deserialize<PipeRequest>(line, Json);
                var resp = req is null ? new PipeResponse(false, Error: "INVALID_REQUEST") : ProcessRequest(req, clientPid);
                var outBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(resp, Json) + "\n");
                await pipe.WriteAsync(outBytes, readTimeout.Token).ConfigureAwait(false);
                await pipe.FlushAsync(readTimeout.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    static PipeResponse ProcessRequest(PipeRequest req, uint clientPid)
    {
        lock (OperationsLock)
        {
            switch (req.Cmd)
            {
                case "ping":
                    return new PipeResponse(true);
                case "status":
                    if (!IsValidVideoPort(req.VideoPort)) return new PipeResponse(false, Error: "INVALID_PORT");
                    if (Children.TryGetValue(req.VideoPort, out var child))
                    {
                        if (!child.Process.HasExited) return new PipeResponse(true, Running: true);
                        child.Dispose();
                        Children.Remove(req.VideoPort);
                    }
                    return new PipeResponse(true, Running: false);
                case "stop":
                    if (!IsValidVideoPort(req.VideoPort)) return new PipeResponse(false, Error: "INVALID_PORT");
                    if (!VerifyCallerInActiveSession(clientPid, out _)) return new PipeResponse(false, Error: "UNAUTHORIZED_SESSION");
                    StopSlotLocked(req.VideoPort);
                    return new PipeResponse(true);
                case "start":
                case "start-pinned":
                    return HandleStartRequestLocked(req, clientPid);
                case "revoke":
                    return HandleRevokeRequestLocked(req, clientPid);
                default:
                    return new PipeResponse(false, Error: "UNKNOWN_CMD");
            }
        }
    }

    static PipeResponse HandleRevokeRequestLocked(PipeRequest req, uint clientPid)
    {
        if (req.Name is not { Length: 32 } deviceId || !deviceId.All(Uri.IsHexDigit))
            return new PipeResponse(false, Error: "INVALID_DEVICE_ID");
        if (!VerifyCallerInActiveSession(clientPid, out _))
            return new PipeResponse(false, Error: "UNAUTHORIZED_SESSION");
        if (!Directory.Exists(SlotsDirectory) || HasReparsePoint(SlotsDirectory))
            return new PipeResponse(true);

        var targetName = $"ScreenBridge {deviceId}";
        var legacyTargetName = $"Wyse {deviceId}";
        foreach (var slotDir in Directory.EnumerateDirectories(SlotsDirectory))
        {
            if (HasReparsePoint(slotDir)) continue;
            var stateFile = Path.Combine(slotDir, "sunshine_state.json");
            if (!File.Exists(stateFile) || HasReparsePoint(stateFile)) continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(stateFile)) is not JsonObject doc ||
                    doc["root"]?["named_certs"] is not JsonArray certs)
                    continue;
                var removed = false;
                for (var i = certs.Count - 1; i >= 0; i--)
                {
                    if (certs[i]?["name"] is JsonValue val && val.TryGetValue<string>(out var name) && (name == targetName || name == legacyTargetName))
                    {
                        certs.RemoveAt(i);
                        removed = true;
                    }
                }
                if (!removed) continue;
                var temp = stateFile + ".pending";
                try
                {
                    File.WriteAllText(temp, doc.ToJsonString());
                    File.Move(temp, stateFile, overwrite: true);
                }
                finally { if (File.Exists(temp)) try { File.Delete(temp); } catch (IOException) { } }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return new PipeResponse(true);
    }

    static PipeResponse HandleStartRequestLocked(PipeRequest req, uint clientPid)
    {
        if (!IsValidVideoPort(req.VideoPort)) return new PipeResponse(false, Error: "INVALID_PORT");
        if (string.IsNullOrWhiteSpace(req.Output) || !Guid.TryParse(req.Output, out var outputGuid))
            return new PipeResponse(false, Error: "INVALID_OUTPUT");
        if (string.IsNullOrWhiteSpace(req.Name) || !ValidNameRegex().IsMatch(req.Name))
            return new PipeResponse(false, Error: "INVALID_NAME");
        if (!VerifyCallerInActiveSession(clientPid, out var sessionId))
            return new PipeResponse(false, Error: "UNAUTHORIZED_SESSION");
        if (!SetupPayload.Matches(RuntimeSunshinePath, SetupPayload.CaptureHash))
            return new PipeResponse(false, Error: "RUNTIME_HASH_MISMATCH");

        // All SYSTEM-written files stay strictly inside Admin-only Program Files slots directory.
        var slotDir = SlotDirectory(req.VideoPort);
        var credDir = Path.Combine(slotDir, "credentials");
        Directory.CreateDirectory(credDir);
        var stateFile = Path.Combine(slotDir, "sunshine_state.json");
        var pkeyFile = Path.Combine(credDir, "cakey.pem");
        var certFile = Path.Combine(credDir, "cacert.pem");
        var logFile = Path.Combine(slotDir, "sunshine.log");
        var slotConf = Path.Combine(slotDir, "wyse-sunshine.conf");

        // Bootstrap or sync auth credentials from caller JSON (parsed & re-serialized; never touching user filesystem).
        if (!string.IsNullOrWhiteSpace(req.StateJson) && req.StateJson.Length <= 98_304)
        {
            try
            {
                var incoming = JsonNode.Parse(req.StateJson)?.AsObject();
                if (incoming is not null)
                {
                    if (!File.Exists(stateFile))
                    {
                        File.WriteAllText(stateFile, incoming.ToJsonString());
                    }
                    else
                    {
                        // Preserve existing paired certificates in the service slot while syncing username/password/salt.
                        var existing = JsonNode.Parse(File.ReadAllText(stateFile))?.AsObject();
                        if (existing?["root"] is JsonObject existingRoot && incoming["root"] is JsonObject incomingRoot)
                        {
                            foreach (var key in new[] { "username", "password", "salt" })
                                if (incomingRoot[key] is { } val) existingRoot[key] = val.DeepClone();
                            File.WriteAllText(stateFile, existing.ToJsonString());
                        }
                    }
                }
            }
            catch { }
        }

        var mode = StreamingPerformanceStore.Parse(req.PerformanceMode);
        File.WriteAllText(slotConf, SunshineConfigBuilder.Build(
            req.VideoPort,
            RuntimeAppsPath,
            mode,
            stateFile: stateFile,
            pkeyFile: pkeyFile,
            certFile: certFile,
            logFile: logFile));

        StopSlotLocked(req.VideoPort);

        var ownerHandle = OpenProcess(Synchronize, false, clientPid);
        if (ownerHandle == 0) return new PipeResponse(false, Error: "OWNER_OPEN_FAILED");

        var cmdLine = $"\"{RuntimeSunshinePath}\" \"{slotConf}\" output_name={outputGuid:B} sunshine_name={req.Name}";
        if (!SpawnSystemProcessInSession(sessionId, RuntimeSunshinePath, cmdLine, RuntimeDirectory, out var childHandle, out var childPid))
        {
            CloseHandle(ownerHandle);
            return new PipeResponse(false, Error: $"SPAWN_FAILED_{Marshal.GetLastWin32Error()}");
        }

        try
        {
            var proc = Process.GetProcessById((int)childPid);
            CloseHandle(childHandle);
            Children[req.VideoPort] = new ManagedChild { Process = proc, OwnerHandle = ownerHandle, VideoPort = req.VideoPort };
            return new PipeResponse(true, Running: true);
        }
        catch
        {
            TerminateProcess(childHandle, 1);
            CloseHandle(childHandle);
            CloseHandle(ownerHandle);
            return new PipeResponse(false, Error: "TRACK_FAILED");
        }
    }

    static bool VerifyCallerInActiveSession(uint clientPid, out uint sessionId)
    {
        sessionId = 0;
        if (!ProcessIdToSessionId(clientPid, out sessionId)) return false;
        var activeConsole = WTSGetActiveConsoleSessionId();
        return activeConsole != uint.MaxValue && sessionId == activeConsole;
    }

    static bool SpawnSystemProcessInSession(uint sessionId, string applicationPath, string commandLine, string workingDirectory, out nint childHandle, out uint childPid)
    {
        childHandle = 0;
        childPid = 0;
        if (!OpenProcessToken(GetCurrentProcess(), TokenDuplicate | TokenAssignPrimary | TokenQuery | TokenAdjustSessionId, out var selfToken))
            return false;
        try
        {
            if (!DuplicateTokenEx(selfToken, MaximumAllowed, 0, SecurityIdentification, TokenPrimary, out var sessionToken))
                return false;
            try
            {
                var sid = sessionId;
                if (!SetTokenInformation(sessionToken, TokenSessionId, ref sid, sizeof(uint)))
                    return false;
                var si = new StartupInfo { Cb = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
                var cmdBuffer = new StringBuilder(commandLine);
                if (!CreateProcessAsUserW(sessionToken, applicationPath, cmdBuffer, 0, 0, false,
                    CreateNoWindow | CreateUnicodeEnvironment, 0, workingDirectory, ref si, out var pi))
                    return false;
                childPid = pi.ProcessId;
                childHandle = pi.ProcessHandle;
                CloseHandle(pi.ThreadHandle);
                return true;
            }
            finally { CloseHandle(sessionToken); }
        }
        finally { CloseHandle(selfToken); }
    }

    static void StopSlotLocked(int videoPort)
    {
        if (!Children.Remove(videoPort, out var child)) return;
        TerminateChild(child);
    }

    static void StopAllChildren()
    {
        ManagedChild[] all;
        lock (OperationsLock)
        {
            all = [.. Children.Values];
            Children.Clear();
        }
        foreach (var child in all) TerminateChild(child);
    }

    static void TerminateChild(ManagedChild child)
    {
        try
        {
            if (!child.Process.HasExited)
            {
                child.Process.Kill(entireProcessTree: true);
                child.Process.WaitForExit(3000);
            }
        }
        catch { }
        finally { child.Dispose(); }
    }

    static void RunOwnerReaperLoop(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { Thread.Sleep(2000); }
            catch { break; }
            if (cancellation.IsCancellationRequested) break;
            List<ManagedChild>? orphans = null;
            lock (OperationsLock)
            {
                foreach (var (port, child) in Children.ToArray())
                {
                    if (child.Process.HasExited || child.OwnerExited)
                    {
                        Children.Remove(port);
                        (orphans ??= []).Add(child);
                    }
                }
            }
            if (orphans is not null)
                foreach (var child in orphans) TerminateChild(child);
        }
    }

    // ---- Win32 P/Invoke declarations ----
    const uint ScManagerConnect = 0x0001;
    const uint ScManagerAllAccess = 0xF003F;
    const uint ServiceQueryStatus = 0x0004;
    const uint ServiceStop = 0x0020;
    const uint ServiceAllAccess = 0xF01FF;
    const uint ServiceWin32OwnProcess = 0x00000010;
    const uint ServiceAutoStart = 0x00000002;
    const uint ServiceErrorNormal = 0x00000001;
    const uint ServiceStopped = 0x00000001;
    const uint ServiceStartPending = 0x00000002;
    const uint ServiceStopPending = 0x00000003;
    const uint ServiceRunning = 0x00000004;
    const uint ServiceAcceptStop = 0x00000001;
    const uint ServiceAcceptShutdown = 0x00000004;
    const uint ServiceControlStop = 0x00000001;
    const uint ServiceControlInterrogate = 0x00000004;
    const uint ServiceControlShutdown = 0x00000005;

    const uint Synchronize = 0x00100000;
    const uint TokenAssignPrimary = 0x0001;
    const uint TokenDuplicate = 0x0002;
    const uint TokenQuery = 0x0008;
    const uint TokenAdjustSessionId = 0x0100;
    const uint MaximumAllowed = 0x02000000;
    const int SecurityIdentification = 1;
    const int TokenPrimary = 1;
    const int TokenSessionId = 12;
    const uint CreateNoWindow = 0x08000000;
    const uint CreateUnicodeEnvironment = 0x00000400;

    delegate void ServiceMainDelegate(uint argc, nint argv);
    delegate uint HandlerExDelegate(uint control, uint eventType, nint eventData, nint context);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ServiceTableEntry { public string? ServiceName; public nint ServiceProc; }

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Cb;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, CbReserved2;
        public nint LpReserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessInformation { public nint ProcessHandle, ThreadHandle; public uint ProcessId, ThreadId; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint OpenServiceW(nint scm, string name, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateServiceW(nint scm, string name, string displayName, uint access, uint serviceType, uint startType, uint errorControl,
        string binaryPath, string? loadOrderGroup, nint tagId, string? dependencies, string? startName, string? password);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ChangeServiceConfigW(nint service, uint serviceType, uint startType, uint errorControl, string binaryPath,
        string? loadOrderGroup, nint tagId, string? dependencies, string? startName, string? password, string displayName);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool StartServiceW(nint service, uint numArgs, nint args);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool ControlService(nint service, uint control, ref ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool QueryServiceStatus(nint service, ref ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DeleteService(nint service);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool CloseServiceHandle(nint handle);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool StartServiceCtrlDispatcherW(ServiceTableEntry[] table);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint RegisterServiceCtrlHandlerExW(string name, HandlerExDelegate handler, nint context);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetServiceStatus(nint handle, ref ServiceStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(nint pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);
    [DllImport("kernel32.dll")]
    static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll")]
    static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(nint handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(nint handle, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(nint existing, uint access, nint attributes, int impersonationLevel, int tokenType, out nint newToken);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetTokenInformation(nint token, int infoClass, ref uint value, uint length);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUserW(nint token, string? appName, StringBuilder cmdLine, nint procAttr, nint threadAttr,
        bool inherit, uint creationFlags, nint env, string currentDir, ref StartupInfo startupInfo, out ProcessInformation procInfo);
}
