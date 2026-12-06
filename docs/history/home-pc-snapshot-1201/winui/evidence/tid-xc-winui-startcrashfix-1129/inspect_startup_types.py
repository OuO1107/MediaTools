#!/usr/bin/env python3
"""窄范围反射类型加载检查；不构建应用、不调用 WinUI、不修改设置。"""
import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
WINUI = ROOT / "winui"
SDK = WINUI / ".tools/dotnet-10.0.100"
PRIOR = WINUI / "evidence/tid-xc-winui-startcrash-1129/verify-20261129-164919-034644"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--assembly", type=Path, default=PRIOR / "MediaTools.WinUI.dll")
    parser.add_argument("--initialize-notify-module", action="store_true",
                        help="仅执行已审过的固定托盘 DLL 纯托管注册初始化器，不创建托盘。")
    args = parser.parse_args()
    assembly = args.assembly.resolve()
    assert assembly.is_relative_to(WINUI) and assembly.is_file()
    work = BASE / ("types-" + datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f"))
    work.mkdir()
    prior = json.loads((PRIOR / "report.json").read_text())
    paths = [ROOT / p for p in prior["references"] if "/packs/" not in p]
    paths += sorted(assembly.parent.glob("MediaTools.*.dll"))
    assert all(p.is_file() for p in paths), "既有依赖不完整；不下载、不还原。"
    listing = work / "dependencies.txt"
    listing.write_text("\n".join(map(str, dict.fromkeys(paths))) + "\n")
    refs = sorted((SDK / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
    host = SDK / "dotnet"
    output = work / "InspectStartupTypes.dll"
    rsp = work / "compile.rsp"
    rsp.write_text("\n".join(["-nologo", "-nostdlib+", "-nullable:enable", "-warnaserror+", "-target:exe",
                              f'-out:"{output}"', *(f'-reference:"{p}"' for p in refs),
                              f'"{BASE / "InspectStartupTypes.cs"}"']) + "\n")
    output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
        "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1",
               DOTNET_NOLOGO="1", DOTNET_CLI_HOME=str(work / "cli-home"), TZ="Asia/Shanghai")
    report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "assembly": str(assembly),
              "sha256": hashlib.sha256(assembly.read_bytes()).hexdigest(), "steps": [],
              "dependencies": {str(p.relative_to(ROOT)): hashlib.sha256(p.read_bytes()).hexdigest() for p in paths},
              "not_verified": ["Windows 生成引导与模块初始化", "原生激活/XAML", "原闪退与窗口显示"]}
    inspect_command = [host, output, assembly, listing]
    if args.initialize_notify_module:
        notify = [p for p in paths if p.name == "H.NotifyIcon.WinUI.dll"]
        assert len(notify) == 1
        inspect_command.append(notify[0])
    compile_command = [host, SDK / "sdk/10.0.100/Roslyn/bincore/csc.dll", "-noconfig", "@" + str(rsp)]
    steps = (("诊断器 csc", compile_command, "compile.log"),
             ("真实程序集类型加载", inspect_command, "type-load.log"))
    for label, command, log_name in steps:
        argv = list(map(str, command))
        result = subprocess.run(argv, cwd=ROOT, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60)
        report["steps"].append({"label": label, "command": argv,
                                "returncode": result.returncode, "output": result.stdout})
        (work / log_name).write_text(result.stdout)
        print(label, "RC=" + str(result.returncode), result.stdout, flush=True)
        if result.returncode:
            break
    report["result"] = "PASS_TYPE_LOAD_ONLY" if result.returncode == 0 else "FAIL_TYPE_LOAD_ONLY"
    (work / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(report["result"], work / "report.json")
    return result.returncode


if __name__ == "__main__":
    raise SystemExit(main())
