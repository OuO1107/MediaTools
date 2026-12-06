#!/usr/bin/env python3
"""老板键精修源码不变量；不是 WinUI 渲染、症状复现或 Windows 验收。"""

import argparse
import copy
from datetime import datetime
import hashlib
import json
from pathlib import Path
import runpy
import subprocess
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-bosskey-1128"
BACKUP = WINUI / "backups" / TASK
EVIDENCE = WINUI / "evidence" / TASK
PAGE = "src/MediaTools.WinUI/Pages/BossKeyPage.xaml"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
STYLE_LINES = (
    '            StartButton.Style = (Style)Resources[state.Connected ? "BossKeySecondaryButtonStyle" : "BossKeyPrimaryButtonStyle"];\n'
    '            StopButton.Style = (Style)Resources[state.Connected ? "BossKeyPrimaryButtonStyle" : "BossKeySecondaryButtonStyle"];\n'
)
EVENTS = {"Click", "PreviewKeyDown", "Loaded", "Unloaded", "SizeChanged"}


def named(tree):
    return {node.attrib[X + "Name"]: node for node in tree.iter() if X + "Name" in node.attrib}


def events(tree):
    return sorted((node.tag, key, value) for node in tree.iter()
                  for key, value in node.attrib.items() if key in EVENTS)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def inspect(tree, code, old_tree, old_code):
    nodes, old_nodes = named(tree), named(old_tree)
    assert len(nodes) == sum(X + "Name" in n.attrib for n in tree.iter()), "控件重名"
    assert old_nodes.keys() <= nodes.keys(), "状态承载丢失"
    assert events(tree) == events(old_tree), "事件接线变化"
    for name, old in old_nodes.items():
        node = nodes[name]
        assert node.tag == old.tag, "原控件类型变化：" + name
        for key in ("Visibility", "IsOpen", "IsClosable", "Severity", "IsActive",
                    "IsTextSelectionEnabled", "AutomationProperties.LiveSetting"):
            assert node.attrib.get(key) == old.attrib.get(key), "状态语义变化：" + name + "/" + key
        if old.tag == P + "Button":
            assert node.attrib.get("Content") == old.attrib.get("Content"), "按钮文案变化：" + name
            assert node.attrib.get("MinHeight") == "32", "按钮未恢复原生密度"
            assert node.attrib.get("AutomationProperties.Name"), "按钮缺少辅助名称"
            assert not any(k in node.attrib for k in ("Background", "Foreground", "Template")), "按钮绕过原生状态模板"
    assert code.count(STYLE_LINES) == 1 and code.replace(STYLE_LINES, "") == old_code, "不止两条 Style 呈现赋值"
    body = [n for n in tree if n.tag != P + "Page.Resources"]
    assert len(body) == 1 and body[0].tag == P + "Grid", "缺少外层公共 Grid"
    outer = body[0]
    columns = outer.find(P + "Grid.ColumnDefinitions")
    assert columns is not None and len(columns) == 1, "限宽列不唯一"
    assert columns[0].attrib == {"Width": "*", "MaxWidth": "880"}, "880 上限未迁到公共列"
    scrolls = list(outer.iter(P + "ScrollViewer"))
    assert len(scrolls) == 1, "新增嵌套滚动器"
    scroll = scrolls[0]
    assert scroll in list(outer), "滚动器没有共用外层列"
    assert scroll.attrib.get("HorizontalScrollMode") == "Disabled"
    assert scroll.attrib.get("HorizontalScrollBarVisibility") == "Disabled"
    assert scroll.attrib.get("HorizontalContentAlignment") == "Stretch"
    assert len(scroll) == 1 and scroll[0].tag == P + "Grid", "滚动直接内容不是 Grid"
    assert not any(k in scroll[0].attrib for k in ("Width", "MinWidth", "MaxWidth")), "滚动直接内容仍限宽"
    assert sum("MaxWidth" in n.attrib for n in tree.iter()) == 1, "重复限宽"
    headings = [n for n in outer if n.tag == P + "TextBlock"]
    assert len(headings) == 1 and headings[0].attrib.get("FontSize") == "28", "标题不在公共列或字阶错误"
    resources = nodes["ConnectionInfo"].find(P + "InfoBar.Resources")
    assert resources is not None, "未修正成功态背景"
    themes = resources.find(P + "ResourceDictionary/" + P + "ResourceDictionary.ThemeDictionaries")
    assert themes is not None, "缺少按主题的局部资源"
    mappings = {}
    for theme in themes:
        assert len(theme) == 1 and theme[0].tag == P + "StaticResource", "局部资源超出成功背景"
        assert theme[0].attrib.get(X + "Key") == "InfoBarSuccessSeverityBackgroundBrush"
        mappings[theme.attrib[X + "Key"]] = theme[0].attrib.get("ResourceKey")
    assert mappings == {"Default": "SystemFillColorNeutralBackgroundBrush", "Light": "SystemFillColorNeutralBackgroundBrush", "HighContrast": "SystemColorWindowColorBrush"}, "成功背景未跟随主题"
    styles = {n.attrib[X + "Key"]: n for n in tree.iter(P + "Style") if X + "Key" in n.attrib}
    assert styles["BossKeyPrimaryButtonStyle"].attrib.get("BasedOn") == "{StaticResource AccentButtonStyle}"
    assert styles["BossKeySecondaryButtonStyle"].attrib.get("BasedOn") == "{StaticResource DefaultButtonStyle}"
    assert not list(tree.iter(P + "ControlTemplate")), "复制了控件模板"
    for n in tree.iter():
        for key in ("Background", "Foreground", "BorderBrush"):
            if key in n.attrib:
                assert n.attrib[key].startswith("{ThemeResource "), "硬编码颜色"
        if n.tag == P + "FontIcon":
            assert n.attrib.get("AutomationProperties.AccessibilityView") == "Raw", "装饰图标重复播报"
        assert not any(k in n.attrib for k in ("RenderTransform", "Translation")), "位移掩盖宽窗问题"
    return {"named_controls": len(old_nodes), "events": len(events(tree)), "buttons": sum(n.tag == P + "Button" for n in old_nodes.values()), "code_delta": "仅两条 Style 呈现赋值；全部 IsEnabled 与业务代码不变", "success_background": mappings}


def negative_controls(tree, code, old_tree, old_code):
    outcomes = []
    for case in ("直接内容限宽", "删除限宽", "事件断线", "修改可用态", "修改状态语义", "硬编码按钮色", "缺失主题", "复制控件模板"):
        t, c = copy.deepcopy(tree), code
        n = named(t)
        if case == "直接内容限宽":
            next(t.iter(P + "ScrollViewer"))[0].set("MaxWidth", "880")
        elif case == "删除限宽":
            next(t.iter(P + "ColumnDefinition")).attrib.pop("MaxWidth")
        elif case == "事件断线":
            n["StopButton"].set("Click", "OnStart")
        elif case == "修改可用态":
            c = c.replace("StopButton.IsEnabled = !_busy && !_recording && state.Connected;", "StopButton.IsEnabled = false;")
        elif case == "修改状态语义":
            n["ConnectionInfo"].set("Severity", "Warning")
        elif case == "硬编码按钮色":
            n["StopButton"].set("Background", "#123456")
        elif case == "缺失主题":
            themes = n["ConnectionInfo"].find(P + "InfoBar.Resources/" + P + "ResourceDictionary/" + P + "ResourceDictionary.ThemeDictionaries")
            themes.remove(themes[-1])
        else:
            ET.SubElement(t, P + "ControlTemplate")
        try:
            inspect(t, c, old_tree, old_code)
        except AssertionError as error:
            outcomes.append({"case": case, "result": "REJECTED", "reason": str(error)})
        else:
            raise AssertionError("负控未被拒绝：" + case)
    return outcomes


def scope_check():
    baseline = json.loads((BACKUP / "before.json").read_text())
    changed = {name: {"before": digest, "after": sha(ROOT / name)}
               for name, digest in baseline["files"].items() if sha(ROOT / name) != digest}
    assert set(changed) == {"winui/" + PAGE, "winui/" + PAGE + ".cs"}, "授权范围外已有文件发生改动"
    for name, digest in baseline["backed_up"].items():
        assert sha(BACKUP / name) == digest, "备份损坏"
    assert subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip() == baseline["head"], "HEAD 变化"
    return {"baseline_files": len(baseline["files"]), "unchanged": len(baseline["files"]) - len(changed), "changed": changed}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--before", action="store_true", help="检查改前备份，预期结构红灯")
    parser.add_argument("--legacy", action="store_true", help="原样只读调用既有静态合同，不改其判据")
    args = parser.parse_args()
    if args.legacy:
        report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(timespec="seconds"), "phase": "after", "command": "verify_bosskey.inspect() 原样只读调用"}
        try:
            report["checks"] = runpy.run_path(str(WINUI / "tools/verify_bosskey.py"))["inspect"]()
            report["result"] = "PASS"
        except Exception as error:
            report.update(result="FAIL", error=type(error).__name__, reason=str(error))
        (EVIDENCE / "existing-static-after.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
        print(json.dumps(report, ensure_ascii=False, indent=2))
        return 0 if report["result"] == "PASS" else 1
    old_tree = ET.parse(BACKUP / PAGE).getroot()
    old_code = (BACKUP / (PAGE + ".cs")).read_text()
    tree = old_tree if args.before else ET.parse(WINUI / PAGE).getroot()
    code = old_code if args.before else (WINUI / (PAGE + ".cs")).read_text()
    report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(timespec="seconds"), "kind": "SOURCE_INVARIANTS_ONLY", "source": "before" if args.before else "after", "not_run": ["MSBuild/还原/完整构建", "WinUI/XAML 编译或加载", "Windows 运行/截图/DPI"]}
    try:
        report["checks"] = inspect(tree, code, old_tree, old_code)
        report["negative_controls"] = negative_controls(tree, code, old_tree, old_code)
        report["scope"] = scope_check()
        report["result"] = "PASS_SOURCE_INVARIANTS_ONLY"
    except AssertionError as error:
        report.update(result="FAIL_SOURCE_INVARIANTS_ONLY", reason=str(error))
    target = EVIDENCE / ("source-before.json" if args.before else "source-after.json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    return 0 if report["result"].startswith("PASS") else 1


if __name__ == "__main__":
    raise SystemExit(main())
