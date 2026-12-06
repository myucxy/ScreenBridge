using System.Security.Cryptography;
using System.Diagnostics;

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
        var lan = !args.Contains("--loopback");
        var windowed = args.Contains("--windowed");
        Directory.CreateDirectory(root);
        try
        {
            string? player = null, playerError = null;
            if (!args.Contains("--pair-only") && (PortableMoonlight.IsBundled || args.Contains("--playback")))
            {
                const string prefix = "--player-zip=";
                var archive = args.FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.Ordinal));
                try { player = PortableMoonlight.Prepare(root, archive?[prefix.Length..]); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                    ArgumentException or InvalidOperationException or CryptographicException)
                { playerError = error.Message; }
            }
            using var agent = new ReceiverAgent(root, lan, player, windowed);
            using var window = new StandbyWindow(agent, root, lan, windowed, playerError);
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
