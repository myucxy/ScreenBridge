package org.screenbridge.receiver;

import android.content.Context;
import android.content.ContextWrapper;
import android.util.AtomicFile;
import android.util.Log;
import android.view.SurfaceHolder;
import android.view.SurfaceView;

import com.limelight.binding.crypto.AndroidCryptoProvider;
import com.limelight.nvstream.NvConnection;
import com.limelight.nvstream.NvConnectionListener;
import com.limelight.nvstream.StreamConfiguration;
import com.limelight.nvstream.av.audio.AudioRenderer;
import com.limelight.nvstream.http.ComputerDetails;
import com.limelight.nvstream.http.NvApp;
import com.limelight.nvstream.http.NvHTTP;
import com.limelight.nvstream.http.PairingManager;
import com.limelight.nvstream.jni.MoonBridge;

import java.io.File;
import java.io.IOException;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.util.concurrent.Executors;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import java.util.function.Consumer;
import java.util.concurrent.TimeUnit;
import org.json.JSONException;
import org.json.JSONObject;

final class PlaybackBackend {
    static final boolean BUNDLED = true;
    private static final java.util.concurrent.ExecutorService PLAYER = Executors.newSingleThreadExecutor();
    private final Context context;
    private Session current;

    PlaybackBackend(Context context) { this.context = context; }

    private ControlAgent.DisplayMode measured, negotiated;
    ControlAgent.DisplayMode negotiate(ControlAgent.DisplayMode mode) {
        if (mode == null || !ControlAgent.isVideoSizeSupported(mode.width(), mode.height())) return mode;
        if (mode.equals(measured)) return negotiated;
        try {
            Class.forName(MoonBridge.class.getName());
            // Stream at the actual refresh rate up to the player's frame-rate limit.
            // Slower decoders may still drive the native pixels at a lower rate.
            double limit = Math.min(60.0, mode.rate());
            for (double rate : new double[]{limit, 45, 30, 24}) {
                if (rate > limit || rate < 24) continue;
                var codec = H264SurfaceDecoder.findCapability(mode.width(), mode.height(), rate);
                if (codec == null) continue;
                measured = mode;
                negotiated = new ControlAgent.DisplayMode(mode.width(), mode.height(), rate, mode.widthMm(),
                    mode.heightMm(), mode.rotation(), codec.slots());
                return negotiated;
            }
        } catch (ClassNotFoundException | LinkageError | RuntimeException error) {
            return mode;
        }
        return mode;
    }

    void update(ControlAgent.Playback request, SurfaceView surface, Consumer<String> report, Consumer<JSONObject> stats) {
        var session = new Session(request, report, stats);
        current = session;
        if (surface == null) {
            PLAYER.execute(() -> run(session, null));
            return;
        }
        surface.getHolder().addCallback(new SurfaceHolder.Callback() {
            @Override public void surfaceCreated(SurfaceHolder holder) {
                if (current == session && session.scheduled.compareAndSet(false, true)) {
                    var target = holder.getSurface();
                    PLAYER.execute(() -> run(session, target));
                }
            }
            @Override public void surfaceChanged(SurfaceHolder holder, int format, int width, int height) { }
            @Override public void surfaceDestroyed(SurfaceHolder holder) {
                if (current == session && !session.canceled.get()) {
                    session.cancel();
                    session.report.accept("stopped");
                }
            }
        });
    }

    void stop() {
        if (current != null) {
            current.cancel();
            current = null;
        }
    }

    void start(ControlAgent.Playback request, android.view.Surface surface, Consumer<String> report, Consumer<JSONObject> stats) {
        stop();
        var session = new Session(request, report, stats);
        current = session;
        PLAYER.execute(() -> {
            try { run(session,surface); }
            finally { if(surface!=null)surface.release(); }
        });
    }

    private void run(Session session, android.view.Surface surface) {
        if (session.canceled.get()) return;
        var request = session.request;
        String pairError = "pair_storage_failed";
        try {
            var storage = new File(context.getNoBackupFilesDir(), "receiver/host-video/" + request.peer() + "/" + request.port());
            if (!storage.mkdirs() && !storage.isDirectory()) throw new IOException("Video identity directory is unavailable");
            var crypto = new AndroidCryptoProvider(new ContextWrapper(context) {
                @Override public File getFilesDir() { return storage; }
            });
            var host = new ComputerDetails.AddressTuple(request.host(), request.port());
            var serverIdentity = new AtomicFile(new File(storage, "server.crt"));
            String uniqueId = request.peer().substring(0, 16);
            if (request.pairing()) {
                pairError = "pair_transport_failed";
                // Sunshine's managed port layout has HTTPS five ports below HTTP.
                var http = new NvHTTP(host, request.port() - 5, uniqueId, null, crypto);
                var pairing = http.getPairingManager();
                var result = pairing.pair(http.getServerInfo(true), request.pin());
                if (result != PairingManager.PairState.PAIRED || pairing.getPairedCert() == null) {
                    session.publish("pair_rejected");
                    return;
                }
                pairError = "pair_storage_failed";
                var file = serverIdentity.startWrite();
                try {
                    file.write(pairing.getPairedCert().getEncoded());
                    serverIdentity.finishWrite(file);
                } catch (Exception error) {
                    serverIdentity.failWrite(file);
                    throw error;
                }
                session.publish("paired");
                return;
            }
            if (!serverIdentity.getBaseFile().isFile()) {
                session.publish("pair_required");
                return;
            }
            X509Certificate certificate;
            try (var file = serverIdentity.openRead()) {
                certificate = (X509Certificate) CertificateFactory.getInstance("X.509").generateCertificate(file);
            }
            if (session.canceled.get() || surface == null || !surface.isValid()) return;
            // Resolve the real application ID before constructing NvConnection. The upstream
            // name-only fallback resolves a local variable but launch uses the config's ID.
            var http = new NvHTTP(host, request.port() - 5, uniqueId, certificate, crypto);
            NvApp desktop;
            try {
                desktop = http.getAppByName("Desktop");
            } catch (IOException error) {
                if (!http.hadServerCertificateMismatch()) throw error;
                session.publish("pair_required");
                return;
            }
            if (desktop == null || !desktop.isInitialized() || desktop.getAppId() <= 0) {
                session.publish("desktop_unavailable");
                return;
            }
            if (session.canceled.get() || !surface.isValid()) return;
            var config = new StreamConfiguration.Builder().setApp(desktop)
                .setResolution(request.width(), request.height()).setRefreshRate(request.fps()).setLaunchRefreshRate(request.fps())
                .setBitrate(request.bitrate()).setMaxPacketSize(1392).setClientRefreshRateX100(request.fps() * 100)
                .setRemoteConfiguration(StreamConfiguration.STREAM_CFG_LOCAL).setSupportedVideoFormats(MoonBridge.VIDEO_FORMAT_H264)
                .setAudioConfiguration(MoonBridge.AUDIO_CONFIGURATION_STEREO).enableLocalAudioPlayback(true)
                .setColorSpace(MoonBridge.COLORSPACE_REC_709).setColorRange(MoonBridge.COLOR_RANGE_LIMITED).build();
            var connection = new NvConnection(context, host, request.port() - 5, uniqueId, config, crypto, certificate);
            var decoder = new H264SurfaceDecoder(surface, session::frame, () -> session.fail("decoder_failed"));
            session.nativeStart = true;
            try {
                connection.start(new SilentAudio(), decoder, session, session.canceled::get);
                while (session.started.get() && !session.canceled.get() && session.stopped.poll(1, TimeUnit.SECONDS) == null) {
                    if (session.stats == null || !session.sentFrame.get() || session.canceled.get()) continue;
                    try {
                        var sample = decoder.sample();
                        if (sample == null || session.canceled.get()) continue;
                        session.stats.accept(new JSONObject().put("received_fps", sample.receivedFps())
                            .put("decoded_fps", sample.decodedFps()).put("rendered_fps", sample.renderedFps())
                            .put("avg_decode_ms", sample.decodeMs()).put("avg_render_ms", sample.renderMs())
                            .put("pacer_dropped", sample.dropped()).put("idr_requests", sample.idr()));
                    } catch (JSONException | RuntimeException ignored) { /* Keep playback independent of telemetry. */ }
                }
            } finally {
                session.nativeStart = false;
                if (session.started.get()) connection.stop();
            }
            session.publishFailure();
        } catch (Exception | LinkageError error) {
            // The upstream HTTP exception may include its URL, which can contain private pairing material.
            Log.w("ScreenBridge", "Playback failed: " + error.getClass().getSimpleName());
            if (request.pairing()) session.publish(pairError);
            else session.publishFailure();
        }
    }

    private static final class Session implements NvConnectionListener {
        final ControlAgent.Playback request;
        final Consumer<String> report;
        final Consumer<JSONObject> stats;
        final AtomicBoolean canceled = new AtomicBoolean();
        final AtomicBoolean started = new AtomicBoolean();
        final AtomicBoolean presented = new AtomicBoolean();
        final AtomicBoolean sentFrame = new AtomicBoolean();
        final AtomicBoolean scheduled = new AtomicBoolean();
        final AtomicReference<String> failure = new AtomicReference<>();
        final LinkedBlockingQueue<Boolean> stopped = new LinkedBlockingQueue<>(1);
        volatile boolean nativeStart;

        Session(ControlAgent.Playback request, Consumer<String> report, Consumer<JSONObject> stats) {
            this.request = request;
            this.report = report;
            this.stats = stats;
        }
        void cancel() {
            canceled.set(true);
            stopped.offer(true);
            if (nativeStart && !started.get()) MoonBridge.interruptConnection();
        }
        void fail(String reason) {
            failure.compareAndSet(null, reason);
            stopped.offer(true);
        }
        void publishFailure() { publish(failure.get() == null ? "failed" : failure.get()); }
        void publish(String result) { if (!canceled.get()) report.accept(result); }
        void frame() {
            presented.set(true);
            publishFrame();
        }
        void publishFrame() {
            if (started.get() && presented.get() && sentFrame.compareAndSet(false, true)) publish("first_frame");
        }
        @Override public void stageStarting(String stage) {
            if (canceled.get()) MoonBridge.interruptConnection();
        }
        @Override public void stageComplete(String stage) { }
        @Override public void stageFailed(String stage, int portFlags, int errorCode) {
            fail(switch (stage) {
                case "Desktop" -> "desktop_launch_failed";
                case "RTSP handshake" -> "stream_rtsp_failed";
                case "video stream initialization", "video stream establishment" -> "stream_video_failed";
                default -> "stream_setup_failed";
            });
        }
        @Override public void connectionStarted() { started.set(true); publishFrame(); }
        @Override public void connectionTerminated(int errorCode) {
            fail(switch (errorCode) {
                case MoonBridge.ML_ERROR_NO_VIDEO_TRAFFIC -> "stream_no_video";
                case MoonBridge.ML_ERROR_NO_VIDEO_FRAME -> "stream_no_frame";
                default -> "stream_terminated";
            });
        }
        @Override public void connectionStatusUpdate(int status) { }
        @Override public void displayMessage(String message) { }
        @Override public void displayTransientMessage(String message) { }
        @Override public void rumble(short controller, short low, short high) { }
        @Override public void rumbleTriggers(short controller, short left, short right) { }
        @Override public void setHdrMode(boolean enabled, byte[] metadata) { }
        @Override public void setMotionEventState(short controller, byte type, short hz) { }
        @Override public void setControllerLED(short controller, byte red, byte green, byte blue) { }
    }

    private static final class SilentAudio implements AudioRenderer {
        @Override public int setup(MoonBridge.AudioConfiguration config, int rate, int samples) { return 0; }
        @Override public void start() { }
        @Override public void stop() { }
        @Override public void playDecodedAudio(short[] audio) { }
        @Override public void cleanup() { }
    }
}
