#!/usr/bin/env python3
"""直接编译共用设置 C# 文件并运行存储自测；不调用 MSBuild，不构建 WinUI。"""

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", help="现有 dotnet 主机路径；不安装全局工具")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = WINUI / "artifacts" / ("settings-selftest-" + stamp)
    work.mkdir(parents=True)
    evidence = WINUI / "evidence/tid-xc-winui-s1-1127"
    evidence.mkdir(parents=True, exist_ok=True)
    report = {"at": stamp, "kind": "实际生产 C# 文件的无 UI 冒烟，不是 WinUI 构建", "steps": []}
    env = dict(os.environ)
    home = WINUI / ".tools/dotnet-cli-home"
    temp = work / "tmp"
    temp.mkdir()
    env.update({
        "DOTNET_CLI_HOME": str(home), "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1", "DOTNET_NOLOGO": "1",
        "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "1",
        "MSBUILDDISABLENODEREUSE": "1", "TMPDIR": str(temp),
        "NUGET_PACKAGES": str(WINUI / ".tools/nuget"),
    })

    def run(label, command):
        result = subprocess.run(command, cwd=WINUI, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=180)
        report["steps"].append({"label": label, "command": list(map(str, command)),
                                "returncode": result.returncode, "output": result.stdout})
        print(result.stdout, end="")
        if result.returncode:
            raise RuntimeError(label + " 失败")

    try:
        host = args.dotnet or shutil.which("dotnet")
        if not host:
            local = WINUI / ".tools/dotnet-10.0.100/dotnet"
            host = str(local) if local.is_file() else None
        if not host:
            raise RuntimeError("没有 .NET 主机。未执行 C# 自测；不能把 Python 复刻当作通过。")
        dotnet = Path(host).resolve()
        sdk_root = dotnet.parent
        compilers = sorted(sdk_root.glob("sdk/10.*/Roslyn/bincore/csc.dll"))
        refs = sorted(sdk_root.glob("packs/Microsoft.NETCore.App.Ref/10.*/ref/net10.0"))
        if not compilers or not refs:
            raise RuntimeError("需要现有 .NET 10 SDK 编译器与 net10.0 引用集；不还原 Windows 包。")
        run("运行时版本", [str(dotnet), "--version"])
        sources = sorted((WINUI / "src/MediaTools.WinUI/Settings").glob("*.cs")) + [
            ROOT / "src/MediaTools.Core/Settings/AppSettings.cs",
            WINUI / "tests/SettingsPersistenceSelfTest.cs",
        ]
        expected = {"WinUiSettings.cs", "SettingsService.cs", "JsonSettingsStore.cs", "AccentColorSettings.cs",
                    "ShellBehavior.cs", "StartupRegistration.cs", "AppSettings.cs", "SettingsPersistenceSelfTest.cs"}
        if {path.name for path in sources} != expected:
            raise RuntimeError("自测源文件必须是明确列出的设置实现、旧模型和自测入口。")
        report["sources"] = {str(p.relative_to(ROOT)): hashlib.sha256(p.read_bytes()).hexdigest()
                             for p in sources}
        output = work / "SettingsPersistenceSelfTest.dll"
        response = work / "compile.rsp"
        options = ["-nologo", "-nostdlib+", "-target:exe", "-langversion:14", "-nullable:disable",
                   "-warnaserror+", f'-out:"{output}"']
        options += [f'-reference:"{p}"' for p in sorted(refs[-1].glob("*.dll"))]
        options += [f'"{p}"' for p in sources]
        response.write_text("\n".join(options) + "\n", encoding="utf-8")
        run("共用设置 C# 局部编译（警告视为错误）", [str(dotnet), str(compilers[-1]), "-noconfig", "@" + str(response)])
        output.with_suffix(".runtimeconfig.json").write_text(json.dumps({
            "runtimeOptions": {"tfm": "net10.0", "framework": {
                "name": "Microsoft.NETCore.App", "version": "10.0.0"}}}), encoding="utf-8")
        run("默认值、边界、失败、快照隔离", [str(dotnet), str(output), "selftest", str(work / "cases")])
        restart = work / "跨进程重启夹具"
        run("独立写进程", [str(dotnet), str(output), "write", str(restart)])
        run("新读进程（模拟重启）", [str(dotnet), str(output), "read", str(restart)])
        report["result"] = "PASS_PRODUCTION_STORE_NON_UI"
        report["not_run"] = ["WinUI/XAML 编译", "Windows ApplicationData 路径 API 的真机调用", "Windows UI 与主题/DPI/导航"]
        code = 0
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    target = evidence / ("persistence-" + stamp + ".json")
    target.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
