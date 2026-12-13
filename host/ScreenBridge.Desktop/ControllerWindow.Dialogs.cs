using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace ScreenBridge.Desktop;

sealed partial class ControllerWindow
{
    Window Dialog(string title, double width = 520) => new()
    {
        Title = title, Width = width, MinWidth = Math.Min(width, 390), SizeToContent = SizeToContent.Height,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = BackgroundBrush, CanResize = false
    };

    Task<bool> ConfirmAsync(string title, string description) => ConfirmSettingsAsync(title, description);

    Grid DiscoveryResultRow(ReceiverDiscovery.Candidate device, Action<ReceiverDiscovery.Candidate> select, Func<ReceiverDiscovery.Candidate, Task>? relocate = null)
    {
        var description = Hint($"{device.Address} · {PlatformName(device.Platform ?? "")}");
        description.VerticalAlignment = VerticalAlignment.Center;
        var matched = devices.FirstOrDefault(entry => entry.Paired && device.MatchesSavedIdentity(entry.Fingerprint, entry.DeviceId));
        Control trailing;
        if (matched is not null && !string.Equals(matched.Address, device.Address.ToString(), StringComparison.Ordinal) && relocate is not null && OperatingSystem.IsWindows())
        {
            trailing = Action(T("更新地址", "Update address"), () => relocate(device));
        }
        else if (matched is not null)
        {
            var status = Label(13, AccentBrush, true);
            status.Text = T("已匹配", "Paired");
            trailing = status;
        }
        else if (!device.CanPair)
        {
            var status = Label(13, WarningBrush, false);
            status.Text = T("需升级", "Update required");
            trailing = status;
        }
        else
        {
            trailing = Action(T("匹配", "Match"), () => { select(device); return Task.CompletedTask; });
        }
        var row = Pair(description, trailing);
        row.MinHeight = 34;
        return row;
    }

    async Task ShowAddReceiverAsync(string? initialAddress = null)
    {
        if (operation is not null || closing) return;
        if (OperatingSystem.IsWindows() && windowsSession is null) await RunOperation(StartConnectionHostAsync);
        if (OperatingSystem.IsWindows() && windowsSession is null) return;
        await ShowReceiverDialogAsync(initialAddress, ReceiverDiscovery.Find);
    }

    async Task ShowReceiverDialogAsync(string? initialAddress,
        Func<CancellationToken, IProgress<ReceiverDiscovery.Candidate>, Task<ReceiverDiscovery.Candidate[]>> discover)
    {
        var dialog = Dialog(initialAddress is null ? T("添加接收端", "Add receiver") : T("重新配对接收端", "Re-pair receiver"), 505);
        dialog.SizeToContent = SizeToContent.Manual;
        dialog.Height = 366;
        var root = new Grid { Margin = new Thickness(18), RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 9 };
        var page = new ContentControl();
        Place(root, page, 0, 0);
        var cancel = new Button();
        cancel.HorizontalAlignment = HorizontalAlignment.Right;
        Place(root, cancel, 0, 1);
        dialog.Content = root;
        var ip = new TextBox { Text = initialAddress, MaxLength = 15, Watermark = "192.168.9.18" };
        var results = new StackPanel { Spacing = 4 };
        var scanStatus = Hint("");
        var pairingStatus = Hint("");
        var targetLabel = Hint("");
        var complete = new Button();
        var manualMatch = new Button();
        var ipError=Hint("");ipError.Foreground=WarningBrush;ipError.IsVisible=false;
        ip.TextChanged+=(_,_)=>ipError.IsVisible=false;
        var scan = new Button();
        var rescan = new Button();
        var backToManual = new Button();
        var boxes = Enumerable.Range(1, 6).Select(index => new TextBox
        {
            Width = 43, Height = 43, MaxLength = 6, FontSize = 19, TextAlignment = Avalonia.Media.TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, Watermark = "·"
        }).ToArray();
        IPAddress? target = null;
        ReceiverDiscovery.Candidate? selectedCandidate = null;
        CancellationTokenSource? scanning = null;
        CancellationTokenSource? pairing = null;
        var fromResults = false;
        var updatingCode = false;

        var manual = Card(new StackPanel { Spacing = 12, Children =
        {
            Field(T("接收端 IPv4 地址", "Receiver IPv4 address"), ip),
            Hint(T("输入接收端等待页上显示的 IP 地址。", "Enter the IPv4 address shown on the receiver’s standby screen.")),
            ipError,Buttons(manualMatch, scan)
        } });
        var scanPage = Card(new StackPanel { Spacing = 8, Children =
        {
            Section(T("局域网接收端", "Receivers on this network")), scanStatus,
            new ScrollViewer { Content = results, MaxHeight = 134 },
            Buttons(backToManual, rescan)
        } });
        var boxPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var box in boxes) boxPanel.Children.Add(box);
        var backFromCode = Action(T("返回", "Back"), BackAsync);
        var codePage = Card(new StackPanel { Spacing = 10, Children =
        {
            targetLabel, Section(T("六位配对码", "Six-digit pairing code")), boxPanel, pairingStatus,
            Buttons(backFromCode, complete)
        } });
        Open(cancel, T("取消", "Cancel"), CloseOrCancelAsync);
        Open(manualMatch, T("匹配", "Match"), MatchManuallyAsync);
        Open(scan, T("扫描局域网", "Scan local network"), ShowResultsAsync);
        Open(rescan, T("重新扫描", "Scan again"), ScanAsync);
        Open(backToManual, T("手动输入 IP", "Enter IP manually"), ShowManualAsync);
        Open(complete, T("完成配对", "Complete pairing"), PairAsync);
        Primary(complete);
        Primary(manualMatch);
        for (var i = 0; i < boxes.Length; i++)
        {
            var index = i;
            var box = boxes[index];
            Avalonia.Automation.AutomationProperties.SetName(box, T($"配对码第 {i + 1} 位", $"Pairing digit {i + 1}"));
            box.GotFocus += (_, _) => box.SelectAll();
            box.TextChanged += (_, _) => OnDigitChanged(index);
            box.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.Back && string.IsNullOrEmpty(box.Text) && index > 0)
                {
                    boxes[index - 1].Text = "";
                    boxes[index - 1].Focus();
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter) { e.Handled = true; await PairAsync(); }
            };
        }
        ip.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await MatchManuallyAsync(); } };
        dialog.KeyDown += async (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; await CloseOrCancelAsync(); } };
        dialog.Closing += async (_, e) =>
        {
            if (pairing is not null) { e.Cancel = true; await CloseOrCancelAsync(); }
            else { scanning?.Cancel(); ResetCode(); }
        };
        page.Content = manual;
        dialog.Opened += async (_, _) => { if (initialAddress is null) ip.Focus(); else await MatchManuallyAsync(); };
        var paired = await dialog.ShowDialog<ReceiverEntry?>(this);
        if (paired is not null) await RunOperation(() => FocusReceiverAsync(paired));

        string Code() => string.Concat(boxes.Select(box => box.Text));

        void OnDigitChanged(int index)
        {
            if (updatingCode) return;
            var digits = new string((boxes[index].Text ?? "").Where(char.IsAsciiDigit).Take(6).ToArray());
            updatingCode = true;
            try
            {
                if (digits.Length <= 1) boxes[index].Text = digits;
                else
                {
                    if (digits.Length == boxes.Length) index = 0;
                    for (var i = 0; i < digits.Length && index + i < boxes.Length; i++) boxes[index + i].Text = digits[i].ToString();
                }
            }
            finally { updatingCode = false; }
            if (digits.Length > 0)
            {
                var next = index + digits.Length;
                if (next < boxes.Length) boxes[next].Focus();
                else complete.Focus();
            }
            complete.IsEnabled = pairing is null && Code().Length == boxes.Length;
        }

        void ResetCode()
        {
            updatingCode = true;
            try { foreach (var box in boxes) box.Text = ""; }
            finally { updatingCode = false; }
            complete.IsEnabled = false;
        }

        Task ShowManualAsync() { scanning?.Cancel(); page.Content = manual; ip.Focus(); return Task.CompletedTask; }

        Task BackAsync()
        {
            if (pairing is not null) return Task.CompletedTask;
            ResetCode();
            if (fromResults) { page.Content = scanPage; rescan.Focus(); return Task.CompletedTask; }
            return ShowManualAsync();
        }

        async Task ShowResultsAsync()
        {
            page.Content = scanPage;
            if (results.Children.Count == 0) await ScanAsync();
            else rescan.Focus();
        }

        async Task MatchManuallyAsync()
        {
            var text = ip.Text?.Trim();
            if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != text)
            {
                ipError.Text=T("请输入完整的 IPv4 地址，例如 192.168.9.18。", "Enter a complete IPv4 address, for example 192.168.9.18.");ipError.IsVisible=true;
                ip.Focus();
                return;
            }
            manualMatch.IsEnabled = scan.IsEnabled = ip.IsEnabled = false;
            ipError.Foreground = MutedBrush;
            ipError.Text = T("正在查找接收端…", "Checking receiver…");
            ipError.IsVisible = true;
            try
            {
                using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var found = await ReceiverDiscovery.Probe(address, probeTimeout.Token);
                if (found is null)
                {
                    ipError.Foreground = WarningBrush;
                    ipError.Text = T("接收端未响应，请确认接收端已开启且与本机在同一局域网。", "The receiver did not respond. Verify it is open on the same local network.");
                    ipError.IsVisible = true;
                    ip.Focus();
                    return;
                }
                if (OperatingSystem.IsWindows())
                {
                    if (!found.CanPair)
                    {
                        ipError.Foreground = WarningBrush;
                        ipError.Text = T("请先升级接收端，再使用六位码配对。", "Update the receiver to use six-digit pairing.");
                        ipError.IsVisible = true;
                        ip.Focus();
                        return;
                    }
                    ipError.IsVisible = false;
                    PrepareCode(address, found);
                }
                else
                {
                    ipError.IsVisible = false;
                    SelectDiscovery(found);
                }
            }
            catch (OperationCanceledException)
            {
                ipError.Foreground = WarningBrush;
                ipError.Text = T("连接接收端超时，请检查地址和防火墙设置。", "Timed out reaching the receiver. Check the address and firewall.");
                ipError.IsVisible = true;
                ip.Focus();
            }
            finally
            {
                manualMatch.IsEnabled = scan.IsEnabled = ip.IsEnabled = true;
            }
        }

        void SelectDiscovery(ReceiverDiscovery.Candidate candidate)
        {
            scanning?.Cancel();
            if (OperatingSystem.IsWindows()) PrepareCode(candidate.Address, candidate);
            else
            {
                AddDiscovered(candidate);
                dialog.Close(devices.First(entry => entry.Id == ReceiverKey(candidate)));
            }
        }

        void PrepareCode(IPAddress address, ReceiverDiscovery.Candidate? candidate)
        {
            target = address;
            selectedCandidate = candidate;
            fromResults = candidate is not null;
            ResetCode();
            page.Content = codePage;
            targetLabel.Text = $"{address}{(candidate is null ? "" : $" · {PlatformName(candidate.Platform ?? "")}")}";
            pairingStatus.Foreground = MutedBrush;
            pairingStatus.Text = T("输入接收端显示的六位配对码。", "Enter the six-digit code shown on the receiver.");
            boxes[0].Focus();
        }

        async Task ScanAsync()
        {
            if (scanning is not null) { scanning.Cancel(); return; }
            using var run = new CancellationTokenSource();
            scanning = run;
            results.Children.Clear();
            scanStatus.Text = T("正在扫描局域网…", "Scanning LAN…");
            rescan.Content = T("停止扫描", "Stop scan");
            var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddResult(ReceiverDiscovery.Candidate device)
            {
                if (scanning != run || run.IsCancellationRequested || !reported.Add(ReceiverKey(device))) return;
                results.Children.Add(DiscoveryResultRow(device, SelectDiscovery, RelocatePairedAsync));
            }
            try
            {
                var found = await discover(run.Token, new Progress<ReceiverDiscovery.Candidate>(AddResult));
                foreach (var device in found) AddResult(device);
                scanStatus.Text = reported.Count == 0
                    ? T("未发现接收端。请确认与本机在同一局域网，或改用手动输入 IP。", "No receivers found. Check that both devices share a LAN, or enter the IP manually.")
                    : T($"发现 {reported.Count} 台接收端。", $"Found {reported.Count} receivers.");
            }
            catch (OperationCanceledException) { scanStatus.Text = T("扫描已停止。", "Scan stopped."); }
            catch (System.Net.NetworkInformation.NetworkInformationException) { scanStatus.Text = T("无法读取网络接口。", "Could not read network interfaces."); }
            finally { rescan.Content = T("重新扫描", "Scan again"); scanning = null; }
        }

        async Task RelocatePairedAsync(ReceiverDiscovery.Candidate candidate)
        {
            if (pairing is not null || windowsSession is null || operation is not null || closing) return;
            scanning?.Cancel();
            using var run = new CancellationTokenSource();
            pairing = run;
            scanStatus.Text = T($"正在将已配对接收端地址更新为 {candidate.Address}…", $"Updating paired receiver address to {candidate.Address}…");
            try
            {
                ReceiverEntry? updated = null;
                await RunOperation(async () =>
                {
                    var reply = await windowsSession!.SendAsync(new DesktopCommand("open-paired", candidate.Address.ToString(),
                        candidate.Fingerprint, candidate.DeviceId), run.Token);
                    if (reply.Receiver is not { } receiver) throw new IOException(T("未返回更新后的接收端信息。", "The host did not return the updated receiver."));
                    ApplyDashboardReply(reply);
                    updated = devices.FirstOrDefault(entry => entry.Paired && StringComparer.OrdinalIgnoreCase.Equals(entry.Fingerprint, receiver.Fingerprint));
                });
                if (updated is not null)
                {
                    pairing = null;
                    dialog.Close(updated);
                }
                else if (!string.IsNullOrEmpty(dashboardStatus.Text))
                {
                    scanStatus.Text = dashboardStatus.Text;
                }
            }
            catch (OperationCanceledException) { scanStatus.Text = T("已取消更新地址。", "Address update canceled."); }
            finally { pairing = null; }
        }

        async Task PairAsync()
        {
            if (target is null || pairing is not null || windowsSession is null || operation is not null || closing || Code().Length != boxes.Length) return;
            using var run = new CancellationTokenSource();
            pairing = run;
            var digits = Code();
            foreach (var box in boxes) box.IsEnabled = false;
            backFromCode.IsEnabled = false;
            complete.IsEnabled = false;
            pairingStatus.Foreground = MutedBrush;
            pairingStatus.Text = T("正在配对…", "Pairing…");
            try
            {
                var candidate = selectedCandidate ?? await ReceiverDiscovery.Probe(target, run.Token);
                if (candidate is null) { pairingStatus.Foreground = WarningBrush; pairingStatus.Text = T("接收端未响应。", "The receiver did not respond."); return; }
                if (!candidate.CanPair) { pairingStatus.Foreground = WarningBrush; pairingStatus.Text = T("请先升级接收端，再使用六位码配对。", "Update the receiver to use six-digit pairing."); return; }
                run.Token.ThrowIfCancellationRequested();
                ReceiverEntry? pairedEntry = null;
                string? failure = null;
                await RunOperation(async () =>
                {
                    try
                    {
                        var reply = await windowsSession!.SendAsync(new DesktopCommand("pair", target.ToString(),
                            candidate.Fingerprint, candidate.DeviceId, Code: digits), run.Token);
                        if (reply.Receiver is not { } receiver) throw new IOException(T("配对未返回接收端。", "Pairing did not return the receiver."));
                        ApplyDashboardReply(reply);
                        pairedEntry = devices.FirstOrDefault(entry => entry.Paired && StringComparer.OrdinalIgnoreCase.Equals(entry.Fingerprint, receiver.Fingerprint));
                    }
                    catch (OperationCanceledException) { failure = T("配对已取消。", "Pairing was canceled."); }
                    catch (DesktopCommandException error) { ResetCode(); failure = error.Message; }
                    catch (Exception error) when (error is IOException or System.Text.Json.JsonException)
                    {
                        failure = T("Windows 连接模块已断开，请重新加载后再试。", "The Windows connection module disconnected. Reload and try again.");
                        throw;
                    }
                });
                if (pairedEntry is not null)
                {
                    ResetCode();
                    pairing = null;
                    dialog.Close(pairedEntry);
                }
                else if (failure is not null)
                {
                    pairingStatus.Foreground = WarningBrush;
                    pairingStatus.Text = failure;
                }
            }
            catch (OperationCanceledException) { pairingStatus.Foreground = MutedBrush; pairingStatus.Text = T("配对已取消。", "Pairing was canceled."); }
            catch (Exception error) when (error is InvalidOperationException or IOException or System.Text.Json.JsonException) { pairingStatus.Foreground = WarningBrush; pairingStatus.Text = error.Message; }
            finally
            {
                pairing = null;
                backFromCode.IsEnabled = true;
                foreach (var box in boxes) box.IsEnabled = true;
                complete.IsEnabled = Code().Length == boxes.Length;
                if (dialog.IsVisible) boxes[0].Focus();
            }
        }

        async Task CloseOrCancelAsync()
        {
            if (pairing is null) { dialog.Close(); return; }
            pairing.Cancel();
            if (windowsSession is not { } session) return;
            try { await session.CancelPendingAsync(); }
            catch (Exception error) when (error is IOException or ObjectDisposedException) { pairingStatus.Text = error.Message; }
        }
    }
}
