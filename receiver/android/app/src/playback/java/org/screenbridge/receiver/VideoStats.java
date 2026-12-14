package org.screenbridge.receiver;

// MediaCodec can reorder outputs and batch frame callbacks. Match by PTS in a
// bounded ring and leave missing timings unknown. Never retain video buffers.
final class VideoStats {
    private final long[] pts = new long[64], queued = new long[64], released = new long[64];
    private int cursor, received, decoded, rendered, decodeSamples, renderSamples;
    private long start, decodeNs, renderNs, lastDropped, lastIdr;

    record Window(double receivedFps, double decodedFps, double renderedFps,
                  Double decodeMs, Double renderMs, long dropped, long idr) { }

    synchronized void received(long now) {
        if (start == 0) start = now;
        received++;
    }

    synchronized void queued(long timestamp, long now) {
        int index = cursor++ & (pts.length - 1);
        pts[index] = timestamp;
        queued[index] = now;
        released[index] = 0;
    }

    private int find(long timestamp) {
        for (int i = 1; i <= pts.length; i++) {
            int index = (cursor - i) & (pts.length - 1);
            if (pts[index] == timestamp) return index;
        }
        return -1;
    }

    synchronized void decoded(long timestamp, long now, boolean submit) {
        decoded++;
        int index = find(timestamp);
        if (index < 0) return;
        if (queued[index] != 0 && now >= queued[index]) {
            decodeNs += now - queued[index];
            decodeSamples++;
        }
        queued[index] = 0;
        if (submit) released[index] = now;
    }

    synchronized void rendered(long timestamp, long now) {
        rendered++;
        int index = find(timestamp);
        if (index < 0) return;
        if (released[index] != 0 && now >= released[index]) {
            renderNs += now - released[index];
            renderSamples++;
        }
        released[index] = 0;
    }

    synchronized Window sample(long now, long dropped, long idr) {
        if (start == 0 || now - start < 1_000_000_000L) return null;
        double scale = 1_000_000_000.0 / (now - start);
        var result = new Window(received * scale, decoded * scale, rendered * scale,
            decodeSamples == 0 ? null : decodeNs / 1_000_000.0 / decodeSamples,
            renderSamples == 0 ? null : renderNs / 1_000_000.0 / renderSamples,
            dropped - lastDropped, idr - lastIdr);
        start = now;
        received = decoded = rendered = decodeSamples = renderSamples = 0;
        decodeNs = renderNs = 0;
        lastDropped = dropped;
        lastIdr = idr;
        return result;
    }
}
