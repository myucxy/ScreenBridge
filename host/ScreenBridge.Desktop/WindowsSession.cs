using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenBridge.Desktop;

sealed class WindowsSession : IAsyncDisposable
{
    readonly Process child;
    static readonly JsonSerializerOptions Wire = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    readonly SemaphoreSlim commands = new(1, 1);
    readonly SemaphoreSlim writer = new(1, 1);
    volatile bool cancellable;
    volatile string? previousPoll;
    internal void ForgetPoll()=>previousPoll=null;
    int disposed;
    internal DesktopReply InitialReply { get; }

    WindowsSession(Process child, DesktopReply initial) => (this.child, InitialReply) = (child, initial);

    internal static async Task<WindowsSession> OpenAsync(bool chinese, bool testProfile, bool signIn, CancellationToken cancellation)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "WindowsHost", "ScreenBridge.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(executable)) throw new FileNotFoundException("WindowsHost/ScreenBridge.exe");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add("--desktop-session");
        start.ArgumentList.Add(chinese ? "--zh" : "--en");
        if (testProfile) start.ArgumentList.Add("--test-profile");
        if (signIn) start.ArgumentList.Add("--sign-in");
        if (Environment.ProcessPath is { } frontend) start.Environment["SCREENBRIDGE_DESKTOP_EXECUTABLE"] = frontend;
        var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Windows controller session.");
        try
        {
            var hello = await ReadAsync(child, cancellation);
            return new WindowsSession(child, hello);
        }
        catch { await StopAsync(child); throw; }
    }

    internal async Task<DesktopReply> SendAsync(DesktopCommand request)
    {
        await commands.WaitAsync().ConfigureAwait(false);
        return (await ExchangeAsync(request, poll:false).ConfigureAwait(false))!;
    }

    internal Task<DesktopReply?> TryReadSnapshotAsync()
    {
        if (!commands.Wait(0)) return Task.FromResult<DesktopReply?>(null);
        return ReadSnapshotAsync();
    }

    Task<DesktopReply?> ReadSnapshotAsync() => ExchangeAsync(new DesktopCommand("list"),poll:true);

    async Task<DesktopReply?> ExchangeAsync(DesktopCommand request,bool poll)
    {
        try
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if(!poll)previousPoll=null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(DesktopCommandTimeout.Seconds(request.Action) + 15));
            try
            {
                await writer.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, Wire).AsMemory(), timeout.Token).ConfigureAwait(false);
                    await child.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
                    cancellable = request.Action is "connect" or "connect-plan" or "connect-default" or "connect-device" or "retry-output" or "region-connect" or "pair" or "open-paired";
                }
                finally { writer.Release(); }
                if(!poll)return await ReadAsync(child, timeout.Token).ConfigureAwait(false);
                // Skip deserialization and Avalonia layout when only the timer tick changed.
                var line=await ReadLineAsync(child,timeout.Token).ConfigureAwait(false);
                if(line==previousPoll)return null;
                var snapshot=ParseReply(line);
                previousPoll=line;
                return snapshot;
            }
            catch (OperationCanceledException error) { throw new IOException("The Windows controller session timed out.", error); }
        }
        finally { cancellable = false; commands.Release(); }
    }

    internal async Task CancelPendingAsync()
    {
        await writer.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!cancellable || disposed != 0) return;
            await child.StandardInput.WriteLineAsync("cancel").ConfigureAwait(false);
            await child.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    static async Task<string> ReadLineAsync(Process process,CancellationToken cancellation) =>
        await process.StandardOutput.ReadLineAsync(cancellation).AsTask().ConfigureAwait(ConfigureAwaitOptions.ForceYielding)
            ?? throw new IOException("The Windows controller session closed.");
    static async Task<DesktopReply> ReadAsync(Process process,CancellationToken cancellation) => ParseReply(await ReadLineAsync(process,cancellation).ConfigureAwait(false));

    static DesktopReply ParseReply(string line)
    {
        var reply = JsonSerializer.Deserialize<DesktopReply>(line) ?? throw new JsonException();
        if (reply.Error is { } error) throw new InvalidOperationException(error);
        return reply;
    }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref disposed, 1) == 0 ? new(StopAsync(child)) : ValueTask.CompletedTask;

    static async Task StopAsync(Process child)
    {
        using (child)
        {
            try { child.StandardInput.Close(); }
            catch (IOException) { }
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await child.WaitForExitAsync(grace.Token); }
            catch (OperationCanceledException)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
            }
        }
    }
}
