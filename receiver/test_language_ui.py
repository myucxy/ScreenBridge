"""Run on the Wyse Xorg session with an isolated language preference."""

import importlib.machinery
import importlib.util
import json
import os
from pathlib import Path
import sys
import tempfile
import tkinter as tk
from tkinter import ttk
from types import SimpleNamespace


def descendants(widget):
    for child in widget.winfo_children():
        yield child
        yield from descendants(child)


def text_items(canvas, tag):
    return [canvas.itemcget(item, "text") for item in canvas.find_withtag(tag) if canvas.type(item) == "text"]


def verify_pairing_frame(canvas, code):
    assert text_items(canvas, "pairing-code") == [code]
    assert text_items(canvas, "content").count(code) == 1
    left, top, right, bottom = canvas.bbox("pairing-screen")
    pin_left, pin_top, pin_right, pin_bottom = canvas.bbox("pairing-code")
    assert canvas.winfo_width() / 2 < left < pin_left < pin_right < right
    assert top < pin_top < pin_bottom < bottom
    title_left, title_top, title_right, title_bottom = canvas.bbox("pairing-label")
    assert left < title_left < title_right < right
    assert top < title_top < title_bottom < pin_top


def verify_output_columns(canvas):
    left, top, right, bottom = canvas.bbox("output-card")
    for label, value in zip(canvas.find_withtag("output-label"), canvas.find_withtag("output-value"), strict=True):
        name_left, name_top, name_right, name_bottom = canvas.bbox(label)
        mode_left, mode_top, mode_right, mode_bottom = canvas.bbox(value)
        assert left < name_left < name_right < mode_left < mode_right < right
        assert top < min(name_top, mode_top) < max(name_bottom, mode_bottom) < bottom


def run(receiver, standby=False, dual=False, split_stacking=False):
    loader = importlib.machinery.SourceFileLoader("wyse_language_test", receiver)
    spec = importlib.util.spec_from_loader(loader.name, loader)
    panel = importlib.util.module_from_spec(spec)
    loader.exec_module(panel)
    original_tk = tk.Tk

    def dual_standby(root):
        clock = [0]
        panel.time = SimpleNamespace(time=panel.time.time, monotonic=lambda: clock[0])
        displays = [
            dict(connector="DP1", number=2, active=True, primary=False, x=0, y=0,
                 current=dict(width=640, height=480, rate=60)),
            dict(connector="DP3", number=1, active=True, primary=True, x=640, y=40,
                 current=dict(width=600, height=400, rate=60)),
        ]
        state = dict(state="waiting_host", paired=True, pin="004215", displays=displays)
        status_file = panel.LANGUAGE_FILE.with_name("local.json")

        def apply_state():
            panel.write_text_atomic(status_file, json.dumps(state))
            root.refresh_panel()
            root.update()

        def windows():
            return [root, *(widget for widget in root.winfo_children() if isinstance(widget, tk.Toplevel))]

        def verify_windows(*outputs):
            visible = {(window.winfo_rootx(), window.winfo_rooty(), window.winfo_width(), window.winfo_height()): window
                       for window in windows() if window.winfo_viewable()}
            expected = {(output["x"], output["y"], output["current"]["width"], output["current"]["height"])
                        for output in outputs}
            assert visible.keys() == expected, (list(visible), expected)
            assert all(window.overrideredirect() for window in visible.values())
            for window in visible.values():
                canvas = next(child for child in window.winfo_children() if isinstance(child, tk.Canvas))
                verify_pairing_frame(canvas, state["pin"])
                verify_output_columns(canvas)
            return visible.values()

        apply_state()
        for parent in displays:
            mode = parent["current"]
            x, y = parent["x"] + mode["width"] // 2 + 10, parent["y"] + 20
            player = tk.Toplevel(root)
            player.overrideredirect(True)
            player.geometry(f"90x90+{x}+{y}")
            root.update()
            background = next(w for w in windows() if w is not player and w.winfo_rootx() == parent["x"])
            background.lift()
            root.update()
            assert root.winfo_containing(x + 5, y + 5) is not player
            name = parent["connector"]
            state.update(layout="outputs", split_parents=[name], outputs=[dict(connector=name + "~2", state="streaming")])
            apply_state()
            assert root.winfo_containing(x + 5, y + 5) is player, "Standby covered the playing region"
            assert background.winfo_viewable(), "Keep a black background behind unused regions"
            if parent["primary"]:
                state["power_menu"] = dict(visible=True, selected=2, generation=1)
                apply_state()
                overlays = [widget for widget in descendants(root) if isinstance(widget, tk.Canvas)
                            and widget.winfo_toplevel() is not root and widget.winfo_viewable()
                            and text_items(widget, "power-osd")]
                assert len(overlays) == 1, "Missing or duplicate power menu during split playback"
                assert any("▶" in label and "取消" in label for label in text_items(overlays[0], "power-osd"))
                del state["power_menu"]
                apply_state()
                assert not overlays[0].winfo_exists(), "Dismissed power menu still covers playback"
            state.update(sleeping_connectors=[name])
            apply_state()
            assert root.winfo_containing(x + 5, y + 5) is not player, "Sleep cover did not return"
            state.update(sleeping_connectors=[], outputs=[])
            apply_state()
            player.destroy()
            state.update(split_parents=[])
            apply_state()
        if split_stacking:
            root.destroy()
            return
        visible = verify_windows(*displays)
        for window in visible:
            canvas = next(child for child in window.winfo_children() if isinstance(child, tk.Canvas))
            if window is root:
                assert text_items(canvas, "output-label") == ["显示器 1 · DP3", "显示器 2 · DP1"]
                assert text_items(canvas, "output-value") == ["600 × 400  ·  60 Hz", "640 × 480  ·  60 Hz"]
            else:
                assert text_items(canvas, "output-label") == ["显示器 2 · DP1"]
                assert text_items(canvas, "output-value") == ["640 × 480  ·  60 Hz"]
        assert root.winfo_rootx() == displays[1]["x"]
        state.update(state="rendering_unverified", layout="outputs", usage="busy",
                     outputs=[dict(connector="DP3", state="rendering_unverified")])
        apply_state()
        verify_windows(displays[0])
        root.geometry("960x600+20+30")
        state.update(state="waiting_host", layout="", usage="", outputs=[])
        apply_state()
        verify_windows(*displays)
        assert root.winfo_rootx() == displays[1]["x"]
        displays[0]["primary"], displays[1]["primary"] = True, False
        apply_state()
        verify_windows(*displays)
        assert root.winfo_rootx() == displays[0]["x"]
        assert root.winfo_rooty() == displays[0]["y"]

        state["pin"] = None
        state["displays"] = [*displays, *(dict(connector=f"HDMI-A-{number}", number=number, active=False)
                                         for number in range(3, 8))]
        selector = next(widget for widget in descendants(root) if isinstance(widget, ttk.Combobox))
        selector.set("English")
        selector.event_generate("<<ComboboxSelected>>")
        apply_state()
        canvas = next(child for child in root.winfo_children() if isinstance(child, tk.Canvas))
        verify_pairing_frame(canvas, "—")
        verify_output_columns(canvas)
        assert text_items(canvas, "output-label")[:2] == ["Display 1 · DP3", "Display 2 · DP1"]
        assert text_items(canvas, "output-value")[-3:] == ["Inactive"] * 3
        clock[0] = 7
        root.refresh_panel()
        root.update()
        assert text_items(canvas, "output-label") == ["Display 6 · HDMI-A-6", "Display 7 · HDMI-A-7"]
        assert text_items(canvas, "output-value") == ["Inactive"] * 2
        verify_output_columns(canvas)
        state["displays"] = displays
        apply_state()
        assert text_items(canvas, "output-label") == ["Display 1 · DP3", "Display 2 · DP1"]
        root.destroy()

    def build():
        root = original_tk()
        if dual:
            after = root.after

            def control_poll(delay, callback=None, *args):
                if callback is not None and callback.__name__ == "refresh":
                    root.refresh_panel = callback
                    return None
                return after(delay, callback, *args)

            root.after = control_poll
            root.mainloop = lambda: dual_standby(root)
            return root
        if not standby:
            root.withdraw()

        def test():
            root.update()
            widgets = tuple(descendants(root))
            selector = next(widget for widget in widgets if isinstance(widget, ttk.Combobox)
                            and "English" in widget.cget("values"))
            if standby:
                root.geometry("640x480")
                root.update()
                canvas = next(widget for widget in widgets if isinstance(widget, tk.Canvas))
                values = lambda: [canvas.itemcget(item, "text") for item in canvas.find_withtag("content")
                                  if canvas.type(item) == "text"]
                assert "配对接收端" in values()
                verify_pairing_frame(canvas, "123456")
                assert not any("00112233" in value for value in values())
                for item in canvas.find_withtag("content"):
                    if canvas.type(item) == "text":
                        left, top, right, bottom = canvas.bbox(item)
                        assert 0 <= left < right <= 640 and 0 <= top < bottom <= 480, canvas.itemcget(item, "text")
            else:
                addresses = [widget for widget in widgets if isinstance(widget, ttk.Entry)
                             and not isinstance(widget, ttk.Combobox)]
                addresses[0].delete(0, "end")
                addresses[0].insert(0, "192.0.2.10")
            assert root.title() == "屏桥 · 接收端"
            selector.set("English")
            selector.event_generate("<<ComboboxSelected>>")
            assert root.title() == "ScreenBridge Receiver"
            if standby:
                assert "Pair this receiver" in values()
                assert "The screen stays on until the first pairing is complete" in values()
                preference = panel.LANGUAGE_FILE.with_name("local.json")
                preference.write_text(json.dumps({"paired": True, "state": "waiting_host", "usage": "busy",
                                                  "pin": "004215", "current_version": "0.4.2~rc.1-1",
                                                  "staged_update": {"version": "0.4.2~rc.2-1"}}), encoding="utf-8")
                root.after(450, root.quit)
                tk.Misc.mainloop(root)
                assert "Receiver in use" in values()
                assert any(value.startswith("v0.4.2-rc.1 · ") for value in values())
                assert any("Update ready (v0.4.2-rc.2)" in value for value in values())
                assert not any("~rc." in value for value in values())
                verify_pairing_frame(canvas, "004215")
                assert "Current output" in values()
            else:
                assert any(isinstance(widget, ttk.Button) and widget.cget("text") == "Connect display"
                           for widget in widgets)
                assert addresses[0].get() == "192.0.2.10"
            assert panel.player_environment()["LANGUAGE"] == "en"
            assert panel.preferred_language(panel.LANGUAGE_FILE, {"LANG": "zh_CN.UTF-8"}) == "en"
            assert panel.state_label("waiting_host") == "Waiting for Windows"
            selector.set("简体中文")
            selector.event_generate("<<ComboboxSelected>>")
            assert root.title() == "屏桥 · 接收端"
            assert panel.player_environment()["LANGUAGE"] == "zh_CN"
            assert panel.preferred_language(panel.LANGUAGE_FILE, {"LANG": "en_US.UTF-8"}) == "zh-CN"
            root.destroy()

        root.mainloop = test
        return root

    tk.Tk = build
    panel.show_panel(fullscreen=dual, controller=standby or dual)
    if split_stacking:
        print("Passed: visible split player on primary and secondary, with sleep cover restored.")
    elif dual:
        print("Passed: independent fullscreen placement, primary stream hiding, standby restoration and primary role change.")
    else:
        print("Passed: ScreenBridge standby pairing and busy states, small-screen layout and Chinese/English persistence." if standby else
              "Passed: ScreenBridge live Chinese/English switch, preserved input, Moonlight locale and saved-language reload.")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as folder:
        os.environ["XDG_CONFIG_HOME"] = folder
        preference = Path(folder) / "wyse-receiver" / "language"
        preference.parent.mkdir()
        preference.write_text("zh-CN\n", encoding="utf-8")
        standby = "--standby" in sys.argv
        if standby:
            preference.with_name("local.json").write_text(json.dumps({"paired": False, "state": "unpaired", "pin": "123456",
                                                                      "fingerprint": "0011223344556677" * 4}), encoding="utf-8")
        split_stacking = "--split-stacking" in sys.argv
        run(sys.argv[1], standby, dual=split_stacking or "--dual-standby" in sys.argv, split_stacking=split_stacking)
