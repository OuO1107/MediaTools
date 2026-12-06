#!/usr/bin/env python3
"""段 4 局部 csc／真实发现夹具与缺工具拒绝；不构建 WinUI、不运行转换管线。"""

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-s4-1127"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def generate_fields(ui: Path, target: Path):
    """只补 XAML 生成字段与编译期事件连接；不执行 InitializeComponent。"""
    generated = ["#nullable enable"]
    events = {"Click", "SelectionChanged", "TextChanged", "Toggled", "ValueChanged", "DragOver", "Drop", "Navigated", "Loaded", "PreviewKeyDown", "Unloaded"}
    for xaml in sorted(ui.rglob("*.xaml")):
        tree = ET.parse(xaml)
        namespace, name = tree.getroot().attrib[X + "Class"].rsplit(".", 1)
        fields = []
        wires = []
        for index, node in enumerate(tree.iter()):
            if not node.tag.startswith(P):
                continue
            kind = "Microsoft.UI.Xaml.Controls." + node.tag.removeprefix(P)
            if X + "Name" in node.attrib:
                fields.append("private " + kind + " " + node.attrib[X + "Name"] + " = null!;")
            event_attrs = [(key, value) for key, value in node.attrib.items() if key in events]
            if event_attrs:
                # 非命名节点用相同原生类型的局部变量，只检验事件委托签名。
                wire = "__wire" + str(index)
                wires.append(kind + " " + wire + " = null!;")
                wires.extend(wire + "." + event + " += " + handler + ";" for event, handler in event_attrs)
        generated.append("namespace " + namespace + " { public partial class " + name + " { "
                         + "\n".join(fields) + "\nprivate void InitializeComponent() { " + "\n".join(wires) + " } } }")
    target.write_text("\n".join(generated) + "\n")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("support", "ui-types"), default="support")
    parser.add_argument("--report", type=Path, help="本段 evidence 下的明确报告路径，必须尚不存在")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    evidence = WINUI / "evidence" / TASK
    target = (args.report or evidence / (args.mode + "-" + stamp + ".json")).resolve()
    if not target.is_relative_to(evidence.resolve()) or target.exists():
        parser.error("报告只准写本段 evidence 内的新路径")
    work = evidence / (args.mode + "-work-" + stamp)
    work.mkdir(parents=True)
    target.parent.mkdir(parents=True, exist_ok=True)
    host = WINUI / ".tools/dotnet-10.0.100/dotnet"
    compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    netrefs = host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0"
    report = {"task_id": TASK, "at": stamp, "mode": args.mode, "steps": [],
              "not_run": ["MSBuild/项目还原/WinUI/XAML构建", "真实Python转换与剪映DLL", "Windows UI/Explorer/截图"]}
    try:
        if not compiler.is_file() or not netrefs.is_dir():
            raise RuntimeError("缺少既有 .NET 10.0.100；不安装 SDK、不还原项目。")
        refs = sorted(netrefs.glob("*.dll"))
        ui = WINUI / "src/MediaTools.WinUI"
        sources = [ui / "Pages/TimelinePageSupport.cs", WINUI / "tests/TimelinePageSupportSelfTest.cs"]
        if args.mode == "ui-types":
            refs.append(WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll")
            refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll")))
            refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll")))
            sources = sorted(ui.rglob("*.cs"))
        projects = ("MediaTools.Shared", "MediaTools.Services")
        if args.mode == "ui-types":
            # 只在 UI 类型检查纳入 Windows 显式源码；纯宿主自测不执行原生平台或 agent。
            projects += ("MediaTools.Windows",)
        for project in projects:
            path = WINUI / "src" / project / (project + ".csproj")
            for item in ET.parse(path).findall("./ItemGroup/Compile"):
                source = (path.parent / item.attrib["Include"].replace("\\", "/")).resolve()
                if args.mode == "ui-types" or project == "MediaTools.Shared" or "/Resolve/" in str(source) or source.name == "PythonProgress.cs":
                    sources.append(source)
        if args.mode == "ui-types":
            generated = work / "XamlGeneratedFields.cs"
            generate_fields(ui, generated)
            sources.append(generated)
        source_hashes = {str(p.relative_to(ROOT)): digest(p) for p in sources}
        reference_hashes = {str(p.relative_to(ROOT)): digest(p) for p in refs}
        report.update(sources=source_hashes, references=reference_hashes)
        output = work / "TimelineChecks.dll"
        response = work / "compile.rsp"
        options = ["-nologo", "-nostdlib+", "-target:" + ("exe" if args.mode == "support" else "library"),
                   "-langversion:14", "-nullable:disable", "-warnaserror+", "-nowarn:1701,1702", f'-out:"{output}"']
        options.extend(f'-reference:"{p}"' for p in refs)
        options.extend(f'"{p}"' for p in sources)
        response.write_text("\n".join(options) + "\n")
        for directory in ("home", "config", "tmp"):
            (work / directory).mkdir()
        env = dict(os.environ)
        env.update(DOTNET_CLI_HOME=str(work / "home"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
                   DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1", PYTHONDONTWRITEBYTECODE="1",
                   HOME=str(work / "home"), XDG_CONFIG_HOME=str(work / "config"), TMPDIR=str(work / "tmp"), TZ="Asia/Shanghai")

        def run(label: str, command: list):
            strings = list(map(str, command))
            result = subprocess.run(strings, cwd=WINUI, env=env, text=True, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, timeout=120)
            report["steps"].append({"label": label, "command": strings, "returncode": result.returncode, "output": result.stdout})
            print(result.stdout, end="", flush=True)
            if result.returncode:
                raise RuntimeError(label + "失败")

        run("局部 csc（真实引用，警告视为错误）", [host, compiler, "-noconfig", "@" + str(response)])
        if args.mode == "support":
            output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
                "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
            run("纯宿主反馈／真实草稿发现／缺Python拒绝", [host, output, work / "fixture"])
        if any(digest(ROOT / p) != sha for p, sha in source_hashes.items()):
            raise RuntimeError("检查期间源码发生变化，不能用本次编译作证")
        report["result"] = "PASS_NON_WINDOWS_ONLY"
        code = 0
    except (OSError, RuntimeError, ET.ParseError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
