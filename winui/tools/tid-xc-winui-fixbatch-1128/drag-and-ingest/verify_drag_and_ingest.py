#!/usr/bin/env python3
"""本单源码契约／真实 SDK 局部 csc／模拟 UI 边界自检；不构建或运行 WinUI。"""

import argparse
from datetime import datetime
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

TOOLS = Path(__file__).resolve().parent
ROOT = TOOLS.parents[3]
WINUI = ROOT / "winui"
UI = WINUI / "src/MediaTools.WinUI"
BACKUP = WINUI / "backups/tid-xc-winui-fixbatch-1128/drag-and-ingest-ui"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
FILES = ("MainWindow.xaml", "MainWindow.xaml.cs", "Pages/IngestPage.xaml", "Pages/IngestPage.xaml.cs")


def method(source, name):
    match = re.search(r"\b" + name + r"\s*\([^;{}]*\)\s*\{", source)
    if not match:
        raise ValueError("没有方法：" + name)
    start = match.end() - 1
    depth = 0
    for end in range(start, len(source)):
        if source[end] == "{":
            depth += 1
        elif source[end] == "}":
            depth -= 1
            if depth == 0:
                return source[start:end + 1]
    raise ValueError("方法体不完整：" + name)


def check_sources(base):
    shell = ET.parse(base / FILES[0])
    shell_cs = (base / FILES[1]).read_text()
    ingest = ET.parse(base / FILES[2])
    ingest_cs = (base / FILES[3]).read_text()
    checks = []

    def check(label, condition):
        checks.append({"label": label, "passed": bool(condition)})
        print(("PASS " if condition else "FAIL ") + label)

    check("标题栏可见图标移除", shell.find(".//" + P + "TitleBar.IconSource") is None)
    check("Mica 保留", shell.find(".//" + P + "MicaBackdrop") is not None)
    button = shell.find(".//" + P + "TitleBar.LeftHeader/" + P + "Button")
    check("LeftHeader 真 Button 与原 Click/UIA 身份保留", button is not None
          and button.get("Click") == "OnTitleBarPaneToggleClick"
          and button.get("AutomationProperties.AutomationId") == "TitleBarPaneToggleButton")
    check("SetTitleBar 仅一次且无手工区域覆盖", shell_cs.count("SetTitleBar(AppTitleBar)") == 1
          and not re.search(r"SetRegionRects|SetDragRectangles|InputNonClientPointerSource", shell_cs))
    check("r4 主题链完整字节保留", all(method(shell_cs, name) == method((BACKUP / FILES[1]).read_text(), name)
          for name in ("OnShellActivated", "OnShellActualThemeChanged", "UpdateTitleBarColors")))
    check("删除外壳 S0 假接收", "OnShellDrop" not in shell_cs and "OnShellDragOver" not in shell_cs
          and not any(node.get("Drop") == "OnShellDrop" for node in shell.iter()))
    grid = ingest.getroot().find(P + "Grid")
    check("收卡透明页面目标有 AllowDrop/DragOver/Drop", grid is not None and grid.get("Background") == "Transparent"
          and grid.get("AllowDrop") == "True" and grid.get("DragOver") == "OnPageDragOver" and grid.get("Drop") == "OnPageDrop")
    check("明确目的地而非来源卡语义", any(node.get("Text") == "拖入文件夹设为拷入目的地" for node in ingest.iter()))
    checkbox = next((node for node in ingest.iter() if node.get(X + "Name") == "OpenAfterBox"), None)
    check("原生 CheckBox 默认勾选并接 Click", checkbox is not None and checkbox.tag == P + "CheckBox"
          and checkbox.get("IsChecked") == "True" and checkbox.get("Click") == "OnOpenAfterChanged")
    try:
        drag = method(ingest_cs, "OnPageDrop")
        check("拖放只选单文件夹、总完成 deferral、不启动任务", "GetStorageItemsAsync" in drag
              and "items.Count != 1" in drag and "StorageFolder" in drag and "_customDestination" in drag
              and "deferral.Complete()" in drag and "finally" in drag
              and not re.search(r"StartAsync|RetryAsync|DriveSelector.SelectedItem\s*=", drag))
        save = method(ingest_cs, "OnOpenAfterChanged")
        check("选项通过 Snapshot/Save 并回滚失败", "_settings.Snapshot" in save and "_settings.Save(" in save
              and "IngestOpenOutputFolder" in save and "catch" in save)
        auto = method(ingest_cs, "AutoOpenVerifiedDirectoriesAsync")
        check("自动打开仅全通过/已勾选/无取消，用实际 Directories", "AllVerified" in auto and "!openAfter" in auto
              and "cancellationRequested" in auto and ".Directories" in auto and "_preview" not in auto
              and "DestinationText" not in auto)
        check("首轮与重拷均在 EndOperation 后自动打开", all("AutoOpenVerifiedDirectoriesAsync" in method(ingest_cs, name)
              and method(ingest_cs, name).index("EndOperation()") < method(ingest_cs, name).index("AutoOpenVerifiedDirectoriesAsync")
              for name in ("OnStart", "OnRetry")))
    except ValueError as error:
        check(str(error), False)
    return checks


def fields(xaml, real):
    tree = ET.parse(xaml)
    class_name = tree.getroot().get(X + "Class")
    if class_name is None:
        raise ValueError("XAML 缺少 x:Class：" + str(xaml))
    namespace, name = class_name.rsplit(".", 1)
    declarations, wires = [], []
    events = {"Click", "SelectionChanged", "DragOver", "Drop", "Navigated"}
    for index, node in enumerate(tree.iter()):
        if not node.tag.startswith(P):
            continue
        kind = "Microsoft.UI.Xaml.Controls." + node.tag.removeprefix(P)
        field = node.get(X + "Name")
        if field:
            declarations.append(f"private {kind} {field} = " + ("null!;" if real else f"new {kind}();"))
            # XAML 生成器会使用全部命名项；此处显式读取，不关闭未使用字段诊断。
            wires.append(f"_ = {field};")
        if real:
            for event, handler in node.attrib.items():
                if event in events:
                    wires.append(f"{kind} wire{index}{event} = null!; wire{index}{event}.{event} += {handler};")
    return f"namespace {namespace} {{ public sealed partial class {name} {{\n" + "\n".join(declarations) + "\nprivate void InitializeComponent() {\n" + "\n".join(wires) + "\n} } }\n"


def run_checks(mode, work):
    host = WINUI / ".tools/dotnet-10.0.100/dotnet"
    compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    netrefs = host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0"
    if not compiler.is_file() or not netrefs.is_dir():
        raise RuntimeError("缺少既有 SDK，停止，不安装或还原。")
    refs = sorted(netrefs.glob("*.dll"))
    sources = [UI / "Pages/IngestPage.xaml.cs", UI / "Ingest/CardIngestService.cs",
               UI / "Settings/WinUiSettings.cs", UI / "Settings/SettingsService.cs", UI / "Settings/JsonSettingsStore.cs",
               ROOT / "src/MediaTools.Core/Settings/AppSettings.cs"]
    real = mode == "api"
    generated = work / "XamlFields.cs"
    generated.write_text("#nullable enable\n" + fields(UI / "Pages/IngestPage.xaml", real)
                         + (fields(UI / "MainWindow.xaml", True) if real else ""))
    sources.append(generated)
    if real:
        sources += [UI / "MainWindow.xaml.cs", TOOLS / "RealSdkStubs.cs"]
        refs += [WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll"]
        refs += sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll"))
        refs += sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll"))
    else:
        sources += [TOOLS / "BehaviorSmoke.cs"]
    if any(not path.is_file() for path in refs + sources):
        raise RuntimeError("缺少固定引用或测试源码，不另装依赖。")
    output = work / (mode + ".dll")
    rsp = work / "compile.rsp"
    options = ["-nologo", "-nostdlib+", "-langversion:14", "-warnaserror+", "-nowarn:1701,1702,0067",
               "-target:" + ("library" if real else "exe"), f'-out:"{output}"']
    options += [f'-reference:"{p}"' for p in refs] + [f'"{p}"' for p in sources]
    rsp.write_text("\n".join(options) + "\n")
    env = dict(os.environ)
    env.update(DOTNET_CLI_HOME=str(work / "cli-home"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1", TMPDIR=str(work), TZ="Asia/Shanghai")
    steps = []

    def run(label, command, expected=0):
        result = subprocess.run(list(map(str, command)), cwd=ROOT, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90)
        steps.append({"label": label, "command": list(map(str, command)), "returncode": result.returncode, "output": result.stdout})
        print(result.stdout, end="", flush=True)
        if (result.returncode == 0) != (expected == 0):
            raise RuntimeError(label + "结果与预期不符")

    run("真实 SDK 局部 csc" if real else "模拟 UI 边界 csc", [host, compiler, "-noconfig", "@" + str(rsp)])
    if real:
        # 只改临时副本；负控必须使真实 API 调用失效，防止引用失效却伪报成功。
        invalid = work / "IngestPage.negative.cs"
        source = (UI / "Pages/IngestPage.xaml.cs").read_text()
        if "GetStorageItemsAsync()" not in source:
            raise RuntimeError("负控锚点丢失")
        invalid.write_text(source.replace("GetStorageItemsAsync()", "GetStorageItemsAsync_Invalid()"))
        negative = work / "negative.rsp"
        negative.write_text(rsp.read_text().replace(f'"{UI / "Pages/IngestPage.xaml.cs"}"', f'"{invalid}"')
                            .replace(str(output), str(work / "negative.dll")))
        run("真实 API 错名负控应拒绝", [host, compiler, "-noconfig", "@" + str(negative)], expected=1)
    else:
        output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
            "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
        run("执行真实页面方法的模拟 UI 边界（非 WinUI）", [host, output, work / "fixtures"])
    return {"steps": steps, "sources": {str(p.relative_to(ROOT)): sha256(p.read_bytes()).hexdigest() for p in sources},
            "references": {str(p.relative_to(WINUI)): sha256(p.read_bytes()).hexdigest() for p in refs}}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", action="store_true", help="只验四件改前备份，预期契约失败")
    parser.add_argument("--mode", choices=("source", "api", "behavior"), default="source")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = TOOLS / "runs" / (args.mode + ("-baseline" if args.baseline else "") + "-" + stamp)
    work.mkdir(parents=True, exist_ok=False)
    report = {"at": stamp + "+08:00", "mode": args.mode, "baseline": args.baseline,
              "not_run": ["WinUI/XAML/MSBuild 构建", "Windows 原生事件与 Explorer 拖放", "窗口拖动与截图", "真实来源卡"]}
    try:
        if args.baseline and args.mode != "source":
            raise RuntimeError("改前只运行源码契约，不把不存在的 UI 选项模拟成通过。")
        if args.mode == "source":
            report["checks"] = check_sources(BACKUP if args.baseline else UI)
            passed = all(row["passed"] for row in report["checks"])
        else:
            report.update(run_checks(args.mode, work))
            passed = True
        report["result"] = "PASS_NON_WINDOWS_ONLY" if passed else "FAIL_SOURCE_CONTRACT"
        code = 0 if passed else 1
    except (OSError, ValueError, RuntimeError, ET.ParseError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    target = work / "result.json"
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
