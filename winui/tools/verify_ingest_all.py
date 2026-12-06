#!/usr/bin/env python3
"""段 3 有界验证总入口：新合同/局部csc/隔离文件夹具与既有段0/1/2回归；不构建应用。"""

from datetime import datetime
import hashlib
import json
from pathlib import Path
import subprocess
import sys
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
TASK = "tid-xc-winui-s3-1127"


def main():
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    evidence = WINUI / "evidence" / TASK / ("checks-" + stamp)
    evidence.mkdir(parents=True)
    commands = [
        ("ingest-static", [sys.executable, "-I", "tools/verify_ingest.py"]),
        ("ingest-service", [sys.executable, "-I", "tools/run_ingest_checks.py", "--mode", "service"]),
        ("ingest-ui-csharp-types", [sys.executable, "-I", "tools/run_ingest_checks.py", "--mode", "ui-types"]),
        ("s0-s1-s2-regression", [sys.executable, "-I", "tools/verify_sorter_all.py"]),
        ("ingest-python-types", ["pyright", "tools/ingest_contract.py", "tools/verify_ingest.py", "tools/test_verify_ingest.py",
                                 "tools/run_ingest_checks.py", "tools/verify_ingest_all.py"]),
    ]
    results = []
    for label, command in commands:
        try:
            output = subprocess.run(command, cwd=WINUI, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                    text=True, timeout=480)
            text = output.stdout
            code = output.returncode
        except (OSError, subprocess.TimeoutExpired) as error:
            text = str(error)
            code = -1
        target = evidence / (label + ".txt")
        target.write_text(text, encoding="utf-8")
        results.append({"label": label, "command": command, "returncode": code,
                        "output": str(target.relative_to(WINUI)), "sha256": hashlib.sha256(target.read_bytes()).hexdigest()})
        print(f"{label}: {'PASS' if code == 0 else 'FAIL'} (rc={code})", flush=True)
    report = {"task_id": TASK, "at": stamp, "steps": results,
              "result": "PASS_NON_WINDOWS_ONLY" if all(r["returncode"] == 0 for r in results) else "FAIL",
              "not_run": ["项目还原/MSBuild/WinUI/XAML 构建", "Windows真卡与真实素材拷贝", "Windows亮暗主题/DPI/UIA/截图"]}
    # 封存本轮被实际 csc 检查的源码哈希，避免拿旧成功日志为新源码背书。
    integrity = {"task_id": TASK, "at": stamp, "summary": str((evidence / "summary.json").relative_to(WINUI)),
                 "source_hashes_match_last_csc": True, "files": {}}
    for mode in ("service", "ui-types"):
        source_reports = sorted((WINUI / "evidence" / TASK).glob(mode + "-*.json"))
        if not source_reports:
            integrity["source_hashes_match_last_csc"] = False
            continue
        source_report = json.loads(source_reports[-1].read_text())
        if source_report.get("result") != "PASS_NON_WINDOWS_ONLY":
            integrity["source_hashes_match_last_csc"] = False
        for relative, expected in source_report.get("sources", {}).items():
            actual = hashlib.sha256((WINUI.parent / relative).read_bytes()).hexdigest()
            integrity["files"][relative] = actual
            if actual != expected:
                integrity["source_hashes_match_last_csc"] = False
    if not integrity["source_hashes_match_last_csc"]:
        report["result"] = "FAIL_STALE_CSHARP_EVIDENCE"
    (WINUI / "evidence" / TASK / "final-integrity.json").write_text(
        json.dumps(integrity, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    target = evidence / "summary.json"
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("证据：" + str(target.relative_to(WINUI)))
    return 0 if report["result"] == "PASS_NON_WINDOWS_ONLY" else 1


if __name__ == "__main__":
    sys.exit(main())
