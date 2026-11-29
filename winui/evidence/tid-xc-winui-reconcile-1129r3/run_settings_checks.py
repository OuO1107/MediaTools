#!/usr/bin/env python3
"""设置恢复单：生产 C# 冒烟与真实引用局部编译，不运行 MSBuild/XAML 构建。"""
import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[2]
ROOT = WINUI.parent
TASK = "tid-xc-winui-settingsrestore-1129"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
EVENTS = {"Click", "SelectionChanged", "Toggled", "ValueChanged", "DragOver", "Drop", "Navigated", "Loaded", "Unloaded", "SizeChanged", "PreviewKeyDown", "Checked", "Unchecked", "KeyDown", "LostFocus", "TextChanged"}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def generate_fields(ui, target):
    lines = ["#nullable enable"]
    for path in sorted(ui.rglob("*.xaml")):
        tree = ET.parse(path)
        namespace, name = tree.getroot().attrib[X + "Class"].rsplit(".", 1)
        fields, wires = [], []
        for index, node in enumerate(tree.iter()):
            if not node.tag.startswith(P):
                continue
            kind = "Microsoft.UI.Xaml.Controls." + node.tag.removeprefix(P)
            field = node.get(X + "Name")
            if field:
                fields.append(f"private {kind} {field} = null!;")
                wires.append(f"_ = {field};")
            events = [(key, value) for key, value in node.attrib.items() if key in EVENTS]
            if events:
                variable = f"__wire{index}"
                wires.append(f"{kind} {variable} = null!;")
                wires.extend(f"{variable}.{event} += {handler};" for event, handler in events)
        lines.append("namespace " + namespace + " { public partial class " + name + " {\n"
                     + "\n".join(fields) + "\nprivate void InitializeComponent() {\n"
                     + "\n".join(wires) + "\n} } }")
    target.write_text("\n".join(lines) + "\n", encoding="utf-8")


def static_checks():
    ui = WINUI / "src/MediaTools.WinUI"
    page = ET.parse(ui / "Pages/SettingsPage.xaml")
    before = ET.parse(Path(__file__).resolve().parent / "inputs/settings-before.xaml")
    current_resources = page.getroot().find(P + "Page.Resources")
    previous_resources = before.getroot().find(P + "Page.Resources")
    assert current_resources is not None and previous_resources is not None, "页面资源缺失"
    assert ET.tostring(current_resources) == ET.tostring(previous_resources), "官方卡片间距/样式发生改变"
    titles = [node.get("Text") for node in page.iter(P + "TextBlock") if node.get("AutomationProperties.HeadingLevel") == "Level2"]
    assert titles == ["外观", "启动行为", "外部工具", "关于"], titles
    cards = [node for node in page.iter(P + "Border") if node.get("Style") == "{StaticResource SettingsCardStyle}"]
    assert len(cards) == 13, len(cards)
    for node in cards:
        assert len(node) == 1 and not list(node.iter(P + "Border"))[1:], "一卡不得嵌多卡"
    names = {node.get(X + "Name"): node for node in page.iter() if node.get(X + "Name")}
    assert {"ThemeSelector", "FollowAccentToggle", "AccentPresetSelector", "CustomAccentInput", "StartWithWindowsToggle", "StartMinimizedToggle", "CloseToTrayToggle", "PythonStatus", "PythonPathText", "FfprobeStatus", "FfprobePathText", "FfmpegStatus", "FfmpegPathText", "VersionText", "SettingsLocation", "ToolsHeader"} <= set(names)
    assert not {"WorkersInput", "SamplesSelector", "GroupSelector", "ModeSelector", "DeleteOriginalsToggle"} & set(names), "整理选项不许回迁"
    cs = (ui / "Pages/SettingsPage.xaml.cs").read_text()
    assert "var candidate = _settings.Snapshot;" in cs and "_settings.Save(candidate)" in cs
    assert 'section == "tools"' in cs and "ToolsHeader.StartBringIntoView()" in cs
    assert "!_accentEdited" in cs, "系统颜色更新后无编辑失焦不能关闭系统跟随"
    assert "probeVersion: false" in cs, "路径选择不能偷偷执行用户程序"
    shell = (ui / "MainWindow.xaml.cs").read_text()
    assert "args.Cancel = true" in shell and "AppWindow.Hide()" in shell and "_exitRequested = true" in shell
    assert "presenter.Restore()" in shell
    tray = (ui / "TrayApplicationIcon.cs").read_text()
    assert "DoubleClickCommand = showCommand" in tray and "Command = showCommand" in tray and "Command = exitCommand" in tray
    print("PASS 13 张一卡一行、四组、原官方令牌不变、事件/导航/托盘接线静态契约")
    return {"cards": len(cards), "sections": titles, "kind": "源码契约；不代表 Windows 视觉验收"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("production", "ui-types", "static"), default="production")
    parser.add_argument("--sdk-winui", type=Path, default=Path("/home/hatch/workspace/fish/wt-mediatools-winui/winui"))
    args = parser.parse_args()
    evidence = Path(__file__).resolve().parent / "runs-settings"
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = evidence / (args.mode + "-" + stamp)
    work.mkdir(parents=True)
    report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "mode": args.mode, "steps": [], "not_run": ["MSBuild/XAML/Windows 全量构建", "Windows 托盘显形、计划任务实际拉起", "WinUI 实显、DPI、截图验收"]}
    code = 0
    try:
        report["static"] = static_checks()
        if args.mode != "static":
            sdk = args.sdk_winui / ".tools/dotnet-10.0.100"
            host = sdk / "dotnet"
            compiler = sdk / "sdk/10.0.100/Roslyn/bincore/csc.dll"
            refs = sorted((sdk / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
            assert host.is_file() and compiler.is_file() and refs, "既有 SDK 不可用，不下载替代"
            env = dict(os.environ, DOTNET_CLI_HOME=str(work / "cli-home"), DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", TMPDIR=str(work), TZ="Asia/Shanghai")
            def run(label, command):
                result = subprocess.run(list(map(str, command)), cwd=work, env=env, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=180)
                report["steps"].append({"label": label, "command": list(map(str, command)), "returncode": result.returncode, "output": result.stdout})
                print(result.stdout, end="")
                if result.returncode:
                    raise RuntimeError(label + " 失败")
            def compile_sources(label, sources, references, main_class=None):
                output = work / (label + ".dll")
                options = ["-nologo", "-nostdlib+", "-target:exe" if main_class else "-target:library", "-nullable:disable", "-langversion:14", "-warnaserror+", "-nowarn:1701,1702", f'-out:"{output}"']
                if main_class:
                    options.append("-main:" + main_class)
                options += [f'-reference:"{path}"' for path in references]
                options += [f'"{path}"' for path in sources]
                rsp = work / (label + ".rsp")
                rsp.write_text("\n".join(options) + "\n")
                report.setdefault("sources", {}).update({str(p): digest(p) for p in sources})
                report.setdefault("references", {}).update({str(p): digest(p) for p in references})
                run(label, [host, compiler, "-noconfig", "@" + str(rsp)])
                if main_class:
                    output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {"tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
                return output
            ui = WINUI / "src/MediaTools.WinUI"
            if args.mode == "production":
                sources = sorted((ui / "Settings").glob("*.cs")) + [ROOT / "src/MediaTools.Core/Settings/AppSettings.cs", ROOT / "src/MediaTools.Core/AppPaths.cs", ROOT / "src/MediaTools.Core/Logging/AppLog.cs", ROOT / "src/MediaTools.Core/Platform/ToolLocator.cs", ROOT / "src/MediaTools.Core/Platform/ExternalProcessRunner.cs"]
                restored = compile_sources("SettingsRestoreChecks", sources + [WINUI / "tests/SettingsRestoreSelfTest.cs"], refs, "SettingsRestoreSelfTest")
                run("生产设置逻辑冒烟", [host, restored, "selftest", work / "cases"])
                run("独立写进程", [host, restored, "write", work / "restart"])
                run("独立读进程", [host, restored, "read", work / "restart"])
                baseline = compile_sources("PreviousPersistenceChecks", sources + [WINUI / "tests/SettingsPersistenceSelfTest.cs"], refs, "SettingsPersistenceSelfTest")
                run("原持久化冒烟回归", [host, baseline, "selftest", work / "baseline"])
            else:
                refs.append(args.sdk_winui / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll")
                refs.extend(sorted((args.sdk_winui / ".tools/sorter-api-s2").glob("*/Microsoft*.dll")))
                refs.extend(sorted((args.sdk_winui / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll")))
                for package in ["h-notifyicon-winui-2.4.1", "h-notifyicon-2.4.1", "h.generatedicons.system.drawing-2.4.1", "system.drawing.common-10.0.0"]:
                    found = sorted((Path(__file__).resolve().parent / "reference-packages" / ("download-" + package) / "extracted/lib").glob("net10.0*/*.dll"))
                    assert found, "缺少隔离参考包 " + package
                    refs.extend(found)
                sources = sorted(ui.rglob("*.cs"))
                for project in ("MediaTools.Shared", "MediaTools.Services", "MediaTools.Windows"):
                    csproj = WINUI / "src" / project / (project + ".csproj")
                    for node in ET.parse(csproj).findall("./ItemGroup/Compile"):
                        sources.append((csproj.parent / node.attrib["Include"].replace("\\", "/")).resolve())
                fields = work / "XamlGeneratedFields.cs"
                generate_fields(ui, fields)
                compile_sources("SettingsRealReferenceChecks", sources + [fields], refs)
            for path, expected in report["sources"].items():
                assert digest(Path(path)) == expected, "检查期间源码变化 " + path
        report["result"] = "PASS_NON_WINDOWS_ONLY"
    except (OSError, AssertionError, RuntimeError, ET.ParseError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    (work / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(report["result"], str(work / "report.json"))
    return code


if __name__ == "__main__":
    sys.exit(main())
