#!/usr/bin/env python3
"""逻辑交互修复批：真实引用局部 csc、XAML 结构与事件签名自检；绝不构建或运行 WinUI。"""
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

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-fixbatch-1128"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
EVENTS = {"Click", "SelectionChanged", "TextChanged", "Toggled", "ValueChanged", "DragOver", "Drop",
          "Navigated", "Loaded", "Unloaded", "SizeChanged", "PreviewKeyDown", "Checked", "Unchecked"}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def generate_fields(ui, target):
    """补真实类型的字段与委托连接。不调用初始化，不用假原生API或降级警告。

    旧生成器只赋 null!，未在代码后部使用的真实命名字段会误报 CS0414。
    此处同时读取全部字段，模拟生成初始化对字段的使用，不屏蔽任何新警告。
    """
    result = ["#nullable enable"]
    for path in sorted(ui.glob("**/*.xaml")):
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
        result.append("namespace " + namespace + " { public partial class " + name + " {\n"
                      + "\n".join(fields) + "\nprivate void InitializeComponent() {\n"
                      + "\n".join(wires) + "\n} } }")
    target.write_text("\n".join(result) + "\n", encoding="utf-8")


def static_checks(ui):
    page = ui / "Pages/SorterPage.xaml"
    tree = ET.parse(page)
    names = {node.get(X + "Name"): node for node in tree.iter() if node.get(X + "Name")}
    assert "OptionsText" not in names, "只读选项摘要未撤掉"
    expected = {"ModeSelector": "RadioButtons", "GroupSelector": "ComboBox", "WorkersInput": "NumberBox",
                "SamplesSelector": "ComboBox", "DeleteOriginalsToggle": "ToggleSwitch", "OpenOutputCheck": "CheckBox"}
    for name, kind in expected.items():
        assert names[name].tag == P + kind, name + "不是真控件"
    details = names["DetailsExpander"]
    detail_names = {node.get(X + "Name") for node in details.iter()}
    assert {"ManifestLabel", "ManifestPathText", "DetailsText"} <= detail_names, "机器路径仍在主视图"
    assert names["CopiedCountText"].get("Style") == "{StaticResource TitleLargeTextBlockStyle}", "成功数未采用原生大标题字阶"
    palette = set()
    for dictionary in tree.iter(P + "ResourceDictionary"):
        if dictionary.get(X + "Key") in ("Light", "Default", "HighContrast"):
            palette.add(dictionary.get(X + "Key"))
    assert {"Light", "Default", "HighContrast"} <= palette, "分类带缺少独立主题"
    # 主题资源必须在页根字典而非一个不可达的键控字典中。
    resource = tree.getroot().find(P + "Page.Resources/" + P + "ResourceDictionary")
    assert resource is not None and resource.find(P + "ResourceDictionary.ThemeDictionaries") is not None
    source = page.with_suffix(".xaml.cs").read_text()
    assert "ShowState(hasProgress ? SorterViewState.Running : SorterViewState.Undoing)" in source, "运行入口未使用统一状态函数"
    assert "SorterPageSupport.ResolveResultState(result, cancelled)" in source
    assert "if (openOutput && !cancelled) await OpenDirectoryAsync(root)" in source
    assert "OperationProgress.Value = 100" in source and "_viewState != SorterViewState.Running" in source
    assert "result.Skipped > 0" in source and "result.Review > 0" in source
    assert "SorterPageSupport.DescribeResult(result)" in source
    assert "new SorterFeedback(options.OrientationMode == 1, options.DeleteOriginalsAfterVerify)" in source
    assert "candidate.SorterOpenOutputFolder" in source and "_settings.Save(candidate)" in source
    assert "if (!IsBusy) RefreshOptions();" in source, "返回整理页未从唯一存储刷新"
    return "PASS_FIXBATCH_SOURCE_CONTRACT（仅源码结构，不是界面验收）"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("static", "ui-types"), default="static")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    evidence = WINUI / "evidence" / TASK
    work = evidence / (args.mode + "-work-" + stamp)
    work.mkdir(parents=True)
    report = {"task_id": TASK, "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(),
              "mode": args.mode, "steps": [], "not_run": ["MSBuild/XAML/Windows构建", "WinUI运行、拖动与截图"]}
    try:
        ui = WINUI / "src/MediaTools.WinUI"
        print(static_checks(ui))
        report["static"] = "PASS"
        if args.mode == "ui-types":
            host = WINUI / ".tools/dotnet-10.0.100/dotnet"
            compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
            netrefs = host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0"
            if not compiler.is_file() or not netrefs.is_dir():
                raise RuntimeError("缺少既有 SDK；本脚本不下载、不还原。")
            refs = sorted(netrefs.glob("*.dll"))
            refs.append(WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll")
            refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll")))
            refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll")))
            sources = sorted(ui.rglob("*.cs"))
            for project in ("MediaTools.Shared", "MediaTools.Services", "MediaTools.Windows"):
                project_path = WINUI / "src" / project / (project + ".csproj")
                for node in ET.parse(project_path).findall("./ItemGroup/Compile"):
                    sources.append((project_path.parent / node.attrib["Include"].replace("\\", "/")).resolve())
            generated = work / "XamlGeneratedFields.cs"
            generate_fields(ui, generated)
            sources.append(generated)
            source_hashes = {str(path.relative_to(ROOT)): digest(path) for path in sources}
            report["sources"] = source_hashes
            report["references"] = {str(path.relative_to(ROOT)): digest(path) for path in refs}
            output = work / "FixbatchChecks.dll"
            options = ["-nologo", "-nostdlib+", "-target:library", "-langversion:14", "-warnaserror+",
                       "-nowarn:1701,1702", f'-out:"{output}"']
            options += [f'-reference:"{path}"' for path in refs]
            options += [f'"{path}"' for path in sources]
            response = work / "compile.rsp"
            response.write_text("\n".join(options) + "\n", encoding="utf-8")
            env = dict(os.environ)
            env.update(DOTNET_CLI_HOME=str(WINUI / ".tools/dotnet-cli-home"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
                       DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1", TMPDIR=str(work), TZ="Asia/Shanghai")
            command = [str(host), str(compiler), "-noconfig", "@" + str(response)]
            result = subprocess.run(command, cwd=WINUI, env=env, text=True, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, timeout=120)
            report["steps"].append({"command": command, "returncode": result.returncode, "output": result.stdout})
            print(result.stdout, end="")
            if result.returncode:
                raise RuntimeError("真实SDK局部csc失败；没有构建XAML。")
            if any(digest(ROOT / path) != value for path, value in source_hashes.items()):
                raise RuntimeError("自检期间源码变更，必须重跑。")
        report["result"] = "PASS_NON_WINDOWS_ONLY"
        code = 0
    except (AssertionError, OSError, RuntimeError, ET.ParseError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    target = evidence / (args.mode + "-" + stamp + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(report["result"] + " 证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
