using System.Globalization;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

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
    readonly ReceiverAgent agent;
    readonly bool lan;
    readonly string languagePath;
    bool chinese;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };
    readonly Label pin = new() { Name = "PairingCode", BackColor = Color.FromArgb(16, 34, 56), ForeColor = Accent, TextAlign = ContentAlignment.MiddleCenter };
    readonly ComboBox language = new() { Name = "Language", DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Color.FromArgb(24, 43, 68), ForeColor = Ink };
    readonly string? playerError;
    readonly Dictionary<(string Family, float Size, FontStyle Weight), Font> fonts = [];
    Font? codeFont;
    string[] addresses = [];
    DisplayRow[] outputs = [];
    string lastStatus = "";
    long lastPaintPage = -1;
    long nextNetworkCheck;
    int primaryDisplay;
    string? sessionState;
    bool available, busy, paired, playable;
    bool fullscreen;
    bool allowClose;
    bool showingPlayer;
    sealed record DisplayRow(int Number, string Port, int Width, int Height, double Refresh);

    internal StandbyWindow(ReceiverAgent agent, string root, bool lan, bool windowed, string? playerError)
    {
        this.agent = agent;
        this.lan = lan;
        this.playerError = playerError;
        languagePath = Path.Combine(root, "language");
        chinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        try
        {
            var setting = File.ReadAllText(languagePath).Trim();
            if (setting is "zh" or "en") chinese = setting == "zh";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        Text = T("屏桥接收端 · 开发预览", "ScreenBridge Receiver · Developer Preview");
        BackColor = Background;
        ForeColor = Ink;
        DoubleBuffered = true;
        ResizeRedraw = true;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(860, 500);
        MinimumSize = new Size(480, 360);

        pin.Text = "—";
        language.Items.AddRange(["简体中文", "English"]);
        language.SelectedIndex = chinese ? 0 : 1;
        language.AccessibleName = T("界面语言", "Language");
        language.SelectedIndexChanged += (_, _) =>
        {
            chinese = language.SelectedIndex == 0;
            Text = T("屏桥接收端 · 开发预览", "ScreenBridge Receiver · Developer Preview");
            language.AccessibleName = T("界面语言", "Language");
            try { File.WriteAllText(languagePath, chinese ? "zh" : "en"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            Invalidate();
        };
        Controls.AddRange([pin, language]);
        if (!windowed) SetFullscreen(true);
        timer.Tick += (_, _) => ReadStatus();
        Shown += (_, _) => { ReadStatus(); timer.Start(); };
        Resize += (_, _) => PlaceControls();
        PlaceControls();
    }

    string T(string zh, string en) => chinese ? zh : en;

    void ReadStatus()
    {
        if (!agent.Running)
        {
            if (!available && pin.Text == "—" && lastStatus.Length != 0) return;
            lastStatus = "offline";
            available = false;
            pin.Text = "—";
            RestoreStandby();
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
            available = true;
            busy = details.TryGetProperty("usage", out var usage) && usage.GetString() == "busy";
            paired = details.TryGetProperty("paired", out var pairing) && pairing.GetBoolean();
            sessionState = details.TryGetProperty("state", out var session) ? session.GetString() : null;
            var playing = sessionState is "video_pairing" or "starting" or "rendering_unverified" or "streaming";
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
            playable = details.TryGetProperty("playback_supported", out var support) && support.GetBoolean();
            pin.Text = details.TryGetProperty("pin", out var value) && value.GetString() is { Length: 6 } code ? code : "—";
            outputs = details.TryGetProperty("displays", out var displays) && displays.ValueKind == JsonValueKind.Array
                ? displays.EnumerateArray().Select(display =>
            {
                var mode = display.GetProperty("current");
                return new DisplayRow(display.TryGetProperty("number", out var number) ? number.GetInt32() : 0,
                    display.GetProperty("connector").GetString() ?? "", mode.GetProperty("width").GetInt32(),
                    mode.GetProperty("height").GetInt32(), mode.GetProperty("rate").GetDouble());
            }).OrderBy(display => display.Number).ToArray() : [];
            primaryDisplay = details.TryGetProperty("display", out var primary) && primary.TryGetProperty("number", out var primaryNumber)
                ? primaryNumber.GetInt32() : 0;
            lastStatus = content;
            Invalidate();
        }
        catch (IOException) { }
        catch (JsonException) { }
    }

    void RestoreStandby()
    {
        if (!showingPlayer) return;
        showingPlayer = false;
        TopMost = fullscreen;
        Show();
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
        // The Wyse canvas has a centered 1040-unit content column with 120-unit margins.
        return (scale, canvasLeft + 120 * scale, (ClientSize.Height - 720 * scale) / 2);
    }

    void PlaceControls()
    {
        var (scale, left, top) = Canvas();
        pin.SetBounds((int)(left + 795 * scale), (int)(top + 215 * scale), Math.Max(1, (int)(232 * scale)), Math.Max(1, (int)(61 * scale)));
        var size = Math.Max(9, (int)(46 * scale));
        if (codeFont?.Size != size)
        {
            var old = codeFont;
            codeFont = new Font("Consolas", size, FontStyle.Bold, GraphicsUnit.Pixel);
            pin.Font = codeFont;
            old?.Dispose();
        }
        language.SetBounds((int)(left + 890 * scale), (int)(top + 57 * scale), (int)(150 * scale), language.Height);
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        if (ClientSize.Width == 0 || ClientSize.Height == 0) return;
        var surface = args.Graphics;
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
        TextAt(T("ScreenBridge  /  接收端", "LAN DISPLAY RECEIVER"), 62, 84, 370, 24, 16, Muted);
        if (primaryDisplay > 0)
            TextAt(T($"显示器 {primaryDisplay}", $"DISPLAY {primaryDisplay}"), 850, 101, 190, 28, 17, Muted, align: StringAlignment.Far);

        var title = !agent.Running ? T("接收服务未运行", "Receiver is offline") : !available ? T("正在启动", "Starting up") :
            busy ? T("接收端使用中", "Receiver in use") : sessionState == "paused" ? T("连接已暂停", "Connection paused") :
            paired ? T("等待 Windows 连接", "Ready to connect") : T("配对接收端", "Pair this receiver");
        var badge = !available ? T("接收服务", "Receiver service") : busy ? T("使用中", "In use") :
            paired ? T("已配对", "Paired") : T("首次连接", "First connection");
        var hint = !agent.Running ? T("请检查本机 TCP 47995 是否被占用。", "Check whether local TCP port 47995 is already in use.") :
            lan ? T("在 Windows 添加此接收端，输入右侧配对码。", "Add this receiver in ScreenBridge on Windows using the code on the right.") :
            T("本机联调模式仅允许本机连接。", "Loopback testing accepts connections from this computer only.");
        Box(0, 207, 7, 7, Accent);
        TextAt(badge, 18, 195, 680, 32, 19, Accent, FontStyle.Bold);
        TextAt(title, 0, 230, 740, 70, 50, Ink, FontStyle.Bold);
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
            TextAt(action, x, 600, 168, 36, 24, Ink);
            TextAt($"Ctrl + Alt + Shift + {shortcut & Keys.KeyCode}", x + 180, 600, 320, 36, 24, Muted, mono: true);
        }
        ShortcutAt(T("最小化", "Minimize"), MinimizeShortcut, 0);
        ShortcutAt(T("退出接收端", "Exit receiver"), ExitShortcut, 532);

        Box(0, 642, 1040, 1, ColorTranslator.FromHtml("#27425d"));
        var status = playerError is not null ? T("播放器校验或准备失败", "Player setup failed verification") : playable
            ? T("单屏播放预览 · H.264 硬解", "Single-display preview · H.264 hardware decoding") : T("配对预览 · 播放不可用", "Pairing preview · Playback unavailable");
        TextAt(status, 0, 659, 800, 30, 17, Muted);
        TextAt("Windows x64", 815, 659, 225, 30, 17, Muted, align: StringAlignment.Far);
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
        switch (keyData)
        {
            case WindowShortcutModifiers | Keys.F: SetFullscreen(!fullscreen); return true;
            case MinimizeShortcut: WindowState = FormWindowState.Minimized; return true;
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
            codeFont?.Dispose();
            foreach (var font in fonts.Values) font.Dispose();
        }
        base.Dispose(disposing);
    }
}
