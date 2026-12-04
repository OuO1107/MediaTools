#!/usr/bin/env python3
"""老板键自启夹具和真实引用局部 csc；不运行 MSBuild、WinUI、UAC 或系统计划任务。"""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
WINUI = ROOT / "winui"
BASE = WINUI / "evidence/tid-xc-winui-bosskeyauto-1205"


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("launch", "controller", "platform"), default="launch")
    args = parser.parse_args()
    work = BASE / (args.mode + "-" + datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%S-%f"))
    work.mkdir(parents=True, exist_ok=False)
    host = WINUI / ".tools/dotnet-10.0.100/dotnet"
    compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    refs = sorted((host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
    windows = WINUI / "src/MediaTools.Windows"
    sources = [windows / "BossKeyLaunch.cs", WINUI / "tests/BossKeyLaunchSelfTest.cs"]
    entry = "BossKeyLaunchSelfTest"
    if args.mode == "controller":
        sources = [windows / ("BossKey" + part + ".cs") for part in ("Launch", "Controller", "Protocol", "Session", "Preferences")]
        sources.append(WINUI / "tests/BossKeyAutoControllerSelfTest.cs")
        entry = "BossKeyAutoControllerSelfTest"
    elif args.mode == "platform":
        sources = sorted(windows.glob("*.cs")) + sorted((WINUI / "src/MediaTools.BossKeyAgent").glob("*.cs"))
    output = work / "BossKeyAutoChecks.dll"
    report = {"mode": args.mode, "steps": [], "not_run": ["Windows构建/XAML", "Win32身份核验/热键", "真实计划任务/UAC"]}
    env = dict(os.environ)
    for folder in ("home", "config", "tmp"):
        (work / folder).mkdir()
    env.update(HOME=str(work / "home"), DOTNET_CLI_HOME=str(work / "home"), XDG_CONFIG_HOME=str(work / "config"),
               TMPDIR="/tmp" if args.mode == "controller" else str(work / "tmp"),
               DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1")
    # Linux命名管道夹具使用Unix socket；短临时路径避免108字节路径上限，输出仍只写本单证据。
    try:
        if not compiler.is_file() or not refs:
            raise RuntimeError("既有SDK不可用；不安装不还原")
        report["sources"] = {str(p.relative_to(ROOT)): digest(p) for p in sources}
        report["references"] = {str(p.relative_to(ROOT)): digest(p) for p in refs}
        options = ["-nologo", "-nostdlib+", "-langversion:14", "-nullable:enable", "-warnaserror+", "-nowarn:1701,1702",
                   "-target:" + ("library" if args.mode == "platform" else "exe"), f'-out:"{output}"']
        if args.mode != "platform":
            options.append("-main:" + entry)
        options.extend(f'-reference:"{p}"' for p in refs)
        options.extend(f'"{p}"' for p in sources)
        response = work / "compile.rsp"
        response.write_text("\n".join(options) + "\n")
        commands = [[str(host), str(compiler), "-noconfig", "@" + str(response)]]
        if args.mode != "platform":
            output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
                "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
            invocation = [str(host), str(output), str(work / "fixture")]
            if args.mode == "launch" and hasattr(os, "mkfifo"):
                blocked = work / "blocked-params-fifo"
                os.mkfifo(blocked)
                invocation.append(str(blocked))
            commands.append(invocation)
        for command in commands:
            result = subprocess.run(command, cwd=ROOT, env=env, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            report["steps"].append({"command": command, "returncode": result.returncode, "output": result.stdout})
            print(result.stdout, end="", flush=True)
            if result.returncode:
                raise RuntimeError("局部检查失败，见原始输出")
        if any(digest(ROOT / name) != value for name, value in report["sources"].items()):
            raise RuntimeError("检查期间源码已变更")
        report["result"] = "PASS_NON_WINDOWS_ONLY"
        code = 0
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    (work / "result.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print("证据：" + str((work / "result.json").relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
