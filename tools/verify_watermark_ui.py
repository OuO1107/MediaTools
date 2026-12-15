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
EVIDENCE = PROJECT / 'evidence/watermark-1216'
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
    marked = photos / '水印'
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


def automate(desktop, name, proc, env, root, action):
    window_ids = visible_windows(desktop, proc.pid)
    if not window_ids:
        raise RuntimeError('没有找到隔离桌面窗口。')
    automation = r'''
    $ErrorActionPreference = 'Stop'
    try {
        Add-Type -AssemblyName UIAutomationClient
        function Find-WatermarkControl([string]$suffix) {
            $filter = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'Watermark' + $suffix)
            $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $filter)
        }
        foreach ($value in $env:WATERMARK_HWND.Split(',')) {
            $root = [Windows.Automation.AutomationElement]::FromHandle([IntPtr][long]$value)
            if ($root.Current.ProcessId -ne [int]$env:WATERMARK_PID) { throw 'Unexpected PID' }
            $queue = Find-WatermarkControl 'Queue'
            if (!$queue) { continue }
            $action = $env:WATERMARK_ACTION
            if ($action -eq 'middle' -or $action -eq 'bottom') {
                $pattern = $queue.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
                $percent = if ($action -eq 'middle') { 41 } else { 100 }
                $pattern.SetScrollPercent(-1, $percent)
            } elseif ($action -eq 'saveAs') {
                $save = Find-WatermarkControl 'SavePreset'
                $save.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                Start-Sleep -Milliseconds 900
                $inputBox = Find-WatermarkControl 'PresetName'
                $inputBox.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('验收副本')
                $confirm = $root.FindFirst([Windows.Automation.TreeScope]::Descendants,
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, '保存'))
                $confirm.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                Start-Sleep -Milliseconds 900
            } elseif ($action -ne 'inspect') {
                $button = Find-WatermarkControl $action
                if (!$button.Current.IsEnabled) { throw "Disabled: $action" }
                $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            }
            Start-Sleep -Milliseconds 600
            $bounds = $queue.Current.BoundingRectangle
            $rows = foreach ($entry in $queue.FindAll([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.Condition]::TrueCondition)) {
                $current = $entry.Current
                $rect = $current.BoundingRectangle
                if ($current.IsOffscreen -or $rect.IsEmpty -or $rect.Bottom -le $bounds.Top -or $rect.Top -ge $bounds.Bottom) { continue }
                if ($current.AutomationId -like 'WatermarkOverride_*' -or $current.Name -match '^(待处理|已完成|跳过|缺[横竖]版水印|失败)$') {
                    @{name=$current.Name; top=$rect.Top-$bounds.Top; bottom=$bounds.Bottom-$rect.Bottom; height=$rect.Height; width=$rect.Width}
                }
            }
            $scroll = $queue.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern).Current
            $preview = (Find-WatermarkControl 'Preview').Current.BoundingRectangle
            $result = @{height=$bounds.Height; rows=@($rows); view=$scroll.VerticalViewSize; percent=$scroll.VerticalScrollPercent;
                        preview=@($preview.Left, $preview.Top, $preview.Width, $preview.Height); zoom=(Find-WatermarkControl 'Zoom').Current.Name;
                        source=(Find-WatermarkControl 'SourcePath').Current.Name;
                        output=(Find-WatermarkControl 'ExportPath').Current.Name; save=(Find-WatermarkControl 'SavePreset').Current.IsEnabled}
            [IO.File]::WriteAllText((Join-Path $env:MEDIATOOLS_TEST_ROOT 'uia.json'), (ConvertTo-Json $result -Depth 5))
            exit 0
        }
        throw 'WatermarkQueue unavailable'
    } catch {
        [IO.File]::WriteAllText((Join-Path $env:MEDIATOOLS_TEST_ROOT 'uia-error.txt'), $_.ToString())
        exit 1
    }
    '''
    powershell = Path(os.environ['SystemRoot']) / 'System32/WindowsPowerShell/v1.0/powershell.exe'
    command = [powershell, '-NoProfile', '-NonInteractive', '-EncodedCommand',
               base64.b64encode(automation.encode('utf-16-le')).decode('ascii')]
    helper = create_process(name, command, dict(env, WATERMARK_PID=str(proc.pid), WATERMARK_ACTION=action,
                                                WATERMARK_HWND=','.join(map(str, window_ids))))
    try:
        stop(helper, 15000)
    except RuntimeError:
        if (root / 'uia-error.txt').exists():
            raise RuntimeError((root / 'uia-error.txt').read_text(encoding='utf-8-sig'))
        raise
    return json.loads((root / 'uia.json').read_text(encoding='utf-8-sig'))


def export(desktop, name, proc, env, root):
    automate(desktop, name, proc, env, root, 'Start')
    folder = root / 'WatermarkFixture/水印'
    for attempt in range(100):
        if len(list(folder.glob('*.jpg'))) == 5 and not list(folder.glob('*.part')):
            break
        time.sleep(0.2)
    if len(list(folder.iterdir())) != 5 or (folder / '水印').exists():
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


def verify_queue(shot):
    controls = shot['controls']
    label = shot['file']
    expected = 2 if label in ('compact.png', 'ClearPortrait.png', 'middle.png', 'bottom.png') else 4
    target = {'middle.png': 50, 'bottom.png': 100}.get(label, 0 if expected == 2 else -1)
    if abs(controls['view'] - expected * 25) > 0.1 or abs(controls['percent'] - target) > 0.1:
        raise RuntimeError(f'{label} 队列未停在完整行边界：{controls["view"]}, {controls["percent"]}')
    rows = controls['rows']
    status = [row for row in rows if row['name'] != '单张方向']
    if len(status) != expected:
        raise RuntimeError(f'{label} 状态文字数量不符：{status}')
    centers = [row['top'] + row['height'] / 2 for row in status]
    pitch = (centers[-1] - centers[0]) / (expected - 1)
    top, bottom = centers[0] - pitch / 2, centers[-1] + pitch / 2
    visible = [row for row in rows if row['top'] < bottom and row['top'] + row['height'] > top]
    choices = [row for row in visible if row['name'] == '单张方向']
    if len(choices) != expected or any(abs(box['top'] + box['height'] / 2 - center) > 1 for box, center in zip(choices, centers)):
        raise RuntimeError(f'{label} 下拉框与状态未逐行对齐：{visible}')
    clearance = min((pitch - row['height']) / 2 for row in visible)
    if clearance < 2 or any(row['top'] < top or row['top'] + row['height'] > bottom for row in visible):
        raise RuntimeError(f'{label} 控件越过行边界：{visible}')
    source = Path(controls['source'])
    if not source.is_file() or Path(controls['output']) != source.parent / '水印' / source.name:
        raise RuntimeError(f'{label} 路径不符。')
    shot['visibleRows'] = expected
    shot['minimumPadding'] = clearance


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
        for label in ['contain', 'compact', 'zoom', 'pan', 'local']:
            env['MEDIATOOLS_WATERMARK_PREVIEW'] = label
            if label != 'contain':
                settings = json.loads(config.read_text(encoding='utf-8-sig'))
                if label == 'compact':
                    settings['Shell'].update(Width=1090, Height=650, Maximized=False)
                else:
                    settings['Shell'].update(Width=1340, Height=940, Maximized=False)
                    settings['Watermark']['Presets'][-1]['OverlayMode'] = 1
                    settings['ThemeMode'] = 'Dark'
                config.write_text(json.dumps(settings, ensure_ascii=False), encoding='utf-8')
            proc = create_process(name, [APP], env)
            try:
                def interact(action):
                    return automate(desktop, name, proc, env, root, action)

                shot = capture(root, proc, desktop, label)
                shot['controls'] = interact('inspect')
                report['screenshots'].append(shot)
                print(shot, flush=True)
                if label == 'contain':
                    controls = interact('saveAs')
                    saved = json.loads(config.read_text(encoding='utf-8-sig'))['Watermark']
                    if len(saved['Presets']) != 2 or saved['Presets'][1]['Name'] != '验收副本':
                        raise RuntimeError('显式保存没有创建独立预设。')
                    report['screenshots'].append(dict(capture(root, proc, desktop, 'saved'), controls=controls))
                if label == 'compact':
                    for action in ['ClearPortrait', 'middle', 'bottom']:
                        controls = interact(action)
                        report['screenshots'].append(dict(capture(root, proc, desktop, action), controls=controls))
                    if controls['save']:
                        raise RuntimeError('缺少竖版水印时不应允许保存预设。')
                if label == 'local':
                    if not shot['controls']['save']:
                        raise RuntimeError('未保存的清空操作覆盖了原预设。')
                    report['exports'] = export(desktop, name, proc, env, root)
                    report['screenshots'].append(dict(capture(root, proc, desktop, 'exported'), controls=interact('inspect')))
            finally:
                for hwnd in visible_windows(desktop, proc.pid):
                    USER.PostMessageW(hwnd, 0x0010, 0, 0)
                stop(proc, 7000)
        if any(digest(path) != value for path, value in originals.items()):
            raise RuntimeError('输入夹具被更改。')
        if not report['screenshots'][0]['logoPixels'] > report['screenshots'][-2]['logoPixels'] > 0:
            raise RuntimeError('预览水印像素统计异常。')
        for shot in report['screenshots']:
            verify_queue(shot)
        zoomed, panned = [shot for shot in report['screenshots'] if shot['file'] in ('zoom.png', 'pan.png')]
        if zoomed['controls']['zoom'] != '300%' or panned['controls']['zoom'] != '300%':
            raise RuntimeError('预览未正确放大。')
        with Image.open(root / 'zoom.png') as before, Image.open(root / 'pan.png') as after:
            region = tuple(round(value * extent) for value, extent in zip((.21, .18, .69, .58), before.size * 2))
            difference = ImageChops.difference(before.convert('RGB'), after.convert('RGB')).crop(region)
            report['panChangedPixels'] = sum(value > 10 for value in difference.convert('L').getdata())
            if report['panChangedPixels'] < 10000:
                raise RuntimeError('放大后平移画面未明显变化。')
        report['result'] = 'PASS'
    finally:
        USER.CloseDesktop(desktop)
        (root / 'report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    print('PASS', flush=True)


if __name__ == '__main__':
    main()
