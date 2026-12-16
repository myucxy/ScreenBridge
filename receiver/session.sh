#!/bin/sh
set -eu

openbox &
manager=$!
# Wait briefly for Openbox to register as window manager before opening fullscreen Tk.
for _ in 1 2 3 4 5 6 7 8 9 10; do
    if xprop -root _NET_SUPPORTING_WM_CHECK >/dev/null 2>&1; then
        break
    fi
    sleep 0.2
done

agent=
panel=
reload=0

stop_children() {
    if [ -n "$panel" ]; then
        kill "$panel" 2>/dev/null || true
        wait "$panel" 2>/dev/null || true
        panel=
    fi
    if [ -n "$agent" ]; then
        kill "$agent" 2>/dev/null || true
        wait "$agent" 2>/dev/null || true
        agent=
    fi
    pkill -u "$(id -u)" -x moonlight-output 2>/dev/null || true
    pkill -u "$(id -u)" -f '/usr/lib/screenbridge/screenbridge-compositor' 2>/dev/null || true
    pkill -u "$(id -u)" -x uxplay 2>/dev/null || true
    pkill -u "$(id -u)" -x mpv 2>/dev/null || true
}

cleanup() {
    stop_children
    kill "$manager" 2>/dev/null || true
    wait "$manager" 2>/dev/null || true
}

handle_reload() {
    reload=1
    if [ -n "$panel" ]; then
        kill "$panel" 2>/dev/null || true
    fi
}

trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
trap handle_reload USR1

while true; do
    reload=0
    agent=
    if [ -x /usr/bin/screenbridge-receiver-agent ]; then
        SCREENBRIDGE_MANAGE_DPMS=1 WYSE_MANAGE_DPMS=1 /usr/bin/screenbridge-receiver-agent &
        agent=$!
    elif [ -x /usr/bin/wyse-receiver-agent ]; then
        SCREENBRIDGE_MANAGE_DPMS=1 WYSE_MANAGE_DPMS=1 /usr/bin/wyse-receiver-agent &
        agent=$!
    fi
    receiver_bin=/usr/bin/screenbridge-receiver
    [ -x "$receiver_bin" ] || receiver_bin=/usr/bin/wyse-receiver
    if [ -n "$agent" ]; then
        "$receiver_bin" panel --fullscreen --controller &
        panel=$!
    else
        "$receiver_bin" panel --fullscreen &
        panel=$!
    fi
    # Wait for panel; if interrupted by SIGUSR1 (reload=1), loop and relaunch new binaries in place.
    wait "$panel" 2>/dev/null || true
    panel=
    if [ "$reload" -eq 1 ]; then
        stop_children
        sleep 0.2
        continue
    fi
    break
done
