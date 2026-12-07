"""针对指定进程实跑外壳；截图与原始 UIA 状态仅存本项目 .git。需交互桌面。"""
import argparse
import ctypes as c
from datetime import datetime
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-phase1/ui'
ORCA = os.environ.get('ORCA_CLI_COMMAND') or shutil.which('orca')
OUT.mkdir(parents=True, exist_ok=True)


def call(label, *args):
    process = subprocess.run([ORCA, 'computer', *map(str, args), '--json'],
                             capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW)
    data = json.loads(process.stdout.decode('utf-8-sig'))
    (OUT / (label + '.json')).write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding='utf-8')
    assert data.get('ok'), data.get('error')
    path = (data.get('result', {}).get('screenshot') or {}).get('path')
    if path:
        shutil.copyfile(path, OUT / (label + '.png'))
    return data['result']


class UI:
    def __init__(self, pid):
        self.app = 'pid:' + str(pid)
        self.pid = pid

    def state(self, label):
        return call(label, 'get-app-state', '--app', self.app)

    def click(self, label, name, role='按钮'):
        state = self.state(label + '-before')
        tree = state['snapshot']['treeText']
        matches = re.findall(r'^\s*(\d+) ' + role + ' ' + re.escape(name) + r'(?:,.*)?$', tree, re.M)
        assert matches, '找不到控件：' + name + '\n' + tree
        call(label + '-action', 'click', '--app', self.app, '--element-index', matches[0])
        return self.state(label)

    def key(self, label, key, chord=False):
        call(label + '-key', 'hotkey' if chord else 'press-key', '--app', self.app,
             '--key', key, '--restore-window')
        return self.state(label)

    def query(self, label, text):
        tree = self.state(label + '-before')['snapshot']['treeText']
        match = re.search(r'^\s*(\d+) (?:编辑|文本框).*搜索页面或操作', tree, re.M)
        assert match, tree
        call(label + '-set', 'set-value', '--app', self.app, '--element-index', match[1], '--value', text)
        return self.state(label)

    def resize(self, label, width, height=720):
        state = self.state(label + '-before')
        hwnd = int(state['snapshot']['window']['id'])
        user32 = c.windll.user32
        user32.SetThreadDpiAwarenessContext(c.c_void_p(-4))
        scale = user32.GetDpiForWindow(c.c_void_p(hwnd)) / 96
        assert user32.SetWindowPos(c.c_void_p(hwnd), None, 0, 0, round(width*scale), round(height*scale), 0x16)
        return self.state(label)

    def choose_fixture(self):
        fixture = OUT.parent / 'task-fixtures' / str(uuid.uuid4())
        fixture.mkdir(parents=True)
        self.fixture = fixture
        # 只在全新专用目录操作合成素材，真实运行整理，绝不选择用户目录。
        # 服务的后缀扫描很快，用目录数量延长真实枚举，才能在 UI 切页后观察胶囊。
        for index in range(20000):
            folder = fixture / f'group-{index:05}'
            folder.mkdir(exist_ok=True)
            for item in range(5):
                path = folder / f'fixture-{item}.mp4'
                if not path.exists():
                    path.write_bytes(b'STUDIO_UI_SCAN_FIXTURE')
        state = self.state('task-select-root')
        if '按钮 (disabled) 选择待整理的文件夹' not in state['snapshot']['treeText']:
            self.click('task-picker', '选择待整理的文件夹')
        u = c.windll.user32
        windows = []
        callback = c.WINFUNCTYPE(c.c_bool, c.c_void_p, c.c_void_p)
        def inspect(hwnd, _):
            pid = c.c_ulong()
            u.GetWindowThreadProcessId(c.c_void_p(hwnd), c.byref(pid))
            name = c.create_unicode_buffer(256)
            u.GetClassNameW(c.c_void_p(hwnd), name, 256)
            if pid.value == self.pid and name.value == '#32770' and u.IsWindowVisible(c.c_void_p(hwnd)):
                windows.append(hwnd)
            return True
        u.EnumWindows(callback(inspect), 0)
        assert len(windows) == 1, windows
        options = ('--app', self.app, '--window-id', windows[0])
        state = call('task-folder-dialog', 'get-app-state', *options)
        tree = state['snapshot']['treeText']
        edit = re.search(r'^\s*(\d+) 编辑 文件夹:', tree, re.M)
        assert edit, tree
        call('task-folder-path', 'set-value', *options, '--element-index', edit[1], '--value', fixture)
        state = call('task-folder-ready', 'get-app-state', *options)
        button = re.search(r'^\s*(\d+) 按钮 选择文件夹$', state['snapshot']['treeText'], re.M)
        call('task-folder-confirm', 'click', *options, '--element-index', button[1])
        self.state('task-folder-selected')

    def tasks(self):
        self.click('task-sorter', '素材整理')
        self.choose_fixture()
        self.click('task-fast', '快速', '单选按钮')
        state = self.state('task-options')
        match = re.search(r'^\s*(\d+) (?:编辑|沙网) 并发数量.*', state['snapshot']['treeText'], re.M)
        assert match, state['snapshot']['treeText']
        call('task-single-worker', 'set-value', '--app', self.app, '--element-index', match[1], '--value', '1')
        self.click('task-run', '按当前设置开始整理')
        state = self.click('task-background-home', '概览')
        assert re.search(r'按钮 素材整理', state['snapshot']['treeText']), state['snapshot']['treeText']
        assert re.search(r'按钮 素材整理 \d+%', state['snapshot']['treeText']), state['snapshot']['treeText']
        match = re.search(r'^\s*(\d+) 按钮 素材整理[^,]*$', state['snapshot']['treeText'], re.M)
        assert match, state['snapshot']['treeText']
        call('task-capsule-click', 'click', '--app', self.app, '--element-index', match[1])
        state = self.state('task-return-sorter')
        assert '目标目录' in state['snapshot']['treeText']
        self.click('task-cancel', '请求安全停止当前任务')
        call('task-cancelled', 'wait', '--app', self.app, '--enabled', '按当前设置开始整理', '--timeout', '20000')
        count = len(list(self.fixture.rglob('*.mp4')))
        assert count == 100000
        (OUT / 'task-integrity.json').write_text(json.dumps({'fixture': str(self.fixture),
            'expected_files': 100000, 'actual_files': count, 'result': 'PASS'}, ensure_ascii=False), encoding='utf-8')

    def toast(self, settings_file):
        # 显式指定当前测试实例的设置文件；只持有共享读锁，不改设置内容或权限。
        path = Path(settings_file).resolve(strict=True)
        assert path.name == 'settings.json' and path.parent.name == 'MediaTools.WinUI'
        self.click('toast-home', '概览')
        # 保存导航后再锁文件，避免把导航防抖保存与主题保存混在一起。
        deadline = time.monotonic() + 5
        while json.loads(path.read_bytes())['Shell']['LastPage'] != 'home':
            assert time.monotonic() < deadline, '导航偏好未保存'
            self.state('toast-preference-wait')
        before = path.read_bytes()
        kernel = c.windll.kernel32
        kernel.CreateFileW.restype = c.c_void_p
        handle = kernel.CreateFileW(str(path), 0x80000000, 1, None, 3, 0, None)
        assert handle != c.c_void_p(-1).value, c.GetLastError()
        try:
            state = self.click('toast-visible', '切换深浅色')
            assert '主题未保存，保留原主题' in state['snapshot']['treeText']
            deadline = time.monotonic() + 8
            while '主题未保存，保留原主题' in state['snapshot']['treeText']:
                assert time.monotonic() < deadline, 'Toast 未自动消失'
                state = self.state('toast-dismissed')
            assert path.read_bytes() == before, '保存失败覆盖了原设置'
        finally:
            kernel.CloseHandle(c.c_void_p(handle))

    def titlebar(self):
        state = self.state('titlebar-before')
        before = state['snapshot']['window']
        assert '按钮 Maximize' in state['snapshot']['treeText']
        # 当前 1180 DIP 宽度下，面包屑与搜索触发器之间的空白标题栏。
        assert before['width'] >= 1180
        call('titlebar-drag', 'drag', '--app', self.app, '--from-x', 350, '--from-y', 25,
             '--to-x', 410, '--to-y', 75, '--restore-window')
        after = self.state('titlebar-after')['snapshot']['window']
        assert (before['x'], before['y']) != (after['x'], after['y']), '标题栏拖拽未移动窗口'

    def restart(self, settings_file, executable):
        path = Path(settings_file).resolve(strict=True)
        exe = Path(executable).resolve(strict=True)
        assert path.name == 'settings.json' and path.parent.name == 'MediaTools.WinUI'
        assert exe.is_relative_to(ROOT) and exe.name == 'MediaTools.WinUI.exe'
        before = self.state('restart-before')
        saved = json.loads(path.read_bytes())
        tree = before['snapshot']['treeText']
        button = re.search(r'^\s*(\d+) 按钮 Close$', tree, re.M)
        assert button
        try:
            call('restart-close', 'click', '--app', self.app, '--element-index', button[1])
        except AssertionError as error:
            # 窗口正常退出后，动作回收截图可能返回 app_not_found。
            assert 'app_not_found' in str(error), error
        result = call('restart-launch', 'launch-app', exe)
        new_pid = result['app']['pid']
        assert new_pid != self.pid, '旧实例未退出；不重复启动'
        ui = UI(new_pid)
        call('restart-ready', 'wait', '--app', ui.app, '--text', '搜索页面或操作', '--timeout', '15000')
        state = ui.state('restart-restored')
        titles = {'home': '概览', 'ingest': '收卡台', 'sorter': '素材整理', 'timeline': '时间线转换',
                  'lut': '分离 LUT', 'bosskey': '老板键', 'settings': '设置'}
        assert re.search(r'文本 ' + re.escape(titles[saved['Shell']['LastPage']]) + r'$', state['snapshot']['treeText'], re.M)
        after = json.loads(path.read_bytes())
        assert after['ThemeMode'] == saved['ThemeMode']
        for key in ('width', 'height'):
            assert abs(state['snapshot']['window'][key] - before['snapshot']['window'][key]) <= 2
        (OUT / 'restart-preferences.json').write_text(json.dumps({'pid': new_pid,
            'theme': after['ThemeMode'], 'shell': after['Shell'], 'result': 'PASS'}, ensure_ascii=False), encoding='utf-8')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--pid', type=int, required=True)
    parser.add_argument('--case', choices=['navigation', 'commands', 'responsive', 'tasks', 'toast', 'titlebar', 'restart', 'all'], default='all')
    parser.add_argument('--settings-file', help='toast / restart 用：当前实例的设置文件完整路径')
    parser.add_argument('--executable', help='仅 restart 用：本项目构建的 WinUI 可执行文件')
    args = parser.parse_args()
    ui = UI(args.pid)
    if args.case == 'tasks':
        ui.tasks()
    if args.case == 'toast':
        assert args.settings_file, 'toast 必须显式指定 --settings-file'
        ui.toast(args.settings_file)
    if args.case == 'titlebar':
        ui.titlebar()
    if args.case == 'restart':
        assert args.settings_file and args.executable, 'restart 必须指定 --settings-file 与 --executable'
        ui.restart(args.settings_file, args.executable)
    if args.case in ('navigation', 'all'):
        for title in ('概览', '收卡台', '素材整理', '时间线转换', '分离 LUT', '老板键', '设置'):
            state = ui.click('nav-' + title, title)
            assert title in state['snapshot']['treeText']
        ui.click('home-theme-before', '概览')
        ui.click('home-theme-after', '切换深浅色')
    if args.case in ('commands', 'all'):
        state = ui.key('ctrl-k', 'CmdOrCtrl+K', True)
        assert '命令结果' in state['snapshot']['treeText']
        state = ui.key('input-shortcut-isolation', 'Alt+1', True)
        assert '命令结果' in state['snapshot']['treeText'], '输入焦点误触页面快捷键'
        ui.key('select-next', 'Down')
        ui.key('select-previous', 'Up')
        state = ui.query('query-sorter', '素材整理')
        assert '素材整理' in state['snapshot']['treeText']
        state = ui.key('enter-sorter', 'Return')
        assert '目标目录' in state['snapshot']['treeText'] and '命令结果' not in state['snapshot']['treeText']
        ui.key('ctrl-k-empty', 'CmdOrCtrl+K', True)
        state = ui.query('empty-result', 'zzzz-no-such-command')
        assert '没有结果' in state['snapshot']['treeText']
        state = ui.key('escape', 'Escape')
        assert '命令结果' not in state['snapshot']['treeText']
    if args.case in ('responsive', 'all'):
        ui.click('responsive-home', '概览')
        state = ui.resize('width-800', 800)
        assert 'Ctrl K' not in state['snapshot']['treeText']
        state = ui.resize('width-700', 700)
        assert '切换导航' in state['snapshot']['treeText']
        state = ui.click('drawer-open', '切换导航')
        assert '按钮 设置' in state['snapshot']['treeText']
        state = ui.click('drawer-select', '分离 LUT')
        assert 'PaneRoot' not in state['snapshot']['treeText']
        ui.resize('width-1180', 1180, 800)
    (OUT / ('summary-' + args.case + '.json')).write_text(json.dumps({'at': datetime.now().astimezone().isoformat(),
        'pid': args.pid, 'case': args.case, 'result': 'PASS'}, ensure_ascii=False), encoding='utf-8')
    print('PASS', args.case, '证据：', OUT)


if __name__ == '__main__':
    main()
