package org.screenbridge.receiver;

// Plain JDK 17 smoke test. No emulator, paired device or input injection needed.
public final class ExitSwipeTest {
    private static void check(boolean value, String message) {
        if (!value) throw new AssertionError(message);
    }

    public static void main(String[] args) {
        for (float scale : new float[] {1f, 2.75f, 3f}) {
            int width = 1080;
            var swipe = new ExitSwipe();
            for (int x = 0; x < width; x++) {
                swipe.begin(x, 250, width, scale);
                boolean inBand = width - x >= 24 * scale && width - x <= 56 * scale;
                check(swipe.pending() == inBand, "Touches outside the band must be immediate");
                check(!swipe.finish(x, 250), "A tap was treated as exit");
            }
            float x = width - 36 * scale;
            swipe.begin(x, 250, width, scale);
            check(swipe.finish(x - 53 * scale, 250), "Fast swipe lost");
            swipe.begin(x, 250, width, scale);
            swipe.move(x - 20 * scale, 250);
            check(!swipe.releaseHold() && swipe.finish(x - 60 * scale, 250), "Slow swipe leaked to host");
            swipe.begin(x, 250, width, scale);
            check(swipe.releaseHold() && !swipe.finish(x - 80 * scale, 250), "Long press must become a drag");
            swipe.begin(x, 250, width, scale);
            swipe.move(x, 250 + 40 * scale);
            check(!swipe.pending() && !swipe.finish(x - 60 * scale, 250), "Vertical drag became exit");
            swipe.begin(x, 250, width, scale);
            swipe.cancel();
            check(!swipe.releaseHold() && !swipe.finish(x - 60 * scale, 250), "Cancelled gesture became exit");
        }
        System.out.println("PASS: edge eligibility, taps, swipes, holds, drags and cancellation at three densities");
    }
}
