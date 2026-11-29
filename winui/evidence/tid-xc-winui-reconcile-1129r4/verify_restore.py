#!/usr/bin/env python3
"""本单可重复轻量自检：局部csc、真实Scan/Run夹具、CSV、Python；不构建WinUI。"""
import argparse
import csv
from datetime import datetime
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

EVIDENCE = Path(__file__).resolve().parent
ROOT = EVIDENCE.parents[2]
WINUI = ROOT / "winui"
INPUTS = EVIDENCE.parent / "tid-xc-winui-reconcile-1129r3"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sdk-winui", type=Path, default=Path("/home/hatch/workspace/fish/wt-mediatools-winui/winui"))
    parser.add_argument("--settings-ui", type=Path, default=Path("/home/hatch/workspace/fish/wt-settings/winui/src/MediaTools.WinUI"))
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = EVIDENCE / ("check-" + stamp)
    work.mkdir()
    for name in ("home", "config", "tmp"):
        (work / name).mkdir()
    report = {"task_id": "tid-xc-winui-reconcile-1129r4", "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(),
              "steps": [], "not_run": ["MSBuild/项目还原/WinUI或XAML构建", "Windows真机界面/设置跳转/打开报告/截图", "准确模式实际Python搬运"]}
    env = dict(os.environ)
    env.update(HOME=str(work / "home"), XDG_CONFIG_HOME=str(work / "config"), TMPDIR=str(work / "tmp"),
               DOTNET_CLI_HOME=str(work / "home"), DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", PYTHONDONTWRITEBYTECODE="1", TZ="Asia/Shanghai")

    def run(label, command, expected=0, timeout=90):
        result = subprocess.run(list(map(str, command)), cwd=work, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=timeout)
        report["steps"].append({"label": label, "command": list(map(str, command)), "returncode": result.returncode, "output": result.stdout})
        print(label + ": rc=" + str(result.returncode), flush=True)
        print(result.stdout, end="", flush=True)
        if result.returncode != expected:
            raise RuntimeError(label + "失败（预期rc=" + str(expected) + "）")
        return result.stdout

    try:
        host = args.sdk_winui / ".tools/dotnet-10.0.100/dotnet"
        compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
        netrefs = sorted((host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
        if not compiler.is_file() or not netrefs:
            raise RuntimeError("既有SDK缺失；不安装、不下载。")
        ffmpeg, ffprobe, python = shutil.which("ffmpeg"), shutil.which("ffprobe"), shutil.which("python3")
        if not all((ffmpeg, ffprobe, python)):
            raise RuntimeError("夹具需要现有ffmpeg/ffprobe/python3；不安装。")
        fixtures = work / "fixtures"
        fixtures.mkdir()
        for group, specs in (("261129", (("horizontal", "160x90"), ("vertical", "90x160"), ("square", "128x128"))),
                             ("261130", (("horizontal2", "160x90"),))):
            folder = fixtures / "scan-run" / group
            folder.mkdir(parents=True)
            for name, size in specs:
                path = folder / (name + ".mp4")
                run("生成真实小视频 " + group + "/" + name, [ffmpeg, "-nostdin", "-v", "error", "-f", "lavfi", "-i",
                    "color=c=black:s=" + size + ":d=0.1", "-frames:v", "1", "-c:v", "mpeg4", path])
            run("生成真实图片 " + group, [ffmpeg, "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=white:s=32x32:d=0.1",
                "-frames:v", "1", "-threads", "1", folder / "image.jpg"])
        for name in ("changed", "direct"):
            (fixtures / name).mkdir()
        shutil.copy2(fixtures / "scan-run/261129/horizontal.mp4", fixtures / "changed/horizontal.mp4")
        shutil.copy2(fixtures / "scan-run/261129/image.jpg", fixtures / "direct/image.jpg")
        old = datetime.now().timestamp() - 10
        for path in fixtures.rglob("*"):
            if path.is_file():
                os.utime(path, (old, old))

        def linked_sources(project):
            projectfile = WINUI / "src" / project / (project + ".csproj")
            return [(projectfile.parent / node.attrib["Include"].replace("\\", "/")).resolve()
                    for node in ET.parse(projectfile).findall("./ItemGroup/Compile")]

        shared = linked_sources("MediaTools.Shared")
        services = [path for path in linked_sources("MediaTools.Services") if "/Sorter/" in str(path)
                    or "/Resolve/" in str(path) or path.name == "PythonProgress.cs"]
        pages = WINUI / "src/MediaTools.WinUI/Pages"
        support = [pages / "SorterPageSupport.cs", pages / "TimelinePageSupport.cs"]
        sources = shared + services + support + [INPUTS / "RestoreSelfTest.cs"]
        source_hashes = {str(path): sha(path) for path in sources}
        report["support_sources"] = source_hashes

        def compile_cs(label, sources, refs, name, exe=False, main_class=None):
            target = work / (name + ".dll")
            rsp = work / (name + ".rsp")
            options = ["-nologo", "-nostdlib+", "-target:" + ("exe" if exe else "library"), "-langversion:14", "-nullable:disable",
                       "-warnaserror+", "-nowarn:1701,1702", '-out:"' + str(target) + '"']
            if main_class:
                options.append("-main:" + main_class)
            options += ['-reference:"' + str(path) + '"' for path in refs]
            options += ['"' + str(path) + '"' for path in sources]
            rsp.write_text("\n".join(options) + "\n")
            run(label, [host, compiler, "-noconfig", "@" + str(rsp)])
            if exe:
                target.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
                    "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
            return target

        tests = compile_cs("本单展示/服务局部csc（警告视为错误）", sources, netrefs, "RestoreSelfTest", exe=True)
        run("真实扫描/整理/CSV/Python自测", [host, tests, fixtures, ffprobe, python], timeout=120)
        paths = json.loads((fixtures / "report-paths.json").read_text())
        with Path(paths["LogPath"]).open(encoding="utf-8-sig", newline="") as stream:
            rows = list(csv.reader(stream))
        expected = json.loads((fixtures / "expected-log.json").read_text())
        assert rows[0] == ["时间", "运行日志"]
        assert [row[1] for row in rows[1:]] == expected, "CSV与服务同源完整日志不一致"
        for row in rows[1:]:
            assert len(row) == 2
            offset = datetime.fromisoformat(row[0]).utcoffset()
            assert offset is not None and offset.total_seconds() == 28800
        burst = Path((fixtures / "burst-path.txt").read_text())
        with burst.open(encoding="utf-8-sig", newline="") as stream:
            burstrows = list(csv.reader(stream))
        assert len(burstrows) == 1001 and len({row[1] for row in burstrows[1:]}) == 1000
        report["csv"] = {"source_log_rows": len(expected), "csv_rows": len(rows) - 1, "concurrent_rows": len(burstrows) - 1,
                         "legacy_source_sha256": sha(Path(paths["ReportPath"])), "legacy_copy_sha256": sha(Path(paths["FileReportPath"]))}
        print("PASS CSV逐行同源、引号/换行/中文、并发1000行与原版报告哈希")

        regression = compile_cs("既有Sorter反馈自测局部csc", shared + services + support + [WINUI / "tests/SorterPageSupportSelfTest.cs"],
                                netrefs, "SorterRegression", exe=True)
        run("既有Sorter反馈/取消/有界进度回归", [host, regression])

        sorter = ET.parse(pages / "SorterPage.xaml")
        timeline = ET.parse(pages / "TimelinePage.xaml")
        sorter_names = {node.get(X + "Name"): node for node in sorter.iter() if node.get(X + "Name")}
        assert sorter_names["ScanButton"].get("Click") == "OnScan"
        assert sorter_names["StartButton"].get("Click") == "OnStart"
        assert all(name in sorter_names for name in ("ScanStateText", "ScanGroups", "CsvReportNameText", "OpenCsvReportButton", "OpenRunLogButton"))
        expected_card = ["已知限制", "以下剪映内容无法转成 XML，会以标记形式保留在原位置，需要你在达芬奇里手工还原：", "变速 · 转场 · 蒙版 · 滤镜 · 贴纸 · 文字样式 · 剪映模板"]
        texts = [node.get("Text") for node in timeline.iter(P + "TextBlock")]
        assert all(text in texts for text in expected_card)
        legacy = Path("/home/hatch/workspace/MediaTools/src/MediaTools.App/Views/ResolveView.cs").read_text()
        assert all(text in legacy for text in expected_card), "已知限制与指定老代码不一致"
        source = (pages / "TimelinePage.xaml.cs").read_text()
        assert 'Frame.Navigate(typeof(SettingsPage), "tools")' in source and "_settings.Snapshot.Tools" in source
        assert "尚无手动指定" not in source + (pages / "TimelinePageSupport.cs").read_text()
        report["xaml_contract"] = "PASS（仅结构/原文/接线，不是WinUI运行验收）"

        # 复用项目已有生成器；只生成真实类型字段与事件签名，不伪造原生API。
        spec = importlib.util.spec_from_file_location("settings_generator", INPUTS / "run_settings_checks.py")
        if spec is None or spec.loader is None:
            raise RuntimeError("既有XAML字段生成器不可加载。")
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        generated = work / "XamlGeneratedFields.cs"
        ui = WINUI / "src/MediaTools.WinUI"
        module.generate_fields(ui, generated)
        uisources = list(ui.rglob("*.cs"))
        # 合后模型和颜色类型已在 uisources 内，绝不借副本替代。
        uisources += shared + linked_sources("MediaTools.Services") + linked_sources("MediaTools.Windows") + [generated]
        uirefs = netrefs + [args.sdk_winui / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll"]
        uirefs += sorted((args.sdk_winui / ".tools/sorter-api-s2").glob("*/Microsoft*.dll"))
        uirefs += sorted((args.sdk_winui / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll"))
        uirefs += sorted((INPUTS / "reference-packages").glob("download-*/extracted/lib/net10.0*/*.dll"))
        report["ui_sources"] = {str(path): sha(path) for path in uisources}
        report["ui_references"] = {str(path): sha(path) for path in uirefs}
        compile_cs("真实2.7.0 SDK页面类型/事件签名集成csc（只读引用设置单Tools模型）", uisources, uirefs, "RestoreUiTypes")

        bad = work / "NegativeControl.cs"
        bad.write_text("#error 负控必须失败\n")
        run("csc负控", [host, compiler, "-noconfig", "-nologo", "-target:library", "-out:" + str(work / "NegativeControl.dll"), bad], expected=1)
        assert all(sha(Path(path)) == digest for path, digest in source_hashes.items()), "自测期间源码变更"
        baseline = json.loads((EVIDENCE / "baseline.json").read_text())["tracked_sha256"]
        changed = [path for path, digest in baseline.items() if sha(ROOT / path) != digest]
        expected_paths = set(['src/MediaTools.Modules/Sorter/SorterService.cs', 'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs', 'winui/src/MediaTools.WinUI/Pages/SorterPageSupport.cs'])
        assert set(changed) <= expected_paths, "出现越界源码改动"
        report["changed_source_files"] = changed
        report["result"] = "PASS_NON_WINDOWS_ONLY"
        code = 0
    except (OSError, RuntimeError, AssertionError, subprocess.TimeoutExpired, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    (work / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print("证据：" + str(work / "report.json"))
    return code


if __name__ == "__main__":
    sys.exit(main())
