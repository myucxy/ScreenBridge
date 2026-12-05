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


def descendants(widget):
    for child in widget.winfo_children():
        yield child
        yield from descendants(child)


def run(receiver, standby=False):
    loader = importlib.machinery.SourceFileLoader("wyse_language_test", receiver)
    spec = importlib.util.spec_from_loader(loader.name, loader)
    panel = importlib.util.module_from_spec(spec)
    loader.exec_module(panel)
    original_tk = tk.Tk

    def build():
        root = original_tk()
        if not standby:
            root.withdraw()

        def test():
            root.update_idletasks()
            widgets = tuple(descendants(root))
            selector = next(widget for widget in widgets if isinstance(widget, ttk.Combobox)
                            and "English" in widget.cget("values"))
            if standby:
                root.geometry("640x480")
                root.update_idletasks()
                canvas = next(widget for widget in widgets if isinstance(widget, tk.Canvas))
                values = lambda: [canvas.itemcget(item, "text") for item in canvas.find_withtag("content")
                                  if canvas.type(item) == "text"]
                assert "配对接收端" in values()
                assert "123456" in values()
                assert any("00112233" in value for value in values())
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
    panel.show_panel(fullscreen=False, controller=standby)
    print("Passed: ScreenBridge Xorg standby, small-screen pairing layout and Chinese/English persistence." if standby else
          "Passed: ScreenBridge Xorg live Chinese/English switch, preserved input, Moonlight locale and saved-language reload.")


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
        run(sys.argv[1], standby)
