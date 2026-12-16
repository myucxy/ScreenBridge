#!/bin/sh
set -eu

test "$#" -eq 1 || { echo 'Usage: build-debian-moonlight.sh /absolute/path/to/moonlight-output' >&2; exit 2; }
output=$1
case "$output" in /*) ;; *) echo 'The output path must be absolute.' >&2; exit 2;; esac
repo=$(CDPATH='' cd -- "$(dirname -- "$0")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT HUP INT TERM
commit=de2467e433821664cdd2224aad8c89a625be1ad9

git clone --branch v6.2.0 --depth 1 --recurse-submodules --shallow-submodules \
    https://github.com/moonlight-stream/moonlight-qt.git "$work/source"
cd "$work/source"
test "$(git rev-parse HEAD)" = "$commit"
if git submodule status --recursive | grep -q '^[+U-]'; then
    echo 'Moonlight submodule revision mismatch.' >&2
    exit 1
fi
git apply "$repo/moonlight-patch/0001-x11-pin-stream-window-to-output.patch"
git apply "$repo/moonlight-patch/0002-x11-pin-stream-window-to-region.patch"
git apply "$repo/moonlight-patch/0003-x11-report-first-video-frame.patch"
git apply "$repo/moonlight-patch/0004-x11-report-video-stats.patch"
git apply "$repo/moonlight-patch/0005-screenbridge-compositor-sink.patch"
qmake6 CONFIG+=release moonlight-qt.pro
make -j "${SCREENBRIDGE_BUILD_JOBS:-2}"
test "$(app/moonlight --screenbridge-region-version)" = 'screenbridge-x11-region 1'
test "$(app/moonlight --screenbridge-first-frame-version)" = 'screenbridge-x11-first-frame 1'
test "$(app/moonlight --screenbridge-compositor-version)" = 'screenbridge-dmabuf-compositor 1'
grep -aq 'SCREENBRIDGE_STATS_ID' app/moonlight
install -D -m 755 app/moonlight "$output"
strip "$output"
