package org.screenbridge.receiver;

import android.content.Context;
import android.util.AtomicFile;
import android.util.Log;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.net.Inet4Address;
import java.net.NetworkInterface;
import java.nio.charset.StandardCharsets;
import java.nio.file.AtomicMoveNotSupportedException;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.TimeUnit;

// The activity serializes calls on one background thread.
final class ControlAgent {
    private static final String TAG = "ScreenBridge";
    private final File state;
    private final File executable;
    private final AtomicFile display;
    private final File playback;
    private Process process;
    private int owner;

    record DisplayMode(int width, int height, double rate, int widthMm, int heightMm, int rotation, int decoders) {
        DisplayMode(int width, int height, double rate, int widthMm, int heightMm, int rotation) {
            this(width, height, rate, widthMm, heightMm, rotation, 0);
        }
    }
    record Rotation(String id, int angle) { }
    Rotation rotation(int request) {
        if (request != owner) return null;
        var file = new File(state, "orientation.json");
        if (!file.isFile() || file.length() > 256) return null;
        try {
            var payload = new JSONObject(new String(java.nio.file.Files.readAllBytes(file.toPath()), StandardCharsets.UTF_8));
            int angle = payload.getInt("angle");
            return angle >= 0 && angle <= 270 && angle % 90 == 0 ? new Rotation(payload.getString("id"), angle) : null;
        } catch (IOException | JSONException error) { return null; }
    }
    record Region(int x,int y,int width,int height,int parentWidth,int parentHeight) { }
    record Playback(String id, String host, String peer, int port, String pin, int width, int height, int fps, int bitrate, Region region, String output, boolean performanceOverlay) {
        boolean pairing() { return !pin.isEmpty(); }
    }

    record Snapshot(boolean running, boolean online, boolean paired, boolean busy, String code,
                    List<String> addresses, DisplayMode mode, String releaseTag, String downloadState, String touchEpoch,
                    Map<String, String> splitTouchEpochs, boolean covered, java.util.Set<String> sleeping) {
        boolean masked(Playback target) { return covered || target != null && sleeping.contains(target.output()); }
        static Snapshot starting() {
            return new Snapshot(true, false, false, false, "", Collections.emptyList(), null, "", "", "", Collections.emptyMap(), false, Collections.emptySet());
        }

        String epochFor(Playback playback) {
            return playback.region() == null ? touchEpoch : splitTouchEpochs.getOrDefault(playback.output(), "");
        }
    }

    ControlAgent(Context context) {
        state = new File(context.getNoBackupFilesDir(), "receiver");
        executable = new File(context.getApplicationInfo().nativeLibraryDir, "libscreenbridge_agent.so");
        display = new AtomicFile(new File(state, "display.json"));
        playback = new File(state, "playback");
    }

    void start(int request, DisplayMode mode) {
        owner = request;
        if (process != null && process.isAlive()) {
            if (mode != null) setDisplay(request, mode);
            return;
        }
        try {
            if (!state.mkdirs() && !state.isDirectory()) throw new IOException("Cannot create receiver state directory");
            java.nio.file.Files.deleteIfExists(new File(state, "local.json").toPath());
            java.nio.file.Files.deleteIfExists(new File(state, "orientation.json").toPath());
            if (mode == null) display.delete();
            if (mode != null) setDisplay(request, mode);
            var launch = new ProcessBuilder(executable.getAbsolutePath())
                .directory(state)
                .redirectErrorStream(true)
                .redirectOutput(new File(state, "control.log"));
            launch.environment().put("HOME", state.getAbsolutePath());
            launch.environment().put("SCREENBRIDGE_RECEIVER_STATE", state.getAbsolutePath());
            launch.environment().put("SCREENBRIDGE_RECEIVER_DOWNLOAD_DIR", new File(state, "updates").getAbsolutePath());
            launch.environment().put("WYSE_CONTROL_LISTEN", "0.0.0.0:47995");
            if (PlaybackBackend.BUNDLED) launch.environment().put("SCREENBRIDGE_ANDROID_PLAYBACK", "1");
            process = launch.start();
        } catch (IOException | SecurityException error) {
            Log.w(TAG, "Could not start the receiver control service", error);
        }
    }

    Playback playback(int request, boolean ready) { return playback(request,ready,false); }

    Playback playback(int request, boolean ready, boolean secondary) {
        if (request != owner || !PlaybackBackend.BUNDLED || !playback.isDirectory() || process == null || !process.isAlive()) return null;
        try {
            File heartbeat = new File(playback, "ready.json");
            if (!ready) {
                java.nio.file.Files.deleteIfExists(heartbeat.toPath());
                return null;
            }
            if (!heartbeat.exists()) heartbeat.createNewFile();
            heartbeat.setLastModified(System.currentTimeMillis());
            var command = new File(secondary ? new File(playback,"secondary") : playback, "request.json");
            if (command.length() == 0 || command.length() > 2048) return null;
            var json = new JSONObject(new String(java.nio.file.Files.readAllBytes(command.toPath()), StandardCharsets.UTF_8));
            return parsePlayback(json);
        } catch (IOException | JSONException error) {
            return null;
        }
    }

    static boolean isVideoSizeSupported(int width, int height) {
        // Protocol bounds only. The decoder and current surface decide the actual mode.
        return width >= 640 && height >= 480 && Math.max(width, height) <= 3840 &&
            Math.min(width, height) <= 2160 && width % 2 == 0 && height % 2 == 0;
    }

    static boolean validRegionOutput(String output) {
        return output != null && output.matches("[A-Za-z0-9_.-]{1,64}~(?:[1-9]|[1-5][0-9]|6[0-4])");
    }

    static Playback parsePlayback(JSONObject json) throws JSONException {
            var profile = json.getJSONObject("profile");
            String id = json.getString("id"), host = json.getString("host"), peer = json.getString("peer"), pin = json.optString("pin", "");
            int port = json.getInt("port");
            if (!id.matches("[a-f0-9]{32}") || !peer.matches("[a-f0-9]{64}") || !host.matches("(?:[0-9]{1,3}\\.){3}[0-9]{1,3}") ||
                port < 48989 || port > 65514 || (port - 48989) % 32 != 0 || !pin.matches("[0-9]{0}|[0-9]{4}")) return null;
        int width = profile.getInt("width"), height = profile.getInt("height");
        if (pin.isEmpty() && !isVideoSizeSupported(width, height)) return null;
        var rect = json.optJSONObject("region");
        Region region = rect == null ? null : new Region(rect.getInt("x"), rect.getInt("y"), rect.getInt("width"), rect.getInt("height"),
            rect.getInt("parent_width"), rect.getInt("parent_height"));
        if (region != null && (!isVideoSizeSupported(region.parentWidth(), region.parentHeight()) ||
            region.x() < 0 || region.y() < 0 || region.width() < 1 || region.height() < 1 ||
            region.x() > region.parentWidth() - region.width() || region.y() > region.parentHeight() - region.height())) return null;
        String output = json.optString("output", "");
        if (region != null && !validRegionOutput(output)) return null;
        return new Playback(id, host, peer, port, pin, width, height, profile.getInt("fps"), profile.getInt("bitrate_kbps"), region, output,
            pin.isEmpty() && profile.optBoolean("performance_overlay", false));
    }

    void report(int request, String id, String result) { report(request,id,result,false); }

    void report(int request, String id, String result, boolean secondary) {
        if (request != owner) return;
        try {
            var json = new JSONObject().put("id", id).put("state", result);
            write(new AtomicFile(new File(secondary ? new File(playback,"secondary") : playback, "report.json")), json);
        } catch (IOException | JSONException error) {
            Log.w(TAG, "Could not report playback status", error);
        }
    }

    // A transient sample must never overwrite a first-frame or terminal report.
    synchronized void publishStats(int request, String id, JSONObject window, boolean secondary) {
        if (request != owner) return;
        File dir = secondary ? new File(playback, "secondary") : playback;
        var temp = new File(dir, "stats.pending.json").toPath();
        var target = new File(dir, "stats.json").toPath();
        try {
            var payload = new JSONObject().put("id", id).put("stats", window);
            Files.createDirectories(dir.toPath());
            Files.write(temp, payload.toString().getBytes(StandardCharsets.UTF_8));
            try {
                Files.move(temp, target, StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
            } catch (AtomicMoveNotSupportedException unsupported) {
                Files.move(temp, target, StandardCopyOption.REPLACE_EXISTING);
            }
        } catch (IOException | JSONException | RuntimeException ignored) {
            try { Files.deleteIfExists(temp); } catch (IOException | RuntimeException cleanupFailed) { /* Best effort. */ }
        }
    }

    void setDisplay(int request, DisplayMode mode) {
        if (request != owner) return;
        try {
            var payload = new JSONObject().put("width", mode.width()).put("height", mode.height()).put("rate", mode.rate())
                .put("width_mm", mode.widthMm()).put("height_mm", mode.heightMm()).put("rotation", mode.rotation())
                .put("decoder_slots", mode.decoders());
            write(display, payload);
        } catch (IOException | JSONException error) {
            Log.w(TAG, "Could not publish the current display mode", error);
        }
    }

    void localCommand(int request, String frame) {
        if (request != owner || process == null || !process.isAlive()) return;
        try {
            var pipe = process.getOutputStream();
            pipe.write((frame + "\n").getBytes(StandardCharsets.UTF_8));
            pipe.flush();
        } catch (IOException ignored) { /* The agent may exit on disconnect. */ }
    }

    private static void write(AtomicFile file, JSONObject payload) throws IOException {
        FileOutputStream output = file.startWrite();
        try {
            output.write(payload.toString().getBytes(StandardCharsets.UTF_8));
            file.finishWrite(output);
        } catch (IOException error) {
            file.failWrite(output);
            throw error;
        }
    }

    Snapshot snapshot(int request) {
        if (request != owner) return Snapshot.starting();
        var addresses = localAddresses();
        if (process == null || !process.isAlive()) return new Snapshot(false, false, false, false, "", addresses, null, "", "", "", Collections.emptyMap(), false, Collections.emptySet());
        try {
            var path = new File(state, "local.json").toPath();
            var status = new JSONObject(new String(java.nio.file.Files.readAllBytes(path), StandardCharsets.UTF_8));
            var current = status.optJSONObject("display");
            var mode = current == null ? null : current.optJSONObject("current");
            double rate = mode == null ? 0 : mode.optDouble("rate", 0);
            DisplayMode output = mode != null && mode.optInt("width") > 0 && mode.optInt("height") > 0 && rate > 0
                ? new DisplayMode(mode.optInt("width"), mode.optInt("height"), rate, current.optInt("width_mm"), current.optInt("height_mm"), current.optInt("rotation")) : null;
            String code = status.optString("pin", "");
            var release = status.optJSONObject("receiver_release");
            String tag = release == null ? "" : release.optString("tag");
            if (!ReleaseApkProvider.validTag(tag)) tag = "";
            var download = status.optJSONObject("receiver_download");
            String downloadState = download != null && download.optString("tag").equals(tag) ? download.optString("state") : "";
            var target = status.optJSONObject("touch_target");
            String epoch = target == null ? "" : target.optString("epoch");
            if (!epoch.matches("[0-9a-f]{32}")) epoch = "";
            var splitEpochs = new HashMap<String, String>();
            var splitTargets = status.optJSONArray("split_touch_targets");
            if (splitTargets != null) for (int index = 0; index < splitTargets.length(); index++) {
                var item = splitTargets.optJSONObject(index);
                if (item == null) continue;
                String key = item.optString("connector"), value = item.optString("epoch");
                if (validRegionOutput(key) && value.matches("[0-9a-f]{32}")) splitEpochs.put(key, value);
            }
            var covers = status.optJSONArray("sleeping_connectors");
            var sleeping = new java.util.HashSet<String>();
            if (covers != null) for (int index = 0; index < covers.length(); index++) sleeping.add(covers.optString(index));
            return new Snapshot(true, true, status.optBoolean("paired"), !status.optString("usage").isEmpty() && !status.optString("usage").equals("idle") || status.optBoolean("rotating"),
                code.matches("[0-9]{6}") ? code : "", addresses, output, tag, downloadState, epoch, splitEpochs, sleeping.contains("primary"), sleeping);
        } catch (IOException | JSONException error) {
            return new Snapshot(true, false, false, false, "", addresses, null, "", "", "", Collections.emptyMap(), false, Collections.emptySet());
        }
    }

    void stop(int request) {
        if (request != owner) return;
        owner = 0;
        var child = process;
        process = null;
        if (child == null) return;
        try {
            child.getOutputStream().close();
            if (!child.waitFor(5, TimeUnit.SECONDS)) child.destroyForcibly().waitFor(2, TimeUnit.SECONDS);
        } catch (IOException error) {
            child.destroyForcibly();
        } catch (InterruptedException error) {
            child.destroyForcibly();
            Thread.currentThread().interrupt();
        }
    }

    private static List<String> localAddresses() {
        var ips = new ArrayList<String>();
        try {
            var adapters = NetworkInterface.getNetworkInterfaces();
            if (adapters == null) return ips;
            for (var adapter : Collections.list(adapters)) {
                if (!adapter.isUp() || adapter.isLoopback()) continue;
                for (var address : Collections.list(adapter.getInetAddresses())) {
                    if (address instanceof Inet4Address && !address.isLoopbackAddress() && !address.isLinkLocalAddress()) {
                        String value = address.getHostAddress();
                        if (!ips.contains(value)) ips.add(value);
                    }
                }
            }
        } catch (IOException | SecurityException error) {
            Log.w(TAG, "Could not enumerate IPv4 addresses", error);
        }
        return ips;
    }
}
