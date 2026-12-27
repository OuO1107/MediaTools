"""在不可见的专用桌面验证水印页批量导入（18 张约 19MB）连跑 20 轮不崩。使用 Python 3.11 和 Pillow。"""

import base64
import json
import os
from pathlib import Path
import sys
import time
import uuid

from PIL import Image, ImageDraw, ImageFont

sys.path.insert(0, str(Path(__file__).resolve().parent))
import verify_watermark_ui as base

PROJECT = base.PROJECT
EVIDENCE = PROJECT / "evidence"


def make_fixtures(root: Path):
    photos = root / "WatermarkFixture"
    photos.mkdir(parents=True)
    width, height = 2400, 1600
    total = 0
    for index in range(18):
        noise = Image.effect_noise((width, height), 30 + index % 5)
        red = noise
        green = noise.rotate(90, expand=True).resize((width, height))
        blue = noise.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
        photo = Image.merge("RGB", (red, green, blue))
        gradient = Image.linear_gradient("L").resize((width, height))
        photo = Image.composite(photo, Image.merge("RGB", (gradient, gradient, gradient)),
                                Image.effect_noise((width, height), 60).point(lambda p: 128))
        path = photos / f"stress-{index + 1:02d}.jpg"
        photo.save(path, "JPEG", quality=88)
        total += path.stat().st_size

    preset_id = uuid.uuid4()
    folder = root / "Local/MediaTools/Watermarks" / preset_id.hex
    folder.mkdir(parents=True)
    preset = {"Id": str(preset_id), "Name": "压力测试", "Opacity": 1, "OverlayMode": 0}
    for slot, name, anchor in [("LandscapeSlot", "LANDSCAPE", 8), ("PortraitSlot", "PORTRAIT", 0)]:
        filename = uuid.uuid4().hex + ".png"
        logo = Image.new("RGBA", (520, 130))
        draw = ImageDraw.Draw(logo)
        draw.rounded_rectangle((1, 1, 518, 128), radius=32, outline="#ff5c74", width=14)
        draw.text((260, 63), name, font=ImageFont.truetype("arialbd.ttf", 64), fill="#ffffff", anchor="mm")
        logo.save(folder / filename)
        preset[slot] = {"CachedFileName": filename, "OriginalFileName": name.lower() + ".png",
                        "Width": 520, "Height": 130, "LocalPlacement": {"Anchor": anchor, "ScalePercent": 34}}
    settings = {
        "Version": 1, "ThemeMode": "Light", "FollowAccentColor": False,
        "Startup": {"MinimizeToTrayOnClose": False}, "Updates": {"AutoCheckUpdates": False},
        "Shell": {"LastPage": "watermark", "Width": 1340, "Height": 940, "NarrowPaneOpen": True},
        "Watermark": {"ActivePresetId": str(preset_id), "Presets": [preset]},
    }
    config = root / "Local/MediaTools.WinUI/settings.json"
    config.parent.mkdir(parents=True)
    config.write_text(json.dumps(settings, ensure_ascii=False), encoding="utf-8")
    return total


def read_queue(desktop, name, proc, env, root):
    automation = r"""
    $ErrorActionPreference = 'Stop'
    try {
        Add-Type -AssemblyName UIAutomationClient
        $caption = ''
        $statuses = 0
        foreach ($value in $env:WATERMARK_HWND.Split(',')) {
            $root = [Windows.Automation.AutomationElement]::FromHandle([IntPtr][long]$value)
            if ($root.Current.ProcessId -ne [int]$env:WATERMARK_PID) { continue }
            $all = $root.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)
            foreach ($item in $all) {
                $current = $item.Current
                if ($current.Name -match '^图片队列\s+\d+$') { $caption = $current.Name }
                if ($current.Name -match '^(待处理|已完成|跳过|缺[横竖]版水印|失败)$') { $statuses++ }
            }
            if ($caption) { break }
        }
        [IO.File]::WriteAllText((Join-Path $env:MEDIATOOLS_TEST_ROOT 'uia-stress.json'),
            (ConvertTo-Json @{caption=$caption; statuses=$statuses}))
        exit 0
    } catch {
        [IO.File]::WriteAllText((Join-Path $env:MEDIATOOLS_TEST_ROOT 'uia-stress-error.txt'), $_.ToString())
        exit 1
    }
    """
    powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    command = [powershell, "-NoProfile", "-NonInteractive", "-EncodedCommand",
               base64.b64encode(automation.encode("utf-16-le")).decode("ascii")]
    windows = base.visible_windows(desktop, proc.pid)
    helper = base.create_process(name, command, dict(env, WATERMARK_PID=str(proc.pid),
                                                     WATERMARK_HWND=",".join(map(str, windows))))
    try:
        base.stop(helper, 10000)
    except RuntimeError:
        if (root / "uia-stress-error.txt").exists():
            raise RuntimeError((root / "uia-stress-error.txt").read_text(encoding="utf-8-sig"))
        raise
    return json.loads((root / "uia-stress.json").read_text(encoding="utf-8-sig"))


def main():
    rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 20
    root = EVIDENCE / "watermark-stress" / time.strftime("%Y%m%d-%H%M%S")
    root.mkdir(parents=True)
    total_bytes = make_fixtures(root)
    report = {"rounds": rounds, "images": 18, "fixtureBytes": total_bytes, "results": []}
    env = dict(os.environ, MEDIATOOLS_TEST_ROOT=str(root), MEDIATOOLS_RENDER_DIAGNOSTICS="isolated-snapshots",
               MEDIATOOLS_DIAGNOSTICS_DIRECTORY=str(root / "StartupDiagnostics"),
               MEDIATOOLS_WATERMARK_FIXTURE="1", MEDIA_TOOLS_DISABLE_UPDATES="1",
               MEDIA_TOOLS_TEST_NO_BOSSKEY="1")
    env.pop("MEDIATOOLS_INITIAL_RECT", None)
    name = "WatermarkStress_" + uuid.uuid4().hex
    desktop = base.USER.CreateDesktopW(name, None, None, 0, 0x01FF, None)
    if not desktop:
        raise OSError(base.native.get_last_error())
    started = time.monotonic()
    try:
        for round_index in range(1, rounds + 1):
            log_dir = root / "StartupDiagnostics"
            for old in log_dir.glob("*.log"):
                old.unlink()
            proc = base.create_process(name, [base.APP], env)
            try:
                deadline = time.monotonic() + 30
                caption = ""
                while time.monotonic() < deadline:
                    if base.KERNEL.WaitForSingleObject(proc.process, 0) == 0:
                        raise RuntimeError(f"第 {round_index} 轮窗口就绪前进程已退出")
                    log = next(log_dir.glob(f"*-p{proc.pid}.log"), None)
                    if log and "Studio.ShellLoaded page=watermark" in log.read_text(encoding="utf-8-sig", errors="ignore"):
                        break
                    time.sleep(0.15)
                else:
                    raise TimeoutError(f"第 {round_index} 轮未进入水印页")
                deadline = time.monotonic() + 25
                while time.monotonic() < deadline:
                    if base.KERNEL.WaitForSingleObject(proc.process, 0) == 0:
                        raise RuntimeError(f"第 {round_index} 轮加载队列期间进程崩溃")
                    info = read_queue(desktop, name, proc, env, root)
                    caption = info.get("caption", "")
                    if caption.replace(" ", "").endswith("18"):
                        break
                    time.sleep(0.25)
                else:
                    raise TimeoutError(f"第 {round_index} 轮未完成 18 张入队（{caption!r}）")
                time.sleep(1.2)
                alive = base.KERNEL.WaitForSingleObject(proc.process, 0) != 0
                app_log = root / "Logs" / (time.strftime("%Y-%m-%d") + ".log")
                log_text = app_log.read_text(encoding="utf-8-sig", errors="ignore") if app_log.exists() else ""
                crashed = "崩溃钩子=" in log_text or "[FATAL]" in log_text
                info = read_queue(desktop, name, proc, env, root)
                report["results"].append({"round": round_index, "caption": caption, "alive": alive,
                                          "crashed": crashed, "statuses": info.get("statuses", 0)})
                print(f"ROUND {round_index} caption={caption!r} alive={alive} crashed={crashed} statuses={info.get('statuses', 0)}", flush=True)
                if not alive or crashed:
                    raise RuntimeError(f"第 {round_index} 轮加载后进程存活={alive} 崩溃日志={crashed}")
            finally:
                if base.KERNEL.WaitForSingleObject(proc.process, 0) != 0:
                    for hwnd in base.visible_windows(desktop, proc.pid):
                        base.USER.PostMessageW(hwnd, 0x0010, 0, 0)
                base.stop(proc, 8000)
                (root / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        report["elapsedSeconds"] = round(time.monotonic() - started, 1)
        report["result"] = "PASS"
        print(f"PASS rounds={rounds} fixtureMiB={total_bytes / 1048576:.2f} elapsed={report['elapsedSeconds']}s", flush=True)
    finally:
        report["elapsedSeconds"] = round(time.monotonic() - started, 1)
        (root / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        base.USER.CloseDesktop(desktop)


if __name__ == "__main__":
    main()
