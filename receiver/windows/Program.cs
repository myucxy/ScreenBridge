using System.Globalization;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ScreenBridge.Receiver;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var instance = new Mutex(true, @"Local\ScreenBridge-Receiver-Preview", out var first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("SCREENBRIDGE_RECEIVER_PREVIEW_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenBridge Receiver Preview"));
        var lan = args.Contains("--lan");
        var windowed = args.Contains("--windowed");
        Directory.CreateDirectory(root);
        try
        {
            string? player = null, playerError = null;
            if (args.Contains("--playback"))
            {
                const string prefix = "--player-zip=";
                var archive = args.FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.Ordinal));
                try { player = PortableMoonlight.Prepare(root, archive?[prefix.Length..]); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                { playerError = error.Message; }
            }
            using var agent = new ReceiverAgent(root, lan, player, windowed);
            using var window = new StandbyWindow(agent, lan, windowed, playerError);
            Application.Run(window);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(error.Message, "ScreenBridge Receiver", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

sealed class ReceiverAgent : IDisposable
{
    readonly Process process;
    internal string StatusPath { get; }
    internal bool Running => !process.HasExited;

    internal ReceiverAgent(string root, bool lan, string? player, bool windowed)
    {
        var state = Path.Combine(root, "state");
        Directory.CreateDirectory(state);
        StatusPath = Path.Combine(state, "local.json");
        File.Delete(StatusPath);
        using var payload = typeof(ReceiverAgent).Assembly.GetManifestResourceStream("ScreenBridge.Receiver.Agent")
            ?? throw new InvalidOperationException("The receiver package is missing its Go control agent.");
        var hash = Convert.ToHexString(SHA256.HashData(payload));
        var exe = Path.Combine(root, $"agent-{hash}.exe");
        if (!Matches(exe, hash))
        {
            payload.Position = 0;
            var staged = exe + ".pending";
            try
            {
                using (var file = File.Create(staged)) payload.CopyTo(file);
                File.Move(staged, exe, overwrite: true);
            }
            finally { File.Delete(staged); }
            if (!Matches(exe, hash)) throw new IOException("The embedded control agent did not pass verification.");
        }

        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
        start.Environment["SCREENBRIDGE_RECEIVER_PREVIEW"] = "1";
        start.Environment["SCREENBRIDGE_RECEIVER_STATE"] = state;
        start.Environment["WYSE_CONTROL_LISTEN"] = lan ? "0.0.0.0:47995" : "127.0.0.1:47995";
        start.Environment["SCREENBRIDGE_RECEIVER_PLAYER"] = player ?? "";
        start.Environment["SCREENBRIDGE_RECEIVER_WINDOW_MODE"] = windowed ? "windowed" : "fullscreen";
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the receiver control agent.");
    }

    static bool Matches(string path, string hash)
    {
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)) == hash;
    }

    public void Dispose()
    {
        process.StandardInput.Close();
        if (!process.WaitForExit(4500))
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            process.WaitForExit(1000);
        }
        process.Dispose();
    }
}

sealed class StandbyWindow : Form
{
    static readonly Color Background = Color.FromArgb(10, 20, 37);
    static readonly Color Muted = Color.FromArgb(164, 185, 211);
    static readonly Color Accent = Color.FromArgb(118, 234, 212);
    readonly ReceiverAgent agent;
    readonly bool lan;
    readonly bool chinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
    readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };
    readonly Font heading = new("Segoe UI", 27, FontStyle.Bold);
    readonly Font codeFont = new("Consolas", 33, FontStyle.Bold);
    readonly Font body = new("Segoe UI", 13);
    readonly Label state = new() { AutoSize = true };
    readonly Label address = new() { AutoSize = true };
    readonly Label pin = new() { AutoSize = true };
    readonly Label outputs = new() { AutoSize = true };
    readonly Label playback = new() { AutoSize = true };
    readonly string? playerError;
    bool fullscreen;
    bool allowClose;
    bool showingPlayer;

    internal StandbyWindow(ReceiverAgent agent, bool lan, bool windowed, string? playerError)
    {
        this.agent = agent;
        this.lan = lan;
        this.playerError = playerError;
        Text = T("屏桥接收端 · 开发预览", "ScreenBridge Receiver · Developer Preview");
        BackColor = Background;
        ForeColor = Color.White;
        AutoScaleMode = AutoScaleMode.Dpi;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(860, 500);
        MinimumSize = new Size(480, 360);

        var content = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(32)
        };
        content.Controls.AddRange([
            new Label { Text = Text, AutoSize = true, Font = heading, Margin = new Padding(0, 8, 0, 18) },
            state, address, pin, outputs,
            playback,
            new Label { Text = T("Ctrl+Alt+Shift+F 全屏/窗口 · M 最小化 · Q 退出", "Ctrl+Alt+Shift+F fullscreen/window · M minimize · Q exit"), AutoSize = true, Font = body, ForeColor = Muted }
        ]);
        foreach (var label in new[] { state, address, outputs, playback })
        {
            label.Font = body;
            label.Margin = new Padding(0, 5, 0, 5);
        }
        pin.Font = codeFont;
        pin.ForeColor = Accent;
        playback.ForeColor = Muted;
        Controls.Add(content);
        if (!windowed) SetFullscreen(true);
        timer.Tick += (_, _) => ReadStatus();
        Shown += (_, _) => { ReadStatus(); timer.Start(); };
    }

    string T(string zh, string en) => chinese ? zh : en;

    void ReadStatus()
    {
        state.Text = agent.Running ? T("等待接收服务…", "Starting receiver…") : T("接收服务未运行，请检查端口 47995。", "Receiver is offline. Check port 47995.");
        if (!agent.Running)
        {
            pin.Text = address.Text = outputs.Text = "";
            RestoreStandby();
            return;
        }
        try
        {
            using var input = new FileStream(agent.StatusPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(input);
            var details = json.RootElement;
            var busy = details.TryGetProperty("usage", out var usage) && usage.GetString() == "busy";
            var playing = details.TryGetProperty("state", out var session) &&
                session.GetString() is "video_pairing" or "starting" or "rendering_unverified" or "streaming";
            if (playing != showingPlayer)
            {
                if (playing)
                {
                    showingPlayer = true;
                    TopMost = false;
                    Hide();
                }
                else RestoreStandby();
            }
            var playable = details.TryGetProperty("playback_supported", out var support) && support.GetBoolean();
            playback.Text = playerError is not null ? T("播放器校验或准备失败。", "The player failed verification or setup.") : playable
                ? T("单屏播放联调 · H.264 硬解", "Single-display playback preview · H.264 hardware decoding")
                : T("配对与会话验证 · 暂无视频播放", "Pairing and session preview · Playback unavailable");
            state.Text = busy ? T("接收端使用中", "Receiver in use") : T("等待 Windows 配对或验证会话", "Ready for Windows pairing or session checks");
            address.Text = (lan ? T("局域网联调 IPv4", "LAN testing IPv4") : T("本机联调 IPv4", "Loopback IPv4")) + "   " + GetAddress();
            pin.Text = details.TryGetProperty("pin", out var value) && value.GetString() is { Length: 6 } code ? code : "—";
            if (!details.TryGetProperty("displays", out var displays) || displays.ValueKind != JsonValueKind.Array)
            {
                outputs.Text = T("未检测到活动显示器", "No active display detected");
                return;
            }
            outputs.Text = string.Join(Environment.NewLine, displays.EnumerateArray().Select(display =>
            {
                var mode = display.GetProperty("current");
                var rate = mode.GetProperty("rate").GetDouble();
                return $"{display.GetProperty("connector").GetString()}  ·  {mode.GetProperty("width").GetInt32()} × {mode.GetProperty("height").GetInt32()}" +
                    (rate > 0 ? $" @ {rate:0.##} Hz" : "");
            }));
        }
        catch (IOException) { }
        catch (JsonException) { }
        catch (NetworkInformationException) { address.Text = T("等待网络", "Waiting for network"); }
    }

    void RestoreStandby()
    {
        if (!showingPlayer) return;
        showingPlayer = false;
        TopMost = fullscreen;
        Show();
    }

    string GetAddress()
    {
        if (!lan) return "127.0.0.1";
        var adapters = NetworkInterface.GetAllNetworkInterfaces().Where(adapter =>
            adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback);
        var addresses = adapters.SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).Where(ip => ip.AddressFamily == AddressFamily.InterNetwork)
            .Select(ip => ip.ToString()).Distinct().ToArray();
        return addresses.Length == 0 ? T("等待网络", "Waiting for network") : string.Join("  ·  ", addresses);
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
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        const Keys modifiers = Keys.Control | Keys.Alt | Keys.Shift;
        switch (keyData)
        {
            case modifiers | Keys.F: SetFullscreen(!fullscreen); return true;
            case modifiers | Keys.M: WindowState = FormWindowState.Minimized; return true;
            case modifiers | Keys.Q: Close(); return true;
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
            heading.Dispose();
            codeFont.Dispose();
            body.Dispose();
        }
        base.Dispose(disposing);
    }
}
