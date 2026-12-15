"""在不可见的专用桌面验证批量水印。使用 Python 3.11 和 Pillow。"""

import base64
import ctypes as native
from ctypes import wintypes as win
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time
import uuid

from PIL import Image, ImageChops, ImageDraw, ImageFont


PROJECT = Path(__file__).resolve().parents[1]
APP = PROJECT / 'winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe'
EVIDENCE = PROJECT / 'evidence/watermark-1215'
ZONE = timezone(timedelta(hours=8))
USER = native.WinDLL('user32', use_last_error=True)
KERNEL = native.WinDLL('kernel32', use_last_error=True)
CALLBACK = native.WINFUNCTYPE(win.BOOL, win.HWND, win.LPARAM)


class Startup(native.Structure):
    _fields_ = [
        ('size', win.DWORD), ('reserved', win.LPWSTR), ('desktop', win.LPWSTR), ('title', win.LPWSTR),
        ('positionAndFlags', win.DWORD * 8), ('show', win.WORD), ('reservedSize', win.WORD),
        ('reservedBytes', win.LPVOID), ('stdin', win.HANDLE), ('stdout', win.HANDLE), ('stderr', win.HANDLE)
    ]


class Process(native.Structure):
    _fields_ = [('process', win.HANDLE), ('thread', win.HANDLE), ('pid', win.DWORD), ('tid', win.DWORD)]


USER.CreateDesktopW.argtypes = [win.LPCWSTR, win.LPCWSTR, win.LPVOID, win.DWORD, win.DWORD, win.LPVOID]
USER.CreateDesktopW.restype = win.HANDLE
USER.CloseDesktop.argtypes = [win.HANDLE]
USER.EnumDesktopWindows.argtypes = [win.HANDLE, CALLBACK, win.LPARAM]
USER.GetWindowThreadProcessId.argtypes = [win.HWND, native.POINTER(win.DWORD)]
USER.PostMessageW.argtypes = [win.HWND, win.UINT, win.WPARAM, win.LPARAM]
USER.IsWindowVisible.argtypes = [win.HWND]
KERNEL.CreateProcessW.argtypes = [win.LPCWSTR, win.LPWSTR, win.LPVOID, win.LPVOID, win.BOOL, win.DWORD,
                                 win.LPVOID, win.LPCWSTR, native.POINTER(Startup), native.POINTER(Process)]
KERNEL.CloseHandle.argtypes = [win.HANDLE]
KERNEL.WaitForSingleObject.argtypes = [win.HANDLE, win.DWORD]
KERNEL.TerminateProcess.argtypes = [win.HANDLE, win.UINT]
KERNEL.GetExitCodeProcess.argtypes = [win.HANDLE, native.POINTER(win.DWORD)]


def create_process(desktop, command, env):
    startup = Startup(size=native.sizeof(Startup), desktop=desktop)
    proc = Process()
    arguments = native.create_unicode_buffer(subprocess.list2cmdline(command))
    block = native.create_unicode_buffer(''.join(f'{key}={env[key]}\0' for key in sorted(env, key=str.casefold)) + '\0')
    if not KERNEL.CreateProcessW(str(command[0]), arguments, None, None, False, 0x08000400, block,
                                 str(Path(command[0]).parent), native.byref(startup), native.byref(proc)):
        raise native.WinError(native.get_last_error())
    KERNEL.CloseHandle(proc.thread)
    return proc


def visible_windows(desktop, pid):
    windows = []

    @CALLBACK
    def collect(hwnd, _):
        owner = win.DWORD()
        USER.GetWindowThreadProcessId(hwnd, native.byref(owner))
        if owner.value == pid and USER.IsWindowVisible(hwnd):
            windows.append(hwnd)
        return True

    USER.EnumDesktopWindows(desktop, collect, 0)
    return windows


def stop(proc, timeout_ms):
    try:
        if KERNEL.WaitForSingleObject(proc.process, timeout_ms) != 0:
            KERNEL.TerminateProcess(proc.process, 1)
            KERNEL.WaitForSingleObject(proc.process, 3000)
            raise TimeoutError(f'隔离进程超时，已停止 PID {proc.pid}')
        code = win.DWORD()
        if not KERNEL.GetExitCodeProcess(proc.process, native.byref(code)) or code.value != 0:
            raise RuntimeError(f'隔离进程 PID {proc.pid} 退出码 {code.value:#x}')
    finally:
        KERNEL.CloseHandle(proc.process)


def fixtures(root):
    photos = root / 'WatermarkFixture'
    photos.mkdir(parents=True)
    for name, size, orientation in [('01-landscape', (1200, 800), 1), ('02-portrait', (800, 1200), 1),
                                    ('03-square', (960, 960), 1), ('04-rotated', (1200, 800), 6)]:
        width, height = size
        image = Image.new('RGB', size, '#305c7a')
        draw = ImageDraw.Draw(image)
        draw.ellipse((width // 2 - 120, 118, width // 2 + 120, 358), fill='#efbc67')
        draw.polygon([(0, height // 2), (width // 4, 220), (width, height - 215), (width, height), (0, height)], fill='#659389')
        draw.polygon([(0, height), (width * 3 // 4, 350), (width, height // 2), (width, height)], fill='#153547')
        exif = Image.Exif()
        exif[274] = orientation
        image.save(photos / f'{name}.jpg', quality=95, exif=exif)
    marked = photos / '已加水印'
    marked.mkdir()
    image.save(marked / 'excluded.jpg')
    preset_id = uuid.uuid4()
    folder = root / 'Local/MediaTools/Watermarks' / preset_id.hex
    folder.mkdir(parents=True)
    preset = {'Id': str(preset_id), 'Name': '摄影工作室', 'Opacity': 1, 'OverlayMode': 0}
    for slot, name, anchor in [('LandscapeSlot', 'LANDSCAPE', 8), ('PortraitSlot', 'PORTRAIT', 0)]:
        filename = uuid.uuid4().hex + '.png'
        logo = Image.new('RGBA', (520, 130))
        draw = ImageDraw.Draw(logo)
        draw.rounded_rectangle((1, 1, 518, 128), radius=32, outline='#ff5c74', width=14)
        draw.text((260, 63), name, font=ImageFont.truetype('arialbd.ttf', 64), fill='#ffffff', anchor='mm')
        logo.save(folder / filename)
        preset[slot] = {'CachedFileName': filename, 'OriginalFileName': name.lower() + '.png',
                        'Width': 520, 'Height': 130, 'LocalPlacement': {'Anchor': anchor, 'ScalePercent': 34}}
    settings = {'Version': 1, 'ThemeMode': 'Light', 'FollowAccentColor': False,
                'Startup': {'MinimizeToTrayOnClose': False}, 'Updates': {'AutoCheckUpdates': False},
                'Shell': {'LastPage': 'watermark', 'Width': 1340, 'Height': 940, 'NarrowPaneOpen': True},
                'Watermark': {'ActivePresetId': str(preset_id), 'Presets': [preset]}}
    config = root / 'Local/MediaTools.WinUI/settings.json'
    config.parent.mkdir(parents=True)
    config.write_text(json.dumps(settings, ensure_ascii=False), encoding='utf-8')
    return config


def capture(root, proc, desktop, label):
    deadline = time.monotonic() + 30
    diagnostics = root / 'StartupDiagnostics'
    while time.monotonic() < deadline:
        if KERNEL.WaitForSingleObject(proc.process, 0) == 0:
            raise RuntimeError('窗口未就绪，隔离进程已退出。')
        log = next(diagnostics.glob(f'*-p{proc.pid}.log'), None)
        if log:
            events = log.read_text(encoding='utf-8-sig')
            if 'Studio.ShellLoaded page=watermark' in events and 'RenderDiag.Start' in events:
                break
        time.sleep(0.2)
    else:
        raise TimeoutError('没有收到水印页启动记录。')
    if not visible_windows(desktop, proc.pid):
        raise RuntimeError('隔离桌面没有目标进程的窗口。')
    time.sleep(2)
    previous = set(root.glob('snapshot-*.png'))
    (root / 'snapshot.request').touch()
    for attempt in range(60):
        time.sleep(0.2)
        for path in set(root.glob('snapshot-*.png')) - previous:
            try:
                with Image.open(path) as picture:
                    picture.load()
                    pixels = picture.convert('RGB')
                    foreground = pixels.crop((round(pixels.width * .15), 70, round(pixels.width * .67), round(pixels.height * .64)))
                    colors = foreground.getcolors(1000000) or []
                    logo = sum(count for count, (red, green, blue) in colors if red > 230 and green < 130 and 88 < blue < 150)
                    picture.save(root / f'{label}.png')
                    return {'file': f'{label}.png', 'size': picture.size, 'pid': proc.pid, 'logoPixels': logo}
            except OSError:
                continue
    raise TimeoutError('隔离桌面没有返回可读截图。')


def export(desktop, name, proc, env, root):
    window_ids = visible_windows(desktop, proc.pid)
    if not window_ids:
        raise RuntimeError('没有找到隔离桌面窗口。')
    automation = r'''
    $ErrorActionPreference = 'Stop'
    try {
        Add-Type -AssemblyName UIAutomationClient
        $filter = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'WatermarkStart')
        foreach ($value in $env:WATERMARK_HWND.Split(',')) {
            $root = [Windows.Automation.AutomationElement]::FromHandle([IntPtr][long]$value)
            if ($root.Current.ProcessId -ne [int]$env:WATERMARK_PID) { throw 'Unexpected PID' }
            $start = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $filter)
            if ($start -and $start.Current.IsEnabled) {
                $start.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                exit 0
            }
        }
        throw 'WatermarkStart unavailable'
    } catch {
        [IO.File]::WriteAllText((Join-Path $env:MEDIATOOLS_TEST_ROOT 'uia-error.txt'), $_.ToString())
        exit 1
    }
    '''
    powershell = Path(os.environ['SystemRoot']) / 'System32/WindowsPowerShell/v1.0/powershell.exe'
    command = [powershell, '-NoProfile', '-NonInteractive', '-EncodedCommand',
               base64.b64encode(automation.encode('utf-16-le')).decode('ascii')]
    helper = create_process(name, command, dict(env, WATERMARK_PID=str(proc.pid), WATERMARK_HWND=','.join(map(str, window_ids))))
    stop(helper, 15000)
    folder = root / 'WatermarkFixture/已加水印'
    for attempt in range(100):
        if len(list(folder.glob('*.jpg'))) == 5 and not list(folder.glob('*.part')):
            break
        time.sleep(0.2)
    if len(list(folder.iterdir())) != 5 or (folder / '已加水印').exists():
        raise RuntimeError('隔离目录中输出数量不符。')
    verified = {}
    for source in folder.parent.glob('*.jpg'):
        portrait = source.name.startswith(('02', '04'))
        size = (800, 1200) if portrait else ((960, 960) if source.name.startswith('03') else (1200, 800))
        with Image.open(folder / source.name) as output:
            if output.size != size or output.getexif().get(274, 1) != 1:
                raise RuntimeError(f'输出方向不符 {source.name}')
            red, green, blue = output.convert('RGB').split()
            mask = ImageChops.subtract(red, green).point(lambda value: 255 if value > 105 else 0)
            bounds = mask.getbbox()
            if not bounds or (portrait and bounds[2] > size[0] * 0.5) or (not portrait and bounds[0] < size[0] * 0.5):
                raise RuntimeError(f'水印位置不符 {source.name} {bounds}')
            verified[source.name] = {'size': size, 'logoBounds': bounds}
    return verified


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    root = EVIDENCE / datetime.now(ZONE).strftime('ui-%Y%m%d-%H%M%S-%f')
    print(root, flush=True)
    config = fixtures(root)
    originals = {path: digest(path) for path in (root / 'WatermarkFixture').rglob('*.jpg')}
    report = {'dllSha256': digest(APP.with_suffix('.dll')), 'screenshots': []}
    env = dict(os.environ, MEDIATOOLS_TEST_ROOT=str(root), MEDIATOOLS_RENDER_DIAGNOSTICS='isolated-snapshots',
               MEDIATOOLS_DIAGNOSTICS_DIRECTORY=str(root / 'StartupDiagnostics'), MEDIATOOLS_WATERMARK_FIXTURE='1',
               MEDIA_TOOLS_DISABLE_UPDATES='1', MEDIA_TOOLS_TEST_NO_BOSSKEY='1')
    env.pop('MEDIATOOLS_INITIAL_RECT', None)
    name = 'Watermark_' + uuid.uuid4().hex
    desktop = USER.CreateDesktopW(name, None, None, 0, 0x01ff, None)
    if not desktop:
        raise native.WinError(native.get_last_error())
    try:
        for label in ['contain', 'local']:
            if label == 'local':
                settings = json.loads(config.read_text(encoding='utf-8-sig'))
                settings['Watermark']['Presets'][0]['OverlayMode'] = 1
                settings['ThemeMode'] = 'Dark'
                config.write_text(json.dumps(settings, ensure_ascii=False), encoding='utf-8')
            proc = create_process(name, [APP], env)
            try:
                shot = capture(root, proc, desktop, label)
                report['screenshots'].append(shot)
                print(shot, flush=True)
                if label == 'local':
                    report['exports'] = export(desktop, name, proc, env, root)
                    report['screenshots'].append(capture(root, proc, desktop, 'exported'))
            finally:
                for hwnd in visible_windows(desktop, proc.pid):
                    USER.PostMessageW(hwnd, 0x0010, 0, 0)
                stop(proc, 7000)
        if any(digest(path) != value for path, value in originals.items()):
            raise RuntimeError('输入夹具被更改。')
        if not report['screenshots'][0]['logoPixels'] > report['screenshots'][1]['logoPixels'] > 0:
            raise RuntimeError('预览水印像素统计异常。')
        report['result'] = 'PASS'
    finally:
        USER.CloseDesktop(desktop)
        (root / 'report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    print('PASS', flush=True)


if __name__ == '__main__':
    main()
