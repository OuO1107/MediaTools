"""Studio 专用门禁与阶段 1 复跑器；不修改旧测试。原始证据仅放本项目 .git。"""
from __future__ import annotations

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / 'winui/src/MediaTools.WinUI'
EVIDENCE = ROOT / ('.git/studio-phase1' if (ROOT / '.git').is_dir() else 'winui/obj/studio-phase1')
X = '{http://schemas.microsoft.com/winfx/2006/xaml}'
NS = '{http://schemas.microsoft.com/winfx/2006/xaml/presentation}'


def stamp():
    return datetime.now().astimezone().isoformat(timespec='seconds')


def static_check():
    tree = ET.parse(APP / 'Themes/StudioTokens.xaml').getroot()
    dictionaries = tree.find(NS + 'ResourceDictionary.ThemeDictionaries')
    keys = {}
    for dictionary in dictionaries:
        name = dictionary.attrib[X + 'Key']
        names = [node.attrib[X + 'Key'] for node in dictionary if X + 'Key' in node.attrib]
        assert len(names) == len(set(names)), f'{name} 重复键'
        keys[name] = set(names)
    assert keys['Light'] == keys['Default'] == keys['HighContrast'], '三主题键不齐'
    hc = next(d for d in dictionaries if d.attrib[X + 'Key'] == 'HighContrast')
    assert not re.search(r'#[0-9a-fA-F]{6}', ET.tostring(hc, encoding='unicode')), '高对比含硬编码色'
    # 主题字典的 Light/Default/HighContrast 是容器名，不计作可消费的设计令牌。
    own_keys = {n.attrib[X + 'Key'] for n in tree.iter()
                if X + 'Key' in n.attrib and n.tag != NS + 'ResourceDictionary'}
    files = [APP / 'MainWindow.xaml', APP / 'Pages/HomePage.xaml', APP / 'Pages/SettingsPage.xaml', APP / 'App.xaml', APP / 'Themes/StudioTokens.xaml']
    app_keys = {n.attrib[X + 'Key'] for n in ET.parse(APP / 'App.xaml').getroot().iter() if X + 'Key' in n.attrib}
    for path in files:
        text = path.read_text(encoding='utf-8')
        refs = re.findall(r'\{(?:StaticResource|ThemeResource)\s+(Studio[^}\s]+)', text)
        local_keys = {n.attrib[X + 'Key'] for n in ET.parse(path).getroot().iter() if X + 'Key' in n.attrib}
        assert set(refs) <= own_keys | app_keys | local_keys, f'悬空资源 {path}: {set(refs)-own_keys-app_keys-local_keys}'
    shell = (APP / 'MainWindow.xaml').read_text(encoding='utf-8')
    for name in ('Home', 'Ingest', 'Sorter', 'Timeline', 'Lut', 'BossKey', 'Settings'):
        assert f'AutomationId="Nav{name}"' in shell, f'缺导航 {name}'
    assert 'StudioTokens.xaml' in (APP / 'App.xaml').read_text(encoding='utf-8')
    accent = (APP / 'AccentResources.cs').read_text(encoding='utf-8')
    assert '0.179' in accent and 'existing.Color = color' in accent
    assert '_highContrast' not in accent
    for key in keys['Light']:
        if key.startswith(('StudioAccent', 'StudioTextOnAccent')):
            assert '"' + key + '"' in accent, f'强调资源缺唯一写入口 {key}'
    for path in [APP / 'AccentResources.cs', *APP.glob('MainWindow*.cs'), APP / 'MainWindow.xaml']:
        assert not re.search(r'#(?:0078D4|D96B27|FF8C00)\b', path.read_text(encoding='utf-8'), re.I), f'固定强调色 {path}'
    app = (APP / 'App.xaml.cs').read_text(encoding='utf-8')
    assert app.count('ColorValuesChanged +=') == app.count('ColorValuesChanged -=') == 1
    assert app.count('HighContrastChanged +=') == app.count('HighContrastChanged -=') == 1
    baseline = subprocess.check_output(['git', 'diff', '--name-only', '--diff-filter=DMRTUXB', 'HEAD', '--',
        'winui/tests', 'winui/tools', 'tools/verify-theme-keys.ps1', 'tools/verify-resource-refs.ps1',
        'src', 'baseline', 'winui/src/MediaTools.Services', 'winui/src/MediaTools.Shared',
        'winui/src/MediaTools.Windows'], cwd=ROOT, text=True)
    allowed_tests = {'winui/tests/StudioShellSelfTest.cs', 'winui/tests/UpdateServiceSelfTest.cs'}
    forbidden = set(baseline.splitlines()) - allowed_tests
    assert not forbidden, '旧测试/旧工程/算法被修改：' + str(forbidden)
    visual = visual_contract()
    return {'theme_keys_each': len(keys['Light']), 'tokens_total': len(own_keys), 'pages': 7, 'dangling_studio_refs': 0, 'visual_contract': visual, 'result': 'PASS'}


def visual_contract():
    """只验证可由源码证明的结构与时序；不能替代阶段6的截图验收。"""
    shell = ET.parse(APP / 'MainWindow.xaml').getroot()
    home = ET.parse(APP / 'Pages/HomePage.xaml').getroot()
    settings = ET.parse(APP / 'Pages/SettingsPage.xaml').getroot()
    named = lambda tree, name: next(n for n in tree.iter() if n.get(X + 'Name') == name)
    search = named(shell, 'SearchTrigger')
    for key, value in {'Width':'340', 'Height':'28', 'CornerRadius':'8', 'Padding':'10,0', 'HorizontalContentAlignment':'Stretch'}.items():
        assert search.get(key) == value, f'搜索框 {key}'
    assert search.find(NS+'Grid').get('ColumnSpacing') == '8'
    theme = named(shell, 'ThemeButton')
    assert all(theme.get(k)==v for k,v in {'Width':'46','Height':'44','Margin':'0','Padding':'0','CornerRadius':'0'}.items())
    assert sum(n.tag == NS+'Rectangle' and n.get('Width')=='24' and n.get('Height')=='1' for n in shell.iter()) == 2
    for name in ('Home','Ingest','Sorter','Timeline','Lut','BossKey','Settings'):
        nav = named(shell, name+'Nav')
        assert not any(n.tag==NS+'FontIcon' for n in nav.iter()), f'{name} 仍为字库图标'
        assert any(n.tag==NS+'Viewbox' and n.get('Width')=='18' and n.get('Height')=='18' for n in nav.iter())
    for name in ('BossKeyStatusDot','UpdateStatusDot'):
        assert named(shell,name).get('Margin')=='0,8,8,0'
    assert named(home,'Greeting').get('FontWeight')=='SemiBold'
    assert [n.get('Text') for n in named(home,'Greeting') if n.get('Foreground')=='{ThemeResource StudioTextMutedBrush}']==['，','？']
    assert named(home,'Workflow').tag.endswith('StudioWrapPanel')
    assert len([n for n in home.iter() if n.get(X+'Name','').endswith('Arrow')])==5
    for name in ('LandscapeFrame','PortraitFrame'):
        frame=named(home,name)
        assert frame.get('HorizontalAlignment')==frame.get('VerticalAlignment')=='Center' and 'Margin' not in frame.attrib
    assert not any(n.get(X+'Name')=='StatusSummary' for n in home.iter())
    gradients = [n.get('Color') for n in home.iter() if n.tag==NS+'GradientStop']
    assert gradients==['#0EA5E9','#F97316','#18181B','#D4D4D8'], 'LUT 语义渐变必须保留原型色'
    # 语义演示色不是强调色；仅允许原型四个 LUT 色与光影标签的中性深字。
    for path in (APP/'Pages/HomePage.xaml',APP/'Pages/SettingsPage.xaml'):
        colors=set(re.findall(r'#[0-9a-fA-F]{6,8}',path.read_text(encoding='utf-8')))
        assert colors <= {'#0EA5E9','#F97316','#18181B','#D4D4D8','#111111'}, f'页面固定强调色 {path}: {colors}'
    panels = [n for n in settings.iter() if n.get('Style')=='{StaticResource SettingsPanel}']
    assert len(panels)==6, '外观/路径/工具/启动/更新/关于各一个组'
    assert not any(n.tag==NS+'ComboBox' for n in settings.iter()), '更新通道仍为下拉框'
    preview=next(n for n in settings.iter() if n.get(X+'Key')=='ThemePreview')
    assert preview.find('.//'+NS+'ControlTemplate') is not None
    assert not any(n.tag==NS+'Ellipse' for n in preview.iter()), '主题预览不得恢复原生单选圆圈'
    for toggle in (n for n in settings.iter() if n.tag==NS+'ToggleSwitch'):
        assert toggle.get('OnContent')==toggle.get('OffContent')=='' and toggle.get('MinWidth')=='0'
    motion=(APP/'MainWindow.Visuals.cs').read_text(encoding='utf-8')
    home_cs=(APP/'Pages/HomePage.xaml.cs').read_text(encoding='utf-8')
    assert 'int duration = 450' in motion and 'FromMilliseconds(350)' in motion and 'FromMilliseconds(1200)' in motion
    assert 'StudioMotion.Reveal(Workflow, 40)' in home_cs and 'StudioMotion.Reveal(Bento, 80)' in home_cs
    assert 'TimeSpan.FromMilliseconds(40)' in home_cs and 'now.Millisecond / 40' in home_cs
    assert 'new(2,-2,0)' in home_cs and '600)' in home_cs
    return {'audit_items':20,'motion_groups':5,'scope':'源码结构/时序已核对；像素与运行时交互待阶段6','result':'PASS'}


def run(label, command, timeout=180):
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE='1', DOTNET_NOLOGO='1')
    result = subprocess.run(list(map(str, command)), cwd=ROOT, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            timeout=timeout, creationflags=subprocess.CREATE_NO_WINDOW)
    path = EVIDENCE / (label + '.log')
    path.write_bytes(result.stdout)
    print(f'{label}: exit={result.returncode}', flush=True)
    return {'at': stamp(), 'label': label, 'command': list(map(str, command)), 'exit_code': result.returncode,
            'log': str(path), 'sha256': hashlib.sha256(result.stdout).hexdigest()}


def csharp_checks(names=('BossKeyAutoControllerSelfTest', 'SorterPageSupportSelfTest', 'TimelinePageSupportSelfTest', 'StudioShellSelfTest')):
    results = []
    dotnet = Path(shutil.which('dotnet'))
    # 从项目显式源码白名单重建闭包，新克隆也可复跑，不依赖 .git 中的阶段 0 产物。
    version = subprocess.check_output([str(dotnet), '--version'], text=True).strip()
    csc = dotnet.parent / 'sdk' / version / 'Roslyn/bincore/csc.dll'
    refs = max((dotnet.parent / 'packs/Microsoft.NETCore.App.Ref').glob('10.*/ref/net10.0'),
               key=lambda p: tuple(map(int, p.parents[1].name.split('.'))))
    sources = set()
    for project in ('MediaTools.Shared', 'MediaTools.Services', 'MediaTools.Windows'):
        path = ROOT / 'winui/src' / project / (project + '.csproj')
        for node in ET.parse(path).findall('./ItemGroup/Compile'):
            sources.add((path.parent / node.attrib['Include'].replace('\\', '/')).resolve())
    sources.update((APP / 'Settings').glob('*.cs'))
    sources.update((APP / 'Ingest').glob('*.cs'))
    sources.update(APP / 'Pages' / name for name in ('SorterPageSupport.cs', 'TimelinePageSupport.cs'))
    # 阶段2在显式 Services 闭包加入 DPAPI；独立 csc 与正式工程使用同一个固定 NuGet 依赖。
    protected_data = Path(os.environ.get('NUGET_PACKAGES', str(Path.home() / '.nuget/packages'))) / 'system.security.cryptography.protecteddata/10.0.0/lib/net10.0/System.Security.Cryptography.ProtectedData.dll'
    assert protected_data.is_file(), '请先按原命令构建，以还原正式项目的 DPAPI 依赖'
    for name in names:
        folder = EVIDENCE / 'csharp' / name
        folder.mkdir(parents=True, exist_ok=True)
        selected = sources
        if name == 'BossKeyAutoControllerSelfTest':
            selected = {ROOT / 'winui/src/MediaTools.Windows' / ('BossKey' + part + '.cs')
                        for part in ('Launch', 'Controller', 'Protocol', 'Session', 'Preferences')}
        elif name == 'StudioShellSelfTest':
            selected = sources | {APP / 'AccentResources.cs', APP / 'StudioTaskHub.cs'}
        elif name == 'UpdateServiceSelfTest':
            selected = sources | {APP / 'StudioTaskHub.cs'}
        options = ['-nologo', '-nostdlib+', '-target:exe', '-langversion:14', '-nullable:disable',
                   '-warnaserror+', '-nowarn:1701,1702', '-main:' + name, f'-out:"{folder / (name + ".dll")}"']
        options += [f'-reference:"{p}"' for p in sorted(refs.glob('*.dll'))]
        options += [f'-reference:"{protected_data}"']
        options += [f'"{p}"' for p in sorted(selected)]
        options += [f'"{ROOT / "winui/tests" / (name + ".cs")}"']
        (folder / 'compile.rsp').write_text('\n'.join(options), encoding='utf-8')
        results.append(run('csc-' + name, [dotnet, csc, '-noconfig', '@' + str(folder / 'compile.rsp')]))
        if results[-1]['exit_code']:
            continue
        shutil.copyfile(protected_data, folder / protected_data.name)
        (folder / (name + '.runtimeconfig.json')).write_text(json.dumps({'runtimeOptions': {'tfm': 'net10.0', 'framework': {'name': 'Microsoft.NETCore.App', 'version': '10.0.0'}}}), encoding='utf-8')
        arguments = []
        if name in ('TimelinePageSupportSelfTest', 'BossKeyAutoControllerSelfTest', 'StudioShellSelfTest', 'UpdateServiceSelfTest'):
            arguments = [EVIDENCE / (name + '-fixture-' + datetime.now().strftime('%Y%m%d-%H%M%S-%f'))]
        results.append(run('run-' + name, [dotnet, folder / (name + '.dll'), *arguments]))
    return results


def sorter_c2():
    # 旧脚本写固定历史证据目录：运行前快照，新增文件归档至 .git，原文件按字节恢复。
    target = ROOT / 'docs/evidence-xc-mediatools3-1126-c2'
    before = {p: p.read_bytes() for p in target.rglob('*') if p.is_file()}
    try:
        return run('sorter-c2', [sys.executable, '-X', 'utf8', '-B', 'tools/verify_sorter_c2.py'])
    finally:
        for path in sorted(target.rglob('*'), reverse=True):
            if path.is_file():
                if path not in before:
                    archive = EVIDENCE / 'c2-generated' / path.relative_to(target)
                    archive.parent.mkdir(parents=True, exist_ok=True)
                    shutil.move(str(path), archive)
                elif path.read_bytes() != before[path]:
                    archive = EVIDENCE / 'c2-generated' / path.relative_to(target)
                    archive.parent.mkdir(parents=True, exist_ok=True)
                    archive.write_bytes(path.read_bytes())
                    path.write_bytes(before[path])
            elif path.is_dir() and not any(path.iterdir()):
                path.rmdir()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--build', action='store_true')
    parser.add_argument('--regressions', action='store_true')
    parser.add_argument('--shell-tests', action='store_true', help='仅跑本路两项 C# 自测与资源门禁，不启动 GUI')
    parser.add_argument('--evidence-root', type=Path)
    args = parser.parse_args()
    global EVIDENCE
    if args.evidence_root:
        EVIDENCE = args.evidence_root.resolve()
        assert EVIDENCE.is_relative_to(ROOT / '.git') or EVIDENCE.is_relative_to(ROOT / 'winui/obj'), '证据必须在本项目 .git 或隔离 worktree 的 winui/obj'
    EVIDENCE.mkdir(parents=True, exist_ok=True)
    results = []
    static = static_check()
    print(json.dumps(static, ensure_ascii=False), flush=True)
    if args.build:
        results.append(run('build', ['dotnet', 'build', 'winui/MediaTools.WinUI.sln', '--configuration', 'Debug', '-p:Platform=x64', '--verbosity', 'minimal', '-m:1']))
    if args.regressions:
        pwsh = shutil.which('pwsh')
        for name in ('verify-theme-keys', 'verify-resource-refs'):
            results.append(run(name, [pwsh, '-NoProfile', '-File', 'tools/' + name + '.ps1']))
        results.append(run('sorter-undo', [sys.executable, '-X', 'utf8', '-B', 'tools/verify_sorter_undo.py', '--evidence-root', EVIDENCE / ('undo-' + datetime.now().strftime('%Y%m%d-%H%M%S')), '--case', 'all']))
        results.append(sorter_c2())
        results += csharp_checks()
    if args.shell_tests:
        pwsh = shutil.which('pwsh')
        for name in ('verify-theme-keys', 'verify-resource-refs'):
            results.append(run(name, [pwsh, '-NoProfile', '-File', 'tools/' + name + '.ps1']))
        results += csharp_checks(('StudioShellSelfTest', 'UpdateServiceSelfTest'))
    (EVIDENCE / 'results.json').write_text(json.dumps({'at': stamp(), 'static': static, 'commands': results}, ensure_ascii=False, indent=2), encoding='utf-8')
    return int(any(r['exit_code'] for r in results))


if __name__ == '__main__':
    sys.exit(main())
