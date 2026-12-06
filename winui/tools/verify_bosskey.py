#!/usr/bin/env python3
"""段5静态合同、精确集成与改前SHA审计；不是Windows运行证明。"""
from datetime import datetime
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = 'tid-xc-winui-s5-1127'
P = '{http://schemas.microsoft.com/winfx/2006/xaml/presentation}'
X = '{http://schemas.microsoft.com/winfx/2006/xaml}'


def load(path: Path, name: str):
    spec=importlib.util.spec_from_file_location(name,path)
    if spec is None or spec.loader is None:
        raise RuntimeError('无法加载验证合同：'+str(path))
    module=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def require(condition, message: str):
    if not condition:
        raise AssertionError(message)


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def clean(source: str) -> str:
    return re.sub(r'//[^\n]*|/\*.*?\*/','',source,flags=re.S)


def inspect(winui: Path=WINUI) -> list[str]:
    ui=winui/'src/MediaTools.WinUI'
    page=clean((ui/'Pages/BossKeyPage.xaml.cs').read_text())
    tree=ET.parse(ui/'Pages/BossKeyPage.xaml')
    windows=winui/'src/MediaTools.Windows'
    native=clean((windows/'BossKeyNative.cs').read_text())
    session=clean((windows/'BossKeySession.cs').read_text())
    controller=clean((windows/'BossKeyController.cs').read_text())
    protocol=clean((windows/'BossKeyProtocol.cs').read_text())
    preferences=clean((windows/'BossKeyPreferences.cs').read_text())
    agent=winui/'src/MediaTools.BossKeyAgent'
    loop=clean((agent/'BossKeyAgentLoop.cs').read_text())
    entry=clean((agent/'Program.cs').read_text())
    checks=[]
    nodes={n.attrib[X+'Name']:n for n in tree.iter() if X+'Name' in n.attrib}
    require(tree.getroot().attrib[X+'Class']=='MediaTools.WinUI.Pages.BossKeyPage'
            and any(n.attrib.get('Text')=='老板键' for n in tree.iter(P+'TextBlock')), '老板键标题/页面类型错误')
    for name,kind in {'ConnectionInfo':'InfoBar','StartingRing':'ProgressRing','StateDetailText':'TextBlock',
                      'SavedKeyText':'TextBlock','ActualKeyText':'TextBlock','CandidateKeyText':'TextBlock',
                      'StartButton':'Button','StopButton':'Button','RecordButton':'Button','ApplyButton':'Button',
                      'RestoreButton':'Button','ActionInfo':'InfoBar'}.items():
        require(name in nodes and nodes[name].tag==P+kind,'缺少原生控件：'+name)
    require(tree.getroot().attrib.get('PreviewKeyDown')=='OnPreviewKeyDown','录制事件未接线')
    for name,handler in {'StartButton':'OnStart','StopButton':'OnStop','RecordButton':'OnRecord',
                         'ApplyButton':'OnApply','RestoreButton':'OnRestore'}.items():
        require(nodes[name].attrib.get('Click')==handler,'按钮映射缺失或错接：'+name)
    for node in tree.iter():
        require(node.tag.startswith((P,X)), '禁止第三方视觉控件')
        for color in ('Foreground','Background','BorderBrush'):
            require(color not in node.attrib or node.attrib[color].startswith('{ThemeResource '),'必须官方主题资源')
        if node.tag==P+'Button':
            require(int(node.attrib.get('MinHeight','0'))>=40 and node.attrib.get('Content'), '按钮命名和点击区不完整')
        for event in ('Click','PreviewKeyDown'):
            if event in node.attrib:
                require(re.search(r'\b'+node.attrib[event]+r'\s*\(',page), '页面事件方法缺失')
        require(node.tag not in {P+'ToggleSwitch',P+'CheckBox'},'不许假开关：本段只设置真实热键')
    require(all(nodes[n].attrib.get('TextWrapping')=='Wrap' and nodes[n].attrib.get('IsTextSelectionEnabled')=='True'
                for n in ('StateDetailText','SavedKeyText','ActualKeyText','CandidateKeyText')),'状态与热键须换行可复制')
    require('NavigationCacheMode.Required' in page and '_timer.Stop()' in page and 'CancelRecordingAsync()' in page,
            '切页必须缓存状态并取消录制')
    require('VirtualKey.Escape' in page and 'args.Handled = true' in page and 'InputKeyboardSource.GetKeyStateForCurrentThread(key)' in page,
            '录制取消/修饰键未接线')
    for command in ('suspend','resume','apply','stop','restore'):
        require('CommandAsync("'+command+'"' in page,'页面命令未接线：'+command)
    require('if (result?.Ok != true || !result.Registered || result.Chord != candidate)' in page
            and page.index('CommandAsync("apply", candidate)')<page.index('Preferences.Save(candidate)')
            and '尚未注册' in page and '本次热键已生效，但未保存' in page,'注册/保存必须区分且冲突不落盘')
    checks.append('原生页面、第四位入口沿用、热键三状态、真实命令与离页恢复接线')

    require('private readonly IBossKeyPlatform _platform' in session and 'int next = _registration == 1 ? 2 : 1' in session,
            '注册事务需要两个交替ID')
    require(session.index('_platform.Register(next, chord')<session.index('_platform.Unregister(_registration')
            and '_platform.Unregister(next, out int rollbackError)' in session,'先新后旧与回滚缺失')
    require('id != _registration' in session and 'Hidden = !_platform.IsVisible' in session
            and 'Registered = false; Suspended = true' in session,'真实状态/暂停/热键ID保护缺失')
    require('chord.Modifiers | 0x4000' in native and 'GetWindowPlacement' in native and 'SetWindowPlacement' in native
            and 'WaitVisibility(false)' in native and 'WaitVisibility(true)' in native
            and 'pid == _pid' in native,'Win32防连发、归属和可见性确认缺失')
    require('EnumWindows' not in native and 'GetForegroundWindow' not in native,'不许越界枚举外窗')
    checks.append('先注册新键、冲突保旧、暂停恢复、唯一窗口与可见性计数')

    require('MaximumFrame = 4096' in protocol and 'length > MaximumFrame' in protocol
            and 'ReadExactlyAsync' in protocol and 'JsonUnmappedMemberHandling.Disallow' in protocol
            and 'Version != 1' in protocol,'有界协议/版本/未知字段校验缺失')
    require('FilePath' not in protocol and 'WindowHandle' not in protocol and 'CommandLine' not in protocol,
            'IPC禁止业务或任意执行数据')
    require('CreateNamedPipe(' in native and '0x40000000 | 0x00080000 | 3, 0x00000008' in native
            and 'D:P(A;;GA;;;' in native and 'Inherit = false' in native,'本机专用ACL/首实例/拒远程缺失')
    require('new NamedPipeClientStream(".",' in loop and 'TokenImpersonationLevel.Identification' in loop,
            '客户端必须本机且禁止高权限令牌冒用')
    require('GetNamedPipeClientProcessId' in native and 'GetNamedPipeServerProcessId' in native
            and 'BossKeyNative.VerifyPipePeer(_pipe, _process.Id, true)' in controller
            and 'BossKeyNative.VerifyPipePeer(pipe, pid, false)' in loop,'双向真实PID核验缺失')
    require('process.StartTime.ToUniversalTime().Ticks != startTicks' in native and 'process.SessionId != self.SessionId' in native
            and 'identity.User?.Value != expectedSid' in native and 'BossKeyNative.VerifyWindow((nint)hwnd, pid)' in loop,
            '启动时间/用户/会话/窗口授权缺失')
    checks.append('本机管道、SID DACL、拒远程、SQOS、双向PID与启动身份核验')

    require('previousId' in loop and 'request.Id <= previousId' in loop and 'request.Kind != "hello"' in loop
            and 'status.Id != id' in controller,'握手和序号匹配缺失')
    require('TimeSpan.FromSeconds(6)' in loop and 'while (!parent.HasExited)' in loop
            and 'finally { session.Close(); }' in loop and 'PeekMessage' in loop
            and 'message.Id == 0x0312' in loop,'消息线程/父进程/超时清理缺失')
    require('Verb = "runas"' in controller and 'Task.Run(() => Process.Start(start))' in controller
            and 'NativeErrorCode == 1223' in controller and 'State("提权被拒"' in controller,
            '显式UAC启动与拒绝状态缺失')
    require('TimeSpan.FromSeconds(1)' in controller and 'TimeSpan.FromSeconds(3)' in controller
            and 'ReapExited()' in controller and 'RecoverOwnWindow(_window' in controller
            and 'if (_process is not null) return' in controller and '_lifetime.Cancel()' in controller,
            '心跳看护/单进程/普通权限自救缺失')
    require('Console.' not in entry and 'BossKeyAgentLoop.Run(args)' in entry,'helper必须无界面无控制台')
    for value in ('未启动','启动中','运行中','已退出','提权被拒','连接中断'):
        require('"'+value+'"' in controller,'缺少真实生命周期状态：'+value)
    require('status?.Hidden ?? hidden ?? _state.Hidden' in controller
            and controller.count('RecoverOwnWindow(_window, out bool? hidden)') == 2
            and controller.count('hidden: hidden') == 2
            and 'out bool? hidden' in native and 'hidden = null;' in native
            and 'if (native.OwnsWindow) hidden = !native.IsVisible;' in native,
            '断联与退出自救必须更新确认后的恢复快照，不能只更新说明文字')
    require('BossKeyStartup.AwaitConnectionAsync(' in controller and 'WaitForExitCodeAsync(_process, deadline.Token)' in controller
            and 'catch (BossKeyIdentityException)' in entry and 'BossKeyIdentityException.AgentExitCode' in entry,
            '启动早退必须竞速等待并保留身份拒绝分类')
    require('_recordingGuard.Navigate(false)' in page and '_recordingGuard.Navigate(true)' in page
            and 'if (!_recordingGuard.CanComplete(navigationGeneration))' in page
            and 'ShowCommand(await _controller.CommandAsync("resume")); return;' in page,
            '跨页录制迟到回执必须有导航代次与补偿恢复')
    checks.append('握手后报运行、串行I/O/超时、线程内热键、明确退出与重拉边界')

    require('"bosskey.json"' in preferences and 'LoadError' in preferences and 'FileMode.CreateNew' in preferences
            and 'File.Move(temporary, _file, true)' in preferences and preferences.index('File.Move(')<preferences.index('Saved = chord'),
            '隔离热键保存必须原子且落盘成功才更新快照')
    require('!CanSave' in preferences and 'JsonUnmappedMemberHandling.Disallow' in preferences,'坏文件必须只读拒绝覆盖')
    require('[JsonRequired] public int Version' in protocol and '[JsonRequired] public int Version' in preferences,
            '协议与持久化配置必须包含显式版本')
    require('public bool HasSaved { get; private set; }' in preferences and preferences.count('HasSaved = true;') == 2
            and '_controller.Preferences.HasSaved' in page and '默认热键（尚未保存）' in page
            and '已保存：读取失败，无法确认' in page,
            '缺省值、坏文件与真实已保存快照必须区分')
    all_source='\n'.join((page,controller,native,preferences,loop,entry,protocol))
    for forbidden in ('System.Windows.', 'System.Windows.Forms', 'BossKeyService', 'TrayIconManager', 'TcpListener',
                      'HttpListener', 'Process.Kill', 'SettingsStore.Load', 'BossKeyRaw'):
        require(forbidden not in all_source,'越界依赖或副作用：'+forbidden)
    checks.append('热键独立原子文件、坏文件只读、不调用旧服务/外窗/托盘/网络端口')

    contract=load(winui/'tools/bosskey_contract.py','bosskey_delta')
    for relative,blocks in contract.ADDITIONS.items():
        data=(winui/relative).read_bytes()
        contract.restore_additions(data,relative)
        require(blocks,'集成件不准整件跳过')
    project=ET.parse(agent/'MediaTools.BossKeyAgent.csproj')
    require(project.findtext('./PropertyGroup/OutputType')=='WinExe','helper必须WinExe无控制台')
    require({n.attrib['Include'] for n in project.findall('./ItemGroup/Compile')}=={'Program.cs','BossKeyAgentLoop.cs'},'helper显式编译清单错误')
    for name,level in (('MediaTools.WinUI','asInvoker'),('MediaTools.BossKeyAgent','requireAdministrator')):
        manifest=ET.parse(winui/'src'/name/'app.manifest')
        privilege=manifest.find('.//{urn:schemas-microsoft-com:asm.v3}requestedExecutionLevel')
        require(privilege is not None and privilege.attrib=={'level':level,'uiAccess':'false'},'两进程权限声明错误')
    require('StartAsync(' not in (ui/'MainWindow.xaml.cs').read_text() and 'BossKey.Dispose()' in (ui/'MainWindow.xaml.cs').read_text(),
            '外壳只拥有生命周期，不得自动UAC')
    checks.append('精确外壳/项目集成、UI普通权限、helper无界面提权与完整分发声明')
    return checks


def audit_boundary() -> dict:
    before=json.loads((WINUI/'evidence'/TASK/'before.json').read_text())
    contract=load(WINUI/'tools/bosskey_contract.py','s5_boundary')
    changed=[]
    for relative,sha in before['winui'].items():
        require((WINUI/relative).is_file(),'改前文件丢失：'+relative)
        if digest(WINUI/relative)!=sha:
            changed.append(relative)
    require(set(changed)==contract.S5_CHANGED,'段5改件必须精确15件：'+str(changed))
    current={p.relative_to(WINUI).as_posix() for p in WINUI.rglob('*') if p.is_file()
             and not {'.tools','backups','evidence','artifacts','__pycache__','bin','obj'}.intersection(p.relative_to(WINUI).parts)}
    require(current-set(before['winui'])==contract.NEW_FILES,'新增文件超出段5固定13件')
    backup=WINUI/'backups'/TASK
    sums=json.loads((backup/'SHA256.json').read_text())
    require(set(sums)==contract.S5_CHANGED,'改前备份须覆盖全部15件')
    for relative,sha in sums.items():
        require(digest(backup/relative)==sha==before['winui'][relative],'改前备份校验不符：'+relative)
    for relative in contract.ADDITIONS:
        restored=contract.restore_additions((WINUI/relative).read_bytes(),relative)
        require(hashlib.sha256(restored).hexdigest()==before['winui'][relative],'集成件超出固定增补：'+relative)
    for relative,sha in before['old_tree_hashes'].items():
        require((ROOT/relative).is_file() and digest(ROOT/relative)==sha,'只读旧树改动：'+relative)
    revision_count=0
    for path in (backup/'revisions').glob('*/SHA256.json'):
        for relative,sha in json.loads(path.read_text()).items():
            require(digest(path.parent/relative)==sha,'修订备份损坏：'+relative)
            revision_count+=1
    load(WINUI/'tools/verify_skeleton.py','s5_scope').verify_scope(before['git_head'])
    return {'changed_existing':sorted(changed),'new_files':sorted(contract.NEW_FILES),'backups_verified':len(sums),
            'revision_backups_verified':revision_count,'old_tree_unchanged':len(before['old_tree_hashes']),
            'protected_existing_winui':len(before['winui'])-len(changed),'ignored_session_artifact':'.deja/live_rules.jsonl'}


def main() -> int:
    stamp=datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    report={'task_id':TASK,'at':stamp,'not_run':['Windows构建/XAML','UAC/真实管道/热键/看护拉起','Windows布局截图']}
    try:
        report.update(checks=inspect(),boundary=audit_boundary(),result='PASS_STATIC_ONLY'); code=0
    except (AssertionError,OSError,RuntimeError,ET.ParseError) as error:
        report.update(result='FAIL',error=str(error)); code=1
    target=WINUI/'evidence'/TASK/('static-'+stamp+'.json')
    target.parent.mkdir(parents=True,exist_ok=True)
    target.write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n')
    print(json.dumps(report,ensure_ascii=False,indent=2))
    print('证据：'+str(target.relative_to(ROOT)))
    return code

if __name__=='__main__':
    sys.exit(main())
