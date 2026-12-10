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
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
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

    record DisplayMode(int width, int height, double rate) { }
    record Playback(String id, String host, String peer, int port, String pin, int width, int height, int fps, int bitrate) {
        boolean pairing() { return !pin.isEmpty(); }
    }

    record Snapshot(boolean running, boolean online, boolean paired, boolean busy, String code,
                    List<String> addresses, DisplayMode mode, String releaseTag, String downloadState, String touchEpoch,
                    boolean covered) {
        static Snapshot starting() {
            return new Snapshot(true, false, false, false, "", Collections.emptyList(), null, "", "", "", false);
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

    Playback playback(int request, boolean ready) {
        if (request != owner || !PlaybackBackend.BUNDLED || !playback.isDirectory() || process == null || !process.isAlive()) return null;
        try {
            File heartbeat = new File(playback, "ready.json");
            if (!ready) {
                java.nio.file.Files.deleteIfExists(heartbeat.toPath());
                return null;
            }
            if (!heartbeat.exists()) heartbeat.createNewFile();
            heartbeat.setLastModified(System.currentTimeMillis());
            var command = new File(playback, "request.json");
            if (command.length() == 0 || command.length() > 1024) return null;
            var json = new JSONObject(new String(java.nio.file.Files.readAllBytes(command.toPath()), StandardCharsets.UTF_8));
            var profile = json.getJSONObject("profile");
            String id = json.getString("id"), host = json.getString("host"), peer = json.getString("peer"), pin = json.optString("pin", "");
            int port = json.getInt("port");
            if (!id.matches("[a-f0-9]{32}") || !peer.matches("[a-f0-9]{64}") || !host.matches("(?:[0-9]{1,3}\\.){3}[0-9]{1,3}") ||
                port < 48989 || port > 65514 || (port - 48989) % 32 != 0 || !pin.matches("[0-9]{0}|[0-9]{4}")) return null;
            return new Playback(id, host, peer, port, pin, profile.getInt("width"), profile.getInt("height"), profile.getInt("fps"), profile.getInt("bitrate_kbps"));
        } catch (IOException | JSONException error) {
            return null;
        }
    }

    void report(int request, String id, String result) {
        if (request != owner) return;
        try {
            var json = new JSONObject().put("id", id).put("state", result);
            write(new AtomicFile(new File(playback, "report.json")), json);
        } catch (IOException | JSONException error) {
            Log.w(TAG, "Could not report playback status", error);
        }
    }

    void setDisplay(int request, DisplayMode mode) {
        if (request != owner) return;
        try {
            var payload = new JSONObject().put("width", mode.width()).put("height", mode.height()).put("rate", mode.rate());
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
        if (process == null || !process.isAlive()) return new Snapshot(false, false, false, false, "", addresses, null, "", "", "", false);
        try {
            var path = new File(state, "local.json").toPath();
            var status = new JSONObject(new String(java.nio.file.Files.readAllBytes(path), StandardCharsets.UTF_8));
            var current = status.optJSONObject("display");
            var mode = current == null ? null : current.optJSONObject("current");
            double rate = mode == null ? 0 : mode.optDouble("rate", 0);
            DisplayMode output = mode != null && mode.optInt("width") > 0 && mode.optInt("height") > 0 && rate > 0
                ? new DisplayMode(mode.optInt("width"), mode.optInt("height"), rate) : null;
            String code = status.optString("pin", "");
            var release = status.optJSONObject("receiver_release");
            String tag = release == null ? "" : release.optString("tag");
            if (!ReleaseApkProvider.validTag(tag)) tag = "";
            var download = status.optJSONObject("receiver_download");
            String downloadState = download != null && download.optString("tag").equals(tag) ? download.optString("state") : "";
            var target = status.optJSONObject("touch_target");
            String epoch = target == null ? "" : target.optString("epoch");
            if (!epoch.matches("[0-9a-f]{32}")) epoch = "";
            var covers = status.optJSONArray("sleeping_connectors");
            return new Snapshot(true, true, status.optBoolean("paired"), "busy".equals(status.optString("usage")),
                code.matches("[0-9]{6}") ? code : "", addresses, output, tag, downloadState, epoch, covers != null && covers.length() > 0);
        } catch (IOException | JSONException error) {
            return new Snapshot(true, false, false, false, "", addresses, null, "", "", "", false);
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
