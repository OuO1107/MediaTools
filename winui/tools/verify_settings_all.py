#!/usr/bin/env python3
"""段 1 一键复核入口：保存所有原始输出，任何失败都返回非零，不豁免范围外产物。"""

from datetime import datetime
import json
from pathlib import Path
import subprocess
import sys
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent


def main():
    now = datetime.now(ZoneInfo("Asia/Shanghai"))
    stamp = now.strftime("%Y%m%d-%H%M%S-%f")
    folder = WINUI / "evidence/tid-xc-winui-s1-1127" / ("checks-" + stamp)
    folder.mkdir(parents=True)
    commands = [
        ("python-regression", [sys.executable, "-I", "-B", "-m", "unittest", "discover", "-s", "winui/tools", "-p", "test_verify_*.py"]),
        ("python-types", ["pyright", *["winui/tools/" + p for p in (
            "verify_settings.py", "test_verify_settings.py", "run_settings_selftest.py", "verify_settings_all.py")]]),
        ("production-store", [sys.executable, "-I", "-B", "winui/tools/run_settings_selftest.py"]),
        ("skeleton-static-and-scope", [sys.executable, "-I", "-B", "winui/tools/verify_skeleton.py"]),
        ("settings-static-and-scope", [sys.executable, "-I", "-B", "winui/tools/verify_settings.py"]),
    ]
    results = []
    for label, command in commands:
        try:
            run = subprocess.run(command, cwd=ROOT, text=True, stdout=subprocess.PIPE,
                                 stderr=subprocess.STDOUT, timeout=240)
            code, output = run.returncode, run.stdout
        except (OSError, subprocess.TimeoutExpired) as error:
            code, output = 1, str(error)
        log = folder / (label + ".txt")
        log.write_text(output, encoding="utf-8")
        results.append({"label": label, "command": command, "returncode": code,
                        "log": str(log.relative_to(ROOT))})
        print(("PASS " if code == 0 else "FAIL ") + label + "；证据：" + str(log.relative_to(ROOT)))
    failed = [r["label"] for r in results if r["returncode"] != 0]
    report = {"at": now.isoformat(timespec="seconds"), "steps": results,
              "result": "FAIL" if failed else "PASS_VM_ONLY", "failed": failed,
              "not_run": ["WinUI 构建", "Windows 真运行与截图/DPI/UIA 导航"]}
    (folder / "summary.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
