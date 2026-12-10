package org.screenbridge.receiver;

import android.annotation.SuppressLint;
import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import java.text.NumberFormat;

@SuppressLint("ViewConstructor") // Constructed from the activity with its local actions.
final class StandbyView extends ScrollView {
    private static final int INK = Color.rgb(238, 245, 255);
    private static final int MUTED = Color.rgb(171, 193, 216);
    private static final int ACCENT = Color.rgb(118, 234, 212);
    private static final int PANEL = Color.rgb(17, 36, 58);
    private static final int BORDER = Color.rgb(53, 82, 111);
    private final TextView state;
    private final TextView addresses;
    private final TextView code;
    private final TextView mode;
    private final Button orientation;
    private final Button updateLink;
    private final TextView orientationOverride;
    private boolean landscape;

    StandbyView(Context context, Runnable languageAction, Runnable orientationAction, Runnable exitAction, Runnable releaseAction) {
        super(context);
        setFillViewport(true);
        setClipToPadding(false);
        setBackground(new GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
            new int[]{Color.rgb(13, 30, 52), Color.rgb(7, 16, 30)}));
        setOnApplyWindowInsetsListener((view, insets) -> {
            var cutout = insets.getDisplayCutout();
            if (cutout != null) view.setPadding(cutout.getSafeInsetLeft(), cutout.getSafeInsetTop(),
                cutout.getSafeInsetRight(), cutout.getSafeInsetBottom());
            return insets;
        });

        boolean wide = context.getResources().getConfiguration().screenWidthDp >= 620;
        var content = column();
        content.setGravity(Gravity.CENTER_VERTICAL);
        int margin = dp(wide ? 36 : 24);
        content.setPadding(margin, dp(26), margin, dp(26));
        addView(content, new LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT));

        var header = new LinearLayout(context);
        header.setGravity(Gravity.CENTER_VERTICAL);
        var brand = column();
        brand.addView(text(R.string.brand, 31, INK, true));
        brand.addView(text(R.string.receiver, 13, MUTED, false));
        header.addView(brand, new LinearLayout.LayoutParams(0, LayoutParams.WRAP_CONTENT, 1));
        header.addView(button(R.string.switch_language, languageAction));
        content.addView(header);

        state = text(0, wide ? 37 : 29, INK, true);
        state.setAccessibilityHeading(true);
        append(content, state, wide ? 27 : 22);
        append(content, text(R.string.pair_hint, 15, MUTED, false), 4);

        var cards = new LinearLayout(context);
        cards.setOrientation(wide ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        append(content, cards, 20);
        var details = card();
        details.addView(text(R.string.addresses, 14, MUTED, false));
        addresses = text(0, 22, INK, true);
        addresses.setTypeface(Typeface.MONOSPACE, Typeface.BOLD);
        append(details, addresses, 3);
        append(details, text(R.string.display_mode, 14, MUTED, false), 13);
        mode = text(0, 16, INK, false);
        append(details, mode, 3);
        orientation = button(R.string.orientation_title, orientationAction);
        var orientationLayout = (LinearLayout.LayoutParams) orientation.getLayoutParams();
        orientationLayout.gravity = Gravity.START;
        orientationLayout.topMargin = dp(10);
        details.addView(orientation);
        orientationOverride = text(0, 13, MUTED, false);
        append(details, orientationOverride, 4);

        var pairing = card();
        pairing.setGravity(Gravity.CENTER);
        pairing.addView(text(R.string.pairing_code, 15, MUTED, false));
        code = text(0, wide ? 49 : 40, ACCENT, true);
        code.setTypeface(Typeface.MONOSPACE, Typeface.BOLD);
        code.setGravity(Gravity.CENTER);
        code.setLetterSpacing(0.04f);
        append(pairing, code, 3);
        if (wide) {
            cards.addView(details, new LinearLayout.LayoutParams(0, LayoutParams.MATCH_PARENT, 1.25f));
            var side = new LinearLayout.LayoutParams(0, LayoutParams.MATCH_PARENT, 1f);
            side.leftMargin = dp(14);
            cards.addView(pairing, side);
        } else {
            cards.addView(pairing);
            append(cards, details, 12);
        }

        var footer = new LinearLayout(context);
        footer.setGravity(Gravity.CENTER_VERTICAL);
        var version = text(0, 13, MUTED, false);
        version.setText(context.getString(PlaybackBackend.BUNDLED ? R.string.installed_version : R.string.installed_control_version,
            "v" + BuildConfig.VERSION_NAME));
        footer.addView(version, new LinearLayout.LayoutParams(0, LayoutParams.WRAP_CONTENT, 1));
        footer.addView(button(R.string.exit, exitAction));
        append(content, footer, 10);
        updateLink = button(R.string.download_release, releaseAction);
        updateLink.setVisibility(GONE);
        append(content, updateLink, 6);
    }

    void update(ControlAgent.Snapshot snapshot) {
        var context = getContext();
        state.setText(!snapshot.running() ? R.string.offline : !snapshot.online() ? R.string.starting :
            snapshot.busy() ? R.string.busy : snapshot.paired() ? R.string.waiting : R.string.pairing);
        addresses.setText(snapshot.addresses().isEmpty() ? context.getString(R.string.network_waiting) : String.join("\n", snapshot.addresses()));
        code.setText(snapshot.code().isEmpty() ? "—" : snapshot.code());
        updateLink.setText(context.getString(switch (snapshot.downloadState()) {
            case "downloading" -> R.string.receiver_update_downloading;
            case "ready" -> R.string.receiver_update_install;
            case "failed", "conflict" -> R.string.receiver_update_retry;
            default -> R.string.receiver_update_available;
        }, snapshot.releaseTag()));
        updateLink.setEnabled(!snapshot.downloadState().equals("downloading"));
        updateLink.setVisibility(!snapshot.busy() && !snapshot.releaseTag().isEmpty() ? VISIBLE : GONE);
        orientation.setEnabled(snapshot.online() && !snapshot.busy());
        orientation.setAlpha(orientation.isEnabled() ? 1f : 0.65f);
        var current = snapshot.mode();
        boolean actualLandscape = current != null && current.width() >= current.height();
        orientationOverride.setVisibility(current != null && actualLandscape != landscape ? VISIBLE : GONE);
        orientationOverride.setText(actualLandscape ? R.string.orientation_system_landscape : R.string.orientation_system_portrait);
        if (current == null) {
            mode.setText(R.string.mode_waiting);
        } else {
            var rate = NumberFormat.getNumberInstance(context.getResources().getConfiguration().getLocales().get(0));
            rate.setMaximumFractionDigits(2);
            mode.setText(context.getString(R.string.mode_format, current.width(), current.height(), rate.format(current.rate())));
        }
    }

    void setOrientationSelection(boolean landscape) {
        this.landscape = landscape;
        var context = getContext();
        orientation.setText(context.getString(R.string.orientation_button,
            context.getString(landscape ? R.string.orientation_landscape : R.string.orientation_portrait)));
    }

    private int dp(int amount) { return Math.round(amount * getResources().getDisplayMetrics().density); }

    private LinearLayout column() {
        var layout = new LinearLayout(getContext());
        layout.setOrientation(LinearLayout.VERTICAL);
        return layout;
    }

    private LinearLayout card() {
        var layout = column();
        layout.setBackground(surface(PANEL, BORDER));
        layout.setPadding(dp(19), dp(14), dp(19), dp(14));
        return layout;
    }

    private GradientDrawable surface(int fill, int edge) {
        var shape = new GradientDrawable();
        shape.setColor(fill);
        shape.setCornerRadius(dp(14));
        shape.setStroke(dp(1), edge);
        return shape;
    }

    private TextView text(int resource, int size, int color, boolean bold) {
        var label = new TextView(getContext());
        label.setTextSize(size);
        label.setTextColor(color);
        if (bold) label.setTypeface(Typeface.DEFAULT, Typeface.BOLD);
        if (resource != 0) label.setText(resource);
        return label;
    }

    private Button button(int resource, Runnable action) {
        var button = new Button(getContext());
        button.setAllCaps(false);
        button.setText(resource);
        button.setTextColor(INK);
        button.setTextSize(14);
        button.setPadding(dp(14), dp(4), dp(14), dp(4));
        button.setMinHeight(dp(48));
        var background = new android.graphics.drawable.StateListDrawable();
        background.addState(new int[]{android.R.attr.state_focused}, surface(Color.rgb(33, 67, 90), ACCENT));
        background.addState(new int[]{}, surface(PANEL, BORDER));
        button.setBackground(new android.graphics.drawable.RippleDrawable(ColorStateList.valueOf(BORDER), background, null));
        button.setOnClickListener(view -> action.run());
        button.setLayoutParams(new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, dp(48)));
        return button;
    }

    private void append(LinearLayout parent, View child, int marginTop) {
        var layout = new LinearLayout.LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT);
        layout.topMargin = dp(marginTop);
        parent.addView(child, layout);
    }
}
