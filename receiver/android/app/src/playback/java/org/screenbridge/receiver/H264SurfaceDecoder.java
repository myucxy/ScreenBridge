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
    private MediaCodec codec;
    private Thread drain;
    private volatile boolean running;
    private long previousTimestamp;

    H264SurfaceDecoder(Surface surface, Runnable onFrame, Runnable onFailure) {
        this.surface = surface;
        this.onFrame = onFrame;
        this.onFailure = onFailure;
    }

    static String findDecoder(int width, int height, double rate) {
        String software = null;
        for (var entry : new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos()) {
            if (entry.isEncoder()) continue;
            for (String mime : entry.getSupportedTypes()) {
                if (!AVC.equalsIgnoreCase(mime)) continue;
                var caps = entry.getCapabilitiesForType(mime).getVideoCapabilities();
                if (!caps.areSizeAndRateSupported(width, height, rate)) continue;
                String name = entry.getName();
                boolean hardware = Build.VERSION.SDK_INT >= 29 ? entry.isHardwareAccelerated() :
                    !name.startsWith("OMX.google.") && !name.startsWith("c2.android.");
                if (hardware) return name;
                if (software == null) software = name;
            }
        }
        return software;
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
            codec = MediaCodec.createByCodecName(name);
            var config = MediaFormat.createVideoFormat(AVC, width, height);
            if (Build.VERSION.SDK_INT >= 30) {
                var caps = codec.getCodecInfo().getCapabilitiesForType(AVC);
                if (caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency)) {
                    config.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
                }
            }
            codec.configure(config, surface, null, 0);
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
                    int index = codec.dequeueOutputBuffer(info, 10_000);
                    if (index >= 0) codec.releaseOutputBuffer(index, running && info.size != 0);
                }
            } catch (RuntimeException error) {
                if (running) onFailure.run();
            }
        }, "ScreenBridge H.264 output");
        drain.start();
    }

    @Override public int submitDecodeUnit(byte[] data, int len, int type, int frame, int frameType,
                                         char hostLatency, long receiveUs, long enqueueUs) {
        if (!running || data == null || len <= 0 || len > data.length) return MoonBridge.DR_NEED_IDR;
        try {
            int index = codec.dequeueInputBuffer(5_000);
            if (index < 0) return MoonBridge.DR_NEED_IDR;
            var buffer = codec.getInputBuffer(index);
            if (buffer == null || len > buffer.capacity()) {
                codec.queueInputBuffer(index, 0, 0, previousTimestamp, 0);
                return MoonBridge.DR_NEED_IDR;
            }
            buffer.clear();
            buffer.put(data, 0, len);
            long pts = Math.max(enqueueUs, previousTimestamp + 1);
            previousTimestamp = pts;
            int flags = type == MoonBridge.BUFFER_TYPE_PICDATA ? 0 : MediaCodec.BUFFER_FLAG_CODEC_CONFIG;
            codec.queueInputBuffer(index, 0, len, pts, flags);
            return MoonBridge.DR_OK;
        } catch (RuntimeException error) {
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
