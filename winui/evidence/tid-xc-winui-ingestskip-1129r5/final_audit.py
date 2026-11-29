#!/usr/bin/env python3
"""核对本单源码、改前备份、既有撤销实现和接线边界；不构建、不接触真实素材。"""
from datetime import datetime
import hashlib
import json
from pathlib import Path
import subprocess
from xml.etree import ElementTree as ET
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
TASK = HERE.name


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    baseline = json.loads((HERE.parent / "tid-xc-winui-ingestskip-1129r4/baseline.json").read_text())
    checks = {}
    backups = ROOT / "winui/backups/tid-xc-winui-ingestskip-1129r4"
    checks["改前十件备份与接手快照一致"] = all(
        sha(backups / row["path"]) == row["sha256"] for row in baseline["sources"])
    checks["仍在指定分支"] = subprocess.check_output(
        ["git", "branch", "--show-current"], cwd=ROOT, text=True).strip() == "feat/winui-1127"
    for relative in ("src/MediaTools.Modules/Sorter/SortManifestSession.cs",
                     "src/MediaTools.Modules/Sorter/SortUndoService.cs"):
        original = subprocess.check_output(["git", "show", baseline["head"] + ":" + relative], cwd=ROOT)
        checks[relative + " 字节不变"] = (ROOT / relative).read_bytes() == original
    ui = ROOT / "winui/src/MediaTools.WinUI"
    tree = ET.parse(ui / "Pages/IngestPage.xaml")
    names = {node.attrib.get("{http://schemas.microsoft.com/winfx/2006/xaml}Name"): node for node in tree.iter()}
    checks["XML 默认关闭且页内接线"] = names["CopyXmlBox"].attrib.get("IsChecked") == "False" and names["CopyXmlBox"].attrib.get("Click") == "OnIngestOptionChanged"
    checks["拷贝并整理默认开启且页内接线"] = names["CopyAndSortToggle"].attrib.get("IsOn") == "True" and names["CopyAndSortToggle"].attrib.get("Toggled") == "OnIngestOptionChanged"
    ingest = (ui / "Pages/IngestPage.xaml.cs").read_text()
    sorter = (ui / "Pages/SorterPage.xaml.cs").read_text()
    checks["收卡后台只经共同生命周期完成"] = "new IngestBatchProcessor(_service, _tasks).CompleteAsync" in ingest and "_service.VerifyAsync(" not in ingest
    checks["上次结果来自应用数据目录"] = "_service.LoadLatestAsync()" in ingest and "new FileOpenPicker" not in ingest
    checks["完成屏只列校验坏文件"] = "Where(file => file.State == IngestState.Corrupt)" in ingest and "session.SkippedSummary" in ingest
    checks["整理页共用入口且不另起整理实现"] = "_tasks.SortAsync(" in sorter and "_tasks.MutateAsync(" in sorter and "new SortUndoService().Undo(" in sorter and "new SorterService()" not in sorter
    sources = {row["path"]: sha(ROOT / row["path"]) for row in baseline["sources"]}
    report = {"task": TASK, "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(),
              "result": "PASS_STATIC_SCOPE_ONLY" if all(checks.values()) else "FAIL",
              "checks": checks, "source_sha256": sources,
              "not_run": ["MSBuild/全量构建", "Windows 原生 WinUI/XAML 构建", "Windows 界面与截图", "真实卡读数"],
              "note": ".deja 不参与任何检查或门禁；动态功能结论另见 run_checks.py 结果。"}
    (HERE / "audit.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    for name, passed in checks.items():
        print(("PASS " if passed else "FAIL ") + name)
    return 0 if all(checks.values()) else 1


if __name__ == "__main__":
    raise SystemExit(main())
