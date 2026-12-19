"""在不切换当前输入桌面的前提下抓取批单 B 两页的亮/暗主题截图。"""
from __future__ import annotations
import ctypes as native
from ctypes import wintypes as win
from datetime import datetime
import json
import os
from pathlib import Path
import subprocess
import time
import uuid
from PIL import Image

ROOT = Path(__file__).resolve().parents[2]
APP = ROOT / "winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe"
OUT = Path(__file__).resolve().parent
USER = native.WinDLL("user32", use_last_error=True)
KERNEL = native.WinDLL("kernel32", use_last_error=True)
CALLBACK = native.WINFUNCTYPE(win.BOOL, win.HWND, win.LPARAM)

class Startup(native.Structure):
    _fields_ = [("size", win.DWORD), ("reserved", win.LPWSTR), ("desktop", win.LPWSTR), ("title", win.LPWSTR),
                ("position", win.DWORD * 8), ("show", win.WORD), ("reserved_size", win.WORD),
                ("reserved_bytes", win.LPVOID), ("stdin", win.HANDLE), ("stdout", win.HANDLE), ("stderr", win.HANDLE)]

class Process(native.Structure):
    _fields_ = [("process", win.HANDLE), ("thread", win.HANDLE), ("pid", win.DWORD), ("tid", win.DWORD)]

USER.CreateDesktopW.argtypes = [win.LPCWSTR, win.LPCWSTR, win.LPVOID, win.DWORD, win.DWORD, win.LPVOID]
USER.CreateDesktopW.restype = win.HANDLE
USER.CloseDesktop.argtypes = [win.HANDLE]
KERNEL.CreateProcessW.argtypes = [win.LPCWSTR, win.LPWSTR, win.LPVOID, win.LPVOID, win.BOOL, win.DWORD, win.LPVOID, win.LPCWSTR, native.POINTER(Startup), native.POINTER(Process)]
KERNEL.CloseHandle.argtypes = [win.HANDLE]
KERNEL.WaitForSingleObject.argtypes = [win.HANDLE, win.DWORD]
KERNEL.TerminateProcess.argtypes = [win.HANDLE, win.UINT]

def create_process(desktop: str, env: dict[str, str]) -> Process:
    startup = Startup(size=native.sizeof(Startup), desktop=desktop)
    proc = Process()
    command = native.create_unicode_buffer(subprocess.list2cmdline([str(APP)]))
    block = native.create_unicode_buffer("".join(f"{k}={env[k]}\0" for k in sorted(env, key=str.casefold)) + "\0")
    if not KERNEL.CreateProcessW(str(APP), command, None, None, False, 0x08000400, block, str(APP.parent), native.byref(startup), native.byref(proc)):
        raise native.WinError(native.get_last_error())
    KERNEL.CloseHandle(proc.thread)
    return proc

def write_settings(root: Path, page: str, theme: str) -> None:
    value = {"Version": 1, "ThemeMode": theme, "FollowAccentColor": False,
             "Startup": {"MinimizeToTrayOnClose": False}, "Updates": {"AutoCheckUpdates": False},
             "Shell": {"LastPage": page, "Width": 1340, "Height": 940, "NarrowPaneOpen": True}}
    path = root / "Local/MediaTools.WinUI/settings.json"
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, ensure_ascii=False), encoding="utf-8")

def capture(page: str, theme: str) -> dict:
    root = ROOT / "winui/obj/bugbatch-b-fixtures" / f"capture-{page}-{theme.lower()}-{uuid.uuid4().hex}"
    root.mkdir(parents=True)
    write_settings(root, page, theme)
    (root / "SorterInput").mkdir()
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("MEDIATOOLS_", "MEDIA_TOOLS_"))}
    env.update(MEDIATOOLS_TEST_ROOT=str(root), MEDIATOOLS_RENDER_DIAGNOSTICS="isolated-snapshots",
               MEDIATOOLS_DIAGNOSTICS_DIRECTORY=str(root / "StartupDiagnostics"), MEDIA_TOOLS_DISABLE_UPDATES="1",
               MEDIA_TOOLS_TEST_NO_BOSSKEY="1")
    name = "MediaToolsBugBatchB_Capture_" + uuid.uuid4().hex
    desktop = USER.CreateDesktopW(name, None, None, 0, 0x01FF, None)
    if not desktop:
        raise native.WinError(native.get_last_error())
    proc = None
    try:
        proc = create_process(name, env)
        deadline = time.monotonic() + 35
        while time.monotonic() < deadline:
            logs = list((root / "StartupDiagnostics").glob("*-p*.log"))
            if any(f"Studio.ShellLoaded page={page}" in p.read_text(encoding="utf-8-sig") for p in logs):
                break
            time.sleep(.2)
        else:
            raise TimeoutError(f"{page}/{theme} 未收到页面启动记录")
        (root / "snapshot.request").touch()
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            for path in root.glob("snapshot-*.png"):
                try:
                    with Image.open(path) as image:
                        image.load()
                        target = OUT / f"{page}-{theme.lower()}.png"
                        image.save(target)
                        return {"page": page, "theme": theme, "file": str(target), "size": image.size, "pid": proc.pid}
                except OSError:
                    pass
            time.sleep(.2)
        raise TimeoutError(f"{page}/{theme} 未返回截图")
    finally:
        if proc is not None:
            KERNEL.TerminateProcess(proc.process, 0)
            KERNEL.WaitForSingleObject(proc.process, 3000)
            KERNEL.CloseHandle(proc.process)
        USER.CloseDesktop(desktop)

if __name__ == "__main__":
    results = []
    for page in ("photolayout", "sorter"):
        for theme in ("Light", "Dark"):
            try:
                results.append(capture(page, theme))
            except Exception as error:
                results.append({"page": page, "theme": theme, "error": str(error)})
    report = OUT / "ui-capture-report.json"
    report.write_text(json.dumps({"at": datetime.now().astimezone().isoformat(), "results": results}, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(report)
    raise SystemExit(0 if all("error" not in item for item in results) else 1)
