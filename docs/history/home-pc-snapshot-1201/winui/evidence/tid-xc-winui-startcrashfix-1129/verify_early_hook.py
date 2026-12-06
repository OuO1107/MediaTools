#!/usr/bin/env python3
"""验证 Main 前钩子顺序、红绿与落盘失败隔离；不运行或构建 WinUI。"""
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import resource
import subprocess
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
SDK = ROOT / "winui/.tools/dotnet-10.0.100"


def sha(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main() -> int:
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    work = BASE / ("hook-check-" + datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f"))
    work.mkdir()
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_CLI_HOME=str(work / "cli-home"), TZ="Asia/Shanghai",
               DOTNET_EnableDiagnostics="0", DOTNET_DbgEnableMiniDump="0", COMPlus_DbgEnableMiniDump="0")
    env.pop("DOTNET_STARTUP_HOOKS", None)
    host = SDK / "dotnet"
    refs = sorted((SDK / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
    report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "steps": [], "cases": [],
              "sources": {p.name: sha(p) for p in (BASE / "StartupEarlyTrace.cs", BASE / "EarlyHookFixture.cs")},
              "not_verified": ["Windows PowerShell 包装器执行", "原 Windows 闪退/原生 fail-fast", "真机窗口与截图"]}

    def run(label, command, run_env=env):
        argv = list(map(str, command))
        result = subprocess.run(argv, cwd=ROOT, env=run_env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=30)
        report["steps"].append({"label": label, "command": argv,
                                "returncode": result.returncode, "output": result.stdout})
        print(label, "RC=" + str(result.returncode), flush=True)
        return result

    def compile_file(name, source, library):
        output = work / (name + ".dll")
        options = ["-nologo", "-nostdlib+", "-langversion:14", "-nullable:enable", "-warnaserror+",
                   "-deterministic+", "-optimize+", "-target:" + ("library" if library else "exe"),
                   f'-out:"{output}"', *(f'-reference:"{p}"' for p in refs), f'"{source}"']
        rsp = work / (name + ".rsp")
        rsp.write_text("\n".join(options) + "\n")
        result = run("csc " + name, [host, SDK / "sdk/10.0.100/Roslyn/bincore/csc.dll", "-noconfig", "@" + str(rsp)])
        assert result.returncode == 0, result.stdout
        if not library:
            output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
                "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
        return output

    try:
        assert host.is_file() and refs, "既有 SDK 不完整；不安装、不还原。"
        hook = compile_file("StartupEarlyTrace", BASE / "StartupEarlyTrace.cs", True)
        fixture = compile_file("EarlyHookFixture", BASE / "EarlyHookFixture.cs", False)
        non_target_fixture = compile_file("NonTargetFixture", BASE / "EarlyHookFixture.cs", False)
        cases = (
            ("red-nohook", "red", "no-hook"),
            ("red", "red", "normal"),
            ("red-repeat", "red", "normal"),
            ("green", "green", "normal"),
            ("green-repeat", "green", "normal"),
            ("fallback-red", "red", "fallback-only"),
            ("blocked-green", "green", "both-sinks-blocked"),
            ("blocked-red", "red", "both-sinks-blocked"),
            ("non-target", "green", "non-target"),
            ("host-trace", "green", "host-trace"),
        )
        for label, mode, scenario in cases:
            case = work / label
            case.mkdir()
            local, temp, home = (case / name for name in ("local", "temp", "home"))
            for path in (local, temp, home):
                path.mkdir()
            no_hook = scenario == "no-hook"
            fallback_only = scenario == "fallback-only"
            both_sinks_blocked = scenario == "both-sinks-blocked"
            non_target = scenario == "non-target"
            if fallback_only or both_sinks_blocked:
                (local / "MediaTools.WinUI").write_text("合成阻断文件。")
            if both_sinks_blocked:
                (temp / "MediaTools.WinUI-StartupDiagnostics").write_text("合成阻断文件。")
            marker = case / "main-marker.txt"
            case_env = dict(env, HOME=str(home), XDG_DATA_HOME=str(local), TMPDIR=str(temp),
                            MEDIATOOLS_HOOK_FIXTURE=mode, MEDIATOOLS_HOOK_MAIN_MARKER=str(marker))
            if not no_hook:
                case_env["DOTNET_STARTUP_HOOKS"] = str(hook)
            trace_path = case / "host-trace.log" if scenario == "host-trace" else None
            if trace_path is not None:
                case_env.update(DOTNET_HOST_TRACE="1", DOTNET_HOST_TRACEFILE=str(trace_path),
                                DOTNET_HOST_TRACE_VERBOSITY="4")
            result = run("fixture " + label, [host, non_target_fixture if non_target else fixture], case_env)
            logs = sorted(case.rglob("startup-preapp-*.log"))
            text = "\n".join(p.read_text(encoding="utf-8-sig") for p in logs)
            assert (result.returncode != 0) == (mode == "red"), "探针改变了原红绿结果。"
            assert marker.exists() == (mode != "red"), "Main 可达性不符。"
            if no_hook or both_sinks_blocked or non_target:
                assert not logs, "不应产生日志。"
            else:
                assert len(logs) == 1 and "Hook.Initialize entry=EarlyHookFixture" in text
                assert "Hook.handlers-ready" in text
                if mode == "red":
                    assert "Hook.FirstChance" in text and "System.TypeLoadException" in text
                    assert "FIXTURE_PRE_MAIN_TYPELOAD" in text and "Hook.UnhandledException" in text
                if fallback_only:
                    assert "primary-sink-failed" in text and "MediaTools.WinUI-StartupDiagnostics" in str(logs[0])
            if trace_path is not None:
                assert trace_path.is_file() and trace_path.stat().st_size > 0, ".NET 10 宿主追踪变量未生效。"
                report["host_trace"] = {"path": str(trace_path.relative_to(ROOT)), "bytes": trace_path.stat().st_size}
            report["cases"].append({"label": label, "returncode": result.returncode,
                "main_reached": marker.exists(), "logs": [str(p.relative_to(ROOT)) for p in logs], "result": "PASS"})
        assert all(sha(BASE / name) == expected for name, expected in report["sources"].items())
        report.update(result="PASS_PRE_MAIN_HOOK_FIXTURES_ONLY", hook=str(hook.relative_to(ROOT)), hook_sha256=sha(hook))
    except (AssertionError, OSError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL", error, flush=True)
    (work / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(report["result"], work / "report.json")
    return int(report["result"] == "FAIL")


if __name__ == "__main__":
    raise SystemExit(main())
