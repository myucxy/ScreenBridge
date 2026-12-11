using System.Security.Cryptography;
using System.Diagnostics;
using System.Threading.Channels;

namespace ScreenBridge.Receiver;

static class Program
{
    static readonly object CrashLogGate = new();
    static int _fatalReported;

    [STAThread]
    static void Main(string[] args)
    {
        using var instance = new Mutex(false, @"Local\ScreenBridge-Receiver-Preview");
        var acquired = false;
        var relaunching = args.Contains("--relaunch");
        try
        {
            acquired = instance.WaitOne(relaunching ? 12000 : 0, false);
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }
        if (!acquired) return;
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        ApplicationConfiguration.Initialize();
        var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenBridge Receiver Preview");
        var root = defaultRoot;
        Application.ThreadException += (_, e) => ReportFatalError(root, e.Exception, exitApplication: true);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) WriteCrashLog(root, ex);
        };
        try
        {
            var envRoot = Environment.GetEnvironmentVariable("SCREENBRIDGE_RECEIVER_PREVIEW_HOME");
            root = Path.GetFullPath(string.IsNullOrWhiteSpace(envRoot) ? defaultRoot : envRoot);
            var lan = !args.Contains("--loopback");
            var windowed = args.Contains("--windowed");
            Directory.CreateDirectory(root);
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
            var forwardArgs = args.Where(a => !string.Equals(a, "--relaunch", StringComparison.OrdinalIgnoreCase)).ToArray();
            using var window = new StandbyWindow(agent, root, lan, windowed, playerError, forwardArgs);
            Application.Run(window);
        }
        catch (Exception error)
        {
            ReportFatalError(root, error, exitApplication: false);
        }
    }

    static void WriteCrashLog(string root, Exception error)
    {
        lock (CrashLogGate)
        {
            try
            {
                Directory.CreateDirectory(root);
                var logPath = Path.Combine(root, "crash.log");
                File.AppendAllText(logPath, $"[{DateTimeOffset.Now:O}] {error}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { }
        }
    }

    static void ReportFatalError(string root, Exception error, bool exitApplication)
    {
        WriteCrashLog(root, error);
        if (Interlocked.Exchange(ref _fatalReported, 1) != 0)
        {
            if (exitApplication) Application.Exit();
            return;
        }
        try
        {
            var logPath = Path.Combine(root, "crash.log");
            MessageBox.Show(
                $"{error.Message}{Environment.NewLine}{Environment.NewLine}Log: {logPath}",
                "ScreenBridge Receiver",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        catch { }
        if (exitApplication) Application.Exit();
    }
}

sealed class ReceiverAgent : IDisposable
{
    readonly Process process;
    readonly Channel<string> touch = Channel.CreateBounded<string>(new BoundedChannelOptions(32) { SingleReader = true, SingleWriter = true });
    readonly CancellationTokenSource stopping = new();
    readonly Task touchWriter;
    internal string StatusPath { get; }
    internal string DownloadDirectory { get; } = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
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
        start.Environment["SCREENBRIDGE_RECEIVER_REGION_PROTOCOL"] = "1";
        start.Environment["SCREENBRIDGE_RECEIVER_DOWNLOAD_DIR"] = DownloadDirectory;
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the receiver control agent.");
        touchWriter = WriteTouch();
    }

    internal bool QueueCommand(string frame) => !process.HasExited && touch.Writer.TryWrite(frame);

    async Task WriteTouch()
    {
        try
        {
            await foreach (string frame in touch.Reader.ReadAllAsync(stopping.Token).ConfigureAwait(false))
            {
                await process.StandardInput.WriteLineAsync(frame.AsMemory(), stopping.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(stopping.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException) { }
        finally { touch.Writer.TryComplete(); }
    }

    static bool Matches(string path, string hash)
    {
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)) == hash;
    }

    public void Dispose()
    {
        stopping.Cancel();
        try { process.StandardInput.Close(); }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
        if (!process.WaitForExit(4500))
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
            process.WaitForExit(1000);
        }
        touchWriter.GetAwaiter().GetResult();
        stopping.Dispose();
        process.Dispose();
    }
}
