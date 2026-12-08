#!/usr/bin/env python3
"""只编译并运行 Win2D 五桶投影自测；不启动 WinUI、不操作用户素材。"""
from __future__ import annotations

from datetime import datetime
import json
from pathlib import Path
import os
import shutil
import subprocess
import sys
try:
    from zoneinfo import ZoneInfo
except ImportError:  # pragma: no cover - Windows Python may not ship tzdata
    ZoneInfo = None

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent

def main() -> int:
    try:
        now = datetime.now(ZoneInfo("Asia/Shanghai")) if ZoneInfo is not None else datetime.now().astimezone()
    except Exception:
        now = datetime.now().astimezone()
    stamp = now.strftime("%Y%m%d-%H%M%S-%f")
    work = ROOT / ".git/studio-phase3" / ("win2d-projection-selftest-" + stamp)
    work.mkdir(parents=True)
    temp = work / "tmp"
    temp.mkdir()
    report = {"at": stamp, "steps": [], "not_run": ["WinUI/XAML 构建", "真实文件整理"]}
    env = dict(os.environ)
    env.update(DOTNET_CLI_HOME=str(WINUI / ".tools/dotnet-cli-home"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1", TMPDIR=str(temp))
    local_dotnet = WINUI / ".tools/dotnet-10.0.100/dotnet"
    dotnet = local_dotnet if local_dotnet.exists() else Path(shutil.which("dotnet") or "dotnet")
    dotnet_path = Path(dotnet).resolve()
    sdk = dotnet_path.parent / "sdk"
    compiler = sorted(sdk.glob("10.*/Roslyn/bincore/csc.dll"))[-1]
    refs = sorted(Path(str(dotnet)).parent.glob("packs/Microsoft.NETCore.App.Ref/10.*/ref/net10.0"))[-1]
    sources = [ROOT / "src/MediaTools.Modules/Sorter/SorterModels.cs",
               WINUI / "src/MediaTools.WinUI/Win2D/CategoryBlockProjection.cs",
               WINUI / "tests/Win2DProjectionSelfTest.cs"]
    output = work / "Win2DProjectionSelfTest.dll"
    rsp = work / "compile.rsp"
    options = ["-nologo", "-nostdlib+", "-target:exe", "-langversion:14", "-nullable:disable", "-warnaserror+", f'-out:"{output}"']
    options += [f'-reference:"{p}"' for p in sorted(refs.glob("*.dll"))]
    options += [f'"{p}"' for p in sources]
    rsp.write_text("\n".join(options) + "\n", encoding="utf-8")
    result = subprocess.run([str(dotnet), str(compiler), "-noconfig", "@" + str(rsp)], cwd=WINUI, env=env,
                            text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90)
    report["steps"].append({"label": "编译", "returncode": result.returncode, "output": result.stdout})
    print(result.stdout, end="")
    if result.returncode:
        report["result"] = "FAIL_COMPILE"
    else:
        (output.with_suffix(".runtimeconfig.json")).write_text(json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}), encoding="utf-8")
        run = subprocess.run([str(dotnet), str(output)], cwd=WINUI, env=env, text=True,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90)
        report["steps"].append({"label": "运行", "returncode": run.returncode, "output": run.stdout})
        print(run.stdout, end="")
        report["result"] = "PASS_WIN2D_PROJECTION" if run.returncode == 0 else "FAIL_RUN"
    evidence = ROOT / ".git/studio-phase3"
    evidence.mkdir(parents=True, exist_ok=True)
    target = evidence / ("win2d-projection-" + stamp + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("证据：" + str(target.relative_to(ROOT)))
    return 0 if report["result"] == "PASS_WIN2D_PROJECTION" else 1

if __name__ == "__main__":
    sys.exit(main())
