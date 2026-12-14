package org.screenbridge.receiver;

import android.content.Context;
import android.view.SurfaceView;

final class PlaybackBackend {
    static final boolean BUNDLED = false;
    PlaybackBackend(Context context) { }
    ControlAgent.DisplayMode negotiate(ControlAgent.DisplayMode mode) { return mode; }
    void update(ControlAgent.Playback request, SurfaceView surface, java.util.function.Consumer<String> report, java.util.function.Consumer<org.json.JSONObject> stats) { }
    void stop() { }
    void start(ControlAgent.Playback request, android.view.Surface surface, java.util.function.Consumer<String> report, java.util.function.Consumer<org.json.JSONObject> stats) {
        if(surface!=null)surface.release();
        report.accept("failed");
    }
}
