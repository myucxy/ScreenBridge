package org.screenbridge.receiver;

/** Resolves the right-edge exit gesture before sending a press to the host. */
final class ExitSwipe {
    static final long HOLD_MS = 180;
    private float startX, startY, density;
    private boolean candidate, movingLeft;

    void begin(float x, float y, int width, float scale) {
        startX = x;
        startY = y;
        density = scale;
        float inset = width - x;
        candidate = inset >= 24 * scale && inset <= 56 * scale;
        movingLeft = false;
    }

    boolean pending() { return candidate; }
    void cancel() { candidate = false; }

    void move(float x, float y) {
        if (!candidate) return;
        float left = startX - x;
        float vertical = Math.abs(y - startY);
        if (left < -8 * density || vertical >= 36 * density) cancel();
        else movingLeft = left > 8 * density;
    }

    // A stationary press belongs to the desktop. A slow swipe in progress
    // remains local until release, even after the hold timer has elapsed.
    boolean releaseHold() {
        if (!candidate || movingLeft) return false;
        cancel();
        return true;
    }

    boolean finish(float x, float y) {
        boolean exit = candidate && startX - x > 52 * density && Math.abs(y - startY) < 36 * density;
        cancel();
        return exit;
    }
}
