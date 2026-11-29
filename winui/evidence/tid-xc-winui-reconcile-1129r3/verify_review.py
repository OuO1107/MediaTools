#!/usr/bin/env python3
"""同一入口先红后绿：真实服务收尾故障/Python环境/残缺日志，加原生页面静态接线检查。"""
import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

E = Path(__file__).resolve().parent
ROOT = E.parents[2]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline-report", type=Path, required=True)
    parser.add_argument("--phase", choices=("red", "green"), required=True)
    args = parser.parse_args()
    baseline = json.loads(args.baseline_report.read_text())
    command = next(step["command"] for step in baseline["steps"] if step["label"].startswith("本单展示/服务局部csc"))
    host, compiler = command[:2]
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = E / ("review-" + args.phase + "-" + stamp)
    work.mkdir()
    target = work / "ReviewRegression.dll"
    source = E / "ReviewRegressionSelfTest.cs"
    lines = Path(command[-1].removeprefix("@")).read_text().splitlines()
    lines = ['-out:"' + str(target) + '"' if line.startswith("-out:") else
             '"' + str(source) + '"' if line.endswith('/RestoreSelfTest.cs"') else line for line in lines]
    response = work / "compile.rsp"
    response.write_text("\n".join(lines) + "\n")
    report: dict[str, object] = {"phase": args.phase, "task_id": "tid-xc-winui-sorttlrestore-1129r4", "steps": []}
    steps = []
    report["steps"] = steps
    env = dict(os.environ, TZ="Asia/Shanghai", DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    for name in ("home", "config", "tmp"):
        (work / name).mkdir()
    env.update(HOME=str(work / "home"), XDG_CONFIG_HOME=str(work / "config"), TMPDIR=str(work / "tmp"), DOTNET_CLI_HOME=str(work / "home"))

    def run(label, argv):
        result = subprocess.run(list(map(str, argv)), cwd=ROOT, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
        steps.append({"label": label, "command": list(map(str, argv)), "rc": result.returncode, "output": result.stdout})
        print(label + ": rc=" + str(result.returncode) + "\n" + result.stdout, flush=True)
        return result

    try:
        if run("复核回归局部csc", [host, compiler, "-noconfig", "@" + str(response)]).returncode:
            raise RuntimeError("编译失败")
        target.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
        native = run("真实边界复现", [host, target, work / "fixtures", shutil.which("python3")])
        pages = ROOT / "winui/src/MediaTools.WinUI/Pages"
        sorter = (pages / "SorterPage.xaml.cs").read_text()
        timeline = (pages / "TimelinePage.xaml.cs").read_text()
        scan = sorter.split("private async void OnScan(", 1)[1].split("private async void OnStart(", 1)[0]
        start = sorter.split("private async void OnStart(", 1)[1].split("private async void OnUndo(", 1)[0]
        p = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
        x = "{http://schemas.microsoft.com/winfx/2006/xaml}"
        lists = [node for node in ET.parse(pages / "SorterPage.xaml").iter(p + "ListView") if node.get(x + "Name") == "ScanGroups"]
        contracts = {
            "整理扫描与直跑保持原自动工具选择": "ToolOptions tools = new ToolOptions();" in scan and "_tasks.SortAsync(sorter, root, options, null," in start and "var tools = new ToolOptions();" in (ROOT / "winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs").read_text(),
            "扫描不重置上批整理结果与日志": "priorState" in scan and "ShowState(SorterViewState.Waiting)" not in scan and "ShowDetails(feedback" not in scan,
            "扫描列表有限视口，聚合在后台任务内": bool(lists and lists[0].get("MaxHeight")) and "Groups: SorterPageSupport.BuildScanGroups(summary)" in scan,
            "忙时回页挂起检查，解锁统一补查": "_pythonCheckPending = true;" in timeline and "_isActive && _pythonCheckPending && !IsLocked" in timeline,
            "缓存状态不冒称实际命中": "将尝试复用" in start and "扫描已用于本次整理" not in start,
            "异常收尾按本批精确CSV路径留存": "sorter.LastReportPath" in start and "runReport.PreserveFileReport" in start,
            "残缺日志的文件名与入口不冒称完整": "runReport.LogIncomplete" in start and "打开不完整运行日志 CSV" in start,
        }
        report["static_page_contracts_not_ui_runtime"] = contracts
        report["source_hashes"] = {str(path): hashlib.sha256(path.read_bytes()).hexdigest() for path in
                                    (pages / "SorterPage.xaml", pages / "SorterPage.xaml.cs", pages / "SorterPageSupport.cs",
                                     pages / "TimelinePage.xaml.cs", pages / "TimelinePageSupport.cs", ROOT / "src/MediaTools.Modules/Sorter/SorterService.cs", source)}
        for label, passed in contracts.items():
            print(("PASS " if passed else "FAIL ") + label)
        if args.phase == "red":
            if native.returncode != 1 or "failures=3" not in native.stdout or all(contracts.values()):
                raise RuntimeError("未按预期复现三个真实边界失败及页面接线缺口")
            report["result"] = "RED_REPRODUCED_NOT_A_PASS"
        else:
            if native.returncode or not all(contracts.values()):
                raise RuntimeError("仍有复核回归未通过")
            report["result"] = "PASS_NON_WINDOWS_ONLY"
        code = 0
    except (OSError, RuntimeError, ValueError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        code = 1
    (work / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print("证据：" + str(work / "report.json"))
    return code


if __name__ == "__main__":
    sys.exit(main())
