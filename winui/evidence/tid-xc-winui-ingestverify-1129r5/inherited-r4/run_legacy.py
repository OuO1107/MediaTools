#!/usr/bin/env python3
"""保留段3旧安全场景，按先拷后验契约局部编译并运行，不执行 MSBuild。"""
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[1]
stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
work = HERE / "artifacts" / ("legacy-" + stamp)
work.mkdir(parents=True)
host = WINUI / ".tools/dotnet-10.0.100/dotnet"
refs = sorted((host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
report = {"at": stamp, "steps": [], "sources": {}, "not_run": ["MSBuild", "WinUI 应用构建", "Windows 真机"]}
code = 1
try:
    snapshots = []
    for source in (WINUI / "src/MediaTools.WinUI/Ingest/CardIngestService.cs", WINUI / "tests/CardIngestSelfTest.cs"):
        data = source.read_bytes()
        snapshot = work / source.name
        snapshot.write_bytes(data)
        snapshots.append(snapshot)
        report["sources"][str(source)] = {"sha256": hashlib.sha256(data).hexdigest(), "snapshot": str(snapshot)}
    output = work / "LegacyIngestChecks.dll"
    options = ["-nologo", "-nostdlib+", "-target:exe", "-langversion:14", "-warnaserror+", f'-out:"{output}"']
    options += [f'-reference:"{path}"' for path in refs] + [f'"{path}"' for path in snapshots]
    response = work / "compile.rsp"
    response.write_text("\n".join(options) + "\n", encoding="utf-8")
    output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
        "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
    env = dict(os.environ)
    env.update(TMPDIR=str(work), TMP=str(work), TEMP=str(work), DOTNET_CLI_TELEMETRY_OPTOUT="1", TZ="Asia/Shanghai")
    for label, command in (
        ("局部编译", [str(host), str(host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"), "-noconfig", "@" + str(response)]),
        ("段3保留安全回归", [str(host), str(output), str(work / "fixture")]),
    ):
        result = subprocess.run(command, cwd=work, env=env, capture_output=True, text=True, timeout=120)
        report["steps"].append({"label": label, "command": command, "returncode": result.returncode,
                                "output": result.stdout + result.stderr})
        print(result.stdout + result.stderr, end="", flush=True)
        if result.returncode:
            raise RuntimeError(label + "失败")
    report["source_changed_after_snapshot"] = [path for path, info in report["sources"].items()
        if hashlib.sha256(Path(path).read_bytes()).hexdigest() != info["sha256"]]
    if report["source_changed_after_snapshot"]:
        raise RuntimeError("测试期间源码变化，不算最终证据")
    code = 0
except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
    report["error"] = str(error)
report["result"] = "PASS_NON_WINDOWS_ONLY" if code == 0 else "FAIL"
target = HERE / ("legacy-" + stamp + ".json")
target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
print("证据：" + str(target), flush=True)
raise SystemExit(code)
