package org.screenbridge.receiver;

import android.app.Service;
import android.content.Intent;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.Message;
import android.os.Messenger;
import android.os.RemoteException;
import android.view.Surface;

public final class SplitPlaybackService extends Service {
    static final int START = 1;
    static final int STOP = 2;
    static final int REPORT = 3;
    static final int STATS = 4;
    private PlaybackBackend player;
    private final Messenger commands = new Messenger(new Handler(Looper.getMainLooper(), this::handleCommand));

    @Override public void onCreate() {
        super.onCreate();
        player = new PlaybackBackend(getApplicationContext());
    }

    @Override public IBinder onBind(Intent intent) { return commands.getBinder(); }

    @Override public boolean onUnbind(Intent intent) {
        player.stop();
        return false;
    }

    @Override public void onDestroy() {
        player.stop();
        super.onDestroy();
    }

    @SuppressWarnings("deprecation") // Android 9–12 use the legacy Parcelable accessor.
    private boolean handleCommand(Message command) {
        if (command.what == STOP) {
            player.stop();
            return true;
        }
        // Android recycles Message after dispatch, before the playback callbacks run.
        Messenger target = command.replyTo;
        if (command.what != START || target == null) return false;
        Bundle data = command.getData();
        Surface surface = Build.VERSION.SDK_INT >= 33 ? data.getParcelable("surface", Surface.class) : data.getParcelable("surface");
        String id = data.getString("id", "");
        try {
            var playback = ControlAgent.parsePlayback(new org.json.JSONObject(data.getString("request", "")));
            if (playback != null && id.equals(playback.id()) && (playback.pairing() || surface != null && surface.isValid())) {
                player.start(playback, surface, result -> reply(target, id, REPORT, result),
                    window -> reply(target, id, STATS, window.toString()));
                return true;
            }
        } catch (org.json.JSONException ignored) { }
        if (surface != null) surface.release();
        reply(target, id, REPORT, "failed");
        return true;
    }

    private static void reply(Messenger target, String id, int what, String result) {
        Message message = Message.obtain(null, what);
        Bundle data = new Bundle();
        data.putString("id", id);
        data.putString("result", result);
        message.setData(data);
        try { target.send(message); } catch (RemoteException ignored) { }
    }
}
