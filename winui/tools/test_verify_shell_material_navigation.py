#!/usr/bin/env python3
"""用内存中的 XAML 负控验证外壳合同；不启动 WinUI、不改生产文件。"""

import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

TOOL = Path(__file__).with_name("verify_shell_material_navigation.py")
SPEC = importlib.util.spec_from_file_location("shell_contract", TOOL)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("无法加载外壳检查器")
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)


class ShellContractTests(unittest.TestCase):
    nav: ET.Element

    def setUp(self):
        self.shell = ET.parse(VERIFY.ROOT / (VERIFY.UI + "MainWindow.xaml")).getroot()
        self.nav = VERIFY.child(self.shell, ".//" + VERIFY.P + "NavigationView", "缺少导航")

    def reject(self, message):
        with self.assertRaisesRegex(AssertionError, message):
            VERIFY.inspect_shell(self.shell)

    def brush(self, theme, key):
        dictionaries = self.nav.find(VERIFY.P + "NavigationView.Resources/" + VERIFY.P
                                     + "ResourceDictionary/" + VERIFY.P + "ResourceDictionary.ThemeDictionaries")
        if dictionaries is not None:
            for dictionary in dictionaries:
                if dictionary.attrib.get(VERIFY.X + "Key") == theme:
                    for brush in dictionary:
                        if brush.attrib.get(VERIFY.X + "Key") == key:
                            return brush
        raise AssertionError("缺少主题资源：" + theme + "/" + key)

    def test_current_source_contract_and_preservation(self):
        result = VERIFY.inspect()
        self.assertEqual(len(result["changed"]), 3)
        self.assertEqual(result["baseline_files"], result["unchanged"] + 3)

    def test_navigation_overlay_is_rejected(self):
        self.nav.set("Background", "{ThemeResource LayerFillColorDefaultBrush}")
        self.reject("整导航必须透底")

    def test_forced_left_is_rejected(self):
        self.nav.set("PaneDisplayMode", "Left")
        self.reject("官方 Auto")

    def test_compact_only_is_rejected(self):
        self.nav.set("PaneDisplayMode", "LeftCompact")
        self.reject("官方 Auto")

    def test_forced_open_state_is_rejected(self):
        self.nav.set("IsPaneOpen", "True")
        self.reject("开合初态")

    def test_mode_state_setter_is_rejected(self):
        ET.SubElement(self.nav, VERIFY.P + "Setter", Target="Navigation.PaneDisplayMode", Value="LeftMinimal")
        self.reject("状态 Setter")

    def test_custom_breakpoint_is_rejected(self):
        self.nav.set("CompactModeThresholdWidth", "0")
        self.reject("原生默认")

    def test_missing_footer_is_rejected(self):
        self.nav.remove(VERIFY.child(self.nav, VERIFY.P + "NavigationView.FooterMenuItems", "缺少页脚"))
        self.reject("页脚底部")

    def test_content_layer_is_rejected_in_both_themes(self):
        for theme in ("Default", "Light"):
            with self.subTest(theme=theme), patch.dict(
                self.brush(theme, "NavigationViewContentBackground").attrib, Color="White"
            ):
                self.reject("普通主题")

    def test_high_contrast_transparency_is_rejected(self):
        self.brush("HighContrast", "NavigationViewContentBackground").set("Color", "Transparent")
        self.reject("系统窗口色")

    def test_high_contrast_border_override_is_rejected(self):
        self.brush("HighContrast", "NavigationViewContentGridBorderBrush").set("ResourceKey", "CardStrokeColorDefaultBrush")
        self.reject("固定 SDK")

    def test_titlebar_change_is_not_removed_by_normalization(self):
        old = VERIFY.shell_without_delta(self.shell)
        titlebar = self.shell.find(".//" + VERIFY.P + "TitleBar")
        if titlebar is None:
            raise AssertionError("缺少定版顶栏")
        titlebar.set("Background", "White")
        self.assertNotEqual(VERIFY.shell_without_delta(self.shell), old)

    def test_icon_change_is_not_removed_by_normalization(self):
        old = VERIFY.shell_without_delta(self.shell)
        icon = self.shell.find(".//" + VERIFY.P + "FontIcon")
        if icon is None:
            raise AssertionError("缺少定版老板键图标")
        icon.set("Glyph", "X")
        self.assertNotEqual(VERIFY.shell_without_delta(self.shell), old)


if __name__ == "__main__":
    unittest.main()
