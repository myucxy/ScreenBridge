package org.screenbridge.receiver;

import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.view.Surface;

import com.limelight.nvstream.av.video.VideoDecoderRenderer;
import com.limelight.nvstream.jni.MoonBridge;

import java.io.IOException;
import java.util.concurrent.atomic.AtomicBoolean;

final class H264SurfaceDecoder extends VideoDecoderRenderer {
    private static final String AVC = MediaFormat.MIMETYPE_VIDEO_AVC;
    private final Surface surface;
    private final Runnable onFrame;
    private final Runnable onFailure;
    private final AtomicBoolean presented = new AtomicBoolean();
    private static final long INPUT_WAIT_US = 15_000L;
    private static final long CRITICAL_INPUT_WAIT_US = 25_000L;
    private static final long IDR_COOLDOWN_MS = 500L;
    private MediaCodec codec;
    private Thread drain;
    private volatile boolean running;
    private volatile boolean waitingForIdr;
    private long previousTimestamp;
    private long lastIdrRequestMs;
    private long renderedFrames;
    private long droppedFrames;
    private long idrRequests;

    H264SurfaceDecoder(Surface surface, Runnable onFrame, Runnable onFailure) {
        this.surface = surface;
        this.onFrame = onFrame;
        this.onFailure = onFailure;
    }

    long getRenderedFrames() { return renderedFrames; }
    long getDroppedFrames() { return droppedFrames; }
    long getIdrRequests() { return idrRequests; }

    static String findDecoder(int width, int height, double rate) {
        var decoder = findCapability(width, height, rate);
        return decoder == null ? null : decoder.name();
    }

    record Decoder(String name, int slots) {}

    static Decoder findCapability(int width, int height, double rate) {
        double codecRate = Math.abs(rate - Math.rint(rate)) < 0.01 ? Math.rint(rate) : rate;
        Decoder software = null;
        for (var entry : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
            if (entry.isEncoder()) continue;
            for (String mime : entry.getSupportedTypes()) {
                if (!AVC.equalsIgnoreCase(mime)) continue;
                MediaCodecInfo.CodecCapabilities capabilities;
                try { capabilities = entry.getCapabilitiesForType(mime); }
                catch (IllegalArgumentException badEntry) { continue; }
                var caps = capabilities.getVideoCapabilities();
                if (caps == null || !caps.areSizeAndRateSupported(width, height, codecRate)) continue;
                String name = entry.getName();
                boolean hardware = Build.VERSION.SDK_INT >= 29 ? entry.isHardwareAccelerated() :
                    !name.startsWith("OMX.google.") && !name.startsWith("c2.android.");
                var decoder = new Decoder(name, Math.max(1, capabilities.getMaxSupportedInstances()));
                if (hardware) return decoder;
                if (software == null) software = decoder;
            }
        }
        return software;
    }

    private MediaFormat buildFormat(int width, int height, boolean lowLatencyApi30, boolean operatingRateHint) {
        var config = MediaFormat.createVideoFormat(AVC, width, height);
        if (lowLatencyApi30 && Build.VERSION.SDK_INT >= 30) {
            config.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
        }
        // Single-variable operating-rate hint for API 28-29 devices (e.g. Snapdragon 835 / Android 9).
        // Never combined with KEY_PRIORITY=0, which upstream Moonlight documents as a Qualcomm crash trigger.
        if (operatingRateHint && Build.VERSION.SDK_INT < 30) {
            config.setInteger(MediaFormat.KEY_OPERATING_RATE, Short.MAX_VALUE);
        }
        return config;
    }

    private MediaCodec configureWithFallback(String name, int width, int height) throws IOException {
        boolean supportsApi30LowLatency = false;
        if (Build.VERSION.SDK_INT >= 30) {
            var probe = MediaCodec.createByCodecName(name);
            try {
                var caps = probe.getCodecInfo().getCapabilitiesForType(AVC);
                supportsApi30LowLatency = caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency);
            } finally {
                probe.release();
            }
        }
        boolean tryOperatingRate = Build.VERSION.SDK_INT < 30 &&
            !name.startsWith("OMX.google.") && !name.startsWith("c2.android.");
        if (tryOperatingRate) {
            MediaCodec candidate = MediaCodec.createByCodecName(name);
            try {
                candidate.configure(buildFormat(width, height, false, true), surface, null, 0);
                return candidate;
            } catch (RuntimeException ignored) {
                candidate.release();
            }
        }
        MediaCodec clean = MediaCodec.createByCodecName(name);
        try {
            clean.configure(buildFormat(width, height, supportsApi30LowLatency, false), surface, null, 0);
            return clean;
        } catch (RuntimeException error) {
            clean.release();
            throw error;
        }
    }

    @Override public int setup(int format, int width, int height, int redrawRate) {
        if (format != MoonBridge.VIDEO_FORMAT_H264 || !surface.isValid()) {
            onFailure.run();
            return -1;
        }
        try {
            String name = findDecoder(width, height, redrawRate);
            if (name == null) {
                onFailure.run();
                return -1;
            }
            codec = configureWithFallback(name, width, height);
            codec.setOnFrameRenderedListener((instance, time, nanoTime) -> {
                if (running && presented.compareAndSet(false, true)) onFrame.run();
            }, new Handler(Looper.getMainLooper()));
            codec.start();
            return 0;
        } catch (IOException | RuntimeException error) {
            if (codec != null) codec.release();
            codec = null;
            onFailure.run();
            return -1;
        }
    }

    @Override public void start() {
        running = true;
        drain = new Thread(() -> {
            var info = new MediaCodec.BufferInfo();
            try {
                while (running) {
                    int latestIndex = codec.dequeueOutputBuffer(info, 10_000);
                    if (latestIndex < 0) continue;
                    boolean latestHasData = info.size != 0;
                    // Non-blocking drain: drop superseded queued frames and render only the newest decoded frame.
                    while (running) {
                        var nextInfo = new MediaCodec.BufferInfo();
                        int nextIndex = codec.dequeueOutputBuffer(nextInfo, 0);
                        if (nextIndex < 0) break;
                        codec.releaseOutputBuffer(latestIndex, false);
                        if (latestHasData) droppedFrames++;
                        latestIndex = nextIndex;
                        latestHasData = nextInfo.size != 0;
                    }
                    boolean render = running && latestHasData;
                    codec.releaseOutputBuffer(latestIndex, render);
                    if (render) renderedFrames++;
                }
            } catch (RuntimeException error) {
                if (running) onFailure.run();
            }
        }, "ScreenBridge H.264 output");
        drain.start();
    }

    @Override public int submitDecodeUnit(byte[] data, int len, int type, int frame, int frameType,
                                         char hostLatency, long receiveUs, long enqueueUs) {
        if (!running || data == null || len <= 0 || len > data.length) {
            waitingForIdr = true;
            return MoonBridge.DR_NEED_IDR;
        }
        boolean isConfig = type != MoonBridge.BUFFER_TYPE_PICDATA;
        boolean isIdr = !isConfig && frameType == MoonBridge.FRAME_TYPE_IDR;
        if (waitingForIdr && !isConfig && !isIdr) {
            // Never feed P-frames after a dropped reference frame; wait cleanly for the next IDR with cooldown.
            long now = android.os.SystemClock.uptimeMillis();
            if (now - lastIdrRequestMs >= IDR_COOLDOWN_MS) {
                lastIdrRequestMs = now;
                idrRequests++;
                return MoonBridge.DR_NEED_IDR;
            }
            return MoonBridge.DR_OK;
        }
        try {
            int index = -1;
            int attempts = (isConfig || isIdr) ? 4 : 1;
            long waitUs = (isConfig || isIdr) ? CRITICAL_INPUT_WAIT_US : INPUT_WAIT_US;
            for (int i = 0; i < attempts && running && index < 0; i++) {
                index = codec.dequeueInputBuffer(waitUs);
            }
            if (index < 0) {
                waitingForIdr = true;
                long now = android.os.SystemClock.uptimeMillis();
                if (now - lastIdrRequestMs >= IDR_COOLDOWN_MS) {
                    lastIdrRequestMs = now;
                    idrRequests++;
                    return MoonBridge.DR_NEED_IDR;
                }
                return MoonBridge.DR_OK;
            }
            var buffer = codec.getInputBuffer(index);
            if (buffer == null || len > buffer.capacity()) {
                codec.queueInputBuffer(index, 0, 0, previousTimestamp, 0);
                waitingForIdr = true;
                idrRequests++;
                return MoonBridge.DR_NEED_IDR;
            }
            buffer.clear();
            buffer.put(data, 0, len);
            long pts = Math.max(enqueueUs, previousTimestamp + 1);
            previousTimestamp = pts;
            int flags = isConfig ? MediaCodec.BUFFER_FLAG_CODEC_CONFIG : 0;
            codec.queueInputBuffer(index, 0, len, pts, flags);
            if (isIdr) waitingForIdr = false;
            return MoonBridge.DR_OK;
        } catch (RuntimeException error) {
            waitingForIdr = true;
            if (running) onFailure.run();
            return MoonBridge.DR_NEED_IDR;
        }
    }

    @Override public void stop() {
        running = false;
        if (drain != null) {
            boolean interrupted = false;
            while (drain.isAlive()) {
                try { drain.join(); }
                catch (InterruptedException error) { interrupted = true; }
            }
            if (interrupted) Thread.currentThread().interrupt();
        }
    }

    @Override public void cleanup() {
        if (codec != null) {
            codec.release();
            codec = null;
        }
    }

    @Override public int getCapabilities() { return MoonBridge.CAPABILITY_DIRECT_SUBMIT; }
    @Override public void setHdrMode(boolean enabled, byte[] metadata) { }
}
