"""用已安装 Cua 实跑阶段2页面；原始状态和截图仅放本项目 .git。"""
import argparse
import ctypes
from datetime import datetime
import json
import os
from pathlib import Path
import re
import subprocess
import time

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-phase2/ui'
DRIVER = Path(r'D:\muse\cua-driver\cua-driver.cmd')


class UI:
    def __init__(self, pid, window_id):
        self.scope = {'pid': pid, 'window_id': window_id, 'session': 'studio-phase2'}
        self.pid, self.hwnd = pid, window_id
        self.sequence = 0
        ctypes.windll.user32.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
        self.scale = ctypes.windll.user32.GetDpiForWindow(ctypes.c_void_p(window_id)) / 96

    def call(self, label, method, **kwargs):
        self.sequence += 1
        result = subprocess.run([os.environ.get('COMSPEC', r'C:\Windows\System32\cmd.exe'), '/d', '/c',
                                 str(DRIVER), 'call', method],
                                input=json.dumps(self.scope | kwargs).encode('utf-8'),
                                capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW, timeout=30)
        text = result.stdout.decode('utf-8-sig')
        path = OUT / f'{self.sequence:03}-{label}.json'
        path.write_text(text, encoding='utf-8')
        assert result.returncode == 0, (method, text, result.stderr.decode('utf-8', errors='replace'))
        data = json.loads(text)
        assert 'error' not in data, data
        return data

    def state(self, label):
        time.sleep(.4)
        return self.call(label, 'get_window_state', tree_format='both', max_elements=600, timeout_ms=5000,
                         screenshot_out_file=str(OUT / (label + '.png')))

    @staticmethod
    def element(state, element_id=None, label=None, role=None):
        if element_id:
            match = re.search(r'\[(\d+)\][^\n]*\[id=' + re.escape(element_id) + r'(?:\s|\])', state['tree_markdown'])
            assert match, '找不到控件：' + element_id
            return next(item for item in state['elements'] if item['element_index'] == int(match[1]))
        return next(item for item in state['elements'] if item.get('label') == label and (not role or item['role'] == role))

    def click(self, name, element_id=None, label=None, role=None):
        state = self.state(name + '-before')
        item = self.element(state, element_id, label, role)
        self.call(name + '-action', 'click', element_token=item['element_token'])
        return self.state(name)

    def resize(self, name, width, height=800):
        self.call(name + '-resize', 'set_window_frame', x=120, y=80,
                  width=round(width * self.scale), height=round(height * self.scale))
        return self.state(name)

    def navigate(self, page, label):
        state = self.state(label + '-navigation')
        try:
            item = self.element(state, element_id='Nav' + page)
        except AssertionError:
            self.click(label + '-drawer', label='切换导航', role='Button')
            return self.click(label, label={'Home': '概览', 'Settings': '设置'}[page], role='Button')
        self.call(label + '-action', 'click', element_token=item['element_token'])
        return self.state(label)

    def scroll(self, name, direction='down', amount=1):
        before = self.state(name + '-before')
        self.call(name + '-background', 'scroll', direction=direction, by='page', amount=amount)
        after = self.state(name + '-background-after')
        # WinUI ScrollViewer 可能不消费 WM_VSCROLL；记录验证过的 no-op 后才前台发滚轮。
        def positions(state):
            return [(x['element_index'], x.get('frame', {}).get('y')) for x in state['elements'] if x['role'] == 'Text'][4:]
        if positions(before) == positions(after):
            self.call(name + '-foreground', 'scroll', direction=direction, by='page', amount=amount,
                      delivery_mode='foreground', x=after['screenshot_width'] * .7, y=after['screenshot_height'] * .65)
        return self.state(name)


def matrix(ui):
    rows = []
    for theme in ('Light', 'Dark'):
        ui.resize(theme + '-theme-size', 1180)
        ui.navigate('Settings', theme + '-theme-settings')
        ui.click(theme + '-theme-selected', element_id='Theme' + theme)
        for width in (1180, 760, 640):
            prefix = f'{theme.lower()}-{width}'
            ui.resize(prefix + '-size', width)
            home = ui.navigate('Home', prefix + '-home')
            if width != 1180:
                ui.scroll(prefix + '-home-top', direction='up', amount=8)
                home = ui.state(prefix + '-home')
            assert 'id=SorterTile' in home['tree_markdown'] and 'id=BossTile' in home['tree_markdown']
            if width != 1180:
                ui.scroll(prefix + '-home-lower', amount=2)
            settings = ui.navigate('Settings', prefix + '-settings')
            assert 'id=ThemeLight' in settings['tree_markdown']
            ui.scroll(prefix + '-settings-tools')
            ui.scroll(prefix + '-settings-updates')
            ui.scroll(prefix + '-settings-about', amount=3)
            rows.append({'theme': theme, 'window_dip_requested': width,
                         'dpi_scale': ui.scale, 'home': str(OUT / (prefix + '-home.png')),
                         'settings': str(OUT / (prefix + '-settings.png'))})
    # 增测 Medium，明确三档页面布局都实际呈现过。
    ui.resize('medium-900-size', 900)
    ui.navigate('Home', 'medium-900-home')
    (OUT / 'matrix-results.json').write_text(json.dumps({'at': datetime.now().astimezone().isoformat(),
        'result': 'captured-awaiting-visual-review', 'cases': rows}, ensure_ascii=False, indent=2), encoding='utf-8')
    print('三宽双主题已截图，另含900宽 Medium；等待亲看截图。')


def interactions(ui, settings_file):
    path = Path(settings_file).resolve(strict=True)
    assert path.name == 'settings.json' and path.parent.name == 'MediaTools.WinUI'
    ui.resize('settings-save-size', 1180)
    ui.navigate('Settings', 'settings-save-page')
    ui.click('settings-save-light', element_id='ThemeLight')
    time.sleep(1)
    before = path.read_bytes()
    assert json.loads(before)['ThemeMode'] == 'Light'
    kernel = ctypes.windll.kernel32
    kernel.CreateFileW.restype = ctypes.c_void_p
    handle = kernel.CreateFileW(str(path), 0x80000000, 1, None, 3, 0, None)
    assert handle != ctypes.c_void_p(-1).value
    try:
        state = ui.click('settings-save-failed', element_id='ThemeDark')
        assert ui.element(state, element_id='ThemeLight').get('selected') is True, '主题未回退'
        assert '更改未保存，已恢复上次设置' in state['tree_markdown'], '缺少真实错误反馈'
        assert path.read_bytes() == before, '保存失败改写原文件'
    finally:
        kernel.CloseHandle(ctypes.c_void_p(handle))
    time.sleep(3)
    ui.state('settings-save-toast-dismissed')
    ui.click('real-public-check', element_id='CheckUpdateButton')
    deadline = time.monotonic() + 30
    while True:
        state = ui.state('real-public-check-result')
        check = ui.element(state, element_id='CheckUpdateButton')
        if check.get('enabled'):
            break
        assert time.monotonic() < deadline, '真实更新检查超时'
    outcome = ui.element(state, element_id='UpdateStateText')['label']
    ui.scroll('token-bottom', amount=6)
    state = ui.state('token-collapsed')
    token = ui.element(state, element_id='TokenExpander')
    ui.call('token-expand', 'click', element_token=token['element_token'], action='expand')
    state = ui.state('token-expanded')
    assert 'id=TokenStatus' in state['tree_markdown']
    ui.scroll('token-expanded-bottom', amount=2)
    ui.navigate('Settings', 'settings-restore-page')
    ui.click('settings-restore-system', element_id='ThemeSystem')
    ui.navigate('Home', 'finished-home')
    (OUT / 'interaction-results.json').write_text(json.dumps({'at': datetime.now().astimezone().isoformat(),
        'result': 'PASS', 'save_failure_reverted': True, 'original_file_unchanged': True,
        'real_public_check': outcome, 'theme_restored': 'System'}, ensure_ascii=False, indent=2), encoding='utf-8')
    print('PASS 设置保存失败回退、原文件字节不变、真实公开检查和PAT折叠区。')


def navigation(ui):
    ui.resize('quick-navigation-size', 1180)
    ui.navigate('Home', 'quick-navigation-home')
    ui.scroll('quick-navigation-top', direction='up', amount=8)
    checked = []
    for control, title in (('FlowIngest', '收卡台'), ('FlowSorter', '素材整理'),
                           ('FlowTimeline', '时间线转换'), ('FlowLut', '分离 LUT'),
                           ('SorterTile', '素材整理'), ('IngestTile', '收卡台'),
                           ('LutTile', '分离 LUT'), ('DraftTile', '时间线转换'), ('BossTile', '老板键')):
        state = ui.click('quick-' + control, element_id=control)
        assert ui.element(state, element_id='BreadcrumbText')['label'] == title, '快捷导航目标不符：' + control
        checked.append({'control': control, 'destination': title, 'result': 'PASS'})
        ui.navigate('Home', 'quick-' + control + '-return')
    (OUT / 'navigation-results.json').write_text(json.dumps({'at': datetime.now().astimezone().isoformat(),
        'result': 'PASS', 'cases': checked}, ensure_ascii=False, indent=2), encoding='utf-8')
    print('PASS 四个工作流入口与五张卡片均导航到真实页面。')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--pid', type=int, required=True)
    parser.add_argument('--window-id', type=int, required=True)
    parser.add_argument('--case', choices=('matrix', 'interactions', 'navigation', 'state'), default='matrix')
    parser.add_argument('--settings-file')
    parser.add_argument('--evidence-root', type=Path)
    args = parser.parse_args()
    global OUT
    if args.evidence_root:
        OUT = args.evidence_root.resolve()
        assert OUT.is_relative_to(ROOT / '.git/studio-phase2'), '证据必须在本阶段目录内'
    OUT.mkdir(parents=True, exist_ok=True)
    ui = UI(args.pid, args.window_id)
    if args.case == 'matrix':
        matrix(ui)
    elif args.case == 'interactions':
        assert args.settings_file
        interactions(ui, args.settings_file)
    elif args.case == 'navigation':
        navigation(ui)
    else:
        print(ui.state('manual-state')['tree_markdown'])


if __name__ == '__main__':
    main()
