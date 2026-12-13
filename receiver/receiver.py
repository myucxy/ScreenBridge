#!/usr/bin/python3
"""ScreenBridge receiver for Debian 13 (tested and adapted on Dell Wyse 3040)."""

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
def _has_state_files(directory: Path) -> bool:
    for name in ("agent.json", "tls.crt", "settings.json", "language"):
        p = directory / name
        if p.is_file() and p.stat().st_size > 0:
            return True
    return False


def _resolve_dirs():
    cfg_root = Path(os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config")
    data_root = Path(os.environ.get("XDG_DATA_HOME") or Path.home() / ".local/share")
    new_cfg = cfg_root / "screenbridge-receiver"
    new_data = data_root / "screenbridge-receiver"
    old_cfg = cfg_root / "wyse-receiver"
    old_data = data_root / "wyse-receiver"
    if _has_state_files(new_cfg):
        return new_data, new_cfg
    if _has_state_files(old_cfg):
        return old_data, old_cfg
    return new_data, new_cfg


def _device_badge():
    for path in (Path("/sys/class/dmi/id/product_name"), Path("/sys/class/dmi/id/board_name")):
        try:
            name = path.read_text(encoding="utf-8", errors="ignore").strip()
            if name and name.lower() not in ("to be filled by o.e.m.", "default string"):
                return f"Debian · {name[:28]}"
        except OSError:
            pass
    return "Debian"


def debian_version_label(version):
    label = str(version or "").strip().lstrip("vV")
    if not label:
        return ""
    label = re.sub(r"^(\d+\.\d+\.\d+)\.(rc\.\d+)(-\d+)$", r"\1~\2\3", label)
    label = label.replace(".dev", "~dev")
    upstream, sep, revision = label.rpartition("-")
    if sep and revision.isascii() and revision.isdecimal():
        package_revision = f" · r{revision}" if int(revision) > 1 else ""
        return f"v{upstream.replace('~', '-')}{package_revision}"
    return f"v{label.replace('~', '-')}"


DATA, _STATE_DIR = _resolve_dirs()
STATE = _STATE_DIR / "settings.json"
LANGUAGE_FILE = STATE.with_name("language")
PLAYER = DATA / f"moonlight-{VERSION}" / "AppRun"
LIBVA_ENV = {**os.environ}
if "LIBVA_DRIVER_NAME" not in LIBVA_ENV and "wyse 3040" in _device_badge().lower():
    LIBVA_ENV["LIBVA_DRIVER_NAME"] = "i965"
# Disable Mesa Zink fallback on CherryView/i965 while allowing generic VA-API on modern Debian GPUs.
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
        "CAST_IN_USE": ("该显示器正在进行 AirPlay 或 DLNA 投屏。", "This display is busy with an AirPlay or DLNA cast."),
        "OUTPUT_IN_USE": ("该显示器正被另一台电脑使用中。", "This display is in use by another computer."),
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
        raise ValueError(tr("当前会话是 Wayland。请进入 Debian 接收端的 Xorg 会话后再连接。",
                            "This is a Wayland session. Open the ScreenBridge Xorg session before connecting."))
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
        print("DISPLAY is unset; run from the Xorg desktop session to check the current mode.")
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
    preserved = Path("/usr/local/lib/screenbridge/moonlight-output")
    print(f"bundled_player={bundled} exists={bundled.is_file()} preserved={preserved.is_file()}")
    last_upd = Path("/var/lib/screenbridge/status/last-update.json")
    if last_upd.is_file():
        print(f"last_update={last_upd.read_text(encoding='utf-8', errors='replace').strip()}")
    player_log = DATA / "player.log"
    if player_log.is_file():
        tail = player_log.read_text(encoding="utf-8", errors="replace").splitlines()[-20:]
        if tail:
            print("\n== Recent player log ==")
            print("\n".join(tail))
    print("\n== VA-API Hardware Decode ==", flush=True)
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
            req = Request(URL, headers={"User-Agent": "ScreenBridge-Receiver/0.3"})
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
    if fullscreen:
        # Openbox may choose the monitor under the pointer for a fullscreen request.
        root.overrideredirect(True)
    root.geometry("960x600+0+0" if fullscreen else "960x600")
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
    if fullscreen:
        selector.bind("<Button-1>", lambda _event: selector.focus_force(), add="+")
    language_item = canvas.create_window(0, 0, window=selector, anchor="ne", tags="controls")

    snapshot = {}
    signature = None
    last_frame = None
    addresses = []
    next_network_check = 0.0
    standby_file = STATE.with_name("local.json")
    local_cmd_dir = STATE.with_name("local-cmds")
    hidden = False
    extra_windows = {}
    power_osd_window = None
    font_family = "Noto Sans CJK SC"
    accent = "#76ead4"
    muted = "#a4b9d3"
    outputs_per_page = 5
    current_update_tag = None

    def send_local_command(payload):
        try:
            local_cmd_dir.mkdir(parents=True, exist_ok=True, mode=0o700)
            target = local_cmd_dir / f"cmd-{time.time_ns()}.json"
            write_text_atomic(target, json.dumps(payload, ensure_ascii=False))
        except OSError as exc:
            print(f"ScreenBridge local command: {exc}", file=sys.stderr)

    def on_update_click(_event=None):
        if current_update_tag:
            send_local_command({"action": "update", "tag": current_update_tag})

    def on_power_opt_click(cmd):
        pm = power_menu_state()
        if not pm:
            return
        gen = int(pm.get("generation") or 0)
        options = pm.get("options") or ["reboot", "poweroff", "cancel"]
        selected = int(pm.get("selected") or 0)
        if cmd == "cancel":
            send_local_command({"action": "power_menu", "command": "cancel", "generation": gen})
            return
        if cmd in options:
            idx = options.index(cmd)
            if idx != selected:
                send_local_command({"action": "power_menu", "command": "select", "index": idx, "generation": gen})
                return
            send_local_command({"action": "power_menu", "command": cmd, "generation": gen})

    canvas.tag_bind("update-btn", "<Button-1>", on_update_click)
    for _opt in ("reboot", "poweroff", "cancel"):
        canvas.tag_bind(f"power-opt-{_opt}", "<Button-1>", lambda _e, cmd=_opt: on_power_opt_click(cmd))

    def current_version_label():
        label = debian_version_label(snapshot.get("current_version"))
        return f"{label} · {_device_badge()}" if label else _device_badge()

    def release_pill_info():
        rel = snapshot.get("receiver_release") if isinstance(snapshot.get("receiver_release"), dict) else None
        if not rel or not rel.get("tag"):
            return None
        tag = str(rel["tag"])
        dl = snapshot.get("receiver_download") if isinstance(snapshot.get("receiver_download"), dict) else {}
        dl_state = dl.get("state") if dl.get("tag") == tag else ""
        if snapshot.get("updating") or dl_state == "applying":
            return tag, tr(f"正在升级至 {tag}…", f"Updating to {tag}…"), "#163b52", accent, False
        if dl_state == "downloading":
            return tag, tr(f"正在下载 {tag}…", f"Downloading {tag}…"), "#163b52", accent, False
        if dl_state == "staged":
            return tag, tr(f"{tag} 已就绪 · 重启后自动升级", f"{tag} ready · installs on reboot"), "#163b52", accent, False
        if dl_state == "failed":
            return tag, tr(f"升级 {tag} 失败 · 点击重试", f"Update {tag} failed · Retry"), "#4a2328", "#ffcf9e", True
        return tag, tr(f"新版本 {tag} · 点击升级", f"Update {tag} · Click to upgrade"), "#123c49", accent, True

    def power_menu_state():
        pm = snapshot.get("power_menu")
        if isinstance(pm, dict) and pm.get("visible"):
            return pm
        return None

    def draw_power_osd_on(panel, width, height, pm):
        panel.delete("power-osd")
        if not pm:
            return
        scale = max(.45, min(width / 1280, height / 720, 2.0))
        box_w, box_h = round(440 * scale), round(310 * scale)
        x0 = (width - box_w) // 2
        y0 = (height - box_h) // 2
        panel.create_rectangle(0, 0, width, height, fill="#040a14", stipple="gray50", outline="", tags="power-osd")
        panel.create_rectangle(x0, y0, x0 + box_w, y0 + box_h, fill="#102238", outline=accent,
                               width=max(2, round(2 * scale)), tags="power-osd")
        expires = pm.get("expires_at") or 0
        rem = max(0, int((expires - time.time() * 1000 + 999) // 1000)) if expires else 5
        title_px = max(14, round(26 * scale))
        sub_px = max(10, round(14 * scale))
        opt_px = max(12, round(20 * scale))
        panel.create_text(x0 + box_w // 2, y0 + round(28 * scale),
                          text=tr("电源选项", "Power Options"), fill="#eef5ff",
                          font=(font_family, -title_px, "bold"), anchor="n", tags="power-osd")
        panel.create_text(x0 + box_w // 2, y0 + round(66 * scale),
                          text=tr(f"单按电源键切换 · 连按两下或长按确认 · {rem} 秒后关闭", f"Tap to switch · Double-tap or hold to confirm · {rem}s"),
                          fill=muted, font=(font_family, -sub_px), anchor="n", tags="power-osd")
        labels = {
            "reboot": tr("重启设备", "Reboot"),
            "poweroff": tr("关闭电源", "Power Off"),
            "cancel": tr("取消", "Cancel"),
        }
        options = pm.get("options") or ["reboot", "poweroff", "cancel"]
        selected = int(pm.get("selected") or 0)
        row_h = round(52 * scale)
        row_gap = round(12 * scale)
        start_y = y0 + round(104 * scale)
        pad_x = round(34 * scale)
        for idx, opt in enumerate(options):
            ry0 = start_y + idx * (row_h + row_gap)
            ry1 = ry0 + row_h
            is_sel = idx == selected
            fill = "#1b4557" if is_sel else "#142942"
            outline = accent if is_sel else "#2b4b69"
            tag_name = f"power-opt-{opt}"
            panel.create_rectangle(x0 + pad_x, ry0, x0 + box_w - pad_x, ry1,
                                   fill=fill, outline=outline, width=max(1, round(2 * scale if is_sel else scale)),
                                   tags=("power-osd", tag_name))
            prefix = "▶  " if is_sel else "    "
            panel.create_text(x0 + pad_x + round(18 * scale), (ry0 + ry1) // 2,
                              text=prefix + labels.get(opt, opt),
                              fill="#ffffff" if is_sel else "#c7dcf2",
                              font=(font_family, -opt_px, "bold" if is_sel else "normal"),
                              anchor="w", tags=("power-osd", tag_name))
        panel.tag_raise("power-osd")

    def sync_floating_power_osd(pm, primary):
        nonlocal power_osd_window
        if not pm or not (hidden or getattr(root, "split_background", False)):
            if power_osd_window is not None:
                try:
                    power_osd_window[0].destroy()
                except tk.TclError:
                    pass
                power_osd_window = None
            return
        if power_osd_window is None:
            win = tk.Toplevel(root, bg="#040a14", cursor="arrow")
            win.overrideredirect(True)
            win.attributes("-topmost", True)
            osd_canvas = tk.Canvas(win, bg="#040a14", highlightthickness=0)
            osd_canvas.pack(fill="both", expand=True)
            for _opt in ("reboot", "poweroff", "cancel"):
                osd_canvas.tag_bind(f"power-opt-{_opt}", "<Button-1>",
                                    lambda _e, cmd=_opt: on_power_opt_click(cmd))
            power_osd_window = (win, osd_canvas)
        win, osd_canvas = power_osd_window
        mode = (primary or {}).get("current") or {"width": 960, "height": 600}
        px0 = (primary or {}).get("x", 0)
        py0 = (primary or {}).get("y", 0)
        w, h = 480, 340
        gx = px0 + max(0, (mode.get("width", 960) - w) // 2)
        gy = py0 + max(0, (mode.get("height", 600) - h) // 2)
        win.geometry(f"{w}x{h}+{gx}+{gy}")
        win.lift()
        draw_power_osd_on(osd_canvas, w, h, pm)

    def active_outputs():
        return [output for output in snapshot.get("displays", []) if output.get("active")
                and (mode := output.get("current", {})).get("width") and mode.get("height")]

    def primary_output(outputs):
        preferred = (snapshot.get("display") or {}).get("connector")
        return (next((output for output in outputs if output.get("primary")), None)
                or next((output for output in outputs if output["connector"] == preferred), None)
                or (outputs[0] if outputs else None))

    def place_window(window, output):
        mode = output["current"]
        placement = f"{mode['width']}x{mode['height']}{output['x']:+d}{output['y']:+d}"
        if getattr(window, "placement", None) == placement:
            return False
        window.geometry(placement)
        window.placement = placement
        return True

    def stack_split_background(window, behind_players):
        # An override-redirect window is outside Openbox's stacking policy. A black
        # parent canvas must stay below its regional players, including on first map.
        if getattr(window, "split_background", False) != behind_players:
            window.split_background = behind_players
            if behind_players:
                window.lower()
            else:
                window.lift()

    def secondary_panels(outputs, primary, countdown, playing, split_playing):
        secondaries = {output["connector"]: output for output in outputs if output is not primary}
        display_numbers = {name: number for number, name in enumerate(secondaries, start=2)}
        targets = {name: output for name, output in secondaries.items() if name not in playing}
        for name in extra_windows.keys() - targets.keys():
            popup, _ = extra_windows.pop(name)
            popup.destroy()
        if not fullscreen:
            return

        for name, output in targets.items():
            mode = output["current"]
            if name not in extra_windows:
                popup = tk.Toplevel(root, bg="#0a1425", cursor="none")
                popup.overrideredirect(True)
                panel = tk.Canvas(popup, bg="#0a1425", highlightthickness=0)
                panel.pack(fill="both", expand=True)
                extra_windows[name] = popup, panel
            popup, panel = extra_windows[name]
            resized = place_window(popup, output)
            draw_panel(panel, mode["width"], mode["height"], resized, countdown,
                       secondary=output, number=output.get("number") or display_numbers[name])
            stack_split_background(popup, name in split_playing)

    def repaint(_event=None):
        nonlocal last_frame
        outputs = active_outputs()
        primary = primary_output(outputs)
        if fullscreen and primary:
            place_window(root, primary)
        width, height = canvas.winfo_width(), canvas.winfo_height()
        sleep_at = snapshot.get("sleep_at") or 0
        seconds = max(0, sleep_at - int(time.time())) if sleep_at else None
        countdown = (seconds // 60, seconds % 60) if seconds is not None else None
        pm = power_menu_state()
        pm_rem = max(0, int(((pm.get("expires_at") or 0) - time.time() * 1000 + 999) // 1000)) if pm else None
        reported = snapshot.get("displays") or [snapshot.get("display") or {}]
        summary = sorted((output for output in reported if output.get("connector")),
                         key=lambda output: (output.get("number") or float("inf"), output["connector"]))
        pages = max(1, (len(summary) + outputs_per_page - 1) // outputs_per_page)
        page = int(time.monotonic() // 7) % pages
        frame = (width, height, snapshot, tuple(addresses), language, countdown, page, pm_rem)
        if frame == last_frame:
            return
        rebuild_background = last_frame is None or last_frame[:2] != frame[:2]
        last_frame = frame
        if not hidden and width >= 20 and height >= 20:
            first = page * outputs_per_page
            draw_panel(canvas, width, height, rebuild_background, countdown, primary=primary,
                       summary=summary[first:first + outputs_per_page], page=(page + 1, pages))
            draw_power_osd_on(canvas, width, height, pm)
        playing = {output["connector"] for output in snapshot.get("outputs", [])
                   if output["state"] in ("rendering_unverified", "streaming")}
        split_parents = set(snapshot.get("split_parents") or [])
        if snapshot.get("split_parent"):
            split_parents.add(snapshot["split_parent"])
        split_playing = {name.rsplit("~", 1)[0] for name in playing if "~" in name} & split_parents
        split_playing.difference_update(snapshot.get("sleeping_connectors") or [])
        if fullscreen and not hidden:
            stack_split_background(root, (primary or {}).get("connector") in split_playing)
        sync_floating_power_osd(pm, primary)
        ext_cast = snapshot.get("external_cast") if isinstance(snapshot.get("external_cast"), dict) else None
        if ext_cast and ext_cast.get("state") == "active" and ext_cast.get("connector"):
            playing.add(ext_cast["connector"])
        if snapshot.get("layout") in ("outputs", "extend", "mirror") or ext_cast or not hidden:
            secondary_panels(outputs, primary, countdown, playing, split_playing)

    def draw_panel(panel, width, height, rebuild_background, countdown, secondary=None, number=1, primary=None,
                   summary=(), page=(1, 1)):
        panel.delete("content")
        panel.delete("sleep-cover")
        connector_id = (secondary or primary or {}).get("connector")
        sleeping_list = snapshot.get("sleeping_connectors") or []
        if connector_id and (connector_id in sleeping_list or connector_id == snapshot.get("split_parent") or connector_id in (snapshot.get("split_parents") or [])):
            panel.create_rectangle(0, 0, width, height, fill="#000000", outline="", tags="sleep-cover")
            if not secondary:
                panel.itemconfigure(language_item, state="hidden")
            panel.tag_raise("sleep-cover")
            return
        if not secondary:
            panel.itemconfigure(language_item, state="normal")
        scale = max(.39, min(width / 1280, height / 720, 2.5))
        left = max(24, (width - 1040 * scale) / 2)
        top = max(10, (height - 720 * scale) / 2)

        def px(x, y):
            return left + x * scale, top + y * scale

        def rect(x, y, w, h, fill, outline="", tag="content"):
            panel.create_rectangle(*px(x, y), *px(x + w, y + h), fill=fill, outline=outline,
                                   width=max(1, round(scale)), tags=tag)

        def text(x, y, value, size, color="#eef5ff", weight="normal", mono=False, anchor="nw", wrap=None,
                 tag="content", fit=None):
            family = "DejaVu Sans Mono" if mono else font_family
            tags = ("content", tag) if tag != "content" else "content"
            pixels = max(9, round(size * scale))
            item = panel.create_text(*px(x, y), text=value, fill=color, anchor=anchor, font=(family, -pixels, weight),
                                     width=round(wrap * scale) if wrap else 0, tags=tags)
            if fit and (bounds := panel.bbox(item)):
                available = round(fit * scale)
                measured = bounds[2] - bounds[0]
                if measured > available:
                    panel.itemconfigure(item, font=(family, -max(6, pixels * (available - 2) // measured), weight))

        if rebuild_background:
            panel.delete("background")
            for row in range(64):
                color = f"#{11-row*4//64:02x}{27-row*11//64:02x}{48-row*18//64:02x}"
                panel.create_rectangle(0, height*row//64, width, height*(row+1)//64+1, fill=color, outline="", tags="background")
            for offset, color in ((0, "#1b3653"), (28, "#182f49"), (57, "#152a42")):
                rect(792 - offset, 174 - offset, 261 + 2 * offset, 192 + 2 * offset, "", color, "background")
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
            if number := (primary or {}).get("number"):
                text(1040, 101, tr(f"显示器 {number}", f"DISPLAY {number}"), 17, muted, anchor="ne")

        state = snapshot.get("state", "")
        paired = bool(snapshot.get("paired"))
        issue = snapshot.get("last_error")
        connector = (secondary or primary or {}).get("connector")
        session = next((output for output in snapshot.get("outputs", []) if output["connector"] == connector), None)
        if session:
            state = session["state"]
            issue = session.get("last_error")
        if snapshot.get("updating"):
            title, badge = tr("正在升级接收端", "Updating receiver"), tr("升级中", "Updating")
        elif not state:
            title, badge = tr("正在启动", "Starting up"), tr("接收服务", "Receiver service")
        elif not paired:
            title, badge = tr("配对接收端", "Pair this receiver"), tr("首次连接", "First connection")
        elif snapshot.get("usage") == "busy" and not session:
            title, badge = tr("接收端使用中", "Receiver in use"), tr("使用中", "In use")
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
        text(0, 230, title, 50, weight="bold", wrap=750)
        hint = error_label(issue) if issue else tr("在 Windows 的屏桥窗口发起连接。", "Connect from the ScreenBridge window on Windows.")
        if snapshot.get("updating"):
            hint = tr("请勿断电，升级完成后将自动重新加载等待页。", "Do not power off; the screen will reload automatically.")
        elif not paired and state and not issue:
            hint = tr("在 Windows 添加此接收端并输入右侧配对码。", "Add this receiver in Windows and enter the pairing code on the right.")
        text(0, 312, hint, 21, "#ffcf9e" if issue else muted, wrap=742)

        rect(782, 172, 258, 146, "#10283e", "#427487", ("content", "pairing-screen"))
        rect(790, 180, 242, 130, "#102238", "#2b526a")
        rect(910, 318, 2, 13, "#42697f")
        rect(868, 331, 86, 2, "#42697f")
        pin = snapshot.get("pin")
        text(911, 193, tr("6 位配对码", "Six-digit pairing code"), 17, muted, anchor="n", tag="pairing-label", fit=212)
        text(911, 220, pin or "—", 46, accent, "bold", mono=True, anchor="n", tag="pairing-code", fit=225)
        if not pin and state:
            text(911, 282, tr("正在读取配对码", "Reading the pairing code"), 14, muted, anchor="n", fit=212)

        rect(0, 384, 510, 197, "#112239", "#25415b")
        text(24, 402, tr("接收端 IP", "Receiver IP"), 17, muted)
        text(24, 432, addresses[0] if addresses else tr("等待网络", "Waiting for network"), 44 if addresses else 28, weight="bold", mono=bool(addresses))
        if len(addresses) > 1:
            text(24, 503, "  ·  ".join(addresses[1:3]), 17, muted, mono=True, wrap=455)

        rect(532, 384, 508, 197, "#112239", "#25415b", ("content", "output-card"))
        text(556, 402, tr("实际输出", "Current output"), 17, muted)
        rows = (secondary,) if secondary else summary
        for index, output in enumerate(rows):
            row_y = 434 + 26 * index
            display_number = output.get("number") or (number if secondary else None)
            port = output["connector"]
            label = tr(f"显示器 {display_number} · {port}", f"Display {display_number} · {port}") if display_number else port
            mode = output.get("current", {})
            if output.get("active", True) and mode.get("width") and mode.get("height"):
                resolution = f"{mode['width']} × {mode['height']}"
                if mode.get("rate"):
                    resolution += f"  ·  {mode['rate']:g} Hz"
            else:
                resolution = tr("未启用", "Inactive")
            text(556, row_y, label, 18, tag="output-label", fit=225)
            text(1016, row_y, resolution, 18, anchor="ne", tag="output-value", fit=222)
        if not rows:
            text(556, 434, tr("等待检测显示器", "Waiting for displays"), 18, muted)
        if not secondary and page[1] > 1:
            text(1016, 558, f"{page[0]} / {page[1]}", 14, muted, anchor="ne")

        if countdown:
            timer = f"{countdown[0]}:{countdown[1]:02d}"
            footer = tr(f"{timer} 后熄屏 · 从 Windows 连接时自动唤醒", f"Screen sleeps in {timer} · Connect from Windows to wake it")
        elif snapshot.get("power_state") == "unsupported":
            footer = tr("此显示连接不支持自动熄屏", "Automatic standby is unavailable on this display connection")
        elif not paired and state:
            footer = tr("首次配对完成前，屏幕保持亮起", "The screen stays on until the first pairing is complete")
        else:
            footer = ""
        cast_note = ""
        ext_cast = snapshot.get("external_cast") if isinstance(snapshot.get("external_cast"), dict) else None
        cast_cap = snapshot.get("cast") if isinstance(snapshot.get("cast"), dict) else None
        if ext_cast and ext_cast.get("state") == "active":
            proto = "AirPlay" if ext_cast.get("protocol") == "airplay" else "DLNA"
            cast_conn = ext_cast.get("connector") or ""
            cast_note = tr(f"{proto} 投屏中（{cast_conn}）", f"{proto} casting ({cast_conn})") if cast_conn else tr(f"{proto} 投屏中", f"{proto} casting")
        elif cast_cap and cast_cap.get("available"):
            protos = []
            if cast_cap.get("airplay"):
                protos.append("AirPlay")
            if cast_cap.get("dlna"):
                protos.append(tr("安卓 DLNA", "DLNA"))
            if protos:
                target_conn = cast_cap.get("target") or ""
                joined = " / ".join(protos)
                if len(summary) > 1 and target_conn:
                    cast_note = tr(f"支持 {joined} 投屏（空闲屏 {target_conn}）", f"{joined} ready (idle {target_conn})")
                else:
                    cast_note = tr(f"支持 {joined} 投屏", f"{joined} ready")
        if cast_note:
            footer = f"{cast_note}   ·   {footer}" if footer else cast_note
        staged_update = snapshot.get("staged_update") if isinstance(snapshot.get("staged_update"), dict) else None
        staged_ver = debian_version_label(staged_update.get("version")) if staged_update else ""
        if staged_ver and not snapshot.get("updating"):
            update_note = tr(f"已就绪新版本 {staged_ver} · 重启后自动升级", f"Update ready ({staged_ver}) · installs on reboot")
            footer = f"{update_note}   ·   {footer}" if footer else update_note
        rect(0, 624, 1040, 1, "#27425d")
        text(0, 647, footer, 17, accent if staged_ver and not snapshot.get("updating") else muted, wrap=610, tag="footer-text")
        nonlocal current_update_tag
        version_text = current_version_label()
        rel_info = release_pill_info()
        if not secondary and rel_info:
            rel_tag, rel_label, rel_bg, rel_fg, rel_clickable = rel_info
            current_update_tag = rel_tag if rel_clickable else None
            rect(650, 636, 390, 34, rel_bg, rel_fg if rel_clickable else "#2b4b69", ("content", "update-btn"))
            text(845, 653, rel_label, 15, rel_fg, "bold" if rel_clickable else "normal", anchor="center", tag="update-btn", fit=374)
            text(1040, 678, version_text, 13, muted, anchor="ne", fit=390)
        else:
            if not secondary:
                current_update_tag = None
            text(1040, 647, version_text, 16, muted, anchor="ne", fit=390)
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
        primary_conn = (primary_output(active_outputs()) or {}).get("connector")
        ext_cast = snapshot.get("external_cast") if isinstance(snapshot.get("external_cast"), dict) else None
        cast_conn = ext_cast.get("connector") if ext_cast and ext_cast.get("state") == "active" else None
        if snapshot.get("layout") == "outputs":
            streaming = any(output["connector"] == primary_conn and output["state"] in ("rendering_unverified", "streaming")
                            for output in snapshot.get("outputs", []))
        if cast_conn and primary_conn and cast_conn == primary_conn:
            streaming = True
        if streaming and not hidden:
            if snapshot.get("layout") not in ("outputs", "extend", "mirror") and not cast_conn:
                for popup, _ in extra_windows.values():
                    popup.destroy()
                extra_windows.clear()
            root.withdraw()
            hidden = True
        elif hidden and not streaming:
            root.placement = None
            root.deiconify()
            root.lift()
            root.split_background = False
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
        next_ms = 150 if power_menu_state() else 400
        root.after(next_ms, refresh)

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
                pin = local_status.get("pin", "")
                code = (tr(f"Windows 配对码：{pin}", f"Windows pairing code: {pin}") if pin
                        else tr("正在读取配对码…", "Reading the pairing code…"))
                if local_status.get("usage") == "busy":
                    code = tr("接收端使用中", "Receiver in use") + "\n" + code
                elif controlled:
                    code = state_label(state) + "\n" + code
                if issue := local_status.get("last_error"):
                    code += "\n" + error_label(issue)
                pairing_text.set(code)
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
                messagebox.showerror(tr("屏桥接收端", "ScreenBridge Receiver"), str(value), parent=root)

        result = Queue()
        set_status(*label)
        set_busy(True)
        threading.Thread(target=run, daemon=True).start()
        root.after(150, check)

    def launch(action):
        host_name, app_name, chosen = host.get().strip(), app.get().strip(), profile.get()
        if action != "gui" and not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.-]{0,252}", host_name):
            messagebox.showerror(tr("屏桥接收端", "ScreenBridge Receiver"), tr("请输入 Windows 主机的 IPv4 地址或主机名。", "Enter the Windows host IPv4 address or hostname."), parent=root)
            return
        if action == "stream" and (chosen not in PROFILES or not app_name or app_name.startswith("-")):
            messagebox.showerror(tr("屏桥接收端", "ScreenBridge Receiver"), tr("请选择可用档位并填写 Sunshine 应用名称。", "Choose an available display mode and enter the Sunshine app name."), parent=root)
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
                messagebox.showerror(tr("屏桥接收端", "ScreenBridge Receiver"), str(exc), parent=root)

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
    modes.add_parser("diagnose", help="show Xorg output, EDID and VA-API hardware decode status")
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
        print(f"screenbridge-receiver: {exc}", file=sys.stderr)
        sys.exit(1)
