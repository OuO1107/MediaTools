#!/usr/bin/env python3
"""收卡跳附带文件局部验证。仅 csc，全部产物与夹具均写本目录 runs。

用法：python3 -I /绝对路径/run_checks.py --mode service
      python3 -I /绝对路径/run_checks.py --mode ui-types
service 默认同时运行未经改断言的旧 22 组；--case 只筛选本轮自测。
退出码：0=所选检查全通过；1=真实失败；2=Windows阻项／旧失效断言，未全通过。
"""

import argparse
from datetime import datetime
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

sys.dont_write_bytecode = True
BASE = Path(__file__).resolve().parent
WINUI = BASE.parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-reconcile-1129r4"
INPUTS = BASE.parent / "tid-xc-winui-reconcile-1129r3"
PROJECTS = ("MediaTools.Shared", "MediaTools.Services", "MediaTools.Windows")
# 只分类已明确被本次新需求废止的断言；不改断言，不把它们算作通过。
OBSOLETE = {
    "先完整拷贝且无目标读回，显式核验才通过": {
        "failure_message": "清单必须包含全部夹具文件",
        "reason": "XML 新默认跳过，与旧夹具全部枚举断言冲突"},
    "替代方案拔卡或换卡只报未完成，原卡插回可全量核验": {
        "failure_message": "清单必须包含全部夹具文件",
        "reason": "旧夹具要求 XML 被默认拷入"},
    "跨日自动目的地与显式目的地回归": {
        "failure_message": "批内跨日各目的地必须各有清单",
        "reason": "旧断言要求各目的地都落清单，新需求只准应用数据域记账"},
    "旧版坏项清单先显式续验补元数据，再零读回补拷": {
        "failure_message": "缺隔离元数据的旧坏项必须迁移为待显式续验，而非永久冲突",
        "reason": "旧夹具删元数据但未将生成清单 Version 从新版4降为旧版3，已不再构成旧版迁移夹具"},
    "副本读取期间拔卡也不能报通过，接回原卡可续验": {
        "failure_message": "恢复后不得覆盖历史未完成结论",
        "reason": "新版同应用域记录为当前批次自有可更新记录，不再将每次加载都当成外部历史导入"},
}


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def emit(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def linked_sources():
    files = []
    projects = []
    for name in PROJECTS:
        project = WINUI / "src" / name / (name + ".csproj")
        projects.append(project)
        for node in ET.parse(project).findall("./ItemGroup/Compile"):
            files.append((project.parent / node.attrib["Include"].replace("\\", "/")).resolve())
    return list(dict.fromkeys(files)), projects


def legacy_copy(work):
    """仅给三处构造器注入独立 dataDirectory；旧断言逐字保留。"""
    original = WINUI / "tests/IngestVerifySelfTest.cs"
    text = original.read_text(encoding="utf-8")
    replacements = [
        ('return new ObservedReadStream(path, () => ReadDisposedObserver?.Invoke(full));\n            });',
         'return new ObservedReadStream(path, () => ReadDisposedObserver?.Invoke(full));\n            }, dataDirectory: Path.Combine(directory, "app-data"));'),
        ('return handoff.Identity;\n        });',
         'return handoff.Identity;\n        }, dataDirectory: Path.Combine(directory, "app-data"));'),
        ('new CardIngestService(root, () => InitialClock, _ => "benchmark-card");',
         'new CardIngestService(root, () => InitialClock, _ => "benchmark-card", dataDirectory: Path.Combine(directory, "app-data"));'),
    ]
    for old, new in replacements:
        if text.count(old) != 1:
            raise RuntimeError("旧自测构造器漂移，拒绝猜改：" + old)
        text = text.replace(old, new)
    target = work / "IngestVerifySelfTest.isolated.cs"
    target.write_text(text, encoding="utf-8")
    emit(work / "legacy-isolation.json", {
        "original": str(original), "original_sha256": sha(original),
        "generated_sha256": sha(target), "constructor_injections": len(replacements),
        "assertions_changed": False, "obsolete_assertions": OBSOLETE,
    })
    return target, original


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("service", "ui-types"), default="service")
    parser.add_argument("--case", help="本轮 C# 用例名称子串；与旧回归分开筛选")
    parser.add_argument("--skip-legacy", action="store_true", help="只跑本轮；明确记录未跑旧回归")
    args = parser.parse_args()
    if args.mode != "service" and (args.case or args.skip_legacy):
        parser.error("--case / --skip-legacy 仅适用于 service")
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = BASE / "runs" / (args.mode + "-" + stamp)
    work.mkdir(parents=True, exist_ok=False)
    report = {"task_id": TASK, "at": stamp, "timezone": "Asia/Shanghai", "mode": args.mode,
              "run_directory": str(work), "steps": [], "case_filter": args.case,
              "not_run": ["MSBuild/restore/build", "WinUI 原生启动、截图、真卡实测"],
              "legacy_requested": args.mode == "service" and not args.skip_legacy}
    host = WINUI / ".tools/dotnet-10.0.100/dotnet"
    compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    refdir = host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0"
    env = dict(os.environ)
    # 进程内环境隔离；真实日志、设置、临时文件都不能逃到个人目录。
    for variable, folder in {
        "HOME": "home", "USERPROFILE": "home", "APPDATA": "config", "LOCALAPPDATA": "data",
        "XDG_CONFIG_HOME": "config", "XDG_DATA_HOME": "data", "XDG_CACHE_HOME": "cache",
        "DOTNET_CLI_HOME": "dotnet-home", "TMPDIR": "tmp", "TEMP": "tmp", "TMP": "tmp",
    }.items():
        directory = work / folder
        directory.mkdir(exist_ok=True)
        env[variable] = str(directory)
    env.update(DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1",
               DOTNET_NOLOGO="1", PYTHONDONTWRITEBYTECODE="1", TZ="Asia/Shanghai")
    code = 1
    monitored = []
    before = {}

    def run(label, command, timeout=240):
        command = list(map(str, command))
        result = subprocess.run(command, cwd=work, env=env, text=True, encoding="utf-8",
                                errors="replace", stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                timeout=timeout)
        log = work / (str(len(report["steps"]) + 1).zfill(2) + "-" + label + ".log")
        log.write_text(result.stdout, encoding="utf-8")
        report["steps"].append({"label": label, "command": command, "returncode": result.returncode,
                                "output_file": str(log)})
        print(result.stdout, end="", flush=True)
        return result.returncode

    def compile_one(output, sources, refs, main_type=None):
        rsp = output.with_suffix(".rsp")
        options = ["-nologo", "-nostdlib+", "-langversion:14", "-warnaserror+", "-nowarn:1701,1702",
                   "-target:" + ("exe" if main_type else "library"), f'-out:"{output}"']
        if main_type:
            options.append("-main:" + main_type)
        options += [f'-reference:"{p}"' for p in refs]
        options += [f'"{p}"' for p in sources]
        rsp.write_text("\n".join(options) + "\n", encoding="utf-8")
        if run("csc-" + output.stem, [host, compiler, "-noconfig", "@" + str(rsp)]):
            raise RuntimeError("真实源码局部 csc 失败；未改生产源码，详见编译日志")
        if main_type:
            emit(output.with_suffix(".runtimeconfig.json"), {"runtimeOptions": {
                "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}})

    try:
        if not host.is_file() or not compiler.is_file() or not refdir.is_dir():
            raise RuntimeError("缺少任务指定的既有 .NET SDK；不安装、不还原")
        refs = sorted(refdir.glob("*.dll"))
        linked, projects = linked_sources()
        ui = WINUI / "src/MediaTools.WinUI"
        generated = []
        legacy = None
        if args.mode == "service":
            sources = sorted((ui / "Ingest").glob("*.cs")) + sorted((ui / "Settings").glob("*.cs")) + linked
            sources.append(INPUTS / "IngestSkipSelfTest.cs")
            if not args.skip_legacy:
                legacy, original = legacy_copy(work)
                monitored.append(original)
                generated.append(legacy)
        else:
            refs.append(WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll")
            refs += sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll"))
            refs += sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll"))
            refs += sorted((INPUTS / "reference-packages").glob("download-*/extracted/lib/net10.0*/*.dll"))
            sources = sorted(ui.rglob("*.cs")) + linked
            helper = INPUTS / "run_settings_checks.py"
            spec = importlib.util.spec_from_file_location("ingest_existing_checks_r4", helper)
            if spec is None or spec.loader is None:
                raise RuntimeError("无法加载既有 generate_fields，未生成 UI 替身")
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            fields = work / "XamlGeneratedFields.cs"
            module.generate_fields(ui, fields)
            # 仅补字段不执行 XAML 初始化；未用命名字段是生成物特性，不隐藏生产警告。
            fields.write_text("#pragma warning disable CS0414 // 仅本轮 XAML 字段生成物\n" +
                              fields.read_text(encoding="utf-8"), encoding="utf-8")
            sources.append(fields)
            generated.append(fields)
            monitored += [helper] + sorted(ui.rglob("*.xaml"))
        sources = list(dict.fromkeys(sources))
        if any(not path.is_file() for path in refs + sources):
            raise RuntimeError("真实源码或 SDK 引用缺失：" + ", ".join(str(p) for p in refs + sources if not p.is_file()))
        monitored = list(dict.fromkeys(monitored + projects + sources + [Path(__file__).resolve()]))
        before = {str(p): sha(p) for p in monitored}
        report["inputs_before_sha256"] = before
        report["source_projects"] = [str(p) for p in projects]
        report["references_sha256"] = {str(p): sha(p) for p in refs}
        emit(work / "inputs-before.json", before)
        output = work / "IngestSkipChecks.dll"
        compile_one(output, sources, refs, "IngestSkipSelfTest" if args.mode == "service" else None)
        if args.mode == "ui-types":
            report["result"] = "PASS_UI_TYPES_ONLY_NOT_XAML_BUILD"
            code = 0
        else:
            test_args = [host, output, work / "fixture"] + ([args.case] if args.case else [])
            result = run("service", test_args)
            new_results = json.loads((work / "fixture/service-results.json").read_text(encoding="utf-8"))
            report["service"] = new_results
            legacy_unexpected = []
            if legacy:
                legacy_output = work / "IngestVerifyRegression.dll"
                compile_one(legacy_output, [p for p in sources if p.name != "IngestSkipSelfTest.cs"] + [legacy], refs, "IngestVerifySelfTest")
                legacy_result = run("legacy-service", [host, legacy_output, "service", work / "legacy-fixture"])
                old_results = json.loads((work / "legacy-fixture/service-results.json").read_text(encoding="utf-8"))
                old_cases = old_results["cases"]
                for case in old_cases:
                    if case["result"] != "PASS":
                        obsolete = OBSOLETE.get(case["name"])
                        if obsolete is not None and obsolete["failure_message"] in case.get("error", ""):
                            case["classification"] = "OBSOLETE_ASSERTION_NOT_PASS"
                            case["reason"] = obsolete["reason"]
                        else:
                            legacy_unexpected.append(case)
                if len(old_cases) != 22 or (legacy_result != 0 and not any(c["result"] != "PASS" for c in old_cases)):
                    legacy_unexpected.append({"error": "旧回归未完整执行 22 组或返回码与结果矛盾"})
                report["legacy"] = old_results
                report["legacy_unexpected_failures"] = legacy_unexpected
                emit(work / "legacy-classified.json", old_results)
            else:
                report["not_run"].append("旧 IngestVerifySelfTest 22 组（显式 --skip-legacy）")
            blocked = [c for c in new_results["cases"] if c["result"] == "BLOCKED_WINDOWS"]
            obsolete_cases = [c for c in report.get("legacy", {}).get("cases", [])
                              if c.get("classification") == "OBSOLETE_ASSERTION_NOT_PASS"]
            report["summary"] = {
                "new_pass": sum(c["result"] == "PASS" for c in new_results["cases"]),
                "new_fail": sum(c["result"] == "FAIL" for c in new_results["cases"]),
                "new_blocked_windows": len(blocked),
                "legacy_pass": sum(c["result"] == "PASS" for c in report.get("legacy", {}).get("cases", [])),
                "legacy_obsolete_not_pass": len(obsolete_cases),
                "legacy_unexpected_fail": len(legacy_unexpected),
            }
            if result not in (0, 2) or legacy_unexpected or report["summary"]["new_fail"]:
                report["result"] = "FAIL"
            elif blocked or obsolete_cases:
                report["result"] = "INCOMPLETE_WINDOWS_BLOCKED_OR_LEGACY_OBSOLETE"
                code = 2
            else:
                report["result"] = "PASS_SERVICE_ONLY"
                code = 0
    except (OSError, ValueError, RuntimeError, subprocess.TimeoutExpired, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        if isinstance(error, subprocess.TimeoutExpired):
            captured = error.stdout or b""
            if isinstance(captured, bytes):
                captured = captured.decode("utf-8", errors="replace")
            (work / "timeout.log").write_text(captured, encoding="utf-8")
        print("FAIL " + str(error), file=sys.stderr)
    finally:
        after = {str(p): sha(p) if p.is_file() else None for p in monitored}
        report["inputs_after_sha256"] = after
        report["input_drift"] = [name for name, digest in before.items() if after.get(name) != digest]
        if report["input_drift"]:
            report["result"] = "FAIL_SOURCE_CHANGED_DURING_RUN"
            code = 1
        emit(work / "report.json", report)
        print("证据：" + str(work / "report.json"))
        print("结论：" + report.get("result", "FAIL"))
    return code


if __name__ == "__main__":
    sys.exit(main())
