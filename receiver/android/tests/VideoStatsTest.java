package org.screenbridge.receiver;

// Pure JDK test, including reordered and delayed MediaCodec callbacks.
public final class VideoStatsTest {
    private static void check(boolean value, String message) {
        if (!value) throw new AssertionError(message);
    }

    public static void main(String[] args) {
        var stats = new VideoStats();
        long t = 1_000_000_000L;
        stats.received(t);
        stats.queued(42, t);
        stats.received(t + 1_000_000L);
        stats.queued(43, t + 1_000_000L);
        stats.decoded(43, t + 3_000_000L, false);
        stats.decoded(42, t + 4_000_000L, true);
        stats.rendered(42, t + 5_500_000L);
        check(stats.sample(t + 500_000_000L, 1, 2) == null, "reported partial window");
        var w = stats.sample(t * 2, 1, 2);
        check(w.receivedFps() == 2 && w.decodedFps() == 2 && w.renderedFps() == 1, "frame counts");
        check(w.decodeMs() == 3 && w.renderMs() == 1.5 && w.dropped() == 1 && w.idr() == 2, "latency or counters");
        stats.received(2 * t);
        stats.decoded(71, 2 * t, true);
        w = stats.sample(4 * t, 1, 3);
        check(w.receivedFps() == 0.5 && w.dropped() == 0 && w.idr() == 1, "elapsed time and window deltas");
        check(w.decodeMs() == null && w.renderMs() == null, "invented missing latency");
        System.out.println("PASS: Android video timing, reordering, drops and IDR deltas");
    }
}
