#!/usr/bin/env python3
"""先拷后验：直接 csc 编译真实生产源，运行隔离测试／进程重开／交替吞吐；不走 MSBuild。"""

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo


EVIDENCE = Path(__file__).resolve().parent
WINUI = EVIDENCE.parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-ingestverify-1129r2"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
SCENARIOS = ("not-started", "running", "failed", "passed", "cancelled", "copy-cancelled")


def digest(path: Path) -> str:
    value = hashlib.sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(1024 * 1024), b""):
            value.update(block)
    return value.hexdigest()


def generate_fields(ui: Path, target: Path):
    """沿用既有运行器的 XAML 字段／真实事件委托算法，不模拟任何 WinUI API。"""
    generated = ["#nullable enable", "#pragma warning disable CS0414 // 仅抑制本测试生成字段未被源码读取的伪告警"]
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
                wire = "__wire" + str(index)
                wires.append(kind + " " + wire + " = null!;")
                wires.extend(wire + "." + event + " += " + handler + ";" for event, handler in event_attrs)
        generated.append("namespace " + namespace + " { public partial class " + name + " { "
                         + "\n".join(fields) + "\nprivate void InitializeComponent() { " + "\n".join(wires) + " } } }")
    generated.append("#pragma warning restore CS0414")
    target.write_text("\n".join(generated) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("service", "benchmark", "ui-types"), default="service")
    parser.add_argument("--benchmark-mib", type=int, default=256)
    parser.add_argument("--rounds", type=int, default=5)
    args = parser.parse_args()
    if args.mode == "benchmark" and (args.rounds < 5 or args.benchmark_mib < 1):
        parser.error("吞吐对照至少各五轮，数据量必须为正")
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = EVIDENCE / "artifacts" / (args.mode + "-" + stamp)
    work.mkdir(parents=True, exist_ok=False)
    deadline = time.monotonic() + 540
    host = WINUI / ".tools/dotnet-10.0.100/dotnet"
    compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    netrefs = host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0"
    report = {"task_id": TASK, "at": stamp, "timezone": "Asia/Shanghai", "mode": args.mode,
              "work": str(work), "steps": [], "failures": [], "sources": {},
              "not_run": ["dotnet build／MSBuild／restore／WinUI XAML 构建", "Windows 原生界面与截图", "真实卡与真实素材吞吐"]}
    env = dict(os.environ)
    env.update(DOTNET_CLI_HOME=str(work / "dotnet-home"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1", TMPDIR=str(work),
               TMP=str(work), TEMP=str(work), TZ="Asia/Shanghai", COMPlus_EnableDiagnostics="0",
               DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(work / "bundles"), XDG_CACHE_HOME=str(work / "cache"))

    def run(label, command, *, timeout=180):
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise RuntimeError("本次运行已达到九分钟上限，停止，不放宽检查")
        strings = list(map(str, command))
        before = time.monotonic()
        try:
            result = subprocess.run(strings, cwd=work, env=env, text=True, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, timeout=min(timeout, remaining))
            output = result.stdout
            code = result.returncode
        except subprocess.TimeoutExpired as error:
            output = error.stdout or ""
            if isinstance(output, bytes):
                output = output.decode("utf-8", errors="replace")
            output += "\n超时，子进程已停止；没有视作通过。\n"
            code = -1
        index = len(report["steps"]) + 1
        log = work / (f"step-{index:02d}.log")
        log.write_text(output, encoding="utf-8")
        report["steps"].append({"label": label, "command": strings, "returncode": code,
                                "seconds": time.monotonic() - before, "log": str(log), "output": output})
        print(output, end="", flush=True)
        if code:
            report["failures"].append(label)
        return code == 0

    exit_code = 1
    try:
        if not host.is_file() or not compiler.is_file() or not netrefs.is_dir():
            raise RuntimeError("缺少指定既有 .NET 10 SDK；不会安装或还原")
        refs = sorted(netrefs.glob("*.dll"))
        ui = WINUI / "src/MediaTools.WinUI"
        source_paths = [ui / "Ingest/CardIngestService.cs", WINUI / "tests/IngestVerifySelfTest.cs"]
        generated = []
        if args.mode == "ui-types":
            refs.append(WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll")
            refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll")))
            refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll")))
            source_paths = sorted(ui.rglob("*.cs"))
            for project in ("MediaTools.Shared", "MediaTools.Services", "MediaTools.Windows"):
                project_file = WINUI / "src" / project / (project + ".csproj")
                for item in ET.parse(project_file).findall("./ItemGroup/Compile"):
                    source_paths.append((project_file.parent / item.attrib["Include"].replace("\\", "/")).resolve())
            fields = work / "XamlGeneratedFields.cs"
            generate_fields(ui, fields)
            generated.append(fields)
            report["xaml_sha256"] = {str(path.relative_to(ROOT)): digest(path) for path in sorted(ui.rglob("*.xaml"))}
        # 主代理可能并行修改生产文件；编译逐字节快照，记录来源与哈希，不替换任何算法。
        snapshots = []
        for index, source in enumerate(dict.fromkeys(source_paths)):
            snapshot = work / "sources" / f"{index:03d}-{source.name}"
            snapshot.parent.mkdir(parents=True, exist_ok=True)
            data = source.read_bytes()
            snapshot.write_bytes(data)
            sha = hashlib.sha256(data).hexdigest()
            report["sources"][str(source)] = {"sha256": sha, "snapshot": str(snapshot)}
            snapshots.append(snapshot)
        output = work / "IngestVerifyChecks.dll"
        options = ["-nologo", "-nostdlib+", "-target:" + ("library" if args.mode == "ui-types" else "exe"),
                   "-langversion:14", "-warnaserror+", "-nowarn:1701,1702", f'-out:"{output}"']
        options += [f'-reference:"{path}"' for path in refs]
        options += [f'"{path}"' for path in snapshots + generated]
        response = work / "compile.rsp"
        response.write_text("\n".join(options) + "\n", encoding="utf-8")
        report["references"] = {str(path): digest(path) for path in refs if path.is_relative_to(WINUI)}
        compiled = run("SDK Roslyn 局部编译（警告视为错误）", [host, compiler, "-noconfig", "@" + str(response)])
        if compiled:
            output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
                "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}) + "\n", encoding="utf-8")
            if args.mode == "service":
                service_fixture = work / "fixture"
                run("真实生产服务行为测试", [host, output, "service", service_fixture])
                for scenario in SCENARIOS:
                    reopen = work / "reopen" / scenario
                    if run("真实进程写清单：" + scenario, [host, output, "write", reopen, scenario]):
                        run("不同进程读清单：" + scenario, [host, output, "read", reopen])
                result_file = service_fixture / "service-results.json"
                if result_file.is_file():
                    report["service_results"] = json.loads(result_file.read_text(encoding="utf-8"))
                report["reopen_results"] = [json.loads(path.read_text(encoding="utf-8"))
                                            for path in sorted((work / "reopen").glob("*/read-results.json"))]
                if len(report["reopen_results"]) != len(SCENARIOS):
                    report["failures"].append("进程重开结果数量不完整")
            elif args.mode == "benchmark":
                fixture = work / "benchmark"
                run("交替吞吐对照（不设通过阈值）", [host, output, "benchmark", fixture, args.benchmark_mib, args.rounds], timeout=500)
                result_file = fixture / "benchmark-results.json"
                if result_file.is_file():
                    report["benchmark"] = json.loads(result_file.read_text(encoding="utf-8"))
                else:
                    report["failures"].append("吞吐结果未生成")
            report["source_changed_after_snapshot"] = [path for path, info in report["sources"].items()
                                                       if digest(Path(path)) != info["sha256"]]
            if not report["failures"]:
                report["result"] = "MEASURED_NO_PASS_THRESHOLD" if args.mode == "benchmark" else "PASS_NON_WINDOWS_ONLY"
                exit_code = 0
        if exit_code:
            report["result"] = "FAIL"
    except (OSError, RuntimeError, ValueError, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
    report["finished_at"] = datetime.now(ZoneInfo("Asia/Shanghai")).isoformat()
    target = EVIDENCE / (args.mode + "-" + stamp + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("证据：" + str(target), flush=True)
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
