package org.screenbridge.receiver;

import android.app.Activity;
import android.app.Instrumentation;
import android.graphics.ImageFormat;
import android.media.ImageReader;
import android.media.MediaExtractor;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.SystemClock;

import com.limelight.nvstream.jni.MoonBridge;

import java.nio.ByteBuffer;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

public final class SplitDecoderProbe extends Instrumentation {
    private int rate;

    @Override public void onCreate(Bundle arguments) {
        super.onCreate(arguments);
        rate = Integer.parseInt(arguments.getString("fps", "60"));
        start();
    }

    @Override public void onStart() {
        Bundle result = new Bundle();
        var readerThread = new HandlerThread("Split probe image reader");
        readerThread.start();
        var executor = Executors.newFixedThreadPool(2);
        try (var small = new Track("left-" + rate + ".mp4", 640, new Handler(readerThread.getLooper()));
             var large = new Track("right-" + rate + ".mp4", 1280, new Handler(readerThread.getLooper()))) {
            long firstFrameAt = SystemClock.elapsedRealtimeNanos() + 300_000_000L;
            var left = executor.submit(() -> small.feed(firstFrameAt));
            var right = executor.submit(() -> large.feed(firstFrameAt));
            int leftFrames = left.get(15, TimeUnit.SECONDS), rightFrames = right.get(15, TimeUnit.SECONDS);
            result.putString("device", Build.MODEL);
            result.putString("left", small.describe(leftFrames));
            result.putString("right", large.describe(rightFrames));
            if (small.firstFrame.getCount() != 0 || large.firstFrame.getCount() != 0 ||
                    small.failures.get() != 0 || large.failures.get() != 0 ||
                    small.received.get() < 0.9 * leftFrames || large.received.get() < 0.9 * rightFrames) {
                throw new IllegalStateException("A decoder missed first-frame or frame-delivery criteria");
            }
            finish(Activity.RESULT_OK, result);
        } catch (Exception error) {
            result.putString("error", error.getClass().getSimpleName() + ": " + error.getMessage());
            finish(Activity.RESULT_CANCELED, result);
        } finally {
            executor.shutdownNow();
            readerThread.quitSafely();
        }
    }

    private final class Track implements AutoCloseable {
        final MediaExtractor extractor = new MediaExtractor();
        final ImageReader reader;
        final H264SurfaceDecoder decoder;
        final CountDownLatch firstFrame = new CountDownLatch(1);
        final AtomicInteger received = new AtomicInteger();
        final AtomicInteger failures = new AtomicInteger();
        final String name;
        final int width;
        final MediaFormat format;

        Track(String source, int width, Handler handler) throws Exception {
            this.width = width;
            try (var file = getContext().getAssets().openFd(source)) {
                extractor.setDataSource(file.getFileDescriptor(), file.getStartOffset(), file.getLength());
            }
            extractor.selectTrack(0);
            format = extractor.getTrackFormat(0);
            name = H264SurfaceDecoder.findDecoder(width, 1080, rate + 0.0000038);
            reader = ImageReader.newInstance(width, 1080, ImageFormat.PRIVATE, 4);
            reader.setOnImageAvailableListener(queue -> {
                try (var image = queue.acquireNextImage()) {
                    if (image != null) received.incrementAndGet();
                }
            }, handler);
            decoder = new H264SurfaceDecoder(reader.getSurface(), firstFrame::countDown, failures::incrementAndGet);
            int started = decoder.setup(MoonBridge.VIDEO_FORMAT_H264, width, 1080, rate);
            if (started != 0) {
                close();
                throw new IllegalStateException("Unable to start " + width + "x1080 decoder " + name);
            }
            decoder.start();
        }

        int feed(long start) throws InterruptedException {
            byte[] data = new byte[1_048_576];
            ByteBuffer frame = ByteBuffer.wrap(data);
            for (int i = 0; i < 2; i++) {
                ByteBuffer csd = format.getByteBuffer("csd-" + i);
                if (csd == null) throw new IllegalStateException("Missing AVC parameter set");
                byte[] bytes = new byte[csd.remaining()];
                csd.get(bytes);
                decoder.submitDecodeUnit(bytes, bytes.length, i == 0 ? MoonBridge.BUFFER_TYPE_SPS : MoonBridge.BUFFER_TYPE_PPS,
                    0, MoonBridge.FRAME_TYPE_IDR, (char) 0, 0, 0);
            }
            int sent = 0;
            while (!Thread.currentThread().isInterrupted()) {
                frame.clear();
                int length = extractor.readSampleData(frame, 0);
                if (length < 0) break;
                long time = extractor.getSampleTime();
                long wait = start + 1000 * time - SystemClock.elapsedRealtimeNanos();
                if (wait > 0) TimeUnit.NANOSECONDS.sleep(wait);
                int frameType = (extractor.getSampleFlags() & MediaExtractor.SAMPLE_FLAG_SYNC) != 0 ? MoonBridge.FRAME_TYPE_IDR : 0;
                decoder.submitDecodeUnit(data, length, MoonBridge.BUFFER_TYPE_PICDATA, ++sent, frameType, (char) 0, 0, time + 10_000);
                extractor.advance();
            }
            Thread.sleep(350);
            return sent;
        }

        String describe(int sent) {
            return width + "x1080 @ " + rate + ", " + name + ", first_frame=" + (firstFrame.getCount() == 0) +
                ", buffers=" + received.get() + "/" + sent + ", decoder_errors=" + failures.get() +
                ", rendered=" + decoder.getRenderedFrames() + ", superseded=" + decoder.getDroppedFrames() +
                ", idr_requests=" + decoder.getIdrRequests();
        }

        @Override public void close() {
            decoder.stop();
            decoder.cleanup();
            reader.close();
            extractor.release();
        }
    }
}
