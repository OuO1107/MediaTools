#!/usr/bin/env python3
"""启动插桩的分程序集真实引用 csc 与日志器冒烟；不构建 XAML、不运行 WinUI。"""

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
if sys.platform == "linux":
    # 夹具故意抛托管未处理异常，只验日志，不在共享 VM 生成 core。
    import resource
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
BASE = Path(__file__).resolve().parent
WINUI = BASE.parents[1]
ROOT = WINUI.parent
UI = WINUI / "src/MediaTools.WinUI"
SDK = WINUI / ".tools/dotnet-10.0.100"


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    work = BASE / ("verify-" + datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f"))
    work.mkdir()
    report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "steps": [], "sources": {},
              "references": {}, "not_run": ["MSBuild/Restore/XAML 编译器", "WinUI 真机启动与五页导航", "原 0xC000027B 复现/消除"]}
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1",
               DOTNET_NOLOGO="1", DOTNET_CLI_HOME=str(work / "cli-home"), TMPDIR=str(work), TZ="Asia/Shanghai")
    host = SDK / "dotnet"
    compiler = SDK / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    netrefs = sorted((SDK / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))

    def run(label, command, run_env=None, expect_success=True):
        result = subprocess.run(list(map(str, command)), cwd=ROOT, env=run_env or env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90)
        report["steps"].append({"label": label, "command": list(map(str, command)),
                                "returncode": result.returncode, "output": result.stdout})
        print(label, "rc=" + str(result.returncode), flush=True)
        if expect_success and result.returncode != 0:
            raise RuntimeError(label + " 失败：" + result.stdout)
        return result

    def compile_sources(label, sources, references, main_class=None):
        output = work / (label + ".dll")
        options = ["-nologo", "-nostdlib+", "-langversion:14", "-nullable:disable", "-warnaserror+",
                   "-nowarn:1701,1702", "-target:exe" if main_class else "-target:library", f'-out:"{output}"']
        if main_class:
            options.append("-main:" + main_class)
        options.extend(f'-reference:"{path}"' for path in references)
        options.extend(f'"{path}"' for path in sources)
        rsp = work / (label + ".rsp")
        rsp.write_text("\n".join(options) + "\n", encoding="utf-8")
        report["sources"].update({str(p.relative_to(ROOT)): sha(p) for p in sources})
        for path in references:
            key = str(path.relative_to(ROOT))
            if key not in report["references"]:
                report["references"][key] = sha(path)
        run(label, [host, compiler, "-noconfig", "@" + str(rsp)])
        if main_class:
            output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
                "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
        return output

    try:
        assert host.is_file() and compiler.is_file() and netrefs, "缺少既有 SDK；不下载、不还原。"
        compiled = {}
        for name in ("Shared", "Services", "Windows"):
            project = WINUI / "src" / ("MediaTools." + name) / ("MediaTools." + name + ".csproj")
            tree = ET.parse(project)
            sources = [(project.parent / node.attrib["Include"].replace("\\", "/")).resolve()
                       for node in tree.findall("./ItemGroup/Compile")]
            refs = list(netrefs)
            if name != "Shared":
                refs.append(compiled["Shared"])
            if name == "Windows":
                # 仅读取并重现现有友元元数据，绝不修改生产 csproj 或成员可见性。
                friends = [n.findtext("_Parameter1") for n in tree.findall("./ItemGroup/AssemblyAttribute")
                           if n.get("Include") == "System.Runtime.CompilerServices.InternalsVisibleTo"]
                assert friends == ["MediaTools.BossKeyAgent"], "748fa53 的友元现状改变，停止。"
                attrs = work / "WindowsAssemblyAttributes.cs"
                attrs.write_text('[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MediaTools.BossKeyAgent")]\n')
                sources.append(attrs)
            compiled[name] = compile_sources("MediaTools." + name, sources, refs)

        winui_refs = [WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll"]
        winui_refs += sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll"))
        winui_refs += sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll"))
        package_root = WINUI / "evidence/tid-xc-winui-reconcile-1129r3/reference-packages"
        package_refs = sorted(package_root.glob("*/extracted/lib/net10.0*/*.dll"))
        assert len(package_refs) == 6 and all(p.is_file() for p in winui_refs), "既有官方引用缺失，停止。"
        spec = importlib.util.spec_from_file_location("fields_generator", WINUI / "tools/run_fixbatch_checks.py")
        assert spec and spec.loader
        generator = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(generator)
        fields = work / "XamlGeneratedFields.cs"
        generator.generate_fields(UI, fields)
        sources = sorted(p for p in UI.rglob("*.cs") if not {"obj", "bin", "backups"} & set(p.parts)) + [fields]
        compile_sources("MediaTools.WinUI", sources, netrefs + winui_refs + package_refs + list(compiled.values()))

        # 完全抽取生产日志类，不重写一份测试替身；本夹具不声称复现 WinUI 闪退。
        app = (UI / "App.xaml.cs").read_text()
        trace = work / "StartupTrace.Extracted.cs"
        trace.write_text("#nullable enable\nusing System;\nusing System.Diagnostics;\nusing System.IO;\nusing System.Text;\nusing System.Threading.Tasks;\nnamespace MediaTools.WinUI\n{\n"
                         + app[app.index("    internal static class StartupTrace"):])
        harness = compile_sources("StartupProbeSmoke", [trace, BASE / "StartupProbeSmoke.cs"], netrefs, "StartupProbeSmoke")
        cases = []
        for mode in ("normal", "normal", "fallback", "blocked", "fatal"):
            case = work / ("case-" + str(len(cases)) + "-" + mode)
            local = case / "local"
            temp = case / "temp"
            home = case / "home"
            for directory in (local, temp, home):
                directory.mkdir(parents=True)
            if mode in ("fallback", "blocked"):
                (local / "MediaTools.WinUI").write_text("合成的不可写路径夹具，不是真实设置。")
            if mode == "blocked":
                (temp / "MediaTools.WinUI-StartupDiagnostics").write_text("合成阻断夹具。")
            case_env = dict(env, HOME=str(home), XDG_DATA_HOME=str(local), TMPDIR=str(temp),
                            DOTNET_EnableDiagnostics="0", DOTNET_DbgEnableMiniDump="0", COMPlus_DbgEnableMiniDump="0")
            result = run("日志器冒烟 " + mode, [host, harness, "fatal" if mode == "fatal" else "normal"],
                         case_env, expect_success=mode != "fatal")
            files = sorted(case.rglob("*.log"))
            text = "\n".join(p.read_text(encoding="utf-8-sig") for p in files)
            if mode == "blocked":
                assert not files and result.returncode == 0, "日志失败影响了受测代码。"
            elif mode == "fatal":
                assert result.returncode != 0 and "AppDomain.UnhandledException" in text and "SMOKE_FATAL" in text
                assert "IsTerminating=True" in text, "未处理异常未落盘。"
            else:
                assert len(files) == 1 and "+08:00" in text and "smoke.complete" in text
                assert "smoke.throw.throw" in text and "SMOKE_INNER" in text and "HRESULT=0x" in text
                assert "smoke.throw.end" not in text and "smoke.same-exception" in text
                assert sum("smoke.parallel." in line for line in text.splitlines()) == 24
                if mode == "fallback":
                    assert "primary-sink-failed" in text and "MediaTools.WinUI-StartupDiagnostics" in str(files[0])
            cases.append({"mode": mode, "returncode": result.returncode,
                          "logs": [str(p.relative_to(ROOT)) for p in files], "result": "PASS"})
        assert Path(cases[0]["logs"][0]).name != Path(cases[1]["logs"][0]).name
        report["logger_cases"] = cases
        for path, expected in report["sources"].items():
            assert sha(ROOT / path) == expected, "源码在检查期间变化：" + path
        for path, expected in report["references"].items():
            assert sha(ROOT / path) == expected, "引用在检查期间变化：" + path
        report["result"] = "PASS_CSC_SPLIT_ASSEMBLIES_AND_LOGGER_ONLY"
        code = 0
    except (AssertionError, OSError, RuntimeError, ET.ParseError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL", error, file=sys.stderr)
        code = 1
    (work / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(report["result"], work / "report.json")
    return code


if __name__ == "__main__":
    sys.exit(main())
