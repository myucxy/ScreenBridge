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
if [ -x /usr/bin/wyse-receiver-agent ]; then
    WYSE_MANAGE_DPMS=1 /usr/bin/wyse-receiver-agent &
    agent=$!
fi
trap 'if [ -n "$agent" ]; then kill "$agent" 2>/dev/null || true; wait "$agent" 2>/dev/null || true; fi; kill "$manager" 2>/dev/null || true; wait "$manager" 2>/dev/null || true' EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
if [ -n "$agent" ]; then
    /usr/bin/wyse-receiver panel --fullscreen --controller
else
    /usr/bin/wyse-receiver panel --fullscreen
fi
