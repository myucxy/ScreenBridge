#!/usr/bin/python3
"""ScreenBridge receiver for Wyse 3040."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import threading
import time
from urllib.request import Request, urlopen


VERSION = "6.2.0"
IMAGE = f"Moonlight-{VERSION}-x86_64.AppImage"
URL = f"https://github.com/moonlight-stream/moonlight-qt/releases/download/v{VERSION}/{IMAGE}"
SHA256 = "787b0dcbd42ae90620e76fb8d77d7c441ba6473a91c2d7fc3a0fc2466f992437"
IMAGE_SIZE = 54032888
DATA = Path(os.environ.get("XDG_DATA_HOME") or Path.home() / ".local/share") / "wyse-receiver"
STATE = Path(os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config") / "wyse-receiver/settings.json"
LANGUAGE_FILE = STATE.with_name("language")
PLAYER = DATA / f"moonlight-{VERSION}" / "AppRun"
LIBVA_ENV = {**os.environ, "LIBVA_DRIVER_NAME": "i965"}
# The Moonlight AppImage can hang while selecting Mesa's Zink path on CherryView.
# The Intel Xorg driver allows EGL/GLES to display decoded VA-API frames.
# This receiver leaves playback audio on the Windows host.
PLAYER_ENV = {**LIBVA_ENV, "LIBGL_KOPPER_DISABLE": "true", "SDL_AUDIODRIVER": "dummy"}
PROFILES = {"1920x1080@60": 20000, "2560x1440@60": 30000,
            "1920x1080@75": 25000, "2560x1440@75": 40000}

LANGUAGES = {"简体中文": "zh-CN", "English": "en"}


def preferred_language(path=LANGUAGE_FILE, environment=None):
    try:
        saved = path.read_text(encoding="utf-8").strip()
        if saved in LANGUAGES.values():
            return saved
    except (OSError, UnicodeError):
        pass
    environment = os.environ if environment is None else environment
    locale = next((environment[key] for key in ("LC_ALL", "LC_MESSAGES", "LANGUAGE", "LANG")
                   if environment.get(key)), "en")
    return "zh-CN" if locale.lower().startswith("zh") else "en"


language = preferred_language()


def tr(zh, en):
    return zh if language == "zh-CN" else en


def player_environment():
    # Moonlight's own dialog follows the locale of its child process.
    locale = "zh_CN.UTF-8" if language == "zh-CN" else "C.UTF-8"
    return {**PLAYER_ENV, "LC_ALL": locale, "LANGUAGE": "zh_CN" if language == "zh-CN" else "en"}


def state_label(state):
    labels = {
        "unpaired": ("未配对", "Not paired"),
        "waiting_host": ("等待 Windows 主机", "Waiting for Windows"),
        "video_pairing": ("正在配对视频", "Pairing video"),
        "starting": ("正在连接", "Connecting"),
        "rendering_unverified": ("已开始解码，待确认画面", "Decoding, picture not yet confirmed"),
        "streaming": ("已连接", "Connected"),
        "paused": ("已暂停", "Paused"),
    }
    return tr(*labels.get(state, ("状态未知", "Unknown state")))


def error_label(error):
    labels = {
        "DISPLAY_CHANGED": ("显示器已变化，请重新选择档位。", "The display changed. Select a mode again."),
        "OUTPUT_MODE_FAILED": ("无法切换到所选显示模式。", "Could not apply the selected display mode."),
        "PLAYER_START_FAILED": ("无法启动 Moonlight。", "Could not start Moonlight."),
        "PLAYER_EXIT": ("Moonlight 提前退出。", "Moonlight exited early."),
        "FIRST_FRAME_TIMEOUT": ("等待视频帧超时。", "Timed out waiting for video frames."),
        "SAVE_FAILED": ("无法保存接收端设置。", "Could not save receiver settings."),
        "VIDEO_PAIR_REQUIRED": ("需要先在 Windows 完成视频配对。", "Complete video pairing on Windows first."),
        "HOST_DISPLAY_ASLEEP": ("显示器正随 Windows 待机。", "Displays are following Windows standby."),
        "DISPLAY_WAKE_FAILED": ("无法唤醒显示器，请检查电源与连线。", "Could not wake the display. Check power and cabling."),
        "MULTI_DISPLAY_NEEDS_MAPPING": ("已检测到多台显示器，请通过屏桥逐屏连接。", "Multiple displays detected. Connect per display from ScreenBridge."),
        "POWER_UNAVAILABLE": ("当前显示连接不支持自动待机控制。", "Automatic display standby control is unavailable."),
        "INVALID_VIDEO_PORT": ("不支持所选的串流端口。", "The requested streaming port is not supported."),
    }
    if not error:
        return ""
    return tr(*labels.get(error, (f"接收端错误（{error}）。", f"Receiver error ({error}).")))


def write_text_atomic(path, content):
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent,
                                         prefix=f".{path.name}-", delete=False) as output:
            temporary = Path(output.name)
            output.write(content)
            output.flush()
            os.fsync(output.fileno())
        temporary.replace(path)
        temporary = None
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def checked_output(args, timeout=8, env=None):
    return subprocess.run(args, check=True, capture_output=True, text=True,
                          errors="replace", timeout=timeout, env=env).stdout


def read_displays(text):
    outputs = {}
    current = None
    for line in text.splitlines():
        connector = re.match(r"^(\S+)\s+(connected|disconnected)\b(.*)$", line)
        if connector:
            name, state, details = connector.groups()
            current = None
            if state == "connected":
                current = {"active": bool(re.search(r"\b\d+x\d+[+-]\d+[+-]\d+", details)),
                           "modes": {}}
                outputs[name] = current
            continue
        mode = re.match(r"^\s+(\d+x\d+)\s+(.+)$", line)
        if current is not None and mode:
            rates = []
            for token in mode[2].split():
                rate = re.fullmatch(r"(\d+\.\d+)([+*]*)", token)
                if rate:
                    rates.append((rate[1], "*" in rate[2]))
            if rates:
                current["modes"].setdefault(mode[1], []).extend(rates)
    return outputs


def output_snapshot():
    if os.environ.get("XDG_SESSION_TYPE") == "wayland" or os.environ.get("WAYLAND_DISPLAY"):
        raise ValueError(tr("当前会话是 Wayland。请进入 Wyse 接收端的 Xorg 会话后再连接。",
                            "This is a Wayland session. Open the Wyse Xorg session before connecting."))
    outputs = read_displays(checked_output(["xrandr", "--query"], env={**os.environ, "LC_ALL": "C"}))
    active = [name for name, display in outputs.items() if display["active"]]
    if len(active) == 1:
        name = active[0]
    elif not active and len(outputs) == 1:
        name = next(iter(outputs))
    else:
        raise ValueError(tr("请连接一块显示器，或断开多余的显示器。", "Connect one display, or disconnect the extra displays."))
    return name, outputs[name]["modes"]


def matching_rate(rates, target):
    matching = [rate for rate, _ in rates if abs(float(rate) - target) <= 0.2]
    return min(matching, key=lambda rate: abs(float(rate) - target), default=None)


def available_profiles(modes):
    choices = []
    for profile in PROFILES:
        size, fps = profile.split("@")
        if matching_rate(modes.get(size, []), int(fps)):
            choices.append(profile)
    return choices


def diagnostics():
    ip_text = checked_output(["ip", "-brief", "-4", "addr", "show", "up"])
    print("== IPv4 ==\n" + ip_text.rstrip())
    print("\n== Xorg output ==", flush=True)
    if os.getenv("DISPLAY"):
        try:
            print(checked_output(["xrandr", "--query"]))
        except (OSError, subprocess.SubprocessError) as exc:
            print(f"xrandr failed: {exc}")
    else:
        print("DISPLAY is unset; run from the Wyse desktop to check the current mode.")
    print("\n== EDID ==", flush=True)
    for path in sorted(Path("/sys/class/drm").glob("card*-*/edid")):
        try:
            if path.read_bytes():
                print(f"{path.parent.name}:", flush=True)
                subprocess.run(["edid-decode", str(path)], check=False, timeout=8)
        except OSError as exc:
            print(f"{path.parent.name}: {exc}")
    print("\n== Control agent & DPMS ==", flush=True)
    local_file = STATE.parent / "local.json"
    if local_file.is_file():
        try:
            info = json.loads(local_file.read_text(encoding="utf-8"))
            print(f"state={info.get('state')} paired={info.get('paired')} power={info.get('power_state')} "
                  f"layout={info.get('layout')} outputs={len(info.get('outputs') or [])} last_error={info.get('last_error') or 'none'}")
        except (OSError, ValueError) as exc:
            print(f"local.json unreadable: {exc}")
    else:
        print("local.json not found (agent may not be running).")
    if os.getenv("DISPLAY"):
        xset_res = subprocess.run(["xset", "q"], env={**os.environ, "LC_ALL": "C"}, capture_output=True, text=True, errors="replace", timeout=4)
        for line in xset_res.stdout.splitlines():
            if any(k in line for k in ("DPMS", "Monitor is", "Standby:")):
                print(line.strip())
    bundled = Path("/usr/lib/screenbridge/moonlight-output")
    print(f"bundled_player={bundled} exists={bundled.is_file()}")
    player_log = DATA / "player.log"
    if player_log.is_file():
        tail = player_log.read_text(encoding="utf-8", errors="replace").splitlines()[-20:]
        if tail:
            print("\n== Recent player log ==")
            print("\n".join(tail))
    print("\n== Intel i965 VA-API ==", flush=True)
    nodes = sorted(Path("/dev/dri").glob("renderD*"))
    if not nodes:
        print("No DRM render nodes found.")
        return 1
    ok = False
    for node in nodes:
        result = subprocess.run(["vainfo", "--display", "drm", "--device", str(node)],
                                env=LIBVA_ENV, capture_output=True, text=True, errors="replace", timeout=8)
        print(f"{node}:\n{result.stderr}{result.stdout}")
        ok |= result.returncode == 0 and bool(re.search(r"VAProfileH264\w+\s*:\s*VAEntrypointVLD", result.stdout))
    return 0 if ok else 1


def copy_verified(source, destination):
    digest = hashlib.sha256()
    length = 0
    with destination.open("xb") as target:
        while block := source.read(1024 * 1024):
            length += len(block)
            if length > IMAGE_SIZE:
                raise ValueError(tr("Moonlight 下载文件大小超出预期。", "The Moonlight download exceeds the expected size."))
            digest.update(block)
            target.write(block)
    if length != IMAGE_SIZE or digest.hexdigest() != SHA256:
        raise ValueError(tr("Moonlight 文件校验失败。请重新下载官方发布文件。", "Moonlight verification failed. Download the official release again."))


def prepare_player(local=None):
    if PLAYER.is_file() and os.access(PLAYER, os.X_OK):
        return PLAYER
    DATA.mkdir(parents=True, exist_ok=True, mode=0o700)
    with tempfile.TemporaryDirectory(prefix=".moonlight-", dir=DATA) as folder:
        work = Path(folder)
        image = work / IMAGE
        if local:
            with Path(local).open("rb") as source:
                copy_verified(source, image)
        else:
            req = Request(URL, headers={"User-Agent": "Wyse-3040-Receiver/0.1"})
            with urlopen(req, timeout=25) as source:
                copy_verified(source, image)
        image.chmod(0o700)
        log = work / "extract.log"
        with log.open("wb") as output:
            result = subprocess.run([str(image), "--appimage-extract"], cwd=work, stdout=output,
                                    stderr=subprocess.STDOUT, timeout=180, check=False)
        if result.returncode:
            tail = log.read_bytes()[-2000:].decode("utf-8", errors="replace")
            raise ValueError(tr(f"Moonlight 解包失败（{result.returncode}）。", f"Moonlight extraction failed ({result.returncode}).") + "\n" + tail)
        extracted = work / "squashfs-root"
        if not (extracted / "AppRun").is_file() or not os.access(extracted / "AppRun", os.X_OK):
            raise ValueError(tr("Moonlight 解包结果缺少可执行的 AppRun。", "The extracted Moonlight build has no executable AppRun."))
        try:
            extracted.rename(PLAYER.parent)
        except OSError:
            if not PLAYER.is_file() or not os.access(PLAYER, os.X_OK):
                raise
    return PLAYER


def read_settings():
    try:
        values = json.loads(STATE.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    return values if isinstance(values, dict) else {}


def write_settings(values):
    STATE.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=STATE.parent,
                                     prefix=".settings-", delete=False) as output:
        temporary = Path(output.name)
        try:
            json.dump(values, output, ensure_ascii=False)
            output.flush()
            os.fsync(output.fileno())
            temporary.replace(STATE)
        finally:
            temporary.unlink(missing_ok=True)


def stream_arguments(host, app, profile):
    mode, fps = profile.split("@")
    return ["stream", host, app, "--resolution", mode, "--fps", fps,
            "--bitrate", str(PROFILES[profile]), "--video-codec", "H.264",
            "--video-decoder", "hardware", "--display-mode", "fullscreen",
            "--capture-system-keys", "never", "--audio-on-host", "--no-game-optimization"]


def show_standby(fullscreen):
    import tkinter as tk
    from tkinter import ttk

    global language
    root = tk.Tk()
    root.title(tr("屏桥 · 接收端", "ScreenBridge Receiver"))
    root.configure(bg="#0a1425", cursor="none" if fullscreen else "")
    root.geometry("960x600")
    root.attributes("-fullscreen", fullscreen)
    canvas = tk.Canvas(root, background="#0a1425", highlightthickness=0)
    canvas.pack(fill="both", expand=True)

    style = ttk.Style(root)
    style.theme_use("clam")
    style.configure("Bridge.TCombobox", fieldbackground="#182b44", background="#182b44", foreground="#e1efff",
                    arrowcolor="#a9c4df", lightcolor="#34516d", darkcolor="#182b44", bordercolor="#34516d")
    style.map("Bridge.TCombobox", fieldbackground=[("readonly", "#182b44")], foreground=[("readonly", "#e1efff")])
    root.option_add("*TCombobox*Listbox.background", "#182b44")
    root.option_add("*TCombobox*Listbox.foreground", "#e1efff")
    selector = ttk.Combobox(canvas, style="Bridge.TCombobox", values=tuple(LANGUAGES), state="readonly", width=12, cursor="arrow")
    selector.set(next(label for label, code in LANGUAGES.items() if code == language))
    language_item = canvas.create_window(0, 0, window=selector, anchor="ne", tags="controls")

    snapshot = {}
    signature = None
    last_frame = None
    addresses = []
    next_network_check = 0.0
    standby_file = STATE.with_name("local.json")
    hidden = False
    extra_windows = {}
    font_family = "Noto Sans CJK SC"
    accent = "#76ead4"
    muted = "#a4b9d3"

    def primary_connector():
        return next((output["connector"] for output in snapshot.get("displays", [])
                     if output.get("active") and output.get("primary")), None) or (snapshot.get("display") or {}).get("connector")

    def secondary_panels(countdown, playing):
        outputs = [output for output in snapshot.get("displays", []) if output.get("active")]
        primary = primary_connector()
        secondaries = {output["connector"]: output for output in outputs if primary and output["connector"] != primary}
        display_numbers = {name: number for number, name in enumerate(secondaries, start=2)}
        targets = {name: output for name, output in secondaries.items() if name not in playing}
        for name in extra_windows.keys() - targets.keys():
            popup, _ = extra_windows.pop(name)
            popup.destroy()
        if not fullscreen:
            return

        for name, output in targets.items():
            mode = output.get("current", {})
            width, height = mode.get("width", 0), mode.get("height", 0)
            if not width or not height:
                continue
            if name not in extra_windows:
                popup = tk.Toplevel(root, bg="#0a1425", cursor="none")
                popup.overrideredirect(True)
                panel = tk.Canvas(popup, bg="#0a1425", highlightthickness=0)
                panel.pack(fill="both", expand=True)
                extra_windows[name] = popup, panel
            popup, panel = extra_windows[name]
            geometry = f"{width}x{height}{output['x']:+d}{output['y']:+d}"
            resized = getattr(popup, "placement", None) != geometry
            if resized:
                popup.geometry(geometry)
                popup.placement = geometry
            draw_panel(panel, width, height, resized, countdown, secondary=output, number=output.get("number") or display_numbers[name])

    def repaint(_event=None):
        nonlocal last_frame
        width, height = canvas.winfo_width(), canvas.winfo_height()
        sleep_at = snapshot.get("sleep_at") or 0
        seconds = max(0, sleep_at - int(time.time())) if sleep_at else None
        countdown = (seconds // 60, seconds % 60) if seconds is not None else None
        frame = (width, height, snapshot, tuple(addresses), language, countdown)
        if frame == last_frame:
            return
        rebuild_background = last_frame is None or last_frame[:2] != frame[:2]
        last_frame = frame
        if not hidden and width >= 20 and height >= 20:
            draw_panel(canvas, width, height, rebuild_background, countdown)
        playing = {output["connector"] for output in snapshot.get("outputs", [])
                   if output["state"] in ("rendering_unverified", "streaming")}
        if snapshot.get("layout") in ("outputs", "extend", "mirror") or not hidden:
            secondary_panels(countdown, playing)

    def draw_panel(panel, width, height, rebuild_background, countdown, secondary=None, number=1):
        panel.delete("content")
        scale = max(.39, min(width / 1280, height / 720, 2.5))
        left = max(24, (width - 1040 * scale) / 2)
        top = max(10, (height - 720 * scale) / 2)

        def px(x, y):
            return left + x * scale, top + y * scale

        def rect(x, y, w, h, fill, outline="", tag="content"):
            panel.create_rectangle(*px(x, y), *px(x + w, y + h), fill=fill, outline=outline,
                                   width=max(1, round(scale)), tags=tag)

        def text(x, y, value, size, color="#eef5ff", weight="normal", mono=False, anchor="nw", wrap=None):
            family = "DejaVu Sans Mono" if mono else font_family
            panel.create_text(*px(x, y), text=value, fill=color, anchor=anchor, font=(family, -max(9, round(size * scale)), weight),
                              width=round(wrap * scale) if wrap else 0, tags="content")

        if rebuild_background:
            panel.delete("background")
            for row in range(64):
                color = f"#{11-row*4//64:02x}{27-row*11//64:02x}{48-row*18//64:02x}"
                panel.create_rectangle(0, height*row//64, width, height*(row+1)//64+1, fill=color, outline="", tags="background")
            for offset, color in ((0, "#1b3653"), (28, "#182f49"), (57, "#152a42")):
                rect(792 - offset, 174 - offset, 261 + 2 * offset, 192 + 2 * offset, "", color, "background")
            rect(783, 218, 156, 106, "#10243b", "#284a65", "background")
            rect(857, 188, 156, 106, "#11283e", "#3c657c", "background")
            rect(882, 312, 101, 2, "#41677d", tag="background")
            panel.tag_lower("background")

        rect(0, 54, 33, 25, "#102f41", accent)
        rect(12, 45, 33, 25, "#142d43", accent)
        rect(23, 77, 21, 2, accent)
        text(62, 42, tr("屏桥", "ScreenBridge"), 34, weight="bold")
        text(62, 84, tr("ScreenBridge  /  接收端", "LAN DISPLAY RECEIVER"), 16, muted)
        if secondary:
            text(1040, 58, tr(f"显示器 {number}", f"DISPLAY {number}"), 17, muted, anchor="ne")
        else:
            panel.coords(language_item, *px(1040, 57))
            primary = next((output for output in snapshot.get("displays", []) if output["connector"] == primary_connector()), {})
            if number := primary.get("number"):
                text(1040, 101, tr(f"显示器 {number}", f"DISPLAY {number}"), 17, muted, anchor="ne")

        state = snapshot.get("state", "")
        paired = bool(snapshot.get("paired"))
        issue = snapshot.get("last_error")
        connector = secondary["connector"] if secondary else primary_connector()
        session = next((output for output in snapshot.get("outputs", []) if output["connector"] == connector), None)
        if session:
            state = session["state"]
            issue = session.get("last_error")
        if not state:
            title, badge = tr("正在启动", "Starting up"), tr("接收服务", "Receiver service")
        elif not paired:
            title, badge = tr("配对接收端", "Pair this receiver"), tr("首次连接", "First connection")
        elif state == "video_pairing":
            title, badge = tr("正在配对视频", "Pairing video"), tr("已配对", "Paired")
        elif state == "starting":
            title, badge = tr("正在恢复画面", "Restoring display"), tr("正在连接", "Connecting")
        elif state == "paused":
            title, badge = tr("连接已暂停", "Connection paused"), tr("已配对", "Paired")
        else:
            title, badge = tr("等待 Windows 连接", "Ready to connect"), tr("已配对", "Paired")
        rect(0, 207, 7, 7, accent)
        text(18, 195, badge, 19, accent, "bold")
        text(0, 230, title, 50, weight="bold", wrap=760)
        hint = error_label(issue) if issue else tr("在 Windows 的屏桥窗口发起连接。", "Connect from the ScreenBridge window on Windows.")
        if not paired and state:
            hint = tr("在 Windows 输入下方连接码，并核对设备指纹。", "Enter the code below in ScreenBridge on Windows and verify the fingerprint.")
        text(0, 312, hint, 21, "#ffcf9e" if issue else muted, wrap=1000)

        rect(0, 384, 510, 197, "#112239", "#25415b")
        text(24, 402, tr("接收端 IP", "Receiver IP"), 17, muted)
        text(24, 432, addresses[0] if addresses else tr("等待网络", "Waiting for network"), 44 if addresses else 28, weight="bold", mono=bool(addresses))
        if len(addresses) > 1:
            text(24, 503, "  ·  ".join(addresses[1:3]), 17, muted, mono=True, wrap=455)

        rect(532, 384, 508, 197, "#112239", "#25415b")
        if not paired:
            pin = snapshot.get("pin")
            key = snapshot.get("fingerprint", "").upper()
            text(556, 398, tr("6 位配对码", "Six-digit pairing code"), 17, muted)
            text(556, 421, pin or "—", 38, accent, "bold", mono=True)
            text(556, 475, tr("设备指纹", "Device fingerprint"), 16, muted)
            groups = [key[i:i + 8] for i in range(0, len(key), 8)]
            text(556, 504, "\n".join("  ".join(groups[i:i + 4]) for i in range(0, len(groups), 4)) or "—", 17, mono=True)
        elif secondary:
            mode = secondary["current"]
            text(556, 402, tr("本屏分辨率", "This display"), 17, muted)
            text(556, 438, f"{mode['width']} × {mode['height']}", 38, weight="bold")
            label = secondary["connector"]
            if mode.get("rate"):
                label += f"  ·  {mode['rate']:g} Hz"
            text(556, 502, label, 21, muted)
        else:
            outputs = snapshot.get("displays") or [snapshot.get("display") or {}]
            text(556, 402, tr("本地显示器", "Local displays"), 17, muted)
            details = []
            for output in outputs:
                mode = output.get("current") or {}
                if output.get("connector") and mode.get("width") and mode.get("rate"):
                    details.append(f"{output['connector']}   {mode['width']} × {mode['height']}   ·   {mode['rate']:g} Hz")
            visible_details = details[:3]
            if len(details) > 3:
                more = len(details) - 3
                visible_details.append(tr(f"另有 {more} 块显示器", f"{more} more display(s)"))
            text(556, 449, "\n".join(visible_details) or tr("等待检测", "Waiting for a display"), 24 if len(details) <= 1 else 19, wrap=455)

        if countdown:
            timer = f"{countdown[0]}:{countdown[1]:02d}"
            footer = tr(f"{timer} 后熄屏 · 从 Windows 连接时自动唤醒", f"Screen sleeps in {timer} · Connect from Windows to wake it")
        elif snapshot.get("power_state") == "unsupported":
            footer = tr("此显示连接不支持自动熄屏", "Automatic standby is unavailable on this display connection")
        elif not paired and state:
            footer = tr("首次配对完成前，屏幕保持亮起", "The screen stays on until the first pairing is complete")
        else:
            footer = ""
        rect(0, 624, 1040, 1, "#27425d")
        text(0, 647, footer, 17, muted, wrap=850)
        text(1040, 647, "Wyse 3040", 17, muted, anchor="ne")
        if not secondary:
            panel.tag_raise("controls")

    def change_language(_event):
        global language
        language = LANGUAGES[selector.get()]
        try:
            write_text_atomic(LANGUAGE_FILE, language + "\n")
        except OSError as exc:
            print(f"ScreenBridge: {exc}", file=sys.stderr)
        root.title(tr("屏桥 · 接收端", "ScreenBridge Receiver"))
        repaint()

    def refresh():
        nonlocal snapshot, signature, hidden, addresses, next_network_check, last_frame
        try:
            st = standby_file.stat()
            changed = (st.st_mtime_ns, st.st_ino, st.st_size)
            if changed != signature:
                snapshot = json.loads(standby_file.read_text(encoding="utf-8"))
                signature = changed
        except (OSError, ValueError):
            snapshot, signature = {}, None
        active_states = ("starting", "rendering_unverified", "streaming")
        streaming = snapshot.get("state") in active_states
        if snapshot.get("layout") == "outputs":
            primary = primary_connector()
            streaming = any(output["connector"] == primary and output["state"] in ("rendering_unverified", "streaming")
                            for output in snapshot.get("outputs", []))
        if streaming and not hidden:
            if snapshot.get("layout") not in ("outputs", "extend", "mirror"):
                for popup, _ in extra_windows.values():
                    popup.destroy()
                extra_windows.clear()
            root.withdraw()
            hidden = True
        elif hidden and not streaming:
            root.deiconify()
            root.lift()
            hidden = False
            last_frame = None
        if snapshot.get("power_state") != "standby":
            now = time.monotonic()
            if now >= next_network_check:
                try:
                    data = json.loads(checked_output(["ip", "-j", "-4", "address", "show", "up"], timeout=1))
                    addresses = list(dict.fromkeys(info["local"] for link in data for info in link.get("addr_info", [])
                                                   if info.get("scope") == "global" and info.get("local")))
                except (OSError, ValueError, subprocess.SubprocessError):
                    addresses = []
                next_network_check = now + 5
            repaint()
        root.after(400, refresh)

    selector.bind("<<ComboboxSelected>>", change_language)
    canvas.bind("<Configure>", repaint)
    refresh()
    root.mainloop()


def show_panel(fullscreen, controller=False):
    if controller:
        return show_standby(fullscreen)
    import tkinter as tk
    from tkinter import messagebox, ttk

    def disable_blanking():
        for command in (["xset", "s", "off"], ["xset", "-dpms"], ["xset", "s", "noblank"]):
            subprocess.run(command, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)

    def refresh(schedule=True):
        try:
            addresses = checked_output(["ip", "-brief", "-4", "addr", "show", "up"])
            links = [f"{columns[0]}  {columns[2].split('/')[0]}"
                     for line in addresses.splitlines()
                     if len(columns := line.split()) >= 3 and columns[0] != "lo"]
            ip_text.set(tr("接收盒 IP   ", "Receiver IP   ") + ("  ·  ".join(links) or tr("等待获取 IP", "Waiting for an IP address")))
        except (OSError, subprocess.SubprocessError):
            ip_text.set(tr("接收盒 IP   读取失败", "Receiver IP   Unavailable"))
        if process is None and not busy:
            try:
                local_status = json.loads((STATE.parent / "local.json").read_text(encoding="utf-8"))
                controlled = bool(local_status.get("paired"))
                external_player = local_status.get("state") in ("video_pairing", "starting", "rendering_unverified", "streaming")
                state = local_status.get("state", "")
                key = local_status.get("fingerprint", "")
                grouped = " ".join(key[i:i+8] for i in range(0, len(key), 8))
                pin = local_status.get("pin", "")
                if controlled:
                    pairing_text.set(tr("控制通道已配对 · ", "Receiver paired · ") + state_label(state)
                                     + ("\n" + error_label(local_status["last_error"]) if local_status.get("last_error") else ""))
                elif pin:
                    pairing_text.set(tr(f"Windows 控制配对码：{pin}\n完整设备指纹：{grouped}",
                                        f"Windows pairing code: {pin}\nFull device fingerprint: {grouped}"))
                else:
                    pairing_text.set(tr("等待下一次控制配对窗口。", "Waiting for a new pairing code."))
                for button in buttons:
                    button.configure(state="disabled" if controller or controlled or external_player else "normal")
                if external_player:
                    root.withdraw()
                else:
                    root.deiconify()
            except (OSError, ValueError):
                pairing_text.set(tr("正在等待接收服务启动…", "Waiting for the receiver service…") if controller
                                 else tr("本地测试模式", "Local test mode"))
            try:
                name, modes = output_snapshot()
                choices = available_profiles(modes)
                current = next((f"{mode}@{rate}" for mode, rates in modes.items()
                                for rate, selected in rates if selected), tr("尚未启用", "Inactive"))
                screen_text.set(tr(f"本地输出   {name}   {current}", f"Display output   {name}   {current}"))
                menu.configure(values=choices)
                if profile.get() not in choices:
                    profile.set(choices[0] if choices else "")
            except (ValueError, OSError, subprocess.SubprocessError) as exc:
                detail = str(exc) if isinstance(exc, ValueError) else tr("等待 Xorg 显示器", "Waiting for an Xorg display")
                screen_text.set(tr("本地输出   ", "Display output   ") + detail)
                menu.configure(values=[])
        if schedule:
            root.after(2500, refresh)

    def set_status(zh, en):
        nonlocal status_text
        status_text = (zh, en)
        status.set(tr(zh, en))

    def choose_language(_event):
        global language
        language = LANGUAGES[language_menu.get()]
        try:
            write_text_atomic(LANGUAGE_FILE, language + "\n")
        except OSError:
            set_status("无法保存语言设置。", "Could not save the language preference.")
        apply_language()

    def apply_language():
        root.title(tr("屏桥 · 接收端", "ScreenBridge Receiver"))
        for widget, zh, en in translated_widgets:
            widget.configure(text=tr(zh, en))
        status.set(tr(*status_text))
        refresh(schedule=False)

    def set_busy(value):
        nonlocal busy
        busy = value
        for button in buttons:
            button.configure(state="disabled" if value else "normal")

    def run_job(label, job, on_done):
        from queue import Empty, Queue

        def run():
            try:
                result.put((True, job()))
            except Exception as exc:
                result.put((False, str(exc)))

        def check():
            try:
                success, value = result.get_nowait()
            except Empty:
                root.after(150, check)
                return
            set_busy(False)
            if success:
                on_done(value)
            else:
                set_status("操作失败", "Operation failed")
                messagebox.showerror(tr("Wyse 接收端", "Wyse receiver"), str(value), parent=root)

        result = Queue()
        set_status(*label)
        set_busy(True)
        threading.Thread(target=run, daemon=True).start()
        root.after(150, check)

    def launch(action):
        host_name, app_name, chosen = host.get().strip(), app.get().strip(), profile.get()
        if action != "gui" and not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.-]{0,252}", host_name):
            messagebox.showerror(tr("Wyse 接收端", "Wyse receiver"), tr("请输入 Windows 主机的 IPv4 地址或主机名。", "Enter the Windows host IPv4 address or hostname."), parent=root)
            return
        if action == "stream" and (chosen not in PROFILES or not app_name or app_name.startswith("-")):
            messagebox.showerror(tr("Wyse 接收端", "Wyse receiver"), tr("请选择可用档位并填写 Sunshine 应用名称。", "Choose an available display mode and enter the Sunshine app name."), parent=root)
            return

        def start(player):
            nonlocal process
            previous = None
            try:
                args = []
                if action == "pair":
                    args = ["pair", host_name]
                if action == "stream":
                    name, modes = output_snapshot()
                    size, fps = chosen.split("@")
                    rate = matching_rate(modes.get(size, []), int(fps))
                    if not rate:
                        raise ValueError(tr("当前显示器不支持所选模式。", "This display does not support the selected mode."))
                    previous = next(((name, mode, value) for mode, rates in modes.items()
                                     for value, selected in rates if selected), None)
                    checked_output(["xrandr", "--output", name, "--mode", size, "--rate", rate])
                    actual_name, actual = output_snapshot()
                    if actual_name != name or not any(selected and abs(float(value) - int(fps)) <= 0.2
                                                      for value, selected in actual.get(size, [])):
                        raise ValueError(tr("Xorg 未切换到所选模式，请检查显示器或转接器。", "Xorg did not apply this mode. Check the display or adapter."))
                    args = stream_arguments(host_name, app_name, chosen)
                write_settings({"host": host_name, "app": app_name, "profile": chosen})
                log = DATA / "moonlight.log"
                with log.open("wb") as log_file:
                    process = subprocess.Popen([str(player), *args], env=player_environment(), stdout=log_file,
                                               stderr=subprocess.STDOUT, cwd=player.parent)
                root.withdraw()
                root.after(250, check_player)
            except (OSError, ValueError, subprocess.SubprocessError) as exc:
                if previous:
                    name, mode, rate = previous
                    try:
                        checked_output(["xrandr", "--output", name, "--mode", mode, "--rate", rate])
                    except (OSError, subprocess.SubprocessError):
                        pass
                set_status("启动失败", "Could not start Moonlight")
                messagebox.showerror(tr("Wyse 接收端", "Wyse receiver"), str(exc), parent=root)

        run_job(("正在准备 Moonlight，首次使用需要联网下载并校验。",
                 "Preparing Moonlight. First use may need an internet download and verification."), prepare_player, start)

    def check_player():
        nonlocal process
        code = process.poll()
        if code is None:
            root.after(250, check_player)
            return
        process = None
        root.deiconify()
        if code == 0:
            set_status("Moonlight 已退出", "Moonlight closed")
        else:
            set_status(f"Moonlight 已退出（{code}）。请查看串流日志。", f"Moonlight exited ({code}). Check the stream log.")

    def close():
        if not busy and process is None:
            root.destroy()

    def show_log():
        log = DATA / "moonlight.log"
        if not log.exists():
            messagebox.showinfo(tr("串流日志", "Stream log"), tr("请先启动一次 Moonlight。", "Start Moonlight first."), parent=root)
            return
        window = tk.Toplevel(root)
        window.title(tr("Moonlight 最近日志", "Recent Moonlight log"))
        view = tk.Text(window, width=92, height=23)
        view.pack(fill="both", expand=True)
        with log.open("rb") as source:
            source.seek(max(log.stat().st_size - 16000, 0))
            view.insert("1.0", source.read().decode("utf-8", errors="replace"))
        view.configure(state="disabled")

    root = tk.Tk()
    root.geometry("740x465")
    root.option_add("*Font", "Sans 11")
    root.attributes("-fullscreen", fullscreen)
    root.protocol("WM_DELETE_WINDOW", close)
    base = ttk.Frame(root, padding=24)
    base.pack(expand=True)
    settings = read_settings()
    process = None
    busy = False
    host = tk.StringVar(value=settings.get("host", ""))
    app = tk.StringVar(value=settings.get("app", "Desktop"))
    profile = tk.StringVar(value=settings.get("profile", "1920x1080@60"))
    status = tk.StringVar()
    status_text = ("先在 Sunshine 中把采集目标设为虚拟副屏。", "Select the virtual secondary display as the capture target in Sunshine.")
    ip_text, screen_text, pairing_text = tk.StringVar(), tk.StringVar(), tk.StringVar()
    translated_widgets = []

    def translated(widget, zh, en):
        translated_widgets.append((widget, zh, en))
        return widget

    translated(ttk.Label(base, font=("Sans", 20, "bold")), "屏桥 · 接收端", "ScreenBridge Receiver").grid(row=0, columnspan=2, sticky="w", pady=(0, 12))
    ttk.Label(base, textvariable=ip_text).grid(row=1, columnspan=2, sticky="w")
    ttk.Label(base, textvariable=screen_text).grid(row=2, columnspan=2, sticky="w", pady=(2, 12))
    translated(ttk.Label(base), "Windows 主机地址", "Windows host address").grid(row=3, column=0, sticky="w", padx=(0, 12))
    ttk.Entry(base, textvariable=host, width=31).grid(row=3, column=1, sticky="ew")
    translated(ttk.Label(base), "Sunshine 应用", "Sunshine app").grid(row=4, column=0, sticky="w")
    ttk.Entry(base, textvariable=app, width=31).grid(row=4, column=1, sticky="ew")
    translated(ttk.Label(base), "测试档位", "Test mode").grid(row=5, column=0, sticky="w")
    menu = ttk.Combobox(base, textvariable=profile, state="readonly", width=29)
    menu.grid(row=5, column=1, sticky="ew")
    actions = ttk.Frame(base)
    actions.grid(row=6, columnspan=2, sticky="w", pady=(12, 10))
    buttons = []
    for zh, en, action in (("开始配对", "Start pairing", "pair"), ("连接扩展屏", "Connect display", "stream"), ("打开 Moonlight", "Open Moonlight", "gui")):
        button = translated(ttk.Button(actions, command=lambda value=action: launch(value)), zh, en)
        button.pack(side="left", padx=(0, 6))
        buttons.append(button)
    translated(ttk.Button(actions, command=show_log), "日志", "Logs").pack(side="left", padx=(0, 6))
    translated(ttk.Button(actions, command=close), "退出", "Exit").pack(side="left")
    ttk.Label(base, textvariable=status, wraplength=560).grid(row=7, columnspan=2, sticky="w")
    translated(ttk.Label(base, wraplength=560), "配对 PIN 由 Moonlight 显示。退出串流可按 Ctrl+Alt+Shift+Q。",
               "Moonlight displays the pairing PIN. Press Ctrl+Alt+Shift+Q to exit streaming.").grid(row=8, columnspan=2, sticky="w", pady=(6, 0))
    ttk.Label(base, textvariable=pairing_text, wraplength=560).grid(row=9, columnspan=2, sticky="w", pady=(12, 0))
    translated(ttk.Label(base), "界面语言", "Language").grid(row=10, column=0, sticky="w", pady=(12, 0))
    language_menu = ttk.Combobox(base, state="readonly", values=tuple(LANGUAGES), width=18)
    language_menu.set(next(label for label, code in LANGUAGES.items() if code == language))
    language_menu.grid(row=10, column=1, sticky="w", pady=(12, 0))
    language_menu.bind("<<ComboboxSelected>>", choose_language)
    if fullscreen:
        disable_blanking()
    apply_language()
    root.after(2500, refresh)
    root.mainloop()


def main():
    parser = argparse.ArgumentParser(description="ScreenBridge receiver for Debian 13")
    modes = parser.add_subparsers(dest="mode")
    panel = modes.add_parser("panel", help="open the receiver panel")
    panel.add_argument("--fullscreen", action="store_true")
    panel.add_argument("--controller", action="store_true", help="wait for commands from the Windows host")
    modes.add_parser("diagnose", help="show Xorg output, EDID and i965 status")
    fetch = modes.add_parser("fetch", help="prepare the pinned official Moonlight build")
    fetch.add_argument("--from-file", type=Path, help="verify and use a downloaded official AppImage")
    args = parser.parse_args()
    if os.geteuid() == 0:
        parser.error("Run the receiver as a regular desktop user, without sudo.")
    if args.mode == "fetch":
        print(prepare_player(args.from_file))
    elif args.mode == "diagnose":
        return diagnostics()
    else:
        show_panel(getattr(args, "fullscreen", False), getattr(args, "controller", False))
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, subprocess.SubprocessError) as exc:
        print(f"wyse-receiver: {exc}", file=sys.stderr)
        sys.exit(1)
