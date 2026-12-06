#!/usr/bin/env python3
"""段 2 正向/破坏性静态负控；仅修改 winui/artifacts 中的隔离副本。"""

import importlib.util
from pathlib import Path
import shutil
import tempfile
import unittest

SOURCE = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("verify_sorter", SOURCE / "tools/verify_sorter.py")
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("无法加载整理页静态合同")
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)


class VerifySorterTests(unittest.TestCase):
    def setUp(self):
        (SOURCE / "artifacts").mkdir(exist_ok=True)
        work = tempfile.TemporaryDirectory(prefix="verify-sorter-", dir=SOURCE / "artifacts")
        self.addCleanup(work.cleanup)
        self.winui = Path(work.name)
        shutil.copytree(SOURCE / "src/MediaTools.WinUI", self.winui / "src/MediaTools.WinUI")
        self.ui = self.winui / "src/MediaTools.WinUI/Pages"

    def change(self, file, old, new):
        path = self.ui / file
        source = path.read_text(encoding="utf-8")
        self.assertIn(old, source)
        path.write_text(source.replace(old, new), encoding="utf-8")

    def reject(self, text):
        with self.assertRaisesRegex(AssertionError, text):
            VERIFY.inspect(self.winui)

    def test_valid_sorter_contract(self):
        self.assertEqual(len(VERIFY.inspect(self.winui)), 6)

    def test_picker_needs_owning_window(self):
        self.change("SorterPage.xaml.cs", "new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)", "new FolderPicker(default)")
        self.reject("FolderPicker 必须绑定")

    def test_drop_requires_exactly_one_folder(self):
        self.change("SorterPage.xaml.cs", "items.Count != 1", "items.Count == 0")
        self.reject("拖放必须接管事件")

    def test_drop_does_not_fall_through_to_shell(self):
        self.change("SorterPage.xaml.cs", "args.Handled = true;", "args.Handled = false;")
        self.reject("拖放必须接管事件")

    def test_drop_must_complete_deferral(self):
        self.change("SorterPage.xaml.cs", "deferral.Complete();", "")
        self.reject("拖放必须接管事件")

    def test_navigation_requires_single_cached_page(self):
        self.change("SorterPage.xaml.cs", "NavigationCacheMode.Required", "NavigationCacheMode.Disabled")
        self.reject("必须缓存单一整理页")

    def test_sort_cannot_run_on_ui_thread(self):
        self.change("SorterPage.xaml.cs", "await Task.Run(() =>", "RunInline(() =>")
        self.reject("异步调用既有整理服务")

    def test_cancel_reaches_real_service(self):
        self.change("SorterPage.xaml.cs", "() => cancellation.IsCancellationRequested", "() => false")
        self.reject("协作取消没有传入服务")

    def test_confirmation_must_gate_undo(self):
        self.change("SorterPage.xaml.cs", "if (!approved) return;", "")
        self.reject("确认前不得调用撤销服务")

    def test_confirmation_defaults_to_keep(self):
        self.change("SorterPage.xaml.cs", "DefaultButton = ContentDialogButton.Close", "DefaultButton = ContentDialogButton.Primary")
        self.reject("撤销必须原生确认")

    def test_no_direct_file_operations(self):
        self.change("SorterPage.xaml.cs", "_root = path;", '_root = path; File.Delete("不该直接删除");')
        self.reject("页面不得直接操作文件")

    def test_only_recent_paths_may_be_saved(self):
        self.change("SorterPage.xaml.cs", "candidate.Sorter.LastRoot = _root;", "candidate.Sorter.LastRoot = _root; candidate.Sorter.Workers = 1;")
        self.reject("只能回写 LastRoot/LastManifestPath")

    def test_save_must_use_fresh_snapshot(self):
        self.change("SorterPage.xaml.cs", "var candidate = _settings.Snapshot;", "var candidate = new WinUiSettings();")
        self.reject("回写必须基于最新设置快照")

    def test_manifest_survives_exception(self):
        self.change("SorterPage.xaml.cs", "RememberManifest(sorter.LastManifestPath)", "RememberManifest(string.Empty)")
        self.reject("异常后也必须保留本次服务清单")

    def test_undo_success_clears_saved_candidate(self):
        self.change("SorterPage.xaml.cs", "_manifestUndone ? string.Empty : _manifestPath", "_manifestPath")
        self.reject("已撤销清单必须清除")

    def test_no_settings_editor(self):
        self.change("SorterPage.xaml", '<StackPanel MaxWidth="920" Spacing="12">', '<StackPanel MaxWidth="920" Spacing="12"><NumberBox />')
        self.reject("不得新增选项编辑器")

    def test_no_fixed_colors(self):
        self.change("SorterPage.xaml", '{ThemeResource SolidBackgroundFillColorBaseBrush}', 'White')
        self.reject("禁止硬编码颜色")

    def test_complete_paths_can_be_copied(self):
        self.change("SorterPage.xaml", 'IsTextSelectionEnabled="True"', 'IsTextSelectionEnabled="False"')
        self.reject("完整路径须可换行、可复制")

    def test_no_fake_completion_progress(self):
        self.change("SorterPage.xaml.cs", "OperationProgress.Value = 0;", "OperationProgress.Value = 100;")
        self.reject("禁止伪造完成百分比")

    def test_never_invent_undo_file_failure_count(self):
        self.change("SorterPageSupport.cs", "逐文件失败数未提供", "失败文件 1")
        self.reject("不得编造撤销逐文件失败计数")


if __name__ == "__main__":
    unittest.main()
