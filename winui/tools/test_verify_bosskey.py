#!/usr/bin/env python3
"""段5门禁正控与破坏性负控；只在本段artifacts临时副本修改。"""
import importlib.util
from pathlib import Path
import shutil
import tempfile
import unittest

WINUI=Path(__file__).resolve().parents[1]
SPEC=importlib.util.spec_from_file_location('verify_bosskey',WINUI/'tools/verify_bosskey.py')
if SPEC is None or SPEC.loader is None:
    raise RuntimeError('无法加载段5门禁')
VERIFY=importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(VERIFY)


class BossKeyContractTests(unittest.TestCase):
    def setUp(self):
        (WINUI/'artifacts').mkdir(exist_ok=True)
        temp=tempfile.TemporaryDirectory(prefix='bosskey-contract-',dir=WINUI/'artifacts')
        self.addCleanup(temp.cleanup)
        self.winui=Path(temp.name)
        for folder in ('src','tools'):
            shutil.copytree(WINUI/folder,self.winui/folder,ignore=shutil.ignore_patterns('__pycache__'))

    def test_current_contract(self):
        self.assertEqual(len(VERIFY.inspect(self.winui)),6)

    def test_negative_contracts(self):
        cases=[
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml','Text="老板键"','Text="假的页面"','标题'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml','PreviewKeyDown="OnPreviewKeyDown"','','录制事件'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml','Click="OnStart"','','按钮映射'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml','Click="OnStart"','Click="OnRestore"','按钮映射'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml','<StackPanel Spacing="8">','<StackPanel Spacing="8"><ToggleSwitch Content="隐藏自己" />','假开关'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml','{ThemeResource TextFillColorSecondaryBrush}','#777777','主题资源'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs','CommandAsync("suspend")','CommandAsync("ping")','页面命令'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs','VirtualKey.Escape','VirtualKey.Enter','录制取消'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs','result.Chord != candidate','false','注册/保存'),
            ('src/MediaTools.Windows/BossKeyNative.cs','chord.Modifiers | 0x4000','chord.Modifiers','防连发'),
            ('src/MediaTools.Windows/BossKeyNative.cs','0x40000000 | 0x00080000 | 3, 0x00000008','0x40000000 | 3, 0','拒远程'),
            ('src/MediaTools.Windows/BossKeyNative.cs','D:P(A;;GA;;;','D:(A;;GA;;;','ACL'),
            ('src/MediaTools.Windows/BossKeyNative.cs','pid == _pid','true','归属'),
            ('src/MediaTools.Windows/BossKeyProtocol.cs','MaximumFrame = 4096','MaximumFrame = int.MaxValue','有界协议'),
            ('src/MediaTools.Windows/BossKeyProtocol.cs','JsonUnmappedMemberHandling.Disallow','JsonUnmappedMemberHandling.Skip','未知字段'),
            ('src/MediaTools.Windows/BossKeyController.cs','NativeErrorCode == 1223','NativeErrorCode == 0','拒绝状态'),
            ('src/MediaTools.Windows/BossKeyController.cs','BossKeyNative.VerifyPipePeer(_pipe, _process.Id, true);','','双向真实PID'),
            ('src/MediaTools.Windows/BossKeyController.cs','if (_process is not null) return;','','单进程'),
            ('src/MediaTools.BossKeyAgent/BossKeyAgentLoop.cs','TokenImpersonationLevel.Identification','TokenImpersonationLevel.Impersonation','令牌冒用'),
            ('src/MediaTools.BossKeyAgent/BossKeyAgentLoop.cs','TimeSpan.FromSeconds(6)','TimeSpan.FromHours(6)','超时清理'),
            ('src/MediaTools.BossKeyAgent/BossKeyAgentLoop.cs','finally { session.Close(); }','finally { }','超时清理'),
            ('src/MediaTools.Windows/BossKeyPreferences.cs','File.Move(temporary, _file, true)','File.Copy(temporary, _file, true)','原子'),
            ('src/MediaTools.Windows/BossKeyProtocol.cs','[JsonRequired] public int Version','public int Version','显式版本'),
            ('src/MediaTools.Windows/BossKeyPreferences.cs','[JsonRequired] public int Version','public int Version','显式版本'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs','默认热键（尚未保存）','已保存','已保存快照'),
            ('src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs','_recordingGuard.Navigate(false)','_recordingGuard.Navigate(true)','导航代次'),
            ('src/MediaTools.Windows/BossKeyController.cs','BossKeyStartup.AwaitConnectionAsync(','OtherStartup.AwaitConnectionAsync(','启动早退'),
            ('src/MediaTools.Windows/BossKeyController.cs','status?.Hidden ?? hidden ?? _state.Hidden','status?.Hidden ?? _state.Hidden','恢复快照'),
            ('src/MediaTools.WinUI/MediaTools.WinUI.csproj','ReferenceOutputAssembly="false"','ReferenceOutputAssembly="true"','精确增补'),
            ('src/MediaTools.WinUI/MediaTools.WinUI.csproj','Include="$(_BossKeyAgentDirectory)**\\*"',"Include=\"@(_BossKeyAgentTarget->'%(RootDir)%(Directory)**\\*')\"",'精确增补'),
            ('src/MediaTools.WinUI/MainWindow.xaml.cs','BossKey.Dispose();','BossKey.Dispose(); Title = "旁路";','精确增补'),
            ('src/MediaTools.BossKeyAgent/MediaTools.BossKeyAgent.csproj','<OutputType>WinExe</OutputType>','<OutputType>Exe</OutputType>','精确增补'),
        ]
        for relative,old,new,message in cases:
            with self.subTest(relative=relative,mutation=old):
                target=self.winui/relative
                original=target.read_bytes()
                text=original.decode().replace('\r\n','\n')
                self.assertIn(old,text)
                newline='\r\n' if b'\r\n' in original else '\n'
                target.write_text(text.replace(old,new,1),newline=newline)
                try:
                    with self.assertRaisesRegex(AssertionError,message):
                        VERIFY.inspect(self.winui)
                finally:
                    target.write_bytes(original)

    def test_integration_cannot_hide_unrelated_change(self):
        contract=VERIFY.load(self.winui/'tools/bosskey_contract.py','bosskey_exact_test')
        for relative in contract.ADDITIONS:
            with self.subTest(relative=relative):
                data=(self.winui/relative).read_bytes()
                restored=contract.restore_additions(data,relative)
                original=(WINUI/'backups/tid-xc-winui-s5-1127'/relative).read_bytes()
                self.assertEqual(restored,original)
                marker=b'\n<!-- unrelated -->\n' if relative.endswith('csproj') else b'\n// unrelated\n'
                self.assertNotEqual(contract.restore_additions(data+marker,relative),original)

if __name__=='__main__':
    unittest.main()
