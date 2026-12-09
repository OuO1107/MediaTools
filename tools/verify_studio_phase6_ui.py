"""阶段6虚拟屏真实取证。只允许最小化定位，其余操作全部交给Cua后台模式。"""
import argparse
import ctypes
from ctypes import wintypes as w
from datetime import datetime, timezone, timedelta
import json
import hashlib
import struct
import os
from pathlib import Path
import subprocess
import time

import verify_studio_phase2_ui as base
from studio_virtual_display import virtual_display, restore_on_virtual_screen

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-phase6'
FINAL = OUT / 'ui-final'
RAW = OUT / 'ui-raw'
USER = ctypes.windll.user32


def stamp():
    return datetime.now().astimezone().isoformat(timespec='seconds')


def desktop_state():
    point = w.POINT()
    USER.GetCursorPos(ctypes.byref(point))
    return {'foreground': USER.GetForegroundWindow(), 'cursor': [point.x, point.y]}


class VirtualUI(base.UI):
    def __init__(self, pid, hwnd):
        base.OUT = RAW
        RAW.mkdir(parents=True, exist_ok=True)
        FINAL.mkdir(parents=True, exist_ok=True)
        super().__init__(pid, hwnd)
        self.scope['session'] = 'studio-phase6'
        self.display = virtual_display()
        self.sequence = len(list(RAW.glob('*.json')))
        self.geometry()
        USER.GetWindowLongPtrW.restype = ctypes.c_ssize_t
        USER.GetWindowLongPtrW.argtypes = [w.HWND, ctypes.c_int]
        USER.SetWindowLongPtrW.restype = ctypes.c_ssize_t
        USER.SetWindowLongPtrW.argtypes = [w.HWND, ctypes.c_int, ctypes.c_ssize_t]
        style = USER.GetWindowLongPtrW(w.HWND(hwnd), -20)
        USER.SetWindowLongPtrW(w.HWND(hwnd), -20, style | 0x08000000)
        assert USER.GetWindowLongPtrW(w.HWND(hwnd), -20) & 0x08000000, '测试窗口 WS_EX_NOACTIVATE 未生效'
        (RAW / 'background-window-guard.json').write_text(json.dumps({
            'at': stamp(), 'pid': pid, 'hwnd': hwnd, 'original_exstyle': style,
            'verified_exstyle': USER.GetWindowLongPtrW(w.HWND(hwnd), -20),
            'scope': '仅已核验位于 VDD 的测试窗口生命周期，禁止窗口激活'}, ensure_ascii=False, indent=2), encoding='utf-8')

    def call(self, label, method, **kwargs):
        if method in {'click', 'hotkey', 'press_key', 'type_text', 'scroll', 'drag'}:
            assert kwargs.get('delivery_mode', 'background') == 'background', '验收禁止前台输入回退'
            kwargs['delivery_mode'] = 'background'
        before = desktop_state()
        result = super().call(label, method, **kwargs)
        after = desktop_state()
        proof = {'at': stamp(), 'method': method, 'before': before, 'after': after,
                 'foreground_unchanged': before['foreground'] == after['foreground'],
                 'cursor_unchanged': before['cursor'] == after['cursor'],
                 'test_window_is_foreground': after['foreground'] == self.hwnd,
                 'observation': '前后桌面快照只记录变化，不将并发外部输入归因为驱动操作。'}
        (RAW / f'{self.sequence:03}-{label}-proof.json').write_text(json.dumps(proof, indent=2), encoding='utf-8')
        assert not proof['test_window_is_foreground'], '测试窗口成为前台，停止取证'
        return result

    def scroll(self, name, direction='down', amount=1):
        state = self.state(name + '-before')
        scrollbar = next(item for item in state['elements'] if item.get('role') == 'ScrollBar')
        self.call(name, 'set_value', element_token=scrollbar['element_token'], value='100' if direction == 'down' else '0')
        return self.state(name + '-after')

    def resize_virtual(self, width, height=780):
        left, top, _, _ = self.display['work']
        client = w.RECT()
        assert USER.GetClientRect(w.HWND(self.hwnd), ctypes.byref(client))
        bounds = w.RECT()
        assert ctypes.windll.dwmapi.DwmGetWindowAttribute(w.HWND(self.hwnd), 9, ctypes.byref(bounds), ctypes.sizeof(bounds)) == 0
        extra_w = bounds.right - bounds.left - client.right
        extra_h = bounds.bottom - bounds.top - client.bottom
        self.call('resize-' + str(width), 'set_window_frame', x=left + 60, y=top + 60,
                  width=round(width * self.scale) + extra_w, height=round(height * self.scale) + extra_h)
        geometry = self.geometry()
        assert geometry['client_dip'] == [width, height], geometry

    def geometry(self):
        self.display = virtual_display()
        rect = w.RECT()
        assert USER.GetWindowRect(w.HWND(self.hwnd), ctypes.byref(rect))
        left, top, right, bottom = self.display['work']
        assert left <= rect.left < rect.right <= right and top <= rect.top < rect.bottom <= bottom
        dpi = USER.GetDpiForWindow(w.HWND(self.hwnd))
        client = w.RECT()
        assert USER.GetClientRect(w.HWND(self.hwnd), ctypes.byref(client))
        return {'display_name': self.display['name'], 'display': self.display,
                'physical_rect': [rect.left, rect.top, rect.right, rect.bottom],
                'logical_rect': [round(v * 96 / dpi, 3) for v in (rect.left, rect.top, rect.right, rect.bottom)],
                'logical_size': [round((rect.right-rect.left)*96/dpi, 3), round((rect.bottom-rect.top)*96/dpi, 3)],
                'client_physical_size': [client.right, client.bottom],
                'client_dip': [round(client.right*96/dpi, 3), round(client.bottom*96/dpi, 3)],
                'dpi': dpi, 'control_method': 'Cua Driver', 'delivery_mode': 'background'}

    def capture(self, name):
        time.sleep(1)
        geometry = self.geometry()
        state = self.call(name, 'get_window_state', tree_format='both', max_elements=750, timeout_ms=5000, max_image_dimension=0,
                          screenshot_out_file=str(FINAL / (name + '.png')))
        if name.endswith('-lut'):
            assert 'id=NavLut selected=true' in state['tree_markdown'] and 'Text "分离 LUT"' in state['tree_markdown'], 'LUT 截图必须显示真实分离页面与面包屑'
        (FINAL / (name + '.json')).write_text(json.dumps(state, ensure_ascii=False, indent=2), encoding='utf-8')
        path = FINAL / 'manifest.json'
        report = json.loads(path.read_text(encoding='utf-8-sig')) if path.exists() else {'at': stamp(), 'captures': []}
        report['captures'] = [r for r in report['captures'] if r['file'] != name + '.png']
        report['captures'].append({'file': name + '.png', 'at': stamp(), **geometry,
                                   'pid': self.pid, 'window_id': self.hwnd,
                                   'screenshot_size': [state.get('screenshot_width'), state.get('screenshot_height')]})
        path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        print('CAPTURE ' + name, flush=True)
        return state


def launch(native=False):
    OUT.mkdir(parents=True, exist_ok=True)
    previous = OUT / 'launch-placement.json'
    if previous.exists():
        archive = OUT / 'launch-history'
        archive.mkdir(exist_ok=True)
        old = json.loads(previous.read_text(encoding='utf-8-sig'))
        (archive / (str(old['pid']) + '.json')).write_text(json.dumps(old, ensure_ascii=False, indent=2), encoding='utf-8')
    ctypes.windll.user32.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
    display = virtual_display()
    executable = ROOT / 'winui/src/MediaTools.WinUI/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe'
    before = desktop_state()
    left, top, _, _ = display['work']
    initial_rect = f'{left + 60},{top + 60},1770,1200'
    payload = {'path': str(executable), 'additional_arguments': ['--studio-initial-rect=' + initial_rect],
               'start_minimized': False, 'session': 'studio-phase6'}
    if native:
        environment = os.environ | {'MEDIATOOLS_INITIAL_RECT': initial_rect,
            'MEDIATOOLS_DIAGNOSTICS_DIRECTORY': str(ROOT / '.git/studio-final/startup')}
        command = f"$testApp = Start-Process -FilePath '{executable}' -WindowStyle Minimized -PassThru; @{{pid=$testApp.Id}} | ConvertTo-Json -Compress"
        result = subprocess.run([r'C:\Program Files\PowerShell\7\pwsh.exe', '-NoProfile', '-Command', command],
                                env=environment, capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW, timeout=30)
    else:
        result = subprocess.run([os.environ['COMSPEC'], '/d', '/c', str(base.DRIVER), 'call', 'launch_app'],
                                input=json.dumps(payload).encode(), capture_output=True,
                                creationflags=subprocess.CREATE_NO_WINDOW, timeout=30)
    (OUT / ('launch-native.json' if native else 'launch-via-cua.json')).write_bytes(result.stdout)
    response = json.loads(result.stdout.decode('utf-8-sig'))
    assert result.returncode == 0 and 'pid' in response, response
    pid = response['pid']
    hwnd = 0
    until = time.monotonic() + 40
    callback_type = ctypes.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)
    def callback(handle, data):
        nonlocal hwnd
        actual = w.DWORD()
        USER.GetWindowThreadProcessId(handle, ctypes.byref(actual))
        if actual.value == pid and (USER.IsIconic(handle) if native else USER.IsWindowVisible(handle)):
            hwnd = handle
            return False
        return True
    while not hwnd and time.monotonic() < until:
        USER.EnumWindows(callback_type(callback), 0)
        if not hwnd:
            time.sleep(.01)
    assert hwnd, f'未找到测试窗口 pid={pid}'
    proof = restore_on_virtual_screen(hwnd) if native else {'display': display, 'method': 'Cua launch_app + app initial rect before show'}
    proof.update({'at': stamp(), 'pid': pid, 'hwnd': hwnd, 'executable': str(executable),
                  'launch': 'approved Start-Process Minimized + MEDIATOOLS_INITIAL_RECT' if native else 'Cua Driver launch_app initial-rect',
                  'before': before, 'after': desktop_state(), 'display_name': display['name'],
                  'initial_rect_before_show': initial_rect})
    (OUT / 'launch-placement.json').write_text(json.dumps(proof, ensure_ascii=False, indent=2), encoding='utf-8')
    assert proof['after']['foreground'] != hwnd, '启动后测试窗口成为前台'
    print(json.dumps({'pid': pid, 'window_id': hwnd}), flush=True)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--case', choices=['launch', 'launch-native', 'matrix', 'lut-matrix', 'final', 'dialogs', 'boss-picker', 'narrow', 'audit', 'state', 'close'], required=True)
    args = parser.parse_args()
    if args.case == 'audit':
        path = FINAL / 'manifest.json'
        report = json.loads(path.read_text(encoding='utf-8-sig'))
        expected = {f'dark-1180-{page}.png' for page in ('home', 'ingest', 'sorter', 'resolve', 'lut', 'boss', 'settings')}
        expected |= {f'light-1180-{page}.png' for page in ('home', 'ingest', 'sorter', 'resolve', 'lut', 'boss', 'settings')}
        expected |= {'dark-1180-settings-custom-yellow.png', 'dark-1180-ctrlk.png',
                     'dark-760-home.png', 'dark-640-home.png'}
        captures = report['captures']
        assert {c['file'] for c in captures} == expected and len(captures) == 18
        for capture in captures:
            assert capture['display_name'] == 'VDD by MTT'
            assert capture['control_method'] == 'Cua Driver' and capture['delivery_mode'] == 'background'
            assert capture['client_dip'] == [int(capture['file'].split('-')[1]), 780]
            left, top, right, bottom = capture['physical_rect']
            wl, wt, wr, wb = capture['display']['work']
            assert wl <= left < right <= wr and wt <= top < bottom <= wb
            image = (FINAL / capture['file']).read_bytes()
            assert image[:8] == b'\x89PNG\r\n\x1a\n'
            assert list(struct.unpack('>II', image[16:24])) == capture['screenshot_size']
            capture['sha256'] = hashlib.sha256(image).hexdigest()
        report['audit'] = {'at': stamp(), 'result': 'PASS', 'count': len(captures),
                           'checks': '18张原生PNG、精确DIP尺寸、VDD工作区边界、Cua后台、PNG尺寸、SHA256'}
        path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        print('PASS 18/18 截图与坐标尺寸审计')
        return
    if args.case in ('launch', 'launch-native'):
        launch(native=args.case == 'launch-native')
        return
    data = json.loads((OUT / 'launch-placement.json').read_text(encoding='utf-8-sig'))
    ui = VirtualUI(data['pid'], data['hwnd'])
    if args.case in ('matrix', 'lut-matrix'):
        ui.resize_virtual(1180)
        for theme in ('Dark', 'Light'):
            ui.navigate('Settings', theme + '-settings')
            ui.click(theme + '-theme', element_id='Theme' + theme)
            for page, name in [('Home', 'home'), ('Ingest', 'ingest'), ('Sorter', 'sorter'),
                               ('Timeline', 'resolve'), ('Lut', 'lut'), ('BossKey', 'boss'), ('Settings', 'settings')]:
                if args.case == 'lut-matrix' and page != 'Lut':
                    continue
                ui.navigate(page, theme + '-' + name)
                ui.capture(theme.lower() + '-1180-' + name)
    elif args.case == 'final':
        ui.resize_virtual(1180)
        pages = [('Home', 'home'), ('Ingest', 'ingest'), ('Sorter', 'sorter'),
                 ('Timeline', 'resolve'), ('Lut', 'lut'), ('BossKey', 'boss'), ('Settings', 'settings')]
        for theme, selected_pages in (('Dark', pages), ('Light', pages)):
            ui.navigate('Settings', theme.lower() + '-settings-theme')
            ui.click(theme.lower() + '-settings-theme-select', element_id='Theme' + theme)
            for page, name in selected_pages:
                ui.navigate(page, theme.lower() + '-' + name)
                ui.capture(theme.lower() + '-1180-' + name)

        ui.resize_virtual(1180)
        ui.navigate('Settings', 'custom-yellow-settings')
        ui.click('custom-yellow-dark-theme', element_id='ThemeDark')
        ui.click('custom-yellow-follow-off', element_id='AccentFollowToggle')
        ui.click('custom-yellow-select', element_id='AccentYellowButton')
        yellow_state = ui.capture('dark-1180-settings-custom-yellow')
        assert 'AccentContrastPreview' not in yellow_state['tree_markdown'], '设置页仍含网页没有的 Aa 对比方块'
        assert 'AccentColorPickerButton' in yellow_state['tree_markdown'], '设置页缺少彩虹取色器'
        ui.click('custom-yellow-restore-follow', element_id='AccentFollowToggle')

        ui.navigate('Home', 'ctrlk-home')
        ui.call('ctrlk', 'hotkey', keys=['ctrl', 'k'], delivery_mode='background')
        state = ui.capture('dark-1180-ctrlk')
        assert 'StudioCommandQuery' in state['tree_markdown']
        ui.click('ctrlk-close', label='概览', role='ListItem')

        ui.resize_virtual(760)
        ui.navigate('Home', 'narrow-760-home')
        ui.capture('dark-760-home')
        ui.resize_virtual(640)
        ui.navigate('Home', 'narrow-640-home')
        ui.capture('dark-640-home')

        expected_files = {f'dark-1180-{name}.png' for name in ('home', 'ingest', 'sorter', 'resolve', 'lut', 'boss', 'settings')}
        expected_files |= {f'light-1180-{name}.png' for name in ('home', 'ingest', 'sorter', 'resolve', 'lut', 'boss', 'settings')}
        expected_files |= {'dark-1180-settings-custom-yellow.png', 'dark-1180-ctrlk.png', 'dark-760-home.png', 'dark-640-home.png'}
        manifest = FINAL / 'manifest.json'
        report = json.loads(manifest.read_text(encoding='utf-8-sig'))
        report['captures'] = [capture for capture in report['captures'] if capture['file'] in expected_files]
        report['captures'].sort(key=lambda capture: capture['file'])
        report.pop('audit', None)
        report['at'] = stamp()
        manifest.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    elif args.case == 'dialogs':
        ui.resize_virtual(1180)
        ui.navigate('Settings', 'dialog-settings')
        ui.click('dialog-dark', element_id='ThemeDark')
        ui.navigate('Home', 'dialog-home')
        ui.call('ctrlk', 'hotkey', keys=['ctrl', 'k'], delivery_mode='background')
        state = ui.capture('dark-1180-ctrlk')
        assert 'StudioCommandQuery' in state['tree_markdown']
        # 点击真实页面命令关闭面板，后台不发送系统键盘输入。
        ui.click('command-home-close', label='概览', role='ListItem')
    elif args.case == 'boss-picker':
        # 仅在主人确认本机不弹 UAC 并明确放行后执行。
        ui.resize_virtual(1180)
        ui.navigate('BossKey', 'picker-boss')
        ui.click('picker-start', element_id='StartButton')
        deadline = time.monotonic() + 25
        while True:
            state = ui.state('picker-agent-ready')
            if ui.element(state, element_id='ChooseWindowButton').get('enabled'):
                break
            assert time.monotonic() < deadline, '守护启动后多选按钮未启用'
        try:
            ui.click('picker-open', element_id='ChooseWindowButton')
            state = ui.capture('dark-1180-boss-picker')
            assert 'WindowPickerList' in state['tree_markdown'], '未显示真实多选弹窗'
            ui.click('picker-complete', label='完成', role='Button')
        finally:
            ui.click('picker-stop-restore', element_id='StopButton')
        path = FINAL / 'manifest.json'
        report = json.loads(path.read_text(encoding='utf-8-sig'))
        report.pop('deferred', None)
        report['boss_picker'] = {'at': stamp(), 'real_agent_started': True, 'stop_and_restore_clicked': True,
                                'authorization': '主人确认本机已关闭UAC提示后明确放行'}
        path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    elif args.case == 'narrow':
        ui.resize_virtual(760)
        ui.navigate('Home', 'narrow-760-home')
        ui.capture('dark-760-home')
        ui.resize_virtual(640)
        ui.navigate('Home', 'narrow-640-home')
        ui.capture('dark-640-home')
        ui.navigate('Settings', 'narrow-640-settings')
        ui.capture('dark-640-settings')
    elif args.case == 'close':
        state = ui.state('close-before')
        item = ui.element(state, element_id='Close')
        ui.call('close-window', 'click', element_token=item['element_token'])
        time.sleep(1)
        if data['launch'].startswith('approved Start-Process'):
            # 协调员批准只关闭本次原生启动实例；PID 与映像路径同时核验。
            expected = data['executable'].replace("'", "''")
            command = f"$testApp = Get-Process -Id {ui.pid} -ErrorAction SilentlyContinue; if ($testApp) {{ $actual = $testApp.Path; if ($actual -ne '{expected}') {{ throw '测试PID映像路径不匹配' }}; Stop-Process -Id {ui.pid} -ErrorAction Stop; @{{pid={ui.pid};path=$actual;method='approved verified PID and path';stopped=$true}} | ConvertTo-Json -Compress }} else {{ @{{pid={ui.pid};already_exited=$true}} | ConvertTo-Json -Compress }}"
            result = subprocess.run([r'C:\Program Files\PowerShell\7\pwsh.exe', '-NoProfile', '-Command', command],
                capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW, timeout=30)
        else:
            result = subprocess.run([os.environ['COMSPEC'], '/d', '/c', str(base.DRIVER), 'call', 'kill_app'],
                input=json.dumps({'pid': ui.pid, 'session': 'studio-phase6'}).encode(), capture_output=True,
                creationflags=subprocess.CREATE_NO_WINDOW, timeout=30)
        (OUT / 'close-result.json').write_bytes(result.stdout)
        print(json.dumps({'exit_code': result.returncode, 'response': result.stdout.decode('utf-8')}, ensure_ascii=True))
        assert result.returncode == 0 and 'refused' not in result.stdout.decode('utf-8'), 'Cua未能退出进程'
    else:
        print(ui.state('manual-state')['tree_markdown'])


if __name__ == '__main__':
    main()
