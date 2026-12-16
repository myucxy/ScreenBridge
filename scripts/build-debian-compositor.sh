#!/bin/sh
set -eu

test "$#" -eq 1 || { echo 'Usage: build-debian-compositor.sh /absolute/path/to/screenbridge-compositor' >&2; exit 2; }
output=$1
case "$output" in /*) ;; *) echo 'The output path must be absolute.' >&2; exit 2;; esac

repo=$(CDPATH='' cd -- "$(dirname -- "$0")/.." && pwd)
src="$repo/receiver/compositor"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT HUP INT TERM

# Compile and run pure-C rotation/aspect-fit geometry unit tests first.
cc -std=c11 -O2 -Wall -Wextra -Werror \
    "$src/sb_geometry.c" "$src/test_geometry.c" -lm -o "$work/test_geometry"
"$work/test_geometry"

# Build the standalone zero-copy DMA-BUF EGL/GLES2 compositor binary.
drm_cflags=$(pkg-config --cflags libdrm)
cc -std=c11 -O2 -Wall -Wextra -Werror $drm_cflags \
    "$src/sb_geometry.c" "$src/compositor.c" \
    -lX11 -lEGL -lGLESv2 -lm \
    -o "$work/screenbridge-compositor"

test "$("$work/screenbridge-compositor" --version)" = 'screenbridge-compositor 1'
install -D -m 755 "$work/screenbridge-compositor" "$output"
strip "$output"
