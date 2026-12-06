#!/usr/bin/env python3
"""回炉静态合同：验证显式 LeftHeader Button；不证明运行时 UIA 或像素。"""

import argparse
from datetime import datetime
import difflib
import hashlib
import json
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

ROOT = Path(__file__).resolve().parents[2]
TASK = "tid-xc-winui-shellfix2r2-1128"
EVIDENCE = ROOT / "winui/evidence" / TASK
BACKUP = ROOT / "winui/backups" / TASK
UI = "winui/src/MediaTools.WinUI/"
TOOL = "winui/tools/verify_titlebar_pane_toggle.py"
CHANGED = {UI + "MainWindow.xaml", UI + "MainWindow.xaml.cs", TOOL}
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
HEADER = '''      <TitleBar.LeftHeader>
        <Button
          x:Name="TitleBarPaneToggleButton"
          Width="44" Height="32" MinWidth="40" MinHeight="32"
          Padding="0" BorderThickness="0" Background="Transparent"
          Foreground="{ThemeResource TextFillColorPrimaryBrush}"
          HorizontalAlignment="Left" VerticalAlignment="Center"
          HorizontalContentAlignment="Center" VerticalContentAlignment="Center"
          AutomationProperties.Name="切换导航"
          AutomationProperties.AutomationId="TitleBarPaneToggleButton"
          ToolTipService.ToolTip="切换导航"
          Click="OnTitleBarPaneToggleClick">
          <SymbolIcon Symbol="GlobalNavigationButton" />
        </Button>
      </TitleBar.LeftHeader>
'''
FALLBACK = '''            else
            {
                // 旧平台没有自定义顶栏，保留原侧栏入口。
                Navigation.IsPaneToggleButtonVisible = true;
            }
'''


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def replace_once(text, old, new):
    require(text.count(old) == 1, "基线锚点不唯一：" + old.strip())
    return text.replace(old, new, 1)


def expected_delta():
    xaml = (BACKUP / "src/MediaTools.WinUI/MainWindow.xaml").read_text()
    code = (BACKUP / "src/MediaTools.WinUI/MainWindow.xaml.cs").read_text()
    xaml = replace_once(xaml, '      IsPaneToggleButtonVisible="True"\n      PaneToggleRequested="OnTitleBarPaneToggleRequested">',
                        '      IsPaneToggleButtonVisible="False">\n' + HEADER.rstrip("\n"))
    xaml = replace_once(xaml, '      IsPaneToggleButtonVisible="True"', '      IsPaneToggleButtonVisible="False"')
    code = replace_once(code, '                // 开关移到原生顶栏；不支持自定义时仍保留侧栏入口。\n                Navigation.IsPaneToggleButtonVisible = false;\n', '')
    code = replace_once(code, '            Activated += OnShellActivated;', FALLBACK + '            Activated += OnShellActivated;')
    code = replace_once(code, 'OnTitleBarPaneToggleRequested(TitleBar sender, object args)',
                        'OnTitleBarPaneToggleClick(object sender, RoutedEventArgs args)')
    return xaml, code


def inspect_target(xaml, code):
    shell = ET.fromstring(xaml)
    title = next(n for n in shell.iter(P + "TitleBar") if n.attrib.get(X + "Name") == "AppTitleBar")
    button = title.find(P + "TitleBar.LeftHeader/" + P + "Button")
    require(button is not None, "TitleBar.LeftHeader 内缺少显式 Button（父单失败形态）")
    assert button is not None
    require(button.attrib.get("Click") == "OnTitleBarPaneToggleClick", "显式按钮 Click 未接线")
    require(float(button.attrib.get("Width", "0")) >= 40 and float(button.attrib.get("Height", "0")) >= 32,
            "命中区小于40×32")
    require(button.attrib.get("VerticalAlignment") == "Center", "按钮未垂直居中")
    icon = button.find(P + "SymbolIcon")
    require(icon is not None and icon.attrib.get("Symbol") == "GlobalNavigationButton", "非官方汉堡图标")
    nav = next(shell.iter(P + "NavigationView"))
    require(title.attrib.get("IsPaneToggleButtonVisible") == nav.attrib.get("IsPaneToggleButtonVisible") == "False",
            "内置汉堡必须在 XAML 隐藏，不能只靠条件赋值")
    require("PaneToggleRequested" not in xaml + code, "父单内建开关接线必须移除")
    expected_xaml, expected_code = expected_delta()
    require(xaml == expected_xaml, "XAML 超出显式标题栏按钮与隐藏侧栏开关的改动")
    require(code == expected_code, "C# 超出 Click 签名与旧平台入口保留的改动")


def inspect_inventory(current, baseline):
    require(current == baseline, "src/tools/tests 新增或缺失文件：" + str(sorted(current ^ baseline)))


def self_test():
    xaml, code = expected_delta()
    inspect_target(xaml, code)
    cases = [(xaml.replace(HEADER, ""), code),
             (xaml.replace("TitleBar.LeftHeader", "NavigationView.PaneHeader"), code),
             (xaml.replace('Height="32"', 'Height="24"', 1), code),
             (xaml.replace('Click="OnTitleBarPaneToggleClick"', ''), code),
             (xaml.replace('IsPaneToggleButtonVisible="False"', 'IsPaneToggleButtonVisible="True"'), code),
             (xaml, code.replace("IsPaneOpen = !Navigation.IsPaneOpen", "IsPaneOpen = Navigation.IsPaneOpen")),
             (xaml, code.replace("SetTitleBar(AppTitleBar);", "")),
             (xaml.replace('PaneDisplayMode="Auto"', 'PaneDisplayMode="Left"'), code),
             (xaml, code.replace("TitleBarTheme.Dark : TitleBarTheme.Light", "TitleBarTheme.Light : TitleBarTheme.Dark")),
             (xaml, code.replace(FALLBACK, ""))]
    for invalid_xaml, invalid_code in cases:
        require((invalid_xaml, invalid_code) != (xaml, code), "负控未发生变化")
        try:
            inspect_target(invalid_xaml, invalid_code)
        except AssertionError:
            continue
        raise AssertionError("源码负控漏检")
    baseline = set(json.loads((EVIDENCE / "before.json").read_text())["files"])
    inspect_inventory(baseline, baseline)
    for invalid in (baseline | {UI + "Unexpected.cs"}, baseline - {UI + "MainWindow.xaml"}):
        try:
            inspect_inventory(invalid, baseline)
        except AssertionError:
            continue
        raise AssertionError("文件清单负控漏检")
    return {"positive": 2, "negative_rejected": len(cases) + 2}


def inspect():
    inspect_target((ROOT / (UI + "MainWindow.xaml")).read_text(), (ROOT / (UI + "MainWindow.xaml.cs")).read_text())
    baseline = json.loads((EVIDENCE / "before.json").read_text())
    current = {str(path.relative_to(ROOT)) for base in ("src", "tools", "tests")
               for path in (ROOT / "winui" / base).rglob("*") if path.is_file() and not any(
                   part in ("bin", "obj", "__pycache__", "backups", ".deja") or part.endswith(".deja")
                   for part in path.relative_to(ROOT / "winui" / base).parts)}
    inspect_inventory(current, set(baseline["files"]))
    changed = {name for name in current if sha(ROOT / name) != baseline["files"][name]["sha256"]}
    require(changed == CHANGED, "只能修改两个外壳文件与既有验证脚本：" + str(sorted(changed)))
    for name, digest in {**baseline["backups"], **baseline["outside_scope"]}.items():
        require(sha(ROOT / name) == digest, "备份或范围外文件变更：" + name)
    xamls = sorted((ROOT / UI).rglob("*.xaml"))
    for path in xamls:
        ET.parse(path)
    patch = "".join("".join(difflib.unified_diff((BACKUP / name.removeprefix("winui/")).read_text().splitlines(True),
                                              (ROOT / name).read_text().splitlines(True),
                                              fromfile="before/" + name, tofile="after/" + name)) for name in sorted(changed))
    return {"baseline_files": len(current), "unchanged": len(current) - len(changed), "changed": sorted(changed),
            "xaml_xml_parsed": len(xamls), "after_sha256": {name: sha(ROOT / name) for name in sorted(changed)}, "patch": patch}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    target = args.report.resolve()
    require(target.is_relative_to(EVIDENCE) and not target.exists(), "报告须用本单新的证据文件名")
    report: dict[str, object] = {"task_id": TASK, "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(timespec="seconds"),
              "not_run": "未真机构建；未跑XAML编译、Windows、UIA、像素及真实点击拖动"}
    try:
        report["self_test"] = self_test()
        report.update(result="PASS_STATIC_ONLY", **inspect())
        exit_code = 0
    except (AssertionError, OSError, ET.ParseError, StopIteration, ValueError) as error:
        report.update(result="FAIL", error=str(error))
        exit_code = 1
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps({k: v for k, v in report.items() if k != "patch"}, ensure_ascii=False, indent=2))
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
