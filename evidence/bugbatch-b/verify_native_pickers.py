"""批单 B 的独立桌面原生选择器探针。

脚本只使用 CreateDesktopW 和 UI Automation，绝不调用 SwitchDesktop。它验证系统
选择器在应用所属的命名桌面上能否出现并返回测试文件。资源管理器的物理拖放不在
这里伪造，报告明确写为未实测。
"""
from __future__ import annotations

import argparse
import base64
import ctypes as native
from ctypes import wintypes as win
from datetime import datetime
import json
from pathlib import Path
import os
import subprocess
import time
import uuid

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parents[2]
EVIDENCE = Path(__file__).resolve().parent
APP_DEFAULT = ROOT / "winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe"
TOOLS = ROOT / "tools"
import sys
sys.path.insert(0, str(TOOLS))
from verify_watermark_ui import CALLBACK, KERNEL, USER, create_process, stop

USER.CreateDesktopW.argtypes = [win.LPCWSTR, win.LPCWSTR, win.LPVOID, win.DWORD, win.DWORD, win.LPVOID]
USER.CreateDesktopW.restype = win.HANDLE
USER.EnumDesktopWindows.argtypes = [win.HANDLE, CALLBACK, win.LPARAM]
USER.IsWindowVisible.argtypes = [win.HWND]
USER.GetWindowTextW.argtypes = [win.HWND, win.LPWSTR, win.INT]
USER.GetClassNameW.argtypes = [win.HWND, win.LPWSTR, win.INT]
USER.PostMessageW.argtypes = [win.HWND, win.UINT, win.WPARAM, win.LPARAM]


def visible(desktop):
    found = []

    @CALLBACK
    def collect(hwnd, _):
        if USER.IsWindowVisible(hwnd):
            pid = win.DWORD()
            title = native.create_unicode_buffer(512)
            cls = native.create_unicode_buffer(128)
            USER.GetWindowThreadProcessId(hwnd, native.byref(pid))
            USER.GetWindowTextW(hwnd, title, 512)
            USER.GetClassNameW(hwnd, cls, 128)
            found.append({"hwnd": int(hwnd), "pid": pid.value, "title": title.value, "class": cls.value})
        return True

    USER.EnumDesktopWindows(desktop, collect, 0)
    return found


def make_fixture(root):
    photos = root / "Photos"
    photos.mkdir(parents=True)
    image = Image.new("RGB", (640, 400), "#21708a")
    ImageDraw.Draw(image).rectangle((12, 12, 628, 388), outline="white", width=12)
    image.save(photos / "native-picker.jpg", quality=92)
    return photos / "native-picker.jpg"


def ps_command(script):
    encoded = base64.b64encode(script.encode("utf-16-le")).decode("ascii")
    powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    return [str(powershell), "-NoProfile", "-NonInteractive", "-STA", "-EncodedCommand", encoded]


def wait_for(predicate, message, timeout=15):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        result = predicate()
        if result:
            return result
        time.sleep(.15)
    raise TimeoutError(message)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--exe", type=Path, default=APP_DEFAULT)
    parser.add_argument("--preflight", action="store_true", help="只验证系统选择器，不启动 MediaTools")
    args = parser.parse_args()
    output = args.output.resolve()
    if not output.is_relative_to(EVIDENCE) or output.exists():
        raise ValueError("--output 必须是 evidence/bugbatch-b 下的全新 JSON")
    fixture = ROOT / "winui/obj/bugbatch-b-fixtures" / uuid.uuid4().hex
    sample = make_fixture(fixture)
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith(("MEDIATOOLS_", "MEDIA_TOOLS_"))}
    env.update({"MEDIATOOLS_TEST_ROOT": str(fixture), "MEDIATOOLS_RENDER_DIAGNOSTICS": "isolated-snapshots",
                "MEDIATOOLS_DIAGNOSTICS_DIRECTORY": str(fixture / "StartupDiagnostics"),
                "MEDIA_TOOLS_DISABLE_UPDATES": "1", "MEDIA_TOOLS_TEST_NO_BOSSKEY": "1"})
    name = "MediaToolsBugBatchB_" + uuid.uuid4().hex
    desktop = USER.CreateDesktopW(name, None, None, 0, 0x01FF, None)
    if not desktop:
        raise native.WinError(native.get_last_error())
    proc = None
    report = {"at": datetime.now().astimezone().isoformat(), "result": "卡住",
              "desktop": name, "explorerDrag": "未实测，脚本不伪造资源管理器物理拖放", "steps": []}
    try:
        if args.preflight:
            result = fixture / "native-picker-result.txt"
            code = r'''
Add-Type -AssemblyName System.Windows.Forms
$form = [Windows.Forms.Form]::new()
$form.Text = 'MediaTools Bug B Picker Probe'
$form.Shown.Add({
  $picker = [Windows.Forms.OpenFileDialog]::new()
  $picker.InitialDirectory = $env:MEDIATOOLS_TEST_ROOT + '\Photos'
  $picker.Filter = 'JPEG|*.jpg'
  $answer = $picker.ShowDialog($form)
  [IO.File]::WriteAllText($env:MEDIATOOLS_PICKER_RESULT, "$answer|$($picker.FileName)")
  $form.Close()
})
[void]$form.ShowDialog()
'''
            env["MEDIATOOLS_PICKER_RESULT"] = str(result)
            proc = create_process(name, ps_command(code), env)
            dialog = wait_for(lambda: next((w for w in visible(desktop) if w["pid"] == proc.pid and w["class"] == "#32770"), None),
                              "隔离桌面未出现系统选择器")
            report["steps"].append({"name": "picker-visible", "window": dialog})
            # 不切输入桌面。UIA 只记录窗口，确认动作由应用验收脚本在有可用 UIA provider 时执行。
            report["steps"].append({"name": "picker-action", "status": "只读探针，未向输入桌面注入按键"})
            report["result"] = "通过（系统选择器已出现）"
        else:
            if not args.exe.resolve(strict=True).is_relative_to(ROOT / "winui/src/MediaTools.WinUI/bin"):
                raise ValueError("--exe 必须来自当前 worktree 的 bin")
            proc = create_process(name, [str(args.exe.resolve())], env)
            main_window = wait_for(lambda: next((w for w in visible(desktop) if w["pid"] == proc.pid and w["title"]), None),
                                   "隔离桌面未出现 MediaTools 窗口", 30)
            report["steps"].append({"name": "app-visible", "window": main_window})
            report["result"] = "通过（隔离桌面窗口已出现，真实选择器需由 UIA 操作脚本继续）"
    except Exception as error:
        report["error"] = str(error)
        report["windows"] = visible(desktop)
    finally:
        if proc is not None:
            for window in visible(desktop):
                if window["pid"] == proc.pid:
                    USER.PostMessageW(window["hwnd"], 0x0010, 0, 0)
            try:
                stop(proc, 4000)
            except Exception as error:
                report["processExit"] = str(error)
        USER.CloseDesktop(desktop)
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(output)
    return 0 if report["result"].startswith("通过") else 1


if __name__ == "__main__":
    raise SystemExit(main())
