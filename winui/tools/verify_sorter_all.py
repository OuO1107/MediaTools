#!/usr/bin/env python3
"""段 2 可复用的有界验证入口；只做静态检查、局部片段与非 UI 自测，不构建 WinUI。"""

from datetime import datetime
import hashlib
import json
from pathlib import Path
import subprocess
import sys
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
TASK = "tid-xc-winui-s2-1127"


def main():
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    evidence = WINUI / "evidence" / TASK / ("checks-" + stamp)
    evidence.mkdir(parents=True)
    commands = [
        ("sorter-static", [sys.executable, "-I", "tools/verify_sorter.py"]),
        ("settings-static", [sys.executable, "-I", "tools/verify_settings.py"]),
        ("skeleton-static", [sys.executable, "-I", "tools/verify_skeleton.py"]),
        ("sorter-support", [sys.executable, "-I", "tools/run_sorter_selftest.py"]),
        ("settings-store", [sys.executable, "-I", "tools/run_settings_selftest.py"]),
        ("sdk-api-fragment", [sys.executable, "-I", "tools/run_sorter_api_smoke.py"]),
        ("python-regression", [sys.executable, "-I", "-m", "unittest", "discover", "-s", "tools", "-p", "test_verify_*.py", "-v"]),
        ("python-types", ["pyright", "tools/verify_sorter.py", "tools/test_verify_sorter.py",
                          "tools/run_sorter_selftest.py", "tools/run_sorter_api_smoke.py", "tools/verify_sorter_all.py"]),
    ]
    results = []
    for label, command in commands:
        try:
            output = subprocess.run(command, cwd=WINUI, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                    text=True, timeout=240)
            text = output.stdout
            code = output.returncode
        except (OSError, subprocess.TimeoutExpired) as error:
            text = str(error)
            code = -1
        target = evidence / (label + ".txt")
        target.write_text(text, encoding="utf-8")
        results.append({"label": label, "command": command, "returncode": code,
                        "output": str(target.relative_to(WINUI)),
                        "sha256": hashlib.sha256(target.read_bytes()).hexdigest()})
        print(f"{label}: {'PASS' if code == 0 else 'FAIL'} (rc={code})", flush=True)
    report = {"task_id": TASK, "at": stamp, "steps": results,
              "result": "PASS_NON_UI_ONLY" if all(r["returncode"] == 0 for r in results) else "FAIL",
              "not_run": ["项目还原/MSBuild/WinUI/XAML 构建", "实际整理或撤销", "Windows 选目录/拖放/UI/截图"]}
    target = evidence / "summary.json"
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("证据：" + str(target.relative_to(WINUI)))
    return 0 if report["result"] == "PASS_NON_UI_ONLY" else 1


if __name__ == "__main__":
    sys.exit(main())
