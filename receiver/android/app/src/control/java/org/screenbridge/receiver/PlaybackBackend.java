package org.screenbridge.receiver;

import android.content.Context;
import android.view.SurfaceView;

final class PlaybackBackend {
    static final boolean BUNDLED = false;
    PlaybackBackend(Context context) { }
    boolean available(ControlAgent.DisplayMode mode) { return false; }
    void update(ControlAgent.Playback request, SurfaceView surface, java.util.function.Consumer<String> report) { }
    void stop() { }
}
