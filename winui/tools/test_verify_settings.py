#!/usr/bin/env python3
"""设置页静态门禁的正向与破坏性负控，全部只改 winui/artifacts 内副本。"""

import importlib.util
from pathlib import Path
import shutil
import tempfile
import unittest

SOURCE = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("verify_settings", SOURCE / "tools/verify_settings.py")
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("无法加载设置静态门禁")
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)


class VerifySettingsTests(unittest.TestCase):
    def setUp(self):
        (SOURCE / "artifacts").mkdir(exist_ok=True)
        temp = tempfile.TemporaryDirectory(prefix="verify-settings-", dir=SOURCE / "artifacts")
        self.addCleanup(temp.cleanup)
        self.winui = Path(temp.name)
        for folder in ("src", "tools"):
            shutil.copytree(SOURCE / folder, self.winui / folder, ignore=shutil.ignore_patterns("__pycache__"))
        for name in (".gitignore", "Directory.Build.props", "MediaTools.WinUI.sln", "BUILD-ON-WINDOWS.md"):
            shutil.copy2(SOURCE / name, self.winui / name)
        target = self.winui / "evidence" / VERIFY.TASK
        target.mkdir(parents=True)
        shutil.copy2(SOURCE / "evidence" / VERIFY.TASK / "s0-baseline.json", target)
        self.ui = self.winui / "src/MediaTools.WinUI"

    def change(self, relative, old, new):
        path = self.ui / relative
        original = path.read_text()
        self.assertIn(old, original)
        # 破坏性夹具只改目标文本，避免 CRLF 被全文件转成 LF 而命中错误保护项。
        newline = "\r\n" if b"\r\n" in path.read_bytes() else "\n"
        path.write_text(original.replace(old, new, 1), newline=newline)

    def reject(self, pattern):
        with self.assertRaisesRegex(AssertionError, pattern):
            VERIFY.inspect(self.winui)

    def test_valid_settings_contract(self):
        self.assertEqual(len(VERIFY.inspect(self.winui)), 7)

    def test_exact_theme_copy(self):
        self.change("Pages/SettingsPage.xaml", 'Content="系统"', 'Content="跟随系统"')
        self.reject("ThemeSelector 选项顺序/文案错误")

    def test_exact_mode_copy(self):
        self.change("Pages/SettingsPage.xaml", 'Content="准确"', 'Content="精确"')
        self.reject("ModeSelector 选项顺序/文案错误")

    def test_no_fake_control(self):
        self.change("Pages/SettingsPage.xaml", '<ToggleSwitch', '<CheckBox')
        self.change("Pages/SettingsPage.xaml", 'Toggled="OnDeleteOriginalsToggled"', 'Click="OnDeleteOriginalsToggled"')
        self.reject("删除选项必须使用原生 ToggleSwitch")

    def test_event_must_have_handler(self):
        self.change("Pages/SettingsPage.xaml", 'Toggled="OnDeleteOriginalsToggled"', 'Toggled="Missing"')
        self.reject("XAML 事件未接方法")

    def test_accessibility_name(self):
        self.change("Pages/SettingsPage.xaml", 'AutomationProperties.Name="主题"', '')
        self.reject("控件缺少无障碍名称")

    def test_no_horizontal_scroll(self):
        self.change("Pages/SettingsPage.xaml", 'HorizontalScrollMode="Disabled"', 'HorizontalScrollMode="Enabled"')
        self.reject("禁止水平滚动")

    def test_no_fixed_height(self):
        self.change("Pages/SettingsPage.xaml", 'MinHeight="40"', 'Height="40"')
        self.reject("禁止固定行高")

    def test_old_store_forbidden(self):
        self.change("App.xaml.cs", 'ApplyTheme();', 'ApplyTheme(); AppPaths.SettingsPath.ToString();')
        self.reject("禁止旧目录/注册表/业务副作用")

    def test_registry_forbidden(self):
        self.change("App.xaml.cs", 'data.LocalPath', 'data.LocalSettings.ToString()')
        self.reject("必须使用隔离的未打包本地目录")

    def test_wrong_product_identity(self):
        self.change("App.xaml.cs", '"MediaTools.WinUI"', '"MediaTools"')
        self.reject("必须使用隔离的未打包本地目录")

    def test_root_theme_wiring_required(self):
        self.change("App.xaml.cs", 'root.RequestedTheme =', 'var ignoredTheme =')
        self.reject("根主题三态接线不完整")

    def test_mode_mapping_required(self):
        self.change("Pages/SettingsPage.xaml.cs", 'candidate.Sorter.OrientationMode =', 'candidate.Sorter.GroupMode =')
        self.reject("页面没有保存字段：OrientationMode")

    def test_initialization_guard_required(self):
        self.change("Pages/SettingsPage.xaml.cs", 'if (_updating || !_settings.CanSave)', 'if (false)')
        # 一个处理函数仍有守卫时，必须同时破坏真正的保存入口才能作为负控。
        self.change("Pages/SettingsPage.xaml.cs", 'if (_updating || !_settings.CanSave)', 'if (false)')
        self.reject("初始化事件缺少防回写守卫")

    def test_atomic_replacement_required(self):
        self.change("Settings/JsonSettingsStore.cs", 'File.Move(temporary, FilePath, overwrite: true)', 'File.Copy(temporary, FilePath, overwrite: true)')
        self.reject("保存必须先写临时文件再同目录替换")

    def test_memory_must_follow_disk(self):
        self.change("Settings/SettingsService.cs", '_store!.Save(candidate);\n            _current = candidate;', '_current = candidate;\n            _store!.Save(candidate);')
        self.reject("不得先改内存再尝试落盘")

    def test_readonly_ui_required(self):
        self.change("Pages/SettingsPage.xaml.cs", 'SettingsEditor.IsEnabled = _settings.CanSave', 'SettingsEditor.IsEnabled = true')
        self.reject("加载错误必须转只读")

    def test_readonly_editor_rejects_original_stackpanel(self):
        self.change("Pages/SettingsPage.xaml", '<ContentControl x:Name="SettingsEditor" HorizontalContentAlignment="Stretch">',
                    '<StackPanel x:Name="SettingsEditor">')
        self.change("Pages/SettingsPage.xaml", '</ContentControl>', '</StackPanel>')
        self.reject("SettingsEditor 必须是支持 IsEnabled 的原生 ContentControl")

    def test_readonly_editor_preserves_content_stretch(self):
        self.change("Pages/SettingsPage.xaml", 'HorizontalContentAlignment="Stretch"', 'HorizontalContentAlignment="Left"')
        self.reject("只读编辑容器必须保留原堆叠布局与内容拉伸")

    def test_no_isenabled_on_other_layout_elements(self):
        self.change("Pages/SettingsPage.xaml", '<StackPanel Spacing="8">', '<StackPanel x:Name="AnotherPanel" Spacing="8">')
        self.change("Pages/SettingsPage.xaml.cs", 'InitializeComponent();', 'InitializeComponent(); AnotherPanel.IsEnabled = true;')
        self.reject("布局元素不支持 IsEnabled：AnotherPanel")

    def test_shell_requires_opaque_theme_background(self):
        self.change("MainWindow.xaml", '    Background="{ThemeResource SolidBackgroundFillColorBaseBrush}"\n', '')
        self.reject("窗口根必须铺随主题切换的不透明原生底色")

    def test_shell_rejects_fixed_or_transparent_background(self):
        for background in ("White", "Black", "Transparent", "{StaticResource SolidBackgroundFillColorBaseBrush}"):
            with self.subTest(background=background):
                path = self.ui / "MainWindow.xaml"
                original = path.read_bytes()
                try:
                    self.change("MainWindow.xaml", '{ThemeResource SolidBackgroundFillColorBaseBrush}', background)
                    self.reject("窗口根必须铺随主题切换的不透明原生底色")
                finally:
                    path.write_bytes(original)

    def test_shell_only_allows_the_background_line(self):
        self.change("MainWindow.xaml", 'PaneDisplayMode="Auto"', 'PaneDisplayMode="Left"')
        self.reject("段零保护文件被改动：src/MediaTools.WinUI/MainWindow.xaml")

    def test_ingest_navigation_is_not_a_whole_file_exemption(self):
        self.change("MainWindow.xaml", 'Symbol="Download"', 'Symbol="Delete"')
        self.reject("段零保护文件被改动：src/MediaTools.WinUI/MainWindow.xaml")

    def test_ingest_handoff_sync_is_protected(self):
        self.change("MainWindow.xaml.cs", '_syncingNavigation = true;', '_syncingNavigation = false;')
        self.reject("段零保护文件被改动：src/MediaTools.WinUI/MainWindow.xaml.cs")

    def test_mainwindow_is_byte_protected(self):
        self.change("MainWindow.xaml.cs", 'ContentFrame.BackStack.Clear();', '// 负控：移除了导航历史保护')
        self.reject("段零保护文件被改动：src/MediaTools.WinUI/MainWindow.xaml.cs")

    def test_other_pages_are_byte_protected(self):
        self.change("Pages/TimelinePage.xaml", '时间线转换', '时间线转换（不该改）')
        self.reject("段零保护文件被改动")

    def test_sdk_is_byte_protected(self):
        self.change("MediaTools.WinUI.csproj", '[2.7.0]', '[2.7.1]')
        self.reject("段零保护文件被改动")


if __name__ == "__main__":
    unittest.main()
