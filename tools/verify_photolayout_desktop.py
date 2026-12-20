"""复用水印验收的独立桌面，在 Windows 运行拼版页自检（Python 3.11、Pillow）。"""

import argparse
from datetime import datetime
import json
import os
from pathlib import Path
import sys
import uuid

from PIL import Image, ImageDraw, ImageFont

sys.dont_write_bytecode = True
from verify_watermark_ui import USER, create_process, stop


def prepare(root, theme):
    # 每次生成全新数据，已有证据、导出和项目状态都不会被下一轮复用。
    root.mkdir(parents=True, exist_ok=True)
    if any(root.iterdir()):
        raise ValueError(f'请给本轮运行指定空目录：{root}')
    photos = root / 'photos'
    photos.mkdir()
    sizes = [(1200, 800), (1600, 900), (920, 690), (1320, 660), (800, 800),
             (1260, 840), (900, 750), (1050, 700), (1280, 720),
             (600, 1000), (720, 1280), (810, 1080)]
    colors = ['#166597', '#a74056', '#137466', '#8150ae', '#ae621e', '#276079',
              '#427335', '#a43276', '#236bc6', '#3f429b', '#9e4836', '#188080']
    for index, ((width, height), color) in enumerate(zip(sizes, colors, strict=True), 1):
        image = Image.new('RGB', (width, height), color)
        draw = ImageDraw.Draw(image)
        radius = min(width, height) // 8
        draw.ellipse((width // 6 - radius, height // 5 - radius, width // 6 + radius,
                      height // 5 + radius), fill='#ffd17a')
        draw.polygon([(0, height), (width * 3 // 4, height // 4),
                      (width, height // 2), (width, height)], fill='#21324d')
        draw.rectangle((16, 16, width - 17, height - 17), outline='#eeeeee', width=7)
        font = ImageFont.truetype('arialbd.ttf', min(width, height) // 3)
        draw.text((width // 2, height // 2), f'{index:02}', font=font, anchor='mm', fill='white')
        image.save(photos / f'{index:02}.jpg', quality=94)
    (photos / '13-broken.jpg').write_bytes(b'corrupt jpeg fixture')

    settings = {'Version': 1, 'ThemeMode': theme, 'FollowAccentColor': False,
                'Startup': {'MinimizeToTrayOnClose': False}, 'Updates': {'AutoCheckUpdates': False},
                'Shell': {'LastPage': 'photolayout', 'Width': 1340, 'Height': 940, 'Maximized': False}}
    config = root / 'Local/MediaTools.WinUI/settings.json'
    config.parent.mkdir(parents=True)
    config.write_text(json.dumps(settings, ensure_ascii=False), encoding='utf-8')
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(('MEDIATOOLS_', 'MEDIA_TOOLS_'))}
    env.update(MEDIATOOLS_TEST_ROOT=str(root), MEDIATOOLS_PHOTO_LAYOUT_FIXTURE=str(photos),
               MEDIATOOLS_PHOTO_LAYOUT_VERIFY='1', MEDIATOOLS_UI_CAPTURE_PAGE='photolayout',
               MEDIATOOLS_DIAGNOSTICS_DIRECTORY=str(root / 'StartupDiagnostics'),
               MEDIA_TOOLS_DISABLE_UPDATES='1', MEDIA_TOOLS_TEST_NO_BOSSKEY='1')
    return env


def launch(root, command, env, timeout):
    name = 'PhotoLayout_' + uuid.uuid4().hex
    desktop = USER.CreateDesktopW(name, None, None, 0, 0x01ff, None)
    if not desktop:
        raise OSError('不能创建隔离桌面')
    try:
        process = create_process(name, command, env)
        print(datetime.now().astimezone().isoformat(), name, process.pid, root, flush=True)
        stop(process, timeout * 1000)
    finally:
        USER.CloseDesktop(desktop)


def verify_outputs(root):
    # 独立使用夹具原图的宽高比，按回放后的顺序核算每行高度与采样点。
    folder = root / 'photos'
    source = {}
    for i in range(1, 13):
        with Image.open(folder / f'{i:02}.jpg') as photo:
            source[i] = photo.width / photo.height, photo.getpixel((photo.width // 2, photo.height // 8))
    cases = [
        ('横拼', [[2, 3, 4, 5, 6, 7, 8, 9, 1]]), ('横拼', [[10, 11, 12]]),
        ('竖拼', [[i] for i in (3, 4, 5, 6, 7, 8, 9, 1, 2)]), ('竖拼', [[10], [11], [12]]),
        ('网格', [[5, 6, 7], [8, 9, 1], [2, 3, 4]]), ('网格', [[10, 11], [12]]),
        ('等高行', [[6, 7, 8], [9, 1, 2], [3, 4, 5]]), ('等高行', [[10, 11], [12]])
    ]
    outputs = sorted((folder / '拼版输出').glob('*.jpg'))
    if len(outputs) != len(cases):
        raise ValueError(f'期望 8 张，实际 {len(outputs)} 张')
    for path, (mode, rows) in zip(outputs, cases, strict=True):
        with Image.open(path) as result:
            top = 0
            for row in rows:
                ratios = [source[i][0] for i in row]
                if mode == '网格':
                    ratios = [1] * len(rows[0])
                height = (1200 - 8 * (len(ratios) - 1)) / sum(ratios)
                left = 0
                for i in row:
                    width = height if mode == '网格' else height * source[i][0]
                    sample = result.getpixel((round(left + width / 2), round(top + height / 8)))
                    if max(abs(a - b) for a, b in zip(sample, source[i][1])) > 24:
                        raise ValueError(f'{path.name} 图 {i} 取样 {sample} 与原色 {source[i][1]} 不符')
                    left += width + 8
                top += height + 8
            expected = (1200, round(top - 8))
            if result.size != expected:
                raise ValueError(f'{path.name} 尺寸 {result.size} 预期 {expected}')
            print('PASS', mode, path.name, result.size, '逐格色样', rows)
    logs = ''.join(p.read_text(encoding='utf-8-sig') for p in (root / 'Logs').glob('*.log'))
    if 'FATAL' in logs:
        raise ValueError('出现 FATAL')
    lines = logs.splitlines()
    explorer = next((line for line in lines if '自动打开资源管理器并定位' in line), None)
    suppressed = next((line for line in lines if 'SUPPRESSED Explorer external desktop side effect' in line), None)
    if explorer is not None and 'PID=' not in explorer:
        raise ValueError('资源管理器启动记录缺少 PID')
    if explorer is None and suppressed is None:
        raise ValueError('缺少资源管理器启动记录或验证专用抑制标记')
    print('PASS FATAL=0', explorer or suppressed)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--exe', type=Path, required=True)
    parser.add_argument('--root', type=Path, required=True)
    parser.add_argument('--theme', choices=('Light', 'Dark'), default='Light')
    parser.add_argument('--timeout', type=int, default=120)
    args = parser.parse_args()
    app = args.exe.resolve(strict=True)
    directory = args.root.resolve()
    launch(directory, [app], prepare(directory, args.theme), args.timeout)
    log = directory / 'verify.log'
    if not log.is_file() or not log.read_text(encoding='utf-8').strip().endswith('PASS_PHOTOLAYOUT_UI'):
        raise RuntimeError(f'拼版页自检未通过，详见 {log}')
    verify_outputs(directory)
    print(log, flush=True)
