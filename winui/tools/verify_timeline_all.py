#!/usr/bin/env python3
"""段 4 有界总入口：实页合同、局部 csc 与段0–3当前工作树回归；不构建或真转换。"""

from datetime import datetime
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-s4-1127"


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def archive_regressions(evidence: Path, started: float) -> dict[str, str]:
    """旧入口保留原落点；将本轮新产生的报告与原始日志另存本段，不混用历史 PASS。"""
    archived = {}
    for task in ("tid-xc-winui-s1-1127", "tid-xc-winui-s2-1127", "tid-xc-winui-s3-1127"):
        source = WINUI / "evidence" / task
        for path in sorted(source.rglob("*")):
            if not path.is_file() or path.suffix not in {".json", ".txt"} or path.stat().st_mtime < started:
                continue
            relative = Path(task) / path.relative_to(source)
            target = evidence / "prior-stages" / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(path, target)
            archived[str(relative)] = digest(target)
    return archived


def main() -> int:
    now = datetime.now(ZoneInfo("Asia/Shanghai"))
    stamp = now.strftime("%Y%m%d-%H%M%S-%f")
    evidence = WINUI / "evidence" / TASK / ("checks-" + stamp)
    evidence.mkdir(parents=True)
    commands = [
        ("timeline-static", [sys.executable, "-I", "-B", "tools/verify_timeline.py"]),
        ("timeline-support", [sys.executable, "-I", "-B", "tools/run_timeline_checks.py", "--mode", "support", "--report", str(evidence / "support.json")]),
        ("timeline-ui-csharp-types-and-events", [sys.executable, "-I", "-B", "tools/run_timeline_checks.py", "--mode", "ui-types", "--report", str(evidence / "ui-types.json")]),
        ("s0-s1-s2-s3-regression", [sys.executable, "-I", "-B", "tools/verify_ingest_all.py"]),
        ("s1-all-regression", [sys.executable, "-I", "-B", "tools/verify_settings_all.py"]),
        ("timeline-python-types", ["pyright", *["tools/" + p for p in (
            "timeline_contract.py", "verify_timeline.py", "test_verify_timeline.py", "run_timeline_checks.py", "verify_timeline_all.py")]]),
    ]
    results = []
    for label, command in commands:
        try:
            run = subprocess.run(command, cwd=WINUI, text=True, stdout=subprocess.PIPE,
                                 stderr=subprocess.STDOUT, timeout=480)
            code, output = run.returncode, run.stdout
        except (OSError, subprocess.TimeoutExpired) as error:
            code, output = -1, str(error)
        log = evidence / (label + ".txt")
        log.write_text(output)
        results.append({"label": label, "command": command, "returncode": code,
                        "output": str(log.relative_to(WINUI)), "sha256": digest(log)})
        print(f"{label}: {'PASS' if code == 0 else 'FAIL'} (rc={code})", flush=True)
    report = {"task_id": TASK, "at": stamp, "steps": results,
              "result": "PASS_NON_WINDOWS_ONLY" if all(r["returncode"] == 0 for r in results) else "FAIL",
              "not_run": ["Windows完整构建/XAML编译", "真实剪映/DLL/Python转换与取消", "Windows UI/Explorer/深浅主题截图"]}
    # 本轮明确报告绑定源码和引用，不从历史 glob 猜最近一次成功。
    integrity = {"sources_match_csc": True, "references_match_csc": True, "reports": {}}
    for mode in ("support", "ui-types"):
        target = evidence / (mode + ".json")
        if not target.is_file():
            integrity["sources_match_csc"] = False
            continue
        source_report = json.loads(target.read_text())
        integrity["reports"][mode] = {"path": str(target.relative_to(WINUI)), "sha256": digest(target)}
        if source_report.get("result") != "PASS_NON_WINDOWS_ONLY":
            integrity["sources_match_csc"] = False
        for relative, sha in source_report.get("sources", {}).items():
            if digest(ROOT / relative) != sha:
                integrity["sources_match_csc"] = False
        for relative, sha in source_report.get("references", {}).items():
            if digest(ROOT / relative) != sha:
                integrity["references_match_csc"] = False
    if not integrity["sources_match_csc"] or not integrity["references_match_csc"]:
        report["result"] = "FAIL_STALE_CSHARP_EVIDENCE"
    report["integrity"] = integrity
    try:
        report["prior_stage_evidence"] = archive_regressions(evidence, now.timestamp())
        if not report["prior_stage_evidence"]:
            raise OSError("本轮没有可归档的前段证据")
    except OSError as error:
        report.update(result="FAIL_EVIDENCE_ARCHIVE", archive_error=str(error))
    target = evidence / "summary.json"
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print("证据：" + str(target.relative_to(WINUI)))
    return 0 if report["result"] == "PASS_NON_WINDOWS_ONLY" else 1


if __name__ == "__main__":
    sys.exit(main())
