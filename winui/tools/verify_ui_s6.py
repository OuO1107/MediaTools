#!/usr/bin/env python3
"""UI 续修的静态与不变性检查；不运行 MSBuild、XAML 或 Windows。"""

import argparse
from datetime import datetime
import difflib
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-s6r3-1127"
BASE = WINUI / "evidence" / TASK
BACKUP = WINUI / "backups" / TASK
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
UI = "src/MediaTools.WinUI/"
PAGES = ("IngestPage", "SorterPage", "TimelinePage", "BossKeyPage", "SettingsPage")
CHANGED = {UI + "MainWindow.xaml"}
CHANGED.update(UI + "Pages/" + page + ".xaml" for page in PAGES)
CHANGED.update(UI + "Pages/" + page + ".xaml.cs" for page in PAGES if page != "SettingsPage")
EVENTS = {"Click", "SelectionChanged", "TextChanged", "ValueChanged", "Toggled", "DragOver", "Drop", "Navigated", "PreviewKeyDown"}
# 本单允许的代码差异只能是显示赋值；守卫、服务调用、配置映射不在白名单。
DISPLAY_ASSIGNMENT = re.compile(
    r"\b(?:DrivesText|ResultsPanel|ResultsList|StatusText|SelectedDraftText|OutputPreviewText|"
    r"ConnectionInfo|StateDetailText|CandidateKeyText|EmptyResultsText)\.(?:Text|Message|Visibility)\s*=.*?;",
    re.S,
)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def load_tool(name):
    spec = importlib.util.spec_from_file_location("s6_" + name, WINUI / "tools" / (name + ".py"))
    if spec is None or spec.loader is None:
        raise RuntimeError("无法读取既有工具：" + name)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def normalized_code(text):
    return re.sub(r"\s+", "", DISPLAY_ASSIGNMENT.sub("", text))


def event_map(tree):
    return sorted((node.tag, key, value) for node in tree.iter()
                  for key, value in node.attrib.items() if key in EVENTS)


def inspect(winui=WINUI):
    checks = []
    before = json.loads((BASE / "before.json").read_text())
    changed = []
    for name, digest in before["winui"].items():
        current = winui / name
        require(current.is_file(), "既有文件丢失：" + name)
        require(sha(BACKUP / name) == digest, "改前备份损坏：" + name)
        if sha(current) != digest:
            changed.append(name)
            require(name in CHANGED, "非视觉文件被改动：" + name)
    for name, digest in before["old_tree_hashes"].items():
        if name == ".gitignore":
            original = BACKUP / "root/.gitignore"
            require(sha(original) == digest and (ROOT / name).read_bytes()
                    == original.read_bytes() + "\n# 本地辅助规则不是源码或验证门禁。\n.deja/\n".encode(),
                    "根忽略规则超出已授权的 .deja/ 增补")
        else:
            require(sha(ROOT / name) == digest, "旧 WPF/链接源码被改动：" + name)
    checks.append({"name": "原件备份与业务边界", "old_tree_unchanged": len(before["old_tree_hashes"]) - 1,
                   "root_ignore": "仅追加已授权的 .deja/，未读取该目录内容或作为门禁",

                   "existing_unchanged": len(before["winui"]) - len(changed), "changed": changed})
    source_records = []
    for page in PAGES:
        path = UI + "Pages/" + page + ".xaml"
        tree = ET.parse(winui / path)
        old_tree = ET.parse(BACKUP / path)
        code_path = path + ".cs"
        code = (winui / code_path).read_text()
        old_code = (BACKUP / code_path).read_text()
        require(event_map(tree) == event_map(old_tree), "页面事件接线改变：" + page)
        require(normalized_code(code) == normalized_code(old_code), "显示赋值之外的代码差异：" + page)
        nodes = {n.attrib[X + "Name"]: n for n in tree.iter() if X + "Name" in n.attrib}
        old_nodes = {n.attrib[X + "Name"]: n for n in old_tree.iter() if X + "Name" in n.attrib}
        require(old_nodes.keys() <= nodes.keys(), "状态或控件承载丢失：" + page)
        for name, old_node in old_nodes.items():
            intentional_border = page == "IngestPage" and name == "CompletionPanel" and nodes[name].tag == P + "Border"
            require(nodes[name].tag == old_node.tag or intentional_border, "控件类型异常改变：" + page + "/" + name)
            for key in ("Minimum", "Maximum", "SmallChange", "LargeChange", "IsChecked", "OffContent", "OnContent",
                        "SelectedIndex", "SelectionMode", "DisplayMemberPath", "SpinButtonPlacementMode", "ValidationMode"):
                require(nodes[name].attrib.get(key) == old_node.attrib.get(key), "控件选项语义改变：" + page + "/" + name + "/" + key)
            if old_node.tag in {P + "RadioButtons", P + "ComboBox"}:
                require([n.attrib.get("Content") for n in nodes[name]] == [n.attrib.get("Content") for n in old_node],
                        "控件选项内容改变：" + page + "/" + name)
        require(len(nodes) == sum(X + "Name" in n.attrib for n in tree.iter()), "重复命名控件：" + page)
        for node in tree.iter():
            require(node.tag.startswith((P, X)), "引入非原生控件：" + page)
            for key in ("Background", "Foreground", "BorderBrush"):
                value = node.attrib.get(key, "")
                require(not value or value.startswith("{ThemeResource ") or value == "Transparent", "硬编码颜色：" + page)
            if node.tag == P + "Setter" and node.attrib.get("Property") in ("Background", "Foreground", "BorderBrush"):
                require(node.attrib["Value"].startswith("{ThemeResource "), "硬编码样式颜色：" + page)
        old_buttons = sorted((n.attrib.get("Content"), n.attrib.get("Click")) for n in old_tree.iter(P + "Button"))
        buttons = sorted((n.attrib.get("Content"), n.attrib.get("Click")) for n in tree.iter(P + "Button"))
        require(old_buttons == buttons, "按钮语义或功能入口丢失：" + page)
        for name in ("StatusText", "SummaryText", "ResultText", "SettingsLocation", "StateDetailText"):
            if name in nodes:
                require(nodes[name].attrib.get("TextWrapping") == "Wrap", "状态/路径未换行：" + page + "/" + name)
        if page in ("IngestPage", "SorterPage", "TimelinePage", "BossKeyPage"):
            primary = nodes["ConvertButton" if page == "TimelinePage" else "StartButton"]
            require(primary.attrib.get("Style") == "{StaticResource AccentButtonStyle}", "主按钮偏离官方 Accent 样式：" + page)
            require(primary.attrib.get("Background") == "{ThemeResource AccentFillColorDefaultBrush}"
                    and primary.attrib.get("Foreground") == "{ThemeResource TextOnAccentFillColorPrimaryBrush}",
                    "主按钮未用系统强调色：" + page)
        source_records.append({"page": page, "xaml_sha256": sha(winui / path), "code_sha256": sha(winui / code_path),
                               "events": len(event_map(tree)), "buttons": len(buttons), "named_controls": len(nodes)})
    shell = ET.parse(winui / (UI + "MainWindow.xaml"))
    old_shell = ET.parse(BACKUP / (UI + "MainWindow.xaml"))
    require(event_map(shell) == event_map(old_shell), "外壳事件接线改变")
    nav = shell.find(".//" + P + "NavigationView")
    require(nav is not None and nav.attrib.get("PaneDisplayMode") == "Left"
            and float(nav.attrib.get("OpenPaneLength", "0")) >= 220, "导航未展开或文字空间不足")
    states = list(shell.iter(P + "VisualState"))
    require(any(any(n.attrib.get("MinWindowWidth") == "0" for n in state.iter(P + "AdaptiveTrigger"))
                and any(n.attrib.get("Target") == "Navigation.PaneDisplayMode" and n.attrib.get("Value") == "LeftMinimal"
                        for n in state.iter(P + "Setter")) for state in states), "窄窗没有原生覆盖导航")
    require(any(any(n.attrib.get("MinWindowWidth") == "720" for n in state.iter(P + "AdaptiveTrigger"))
                and any(n.attrib.get("Target") == "Navigation.PaneDisplayMode" and n.attrib.get("Value") == "Left"
                        for n in state.iter(P + "Setter")) for state in states), "宽窗没有常展开导航")
    timeline = ET.parse(winui / (UI + "Pages/TimelinePage.xaml"))
    footer = next((n for n in timeline.iter(P + "StackPanel") if n.attrib.get("Grid.Row") == "2"), None)
    require(footer is not None and {"ConvertButton", "OutputPreviewText"} <=
            {n.attrib.get(X + "Name") for n in footer.iter()}, "实际输出与转换按钮必须在固定可见操作区")
    require(any(n.tag == P + "MicaBackdrop" for n in shell.iter()), "外壳未使用原生 Mica")
    checks.append({"name": "原生布局、全部按钮事件与页面代码不变性", "pages": source_records})
    for name in ("verify_ingest", "verify_sorter", "verify_timeline", "verify_bosskey"):
        try:
            checks.append({"name": "原样业务合同：" + name, "result": "PASS", "checks": load_tool(name).inspect(winui)})
        except AssertionError as error:
            # 原门禁仍原样返回失败；不补回被主人点名删除的文案来骗过断言。
            checks.append({"name": "原样业务合同：" + name, "result": "FAIL", "error": str(error)})
    return checks


def check_new_native_api(folder):
    """只编译本段新用的原生 API 片段，不执行控件、不编译 XAML。"""
    folder.mkdir()
    source = folder / "NativeUiApi.cs"
    source.write_text("""using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
internal static class NativeUiApi {
  internal static void Check(Window window, NavigationView navigation, InfoBar status, Button primary) {
    window.SystemBackdrop = new MicaBackdrop();
    navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
    navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.LeftMinimal;
    navigation.IsPaneOpen = true;
    navigation.OpenPaneLength = 240;
    navigation.IsPaneToggleButtonVisible = false;
    status.Content = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    primary.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
  }
}
""")
    host = WINUI / ".tools/dotnet-10.0.100/dotnet"
    compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    refs = sorted((host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
    refs.append(WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll")
    refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll")))
    refs.extend(sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll")))
    response = folder / "compile.rsp"
    output = folder / "NativeUiApi.dll"
    options = ["-nologo", "-nostdlib+", "-target:library", "-langversion:14", "-warnaserror+", "-nowarn:1701,1702", f'-out:"{output}"']
    options.extend(f'-reference:"{path}"' for path in refs)
    options.append(f'"{source}"')
    response.write_text("\n".join(options) + "\n")
    command = [str(host), str(compiler), "-noconfig", "@" + str(response)]
    result = subprocess.run(command, cwd=ROOT, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
    return {"command": command, "returncode": result.returncode, "output": result.stdout,
            "source_sha256": sha(source), "references": {str(p.relative_to(ROOT)): sha(p) for p in refs},
            "scope": "只验证 Mica/NavigationView/InfoBar 新 API 真实引用，不是 XAML 加载或资源解析"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--report", type=Path)
    parser.add_argument("--api", action="store_true", help="追加新原生 API 的局部 csc 片段检查，不构建项目")
    parser.add_argument("--legacy", action="store_true", help="同时留档旧门禁结果；不改写旧断言或隐藏失败")
    args = parser.parse_args()
    now = datetime.now(ZoneInfo("Asia/Shanghai"))
    target = (args.report or BASE / ("ui-static-" + now.strftime("%Y%m%d-%H%M%S-%f") + ".json")).resolve()
    require(target.resolve().is_relative_to(BASE.resolve()) and not target.exists(), "报告必须是本单新证据")
    report = {"task_id": TASK, "at": now.isoformat(timespec="seconds"), "not_run": [
        "MSBuild/项目还原/Windows完整构建/XAML编译", "Windows启动/双主题/实际强调色/导航裁切/DPI/截图",
        "真实源卡/转换/全局热键/UAC"]}
    try:
        report["checks"] = inspect()
        report["legacy_contract_failures"] = [item for item in report["checks"] if item.get("result") == "FAIL"]
        report["result"] = "PASS_SOURCE_INVARIANTS_ONLY"
        report["overall_acceptance"] = "BLOCKED_LEGACY_GATES_AND_WINDOWS_NOT_RUN"
        code = 0
    except (AssertionError, OSError, RuntimeError, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        code = 1
    if args.api:
        report["new_native_api"] = check_new_native_api(target.with_suffix(""))
        if report["new_native_api"]["returncode"]:
            report["result"] = "FAIL_NATIVE_API"
            code = 1
    if args.legacy:
        legacy = []
        for tool in ("verify_settings.py", "verify_timeline.py", "verify_bosskey.py"):
            result = subprocess.run([sys.executable, "-I", "-B", str(WINUI / "tools" / tool)],
                                    cwd=ROOT, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            legacy.append({"tool": tool, "returncode": result.returncode, "output": result.stdout})
        report["legacy_unmodified_results"] = legacy
    diff = []
    for name in sorted(CHANGED):
        diff.extend(difflib.unified_diff((BACKUP / name).read_text().splitlines(keepends=True),
                                       (WINUI / name).read_text().splitlines(keepends=True),
                                       fromfile="before/" + name, tofile="after/" + name))
    patch = target.with_suffix(".patch")
    patch.write_text("".join(diff))
    report["diff"] = {"path": str(patch.relative_to(ROOT)), "sha256": sha(patch)}
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
