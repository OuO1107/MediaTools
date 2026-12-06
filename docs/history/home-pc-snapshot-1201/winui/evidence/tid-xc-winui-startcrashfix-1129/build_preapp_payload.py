#!/usr/bin/env python3
"""用既有 SDK 编译可注入的 Main 前诊断钩子并写校验清单；不构建 WinUI。"""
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
SDK = ROOT / "winui/.tools/dotnet-10.0.100"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output-dir", type=Path, default=BASE / "payload")
    args = parser.parse_args()
    output_dir = args.output_dir.resolve()
    output_dir.mkdir(parents=True, exist_ok=True)
    host = SDK / "dotnet"
    compiler = SDK / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    refs = sorted((SDK / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
    assert host.is_file() and compiler.is_file() and refs, "既有 SDK 不完整；不下载、不还原。"
    output = output_dir / "StartupEarlyTrace.dll"
    response = output_dir / "StartupEarlyTrace.rsp"
    options = ["-nologo", "-nostdlib+", "-langversion:14", "-nullable:enable", "-warnaserror+",
               "-deterministic+", "-optimize+", "-target:library", f'-out:"{output}"',
               *(f'-reference:"{path}"' for path in refs), f'"{BASE / "StartupEarlyTrace.cs"}"']
    response.write_text("\n".join(options) + "\n", encoding="utf-8")
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_CLI_HOME=str(output_dir / "cli-home"),
               TMPDIR=str(output_dir), TZ="Asia/Shanghai")
    command = [str(host), str(compiler), "-noconfig", "@" + str(response)]
    result = subprocess.run(command, cwd=ROOT, env=env, text=True,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60)
    (output_dir / "compile.log").write_text(result.stdout, encoding="utf-8")
    print("csc RC=" + str(result.returncode), result.stdout, end="")
    if result.returncode:
        return result.returncode
    digest = hashlib.sha256(output.read_bytes()).hexdigest()
    manifest = {"task_id": "tid-xc-winui-startcrashfix-1129", "file": output.name,
                "sha256": digest, "bytes": output.stat().st_size,
                "built_at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(),
                "not_verified": ["Windows 加载与真机启动"]}
    (output_dir / "SHA256.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
                                             encoding="utf-8")
    print("payload sha256=" + digest + " bytes=" + str(output.stat().st_size))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
