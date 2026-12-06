#!/usr/bin/env python3
"""按真实 XAML 命名类型编译 IsEnabled 调用；只做 API 片段冒烟，不构建 WinUI。"""

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--page", type=Path, default=WINUI / "src/MediaTools.WinUI/Pages/SettingsPage.xaml")
    parser.add_argument("--winui-dll", type=Path, required=True, help="现有的 2.7.0 官方 Microsoft.WinUI.dll")
    parser.add_argument("--dotnet", type=Path, default=WINUI / ".tools/dotnet-10.0.100/dotnet")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = WINUI / "artifacts" / ("settings-api-" + stamp)
    work.mkdir(parents=True)
    report = {"at": stamp, "kind": __doc__, "not_run": ["完整 SettingsPage C# 编译", "XAML 编译器", "Windows 界面"]}
    try:
        dotnet = args.dotnet.resolve()
        compilers = sorted(dotnet.parent.glob("sdk/10.*/Roslyn/bincore/csc.dll"))
        refs = sorted(dotnet.parent.glob("packs/Microsoft.NETCore.App.Ref/10.*/ref/net10.0"))
        if not compilers or not refs or not args.winui_dll.is_file():
            raise RuntimeError("需要现有 .NET 10 SDK 与官方 WinUI DLL；本脚本不安装或还原依赖。")
        source = (WINUI / "src/MediaTools.WinUI/Pages/SettingsPage.xaml.cs").read_text(encoding="utf-8")
        source = re.sub(r"//[^\n]*|/\*.*?\*/", "", source, flags=re.S)
        names = sorted(set(re.findall(r"\b(\w+)\.IsEnabled\s*=", source)))
        nodes = {n.attrib[X + "Name"]: n for n in ET.parse(args.page).iter() if X + "Name" in n.attrib}
        if not names:
            raise RuntimeError("没有找到真实 IsEnabled 调用，不能空跑通过。")
        types = {}
        for name in names:
            if name not in nodes or not nodes[name].tag.startswith(P):
                raise RuntimeError("无法解析原生 XAML 命名类型：" + name)
            types[name] = nodes[name].tag.removeprefix(P)
        arguments = ", ".join(f"{kind} {name}" for name, kind in types.items())
        statements = "\n".join(f"        {name}.IsEnabled = false;" for name in names)
        probe = work / "SettingsPageControlApi.cs"
        probe.write_text("using Microsoft.UI.Xaml.Controls;\n"
                         "internal static class SettingsPageControlApi\n{\n"
                         f"    internal static void Check({arguments})\n    {{\n{statements}\n    }}\n}}\n",
                         encoding="utf-8")
        response = work / "compile.rsp"
        # 与办公电脑原命令一致：跨 net6 引用的 1701/1702 已由原工程抑制，不是本次放宽门禁。
        options = ["-nologo", "-nostdlib+", "-target:library", "-langversion:14", "-warnaserror+", "-nowarn:1701,1702",
                   f'-out:"{work / "SettingsPageControlApi.dll"}"']
        options += [f'-reference:"{p}"' for p in sorted(refs[-1].glob("*.dll"))]
        options += [f'-reference:"{args.winui_dll.resolve()}"', f'"{probe}"']
        response.write_text("\n".join(options) + "\n", encoding="utf-8")
        env = dict(os.environ)
        env.update(DOTNET_CLI_HOME=str(WINUI / ".tools/dotnet-cli-home"),
                   DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1",
                   DOTNET_NOLOGO="1", TMPDIR=str(work))
        command = [str(dotnet), str(compilers[-1]), "-noconfig", "@" + str(response)]
        result = subprocess.run(command, cwd=WINUI, env=env, text=True, stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, timeout=90)
        report.update(command=command, types=types, page=str(args.page.resolve()),
                      page_sha256=hashlib.sha256(args.page.read_bytes()).hexdigest(),
                      winui_dll_sha256=hashlib.sha256(args.winui_dll.read_bytes()).hexdigest(),
                      returncode=result.returncode, output=result.stdout,
                      result="PASS_REAL_WINUI_API_FRAGMENT" if result.returncode == 0 else "FAIL")
        code = 0 if result.returncode == 0 else 1
    except (OSError, RuntimeError, ET.ParseError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        code = 1
    evidence = WINUI / "evidence/tid-xc-winui-s1f-1127"
    evidence.mkdir(parents=True, exist_ok=True)
    target = evidence / ("api-smoke-" + stamp + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print("证据：" + str(target.relative_to(WINUI)))
    return code


if __name__ == "__main__":
    sys.exit(main())
