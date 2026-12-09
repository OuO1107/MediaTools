"""建立项目隔离素材与仅位于 VDD 的老板键测试窗口。"""
import argparse
import ctypes
from ctypes import wintypes as windows
import json
import os
from pathlib import Path
import shutil
import subprocess
import time

from studio_virtual_display import virtual_display

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-phase6/motion-fixtures'


def settings_path():
    manifest = OUT / 'settings-target.json'
    if manifest.exists():
        return Path(json.loads(manifest.read_text(encoding='utf-8'))['path'])
    raise AssertionError('先用 prepare --settings-file 指定本次测试实例的真实设置文件')


def prepare(settings):
    OUT.mkdir(parents=True, exist_ok=True)
    media = OUT / 'source/20261209'
    media.mkdir(parents=True, exist_ok=True)
    sample = media / 'sample-000.mp4'
    subprocess.run([shutil.which('ffmpeg'), '-hide_banner', '-loglevel', 'error', '-y',
        '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=30', '-t', '1', '-c:v', 'libx264', '-preset', 'ultrafast', str(sample)],
        check=True, creationflags=subprocess.CREATE_NO_WINDOW)
    for index in range(1, 60):
        shutil.copyfile(sample, media / f'sample-{index:03}.mp4')
    draft = OUT / 'drafts/真实转换样本'
    draft.mkdir(parents=True, exist_ok=True)
    document = {'name': '真实转换样本', 'duration': 1000000, 'fps': 30,
        'canvas_config': {'width': 1920, 'height': 1080},
        'materials': {'videos': [{'id': 'video1', 'path': str(sample), 'duration': 1000000, 'width': 320, 'height': 180}], 'audios': []},
        'tracks': [{'id': 'track1', 'type': 'video', 'segments': [{'id': 'segment1', 'material_id': 'video1',
            'source_timerange': {'start': 0, 'duration': 1000000}, 'target_timerange': {'start': 0, 'duration': 1000000}, 'speed': 1}]}]}
    (draft / 'draft_content.json').write_text(json.dumps(document, ensure_ascii=False), encoding='utf-8')
    settings = Path(settings).resolve(strict=True)
    assert settings.name == 'settings.json' and settings.parent.name == 'MediaTools.WinUI'
    backup = OUT / 'settings-before.json'
    assert not backup.exists(), '夹具设置备份已存在，先恢复后重建，禁止覆盖原备份'
    backup.write_bytes(settings.read_bytes())
    (OUT / 'settings-target.json').write_text(json.dumps({'path': str(settings)}), encoding='utf-8')
    boss = settings.with_name('bosskey.json')
    (OUT / 'boss-before.json').write_bytes(boss.read_bytes() if boss.exists() else b'')
    document = json.loads(settings.read_text(encoding='utf-8-sig'))
    document['Sorter']['LastRoot'] = str(media.parent)
    document['Sorter']['DeleteOriginalsAfterVerify'] = False
    document['Sorter']['Workers'] = 1
    document['SorterOpenOutputFolder'] = False
    document['Workspace']['DraftRoot'] = str(draft.parent)
    settings.write_text(json.dumps(document, ensure_ascii=False, indent=2), encoding='utf-8')
    print(json.dumps({'source': str(media.parent), 'draft': str(draft), 'backup': str(backup)}))


def window():
    display = virtual_display()
    user = ctypes.windll.user32
    user.CreateWindowExW.restype = windows.HWND
    user.CreateWindowExW.argtypes = [windows.DWORD, windows.LPCWSTR, windows.LPCWSTR, windows.DWORD,
        ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, windows.HWND, windows.HMENU, windows.HINSTANCE, ctypes.c_void_p]
    left, top, _, _ = display['work']
    handle = user.CreateWindowExW(0x08000000, 'STATIC', 'MediaTools Motion Isolated Target', 0x10cf0000,
        left + 1900, top + 1000, 450, 260, None, None, None, None)
    assert handle, '无法建立隔离窗口'
    assert user.SetWindowPos(handle, None, 0, 0, 0, 0, 0x53), '无法无激活显示隔离窗口'
    (OUT / 'window.json').write_text(json.dumps({'pid': os.getpid(), 'hwnd': handle, 'title': 'MediaTools Motion Isolated Target',
        'at': time.strftime('%Y-%m-%dT%H:%M:%S%z')}), encoding='utf-8')
    message = windows.MSG()
    while user.GetMessageW(ctypes.byref(message), None, 0, 0) > 0:
        user.TranslateMessage(ctypes.byref(message))
        user.DispatchMessageW(ctypes.byref(message))


def restore():
    backup = OUT / 'settings-before.json'
    settings = settings_path()
    settings.write_bytes(backup.read_bytes())
    boss_backup = OUT / 'boss-before.json'
    if boss_backup.exists():
        boss = settings.with_name('bosskey.json')
        if boss_backup.stat().st_size:
            boss.write_bytes(boss_backup.read_bytes())
        else:
            boss.unlink(missing_ok=True)
    backup.rename(OUT / ('settings-restored-' + time.strftime('%Y%m%d-%H%M%S') + '.json'))
    print('RESTORED original settings bytes')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=['prepare', 'window', 'restore'])
    parser.add_argument('--settings-file')
    args = parser.parse_args()
    if args.action == 'prepare':
        assert args.settings_file, 'prepare 必须指定真实 --settings-file'
        prepare(args.settings_file)
    else:
        {'window': window, 'restore': restore}[args.action]()
