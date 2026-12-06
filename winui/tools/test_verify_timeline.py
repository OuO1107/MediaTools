#!/usr/bin/env python3
"""转换页正向与破坏性负控；只改段 4 evidence 中的临时副本。"""

import importlib.util
from pathlib import Path
import shutil
import tempfile
import unittest

WINUI = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("verify_timeline", WINUI / "tools/verify_timeline.py")
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("无法加载转换页合同")
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)


class TimelineContractTests(unittest.TestCase):
    def setUp(self):
        evidence = WINUI / "evidence/tid-xc-winui-s4-1127"
        evidence.mkdir(parents=True, exist_ok=True)
        work = tempfile.TemporaryDirectory(prefix="negative-", dir=evidence)
        self.addCleanup(work.cleanup)
        self.winui = Path(work.name)
        shutil.copytree(WINUI / "src", self.winui / "src")

    def test_valid(self):
        self.assertEqual(len(VERIFY.inspect(self.winui)), 5)

    def test_negative_contracts(self):
        page = "src/MediaTools.WinUI/Pages/TimelinePage"
        cases = [
            (page + ".xaml", 'Text="时间线转换"', 'Text="时间线转换（不该改）"', "标题"),
            (page + ".xaml", 'DisplayMemberPath="DisplayTitle"', 'DisplayMemberPath="Title"', "单层单选"),
            (page + ".xaml", 'SelectionMode="Single"', 'SelectionMode="Multiple"', "单层单选"),
            (page + ".xaml", 'SelectedIndex="0"', 'SelectedIndex="1"', "初始时码"),
            (page + ".xaml", 'Content="音频补偿（NDF）"', 'Content="60 FPS"', "DF/NDF"),
            (page + ".xaml", 'Header="输出目录（可编辑）"', 'Header="输出目录（可编辑）" IsReadOnly="True"', "输出路径"),
            (page + ".xaml", '{ThemeResource SolidBackgroundFillColorBaseBrush}', 'White', "官方主题"),
            (page + ".xaml", 'Click="OnCancel"', 'Click="Missing"', "缺少方法"),
            (page + ".xaml", 'MinHeight="40"', 'MinHeight="20"', "点击区"),
            (page + ".xaml.cs", 'items.Count != 1', 'items.Count == 0', "拖放必须"),
            (page + ".xaml.cs", 'deferral.Complete();', '', "deferral"),
            (page + ".xaml.cs", 'await DiscoverAsync(path);', 'OnConvert(sender, args);', "拖放只发现"),
            (page + ".xaml.cs", 'NavigationCacheMode.Required', 'NavigationCacheMode.Disabled', "切页必须"),
            (page + ".xaml.cs", 'ConvertButton.IsEnabled = !IsLocked && DraftList.SelectedItem is DraftEntry;',
             'ConvertButton.IsEnabled = !IsLocked && python.Found && DraftList.SelectedItem is DraftEntry;', "缺 Python"),
            (page + ".xaml.cs", 'await Task.Run(() =>', 'RunInline(() =>', "发现必须后台"),
            (page + ".xaml.cs", 'TimelinePageSupport.NormalizeOutputForService(output)', 'output', "输出路径适配"),
            (page + ".xaml.cs", '_cancellation = cancellation;', '// 未上锁', "缺少锁"),
            (page + ".xaml.cs", 'Interlocked.Exchange(ref cancellationObserved, 1)', '0', "可见合作取消"),
            (page + ".xaml.cs", '_cancellation?.Cancel();', '', "可见合作取消"),
            (page + ".xaml.cs", 'cancellation.Dispose();', '', "finally 解锁"),
            (page + ".xaml.cs", 'CurrentItemText.Text =', 'ResultOutputText.Text =', "进度当前项"),
            (page + ".xaml.cs", 'result.Success && !cancellation.IsCancellationRequested && options.OpenOutputAfterConvert',
             'options.OpenOutputAfterConvert', "自动打开"),
            (page + ".xaml.cs", 'await OpenDirectoryAsync(_resultOutput)', 'await OpenDirectoryAsync(OutputPathBox.Text)', "本次结果路径"),
            (page + ".xaml.cs", 'start.ArgumentList.Add(path)', 'start.Arguments = path', "打开按钮"),
            ("src/MediaTools.Services/MediaTools.Services.csproj", 'Link="Resolve\\ResolveModels.cs"', 'Link="Resolve\\Other.cs"', "白名单"),
            ("src/MediaTools.Services/MediaTools.Services.csproj", 'Link="scripts\\jianying_to_resolve.py"', 'Link="other.py"', "同目录脚本"),
        ]
        for relative, old, new, message in cases:
            with self.subTest(change=old):
                target = self.winui / relative
                original = target.read_bytes()
                self.assertIn(old.encode(), original)
                try:
                    target.write_bytes(original.replace(old.encode(), new.encode()))
                    # 缺失锁的检测须是显式断言，不接受检查器自身的 ValueError。
                    if message == "缺少锁":
                        with self.assertRaises(AssertionError):
                            VERIFY.inspect(self.winui)
                    else:
                        with self.assertRaisesRegex(AssertionError, message):
                            VERIFY.inspect(self.winui)
                finally:
                    target.write_bytes(original)

    def test_changed_files_match_eight_file_contract(self):
        delta = VERIFY.load(WINUI / "tools/timeline_contract.py", "timeline_changed_test")
        self.assertEqual(delta.S4_CHANGED, {
            "src/MediaTools.WinUI/Pages/TimelinePage.xaml",
            "src/MediaTools.WinUI/Pages/TimelinePage.xaml.cs",
            "src/MediaTools.Services/MediaTools.Services.csproj",
            "tools/verify_skeleton.py", "tools/test_verify_skeleton.py",
            "tools/verify_settings.py", "tools/verify_sorter.py", "tools/verify_ingest.py",
        })

    def test_services_delta_is_not_whole_file_exemption(self):
        delta = VERIFY.load(WINUI / "tools/timeline_contract.py", "timeline_delta_test")
        path = self.winui / delta.SERVICES_PATH
        original = path.read_bytes()
        restored = delta.restore_services(original)
        backup = WINUI / "backups/tid-xc-winui-s4-1127" / delta.SERVICES_PATH
        self.assertEqual(restored, backup.read_bytes())
        changed = original.replace(b"<TargetFramework>net10.0</TargetFramework>", b"<TargetFramework>net11.0</TargetFramework>")
        self.assertNotEqual(delta.restore_services(changed), backup.read_bytes())
        with self.assertRaisesRegex(AssertionError, "精确增补不匹配"):
            newline = "\r\n" if b"\r\n" in original else "\n"
            delta.restore_services(original + delta.SERVICES_ADDITION.replace("\n", newline).encode())


if __name__ == "__main__":
    unittest.main()
