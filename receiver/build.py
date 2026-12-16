"""Build a Debian binary package using reproducible ustar and ar members."""

import argparse
import gzip
import hashlib
import io
from pathlib import Path
import tarfile


ROOT = Path(__file__).resolve().parent
EPOCH = 1796428800
FILES = {
    "usr/share/screenbridge/90-wyse3040-intel.conf": ("intel-xorg.conf", 0o644),
    "etc/sudoers.d/screenbridge-updater": ("packaging/screenbridge-updater.sudoers", 0o440),
    "etc/systemd/logind.conf.d/60-screenbridge-powerkey.conf": ("packaging/60-screenbridge-powerkey.conf", 0o644),
    "lib/systemd/system/screenbridge-updater.service": ("packaging/screenbridge-updater.service", 0o644),
    "lib/systemd/system/screenbridge-apply-now.service": ("packaging/screenbridge-apply-now.service", 0o644),
    "lib/udev/rules.d/65-screenbridge-touch.rules": ("packaging/65-screenbridge-touch.rules", 0o644),
    "lib/udev/rules.d/65-screenbridge-powerkey.rules": ("packaging/65-screenbridge-powerkey.rules", 0o644),
    "usr/bin/screenbridge-receiver": ("receiver.py", 0o755),
    "usr/bin/screenbridge-receiver-session": ("session.sh", 0o755),
    "usr/share/applications/screenbridge-receiver.desktop": ("desktop.entry", 0o644),
    "usr/share/xsessions/screenbridge-receiver.desktop": ("session.entry", 0o644),
    "usr/share/doc/screenbridge-receiver/README.md": ("README.md", 0o644),
    "usr/share/doc/screenbridge-receiver/copyright": ("copyright", 0o644),
    "usr/share/screenbridge/release-signing.pub": ("release-signing.pub", 0o644),
    "usr/bin/screenbridge-receiver-agent": ("screenbridge-receiver-agent", 0o755),
}

# Preserve legacy command and xsession names as symlinks so existing Wyse 3040
# autologin/xsession setups upgrade seamlessly without manual reconfiguration.
SYMLINKS = {
    "usr/bin/wyse-receiver": "screenbridge-receiver",
    "usr/bin/wyse-receiver-session": "screenbridge-receiver-session",
    "usr/bin/wyse-receiver-agent": "screenbridge-receiver-agent",
    "usr/share/xsessions/wyse-3040-receiver.desktop": "screenbridge-receiver.desktop",
}


def text_file(name):
    return (ROOT / name).read_text(encoding="utf-8").replace("\r\n", "\n").encode("utf-8")


def compressed_tar(entries, symlinks=None):
    symlinks = symlinks or {}
    output = io.BytesIO()
    with gzip.GzipFile(fileobj=output, mode="wb", mtime=0) as zipped:
        with tarfile.open(fileobj=zipped, mode="w", format=tarfile.USTAR_FORMAT) as archive:
            directories = {"."}
            for name in list(entries) + list(symlinks):
                directories.update(map(str, Path(name).parents))
            for path in sorted(directories):
                name = path.replace("\\", "/")
                directory = tarfile.TarInfo("." if name == "." else f"./{name}")
                directory.type = tarfile.DIRTYPE
                directory.mode = 0o755
                directory.mtime = EPOCH
                directory.uname = directory.gname = "root"
                archive.addfile(directory)
            for name, (content, mode) in sorted(entries.items()):
                entry = tarfile.TarInfo(f"./{name}")
                entry.mode = mode
                entry.size = len(content)
                entry.mtime = EPOCH
                entry.uname = entry.gname = "root"
                archive.addfile(entry, io.BytesIO(content))
            for name, target in sorted(symlinks.items()):
                link = tarfile.TarInfo(f"./{name}")
                link.type = tarfile.SYMTYPE
                link.linkname = target
                link.mode = 0o777
                link.mtime = EPOCH
                link.uname = link.gname = "root"
                archive.addfile(link)
    return output.getvalue()


def ar_member(name, data):
    header = f"{name + '/':<16}{EPOCH:<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}`\n".encode("ascii")
    return header + data + (b"\n" if len(data) % 2 else b"")


def build(destination, output_player=None, agent=ROOT / "screenbridge-receiver-agent", apply_update=None,
          require_region_player=False, compositor=None):
    payload = {target: (agent.read_bytes() if source == "screenbridge-receiver-agent" else text_file(source), mode)
               for target, (source, mode) in FILES.items()}
    if apply_update and Path(apply_update).is_file():
        payload["usr/lib/screenbridge/apply-update"] = (Path(apply_update).read_bytes(), 0o755)
    if compositor and Path(compositor).is_file():
        payload["usr/lib/screenbridge/screenbridge-compositor"] = (Path(compositor).read_bytes(), 0o755)
    control = text_file("control")
    player = output_player.read_bytes() if output_player else None
    region_player = player is not None and b"screenbridge-x11-region 1\x00" in player
    if require_region_player and not region_player:
        raise ValueError("Build the region-capable Debian player with scripts/build-debian-moonlight.sh first.")
    if player is not None:
        payload["usr/lib/screenbridge/moonlight-output"] = (player, 0o755)
        patches = ROOT.parent / "moonlight-patch"
        payload["usr/share/doc/screenbridge-receiver/moonlight-output.patch"] = (
            (patches / "0001-x11-pin-stream-window-to-output.patch").read_bytes(), 0o644)
        if region_player:
            payload["usr/share/doc/screenbridge-receiver/moonlight-region.patch"] = (
                (patches / "0002-x11-pin-stream-window-to-region.patch").read_bytes(), 0o644)
        if b"screenbridge-x11-first-frame 1\x00" in player:
            payload["usr/share/doc/screenbridge-receiver/moonlight-first-frame.patch"] = (
                (patches / "0003-x11-report-first-video-frame.patch").read_bytes(), 0o644)
        if b"SCREENBRIDGE_STATS_ID\x00" in player:
            payload["usr/share/doc/screenbridge-receiver/moonlight-video-stats.patch"] = (
                (patches / "0004-x11-report-video-stats.patch").read_bytes(), 0o644)
        if b"screenbridge-dmabuf-compositor 1\x00" in player:
            payload["usr/share/doc/screenbridge-receiver/moonlight-compositor-sink.patch"] = (
                (patches / "0005-screenbridge-compositor-sink.patch").read_bytes(), 0o644)
        copyright_path = "usr/share/doc/screenbridge-receiver/copyright"
        own_license = payload[copyright_path][0].split(b"\nComment:", 1)[0]
        payload[copyright_path] = (own_license + b"\n\nFiles: usr/lib/screenbridge/moonlight-output\n"
            b"Copyright: Moonlight Game Streaming Project contributors\nLicense: GPL-3+\n"
            b" See /usr/share/common-licenses/GPL-3 for the license text.\n"
            b"Comment: Source https://github.com/moonlight-stream/moonlight-qt/tree/de2467e433821664cdd2224aad8c89a625be1ad9\n"
            b" Apply moonlight-output.patch, moonlight-region.patch, moonlight-first-frame.patch,\n"
            b" moonlight-video-stats.patch, and moonlight-compositor-sink.patch in that order,\n"
            b" skipping any absent patches, with the upstream submodules checked out.\n", 0o644)
        render_runtime = (
            b"libavcodec61, libavformat61, libavutil59, libswscale8, libdrm2, libegl1, libgles2, libopus0, "
            b"libsdl2-2.0-0, libsdl2-ttf-2.0-0, libssl3t64, libvdpau1, libwayland-client0, "
            b"libqt6core6t64, libqt6gui6, libqt6network6, libqt6qml6, libqt6quick6, libqt6quickcontrols2-6, libqt6svg6, "
            b"qt6-qpa-plugins, qml6-module-qtqml-workerscript, qml6-module-qtquick, qml6-module-qtquick-controls, "
            b"qml6-module-qtquick-layouts, qml6-module-qtquick-templates, qml6-module-qtquick-window"
        )
        control = control.replace(b"\nRecommends:", b", " + render_runtime + b"\nRecommends:")
        control += b" The separately compiled output player supports independent Xorg stream windows.\n"
    size = sum((len(content) + 1023) // 1024 for content, _ in payload.values())
    control = control.replace(b"Description:", f"Installed-Size: {size}\nDescription:".encode())
    hashes = "".join(f"{hashlib.md5(content, usedforsecurity=False).hexdigest()}  {name}\n"
                     for name, (content, _) in sorted(payload.items())).encode("ascii")
    conffiles = b"/etc/sudoers.d/screenbridge-updater\n/etc/systemd/logind.conf.d/60-screenbridge-powerkey.conf\n"
    control_entries = {
        "control": (control, 0o644),
        "md5sums": (hashes, 0o644),
        "conffiles": (conffiles, 0o644),
        "postinst": (text_file("packaging/postinst"), 0o755),
        "prerm": (text_file("packaging/prerm"), 0o755),
        "postrm": (text_file("packaging/postrm"), 0o755),
    }
    binary = b"!<arch>\n" + ar_member("debian-binary", b"2.0\n")
    binary += ar_member("control.tar.gz", compressed_tar(control_entries))
    binary += ar_member("data.tar.gz", compressed_tar(payload, SYMLINKS))
    destination.write_bytes(binary)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path)
    parser.add_argument("output_player", type=Path, nargs="?")
    parser.add_argument("--agent", type=Path, default=ROOT / "screenbridge-receiver-agent")
    parser.add_argument("--apply-update", type=Path, default=None)
    parser.add_argument("--compositor", type=Path, default=None)
    parser.add_argument("--require-region-player", action="store_true")
    options = parser.parse_args()
    build(options.destination, options.output_player, options.agent, options.apply_update, options.require_region_player, options.compositor)
