#!/usr/bin/env python3
"""段 3 局部 csc：隔离夹具服务自测／真实 SDK 下 C# 接线类型检查；不构建 WinUI。"""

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
TASK = "tid-xc-winui-s3-1127"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"


def generate_fields(ui: Path, target: Path):
    """只补 XAML 生成字段与事件委托检查，不执行初始化或伪造原生 API。"""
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
                # 未命名的 Page/Button 也连接真实委托，缺方法或签名错误都必须报错。
                wire = "__wire" + str(index)
                wires.append(kind + " " + wire + " = null!;")
                wires.extend(wire + "." + event + " += " + handler + ";" for event, handler in event_attrs)
        generated.append("namespace " + namespace + " { public partial class " + name + " { "
                         + "\n".join(fields) + "\nprivate void InitializeComponent() { " + "\n".join(wires) + " } } }")
    target.write_text("\n".join(generated) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("service", "ui-types"), default="service")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = WINUI / "artifacts" / ("ingest-" + args.mode + "-" + stamp)
    work.mkdir(parents=True)
    host = WINUI / ".tools/dotnet-10.0.100/dotnet"
    compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    netrefs = host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0"
    report = {"task_id": TASK, "at": stamp, "mode": args.mode, "steps": [],
              "not_run": ["MSBuild/WinUI/XAML 构建", "Windows 界面/截图", "真实卡与真实素材拷贝"]}
    code = 1
    try:
        if not compiler.is_file() or not netrefs.is_dir():
            raise RuntimeError("缺少既有 .NET 10 SDK；不安装、不还原项目。")
        refs = sorted(netrefs.glob("*.dll"))
        ui = WINUI / "src/MediaTools.WinUI"
        sources = [ui / "Ingest/CardIngestService.cs", WINUI / "tests/CardIngestSelfTest.cs"]
        if args.mode == "ui-types":
            refs.append(WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll")
            refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll")))
            refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll")))
            sources = sorted(ui.rglob("*.cs"))
            for project in ("MediaTools.Shared", "MediaTools.Services", "MediaTools.Windows"):
                path = WINUI / "src" / project / (project + ".csproj")
                for item in ET.parse(path).findall("./ItemGroup/Compile"):
                    sources.append((path.parent / item.attrib["Include"].replace("\\", "/")).resolve())
            stub = work / "XamlGeneratedFields.cs"
            generate_fields(ui, stub)
            sources.append(stub)
        output = work / "IngestChecks.dll"
        response = work / "compile.rsp"
        options = ["-nologo", "-nostdlib+", "-target:" + ("exe" if args.mode == "service" else "library"),
                   "-langversion:14", "-warnaserror+", "-nowarn:1701,1702", f'-out:"{output}"']
        options += [f'-reference:"{p}"' for p in refs]
        options += [f'"{p}"' for p in sources]
        response.write_text("\n".join(options) + "\n", encoding="utf-8")
        env = dict(os.environ)
        env.update(DOTNET_CLI_HOME=str(WINUI / ".tools/dotnet-cli-home"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
                   DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1", TMPDIR=str(work), TZ="Asia/Shanghai")

        def run(label, command):
            result = subprocess.run(list(map(str, command)), cwd=WINUI, env=env, text=True,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            report["steps"].append({"label": label, "command": list(map(str, command)),
                                    "returncode": result.returncode, "output": result.stdout})
            print(result.stdout, end="", flush=True)
            if result.returncode:
                raise RuntimeError(label + "失败")

        run("局部 csc（警告视为错误）", [host, compiler, "-noconfig", "@" + str(response)])
        if args.mode == "service":
            output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
                "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
            run("隔离文件夹具自测", [host, output, work / "fixture"])
        report.update(result="PASS_NON_WINDOWS_ONLY", sources={str(p.relative_to(ROOT)): hashlib.sha256(p.read_bytes()).hexdigest() for p in sources},
                      references={str(p.relative_to(WINUI)): hashlib.sha256(p.read_bytes()).hexdigest() for p in refs if p.is_relative_to(WINUI)})
        code = 0
    except (OSError, RuntimeError, subprocess.TimeoutExpired, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
    evidence = WINUI / "evidence" / TASK
    evidence.mkdir(parents=True, exist_ok=True)
    target = evidence / (args.mode + "-" + stamp + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
