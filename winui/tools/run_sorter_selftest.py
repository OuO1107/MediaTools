#!/usr/bin/env python3
"""仅直接编译展示/反馈代码及模型并运行自测；不运行整理服务，不构建 WinUI。"""

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-s2-1127"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", type=Path, default=WINUI / ".tools/dotnet-10.0.100/dotnet")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = WINUI / "artifacts" / ("sorter-selftest-" + stamp)
    work.mkdir(parents=True)
    temp = work / "tmp"
    temp.mkdir()
    report = {"task_id": TASK, "at": stamp, "kind": __doc__, "steps": [],
              "not_run": ["整理/撤销文件操作", "WinUI/XAML 构建", "Windows 界面与拖放"]}
    env = dict(os.environ)
    env.update(DOTNET_CLI_HOME=str(WINUI / ".tools/dotnet-cli-home"),
               DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1",
               DOTNET_NOLOGO="1", TMPDIR=str(temp))

    def run(label, command):
        result = subprocess.run(list(map(str, command)), cwd=WINUI, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=90)
        report["steps"].append({"label": label, "command": list(map(str, command)),
                                "returncode": result.returncode, "output": result.stdout})
        print(result.stdout, end="")
        if result.returncode:
            raise RuntimeError(label + " 失败")

    try:
        host = args.dotnet.resolve()
        compilers = sorted(host.parent.glob("sdk/10.*/Roslyn/bincore/csc.dll"))
        refs = sorted(host.parent.glob("packs/Microsoft.NETCore.App.Ref/10.*/ref/net10.0"))
        if not host.is_file() or not compilers or not refs:
            raise RuntimeError("需要既有 .NET 10 SDK；本脚本不安装、还原或调用 MSBuild。")
        sources = [WINUI / "src/MediaTools.WinUI/Pages/SorterPageSupport.cs",
                   ROOT / "src/MediaTools.Core/Settings/AppSettings.cs",
                   ROOT / "src/MediaTools.Modules/Sorter/SorterModels.cs",
                   WINUI / "tests/SorterPageSupportSelfTest.cs"]
        report["sources"] = {str(p.relative_to(ROOT)): hashlib.sha256(p.read_bytes()).hexdigest()
                             for p in sources}
        output = work / "SorterPageSupportSelfTest.dll"
        response = work / "compile.rsp"
        options = ["-nologo", "-nostdlib+", "-target:exe", "-langversion:14", "-nullable:disable",
                   "-warnaserror+", f'-out:"{output}"']
        options += [f'-reference:"{p}"' for p in sorted(refs[-1].glob("*.dll"))]
        options += [f'"{p}"' for p in sources]
        response.write_text("\n".join(options) + "\n", encoding="utf-8")
        run("四文件局部 C# 自测编译（警告视为错误）", [host, compilers[-1], "-noconfig", "@" + str(response)])
        output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
            "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}), encoding="utf-8")
        run("真实展示/线程安全反馈代码自测", [host, output])
        report["result"] = "PASS_SORTER_SUPPORT_NON_UI"
        code = 0
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    evidence = WINUI / "evidence" / TASK
    evidence.mkdir(parents=True, exist_ok=True)
    target = evidence / ("support-" + stamp + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
