#!/usr/bin/env python3
"""核对启动探针的范围、改前备份与最近一次 csc 输入；不构建、不运行 WinUI。"""

import ast
from datetime import datetime
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
BASELINE = "748fa5356a5a5a90eb16aa01e58ca4de7d4de76e"
FILES = ["winui/src/MediaTools.WinUI/App.xaml.cs", "winui/src/MediaTools.WinUI/MainWindow.xaml.cs",
         "winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs"]


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    assert git("branch", "--show-current").decode().strip() == "feat/winui-1127"
    changed = set(git("diff", "--name-only", BASELINE, "--", "winui/src", "src").decode().splitlines())
    assert changed == set(FILES), "生产修改越过三件启动路径：" + str(changed)
    existing = git("diff", "--binary", BASELINE, "--", ".", *[f":(exclude){p}" for p in FILES],
                   ":(exclude)winui/evidence/tid-xc-winui-startcrash-1129/**",
                   ":(exclude)winui/backups/tid-xc-winui-startcrash-1129/**")
    assert existing == (BASE / "existing-worktree.patch").read_bytes(), "既有工作区改动发生变化。"
    backup = ROOT / "winui/backups/tid-xc-winui-startcrash-1129"
    manifest = json.loads((backup / "BACKUP-MANIFEST.json").read_text())
    for row in manifest["files"]:
        assert sha(ROOT / row["backup"]) == row["sha256"]
        assert hashlib.sha256(git("show", BASELINE + ":" + row["file"])).hexdigest() == row["sha256"]
    ingest = FILES[2]
    old, new = (backup / ingest).read_text(), (ROOT / ingest).read_text()
    assert old.split("        public IngestPage()")[0] == new.split("        public IngestPage()")[0]
    assert old.split("        protected override void OnNavigatedTo", 1)[1] == new.split("        protected override void OnNavigatedTo", 1)[1]
    protected = ["winui/src/MediaTools.Windows/MediaTools.Windows.csproj",
                 "winui/src/MediaTools.WinUI/MediaTools.WinUI.csproj", "src/MediaTools.Modules/Sorter/SorterService.cs"]
    for path in protected:
        assert (ROOT / path).read_bytes() == git("show", BASELINE + ":" + path), "禁改目标变化：" + path
    latest = sorted(BASE.glob("verify-*/report.json"))[-1]
    check = json.loads(latest.read_text())
    assert check["result"] == "PASS_CSC_SPLIT_ASSEMBLIES_AND_LOGGER_ONLY"
    assert all(sha(ROOT / p) == value for p, value in check["sources"].items()), "最终 csc 输入不匹配。"
    assert all(sha(ROOT / p) == value for p, value in check["references"].items()), "最终 csc 引用不匹配。"
    assert all(sha(ROOT / p) == check["sources"][p] for p in FILES)
    command = ["git", "-c", "core.whitespace=cr-at-eol", "diff", "--check", BASELINE, "--", *FILES]
    whitespace = subprocess.run(command, cwd=ROOT, capture_output=True, text=True)
    assert whitespace.returncode == 0, whitespace.stdout + whitespace.stderr
    for path in BASE.glob("*.py"):
        ast.parse(path.read_text())
    assert (BASE / "Collect-StartupCrash.ps1").read_bytes().startswith(b"\xef\xbb\xbf"), "PowerShell 中文脚本 BOM 丢失。"
    (BASE / "startup-probe.diff").write_bytes(git("diff", "--binary", BASELINE, "--", *FILES))
    report = {
        "task_id": "tid-xc-winui-startcrash-1129", "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(),
        "baseline": BASELINE, "head_at_audit": git("rev-parse", "HEAD").decode().strip(), "branch": "feat/winui-1127",
        "result": "PASS_LOCAL_SCOPE_AND_INPUT_INTEGRITY_ONLY", "production_files": {p: sha(ROOT / p) for p in FILES},
        "existing_user_changes_preserved": [".gitignore"], "ingest_outside_constructor_unchanged": True,
        "protected_visibility_friend_and_report_code_unchanged": True, "backups_match_baseline": True,
        "last_verification": str(latest.relative_to(ROOT)), "csc_inputs_and_references_still_match": True,
        "whitespace_check": {"command": command, "returncode": whitespace.returncode}, "python_ast": "PASS",
        "powershell_runtime_available": bool(shutil.which("pwsh") or shutil.which("powershell")),
        "not_run": ["Windows/PowerShell运行", "原0xC000027B复现/消除", "主窗实显/五页导航/截图"],
        "evidence_files": {str(p.relative_to(ROOT)): sha(p) for p in sorted(BASE.iterdir())
                           if p.is_file() and p.name not in {"FINAL-AUDIT.json", "git-start.z", "existing-worktree.patch"}}}
    (BASE / "FINAL-AUDIT.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print("PASS：三件范围、Ingest仅构造、禁改目标/用户旧改动、备份/最终csc输入一致、Python AST、CRLF规范。")
    print("未验：Windows/PowerShell运行、原闪退、主窗实显与五页导航。")
    print("证据：" + str((BASE / "FINAL-AUDIT.json").relative_to(ROOT)))


if __name__ == "__main__":
    main()
