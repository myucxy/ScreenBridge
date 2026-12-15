using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using static ScreenBridge.UiLanguage;

namespace ScreenBridge;

static partial class Program
{
    static int RunDesktopSession(string[] args)
    {
        if (args.Length > 3 || args.Any(arg => arg is not ("--zh" or "--en" or "--test-profile" or "--sign-in")) ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected) return 87;

        using var instanceLock = AcquireDesktopMutex(args.Contains("--zh"), out var mutexExit);
        if (instanceLock is null) return mutexExit;

        var testProfile = args.Contains("--test-profile");
        ApplicationConfiguration.Initialize();
        var settings = testProfile ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenBridge.Desktop", "TestHost") : DefaultDataFolder();
        if (!testProfile) MigrateLegacySettings(settings);
        var language = args.Contains("--zh") ? "zh-CN" : args.Contains("--en") ? "en" : null;
        var exitCode = 0;
        EventWaitHandle? updateGate = null;
        try
        {
            using var window = new MainWindow(settings, signInLaunch: args.Contains("--sign-in"), desktopSession: true, languageOverride: language);
            using var loop = new ApplicationContext();
            _ = window.Handle;
            window.BeginInvoke(async () =>
            {
                try
                {
                    await window.InitializeDesktopSessionAsync(testProfile);
                    await ServeDesktopSessionAsync(window, testProfile);
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException) { }
                catch (Exception) { exitCode = 1; }
                finally
                {
                    try { await window.FinishDesktopSessionAsync(); }
                    catch (Exception) { exitCode = 1; }
                    finally
                    {
                        try
                        {
                            if (!testProfile) updateGate = window.TakeExitUpdateGate();
                            window.Dispose();
                        }
                        catch (Exception) { exitCode = 1; }
                        finally { loop.ExitThread(); }
                    }
                }
            });
            Application.Run(loop);
        }
        finally
        {
            instanceLock.Dispose();
        }
        if (updateGate is not null) { updateGate.Set(); updateGate.Dispose(); }
        return exitCode;
    }

    static Mutex? AcquireDesktopMutex(bool chinese, out int exitCode)
    {
        try
        {
            var instance = new Mutex(true, @"Local\ScreenBridge", out var firstInstance);
            if (!firstInstance)
            {
                instance.Dispose();
                Console.WriteLine(JsonSerializer.Serialize(new DesktopReply(Error: chinese
                    ? "请先从系统托盘退出正在运行的屏桥。" : "Exit the running ScreenBridge controller from its system tray menu first.")));
                exitCode = 16;
                return null;
            }
            exitCode = 0;
            return instance;
        }
        catch (UnauthorizedAccessException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new DesktopReply(Error: chinese
                ? "检测到另一实例正以管理员权限运行，请先将其退出。" : "Another ScreenBridge instance is running with elevated privileges. Exit it first.")));
            exitCode = 16;
            return null;
        }
    }

    static async Task ServeDesktopSessionAsync(MainWindow window, bool trace)
    {
        using var lifetime = new CancellationTokenSource();
        var cancelSync = new object();
        long activeRequestId = 0;
        long earlyCancelId = 0;
        CancellationTokenSource? activeCancel = null;
        var inbox = Channel.CreateBounded<(string? Line, bool Oversized)>(new BoundedChannelOptions(16) { SingleReader = true, SingleWriter = true });
        _ = Task.Run(async () =>
        {
            try
            {
                using var input = Console.OpenStandardInput();
                var line = new byte[DesktopCommandTimeout.MaxLineBytes];
                var buffer = new byte[4096];
                var length = 0;
                var oversized = false;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(), lifetime.Token)) > 0)
                {
                    for (var i = 0; i < read; i++)
                    {
                        var character = buffer[i];
                        if (character == (byte)'\n')
                        {
                            if (oversized)
                            {
                                length = 0;
                                oversized = false;
                                await inbox.Writer.WriteAsync((null, true), lifetime.Token);
                                continue;
                            }
                            var text = Encoding.UTF8.GetString(line, 0, length).TrimEnd('\r');
                            length = 0;
                            if (text == "cancel" || text.StartsWith("cancel ", StringComparison.Ordinal))
                            {
                                long targetId = 0;
                                if (text.Length > 7) long.TryParse(text.AsSpan(7), out targetId);
                                lock (cancelSync)
                                {
                                    if (targetId == 0 || targetId == activeRequestId)
                                    {
                                        try { activeCancel?.Cancel(); }
                                        catch (ObjectDisposedException) { }
                                    }
                                    if (targetId != 0) earlyCancelId = targetId;
                                }
                                continue;
                            }
                            await inbox.Writer.WriteAsync((text, false), lifetime.Token);
                        }
                        else if (oversized) continue;
                        else if (length == line.Length) oversized = true;
                        else line[length++] = character;
                    }
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally
            {
                try { lifetime.Cancel(); }
                catch (ObjectDisposedException) { }
                inbox.Writer.TryComplete();
            }
        });

        await Write(window.ReadDesktopDashboard());
        if (!trace) window.StartDesktopInventoryRefresh();
        await foreach (var item in inbox.Reader.ReadAllAsync())
        {
            if (lifetime.IsCancellationRequested) continue;
            if (item.Oversized || item.Line is null)
            {
                await Write(new DesktopReply(Error: Text("控制指令超出单帧大小限制，请缩小选择范围后重试。", "Control command exceeded the frame size limit. Reduce the selection and retry.")));
                continue;
            }
            DesktopReply reply;
            string? action = null;
            long? requestId = null;
            using var stop = new CancellationTokenSource();
            try
            {
                var command = JsonSerializer.Deserialize<DesktopCommand>(item.Line) ?? throw new JsonException();
                action = command.Action;
                requestId = command.RequestId;
                lock (cancelSync)
                {
                    activeRequestId = requestId ?? 0;
                    activeCancel = stop;
                    if (requestId is { } id && earlyCancelId == id)
                    {
                        earlyCancelId = 0;
                        stop.Cancel();
                    }
                }
                if (trace && action != "list") Console.Error.WriteLine($"Desktop command: {action}");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, stop.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(DesktopCommandTimeout.Seconds(command.Action)));
                reply = await window.ExecuteDesktopCommand(command, deadline.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { continue; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { reply = window.ReadDesktopDashboard() with { Error = Text("已取消本次连接。", "Connection cancelled.") }; }
            catch (OperationCanceledException) { reply = new DesktopReply(Error: Text("操作超时。", "The operation timed out.")); }
            catch (Exception error) when (error is InvalidOperationException or IOException or HttpRequestException or UnauthorizedAccessException or ArgumentException or JsonException or System.ComponentModel.Win32Exception)
            {
                reply = new DesktopReply(Error: error switch
                {
                    HttpRequestException => Text("接收端连接失败，请检查网络或设备证书。", "Could not reach the receiver. Check the network and device certificate."),
                    JsonException => Text("无法读取连接数据，请刷新接收端后重试。", "Could not read connection data. Refresh the receiver and retry."),
                    _ => error.Message
                });
            }
            catch (Exception)
            {
                reply = new DesktopReply(Error: Text("Windows 连接处理失败。请刷新接收端后重试。", "Windows could not complete the connection operation. Refresh the receiver and retry."));
            }
            finally
            {
                lock (cancelSync)
                {
                    if (activeCancel == stop)
                    {
                        activeCancel = null;
                        activeRequestId = 0;
                    }
                }
            }
            if (requestId is not null) reply = reply with { RequestId = requestId };
            if (trace && action != "list") Console.Error.WriteLine($"Desktop command completed: {action}, {(reply.Error is null ? "ok" : "error")}");
            if (!lifetime.IsCancellationRequested) await Write(reply);
        }

        static Task Write(DesktopReply reply) => Task.Run(() =>
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(reply));
            Console.Out.Flush();
        });
    }
}

sealed partial class MainWindow
{
    readonly bool _desktopSession;
    bool _desktopActionWaiting;
    bool _desktopFocusPending;
    bool _desktopRefreshPending;

    internal void StartDesktopInventoryRefresh()
    {
        if (_pairedReceivers.Count == 0 || _configurationLifetime.IsCancellationRequested) return;
        _desktopRefreshPending = true;
        if (!_busy && !_desktopActionWaiting && !_waitingForAction && !_windowsPower.Locked && !_windowsPower.Asleep)
            _ = Act(() => RefreshDesktopInventoryAsync(_configurationLifetime.Token));
    }

    async Task RefreshDesktopInventoryAsync(CancellationToken cancellation)
    {
        await RefreshAllReceiversAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        _desktopRefreshPending = false;
        if (_deferredUpdateResumeAddress is not { } address || !_pairedReceivers.ContainsKey(address)) return;
        _deferredUpdateResumeAddress = null;
        SelectReceiver(address);
        try { await ApplyUnifiedPlanAsync(cancellation, allowElevation:false, useDrafts:false); }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or BoxRequestException) { }
    }

    internal async Task InitializeDesktopSessionAsync(bool testProfile)
    {
        if (!testProfile) SyncStartup();
        try
        {
            _readiness = await HostComponents.CheckAsync(ReceiverAddress(), VideoPort == 0 ? 47989 : VideoPort);
            UpdateHostStatus();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        if (!testProfile) ScheduleStartupUpdateCheck(deferResume: true);
    }

    static string? DesktopFrontendPath => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
    static string? DesktopFrontendDll => DesktopFrontendExecutable is { } executable &&
        Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) && DesktopFrontendPath is { } root
        ? Path.Combine(root, "ScreenBridge.Desktop.dll") : null;

    static bool IsTrustedDotnetHost(string fullPath)
    {
        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetEnvironmentVariable("DOTNET_ROOT")
        };
        foreach (var root in candidates)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var expected = Path.GetFullPath(Path.Combine(root, root.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase) ? "dotnet.exe" : Path.Combine("dotnet", "dotnet.exe")));
            if (fullPath.Equals(expected, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static string? DesktopFrontendExecutable
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("SCREENBRIDGE_DESKTOP_EXECUTABLE");
            if (value is null || !Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(value)) return null;
            var full = Path.GetFullPath(value);
            var app = Path.Combine(DesktopFrontendPath ?? "", "ScreenBridge.Desktop.exe");
            // Inno Setup preserves the original entry name for upgrades from 0.4.x.
            var installed = Path.Combine(DesktopFrontendPath ?? "", "ScreenBridge.exe");
            return full.Equals(app, StringComparison.OrdinalIgnoreCase) ||
                (full.Equals(installed, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.ChangeExtension(app, ".dll"))) ||
                (IsTrustedDotnetHost(full) && File.Exists(Path.ChangeExtension(app, ".dll")))
                ? full : null;
        }
    }

    internal async Task FinishDesktopSessionAsync()
    {
        _timer.Stop();
        _privacyTimer.Stop();
        try { _configurationLifetime.Cancel(); } catch (ObjectDisposedException) { }
        try { _connectCancellation?.Cancel(); } catch (ObjectDisposedException) { }
        try { _idleReceiverPoll?.Cancel(); } catch (ObjectDisposedException) { }
        StopDesktopTouch();
        try
        {
            using var busyWait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (_busy) await Task.Delay(50, busyWait.Token);
        }
        catch (OperationCanceledException) { }
        try
        {
            using var stopLimit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await Task.WhenAll(_outputControllers.Values.Select(controller => controller.StopAsync(stopLimit.Token)));
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException) { }
        try
        {
            await _capture.StopAsync();
            ReleaseLegacyDisplay();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
        try
        {
            await Task.WhenAll(_pairedReceivers.Values.Select(client => ReleaseReceiverLease(client, TimeSpan.FromSeconds(2))));
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or HttpRequestException) { }
    }

    internal DesktopReceiver[] ReadDesktopReceivers(Dictionary<string, ReceiverPreferences> preferences) => _pairedReceivers.Values
        .OrderBy(client => client.Address.ToString(), StringComparer.Ordinal)
        .Select(client => ReadDesktopReceiver(client, preferences)).ToArray();

    DesktopReceiver ReadDesktopReceiver(BoxClient client, Dictionary<string, ReceiverPreferences>? preferenceSnapshot = null)
    {
        var address = client.Address.ToString();
        var inventory = _inventories.GetValueOrDefault(address);
        var controller = _outputControllers.GetValueOrDefault(address);
        var preferences = SafeReadPreferences(client, preferenceSnapshot);
        var selection = preferences.Selected?.FirstOrDefault();
        var online=inventory is not null && ReceiverOnline(address);
        var reported=(inventory?.Outputs??[]).GroupBy(output=>output.Connector).ToDictionary(group=>group.Key,group=>group.First());
        var captureAllowed = online && !ReceiverLeaseLost(client, inventory!);
        var legacy = captureAllowed && _desiredConnection && _desiredVideoPort != 0 && _legacyCaptureOwner == client && client == _client &&
            inventory?.Layout != "outputs" ? _capture.Diagnostics : null;
        var connectors=reported.Keys.Concat(controller?.Errors.Keys??[]).Distinct(StringComparer.Ordinal);
        var outputs=connectors.Select(connector=>{
            var output=reported.GetValueOrDefault(connector);
            var occupied=output is {Occupied:true} or {State:"in_use"};
            var owned=OwnsOutput(address, connector);
            var metrics=online && owned && !occupied ? output : null;
            var failure=output?.LastError is {Length:>0} code?Error(code):
                output?.State=="streaming" && owned?null:controller?.Errors.GetValueOrDefault(connector);
            return new DesktopOutput(connector,output?.State??"error",occupied?null:failure,occupied,
                online && controller?.CanRetry(inventory!,connector)==true,controller?.ReadWindowsMode(connector,useCache:true),
                metrics?.StreamProfile is {} stream?new Mode(stream.Width,stream.Height,stream.Fps):null,
                metrics?.Decoder, owned, metrics?.Codec, metrics?.ConnectMs ?? 0, metrics?.StreamProfile?.BitrateKbps ?? 0,
                metrics?.Stats).WithCapture(captureAllowed, controller?.HasRoute(connector) == true
                    ? controller.CaptureFor(connector) : connector == inventory?.Display?.Connector ? legacy : null);
        }).ToArray();
        DesktopOutput? legacyOutput = null;
        if (legacy != null && inventory?.Display?.Connector is { Length: > 0 } connector && OwnsOutput(address, connector))
        {
            // A reported route's state takes precedence over the receiver-wide state.
            var primary = outputs.Length == 0
                ? new DesktopOutput(connector, inventory.State, null, false).WithCapture(captureAllowed, legacy)
                : outputs.FirstOrDefault(item => item.Connector == connector);
            if (primary?.HostCapture != null) legacyOutput = primary;
        }
        var split=inventory?.SplitDisplays;
        var savedCount=preferences.Selected?.Length??0;
        if(inventory is not null && preferences.RequestedSplit(inventory) is not null)
        {
            var planned=preferences.Eligible(inventory);
            savedCount=planned.Length;
            if(split is not {Length:>0})split=planned;
        }
        var info = _receiverInfo.GetValueOrDefault(address);
        var touchRunning = _touchRun is { IsCancellationRequested: false };
        var tools = new ReceiverTools(
            Version: info?.Version is { Length: > 0 } ver ? UpdateVersion.ReceiverVersionLabel(info.Platform, ver) : null,
            UpdateAvailable: info?.StagedUpdate != null || HasNewerReceiverRelease(info), Updating: info?.Updating == true,
            WakeSupported: info?.DisplayWake ?? (info?.Platform == "linux" && info.HostDisplayPower),
            Standby: inventory?.PowerState == "standby" || inventory?.Outputs?.Any(o => !o.Occupied && o.PowerState is "standby" or "blackout" or "wake_failed") == true,
            LegacyPower: info?.HostDisplayPower == true && inventory?.Config == null,
            CompatibilityModes: info is { ExactOutputModes: false } && inventory?.Displays?.Any(d => d.Modes?.Any(m=>Math.Abs(m.Rate-75)<=0.2)==true)==true,
            Experimental: preferences.Experimental, PerOutput: info?.OutputStreaming == true,
            TouchSupported: info?.TouchReturn == true, TouchActive: touchRunning && _touchOwner == client,
            TouchBlocked: touchRunning && _touchOwner != client,
            Busy: inventory?.Usage is "busy" or "shared" or "owned" || inventory?.ExternalCast != null || client.HasLease,
            RepairRequired: _repairReasons.ContainsKey(address), TouchError: _touchErrorOwner == client ? _touchError : null);
        return new DesktopReceiver(address, client.Fingerprint, KnownReceiverId(address), info?.Platform,
            ReceiverSessionActive(client), inventory?.SplitPlayback == true, inventory is null ? [] : SplitParents(inventory),
            outputs,
            _repairReasons.GetValueOrDefault(address) is { } repair ? Error(repair) : controller?.Errors.Values.FirstOrDefault() ??
                (_offlineReceivers.Contains(address) ? Text("接收端离线", "Receiver offline") : null),
            preferences.UseSplit ? preferences.ActiveSplitPlan : null, selection?.Connector, selection?.Edid, preferences.SplitPlans,
            inventory?.SplitWidthLimit ?? 3840, inventory?.SplitHeightLimit ?? 2160, inventory?.SplitBudgetKbps ?? 0,
            online,inventory?.Config,inventory?.DisplayGeneration??0,inventory?.IdleSeconds,inventory?.Published,
            split,savedCount,info?.Hardware?.Model,inventory?.HostDisplay is "off" or "suspended",tools,legacyOutput,
            CaptureMirror: string.IsNullOrEmpty(inventory?.Layout) ? null : inventory.Layout == "mirror");
    }

    internal async Task<DesktopReply> ExecuteDesktopCommand(DesktopCommand command, CancellationToken cancellation)
    {
        if (command.Action == "list") return ReadDesktopDashboard();
        // The pipe executes one command at a time on the WinForms thread. A poll can
        // yield during network I/O. Draft changes do not modify saved or active routes.
        if (!_userBusy && _connectCancellation is null && command.Action is ("focus" or "check-display" or "select-available" or "clear-selection" or "layout-read" or "layout-preview"))
        {
            cancellation.ThrowIfCancellationRequested();
            return await ExecuteDesktopDashboardCommand(command, cancellation);
        }

        _desktopActionWaiting = true;
        try
        {
            _idleReceiverPoll?.Cancel();
            while (_busy) await Task.Delay(50, cancellation);
        }
        finally { _desktopActionWaiting = false; }
        cancellation.ThrowIfCancellationRequested();
        _busy = true;
        var previousStatus = (_statusMessage, _status.Text);
        try
        {
            ApplyPendingDesktopFocus();
            var reply = await DispatchDesktopAction(command, Execute);
            if (reply.ElevationPrompt != null) (_statusMessage, _status.Text) = previousStatus;
            return reply;
        }
        finally
        {
            ReleaseIdleDisplaySession();
            _busy = false;
            SyncPrivacyMonitorTimer();
            ScheduleWakePoll();
        }

        async Task<DesktopReply> Execute(DesktopCommand command)
        {
            switch (command.Action)
            {
                case "pair":
                case "open-paired":
                    if (!IPAddress.TryParse(command.Address, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                        ip.ToString() != command.Address || !Hex(command.DeviceId, 32) || !Hex(command.Fingerprint, 64))
                        throw new BoxRequestException("PAIR_SETUP_FAILED");
                    var expected = new ReceiverDiscovery.Candidate(ip, command.DeviceId!, command.Fingerprint!, null, true);
                    var registered = command.Action == "open-paired" ? await OpenDiscoveredReceiver(expected, cancellation) :
                        command.Code is { Length: 6 } code && code.All(char.IsAsciiDigit) ? await PairReceiver(ip, code, expected, cancellation) :
                        throw new BoxRequestException("PAIR_SETUP_FAILED");
                    var paired = _pairedReceivers[registered];
                    await ReadInventory(paired, cancellation);
                    return ReadDesktopDashboard() with { Receiver = ReadDesktopReceiver(paired) };
                case "refresh":
                    var refresh = RequireDesktopReceiver(command);
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(4));
                        try { await ReadInventory(refresh, deadline.Token, cancellation); }
                        catch (Exception error) when (!cancellation.IsCancellationRequested &&
                            (error is HttpRequestException or OperationCanceledException or BoxRequestException)) { }
                    }
                    return ReadDesktopDashboard() with { Receiver = ReadDesktopReceiver(refresh) };
                case "connect":
                    var client = RequireDesktopReceiver(command);
                    await ConnectDesktopDisplay(client, command, cancellation);
                    return new DesktopReply(Receiver: ReadDesktopReceiver(client));
                case "disconnect":
                    var disconnect = RequireDesktopReceiver(command);
                    if (ReceiverSessionActive(disconnect)) await DisconnectSingleReceiverAndRefreshAsync(disconnect.Address.ToString());
                    UpdateOutputList();
                    return ReadDesktopDashboard() with {Receiver=ReadDesktopReceiver(disconnect)};
                default:
                    return await ExecuteDesktopDashboardCommand(command, cancellation);
            }
        }
        static bool Hex(string? value, int length) => value?.Length == length && value.All(Uri.IsHexDigit);
    }

    internal static async Task<DesktopReply> DispatchDesktopAction(DesktopCommand command, Func<DesktopCommand,Task<DesktopReply>> execute)
    {
        if (!command.IsInteractiveConnect && command.ConfirmElevation) command = command with { ConfirmElevation = false };
        try { return await execute(command); }
        catch (ElevationConfirmationRequiredException ex) when (command.IsInteractiveConnect)
        {
            return new DesktopReply(ElevationPrompt: ex.Prompt);
        }
    }

    bool ApplyPendingDesktopFocus()
    {
        if (!_desktopFocusPending) return false;
        _desktopFocusPending = false;
        if (_receiverFilter is not { } address || !_pairedReceivers.ContainsKey(address) || address == _client?.Address.ToString()) return false;
        SelectReceiver(address);
        return true;
    }

    BoxClient RequireDesktopReceiver(DesktopCommand command)
    {
        if (command.Address is null || !_pairedReceivers.TryGetValue(command.Address, out var client) ||
            !StringComparer.OrdinalIgnoreCase.Equals(client.Fingerprint, command.Fingerprint)) throw new BoxRequestException("AUTH_EXPIRED");
        return client;
    }

    async Task ConnectDesktopDisplay(BoxClient client, DesktopCommand command, CancellationToken cancellation)
    {
        var inventory = await ReadInventory(client, cancellation);
        if (inventory.Usage == "busy") throw new BoxRequestException("RECEIVER_IN_USE");
        var info = _receiverInfo[client.Address.ToString()];
        if (!info.OutputStreaming || inventory.PlaybackSupported == false) throw new InvalidOperationException(PlaybackExplanation(inventory));
        var display = SplitParents(inventory).SingleOrDefault(item => item.Connector == command.Connector &&
            StringComparer.OrdinalIgnoreCase.Equals(item.EdidSha256, command.Edid)) ?? throw new BoxRequestException("DISPLAY_CHANGED");
        var split = command.Plan;
        if (split is not null)
        {
            if (!inventory.SplitPlayback || !split.Matches(display)) throw new BoxRequestException("DISPLAY_CHANGED");
            var preview = await client.PreviewSplit(inventory.DisplayGeneration, split, cancellation);
            var selected = preview.Regions.Where(region => region.Selected).ToArray();
            if (!preview.BudgetFits || selected.Length is < 1 or > 2) throw new BoxRequestException("OUTPUT_BUDGET_EXCEEDED");
            if (selected.Any(region => !region.ModeSupported)) throw new BoxRequestException("MODE_UNSUPPORTED");
        }
        var preferences = _preferences.ReadForExplicitConnection(client) with
        {
            Selected = [OutputSelection.From(display)], UseSplit = split is not null, ActiveSplitPlan = split, ResumeRequested = true
        };
        await ConnectWithPreparation(client, inventory, info, preferences, command.ConfirmElevation, cancellation, async () =>
        {
            var current = await ReadInventory(client, cancellation);
            if (current.DisplayGeneration != inventory.DisplayGeneration || !SplitParents(current).Any(item =>
                item.Connector == command.Connector && StringComparer.OrdinalIgnoreCase.Equals(item.EdidSha256, command.Edid)) ||
                split != null && preferences.RequestedSplit(current) == null) throw new BoxRequestException("DISPLAY_CHANGED");
            SelectReceiver(client.Address.ToString());
            await ConnectOutputs(client, current, preferences, info.ExactOutputModes, cancellation);
            _preferences.Save(client, preferences);
            await ReadInventory(client, cancellation);
        });
    }
}
