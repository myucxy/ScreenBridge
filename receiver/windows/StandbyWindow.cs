using System.Globalization;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ScreenBridge.Receiver;

sealed class StandbyWindow : Form
{
    static readonly Color Background = Color.FromArgb(10, 20, 37);
    static readonly Color Muted = Color.FromArgb(164, 185, 211);
    static readonly Color Accent = Color.FromArgb(118, 234, 212);
    static readonly Color Ink = Color.FromArgb(238, 245, 255);
    const Keys WindowShortcutModifiers = Keys.Control | Keys.Alt | Keys.Shift;
    const Keys MinimizeShortcut = WindowShortcutModifiers | Keys.M;
    const Keys ExitShortcut = WindowShortcutModifiers | Keys.Q;
    const Keys PowerMenuShortcut = WindowShortcutModifiers | Keys.P;
    const int PowerHotkeyId = 0x5342;
    const int WmHotkey = 0x0312;
    const uint ModAlt = 0x0001, ModControl = 0x0002, ModShift = 0x0004;
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool UnregisterHotKey(nint hWnd, int id);
    readonly ReceiverAgent agent;
    readonly bool lan;
    readonly string[] relaunchForwardArgs;
    readonly string languagePath;
    bool chinese;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 200 };
    readonly System.Windows.Forms.Timer pointerTimer = new() { Interval = 75 };
    readonly TouchOverlay touchOverlay;
    readonly PairingCodeView pin = new() { Name = "PairingCode" };
    readonly ComboBox language = new()
    {
        Name = "Language", DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
        DrawMode = DrawMode.OwnerDrawFixed, BackColor = Color.FromArgb(24, 43, 68), ForeColor = Ink
    };
    readonly LinkLabel updateLink = new() { AutoEllipsis = true, LinkColor = Accent, ActiveLinkColor = Ink, VisitedLinkColor = Accent, Visible = false, TextAlign = ContentAlignment.MiddleRight, BackColor = Color.Transparent };
    static readonly Regex ReleaseTag = new(@"\Av(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z", RegexOptions.CultureInvariant);
    string? releaseTag;
    string? releaseAsset;
    string? releaseChecksum;
    string? releaseDownloadState;
    string? releaseDownloadPath;
    static readonly string BuildVersion = FormatReceiverVersion(typeof(StandbyWindow).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+', 2)[0] ?? "");
    string currentVersion = BuildVersion;

    static string FormatReceiverVersion(string value)
    {
        const string suffix = "-receiver-preview";
        var version = value.Trim().TrimStart('v', 'V');
        if (version.EndsWith(suffix, StringComparison.Ordinal)) version = version[..^suffix.Length];
        return version.Length == 0 ? "Windows x64" : $"v{version} · Windows x64";
    }
    readonly string? playerError;
    readonly Dictionary<(string Family, float Size, FontStyle Weight), Font> fonts = [];
    readonly Dictionary<string, SecondaryStandbyWindow> secondaryWindows = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, (nint Hwnd, Rectangle Bounds)> placedPlayers = [];
    readonly Dictionary<string, (nint Player, RegionWindow Surface, bool Revealed)> regionPlayers = new(StringComparer.Ordinal);
    readonly HashSet<string> verifiedPlacedConnectors = new(StringComparer.OrdinalIgnoreCase);
    Font? languageFont;
    string[] addresses = [];
    DisplayRow[] outputs = [];
    ActivePlayerRow[] activePlayers = [];
    HashSet<string> sleepingConnectors = new(StringComparer.OrdinalIgnoreCase);
    string lastStatus = "";
    long lastPaintPage = -1;
    long nextNetworkCheck;
    int primaryDisplay;
    string? primaryConnector;
    string? splitParent;
    string receiverName = "";
    readonly HashSet<string> splitParents = new(StringComparer.OrdinalIgnoreCase);
    string? sessionState;
    bool available, busy, paired, playable;
    bool fullscreen;
    bool allowClose;
    bool showingPlayer;
    int playerPID;
    int visiblePlayerPID;
    bool powerMenuVisible;
    int powerMenuSelected;
    long powerMenuExpiresTick;
    PowerMenuOverlayForm? floatingPowerOsd;

    internal sealed record DisplayRow(int Number, string Port, int Width, int Height, double Refresh, bool Primary, int X, int Y);
    sealed record ActivePlayerRow(string Connector, int Pid, int X, int Y, int Width, int Height, string State, string? Parent, string? Placement);
    static readonly string[] PowerMenuOptions = ["reboot", "poweroff", "exit", "cancel"];

    internal StandbyWindow(ReceiverAgent agent, string root, bool lan, bool windowed, string? playerError, string[]? forwardArgs = null)
    {
        this.agent = agent;
        touchOverlay = new TouchOverlay(agent);
        this.lan = lan;
        this.relaunchForwardArgs = forwardArgs ?? [];
        this.playerError = playerError;
        languagePath = Path.Combine(root, "language");
        chinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        try
        {
            var setting = File.ReadAllText(languagePath).Trim();
            if (setting is "zh" or "en") chinese = setting == "zh";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Text = T("屏桥接收端 · Windows x64", "ScreenBridge Receiver · Windows x64");
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Background;
        ForeColor = Ink;
        DoubleBuffered = true;
        ResizeRedraw = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(860, 500);
        MinimumSize = new Size(480, 360);

        pin.Text = "—";
        pin.AccessibleName = T("6 位配对码", "Six-digit pairing code");
        language.Items.AddRange(["简体中文", "English"]);
        language.SelectedIndex = chinese ? 0 : 1;
        language.AccessibleName = T("界面语言", "Language");
        language.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var selected = (e.State & DrawItemState.Selected) != 0;
            using var bg = new SolidBrush(selected ? Color.FromArgb(32, 62, 92) : Color.FromArgb(20, 38, 60));
            e.Graphics.FillRectangle(bg, e.Bounds);
            var text = language.Items[e.Index]?.ToString() ?? "";
            TextRenderer.DrawText(e.Graphics, text, e.Font ?? language.Font, e.Bounds, selected ? Accent : Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        };
        language.SelectedIndexChanged += (_, _) =>
        {
            chinese = language.SelectedIndex == 0;
            Text = T("屏桥接收端 · Windows x64", "ScreenBridge Receiver · Windows x64");
            pin.AccessibleName = T("6 位配对码", "Six-digit pairing code");
            language.AccessibleName = T("界面语言", "Language");
            RefreshReleaseLink();
            try { File.WriteAllText(languagePath, chinese ? "zh" : "en"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            SyncSecondaryWindows();
            Invalidate();
        };

        updateLink.LinkClicked += (_, _) => OnUpdateLinkClicked();
        Controls.AddRange([pin, language, updateLink]);
        if (!windowed) SetFullscreen(true);
        timer.Tick += (_, _) => { TickPowerMenu(); ReadStatus(); };
        pointerTimer.Tick += (_, _) => { UpdatePlaybackVisibility(); touchOverlay.Track(); };
        Shown += (_, _) => { ReadStatus(); timer.Start(); SyncPointerTimer(); };
        Resize += (_, _) => PlaceControls();
        DpiChanged += (_, _) => { PlaceControls(); Invalidate(); };
        MouseDown += OnStandbyMouseDown;
        PlaceControls();
    }

    string T(string zh, string en) => chinese ? zh : en;

    bool IsPrimarySleeping => primaryConnector is not null && sleepingConnectors.Contains(primaryConnector);
    bool IsPrimarySplit => primaryConnector is not null && splitParents.Contains(primaryConnector);

    void OnUpdateLinkClicked()
    {
        if (releaseTag is null || busy || activePlayers.Length > 0) return;
        if (releaseDownloadState == "ready" &&
            !string.IsNullOrWhiteSpace(releaseAsset) &&
            !string.IsNullOrWhiteSpace(releaseChecksum))
        {
            var expectedPath = Path.GetFullPath(Path.Combine(agent.DownloadDirectory, Path.GetFileName(releaseAsset)));
            var downloadRoot = Path.GetFullPath(agent.DownloadDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (expectedPath.StartsWith(downloadRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(expectedPath))
            {
                try
                {
                    // Lock read-only (FileShare.Read denies concurrent writes/deletes) across SHA-256 verification and launch.
                    using var locked = new FileStream(expectedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var actualHash = Convert.ToHexString(SHA256.HashData(locked)).ToLowerInvariant();
                    if (!CryptographicOperations.FixedTimeEquals(
                            System.Text.Encoding.ASCII.GetBytes(actualHash),
                            System.Text.Encoding.ASCII.GetBytes(releaseChecksum.ToLowerInvariant())))
                    {
                        releaseDownloadState = "failed";
                        RefreshReleaseLink();
                        return;
                    }
                    var psi = new ProcessStartInfo(expectedPath) { UseShellExecute = false };
                    psi.ArgumentList.Add("--relaunch");
                    foreach (var arg in relaunchForwardArgs) psi.ArgumentList.Add(arg);
                    if (Process.Start(psi) is not null)
                    {
                        allowClose = true;
                        Close();
                        return;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    releaseDownloadState = "failed";
                    RefreshReleaseLink();
                    return;
                }
            }
        }
        if (releaseDownloadState is "ready" or "conflict")
        {
            try { Process.Start(new ProcessStartInfo(agent.DownloadDirectory) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { }
            if (releaseDownloadState == "conflict") { releaseDownloadState = "failed"; RefreshReleaseLink(); }
        }
        else if (agent.QueueCommand(JsonSerializer.Serialize(new { download_release = releaseTag })))
        {
            releaseDownloadState = "downloading";
            RefreshReleaseLink();
        }
    }

    void OpenPowerMenu()
    {
        powerMenuVisible = true;
        powerMenuSelected = PowerMenuOptions.Length - 1; // Default safely to Cancel
        powerMenuExpiresTick = Environment.TickCount64 + 10000;
        SyncPowerMenuOverlay();
        Invalidate();
    }

    void ClosePowerMenu()
    {
        if (!powerMenuVisible) return;
        powerMenuVisible = false;
        SyncPowerMenuOverlay();
        Invalidate();
    }

    bool IsPowerMenuActive => powerMenuVisible && Environment.TickCount64 < powerMenuExpiresTick;

    void MovePowerMenuSelection(int delta)
    {
        if (!IsPowerMenuActive)
        {
            if (powerMenuVisible) ClosePowerMenu();
            return;
        }
        powerMenuSelected = (powerMenuSelected + delta + PowerMenuOptions.Length) % PowerMenuOptions.Length;
        powerMenuExpiresTick = Environment.TickCount64 + 10000;
        SyncPowerMenuOverlay();
        Invalidate();
    }

    void CyclePowerMenu() => MovePowerMenuSelection(1);

    void ClickPowerMenuOption(int index)
    {
        if (!IsPowerMenuActive)
        {
            if (powerMenuVisible) ClosePowerMenu();
            return;
        }
        if (index < 0 || index >= PowerMenuOptions.Length) return;
        if (powerMenuSelected == index)
        {
            ExecutePowerOption(PowerMenuOptions[index]);
            return;
        }
        powerMenuSelected = index;
        powerMenuExpiresTick = Environment.TickCount64 + 10000;
        SyncPowerMenuOverlay();
        Invalidate();
    }

    void ExecutePowerOption(string option)
    {
        if (!IsPowerMenuActive)
        {
            if (powerMenuVisible) ClosePowerMenu();
            return;
        }
        ClosePowerMenu();
        var shutdownExe = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
        switch (option)
        {
            case "reboot":
                try { Process.Start(new ProcessStartInfo(shutdownExe, "/r /t 0") { CreateNoWindow = true, UseShellExecute = false }); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                break;
            case "poweroff":
                try { Process.Start(new ProcessStartInfo(shutdownExe, "/s /t 0") { CreateNoWindow = true, UseShellExecute = false }); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                break;
            case "exit":
                allowClose = true;
                Close();
                break;
        }
    }

    void TickPowerMenu()
    {
        if (!powerMenuVisible) return;
        if (Environment.TickCount64 >= powerMenuExpiresTick)
        {
            ClosePowerMenu();
            return;
        }
        SyncPowerMenuOverlay();
        Invalidate();
    }

    void SyncPowerMenuOverlay()
    {
        if (!powerMenuVisible || (!showingPlayer && Visible))
        {
            if (floatingPowerOsd is not null)
            {
                floatingPowerOsd.Close();
                floatingPowerOsd.Dispose();
                floatingPowerOsd = null;
            }
            return;
        }
        floatingPowerOsd ??= new PowerMenuOverlayForm(
            onClickRow: ClickPowerMenuOption,
            onMoveSelection: MovePowerMenuSelection,
            onConfirm: () => ExecutePowerOption(PowerMenuOptions[powerMenuSelected]),
            onClose: ClosePowerMenu);
        var rem = (int)Math.Max(0, Math.Ceiling((powerMenuExpiresTick - Environment.TickCount64) / 1000.0));
        floatingPowerOsd.UpdateState(chinese, powerMenuSelected, rem);
        if (!floatingPowerOsd.Visible)
        {
            var area = Screen.FromControl(this).Bounds;
            floatingPowerOsd.Location = new Point(area.Left + (area.Width - floatingPowerOsd.Width) / 2,
                area.Top + (area.Height - floatingPowerOsd.Height) / 2);
            floatingPowerOsd.Show();
        }
        floatingPowerOsd.BringToFront();
    }

    void OnStandbyMouseDown(object? sender, MouseEventArgs e)
    {
        if (!IsPowerMenuActive)
        {
            if (powerMenuVisible) ClosePowerMenu();
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        var rects = GetPowerMenuOptionRects();
        for (var i = 0; i < rects.Length; i++)
        {
            if (rects[i].Contains(e.Location))
            {
                ClickPowerMenuOption(i);
                return;
            }
        }
        ClosePowerMenu();
    }

    RectangleF[] GetPowerMenuOptionRects()
    {
        var scale = Math.Max(0.45f, Math.Min(ClientSize.Width / 1280f, ClientSize.Height / 720f));
        var boxW = 440f * scale;
        var boxH = 368f * scale;
        var x0 = (ClientSize.Width - boxW) / 2f;
        var y0 = (ClientSize.Height - boxH) / 2f;
        var rowH = 50f * scale;
        var gap = 10f * scale;
        var startY = y0 + 106f * scale;
        var padX = 32f * scale;
        var rects = new RectangleF[PowerMenuOptions.Length];
        for (var i = 0; i < PowerMenuOptions.Length; i++)
            rects[i] = new RectangleF(x0 + padX, startY + i * (rowH + gap), boxW - padX * 2, rowH);
        return rects;
    }

    void RefreshReleaseLink()
    {
        updateLink.Text = releaseDownloadState switch
        {
            "downloading" => T($"正在下载 {releaseTag}…", $"Downloading {releaseTag}…"),
            "ready" => T($"已验证 {releaseTag} · 点击重启升级", $"Verified {releaseTag} · Click to relaunch"),
            "conflict" => T("请移走同名文件 · 打开目录", "Move conflicting file · Open folder"),
            "busy" => T("连接使用中 · 空闲后可升级", "In use · Upgrade when idle"),
            "failed" => T("下载失败 · 点击重试", "Download failed · Click to retry"),
            _ => T($"新版本 {releaseTag} · 点击下载升级", $"New {releaseTag} · Click to upgrade")
        };
        updateLink.Enabled = releaseDownloadState is not ("downloading" or "busy");
        updateLink.Visible = releaseTag is not null && !busy && activePlayers.Length == 0 && !IsPrimarySleeping && !IsPrimarySplit;
    }

    void ReadStatus()
    {
        if (!agent.Running)
        {
            touchOverlay.Suspend();
            if (!available && pin.Text == "—" && lastStatus.Length != 0) return;
            lastStatus = "offline";
            available = false;
            sessionState = null;
            playerPID = 0;
            activePlayers = [];
            sleepingConnectors.Clear();
            releaseTag = null;
            releaseDownloadPath = null;
            RefreshReleaseLink();
            pin.Text = "—";
            RestoreStandby();
            CloseSecondaryWindows();
            SyncPointerTimer();
            Invalidate();
            return;
        }
        if (Environment.TickCount64 >= nextNetworkCheck)
        {
            nextNetworkCheck = Environment.TickCount64 + 5000;
            string[] current;
            try { current = GetAddresses(); }
            catch (NetworkInformationException) { current = []; }
            if (!addresses.SequenceEqual(current))
            {
                addresses = current;
                SyncSecondaryWindows();
                Invalidate();
            }
        }
        var page = Environment.TickCount64 / 7000;
        if (outputs.Length > 5 && page != lastPaintPage) Invalidate();
        lastPaintPage = page;
        try
        {
            using var input = new FileStream(agent.StatusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(input);
            var content = reader.ReadToEnd();
            if (lastStatus == content) return;
            using var json = JsonDocument.Parse(content);
            var details = json.RootElement;
            touchOverlay.SetTarget(details);
            available = true;
            if (details.TryGetProperty("current_version", out var curVer) && !string.IsNullOrWhiteSpace(curVer.GetString()))
            {
                currentVersion = FormatReceiverVersion(curVer.GetString()!);
            }
            receiverName = details.TryGetProperty("receiver_name", out var rName) ? (rName.GetString() ?? "").Trim() : "";
            var usageStr = details.TryGetProperty("usage", out var usage) ? usage.GetString() : null;
            busy = usageStr is "busy" or "shared";
            releaseTag = null;
            releaseAsset = null;
            releaseChecksum = null;
            if (details.TryGetProperty("receiver_release", out var release) && release.ValueKind == JsonValueKind.Object)
            {
                var tag = release.TryGetProperty("tag", out var valueTag) ? valueTag.GetString() : null;
                if (tag is not null && ReleaseTag.IsMatch(tag))
                {
                    releaseTag = tag;
                    releaseAsset = release.TryGetProperty("asset", out var aProp) ? aProp.GetString() : null;
                    releaseChecksum = release.TryGetProperty("checksum", out var cProp) ? cProp.GetString() : null;
                }
            }
            releaseDownloadState = null;
            releaseDownloadPath = null;
            if (releaseTag is not null && details.TryGetProperty("receiver_download", out var download) &&
                download.TryGetProperty("tag", out var downloadTag) && downloadTag.GetString() == releaseTag)
            {
                releaseDownloadState = download.TryGetProperty("state", out var state) ? state.GetString() : null;
                releaseDownloadPath = download.TryGetProperty("path", out var pathProp) ? pathProp.GetString() : null;
            }
            paired = details.TryGetProperty("paired", out var pairing) && pairing.GetBoolean();
            sessionState = details.TryGetProperty("state", out var session) ? session.GetString() : null;
            playerPID = details.TryGetProperty("player_pid", out var process) && process.TryGetInt32(out var pid) ? pid : 0;
            splitParent = details.TryGetProperty("split_parent", out var split) ? split.GetString() : null;
            splitParents.Clear();
            if (splitParent is not null) splitParents.Add(splitParent);
            if (details.TryGetProperty("split_parents", out var parents) && parents.ValueKind == JsonValueKind.Array)
                foreach (var item in parents.EnumerateArray()) if (item.GetString() is { } port) splitParents.Add(port);

            var nextPlayers = new List<ActivePlayerRow>();
            if (details.TryGetProperty("active_players", out var playersProp) && playersProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in playersProp.EnumerateArray())
                {
                    var conn = p.TryGetProperty("connector", out var cp) ? cp.GetString() ?? "" : "";
                    var pPid = p.TryGetProperty("pid", out var pp) && pp.TryGetInt32(out var pv) ? pv : 0;
                    var px = p.TryGetProperty("x", out var xp) && xp.TryGetInt32(out var xv) ? xv : 0;
                    var py = p.TryGetProperty("y", out var yp) && yp.TryGetInt32(out var yv) ? yv : 0;
                    var pw = p.TryGetProperty("width", out var wp) && wp.TryGetInt32(out var wv) ? wv : 0;
                    var ph = p.TryGetProperty("height", out var hp) && hp.TryGetInt32(out var hv) ? hv : 0;
                    var pState = p.TryGetProperty("state", out var sp) ? sp.GetString() ?? "" : "";
                    var parent = p.TryGetProperty("parent", out var parentProperty) ? parentProperty.GetString() : null;
                    var placement = p.TryGetProperty("placement", out var placementProperty) ? placementProperty.GetString() : null;
                    if (pPid > 0) nextPlayers.Add(new ActivePlayerRow(conn, pPid, px, py, pw, ph, pState, parent, placement));
                }
            }
            activePlayers = [.. nextPlayers];

            sleepingConnectors.Clear();
            if (details.TryGetProperty("sleeping_connectors", out var sleepProp) && sleepProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sleepProp.EnumerateArray())
                {
                    var conn = item.GetString();
                    if (!string.IsNullOrWhiteSpace(conn)) sleepingConnectors.Add(conn);
                }
            }

            playable = details.TryGetProperty("playback_supported", out var support) && support.GetBoolean();
            pin.Text = details.TryGetProperty("pin", out var value) && value.GetString() is { Length: 6 } code ? code : "—";
            outputs = details.TryGetProperty("displays", out var displays) && displays.ValueKind == JsonValueKind.Array
                ? displays.EnumerateArray().Select(display =>
            {
                var mode = display.GetProperty("current");
                return new DisplayRow(
                    display.TryGetProperty("number", out var number) ? number.GetInt32() : 0,
                    display.GetProperty("connector").GetString() ?? "",
                    mode.GetProperty("width").GetInt32(),
                    mode.GetProperty("height").GetInt32(),
                    mode.GetProperty("rate").GetDouble(),
                    display.TryGetProperty("primary", out var isPrim) && isPrim.GetBoolean(),
                    display.TryGetProperty("x", out var dx) ? dx.GetInt32() : 0,
                    display.TryGetProperty("y", out var dy) ? dy.GetInt32() : 0);
            }).OrderBy(display => display.Number).ToArray() : [];
            var primRow = outputs.FirstOrDefault(o => o.Primary) ?? outputs.FirstOrDefault();
            primaryDisplay = primRow?.Number ?? 0;
            primaryConnector = primRow?.Port;
            if (fullscreen && primRow is not null && primRow.Width >= 320 && primRow.Height >= 240)
            {
                var targetBounds = new Rectangle(primRow.X, primRow.Y, primRow.Width, primRow.Height);
                if (Bounds != targetBounds) Bounds = targetBounds;
            }

            var primaryCovered = IsPrimarySleeping || IsPrimarySplit;
            pin.Visible = !primaryCovered;
            language.Visible = !primaryCovered;
            RefreshReleaseLink();

            SyncSecondaryWindows();
            UpdatePlaybackVisibility();
            SyncPointerTimer();
            lastStatus = content;
            Invalidate();
        }
        catch (IOException) { }
        catch (JsonException) { }
    }

    void SyncPointerTimer()
    {
        var anyActivePlayer = activePlayers.Length > 0 || sessionState is "starting" or "rendering_unverified" or "streaming";
        var active = agent.Running && (touchOverlay.HasTarget || anyActivePlayer);
        if (active && !pointerTimer.Enabled) pointerTimer.Start();
        else if (!active && pointerTimer.Enabled) pointerTimer.Stop();
    }

    void RestoreStandby()
    {
        if (!showingPlayer) return;
        showingPlayer = false;
        visiblePlayerPID = 0;
        TopMost = fullscreen;
        Show();
        if (fullscreen) TouchOverlay.RaiseCover(Handle);
        SyncPowerMenuOverlay();
    }

    void UpdatePlaybackVisibility()
    {
        if (IsPrimarySplit) RestoreStandby();
        // Position every active Moonlight window onto its exact target monitor coordinates BEFORE revealing it.
        var livePids = new HashSet<int>();
        var nextVerified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ActivePlayerRow? primaryActive = null;
        foreach (var player in activePlayers)
        {
            if (player.Parent is not null)
            {
                UpdateSplitPlayer(player);
                continue;
            }
            if (player.State is not ("starting" or "rendering_unverified" or "streaming")) continue;
            livePids.Add(player.Pid);
            var hwnd = TouchOverlay.FindPlaybackWindow(player.Pid);
            if (hwnd != 0 && player.Width >= 2 && player.Height >= 2)
            {
                var targetRect = new Rectangle(player.X, player.Y, player.Width, player.Height);
                bool placed;
                if (!fullscreen)
                {
                    placed = TouchOverlay.IsWindowOnMonitor(hwnd, targetRect, requireCoverage: false) ||
                             TouchOverlay.MoveWindowToMonitor(hwnd, targetRect);
                }
                else
                {
                    placed = placedPlayers.TryGetValue(player.Pid, out var prev) &&
                             prev.Hwnd == hwnd &&
                             prev.Bounds == targetRect &&
                             TouchOverlay.IsWindowOnMonitor(hwnd, targetRect, requireCoverage: true);
                    if (!placed)
                    {
                        placed = TouchOverlay.PlacePlaybackWindow(hwnd, targetRect.X, targetRect.Y, targetRect.Width, targetRect.Height);
                        if (placed) placedPlayers[player.Pid] = (hwnd, targetRect);
                    }
                }
                if (placed && player.State is ("rendering_unverified" or "streaming"))
                {
                    nextVerified.Add(player.Connector);
                    if (primaryConnector is not null && string.Equals(player.Connector, primaryConnector, StringComparison.OrdinalIgnoreCase))
                        primaryActive = player;
                }
            }
        }
        foreach (var stalePid in placedPlayers.Keys.Where(k => !livePids.Contains(k)).ToArray())
            placedPlayers.Remove(stalePid);
        foreach (var stale in regionPlayers.Keys.Where(id => !activePlayers.Any(player => player.Placement == id)).ToArray())
        {
            regionPlayers[stale].Surface.Dispose();
            regionPlayers.Remove(stale);
        }

        if (!verifiedPlacedConnectors.SetEquals(nextVerified))
        {
            verifiedPlacedConnectors.Clear();
            foreach (var c in nextVerified) verifiedPlacedConnectors.Add(c);
            SyncSecondaryWindows();
        }

        // Determine if the primary monitor itself should reveal a verified-placed player window.
        var primaryPid = IsPrimarySplit ? 0 : primaryActive?.Pid ??
            (activePlayers.Length == 0 && sessionState is ("rendering_unverified" or "streaming") ? playerPID : 0);
        if (primaryPid <= 0)
        {
            RestoreStandby();
            return;
        }
        if (showingPlayer && visiblePlayerPID == primaryPid) return;
        RestoreStandby();
        var window = TouchOverlay.FindPlaybackWindow(primaryPid);
        if (window == 0 || !TouchOverlay.RevealPlayback(Handle, window, fullscreen)) return;
        showingPlayer = true;
        visiblePlayerPID = primaryPid;
        if (!fullscreen) Hide();
        SyncPowerMenuOverlay();
    }

    void UpdateSplitPlayer(ActivePlayerRow player)
    {
        if (player.Placement is not { Length: 32 } id) return;
        var target = new Rectangle(player.X, player.Y, player.Width, player.Height);
        var parent = outputs.FirstOrDefault(output => output.Port == player.Parent);
        bool validTarget = fullscreen && parent is not null && player.Parent is not null && splitParents.Contains(player.Parent) &&
            target.Width > 0 && target.Height > 0 && new Rectangle(parent.X, parent.Y, parent.Width, parent.Height).Contains(target);
        if (regionPlayers.TryGetValue(id, out var prepared))
        {
            if (validTarget && prepared.Revealed && prepared.Surface.Visible &&
                TouchOverlay.IsPlaybackVisibleInRegion(prepared.Player, prepared.Surface.Handle, target))
            {
                if (player.State == "placing") ReportPlacement(id, true);
                return;
            }
            prepared.Surface.Hide();
            ReportPlacement(id, false);
            return;
        }
        if (player.State != "placing") return;
        var hwnd = TouchOverlay.FindPlaybackWindow(player.Pid);
        if (hwnd == 0) return;
        if (!validTarget)
        {
            ReportPlacement(id, false);
            return;
        }
        var surface = new RegionWindow(target);
        bool placed = TouchOverlay.AttachPlaybackRegion(hwnd, surface.Handle, target);
        if (placed) surface.Show();
        bool revealed = placed && TouchOverlay.RevealPlaybackRegion(hwnd, surface.Handle, target);
        if (!revealed) surface.Hide();
        regionPlayers[id] = (hwnd, surface, revealed);
        ReportPlacement(id, revealed);
    }

    void ReportPlacement(string id, bool placed) => agent.QueueCommand(
        JsonSerializer.Serialize(new { playback_placement = id, placed }));

    sealed class RegionWindow : Form
    {
        internal RegionWindow(Rectangle bounds)
        {
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            Bounds = bounds;
        }

        protected override bool ShowWithoutActivation => true;
    }

    void SyncSecondaryWindows()
    {
        if (!fullscreen)
        {
            CloseSecondaryWindows();
            return;
        }
        // Only remove a secondary monitor cover AFTER Moonlight's SDL window is verified placed on that monitor.
        var targets = outputs
            .Where(o => !o.Primary && !string.IsNullOrWhiteSpace(o.Port) && !verifiedPlacedConnectors.Contains(o.Port))
            .ToDictionary(o => o.Port, StringComparer.OrdinalIgnoreCase);

        foreach (var obsolete in secondaryWindows.Keys.Where(k => !targets.ContainsKey(k)).ToArray())
        {
            secondaryWindows[obsolete].Close();
            secondaryWindows[obsolete].Dispose();
            secondaryWindows.Remove(obsolete);
        }
        foreach (var (connector, row) in targets)
        {
            if (!secondaryWindows.TryGetValue(connector, out var sec))
            {
                sec = new SecondaryStandbyWindow();
                secondaryWindows[connector] = sec;
            }
            var sleeping = sleepingConnectors.Contains(connector) || splitParents.Contains(connector);
            sec.UpdateContent(row, pin.Text, addresses, chinese, currentVersion, sleeping, receiverName);
            if (!sec.Visible) sec.Show();
        }
    }

    void CloseSecondaryWindows()
    {
        foreach (var sec in secondaryWindows.Values)
        {
            sec.Close();
            sec.Dispose();
        }
        secondaryWindows.Clear();
    }

    string[] GetAddresses()
    {
        if (!lan) return ["127.0.0.1"];
        var adapters = NetworkInterface.GetAllNetworkInterfaces().Where(adapter =>
            adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel));
        return adapters.Select(adapter => (adapter.NetworkInterfaceType, Properties: adapter.GetIPProperties()))
            .OrderByDescending(adapter => adapter.Properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork))
            .ThenByDescending(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .Select(adapter => adapter.Properties)
            .SelectMany(properties => properties.UnicastAddresses)
            .Select(entry => entry.Address).Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)
            .Where(ip => !IPAddress.IsLoopback(ip) && !ip.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .Select(ip => ip.ToString()).Distinct().ToArray();
    }

    (float Scale, float Left, float Top) Canvas()
    {
        var scale = Math.Max(0.01f, Math.Min(ClientSize.Width / 1280f, ClientSize.Height / 720f));
        var canvasLeft = (ClientSize.Width - 1280 * scale) / 2;
        return (scale, canvasLeft + 120 * scale, (ClientSize.Height - 720 * scale) / 2);
    }

    void PlaceControls()
    {
        var (scale, left, top) = Canvas();
        pin.SetBounds(
            (int)Math.Round(left + 796 * scale),
            (int)Math.Round(top + 220 * scale),
            Math.Max(1, (int)Math.Round(230 * scale)),
            Math.Max(1, (int)Math.Round(84 * scale)));
        pin.SetTargetFontPixels(Math.Max(10f, 44f * scale));
        var langFontPx = Math.Clamp(15f * scale, 11f, 22f);
        if (languageFont is null || Math.Abs(languageFont.Size - langFontPx) >= 0.5f)
        {
            var old = languageFont;
            languageFont = new Font("Segoe UI", langFontPx, FontStyle.Regular, GraphicsUnit.Pixel);
            language.Font = languageFont;
            old?.Dispose();
        }
        var langWidth = Math.Max(100, (int)Math.Round(150 * scale));
        var langRight = (int)Math.Round(left + 1040 * scale);
        language.SetBounds(langRight - langWidth, (int)Math.Round(top + 54 * scale), langWidth, language.Height);

        // Place upgrade link in the bottom-right footer right above the version badge.
        updateLink.Font = languageFont;
        var updateWidth = Math.Max(180, (int)Math.Round(390 * scale));
        var updateHeight = Math.Max(22, (int)Math.Round(28 * scale));
        updateLink.SetBounds(langRight - updateWidth, (int)Math.Round(top + 646 * scale), updateWidth, updateHeight);
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        if (ClientSize.Width == 0 || ClientSize.Height == 0) return;
        var surface = args.Graphics;
        if (IsPrimarySleeping || IsPrimarySplit)
        {
            using var black = new SolidBrush(Color.Black);
            surface.FillRectangle(black, ClientRectangle);
            if (powerMenuVisible) DrawPowerMenu(surface);
            return;
        }
        using (var background = new LinearGradientBrush(ClientRectangle, Color.FromArgb(11, 27, 48), Color.FromArgb(7, 16, 30), LinearGradientMode.Vertical))
            surface.FillRectangle(background, ClientRectangle);
        var (scale, left, top) = Canvas();
        surface.TranslateTransform(left, top);
        surface.ScaleTransform(scale, scale);
        surface.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        void Box(float x, float y, float width, float height, Color color, string? border = null)
        {
            if (color != Color.Empty)
            {
                using var fill = new SolidBrush(color);
                surface.FillRectangle(fill, x, y, width, height);
            }
            if (border is not null)
            {
                using var pen = new Pen(ColorTranslator.FromHtml(border));
                surface.DrawRectangle(pen, x, y, width, height);
            }
        }
        void Panel(float x, float y, float width, float height, string color, string border) =>
            Box(x, y, width, height, ColorTranslator.FromHtml(color), border);
        void TextAt(string value, float x, float y, float width, float height, float size, Color color,
            FontStyle weight = FontStyle.Regular, StringAlignment align = StringAlignment.Near, bool mono = false, bool wrap = false)
        {
            var key = (mono ? "Consolas" : "Segoe UI", size, weight);
            if (!fonts.TryGetValue(key, out var font))
                fonts[key] = font = new Font(key.Item1, size, weight, GraphicsUnit.Pixel);
            using var ink = new SolidBrush(color);
            using var format = new StringFormat { Alignment = align, Trimming = StringTrimming.EllipsisCharacter };
            if (!wrap) format.FormatFlags = StringFormatFlags.NoWrap;
            surface.DrawString(value, font, ink, new RectangleF(x, y, width, height), format);
        }

        foreach (var (offset, border) in new[] { (0, "#1b3653"), (28, "#182f49"), (57, "#152a42") })
            Box(792 - offset, 174 - offset, 261 + 2 * offset, 192 + 2 * offset, Color.Empty, border);
        Panel(0, 54, 33, 25, "#102f41", "#76ead4");
        Panel(12, 45, 33, 25, "#142d43", "#76ead4");
        Box(23, 77, 21, 2, Accent);
        TextAt(T("屏桥", "ScreenBridge"), 62, 40, 370, 47, 34, Ink, FontStyle.Bold);
        var subBrand = string.IsNullOrWhiteSpace(receiverName)
            ? T("ScreenBridge  /  接收端", "LAN DISPLAY RECEIVER")
            : $"ScreenBridge  /  {receiverName}";
        TextAt(subBrand, 62, 84, 520, 24, 16, Muted);
        if (primaryDisplay > 0)
            TextAt(T($"显示器 {primaryDisplay}", $"DISPLAY {primaryDisplay}"), 850, 101, 190, 28, 17, Muted, align: StringAlignment.Far);

        bool connecting = !showingPlayer && sessionState is ("video_pairing" or "starting" or "rendering_unverified");
        var hasError = !string.IsNullOrWhiteSpace(playerError);
        var title = !agent.Running ? T("接收服务未运行", "Receiver is offline") : !available ? T("正在启动", "Starting up") :
            hasError ? T("播放器准备失败", "Player setup failed") :
            connecting ? T("正在连接画面", "Connecting display") :
            busy ? T("接收端使用中", "Receiver in use") : sessionState == "paused" ? T("连接已暂停", "Connection paused") :
            paired ? T("等待 Windows 连接", "Ready to connect") : T("配对接收端", "Pair this receiver");
        var badge = !available ? T("接收服务", "Receiver service") : hasError ? T("需要处理", "Action required") : busy ? T("使用中", "In use") :
            paired ? T("已配对", "Paired") : T("首次连接", "First connection");
        var hint = !agent.Running ? T("请检查本机 TCP 47995 是否被占用。", "Check whether local TCP port 47995 is already in use.") :
            hasError ? T("内置播放器校验或启动失败，请重新下载完整接收端包。", "Bundled player failed verification or startup. Download a fresh receiver package.") :
            connecting ? T("已收到主机连接请求，正在建立视频画面…", "Host connection received. Establishing video display…") :
            busy ? T("其他主机或屏幕正在使用此接收端。", "Another host or active stream is currently using this receiver.") :
            sessionState == "paused" ? T("主机已暂时断开或休眠，恢复后将自动重连。", "The host paused or slept. Display will reconnect automatically when resumed.") :
            lan && paired ? T("在 Windows 控制端选择显示器或空闲分区，点击连接。", "Select a display or a free region in ScreenBridge on Windows, then click Connect.") :
            lan ? T("在 Windows 控制端添加此接收端，输入右侧配对码。", "Add this receiver in ScreenBridge on Windows and enter the code on the right.") :
            T("本机联调模式仅允许本机连接。", "Loopback testing accepts connections from this computer only.");
        var badgeColor = hasError ? Color.FromArgb(255, 196, 107) : Accent;
        Box(0, 207, 7, 7, badgeColor);
        TextAt(badge, 18, 195, 680, 32, 19, badgeColor, FontStyle.Bold);
        TextAt(title, 0, 230, 740, 70, 50, hasError ? Color.FromArgb(255, 224, 160) : Ink, FontStyle.Bold);
        TextAt(hint, 0, 311, 740, 64, 21, Muted, wrap: true);

        Panel(782, 172, 258, 146, "#10283e", "#427487");
        Panel(790, 180, 242, 130, "#102238", "#2b526a");
        Panel(910, 318, 2, 13, "#42697f", "#42697f");
        Panel(868, 331, 86, 2, "#42697f", "#42697f");
        TextAt(T("6 位配对码", "Six-digit pairing code"), 797, 192, 228, 27, 17, Muted, align: StringAlignment.Center);

        Panel(0, 384, 510, 197, "#112239", "#25415b");
        TextAt(T("接收端 IP", "Receiver IP"), 24, 401, 460, 30, 17, Muted);
        TextAt(addresses.FirstOrDefault() ?? T("等待网络", "Waiting for network"), 24, 430, 460, 60,
            addresses.Length > 0 ? 44 : 28, Ink, FontStyle.Bold, mono: addresses.Length > 0);
        if (addresses.Length > 1)
            TextAt(string.Join("  ·  ", addresses.Skip(1).Take(2)), 24, 501, 460, 33, 17, Muted, mono: true);

        Panel(532, 384, 508, 197, "#112239", "#25415b");
        TextAt(T("实际输出", "Current output"), 556, 401, 460, 30, 17, Muted);
        if (outputs.Length == 0)
            TextAt(T("等待检测显示器", "Waiting for displays"), 556, 434, 440, 30, 18, Muted);
        var pageCount = Math.Max(1, (outputs.Length + 4) / 5);
        var page = (int)(Environment.TickCount64 / 7000 % pageCount);
        var row = 0;
        foreach (var output in outputs.Skip(page * 5).Take(5))
        {
            var label = output.Number > 0 ? T($"显示器 {output.Number} · {output.Port}", $"Display {output.Number} · {output.Port}") : output.Port;
            var mode = $"{output.Width} × {output.Height}" + (output.Refresh > 0 ? $"  ·  {output.Refresh:0.##} Hz" : "");
            TextAt(label, 556, 433 + 26 * row, 235, 25, 18, Ink);
            TextAt(mode, 792, 433 + 26 * row++, 224, 25, 18, Ink, align: StringAlignment.Far);
        }
        if (pageCount > 1)
            TextAt($"{page + 1} / {pageCount}", 950, 401, 66, 28, 14, Muted, align: StringAlignment.Far);

        void ShortcutAt(string action, Keys shortcut, float x)
        {
            TextAt(action, x, 600, 130, 32, 19, Ink);
            TextAt($"Ctrl+Alt+Shift+{shortcut & Keys.KeyCode}", x + 132, 600, 210, 32, 18, Muted, mono: true);
        }
        ShortcutAt(T("最小化", "Minimize"), MinimizeShortcut, 0);
        ShortcutAt(T("电源菜单", "Power menu"), PowerMenuShortcut, 355);
        ShortcutAt(T("退出接收端", "Exit"), ExitShortcut, 710);

        Box(0, 640, 1040, 1, ColorTranslator.FromHtml("#27425d"));
        var status = playerError is not null ? T("播放器校验或准备失败", "Player setup failed verification") : playable
            ? T("多屏接收 · 多主机共享 · 硬件解码", "Multi-display receiver · Shared hosts · Hardware decode") : T("配对模式 · 播放不可用", "Pairing mode · Playback unavailable");
        TextAt(status, 0, 658, 620, 30, 16, Muted);
        var versionY = updateLink.Visible ? 677f : 658f;
        var versionSize = updateLink.Visible ? 13.5f : 16f;
        TextAt(currentVersion, 650, versionY, 390, 26, versionSize, Muted, align: StringAlignment.Far);

        surface.ResetTransform();
        if (powerMenuVisible) DrawPowerMenu(surface);
    }

    void DrawPowerMenu(Graphics surface)
    {
        using var scrim = new SolidBrush(Color.FromArgb(185, 4, 10, 20));
        surface.FillRectangle(scrim, ClientRectangle);
        var scale = Math.Max(0.45f, Math.Min(ClientSize.Width / 1280f, ClientSize.Height / 720f));
        var boxW = 440f * scale;
        var boxH = 368f * scale;
        var x0 = (ClientSize.Width - boxW) / 2f;
        var y0 = (ClientSize.Height - boxH) / 2f;
        using var panelBg = new SolidBrush(Color.FromArgb(16, 34, 56));
        using var borderPen = new Pen(Accent, Math.Max(2f, 2f * scale));
        surface.FillRectangle(panelBg, x0, y0, boxW, boxH);
        surface.DrawRectangle(borderPen, x0, y0, boxW, boxH);

        var rem = (int)Math.Max(0, Math.Ceiling((powerMenuExpiresTick - Environment.TickCount64) / 1000.0));
        using var titleFont = new Font("Segoe UI", Math.Max(14f, 24f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
        using var subFont = new Font("Segoe UI", Math.Max(10f, 13.5f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
        using var optFont = new Font("Segoe UI", Math.Max(12f, 19f * scale), FontStyle.Regular, GraphicsUnit.Pixel);
        using var optBold = new Font("Segoe UI", Math.Max(12f, 19f * scale), FontStyle.Bold, GraphicsUnit.Pixel);
        using var inkBrush = new SolidBrush(Ink);
        using var mutedBrush = new SolidBrush(Muted);
        using var centerFmt = new StringFormat { Alignment = StringAlignment.Center };
        using var leftFmt = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };

        surface.DrawString(T("电源选项", "Power Options"), titleFont, inkBrush, new RectangleF(x0, y0 + 22f * scale, boxW, 34f * scale), centerFmt);
        surface.DrawString(T($"方向键/单击选择 · 再次点击或 Enter 确认 · {rem} 秒关闭", $"Select with Arrows/Click · Click again or Enter · {rem}s"),
            subFont, mutedBrush, new RectangleF(x0, y0 + 62f * scale, boxW, 24f * scale), centerFmt);

        var rects = GetPowerMenuOptionRects();
        for (var i = 0; i < PowerMenuOptions.Length; i++)
        {
            var sel = i == powerMenuSelected;
            using var rowBg = new SolidBrush(sel ? Color.FromArgb(27, 69, 87) : Color.FromArgb(20, 41, 66));
            using var rowBorder = new Pen(sel ? Accent : Color.FromArgb(43, 75, 105), sel ? Math.Max(2f, 2f * scale) : 1f);
            surface.FillRectangle(rowBg, rects[i]);
            surface.DrawRectangle(rowBorder, rects[i].X, rects[i].Y, rects[i].Width, rects[i].Height);
            var label = PowerMenuOptions[i] switch
            {
                "reboot" => T("重启电脑", "Reboot"),
                "poweroff" => T("关闭电脑", "Power Off"),
                "exit" => T("退出接收端", "Exit Receiver"),
                _ => T("取消", "Cancel")
            };
            var textRect = new RectangleF(rects[i].X + 16f * scale, rects[i].Y, rects[i].Width - 24f * scale, rects[i].Height);
            surface.DrawString((sel ? "▶  " : "    ") + label, sel ? optBold : optFont, inkBrush, textRect, leftFmt);
        }
    }

    void SetFullscreen(bool enabled)
    {
        var target = Screen.FromControl(this);
        WindowState = FormWindowState.Normal;
        fullscreen = enabled;
        FormBorderStyle = enabled ? FormBorderStyle.None : FormBorderStyle.Sizable;
        TopMost = enabled;
        if (enabled) Bounds = target.Bounds;
        else
        {
            var area = target.WorkingArea;
            Size = new Size(Math.Min(900, area.Width), Math.Min(540, area.Height));
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        }
        SyncSecondaryWindows();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotKey(Handle, PowerHotkeyId, ModControl | ModAlt | ModShift, (uint)Keys.P);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHotKey(Handle, PowerHotkeyId);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && m.WParam.ToInt32() == PowerHotkeyId)
        {
            if (IsPowerMenuActive) CyclePowerMenu();
            else OpenPowerMenu();
            return;
        }
        base.WndProc(ref m);
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (powerMenuVisible && !IsPowerMenuActive) ClosePowerMenu();
        if (IsPowerMenuActive)
        {
            switch (keyData)
            {
                case Keys.Down:
                case Keys.Tab:
                case PowerMenuShortcut:
                    CyclePowerMenu();
                    return true;
                case Keys.Up:
                    MovePowerMenuSelection(-1);
                    return true;
                case Keys.Enter:
                case Keys.Space:
                    ExecutePowerOption(PowerMenuOptions[powerMenuSelected]);
                    return true;
                case Keys.Escape:
                    ClosePowerMenu();
                    return true;
            }
        }
        switch (keyData)
        {
            case WindowShortcutModifiers | Keys.F: SetFullscreen(!fullscreen); return true;
            case MinimizeShortcut: WindowState = FormWindowState.Minimized; return true;
            case PowerMenuShortcut: OpenPowerMenu(); return true;
            case ExitShortcut: Close(); return true;
            default: return base.ProcessCmdKey(ref message, keyData);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs args)
    {
        if (args.CloseReason == CloseReason.UserClosing && !allowClose)
        {
            allowClose = MessageBox.Show(this, T("退出屏桥接收端？", "Exit ScreenBridge Receiver?"), Text,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.OK;
            args.Cancel = !allowClose;
        }
        base.OnFormClosing(args);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            pointerTimer.Dispose();
            CloseSecondaryWindows();
            floatingPowerOsd?.Dispose();
            touchOverlay.Suspend();
            touchOverlay.Dispose();
            foreach (var region in regionPlayers.Values) region.Surface.Dispose();
            regionPlayers.Clear();
            languageFont?.Dispose();
            foreach (var font in fonts.Values) font.Dispose();
        }
        base.Dispose(disposing);
    }

    sealed class SecondaryStandbyWindow : Form
    {
        DisplayRow? row;
        string pinText = "—";
        string[] ipList = [];
        bool zh;
        string ver = BuildVersion;
        string displayName = "";
        bool sleeping;

        internal SecondaryStandbyWindow()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = Background;
        }

        internal void UpdateContent(DisplayRow display, string pin, string[] ips, bool chinese, string version, bool isSleeping, string receiverDisplayName = "")
        {
            var nextBounds = new Rectangle(display.X, display.Y, Math.Max(320, display.Width), Math.Max(240, display.Height));
            if (Bounds != nextBounds) Bounds = nextBounds;
            row = display;
            pinText = pin;
            ipList = ips;
            zh = chinese;
            ver = version;
            displayName = receiverDisplayName;
            sleeping = isSleeping;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            if (sleeping)
            {
                using var black = new SolidBrush(Color.Black);
                g.FillRectangle(black, ClientRectangle);
                return;
            }
            using (var bg = new LinearGradientBrush(ClientRectangle, Color.FromArgb(11, 27, 48), Color.FromArgb(7, 16, 30), LinearGradientMode.Vertical))
                g.FillRectangle(bg, ClientRectangle);
            var scale = Math.Max(0.35f, Math.Min(ClientSize.Width / 1280f, ClientSize.Height / 720f));
            g.TranslateTransform((ClientSize.Width - 1040 * scale) / 2f, (ClientSize.Height - 720 * scale) / 2f);
            g.ScaleTransform(scale, scale);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

            using var titleFont = new Font("Segoe UI", 42f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var subFont = new Font("Segoe UI", 20f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var pinFont = new Font("Consolas", 42f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var smallFont = new Font("Segoe UI", 16f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var ink = new SolidBrush(Ink);
            using var muted = new SolidBrush(Muted);
            using var accent = new SolidBrush(Accent);
            using var far = new StringFormat { Alignment = StringAlignment.Far };

            var num = row?.Number ?? 2;
            var heading = string.IsNullOrWhiteSpace(displayName)
                ? (zh ? "屏桥 · 扩展显示器" : "ScreenBridge · Display")
                : $"{displayName} · {(zh ? "扩展显示器" : "Display")}";
            g.DrawString(heading, titleFont, ink, 0, 210);
            g.DrawString(zh ? $"显示器 {num} · {row?.Port}" : $"DISPLAY {num} · {row?.Port}", subFont, muted, new RectangleF(600, 56, 440, 32), far);
            g.DrawString(zh ? "等待 Windows 主机连接此屏幕" : "Ready for a Windows host to connect", subFont, muted, 0, 286);
            g.DrawString(zh ? $"配对码：{pinText}" : $"Pairing code: {pinText}", pinFont, accent, 0, 360);
            var mode = row is not null ? $"{row.Width} × {row.Height}" + (row.Refresh > 0 ? $" · {row.Refresh:0.##} Hz" : "") : "";
            var ip = ipList.FirstOrDefault() ?? "";
            g.DrawString($"{ip}   {mode}", smallFont, muted, 0, 658);
            g.DrawString(ver, smallFont, muted, new RectangleF(640, 658, 400, 28), far);
        }
    }

    sealed class PowerMenuOverlayForm : Form
    {
        readonly Action<int> onClickRow;
        readonly Action<int> onMoveSelection;
        readonly Action onConfirm;
        readonly Action onClose;
        bool zh = true;
        int selected;
        int remaining = 5;

        internal PowerMenuOverlayForm(Action<int> onClickRow, Action<int> onMoveSelection, Action onConfirm, Action onClose)
        {
            this.onClickRow = onClickRow;
            this.onMoveSelection = onMoveSelection;
            this.onConfirm = onConfirm;
            this.onClose = onClose;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            Size = new Size(440, 368);
            BackColor = Color.FromArgb(16, 34, 56);
            MouseDown += (_, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                for (var i = 0; i < PowerMenuOptions.Length; i++)
                {
                    var r = new Rectangle(32, 106 + i * 60, Width - 64, 50);
                    if (r.Contains(e.Location)) { this.onClickRow(i); return; }
                }
                this.onClose();
            };
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Down:
                case Keys.Tab:
                    onMoveSelection(1);
                    return true;
                case Keys.Up:
                    onMoveSelection(-1);
                    return true;
                case Keys.Enter:
                case Keys.Space:
                    onConfirm();
                    return true;
                case Keys.Escape:
                    onClose();
                    return true;
                default:
                    return base.ProcessCmdKey(ref msg, keyData);
            }
        }

        internal void UpdateState(bool chinese, int sel, int remSec)
        {
            zh = chinese;
            selected = sel;
            remaining = remSec;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            using var border = new Pen(Accent, 2f);
            g.DrawRectangle(border, 1, 1, Width - 2, Height - 2);
            using var tf = new Font("Segoe UI", 24f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new Font("Segoe UI", 13.5f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var of = new Font("Segoe UI", 19f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var ob = new Font("Segoe UI", 19f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var ink = new SolidBrush(Ink);
            using var muted = new SolidBrush(Muted);
            using var center = new StringFormat { Alignment = StringAlignment.Center };
            using var left = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
            g.DrawString(zh ? "电源选项" : "Power Options", tf, ink, new RectangleF(0, 22, Width, 34), center);
            g.DrawString(zh ? $"方向键/单击选择 · 再次点击或 Enter 确认 · {remaining} 秒关闭" : $"Select with Arrows/Click · Click again or Enter · {remaining}s", sf, muted, new RectangleF(0, 62, Width, 24), center);
            for (var i = 0; i < PowerMenuOptions.Length; i++)
            {
                var r = new Rectangle(32, 106 + i * 60, Width - 64, 50);
                var isSel = i == selected;
                using var bg = new SolidBrush(isSel ? Color.FromArgb(27, 69, 87) : Color.FromArgb(20, 41, 66));
                using var pen = new Pen(isSel ? Accent : Color.FromArgb(43, 75, 105), isSel ? 2f : 1f);
                g.FillRectangle(bg, r);
                g.DrawRectangle(pen, r);
                var label = PowerMenuOptions[i] switch
                {
                    "reboot" => zh ? "重启电脑" : "Reboot",
                    "poweroff" => zh ? "关闭电脑" : "Power Off",
                    "exit" => zh ? "退出接收端" : "Exit Receiver",
                    _ => zh ? "取消" : "Cancel"
                };
                g.DrawString((isSel ? "▶  " : "    ") + label, isSel ? ob : of, ink, new Rectangle(r.X + 16, r.Y, r.Width - 24, r.Height), left);
            }
        }
    }

    sealed class PairingCodeView : Label
    {
        float targetFontPixels = 44f;

        internal void SetTargetFontPixels(float value)
        {
            if (Math.Abs(targetFontPixels - value) < 0.25f) return;
            targetFontPixels = value;
            Invalidate();
        }

        internal PairingCodeView()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            DoubleBuffered = true;
            AutoSize = false;
            BackColor = Color.FromArgb(16, 34, 56);
            ForeColor = Accent;
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var bg = new SolidBrush(BackColor))
                g.FillRectangle(bg, ClientRectangle);

            var value = Text;
            if (string.IsNullOrEmpty(value) || ClientSize.Width <= 4 || ClientSize.Height <= 4)
                return;

            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var maxW = ClientSize.Width * 0.90f;
            var maxH = ClientSize.Height * 0.84f;
            var px = Math.Max(10f, targetFontPixels);

            using var format = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            format.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.NoClip;

            var font = new Font("Consolas", px, FontStyle.Bold, GraphicsUnit.Pixel);
            try
            {
                var measured = g.MeasureString(value, font, PointF.Empty, format);
                if (measured.Width > 0 && measured.Height > 0)
                {
                    var fitScale = Math.Min(1f, Math.Min(maxW / measured.Width, maxH / measured.Height));
                    if (fitScale < 0.999f)
                    {
                        var fittedPx = Math.Max(10f, px * fitScale);
                        font.Dispose();
                        font = new Font("Consolas", fittedPx, FontStyle.Bold, GraphicsUnit.Pixel);
                    }
                }
                using var brush = new SolidBrush(ForeColor);
                g.DrawString(value, font, brush, new RectangleF(0, 0, ClientSize.Width, ClientSize.Height), format);
            }
            finally
            {
                font.Dispose();
            }
        }
    }
}
