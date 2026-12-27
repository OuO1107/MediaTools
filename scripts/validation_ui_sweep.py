"""在不可见的独立桌面上运行 MediaTools 全页 UI 核验。"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import sys
import time
from datetime import datetime

from PIL import Image

PROJECT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PROJECT / 'tools'))
from verify_watermark_ui import CALLBACK, KERNEL, USER, create_process, stop, win, native


class Rectangle(native.Structure):
    _fields_ = [('left', win.LONG), ('top', win.LONG), ('right', win.LONG), ('bottom', win.LONG)]


USER.GetWindowRect.argtypes = [win.HWND, native.POINTER(Rectangle)]
USER.GetWindowRect.restype = win.BOOL
USER.GetDpiForWindow.argtypes = [win.HWND]
USER.GetDpiForWindow.restype = win.UINT
USER.GetWindowTextW.argtypes = [win.HWND, win.LPWSTR, win.INT]
USER.GetWindowThreadProcessId.argtypes = [win.HWND, native.POINTER(win.DWORD)]
USER.PostMessageW.argtypes = [win.HWND, win.UINT, win.WPARAM, win.LPARAM]
USER.EnumDesktopWindows.argtypes = [win.HANDLE, CALLBACK, win.LPARAM]


def application_windows(desktop, process_id):
    result = []

    @CALLBACK
    def collect(hwnd, _):
        owner = win.DWORD()
        USER.GetWindowThreadProcessId(hwnd, native.byref(owner))
        if owner.value == process_id and USER.IsWindowVisible(hwnd):
            rectangle = Rectangle()
            USER.GetWindowRect(hwnd, native.byref(rectangle))
            title = native.create_unicode_buffer(512)
            USER.GetWindowTextW(hwnd, title, len(title))
            result.append(dict(handle=int(hwnd), title=title.value,
                               rect=dict(left=rectangle.left, top=rectangle.top,
                                         right=rectangle.right, bottom=rectangle.bottom),
                               dpi=USER.GetDpiForWindow(hwnd)))
        return True

    USER.EnumDesktopWindows(desktop, collect, 0)
    return result


def digest(path):
    with path.open('rb') as source:
        return hashlib.file_digest(source, 'sha256').hexdigest()


def run(executable, root, timeout):
    if root.exists():
        raise FileExistsError(f'refusing to reuse evidence directory: {root}')
    root.mkdir(parents=True)
    for folder in ('Local/MediaTools.WinUI', 'Diagnostics', 'private-temp',
                   'Drafts', 'CardSource', 'CardDestination', 'TimelineOutput', 'Logs'):
        (root / folder).mkdir(parents=True)
    settings = {
        'Version': 1,
        'ThemeMode': 'Light',
        'FollowAccentColor': False,
        'Startup': {'StartWithWindows': False, 'StartMinimized': False, 'MinimizeToTrayOnClose': False},
        'Updates': {'AutoCheckUpdates': False, 'Channel': 'Stable'},
        'Shell': {'LastPage': 'home', 'Width': 1180, 'Height': 800, 'Maximized': False, 'NarrowPaneOpen': False},
        'Workspace': {'DraftRoot': str(root / 'Drafts'), 'IngestDestinationRoot': str(root / 'CardDestination')},
        'Resolve': {'DraftRoot': str(root / 'Drafts'), 'OutputDirectory': str(root / 'TimelineOutput'), 'OpenOutputAfterConvert': False},
    }
    settings_path = root / 'Local/MediaTools.WinUI/settings.json'
    settings_path.write_text(json.dumps(settings, ensure_ascii=False, indent=2), encoding='utf-8')
    environment = {key: value for key, value in os.environ.items()
                   if not key.upper().startswith(('MEDIATOOLS_', 'MEDIA_TOOLS_'))}
    environment.update(MEDIATOOLS_TEST_ROOT=str(root),
                       MEDIATOOLS_DIAGNOSTICS_DIRECTORY=str(root / 'Diagnostics'),
                       MEDIATOOLS_UI_SWEEP_ALL_PAGES='1',
                       MEDIA_TOOLS_DISABLE_UPDATES='1',
                       MEDIA_TOOLS_TEST_NO_BOSSKEY='1',
                       TEMP=str(root / 'private-temp'),
                       TMP=str(root / 'private-temp'))
    for passthrough in ('MEDIATOOLS_PARSER_DEMO', 'MEDIATOOLS_PARSER_DEMO_FALLBACK', 'MEDIATOOLS_PARSER_DEMO_THUMBNAIL'):
        if passthrough in os.environ:
            environment[passthrough] = os.environ[passthrough]
    current_desktop = os.environ.get('MEDIATOOLS_UI_SWEEP_CURRENT_DESKTOP') == '1'
    desktop_name = None if current_desktop else 'MediaToolsValidation_' + datetime.now().strftime('%m%d%H%M%S')
    desktop = None if current_desktop else USER.CreateDesktopW(desktop_name, None, None, 0, 0x01ff, None)
    if not current_desktop and not desktop:
        raise OSError('cannot create the isolated Windows desktop')
    process = None
    result = {'started': datetime.now().astimezone().isoformat(), 'desktop': desktop_name or 'current',
              'executable': str(executable), 'exe_sha256': digest(executable),
              'test_root': str(root)}
    try:
        process = create_process(desktop_name, [executable], environment)
        result['pid'] = process.pid
        completion = root / 'all-pages-verify.log'
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if process.process and KERNEL.WaitForSingleObject(process.process, 0) == 0:
                break
            if completion.is_file() and ('PASS_ALL_11_PAGES' in completion.read_text(encoding='utf-8', errors='replace')
                                          or 'FAIL_ALL_11_PAGES' in completion.read_text(encoding='utf-8', errors='replace')):
                break
            time.sleep(0.25)
        result['windows_before_close'] = application_windows(desktop, process.pid)
        result['sweep_log'] = completion.read_text(encoding='utf-8', errors='replace') if completion.exists() else None
        for window in result['windows_before_close']:
            USER.PostMessageW(window['handle'], 0x0010, 0, 0)
        stop(process, 8000)
        result['process_exit'] = '0'
    except Exception as error:
        result['process_exit'] = 'ERROR'
        result['error'] = f'{type(error).__name__}: {error}'
        if process and process.process:
            USER.TerminateProcess(process.process, 1)
            KERNEL.WaitForSingleObject(process.process, 3000)
        raise
    finally:
        if desktop:
            USER.CloseDesktop(desktop)
    shots = []
    for path in sorted((root / 'shots').glob('*.png')):
        with Image.open(path) as image:
            image.load()
            extrema = image.getextrema()
            changed = any(low != high for low, high in extrema)
            shots.append({'file': path.relative_to(root).as_posix(), 'width': image.width,
                          'height': image.height, 'bytes': path.stat().st_size,
                          'sha256': digest(path), 'not_uniform': changed})
    geometry = []
    if completion.exists():
        for line in completion.read_text(encoding='utf-8', errors='replace').splitlines():
            if line.startswith('GEOMETRY_JSON: '):
                try:
                    geometry.append(json.loads(line[len('GEOMETRY_JSON: '):]))
                except json.JSONDecodeError as error:
                    geometry.append({'parse_error': str(error)})
    result.update(finished=datetime.now().astimezone().isoformat(), screenshot_count=len(shots),
                  screenshots=shots, page_geometry=geometry)
    (root / 'capture-report.json').write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding='utf-8')
    print(root / 'all-pages-verify.log')
    print(root / 'capture-report.json')
    print('screenshots', len(shots), 'geometries', len(geometry))
    print(result.get('sweep_log', '')[-6000:])
    if len(shots) < 11 or 'PASS_ALL_11_PAGES' not in (result.get('sweep_log') or ''):
        raise RuntimeError('all-page navigation, title collision check, or required screenshots failed')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--exe', type=Path, required=True)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--timeout', type=int, default=100)
    arguments = parser.parse_args()
    run(arguments.exe.resolve(strict=True), arguments.root.resolve(), arguments.timeout)
