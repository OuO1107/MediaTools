#!/usr/bin/env python3
"""收卡合同的隔离破坏性负控；只改本树 artifacts 副本。"""

import importlib.util
from pathlib import Path
import shutil
import tempfile
import unittest

WINUI = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("verify_ingest", WINUI / "tools/verify_ingest.py")
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("无法加载收卡静态合同")
VERIFY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)


class VerifyIngestTests(unittest.TestCase):
    def setUp(self):
        (WINUI / "artifacts").mkdir(exist_ok=True)
        temporary = tempfile.TemporaryDirectory(prefix="ingest-contract-", dir=WINUI / "artifacts")
        self.addCleanup(temporary.cleanup)
        self.winui = Path(temporary.name)
        shutil.copytree(WINUI / "src", self.winui / "src")
        self.ui = self.winui / "src/MediaTools.WinUI"

    def change(self, path, old, new):
        target = self.ui / path
        source = target.read_text()
        self.assertIn(old, source)
        target.write_text(source.replace(old, new))

    def test_valid(self):
        self.assertEqual(len(VERIFY.inspect(self.winui)), 5)

    def test_negative_contracts(self):
        cases = [
            ("Pages/IngestPage.xaml", 'MinHeight="56"', 'MinHeight="40"', "显眼大按钮"),
            ("Pages/IngestPage.xaml", 'Content="去整理"', 'Content="继续"', "完成两钮固定文案"),
            ("Pages/IngestPage.xaml", '{ThemeResource SolidBackgroundFillColorBaseBrush}', 'White', "主题资源颜色"),
            ("Pages/IngestPage.xaml", 'Click="OnRetry"', 'Click="Missing"', "XAML 事件"),
            ("Pages/IngestPage.xaml", 'SystemFillColorCriticalBrush', 'TextFillColorSecondaryBrush', "标红并可重拷"),
            ("Ingest/CardIngestService.cs", 'foreach (DriveInfo drive in DriveInfo.GetDrives())', 'Directory.GetFiles("source"); foreach (DriveInfo drive in DriveInfo.GetDrives())', "不得枚举或读取"),
            ("Pages/IngestPage.xaml.cs", '_active = true;', '_active = true; _service.StartAsync(null!, null!, null!, default);', "不能自动扫描"),
            ("Ingest/CardIngestService.cs", 'now.ToString("yyMM",', 'now.ToString("yyyy/yyMM",', "无年份层"),
            ("Pages/IngestPage.xaml.cs", 'destination != _preview', 'false', "跨零点预览"),
            ("Ingest/CardIngestService.cs", 'string directory = PrepareDirectory(session);', 'string directory = session.Directories[0];', "重算当天"),
            ("Ingest/CardIngestService.cs", 'FileMode.Open, FileAccess.Read,', 'FileMode.Open, FileAccess.ReadWrite,', "只能只读"),
            ("Ingest/CardIngestService.cs", 'File.Move(temporary, destination, overwrite: false)', 'File.Move(temporary, destination, overwrite: true)', "不覆盖"),
            ("Ingest/CardIngestService.cs", 'file.SourceSha256 != file.DestinationSha256', 'false', "真实复制并核对"),
            ("Ingest/CardIngestService.cs", 'SHA256.HashDataAsync(check, cancellation)', 'SHA256.HashDataAsync(check)', "大小＋SHA256"),
            ("Ingest/CardIngestService.cs", 'File.Delete(temporary)', 'File.Delete(file.Source)', "只能删除自己"),
            ("Ingest/CardIngestService.cs", 'session.Files.Contains(file)', 'true', "逐项重拷本批"),
            ("Pages/IngestPage.xaml.cs", 'Frame.Navigate(typeof(SorterPage), directory)', 'Frame.Navigate(typeof(SorterPage), null)', "传入实际目录"),
            ("Pages/SorterPage.xaml.cs", 'else SelectRoot(ingestRoot);', 'else PersistRecentPaths();', "改变当前目标"),
            ("MainWindow.xaml.cs", 'Navigation.SelectedItem = item;', 'Navigation.SelectedItem = null;', "同步导航项"),
            ("Ingest/CardIngestService.cs", 'Path.EndsInDirectorySeparator(normalized)', 'false', "盘根分隔符"),
            ("Ingest/CardIngestService.cs", 'EnsureSourceIdentity(session);', '', "锁卷身份"),
            ("Ingest/CardIngestService.cs", 'session.EnumerationComplete = Scan(session, session.SourceRoot, cancellation);', 'Scan(session, session.SourceRoot, cancellation); session.EnumerationComplete = true;', "枚举异常不能伪报"),
        ]
        for path, old, new, message in cases:
            with self.subTest(change=old):
                original = (self.ui / path).read_bytes()
                try:
                    self.change(path, old, new)
                    with self.assertRaisesRegex(AssertionError, message):
                        VERIFY.inspect(self.winui)
                finally:
                    (self.ui / path).write_bytes(original)


if __name__ == "__main__":
    unittest.main()
