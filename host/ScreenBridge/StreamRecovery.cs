namespace ScreenBridge;

sealed class StreamRecovery
{
    int _retryDelay = 2_000;
    long _retryAfter;
    long? _activeSince;

    public bool ShouldRetry(BoxStatus box, long now)
    {
        if (box.State is "rendering_unverified" or "streaming")
        {
            _activeSince ??= now;
            if (now - _activeSince >= 15_000)
                ResetRetryDelay();
            return false;
        }

        _activeSince = null;
        return box.State == "waiting_host" && now >= _retryAfter &&
            box.LastError is null or "PLAYER_EXIT" or "FIRST_FRAME_TIMEOUT" or "DISPLAY_CHANGED";
    }

    public void RecordAttempt(long now)
    {
        _retryAfter = now + _retryDelay;
        _retryDelay = Math.Min(_retryDelay * 2, 30_000);
    }

    public void Reset()
    {
        _activeSince = null;
        ResetRetryDelay();
    }

    void ResetRetryDelay()
    {
        _retryDelay = 2_000;
        _retryAfter = 0;
    }
}
