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
    # 返工线1 把高对比度从「无宿主窗口的 WinRT AccessibilitySettings 事件源」换成 Win32 SPI 读取
    # + UI 线程轮询（0x80070490 ELEMENT_NOT_FOUND 的根因）。门禁改为守住新机制：不得再出现该事件订阅，
    # 必须保留 SPI 读取与轮询刷新入口。
    # 终验瘦身把 StudioAccessibility 拆到 WinUI/Accessibility/StudioAccessibility.cs，
    # 断言随之指向真实文件（检查项与强度不变）；MainWindow.Visuals.cs 不再承载 SPI 读取。
    visuals = (APP / 'MainWindow.Visuals.cs').read_text(encoding='utf-8')
    accessibility = (APP / 'Accessibility/StudioAccessibility.cs').read_text(encoding='utf-8')
    main_window = (APP / 'MainWindow.xaml.cs').read_text(encoding='utf-8')
    assert 'HighContrastChanged +=' not in app and 'HighContrastChanged -=' not in app
    assert 'new AccessibilitySettings' not in app
    assert 'SpiGetHighContrast' in accessibility and 'SystemParametersInfo' in accessibility
    assert 'internal static class StudioAccessibility' not in visuals, 'StudioAccessibility 必须独立成文件，不再塞在 MainWindow.Visuals.cs'
    assert 'StudioAccessibility.Refresh()' in main_window
    assert 'UpdateSystemColorSubscription(saved.FollowAccentColor)' in app
    assert 'settings.FollowAccentColor' in accent and 'ParseColor(settings.CustomAccentColor)' in accent
    timeline = (APP / 'Pages/TimelinePage.Studio.cs').read_text(encoding='utf-8')
    assert 'ReadColor("StudioAccentBrush")' in timeline and 'Color.FromArgb(255,first.Red' not in timeline
    for name in ('CategoryBlocksCanvas.cs', 'CategoryShareBar.cs'):
        canvas = (APP / 'Win2D' / name).read_text(encoding='utf-8')
        assert 'CanvasAcceleration.ForceSoftwareRenderer' in canvas
    baseline = subprocess.check_output(['git', 'diff', '--name-only', '--diff-filter=DMRTUXB', 'HEAD', '--',
        'winui/tests', 'winui/tools', 'tools/verify-theme-keys.ps1', 'tools/verify-resource-refs.ps1',
        'src', 'baseline', 'winui/src/MediaTools.Services', 'winui/src/MediaTools.Shared',
        'winui/src/MediaTools.Windows'], cwd=ROOT, text=True)
    allowed_tests = {'winui/tests/StudioShellSelfTest.cs', 'winui/tests/SettingsRestoreSelfTest.cs',
                     'winui/tests/UpdateServiceSelfTest.cs', 'winui/tests/Stage4TimelineLutSelfTest.cs',
                     'winui/tests/Stage3IngestSelfTest.cs',
                     'winui/tests/Arch8NewArchitectureSelfTest.cs',
                     'winui/tests/Arch8NewArchitectureSelfTest.csproj',
                     'winui/src/MediaTools.Services/MediaTools.Services.csproj',
                     'winui/src/MediaTools.Services/Orientation/AiOrientationSorterEngine.cs',
                     'winui/src/MediaTools.Services/Orientation/FastKeyframeExtractor.cs',
                     # 返工线3（整理页 #8/#9/#11）：整理服务与三处状态落盘必须一起改，
                     # 否则“记录搬出素材根”只改一半会让一键撤销与收卡台投影对不上。
                     'src/MediaTools.Modules/Sorter/SorterService.cs',
                     'src/MediaTools.Modules/Sorter/SortManifestSession.cs',
                     'src/MediaTools.Modules/Sorter/SortUndoService.cs',
                     'src/MediaTools.Modules/Sorter/SorterModels.cs',
                     'winui/src/MediaTools.Services/Orientation/LosslessRotationFixer.cs',
                     # 合流后这两个自测新增了 async 覆写/可空注解，独立 csc 闭包必须能单独编译：
                     # Stage5 补 System.Threading(.Tasks) 引用，StudioShell 顶部声明可空上下文。
                     'winui/tests/Stage5BossKeyMultiTargetSelfTest.cs',
                     # 合流冲突（返工线2 ↔ 第八章 B2 金标）：GPU LUT 引擎必须同时满足
                     # 「GPU 正常路径静默 + 回退后后端仍报 CPU-SIMD」与「全黑 LUT 不被误判为
                     # Dispatch 未写输出」；只动后端标签/自检口径，不动渲染算法。
                     'winui/src/MediaTools.Services/Lut/GpuLutPreviewEngine.cs',
                     'winui/src/MediaTools.Services/Ingest/Sha256IngestVerifier.cs',
                     # 终验瘦身（2026-12-09）：死代码删除 / 探测阶梯合并 / 分层归位 / 防御收紧。
                     # 每个文件都是按审计清单逐条改的，不是“顺手重构”；断言强度不减（见下方 csc 闭包）。
                     'src/MediaTools.Modules/Sorter/SorterStatePaths.cs',
                     'src/MediaTools.Modules/Sorter/SorterStateMigration.cs',
                     'src/MediaTools.Modules/Sorter/SortBatchNaming.cs',
                     'src/MediaTools.Modules/Resolve/DraftDiscoveryService.cs',
                     'src/MediaTools.Modules/Scripts/jianying_resolve_pipeline.py',
                     'winui/src/MediaTools.Services/Orientation/InProcessMediaProbe.cs',
                     'winui/src/MediaTools.Services/Orientation/SorterService.Fast.cs',
                     'winui/src/MediaTools.Services/Lut/D3D11LutRenderer.cs',
                     # 自测侧只改“按拆分后的真实文件路径读断言”，检查项一条没减。
                     'winui/tests/TimelineReworkSelfTest.cs',
                     'winui/tests/TimelineReworkSelfTest.csproj',
                     'winui/tests/LutSplitReworkSelfTest.cs',
                     'winui/tests/RunLutSplitReworkSelfTest.ps1'}
    forbidden = set(baseline.splitlines()) - allowed_tests
    assert not forbidden, '旧测试/旧工程/算法被修改：' + str(forbidden)
    services_project = 'winui/src/MediaTools.Services/MediaTools.Services.csproj'
    if services_project in baseline.splitlines():
        original = subprocess.check_output(['git', 'show', 'HEAD:' + services_project], cwd=ROOT, text=True, encoding='utf-8')
        expected = original.replace('Include="FFmpeg.AutoGen" Version="9.0.1.1"',
                                    'Include="FFmpeg.AutoGen" Version="[8.0.0]"').replace(
                                    'Include="FFmpeg.AutoGen.Bindings.DynamicallyLoaded" Version="9.0.1.1"',
                                    'Include="FFmpeg.AutoGen.Bindings.DynamicallyLoaded" Version="[8.0.0]"')
        # 终验瘦身：整理状态目录/迁移与定版命名仍在 Modules（下沉 Core 会形成反向依赖，见 SortBatchNaming 文件头）。
        # 返工线3 只允许“新增”编译项（进程内探测 / 快速模式 / 定版命名 / 状态目录 / 位置迁移）；
        # 终验瘦身再新增：探测阶梯、LUT 五个职责单一文件、位置记录读取、草稿解密/解析三条。
        # 其余字节必须与上面核准的版本修正逐字一致。
        approved_added = [
            '    <Compile Include="Orientation\\InProcessMediaProbe.cs" />\n',
            '    <Compile Include="Orientation\\MediaProbeLadder.cs" />\n',
            '    <Compile Include="Orientation\\SorterService.Fast.cs" />\n',
            '    <Compile Include="Lut\\CubeLut.cs" />\n',
            '    <Compile Include="Lut\\LutPreviewMapper.cs" />\n',
            '    <Compile Include="Lut\\LutDropClassifier.cs" />\n',
            '    <Compile Include="Lut\\LutFrameExtraction.cs" />\n',
            '    <Compile Include="Ingest\\SortRecordReader.cs" />\n',
            '    <Compile Include="Resolve\\DraftTimelineReader.cs" />\n',
            '    <Compile Include="Resolve\\DraftDecryptionService.cs" />\n',
            '    <Compile Include="Resolve\\JianyingDecryptNative.cs" />\n',
            '    <Compile Include="..\\..\\..\\src\\MediaTools.Modules\\Sorter\\SortBatchNaming.cs" Link="Sorter\\SortBatchNaming.cs" />\n',
            '    <Compile Include="..\\..\\..\\src\\MediaTools.Modules\\Sorter\\SorterStatePaths.cs" Link="Sorter\\SorterStatePaths.cs" />\n',
            '    <Compile Include="..\\..\\..\\src\\MediaTools.Modules\\Sorter\\SorterStateMigration.cs" Link="Sorter\\SorterStateMigration.cs" />\n',
        ]
        current_project = (ROOT / services_project).read_text(encoding='utf-8')
        stripped = current_project
        # 两边都先剔除「已核准的新增项」再逐字比对：
        # 已核准项一旦进入某个提交，HEAD 基线里也会出现它，若只从当前文件剔除就永远对不上
        # （63f51a0 之后这条门禁就是因为这个原因必然失败，而不是真的有人乱改工程）。
        # 检查强度不变：允许集合仍是上面那份白名单，其余字节必须与核准基线逐字一致。
        expected_stripped = expected
        for line in approved_added:
            assert line in stripped, 'Services 工程缺少核准的新增编译项：' + line.strip()
            stripped = stripped.replace(line, '', 1)
            expected_stripped = expected_stripped.replace(line, '', 1)
        assert stripped == expected_stripped, 'Services 工程仅允许核准的 FFmpeg ABI 版本修正与整理闭包新增'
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
    # 设置页的六个预设色与彩虹取色器是用户输入数据；业务画刷只从 AccentResources 动态取色。
    preset_colors = {'#0078D4', '#0F7B6C', '#FF6B35', '#8B5CF6', '#E11D48', '#EAB308'}
    preset_names = ('AccentBlueButton', 'AccentTealButton', 'AccentOrangeButton',
                    'AccentVioletButton', 'AccentRoseButton', 'AccentYellowButton')
    swatch_colors = set()
    for name in preset_names:
        button = named(settings, name)
        color = button.get('Tag')
        assert color and button.find('.//' + NS + 'Ellipse').get('Fill') == color, f'预设色板颜色与圆点不一致 {name}'
        swatch_colors.add(color)
    assert swatch_colors == preset_colors, '设置页六个用户预设色缺失或多出'
    picker = named(settings, 'AccentColorPickerButton')
    picker_colors = {node.get('Color') for node in picker.iter() if node.tag == NS + 'GradientStop'}
    assert len([node for node in picker.iter() if node.tag == NS + 'Path']) == 6, '取色器必须为六扇区圆形色轮'
    settings_colors = set(re.findall(r'#[0-9a-fA-F]{6,8}', (APP/'Pages/SettingsPage.xaml').read_text(encoding='utf-8')))
    assert settings_colors == swatch_colors | picker_colors, f'设置页只允许用户预设色和取色器渐变色：{settings_colors - swatch_colors - picker_colors}'
    home_colors = set(re.findall(r'#[0-9a-fA-F]{6,8}', (APP/'Pages/HomePage.xaml').read_text(encoding='utf-8')))
    assert home_colors <= {'#0EA5E9', '#F97316', '#18181B', '#D4D4D8', '#111111'}, f'主页固定强调色：{home_colors}'
    panels = [n for n in settings.iter() if n.get('Style')=='{StaticResource SettingsPanel}']
    assert len(panels)==6, '外观/启动/硬件/工具与工作区/更新/关于六个分组'
    editor = named(settings, 'SettingsEditor')
    editor_stack = next(node for node in editor if node.tag == NS + 'StackPanel')
    headings = [node.get('Text') or node.get(X + 'Name') for node in editor_stack if node.tag == NS + 'TextBlock']
    assert headings == ['外观 · 跟随 Windows 系统主题色', '通用 / 托盘与启动行为', '性能与硬件加速', '外部工具与工作区', '应用更新 · GitHub Releases'], headings
    assert named(settings, 'ToolsHeader').get('Text') == '外部工具与工作区'
    assert named(settings, 'AccentFollowToggle').get('Toggled') == 'OnAccentFollowToggled'
    assert named(settings, 'AccentHexBox').get('Width') == '86'
    assert 'ColorChanged="OnAccentColorPickerChanged"' in (APP/'Pages/SettingsPage.xaml').read_text(encoding='utf-8')
    assert 'GpuAccelerationEnabled' in (APP/'Settings/WinUiSettings.cs').read_text(encoding='utf-8')
    assert 'TextOnAccentFillColorPrimaryBrush' in (APP/'Pages/SorterPage.xaml').read_text(encoding='utf-8')
    timeline_page = ET.parse(APP / 'Pages/TimelinePage.xaml').getroot()
    timeline_text = (APP / 'Pages/TimelinePage.xaml').read_text(encoding='utf-8')
    timeline_code = (APP / 'Pages/TimelinePage.Studio.cs').read_text(encoding='utf-8')
    assert '03 · JIANYING → RESOLVE' in timeline_text
    assert named(timeline_page, 'TimelineBoard').tag == '{using:Microsoft.Graphics.Canvas.UI.Xaml}CanvasControl'
    assert named(timeline_page, 'FooterGrid').get('Grid.Row') == '1'
    assert 'Waveform' in timeline_code and '_timeline.Flags' in timeline_code and 'OnTimelinePressed' in timeline_text
    boss_text = (APP / 'Pages/BossKeyPage.xaml').read_text(encoding='utf-8')
    boss_code = (APP / 'Pages/BossKeyPage.xaml.cs').read_text(encoding='utf-8')
    assert 'x:Name="CapsPanel" Orientation="Horizontal"' in boss_text and 'Spacing="12"' in boss_text
    assert 'VariableSizedWrapGrid x:Name="CapsPanel"' not in boss_text
    assert 'Margin = new Thickness(10, 8, 0, 0)' in boss_code and 'VerticalAlignment = VerticalAlignment.Top' in boss_code
    assert 'args.Handled = true;' in boss_code[boss_code.index('private async void OnPreviewKeyDown'):]
    assert 'Glyph="&#xE946;"' not in boss_text
    lut_text = (APP / 'Pages/LutSplitPage.xaml').read_text(encoding='utf-8')
    lut_code = (APP / 'Pages/LutSplitPage.Studio.cs').read_text(encoding='utf-8')
    assert '04 · LUT SPLIT · NEW' in lut_text and 'LutHeaderGridSize' in lut_text
    assert 'Visibility=wipe && HasReference' in lut_code.replace(' ', '') or 'Visibility=wipe&&HasReference' in lut_code.replace(' ', '')
    assert 'PreviewStatusBar' in lut_text and 'Visibility="Collapsed"' in lut_text[lut_text.index('PreviewStatusBar')-120:lut_text.index('PreviewStatusBar')+180]
    assert '导出当前' in lut_text and '导出全部 4 份' in lut_text
    sorter_text = (APP / 'Pages/SorterPage.xaml').read_text(encoding='utf-8')
    ingest_text = (APP / 'Pages/IngestPage.xaml').read_text(encoding='utf-8')
    assert '仅改副本文件头，0 损耗，打开即正' in sorter_text and 'FontIcon Glyph="&#xE8A5;"' in sorter_text
    assert '自动按日期建夹 · 原名平铺不覆盖' in ingest_text and 'TextTrimming="CharacterEllipsis" />' not in ingest_text[ingest_text.index('自动按日期建夹'):ingest_text.index('自动按日期建夹')+150]
    shell_text = (APP / 'MainWindow.xaml').read_text(encoding='utf-8')
    assert 'CommandQuery' in shell_text and 'Text="ESC"' in shell_text and 'Glyph="&#xE721;"' in shell_text
    command_code = (APP / 'MainWindow.Commands.cs').read_text(encoding='utf-8')
    assert 'IsEditing(FocusManager.GetFocusedElement(ShellRoot.XamlRoot) as DependencyObject)' in command_code
    assert "args.Key >= VirtualKey.Number1 && args.Key <= VirtualKey.Number7" in command_code
    assert not any(n.tag==NS+'ComboBox' for n in settings.iter()), '更新通道仍为下拉框'
    preview=next(n for n in settings.iter() if n.get(X+'Key')=='ThemePreview')
    assert preview.find('.//'+NS+'ControlTemplate') is not None
    assert not any(n.tag==NS+'Ellipse' for n in preview.iter()), '主题预览不得恢复原生单选圆圈'
    for toggle in (n for n in settings.iter() if n.tag==NS+'ToggleSwitch'):
        assert toggle.get('OnContent')==toggle.get('OffContent')=='' and toggle.get('MinWidth')=='0'
    motion=(APP/'MainWindow.Visuals.cs').read_text(encoding='utf-8')
    home_cs=(APP/'Pages/HomePage.xaml.cs').read_text(encoding='utf-8')
    # 返工线1 把整页入场从 450ms/10px 收到 220ms/6px（切页闪烁根治：页面底即时可见，只让内容块轻入场）；
    # 350ms 扫亮与 1200ms 呼吸仍按原型保留。
    assert 'int duration = 220' in motion and 'FromMilliseconds(350)' in motion and 'FromMilliseconds(1200)' in motion
    assert 'StudioMotion.Reveal(Workflow, 40)' in home_cs and 'StudioMotion.Reveal(Bento, 80)' in home_cs
    assert 'TimeSpan.FromMilliseconds(40)' in home_cs and 'now.Millisecond / 40' in home_cs
    assert 'new(2,-2,0)' in home_cs and 'StudioMotion.DoubleTrack(value, 600, cssEase: false)' in home_cs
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
    for project in ('MediaTools.Windows',):
        path = ROOT / 'winui/src' / project / (project + '.csproj')
        for node in ET.parse(path).findall('./ItemGroup/Compile'):
            sources.add((path.parent / node.attrib['Include'].replace('\\', '/')).resolve())
    sources.update((APP / 'Settings').glob('*.cs'))
    sources.update((APP / 'Ingest').glob('*.cs'))
    sources.update(APP / 'Pages' / name for name in ('SorterPageSupport.cs', 'TimelinePageSupport.cs'))
    # 阶段2在显式 Services 闭包加入 DPAPI；独立 csc 与正式工程使用同一个固定 NuGet 依赖。
    protected_data = Path(os.environ.get('NUGET_PACKAGES', str(Path.home() / '.nuget/packages'))) / 'system.security.cryptography.protecteddata/10.0.0/lib/net10.0/System.Security.Cryptography.ProtectedData.dll'
    assert protected_data.is_file(), '请先按原命令构建，以还原正式项目的 DPAPI 依赖'
    services_output = ROOT / 'winui/src/MediaTools.Services/bin/x64/Debug/net10.0'
    services_assembly = services_output / 'MediaTools.Services.dll'
    assert services_assembly.is_file(), '请先按原命令构建，以生成正式 MediaTools.Services 输出'
    shared_assembly = ROOT / 'winui/src/MediaTools.Shared/bin/x64/Debug/net10.0/MediaTools.Shared.dll'
    assert shared_assembly.is_file(), '请先按原命令构建，以生成正式 MediaTools.Shared 输出'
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
        options += [f'-reference:"{p}"' for p in (services_assembly, shared_assembly)]
        options += [f'-reference:"{protected_data}"']
        options += [f'"{p}"' for p in sorted(selected)]
        options += [f'"{ROOT / "winui/tests" / (name + ".cs")}"']
        (folder / 'compile.rsp').write_text('\n'.join(options), encoding='utf-8')
        results.append(run('csc-' + name, [dotnet, csc, '-noconfig', '@' + str(folder / 'compile.rsp')]))
        if results[-1]['exit_code']:
            continue
        shutil.copyfile(protected_data, folder / protected_data.name)
        shutil.copyfile(services_assembly, folder / services_assembly.name)
        shutil.copyfile(shared_assembly, folder / shared_assembly.name)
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
