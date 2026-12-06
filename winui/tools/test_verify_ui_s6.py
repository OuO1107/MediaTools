#!/usr/bin/env python3
"""在独立夹具副本验证 UI 不变性门禁能拒绝业务、接线和颜色破坏。"""

import importlib.util
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

WINUI = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("ui_s6", WINUI / "tools/verify_ui_s6.py")
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("无法加载 UI 续修检查")
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)


class UiS6Tests(unittest.TestCase):
    def setUp(self):
        fixtures = WINUI / "artifacts" / "ui-s6-fixtures"
        fixtures.mkdir(exist_ok=True, parents=True)
        temporary = tempfile.TemporaryDirectory(dir=fixtures)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        for name in VERIFY.json.loads((VERIFY.BASE / "before.json").read_text())["winui"]:
            target = self.root / name
            target.parent.mkdir(exist_ok=True, parents=True)
            shutil.copy2(WINUI / name, target)

    def mutate(self, path, old, new):
        target = self.root / path
        text = target.read_text()
        self.assertIn(old, text)
        target.write_text(text.replace(old, new, 1))

    def reject(self, path, old, new, reason):
        self.mutate(path, old, new)
        with self.assertRaisesRegex(AssertionError, reason):
            VERIFY.inspect(self.root)

    def test_current_sources(self):
        results = VERIFY.inspect(self.root)
        self.assertEqual(results[0]["old_tree_unchanged"], 265)
        self.assertEqual(len(results[1]["pages"]), 5)
        # 两条旧文案断言仍失败，不能被新静态检查改写成通过。
        self.assertEqual(sum(row.get("result") == "FAIL" for row in results), 2)

    def test_relative_report_path(self):
        with tempfile.TemporaryDirectory(dir=VERIFY.BASE) as directory:
            report = Path(directory) / "relative-report.json"
            result = subprocess.run([sys.executable, "-I", "-B", str(WINUI / "tools/verify_ui_s6.py"),
                                     "--report", str(report.relative_to(WINUI.parent))],
                                    cwd=WINUI.parent, text=True, capture_output=True, timeout=60)
            self.assertEqual(result.returncode, 0, result.stderr)
            data = VERIFY.json.loads(report.read_text())
            self.assertEqual(data["result"], "PASS_SOURCE_INVARIANTS_ONLY")
            self.assertTrue(data["diff"]["path"].startswith("winui/"))

    def test_service_change_is_rejected(self):
        self.reject("src/MediaTools.WinUI/Ingest/CardIngestService.cs", "FileAccess.Read,", "FileAccess.ReadWrite,", "非视觉文件被改动")

    def test_operation_guard_change_is_rejected(self):
        self.reject("src/MediaTools.WinUI/Pages/SorterPage.xaml.cs", "if (IsLocked ||", "if (false ||", "显示赋值之外")

    def test_event_change_is_rejected(self):
        self.reject("src/MediaTools.WinUI/Pages/IngestPage.xaml", 'Click="OnStart"', 'Click="OnRetry"', "事件接线改变")

    def test_state_carrier_removal_is_rejected(self):
        self.reject("src/MediaTools.WinUI/Pages/TimelinePage.xaml", 'x:Name="StatusText"', 'x:Name="LostStatus"', "控件承载丢失")

    def test_setting_limit_change_is_rejected(self):
        self.reject("src/MediaTools.WinUI/Pages/SettingsPage.xaml", 'Maximum="32"', 'Maximum="64"', "控件选项语义改变")

    def test_black_primary_button_is_rejected(self):
        self.reject("src/MediaTools.WinUI/Pages/IngestPage.xaml", '{ThemeResource AccentFillColorDefaultBrush}', 'Black', "硬编码颜色")

    def test_compact_only_navigation_is_rejected(self):
        self.reject("src/MediaTools.WinUI/MainWindow.xaml", 'PaneDisplayMode="Left"', 'PaneDisplayMode="LeftCompact"', "导航未展开")

    def test_narrow_overlay_navigation_is_required(self):
        self.reject("src/MediaTools.WinUI/MainWindow.xaml", 'Value="LeftMinimal"', 'Value="LeftCompact"', "窄窗没有原生覆盖导航")

    def test_conversion_footer_is_required(self):
        self.reject("src/MediaTools.WinUI/Pages/TimelinePage.xaml", 'Grid.Row="2"', 'Grid.Row="1"', "固定可见操作区")


if __name__ == "__main__":
    unittest.main()
