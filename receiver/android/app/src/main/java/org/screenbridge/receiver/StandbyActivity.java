package org.screenbridge.receiver;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.pm.ActivityInfo;
import android.content.res.Configuration;
import android.hardware.display.DisplayManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.view.Display;
import android.view.MotionEvent;
import android.view.Surface;
import android.view.SurfaceView;
import android.view.Gravity;
import android.view.View;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.window.OnBackInvokedDispatcher;
import android.widget.FrameLayout;
import android.widget.TextView;

import java.util.Locale;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;

public final class StandbyActivity extends Activity implements DisplayManager.DisplayListener {
    private static final ScheduledExecutorService WORKER = Executors.newSingleThreadScheduledExecutor();
    private static ControlAgent agent;
    private static int nextSession;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Runnable orientationTimeout = () -> {
        awaitingOrientation = false;
        reportDisplay();
    };
    private ScheduledFuture<?> polling;
    private ControlAgent.Snapshot snapshot = ControlAgent.Snapshot.starting();
    private StandbyView standby;
    private FrameLayout root;
    private SurfaceView surface;
    private TextView connecting;
    private PlaybackBackend player;
    private ControlAgent.Playback currentPlayback;
    private volatile boolean playerReady;
    private AlertDialog exitDialog;
    private AlertDialog orientationDialog;
    private int session;
    private boolean foreground;
    private String language;
    private boolean landscape;
    private boolean awaitingOrientation;
    private float gestureX, gestureY;
    private boolean edgeGesture;

    @Override public void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        language = getPreferences(MODE_PRIVATE).getString("language", Locale.getDefault().getLanguage().equals("zh") ? "zh" : "en");
        var preferences = getPreferences(MODE_PRIVATE);
        landscape = preferences.getBoolean("landscape", getResources().getConfiguration().orientation != Configuration.ORIENTATION_PORTRAIT);
        if (!preferences.contains("landscape")) preferences.edit().putBoolean("landscape", landscape).apply();
        applyOrientation();
        if (agent == null) agent = new ControlAgent(getApplicationContext());
        player = new PlaybackBackend(getApplicationContext());
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        getSystemService(DisplayManager.class).registerDisplayListener(this, null);
        if (Build.VERSION.SDK_INT >= 33) {
            getOnBackInvokedDispatcher().registerOnBackInvokedCallback(OnBackInvokedDispatcher.PRIORITY_DEFAULT, this::confirmExit);
        }
        buildStandby();
        immerse();
    }

    @Override protected void onStart() {
        super.onStart();
        foreground = true;
        int viewSession = session = ++nextSession;
        var display = settledDisplayMode();
        playerReady = player.available(display);
        WORKER.execute(() -> agent.start(viewSession, display));
        if (awaitingOrientation) main.postDelayed(orientationTimeout, 1_500);
        polling = WORKER.scheduleWithFixedDelay(() -> {
            var next = agent.snapshot(viewSession);
            var playback = agent.playback(viewSession, playerReady);
            runOnUiThread(() -> {
                if (!foreground || session != viewSession) return;
                if (!next.equals(snapshot)) {
                    snapshot = next;
                    standby.update(snapshot);
                    if (snapshot.busy()) dismissOrientation();
                }
                updatePlayback(playback, viewSession);
            });
        }, 0, 350, TimeUnit.MILLISECONDS);
    }

    @Override protected void onStop() {
        foreground = false;
        main.removeCallbacks(orientationTimeout);
        updatePlayback(null, session);
        dismissOrientation();
        if (exitDialog != null) exitDialog.dismiss();
        if (polling != null) polling.cancel(false);
        int stoppedSession = session;
        WORKER.execute(() -> agent.stop(stoppedSession));
        snapshot = ControlAgent.Snapshot.starting();
        standby.update(snapshot);
        super.onStop();
    }

    @Override protected void onDestroy() {
        getSystemService(DisplayManager.class).unregisterDisplayListener(this);
        super.onDestroy();
    }

    @Override public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) immerse();
    }

    @Override public void onConfigurationChanged(Configuration configuration) {
        super.onConfigurationChanged(configuration);
        buildStandby();
        immerse();
        reportDisplay();
    }

    @Override public void onDisplayAdded(int displayId) { reportDisplay(); }
    @Override public void onDisplayRemoved(int displayId) { reportDisplay(); }
    @Override public void onDisplayChanged(int displayId) { reportDisplay(); }

    private void reportDisplay() {
        var mode = settledDisplayMode();
        playerReady = player.available(mode);
        int viewSession = session;
        if (foreground && mode != null) WORKER.execute(() -> agent.setDisplay(viewSession, mode));
    }

    private ControlAgent.DisplayMode settledDisplayMode() {
        var mode = displayMode();
        if (!awaitingOrientation) return mode;
        int expected = landscape ? Configuration.ORIENTATION_LANDSCAPE : Configuration.ORIENTATION_PORTRAIT;
        if (getResources().getConfiguration().orientation != expected || mode == null || (mode.width() >= mode.height()) != landscape) return null;
        awaitingOrientation = false;
        main.removeCallbacks(orientationTimeout);
        return mode;
    }

    @SuppressWarnings("deprecation")
    private ControlAgent.DisplayMode displayMode() {
        Display current = Build.VERSION.SDK_INT >= 30 ? getDisplay() : getWindowManager().getDefaultDisplay();
        if (current == null) return null;
        Display.Mode mode = current.getMode();
        boolean rotated = current.getRotation() == Surface.ROTATION_90 || current.getRotation() == Surface.ROTATION_270;
        int width = rotated ? mode.getPhysicalHeight() : mode.getPhysicalWidth();
        int height = rotated ? mode.getPhysicalWidth() : mode.getPhysicalHeight();
        return new ControlAgent.DisplayMode(width, height, mode.getRefreshRate());
    }

    private void buildStandby() {
        if (root == null) {
            root = new FrameLayout(this);
            setContentView(root);
        }
        if (standby != null) root.removeView(standby);
        standby = new StandbyView(localized(), () -> {
            language = language.equals("zh") ? "en" : "zh";
            getPreferences(MODE_PRIVATE).edit().putString("language", language).apply();
            buildStandby();
        }, this::chooseOrientation, this::confirmExit);
        root.addView(standby, new FrameLayout.LayoutParams(-1, -1));
        standby.setVisibility(surface == null ? View.VISIBLE : View.GONE);
        standby.setOrientationSelection(landscape);
        standby.update(snapshot);
    }

    @SuppressLint("SourceLockedOrientationActivity") // User-selected lock applies only to this receiver window.
    private void applyOrientation() {
        int expected = landscape ? Configuration.ORIENTATION_LANDSCAPE : Configuration.ORIENTATION_PORTRAIT;
        awaitingOrientation = getResources().getConfiguration().orientation != expected;
        if (awaitingOrientation) playerReady = false;
        setRequestedOrientation(landscape ? ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE : ActivityInfo.SCREEN_ORIENTATION_PORTRAIT);
        main.removeCallbacks(orientationTimeout);
        if (awaitingOrientation && foreground) main.postDelayed(orientationTimeout, 1_500);
    }

    private void chooseOrientation() {
        if (!foreground || !snapshot.online() || snapshot.busy() || currentPlayback != null || orientationDialog != null ||
            exitDialog != null && exitDialog.isShowing()) return;
        var text = localized();
        var choices = new CharSequence[]{text.getText(R.string.orientation_landscape), text.getText(R.string.orientation_portrait)};
        orientationDialog = new AlertDialog.Builder(this).setTitle(text.getString(R.string.orientation_title))
            .setSingleChoiceItems(choices, landscape ? 0 : 1, (dialog, which) -> {
                dialog.dismiss();
                if (!foreground || !snapshot.online() || snapshot.busy() || currentPlayback != null) return;
                boolean selected = which == 0;
                if (landscape == selected) return;
                landscape = selected;
                getPreferences(MODE_PRIVATE).edit().putBoolean("landscape", landscape).apply();
                standby.setOrientationSelection(landscape);
                applyOrientation();
                standby.update(snapshot);
            })
            .setNegativeButton(text.getString(R.string.cancel), (dialog, which) -> dialog.dismiss()).create();
        orientationDialog.setOnDismissListener(dialog -> {
            orientationDialog = null;
            if (foreground) immerse();
        });
        orientationDialog.show();
    }

    private void dismissOrientation() {
        if (orientationDialog != null) orientationDialog.dismiss();
    }

    private void updatePlayback(ControlAgent.Playback request, int viewSession) {
        if (java.util.Objects.equals(currentPlayback, request)) return;
        player.stop();
        if (surface != null) {
            root.removeView(surface);
            surface = null;
        }
        if (connecting != null) {
            root.removeView(connecting);
            connecting = null;
        }
        currentPlayback = request;
        standby.setVisibility(View.VISIBLE);
        if (request == null) return;
        dismissOrientation();
        if (!request.pairing()) {
            surface = new SurfaceView(this);
            int viewWidth = root.getWidth(), viewHeight = root.getHeight();
            float scale = Math.min((float) viewWidth / request.width(), (float) viewHeight / request.height());
            FrameLayout.LayoutParams bounds = viewWidth > 0 && viewHeight > 0
                ? new FrameLayout.LayoutParams(Math.round(scale * request.width()), Math.round(scale * request.height()), Gravity.CENTER)
                : new FrameLayout.LayoutParams(-1, -1);
            root.addView(surface, 0, bounds);
            standby.setVisibility(View.GONE);
            var text = new TextView(localized());
            text.setText(R.string.connecting);
            text.setTextColor(android.graphics.Color.WHITE);
            text.setTextSize(20);
            connecting = text;
            root.addView(text, new FrameLayout.LayoutParams(-2, -2, Gravity.CENTER));
        }
        player.update(request, surface, result -> runOnUiThread(() -> {
            if (currentPlayback != request || !foreground || session != viewSession) return;
            if (connecting != null && result.equals("first_frame")) {
                root.removeView(connecting);
                connecting = null;
            }
            WORKER.execute(() -> agent.report(viewSession, request.id(), result));
        }));
    }

    private Context localized() {
        var configuration = new Configuration(getResources().getConfiguration());
        configuration.setLocale(Locale.forLanguageTag(language));
        return createConfigurationContext(configuration);
    }

    @SuppressWarnings("deprecation")
    private void immerse() {
        if (Build.VERSION.SDK_INT >= 30) {
            var controller = getWindow().getInsetsController();
            if (controller != null) {
                controller.setSystemBarsBehavior(WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
                controller.hide(WindowInsets.Type.systemBars());
            }
        } else {
            getWindow().getDecorView().setSystemUiVisibility(View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY |
                View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION |
                View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION |
                View.SYSTEM_UI_FLAG_LAYOUT_STABLE);
        }
    }

    @Override public boolean dispatchTouchEvent(MotionEvent event) {
        float density = getResources().getDisplayMetrics().density;
        switch (event.getActionMasked()) {
            case MotionEvent.ACTION_DOWN -> {
                gestureX = event.getX();
                gestureY = event.getY();
                float rightInset = getWindow().getDecorView().getWidth() - gestureX;
                edgeGesture = rightInset >= 24 * density && rightInset <= 56 * density;
            }
            case MotionEvent.ACTION_POINTER_DOWN, MotionEvent.ACTION_CANCEL -> edgeGesture = false;
            case MotionEvent.ACTION_UP -> {
                boolean triggered = edgeGesture && gestureX - event.getX() > 52 * density &&
                    Math.abs(gestureY - event.getY()) < 36 * density;
                edgeGesture = false;
                if (triggered) {
                    var cancel = MotionEvent.obtain(event);
                    cancel.setAction(MotionEvent.ACTION_CANCEL);
                    super.dispatchTouchEvent(cancel);
                    cancel.recycle();
                    confirmExit();
                    return true;
                }
            }
        }
        return super.dispatchTouchEvent(event);
    }

    // Android 13 and later use the OnBackInvokedDispatcher registered in onCreate.
    @Override @SuppressLint("GestureBackNavigation") @SuppressWarnings("deprecation")
    public void onBackPressed() { confirmExit(); }

    private void confirmExit() {
        if (exitDialog != null && exitDialog.isShowing()) return;
        dismissOrientation();
        var text = localized();
        exitDialog = new AlertDialog.Builder(this).setTitle(text.getString(R.string.exit_title))
            .setNegativeButton(text.getString(R.string.cancel), (dialog, which) -> dialog.dismiss())
            .setPositiveButton(text.getString(R.string.exit), (dialog, which) -> finish()).create();
        exitDialog.setOnDismissListener(dialog -> immerse());
        exitDialog.show();
        exitDialog.getButton(AlertDialog.BUTTON_NEGATIVE).requestFocus();
    }
}
