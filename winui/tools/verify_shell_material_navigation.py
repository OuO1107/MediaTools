#!/usr/bin/env python3
"""外壳材料与原生自适应导航的静态合同；不构建、不运行 Windows 或业务。"""

import argparse
import copy
from datetime import datetime
import hashlib
import json
from pathlib import Path
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

ROOT = Path(__file__).resolve().parents[2]
TASK = "tid-xc-winui-shellfix1-1128"
EVIDENCE = ROOT / "winui/evidence" / TASK
BACKUP = ROOT / "winui/backups" / TASK
UI = "winui/src/MediaTools.WinUI/"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
CONTENT_KEYS = {"NavigationViewContentBackground", "NavigationViewContentGridBorderBrush"}
CHANGED = {UI + "MainWindow.xaml", UI + "Pages/SettingsPage.xaml", UI + "Pages/SorterPage.xaml"}


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def child(node: ET.Element, path: str, message: str) -> ET.Element:
    result = node.find(path)
    if result is None:
        raise AssertionError(message)
    return result


def signature(node):
    """忽略排版空白，不忽略属性、文本、子元素及其顺序。"""
    return (node.tag, sorted(node.attrib.items()), (node.text or "").strip(),
            (node.tail or "").strip(), [signature(child) for child in node])


def shell_without_delta(shell):
    """仅剥离本单明确允许改变的外壳层，保留顶栏、图标、接线与拖放。"""
    shell = copy.deepcopy(shell)
    root = child(shell, P + "Grid", "外壳根 Grid 丢失")
    for group in root.findall(P + "VisualStateManager.VisualStateGroups"):
        root.remove(group)
    nav = child(root, P + "NavigationView", "原生 NavigationView 丢失")
    for key in ("Background", "PaneDisplayMode", "IsPaneOpen"):
        nav.attrib.pop(key, None)
    for resources in nav.findall(P + "NavigationView.Resources"):
        nav.remove(resources)
    return signature(shell)


def inspect_shell(shell):
    require(len(list(shell.iter(P + "MicaBackdrop"))) == 1, "必须保留唯一原生 Mica")
    root = child(shell, P + "Grid", "外壳根 Grid 丢失")
    require(root.attrib.get("Background", "Transparent") == "Transparent", "外壳根不得覆盖 Mica")
    nav = child(root, P + "NavigationView", "原生 NavigationView 丢失")
    require(nav.attrib.get("Background") == "Transparent", "整导航必须透底")
    require(nav.attrib.get("PaneDisplayMode") == "Auto", "导航必须交回官方 Auto 三档自适应")
    require("IsPaneOpen" not in nav.attrib, "开合初态交给原生控件默认")
    require(not any(n.attrib.get("Target", "").startswith(("Navigation.PaneDisplayMode", "Navigation.IsPaneOpen"))
                    for n in shell.iter(P + "Setter")), "不得用状态 Setter 锁住导航模式或开合")
    require(not {"CompactPaneLength", "CompactModeThresholdWidth", "ExpandedModeThresholdWidth"}.intersection(nav.attrib),
            "图标条宽度及三档阈值应使用原生默认")
    require(nav.attrib.get("IsPaneToggleButtonVisible") == "True"
            and nav.attrib.get("OpenPaneLength") == "240", "必须保留原生开关及既有展开宽度")
    footer = child(nav, P + "NavigationView.FooterMenuItems", "设置必须保留在原生页脚底部")
    require(len(footer) == 1 and footer[0].attrib.get("Tag") == "settings"
            and footer[0].attrib.get("Icon") == "Setting", "设置必须保留在原生页脚底部")
    themes = child(nav, P + "NavigationView.Resources/" + P + "ResourceDictionary/"
                   + P + "ResourceDictionary.ThemeDictionaries", "内容层覆盖必须局限于 NavigationView.Resources")
    dictionaries = {n.attrib.get(X + "Key"): n for n in themes}
    require(set(dictionaries) == {"Default", "Light", "HighContrast"} and len(themes) == 3,
            "必须分别覆盖 Default、Light、HighContrast")
    for theme, dictionary in dictionaries.items():
        brushes = {n.attrib.get(X + "Key"): n for n in dictionary}
        require(set(brushes) == CONTENT_KEYS and len(dictionary) == 2, "只准覆盖内容背景与边线")
        if theme == "HighContrast":
            background = brushes["NavigationViewContentBackground"]
            border = brushes["NavigationViewContentGridBorderBrush"]
            require(background.tag == P + "SolidColorBrush"
                    and background.attrib.get("Color") == "{ThemeResource SystemColorWindowColor}",
                    "高对比必须保留系统窗口色")
            require(border.tag == P + "StaticResource"
                    and border.attrib.get("ResourceKey") == "SystemControlTransparentBrush",
                    "高对比边线必须沿用固定 SDK 的系统透明资源")
        else:
            require(all(n.tag == P + "SolidColorBrush" and n.attrib.get("Color") == "Transparent"
                        for n in brushes.values()), "普通主题内容背景与边线必须透明")
    require(not list(shell.iter(P + "ControlTemplate")), "不得重写原生导航模板")
    return ["唯一 Mica 与透明导航基底", "官方 Auto 与默认开合／阈值／图标条",
            "原生页脚设置项", "局部 Default／Light 卡片模式与系统高对比回退"]


def inspect(root=ROOT):
    before = json.loads((EVIDENCE / "before.json").read_text())
    changed = []
    for name, record in before["files"].items():
        path = root / name
        require(path.is_file(), "既有文件丢失：" + name)
        if sha(path) != record["sha256"]:
            changed.append(name)
            require(name in CHANGED, "越出三处 XAML 的修改：" + name)
    require(set(changed) == CHANGED, "本单三处材料／导航修改不完整")
    for name, digest in before["backups"].items():
        require(sha(ROOT / name) == digest, "改前备份损坏：" + name)
    shell_path = UI + "MainWindow.xaml"
    shell = ET.parse(root / shell_path).getroot()
    checks = inspect_shell(shell)
    old_shell = ET.parse(BACKUP / "src/MediaTools.WinUI/MainWindow.xaml").getroot()
    require(shell_without_delta(shell) == shell_without_delta(old_shell),
            "外壳顶栏、图标、接线或非授权布局改变")
    for page in ("SettingsPage", "SorterPage"):
        name = "src/MediaTools.WinUI/Pages/" + page + ".xaml"
        old = (BACKUP / name).read_bytes()
        overlay = b'Background="{ThemeResource LayerFillColorDefaultBrush}"'
        require(old.count(overlay) == 1, "改前页根覆层不唯一：" + page)
        require((root / "winui" / name).read_bytes() == old.replace(overlay, b'Background="Transparent"', 1),
                "页根背景之外有改动：" + page)
    xaml = sorted((root / UI).rglob("*.xaml"))
    for path in xaml:
        ET.parse(path)
    checks.append("顶栏／r4 主题链／页面内容／服务／定版图标改前哈希或结构不变")
    checks.append("两页仅替换一处根背景；应用 XAML 全部可解析")
    return {"checks": checks, "baseline_files": len(before["files"]),
            "changed": sorted(changed), "unchanged": len(before["files"]) - len(changed),
            "xaml_parsed": len(xaml), "after_sha256": {name: sha(root / name) for name in sorted(CHANGED)}}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    target = args.report.resolve()
    require(target.is_relative_to(EVIDENCE) and not target.exists(), "报告必须写入本单新的证据文件")
    report = {"task_id": TASK, "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(timespec="seconds"),
              "not_run": ["MSBuild／还原／WinUI XAML 编译", "Windows 启动、像素及交互验收", "业务服务"]}
    try:
        report.update(result="PASS_STATIC_ONLY", **inspect())
        code = 0
    except (AssertionError, OSError, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        code = 1
    text = json.dumps(report, ensure_ascii=False, indent=2) + "\n"
    target.write_text(text)
    print(text, end="")
    return code


if __name__ == "__main__":
    sys.exit(main())
