package org.screenbridge.receiver;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.content.pm.ActivityInfo;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.hardware.display.DisplayManager;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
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
import android.widget.Toast;

import java.util.Locale;
import java.util.Arrays;
import java.util.concurrent.Executors;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

public final class StandbyActivity extends Activity implements DisplayManager.DisplayListener {
    private static final ScheduledExecutorService WORKER = Executors.newSingleThreadScheduledExecutor();
    private static ControlAgent agent;
    private static int nextSession;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Runnable orientationTimeout = () -> {
        awaitingOrientation = false;
        expectedRotation = null;
        orientationFlippedOnce = false;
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
    private ControlAgent.Playback secondPlayback;
    private SurfaceView secondSurface;
    private TextView secondConnecting;
    private TextView primaryHud, secondaryHud;
    // Both views use the same UI Handler. Removing one timer must not cancel the other.
    private final Runnable primaryHudExpiry = this::updatePlaybackCover;
    private final Runnable secondaryHudExpiry = this::updatePlaybackCover;
    private SecondaryPlayback secondPlayer;
    private volatile boolean playerReady;
    private AlertDialog exitDialog;
    private AlertDialog orientationDialog;
    private volatile int session;
    private volatile boolean foreground;
    private String requestedDownload = "";
    private String pendingInstall = "";
    private String touchEpoch = "";
    private ControlAgent.Playback touchPlayback;
    private SurfaceView touchSurface;
    private final AtomicInteger pendingTouch = new AtomicInteger();
    private static final long TOUCH_MOVE_INTERVAL_MS = 8L;
    private long lastMoveSentMs;
    private String pendingMoveEpoch = "";
    private JSONArray pendingMovePoints;
    private final Runnable flushPendingMove = this::flushCoalescedMove;
    private String language;
    private boolean landscape;
    private volatile boolean awaitingOrientation;
    private volatile int orientationEpoch;
    private Integer expectedRotation;
    private int requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED;
    private boolean orientationFlippedOnce;
    private String lastRotation = "";
    private final ExitSwipe exitSwipe = new ExitSwipe();
    private JSONArray pendingEdgeDown, pendingEdgeMove;
    private final Runnable releaseEdgeHold = () -> {
        if (pendingEdgeDown != null && exitSwipe.releaseHold()) flushEdgePress();
    };

    @Override public void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        language = getPreferences(MODE_PRIVATE).getString("language", Locale.getDefault().getLanguage().equals("zh") ? "zh" : "en");
        var preferences = getPreferences(MODE_PRIVATE);
        landscape = preferences.getBoolean("landscape", getResources().getConfiguration().orientation != Configuration.ORIENTATION_PORTRAIT);
        if (!preferences.contains("landscape")) preferences.edit().putBoolean("landscape", landscape).apply();
        applyOrientation();
        if (agent == null) agent = new ControlAgent(getApplicationContext());
        player = new PlaybackBackend(getApplicationContext());
        secondPlayer = new SecondaryPlayback(this);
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
        int epoch = orientationEpoch;
        var display = settledDisplayMode();
        playerReady = false;
        WORKER.execute(() -> {
            var negotiated = player.negotiate(display);
            agent.start(viewSession, negotiated);
            if (viewSession == session && epoch == orientationEpoch && foreground && !awaitingOrientation) {
                playerReady = negotiated != null && negotiated.decoders() > 0;
            }
        });
        if (awaitingOrientation) main.postDelayed(orientationTimeout, 1_500);
        polling = WORKER.scheduleWithFixedDelay(() -> {
            var next = agent.snapshot(viewSession);
            var rotation = agent.rotation(viewSession);
            var playback = agent.playback(viewSession, playerReady);
            var secondary = agent.playback(viewSession, playerReady, true);
            runOnUiThread(() -> {
                if (!foreground || session != viewSession) return;
                if (!next.equals(snapshot)) {
                    if (touchPlayback != null && (next.masked(touchPlayback) || !touchEpoch.equals(next.epochFor(touchPlayback)))) cancelTouch();
                    snapshot = next;
                    standby.update(snapshot);
                    if (snapshot.busy()) dismissOrientation();
                }
                if (rotation != null && !rotation.id().equals(lastRotation)) {
                    lastRotation = rotation.id();
                    applyRemoteOrientation(rotation.angle());
                }
                updatePlayback(playback, viewSession);
                updateSecondary(secondary,viewSession);
                updatePlaybackCover();
                if (!requestedDownload.isEmpty() && requestedDownload.equals(snapshot.releaseTag()) &&
                    !snapshot.busy() && currentPlayback == null && secondPlayback == null && snapshot.downloadState().equals("ready")) {
                    String tag = requestedDownload;
                    requestedDownload = "";
                    verifyAndInstall(tag);
                }
            });
        }, 0, 350, TimeUnit.MILLISECONDS);
    }

    @Override protected void onStop() {
        foreground = false;
        main.removeCallbacks(orientationTimeout);
        updatePlayback(null, session);
        updateSecondary(null,session);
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

    @Override protected void onResume() {
        super.onResume();
        if (!pendingInstall.isEmpty()) {
            String tag = pendingInstall;
            pendingInstall = "";
            if (getPackageManager().canRequestPackageInstalls()) verifyAndInstall(tag);
        }
    }

    @Override public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) immerse();
        else cancelTouch();
    }

    @Override public void onConfigurationChanged(Configuration configuration) {
        super.onConfigurationChanged(configuration);
        cancelTouch();
        buildStandby();
        immerse();
        reportDisplay();
    }

    @Override public void onDisplayAdded(int displayId) { reportDisplay(); }
    @Override public void onDisplayRemoved(int displayId) { reportDisplay(); }
    @Override public void onDisplayChanged(int displayId) { reportDisplay(); }

    private void reportDisplay() {
        var mode = settledDisplayMode();
        int viewSession = session;
        int epoch = orientationEpoch;
        if (mode == null) { playerReady = false; return; }
        if (foreground) WORKER.execute(() -> {
            var negotiated = player.negotiate(mode);
            if (viewSession == session && epoch == orientationEpoch && foreground && !awaitingOrientation) {
                agent.setDisplay(viewSession, negotiated);
                playerReady = negotiated.decoders() > 0;
            }
        });
    }

    private ControlAgent.DisplayMode settledDisplayMode() {
        var mode = displayMode();
        if (!awaitingOrientation) return mode;
        int expected = landscape ? Configuration.ORIENTATION_LANDSCAPE : Configuration.ORIENTATION_PORTRAIT;
        if (getResources().getConfiguration().orientation != expected || mode == null || (mode.width() >= mode.height()) != landscape) return null;
        if (expectedRotation != null && mode.rotation() != expectedRotation) {
            // Some devices map PORTRAIT/LANDSCAPE to 270/90 opposite of the initial request; try the reverse constant once.
            if (!orientationFlippedOnce && (mode.rotation() % 180) == (expectedRotation % 180)) {
                orientationFlippedOnce = true;
                int alternate = requestedOrientation == ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE ? ActivityInfo.SCREEN_ORIENTATION_REVERSE_LANDSCAPE
                    : requestedOrientation == ActivityInfo.SCREEN_ORIENTATION_REVERSE_LANDSCAPE ? ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE
                    : requestedOrientation == ActivityInfo.SCREEN_ORIENTATION_PORTRAIT ? ActivityInfo.SCREEN_ORIENTATION_REVERSE_PORTRAIT
                    : ActivityInfo.SCREEN_ORIENTATION_PORTRAIT;
                requestedOrientation = alternate;
                setRequestedOrientation(alternate);
            }
            return null;
        }
        awaitingOrientation = false;
        expectedRotation = null;
        orientationFlippedOnce = false;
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
        var metrics = new android.util.DisplayMetrics();
        current.getRealMetrics(metrics);
        int widthMm = physicalSize(width, rotated ? metrics.ydpi : metrics.xdpi);
        int heightMm = physicalSize(height, rotated ? metrics.xdpi : metrics.ydpi);
        return new ControlAgent.DisplayMode(width, height, mode.getRefreshRate(), widthMm, heightMm, current.getRotation() * 90);
    }

    private static int physicalSize(int pixels, float dpi) {
        if (!Float.isFinite(dpi) || dpi < 30 || dpi > 1000) return 0;
        int size = Math.round(25.4f * pixels / dpi);
        return size >= 30 && size <= 2500 ? size : 0;
    }

    private void buildStandby() {
        if (root == null) {
            root = new FrameLayout(this);
            root.setBackgroundColor(android.graphics.Color.BLACK);
            root.addOnLayoutChangeListener((view, left, top, right, bottom, oldLeft, oldTop, oldRight, oldBottom) -> {
                if (right-left == oldRight-oldLeft && bottom-top == oldBottom-oldTop) return;
                cancelTouch();
                layoutRegion(currentPlayback, surface, connecting);
                layoutRegion(secondPlayback, secondSurface, secondConnecting);
            });
            setContentView(root);
        }
        if (standby != null) root.removeView(standby);
        standby = new StandbyView(localized(), () -> {
            language = language.equals("zh") ? "en" : "zh";
            getPreferences(MODE_PRIVATE).edit().putString("language", language).apply();
            buildStandby();
        }, this::chooseOrientation, this::confirmExit, this::downloadRelease);
        root.addView(standby, new FrameLayout.LayoutParams(-1, -1));
        standby.setOrientationSelection(landscape);
        standby.update(snapshot);
        updatePlaybackCover();
    }

    private void downloadRelease() {
        String tag = snapshot.releaseTag();
        if (tag.isEmpty() || snapshot.busy() || currentPlayback != null) return;
        if (snapshot.downloadState().equals("ready")) {
            verifyAndInstall(tag);
            return;
        }
        if (snapshot.downloadState().equals("downloading")) return;
        requestedDownload = tag;
        int owner = session;
        WORKER.execute(() -> agent.localCommand(owner, "{\"download_release\":\"" + tag + "\"}"));
    }

    @SuppressWarnings("deprecation") // The target package flags API remains compatible with Android 9.
    private void verifyAndInstall(String tag) {
        int owner = session;
        WORKER.execute(() -> {
            boolean valid = false;
            try {
                var manager = getPackageManager();
                var installed = manager.getPackageInfo(getPackageName(), PackageManager.GET_SIGNING_CERTIFICATES);
                var apk = ReleaseApkProvider.apk(this, tag);
                var archive = manager.getPackageArchiveInfo(apk.getAbsolutePath(), PackageManager.GET_SIGNING_CERTIFICATES);
                valid = archive != null && archive.packageName.equals(getPackageName()) &&
                    archive.getLongVersionCode() > installed.getLongVersionCode() && archive.signingInfo != null && installed.signingInfo != null &&
                    Arrays.equals(archive.signingInfo.getApkContentsSigners(), installed.signingInfo.getApkContentsSigners());
            } catch (PackageManager.NameNotFoundException | RuntimeException ignored) { }
            boolean verified = valid;
            runOnUiThread(() -> {
                if (!foreground || session != owner || snapshot.busy() || currentPlayback != null) return;
                if (verified) showSystemInstaller(tag);
                else Toast.makeText(this, localized().getString(R.string.receiver_update_incompatible), Toast.LENGTH_LONG).show();
            });
        });
    }

    private void showSystemInstaller(String tag) {
        try {
            if (!getPackageManager().canRequestPackageInstalls()) {
                pendingInstall = tag;
                startActivity(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:" + getPackageName())));
                return;
            }
            var uri = ReleaseApkProvider.uri(this, tag);
            startActivity(new Intent(Intent.ACTION_VIEW).setDataAndType(uri, "application/vnd.android.package-archive")
                .setFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION));
        } catch (ActivityNotFoundException | SecurityException error) {
            pendingInstall = "";
            Toast.makeText(this, localized().getString(R.string.receiver_update_no_installer), Toast.LENGTH_LONG).show();
        }
    }

    @SuppressLint("SourceLockedOrientationActivity") // User-selected lock applies only to this receiver window.
    private void applyOrientation() {
        int expected = landscape ? Configuration.ORIENTATION_LANDSCAPE : Configuration.ORIENTATION_PORTRAIT;
        orientationEpoch++;
        expectedRotation = null;
        orientationFlippedOnce = false;
        awaitingOrientation = getResources().getConfiguration().orientation != expected;
        if (awaitingOrientation) playerReady = false;
        requestedOrientation = landscape ? ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE : ActivityInfo.SCREEN_ORIENTATION_PORTRAIT;
        setRequestedOrientation(requestedOrientation);
        main.removeCallbacks(orientationTimeout);
        if (awaitingOrientation && foreground) main.postDelayed(orientationTimeout, 1_500);
    }

    @SuppressLint("SourceLockedOrientationActivity")
    private void applyRemoteOrientation(int angle) {
        var current = displayMode();
        if (current == null) return;
        boolean naturalLandscape = (current.width() >= current.height()) != (current.rotation() % 180 != 0);
        landscape = naturalLandscape != (angle % 180 != 0);
        int requested = landscape ? ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE : ActivityInfo.SCREEN_ORIENTATION_PORTRAIT;
        if (angle >= 180) requested = landscape ? ActivityInfo.SCREEN_ORIENTATION_REVERSE_LANDSCAPE : ActivityInfo.SCREEN_ORIENTATION_REVERSE_PORTRAIT;
        dismissOrientation();
        cancelTouch();
        standby.setOrientationSelection(landscape);
        expectedRotation = angle;
        orientationEpoch++;
        requestedOrientation = requested;
        orientationFlippedOnce = false;
        awaitingOrientation = current.rotation() != angle;
        playerReady = false;
        setRequestedOrientation(requested);
        main.removeCallbacks(orientationTimeout);
        if (awaitingOrientation) main.postDelayed(orientationTimeout, 2500);
        else reportDisplay();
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
        cancelTouch();
        player.stop();
        if (primaryHud != null) {
            primaryHud.removeCallbacks(primaryHudExpiry);
            root.removeView(primaryHud);
            primaryHud = null;
        }
        if (surface != null) {
            root.removeView(surface);
            surface = null;
        }
        if (connecting != null) {
            root.removeView(connecting);
            connecting = null;
        }
        currentPlayback = request;
        updatePlaybackCover();
        if (request == null) return;
        dismissOrientation();
        if (!request.pairing()) {
            surface = new SurfaceView(this);
            int viewWidth = root.getWidth(), viewHeight = root.getHeight();
            float scale = Math.min((float) viewWidth / request.width(), (float) viewHeight / request.height());
            FrameLayout.LayoutParams bounds = request.region()!=null ? regionBounds(request.region()) : viewWidth > 0 && viewHeight > 0
                ? new FrameLayout.LayoutParams(Math.round(scale * request.width()), Math.round(scale * request.height()), Gravity.CENTER)
                : new FrameLayout.LayoutParams(-1, -1);
            root.addView(surface, 0, bounds);
            primaryHud = createHud(request, surface);
            standby.setVisibility(View.GONE);
            var text = new TextView(localized());
            text.setText(R.string.connecting);
            text.setTextColor(android.graphics.Color.WHITE);
            text.setTextSize(20);
            connecting = text;
            text.setGravity(Gravity.CENTER);
            root.addView(text, request.region()!=null?regionBounds(request.region()):new FrameLayout.LayoutParams(-2, -2, Gravity.CENTER));
            updatePlaybackCover();
        }
        player.update(request, surface, result -> runOnUiThread(() -> {
            if (currentPlayback != request || !foreground || session != viewSession) return;
            if (connecting != null && result.equals("first_frame")) {
                root.removeView(connecting);
                connecting = null;
            }
            WORKER.execute(() -> agent.report(viewSession, request.id(), result));
        }), stats -> runOnUiThread(() -> updateStats(request, viewSession, false, stats)));
    }

    private FrameLayout.LayoutParams regionBounds(ControlAgent.Region region) {
        int width=root.getWidth(),height=root.getHeight();
        if(width==0||height==0){var metrics=getResources().getDisplayMetrics();width=metrics.widthPixels;height=metrics.heightPixels;}
        int x=Math.round((float)width*region.x()/region.parentWidth());
        int y=Math.round((float)height*region.y()/region.parentHeight());
        int right=Math.round((float)width*(region.x()+region.width())/region.parentWidth());
        int bottom=Math.round((float)height*(region.y()+region.height())/region.parentHeight());
        var params=new FrameLayout.LayoutParams(right-x,bottom-y,Gravity.TOP|Gravity.LEFT);
        params.leftMargin=x;params.topMargin=y;return params;
    }

    private void layoutRegion(ControlAgent.Playback request, SurfaceView view, TextView label) {
        if (request == null || request.region() == null || view == null) return;
        view.setLayoutParams(regionBounds(request.region()));
        if (label != null) label.setLayoutParams(regionBounds(request.region()));
    }

    private void updateSecondary(ControlAgent.Playback request,int viewSession) {
        if(java.util.Objects.equals(secondPlayback,request))return;
        if (touchSurface != null && touchSurface == secondSurface) cancelTouch();
        secondPlayer.stop();
        if (secondaryHud != null) {
            secondaryHud.removeCallbacks(secondaryHudExpiry);
            root.removeView(secondaryHud);
            secondaryHud = null;
        }
        if(secondSurface!=null){root.removeView(secondSurface);secondSurface=null;}
        if(secondConnecting!=null){root.removeView(secondConnecting);secondConnecting=null;}
        secondPlayback=request;
        if(request==null||request.region()==null)return;
        if(!request.pairing()) {
            secondSurface=new SurfaceView(this);
            root.addView(secondSurface,0,regionBounds(request.region()));
            secondaryHud = createHud(request, secondSurface);
            secondConnecting=new TextView(localized());secondConnecting.setText(R.string.connecting);
            secondConnecting.setGravity(Gravity.CENTER);secondConnecting.setTextColor(android.graphics.Color.WHITE);
            root.addView(secondConnecting,regionBounds(request.region()));
        }
        secondPlayer.update(request,secondSurface,result->{
            if(secondPlayback!=request||!foreground||session!=viewSession)return;
            if(secondConnecting!=null&&result.equals("first_frame")){root.removeView(secondConnecting);secondConnecting=null;}
            WORKER.execute(()->agent.report(viewSession,request.id(),result,true));
        }, stats -> updateStats(request, viewSession, true, stats));
    }

    private TextView createHud(ControlAgent.Playback request, SurfaceView video) {
        if (!request.performanceOverlay()) return null;
        var hud = new TextView(this);
        hud.setTextSize(android.util.TypedValue.COMPLEX_UNIT_DIP, 12);
        hud.setTextColor(android.graphics.Color.WHITE);
        hud.setBackgroundColor(0xA6000000);
        float density = getResources().getDisplayMetrics().density;
        int horizontal = Math.round(8 * density), vertical = Math.round(4 * density);
        hud.setPadding(horizontal, vertical, horizontal, vertical);
        hud.setVisibility(View.GONE);
        hud.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        int idx = root.indexOfChild(video);
        root.addView(hud, idx >= 0 ? idx + 1 : 0, new FrameLayout.LayoutParams(-2, -2, Gravity.TOP | Gravity.LEFT));
        video.addOnLayoutChangeListener((v, left, top, right, bottom, ol, ot, or, ob) -> {
            int w = Math.max(0, right - left), h = Math.max(0, bottom - top);
            if (hud.getX() != left) hud.setX(left);
            if (hud.getY() != top) hud.setY(top);
            // TextView requests layout even when a max dimension is unchanged.
            if (hud.getMaxWidth() != w || hud.getMaxHeight() != h) {
                hud.post(() -> {
                    if (hud.getMaxWidth() != w) hud.setMaxWidth(w);
                    if (hud.getMaxHeight() != h) hud.setMaxHeight(h);
                });
            }
        });
        return hud;
    }

    private void updateStats(ControlAgent.Playback request, int viewSession, boolean secondary, JSONObject stats) {
        if (!foreground || session != viewSession || request != (secondary ? secondPlayback : currentPlayback)) return;
        WORKER.execute(() -> agent.publishStats(viewSession, request.id(), stats, secondary));
        TextView hud = secondary ? secondaryHud : primaryHud;
        if (hud == null) return;
        String decode = !stats.isNull("avg_decode_ms") ? String.format(Locale.ROOT, "%.1f ms", stats.optDouble("avg_decode_ms")) : "—";
        hud.setText(String.format(Locale.ROOT, "H.264  %d×%d  %.1f FPS%nDecode %s  Drop %d  IDR %d",
            request.width(), request.height(), stats.optDouble("rendered_fps"), decode,
            stats.optLong("pacer_dropped"), stats.optLong("idr_requests")));
        hud.setTag(android.os.SystemClock.uptimeMillis());
        Runnable hudExpiry = secondary ? secondaryHudExpiry : primaryHudExpiry;
        hud.removeCallbacks(hudExpiry);
        hud.postDelayed(hudExpiry, 3000);
        updatePlaybackCover();
    }

    private void showHud(TextView hud, ControlAgent.Playback request) {
        if (hud == null) return;
        boolean live = hud.getTag() instanceof Long stamp && android.os.SystemClock.uptimeMillis() - stamp < 3000;
        hud.setVisibility(live && snapshot.sleeping().isEmpty() && !snapshot.masked(request) ? View.VISIBLE : View.GONE);
    }

    private void updatePlaybackCover() {
        showHud(primaryHud, currentPlayback);
        showHud(secondaryHud, secondPlayback);
        boolean showStandby = snapshot.sleeping().isEmpty() && (currentPlayback == null || currentPlayback.pairing()) &&
            (secondPlayback==null||secondPlayback.pairing());
        standby.setVisibility(showStandby ? View.VISIBLE : View.GONE);
        if (connecting != null) connecting.setVisibility(snapshot.masked(currentPlayback) ? View.GONE : View.VISIBLE);
        if (secondConnecting!=null) secondConnecting.setVisibility(snapshot.masked(secondPlayback)?View.GONE:View.VISIBLE);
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
        switch (event.getActionMasked()) {
            case MotionEvent.ACTION_DOWN -> {
                if (touchSurface != null) cancelTouch();
                exitSwipe.begin(event.getX(), event.getY(),getWindow().getDecorView().getWidth(), getResources().getDisplayMetrics().density);
            }
            case MotionEvent.ACTION_POINTER_DOWN, MotionEvent.ACTION_CANCEL -> exitSwipe.cancel();
            case MotionEvent.ACTION_MOVE -> exitSwipe.move(event.getX(), event.getY());
            case MotionEvent.ACTION_UP -> {
                if (exitSwipe.finish(event.getX(), event.getY())) {
                    var cancel = MotionEvent.obtain(event);
                    cancel.setAction(MotionEvent.ACTION_CANCEL);
                    super.dispatchTouchEvent(cancel);
                    cancel.recycle();
                    confirmExit();
                    return true;
                }
            }
        }
        if ((surface != null || secondSurface != null) && (event.getSource() & android.view.InputDevice.SOURCE_TOUCHSCREEN)
                == android.view.InputDevice.SOURCE_TOUCHSCREEN) {
            return forwardTouch(event);
        }
        return super.dispatchTouchEvent(event);
    }

    private boolean forwardTouch(MotionEvent event) {
        int action = event.getActionMasked();
        if (action == MotionEvent.ACTION_DOWN) {
            if (!foreground || !hasWindowFocus() || snapshot.covered() || exitDialog != null && exitDialog.isShowing()) return true;
            if (connecting == null && insideSurface(surface, event)) {
                touchSurface = surface;
                touchPlayback = currentPlayback;
            } else if (secondConnecting == null && insideSurface(secondSurface, event)) {
                touchSurface = secondSurface;
                touchPlayback = secondPlayback;
            }
            if (touchPlayback == null) return true;
            if (snapshot.masked(touchPlayback)) { resetTouchTarget(); return true; }
            touchEpoch = snapshot.epochFor(touchPlayback);
            if (touchEpoch.isEmpty()) { resetTouchTarget(); return true; }
            lastMoveSentMs = 0L;
        }
        if (touchEpoch.isEmpty()) return true;
        if (action == MotionEvent.ACTION_CANCEL || event.getPointerCount() > 10) {
            cancelTouch();
            return true;
        }
        if (action != MotionEvent.ACTION_MOVE && pendingTouch.get() >= 12) {
            cancelTouch();
            return true;
        }
        int[] origin = new int[2];
        touchSurface.getLocationInWindow(origin);
        int width = touchSurface.getWidth(), height = touchSurface.getHeight();
        if (width < 2 || height < 2) { cancelTouch(); return true; }
        var points = new JSONArray();
        try {
            for (int index = 0; index < event.getPointerCount(); index++) {
                if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_POINTER_UP && index == event.getActionIndex()) continue;
                float x = event.getX(index) - origin[0], y = event.getY(index) - origin[1];
                if (x < 0 || y < 0 || x >= width || y >= height) { cancelTouch(); return true; }
                points.put(new JSONObject().put("id", event.getPointerId(index))
                    .put("x", Math.round(Math.min(1f, x / (width - 1)) * 65535))
                    .put("y", Math.round(Math.min(1f, y / (height - 1)) * 65535)));
            }
            if (action == MotionEvent.ACTION_DOWN && exitSwipe.pending()) {
                pendingEdgeDown = points;
                main.postDelayed(releaseEdgeHold, ExitSwipe.HOLD_MS);
                return true;
            }
            if (pendingEdgeDown != null) {
                if (action == MotionEvent.ACTION_UP && !insideSurface(touchSurface, event)) { cancelTouch(); return true; }
                if (action == MotionEvent.ACTION_MOVE && exitSwipe.pending()) {
                    pendingEdgeMove = points;
                    return true;
                }
                if (!flushEdgePress()) return true;
            }
            if (action == MotionEvent.ACTION_MOVE) {
                long now = android.os.SystemClock.uptimeMillis();
                long elapsed = now - lastMoveSentMs;
                if (lastMoveSentMs == 0L || (elapsed >= TOUCH_MOVE_INTERVAL_MS && pendingTouch.get() < 6)) {
                    clearCoalescedMove();
                    lastMoveSentMs = now;
                    sendTouch(touchEpoch, points, false);
                } else {
                    pendingMoveEpoch = touchEpoch;
                    pendingMovePoints = points;
                    main.removeCallbacks(flushPendingMove);
                    long delay = Math.max(1L, TOUCH_MOVE_INTERVAL_MS - elapsed);
                    main.postDelayed(flushPendingMove, delay);
                }
            } else {
                flushCoalescedMove();
                lastMoveSentMs = 0L;
                sendTouch(touchEpoch, points, false);
                if (action == MotionEvent.ACTION_UP) resetTouchTarget();
            }
        } catch (JSONException error) { cancelTouch(); }
        return true;
    }

    private static boolean insideSurface(SurfaceView view, MotionEvent event) {
        if (view == null) return false;
        int[] origin = new int[2];
        view.getLocationInWindow(origin);
        float x = event.getX() - origin[0], y = event.getY() - origin[1];
        return x >= 0 && x < view.getWidth() && y >= 0 && y < view.getHeight();
    }

    private void flushCoalescedMove() {
        main.removeCallbacks(flushPendingMove);
        if (pendingMovePoints == null || pendingMoveEpoch.isEmpty()) return;
        String epoch = pendingMoveEpoch;
        JSONArray points = pendingMovePoints;
        pendingMoveEpoch = "";
        pendingMovePoints = null;
        if (!epoch.equals(touchEpoch) || pendingTouch.get() >= 10) return;
        lastMoveSentMs = android.os.SystemClock.uptimeMillis();
        sendTouch(epoch, points, false);
    }

    private void clearCoalescedMove() {
        main.removeCallbacks(flushPendingMove);
        pendingMoveEpoch = "";
        pendingMovePoints = null;
    }

    private boolean flushEdgePress() {
        if (!foreground || !hasWindowFocus() || touchPlayback == null || snapshot.covered() || snapshot.masked(touchPlayback) ||
                touchEpoch.isEmpty() || !touchEpoch.equals(snapshot.epochFor(touchPlayback)) || pendingTouch.get() >= 10) {
            cancelTouch();
            return false;
        }
        sendTouch(touchEpoch, pendingEdgeDown, false);
        if (pendingEdgeMove != null) sendTouch(touchEpoch, pendingEdgeMove, false);
        clearEdgePress();
        return true;
    }

    private void clearEdgePress() {
        main.removeCallbacks(releaseEdgeHold);
        pendingEdgeDown = pendingEdgeMove = null;
    }

    private void cancelTouch() {
        exitSwipe.cancel();
        clearCoalescedMove();
        lastMoveSentMs = 0L;
        if (!touchEpoch.isEmpty() && pendingEdgeDown == null) sendTouch(touchEpoch, new JSONArray(), true);
        clearEdgePress();
        resetTouchTarget();
    }

    private void resetTouchTarget() {
        touchEpoch = "";
        touchSurface = null;
        touchPlayback = null;
    }

    private void sendTouch(String epoch, JSONArray points, boolean canceled) {
        try {
            String frame = new JSONObject().put("epoch", epoch).put("contacts", points).put("canceled", canceled).toString();
            int owner = session;
            pendingTouch.incrementAndGet();
            WORKER.execute(() -> {
                try { agent.localCommand(owner, frame); }
                finally { pendingTouch.decrementAndGet(); }
            });
        } catch (JSONException ignored) { /* Constructed exclusively from validated values. */ }
    }

    // Android 13 and later use the OnBackInvokedDispatcher registered in onCreate.
    @Override @SuppressLint("GestureBackNavigation") @SuppressWarnings("deprecation")
    public void onBackPressed() { confirmExit(); }

    private void confirmExit() {
        if (exitDialog != null && exitDialog.isShowing()) return;
        cancelTouch();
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
