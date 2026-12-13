using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenBridge.Desktop;

sealed class DesktopCommandException(string message) : InvalidOperationException(message);

sealed class WindowsSession : IAsyncDisposable
{
    readonly Process child;
    static readonly JsonSerializerOptions Wire = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    readonly SemaphoreSlim commands = new(1, 1);
    readonly SemaphoreSlim writer = new(1, 1);
    long nextRequestId;
    long activeCancellableId;
    int queuedCancelRequested;
    volatile bool faulted;
    volatile string? previousPoll;
    internal void ForgetPoll() => previousPoll = null;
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
        start.Environment["SCREENBRIDGE_DESKTOP_PID"] = Environment.ProcessId.ToString();
        var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Windows controller session.");
        try
        {
            var hello = await ReadAsync(child, expectedId: null, cancellation);
            return new WindowsSession(child, hello);
        }
        catch { await StopAsync(child, null); throw; }
    }

    static bool IsCancellableAction(string action) =>
        action is "connect" or "connect-plan" or "connect-default" or "connect-device" or "retry-output" or "region-connect" or "config-revert" or "pair" or "open-paired" or "settings-pair-video" or "settings-prepare" or "settings-network";

    internal async Task<DesktopReply> SendAsync(DesktopCommand request, CancellationToken cancellation = default)
    {
        var canCancel = IsCancellableAction(request.Action);
        if (canCancel) Interlocked.Exchange(ref queuedCancelRequested, 0);
        await commands.WaitAsync(cancellation).ConfigureAwait(false);
        return (await ExchangeAsync(request, poll: false, canCancel, cancellation).ConfigureAwait(false))!;
    }

    internal Task<DesktopReply?> TryReadSnapshotAsync()
    {
        if (faulted || disposed != 0 || !commands.Wait(0)) return Task.FromResult<DesktopReply?>(null);
        return ExchangeAsync(new DesktopCommand("list"), poll: true, canCancel: false, CancellationToken.None);
    }

    async Task<DesktopReply?> ExchangeAsync(DesktopCommand request, bool poll, bool canCancel, CancellationToken cancellation)
    {
        CancellationTokenRegistration cancelRegistration = default;
        long id = 0;
        try
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (faulted) throw new IOException("The Windows controller session is no longer synchronized.");
            if (canCancel && (cancellation.IsCancellationRequested || Interlocked.Exchange(ref queuedCancelRequested, 0) != 0))
                throw new OperationCanceledException(cancellation);
            if (!poll) previousPoll = null;
            id = Interlocked.Increment(ref nextRequestId);
            var payload = JsonSerializer.Serialize(request with { RequestId = id }, Wire);
            if (Encoding.UTF8.GetByteCount(payload) > DesktopCommandTimeout.MaxLineBytes)
                throw new DesktopCommandException("The requested selection exceeds the control frame limit.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(DesktopCommandTimeout.Seconds(request.Action) + 15));
            using var readToken = (canCancel && request.Action != "config-revert") || !cancellation.CanBeCanceled
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellation);
            var effectiveRead = readToken?.Token ?? timeout.Token;
            var wrote = false;
            try
            {
                await writer.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    if (canCancel && (cancellation.IsCancellationRequested || Interlocked.Exchange(ref queuedCancelRequested, 0) != 0))
                        throw new OperationCanceledException(cancellation);
                    await child.StandardInput.WriteLineAsync(payload.AsMemory(), timeout.Token).ConfigureAwait(false);
                    await child.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
                    wrote = true;
                    if (canCancel) Volatile.Write(ref activeCancellableId, id);
                }
                finally { writer.Release(); }
                if (canCancel && (cancellation.IsCancellationRequested || Interlocked.Exchange(ref queuedCancelRequested, 0) != 0))
                    _ = WriteCancelLineAsync(id);
                if (canCancel && cancellation.CanBeCanceled)
                {
                    var capturedId = id;
                    cancelRegistration = cancellation.Register(() => _ = WriteCancelLineAsync(capturedId));
                }
                if (!poll) return await ReadAsync(child, id, effectiveRead).ConfigureAwait(false);
                // Skip deserialization and Avalonia layout when only the request ID or timer tick changed.
                var line = await ReadLineAsync(child, effectiveRead).ConfigureAwait(false);
                var normalized = StripRequestId(line, id);
                if (normalized is not null && normalized == previousPoll) return null;
                var snapshot = ParseReply(line, id);
                previousPoll = normalized;
                return snapshot;
            }
            catch (OperationCanceledException error)
            {
                if (wrote || timeout.IsCancellationRequested)
                {
                    faulted = true;
                    if (timeout.IsCancellationRequested)
                        throw new IOException("The Windows controller session timed out.", error);
                }
                throw;
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                faulted = true;
                throw;
            }
        }
        finally
        {
            cancelRegistration.Dispose();
            if (id != 0) Interlocked.CompareExchange(ref activeCancellableId, 0, id);
            commands.Release();
        }
    }

    internal async Task CancelPendingAsync()
    {
        if (disposed != 0) return;
        var currentId = Volatile.Read(ref activeCancellableId);
        if (currentId == 0)
        {
            Interlocked.Exchange(ref queuedCancelRequested, 1);
            currentId = Volatile.Read(ref activeCancellableId);
            if (currentId == 0) return;
        }
        await WriteCancelLineAsync(currentId).ConfigureAwait(false);
    }

    async Task WriteCancelLineAsync(long targetId)
    {
        if (disposed != 0 || faulted || targetId == 0) return;
        await writer.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed != 0 || faulted || Volatile.Read(ref activeCancellableId) != targetId) return;
            await child.StandardInput.WriteLineAsync($"cancel {targetId}").ConfigureAwait(false);
            await child.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { writer.Release(); }
    }

    static async Task<string> ReadLineAsync(Process process, CancellationToken cancellation) =>
        await process.StandardOutput.ReadLineAsync(cancellation).AsTask().ConfigureAwait(ConfigureAwaitOptions.ForceYielding)
            ?? throw new IOException("The Windows controller session closed.");

    static async Task<DesktopReply> ReadAsync(Process process, long? expectedId, CancellationToken cancellation) =>
        ParseReply(await ReadLineAsync(process, cancellation).ConfigureAwait(false), expectedId);

    static string? StripRequestId(string line, long expectedId)
    {
        var token = $",\"RequestId\":{expectedId}";
        var index = line.LastIndexOf(token, StringComparison.Ordinal);
        return index >= 0 ? line.Remove(index, token.Length) : null;
    }

    static DesktopReply ParseReply(string line, long? expectedId)
    {
        var reply = JsonSerializer.Deserialize<DesktopReply>(line) ?? throw new JsonException();
        if (expectedId is { } id && reply.RequestId != id)
            throw new IOException("The Windows controller session lost request synchronization.");
        if (reply.Error is { } error) throw new DesktopCommandException(error);
        return reply;
    }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref disposed, 1) == 0 ? new(StopAsync(child, writer)) : ValueTask.CompletedTask;

    static async Task StopAsync(Process child, SemaphoreSlim? writer)
    {
        using (child)
        {
            var locked = false;
            if (writer is not null)
            {
                try { locked = await writer.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
            try { child.StandardInput.Close(); }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally { if (locked) writer!.Release(); }
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await child.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
                catch (Exception error) when (error is TimeoutException or InvalidOperationException) { }
            }
            catch (InvalidOperationException) { }
        }
    }
}
