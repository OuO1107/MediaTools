"""Cua 驱动 VDD 真机录像，保存原始 PTS 与逐动作多帧联系表。"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import time
import io
import ctypes
import re
import sys
from datetime import datetime

from PIL import Image, ImageChops, ImageStat, ImageDraw
from verify_studio_phase6_ui import VirtualUI, OUT as PHASE
from studio_virtual_display import virtual_display

ROOT = Path(__file__).resolve().parents[1]
OUT = PHASE / 'motion-videos'
DRIVER = Path(r'D:\muse\cua-driver\cua-driver.cmd')


def stamp():
    return datetime.now().astimezone().isoformat(timespec='seconds')


def driver(method, payload):
    result = subprocess.run([os.environ['COMSPEC'], '/d', '/c', str(DRIVER), 'call', method],
                            input=json.dumps(payload).encode(), capture_output=True,
                            creationflags=subprocess.CREATE_NO_WINDOW, timeout=30)
    text = result.stdout.decode('utf-8-sig')
    if result.returncode:
        raise RuntimeError(text + result.stderr.decode('utf-8', errors='replace'))
    response = json.loads(text)
    if 'error' in response:
        raise RuntimeError(str(response))
    return response


class Recorder:
    def __init__(self, ui, name):
        self.ui, self.name, self.events = ui, name, []
        self.geometry = ui.geometry()
        self.ffmpeg, self.ffprobe = shutil.which('ffmpeg'), shutil.which('ffprobe')
        assert self.ffmpeg and self.ffprobe, '缺少 FFmpeg / ffprobe'

    def __enter__(self):
        state = self.ui.state('motion-preflight')
        self.ui.element(state, element_id='NavHome')
        ctypes.windll.winmm.timeBeginPeriod(1)
        left, top, right, bottom = self.geometry['physical_rect']
        self.log = (OUT / (self.name + '-ffmpeg.log')).open('wb')
        self.started = time.monotonic() + 1
        self.process = subprocess.Popen([self.ffmpeg, '-hide_banner', '-y', '-f', 'gdigrab',
            '-framerate', '60', '-draw_mouse', '0', '-offset_x', str(left), '-offset_y', str(top),
            '-video_size', f'{right-left}x{bottom-top}', '-thread_queue_size', '1024', '-i', 'desktop',
            '-ss', '1', '-an', '-c:v', 'libx264', '-pix_fmt', 'yuv444p', '-preset', 'ultrafast', '-crf', '18', '-threads', '2',
            '-fps_mode', 'passthrough', str(OUT / (self.name + '.mp4'))],
            stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=self.log,
            creationflags=subprocess.CREATE_NO_WINDOW | subprocess.HIGH_PRIORITY_CLASS)
        time.sleep(2)
        assert self.process.poll() is None, '录像启动失败，见 ffmpeg 日志'
        return self

    def action(self, label, callback, wait=.9):
        before = time.monotonic() - self.started
        result = callback()
        after = time.monotonic() - self.started
        self.events.append({'label': label, 'dispatch_seconds': before, 'returned_seconds': after,
                            'timing_note': '调用区间；不是已测视觉触发帧'})
        time.sleep(wait)
        return result

    def element(self, state, element_id=None, label=None, role=None):
        if element_id:
            match = re.search(r'\[(\d+)\][^\n]*\bid=' + re.escape(element_id) + r'(?:\s|\])', state['tree_markdown'])
            assert match, '找不到控件：' + element_id
            return next(item for item in state['elements'] if item['element_index'] == int(match[1]))
        try:
            return self.ui.element(state, label=label, role=role)
        except StopIteration:
            text_item = next(item for item in state['elements'] if item.get('label') == label and item.get('role') == 'Text')
            return next(item for item in state['elements'] if item['element_index'] == text_item['parent_index'])

    def hover(self, element_id=None, label=None, role=None):
        state = self.ui.state('motion-hover-target')
        item = self.element(state, element_id, label, role)
        if 'frame' not in item and 'screenshot_frame' not in item:
            scroll = next(element for element in state['elements'] if element.get('role') == 'ScrollBar')
            self.ui.call('motion-scroll-visible', 'set_value', element_token=scroll['element_token'], value='100')
            state = self.ui.state('motion-hover-after-scroll')
            item = self.element(state, element_id, label, role)
        frame = item.get('frame') or item.get('screenshot_frame')
        x, y = frame['x'] + frame['w'] / 2, frame['y'] + frame['h'] / 2
        display = virtual_display()
        assert display.get('is_primary'), 'Cua 桌面坐标仅支持主显示器；当前主显示器不是 VDD，停止'
        left, top, right, bottom = display['work']
        assert left <= x < right and top <= y < bottom, 'hover 目标越出 VDD'
        driver('get_desktop_state', {'session': 'studio-motion', 'max_image_dimension': 0,
            'screenshot_out_file': str(OUT / 'hover-coordinate-source.png')})
        return self.action('hover-' + (element_id or label), lambda: driver('move_cursor',
            {'scope': 'desktop', 'session': 'studio-motion', 'x': x - display['monitor'][0],
             'y': y - display['monitor'][1]}))

    def click(self, element_id=None, label=None, role=None):
        state = self.ui.state('motion-click-target')
        item = self.element(state, element_id, label, role)
        return self.action('click-' + (element_id or label), lambda: self.ui.call('motion-click',
            'click', element_token=item['element_token']))

    def nav(self, page):
        return self.click(element_id='Nav' + page)

    def __exit__(self, kind, value, traceback):
        time.sleep(.7)
        self.process.communicate(b'q', timeout=30)
        self.log.close()
        ctypes.windll.winmm.timeEndPeriod(1)
        metadata = self.analyze()
        metadata['action_error'] = str(value) if value else None
        (OUT / (self.name + '-report.json')).write_text(json.dumps(metadata, ensure_ascii=False, indent=2), encoding='utf-8')
        return False

    def analyze(self):
        video = OUT / (self.name + '.mp4')
        probe = json.loads(subprocess.check_output([self.ffprobe, '-v', 'error', '-select_streams', 'v:0',
            '-show_streams', '-show_frames', '-show_entries',
            'stream=width,height,avg_frame_rate,r_frame_rate,nb_frames,duration:frame=best_effort_timestamp_time,pkt_duration_time',
            '-of', 'json', str(video)], creationflags=subprocess.CREATE_NO_WINDOW))
        pts = [float(frame['best_effort_timestamp_time']) for frame in probe['frames']]
        deltas = [after-before for before, after in zip(pts, pts[1:])]
        stream = probe['streams'][0]
        fps = (len(pts)-1)/(pts[-1]-pts[0]) if len(pts)>1 else 0
        report = {'at': stamp(), 'video': str(video), 'geometry': self.geometry, 'stream': stream,
            'frames': len(pts), 'pts_duration': pts[-1]-pts[0], 'measured_capture_fps': fps,
            'pts_monotonic': all(delta > 0 for delta in deltas),
            'max_pts_interval': max(deltas, default=0),
            'capture_60fps_pass': abs(fps-60)<.2 and max(deltas, default=0)<.034,
            'events': self.events, 'status': 'CAPTURED_NOT_FULL_MOTION_ACCEPTANCE',
            'limitation': '60fps 采集与像素变化不等于应用60fps呈现，也不证明全部曲线匹配。'}
        (OUT / (self.name + '-pts.json')).write_text(json.dumps(pts), encoding='utf-8')
        rows = []
        assert self.events, '录制没有完成任何动作；拒绝生成空白联系表'
        for index, event in enumerate(self.events):
            snapshots = []
            offsets = [fraction * (event['returned_seconds'] - event['dispatch_seconds'] + .6)
                       for fraction in (0, .2, .4, .6, .8, 1)]
            for offset in offsets:
                position = min(pts[-1], event['dispatch_seconds'] + offset)
                result = subprocess.run([self.ffmpeg, '-v', 'error', '-ss', str(position), '-i', str(video),
                    '-frames:v', '1', '-f', 'image2pipe', '-vcodec', 'png', '-'],
                    capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW, check=True)
                snapshots.append(Image.open(io.BytesIO(result.stdout)).convert('RGB'))
            event['pixel_differences'] = [round(sum(ImageStat.Stat(ImageChops.difference(snapshots[0], image)).mean)/3, 4) for image in snapshots]
            row = Image.new('RGB', (3600, 440), '#17171b')
            draw = ImageDraw.Draw(row)
            draw.text((5, 2), f'{index+1:02} {event["label"]}', fill='white')
            for column, (image, offset) in enumerate(zip(snapshots, offsets)):
                image.thumbnail((594, 400), Image.Resampling.LANCZOS)
                row.paste(image, (column*600, 29))
                draw.text((column*600+5, 16), f'+{offset*1000:.0f}ms', fill='#bbbbbb')
            rows.append(row)
        sheet = Image.new('RGB', (3600, len(rows)*440), '#17171b')
        for index, row in enumerate(rows): sheet.paste(row, (0, index*440))
        contact = OUT / (self.name + '-frames.png')
        sheet.save(contact)
        report['contact_sheet'] = {'path': str(contact), 'size': list(sheet.size), 'bytes': contact.stat().st_size}
        assert contact.stat().st_size >= 200000, '联系表内容过少，需要复核动作与抽帧'
        decoded = subprocess.run([self.ffmpeg, '-v', 'error', '-i', str(video), '-vf', 'scale=180:120',
            '-fps_mode', 'passthrough', '-f', 'rawvideo', '-pix_fmt', 'gray', '-'], capture_output=True,
            creationflags=subprocess.CREATE_NO_WINDOW, check=True).stdout
        size = 180 * 120
        assert len(decoded) == len(pts) * size, '解码帧数与原始 PTS 帧数不一致'
        changes = []
        for offset in range(size, len(decoded), size):
            before = Image.frombytes('L', (180, 120), decoded[offset-size:offset])
            after = Image.frombytes('L', (180, 120), decoded[offset:offset+size])
            changes.append(round(ImageStat.Stat(ImageChops.difference(before, after)).mean[0], 6))
        report['adjacent_frames'] = {'pairs': len(changes), 'changed_pairs': sum(value > 0 for value in changes),
                                    'max_mean_pixel_delta': max(changes, default=0)}
        report['status'] = 'PASS' if report['capture_60fps_pass'] and any(changes) else 'FAIL'
        return report


def run_case(ui, case):
    if case == 1:
        with Recorder(ui, '01-nav-stagger') as record:
            for page in ('Home', 'Ingest', 'Sorter', 'Timeline', 'Lut', 'BossKey', 'Settings'):
                record.nav(page)
            record.hover('NavHome'); record.hover('StudioSearch'); record.hover('NavSettings')
    elif case == 2:
        ui.navigate('Home', 'motion-command-home')
        with Recorder(ui, '02-ctrlk-toast') as record:
            record.action('ctrl-k-open', lambda: ui.call('command-open', 'hotkey', keys=['ctrl', 'k']))
            record.hover(label='素材整理', role='ListItem')
            record.click(label='素材整理', role='ListItem')
            record.click('NavHome')
            record.nav('Settings')
            settings = Path(os.environ['LOCALAPPDATA']) / 'MediaTools/MediaTools.WinUI/settings.json'
            kernel = ctypes.windll.kernel32
            kernel.CreateFileW.restype = ctypes.c_void_p
            handle = kernel.CreateFileW(str(settings), 0x80000000, 1, None, 3, 0, None)
            assert handle != ctypes.c_void_p(-1).value
            try:
                record.click('ThemeLight')
            finally:
                kernel.CloseHandle(ctypes.c_void_p(handle))
            time.sleep(3.5)
    elif case == 3:
        ui.navigate('Home', 'motion-home')
        with Recorder(ui, '03-home-hover-btn') as record:
            for element in ('SorterTile', 'IngestTile', 'LutTile', 'DraftTile', 'BossTile', 'StudioTheme', 'NavHome'):
                record.hover(element)
    elif case == 4:
        ui.navigate('Settings', 'motion-settings')
        with Recorder(ui, '04-switches-settings-accent') as record:
            for element in ('AccentFollowToggle', 'AccentFollowToggle'): record.click(element)
            for element in ('AccentYellowButton', 'AccentBlueButton', 'AccentColorPickerButton'): record.hover(element)
            record.click('AccentYellowButton')
            state = ui.state('motion-hex-target')
            if not any(element.get('automation_id') == 'AccentHexBox' for element in state['elements']) and 'id=AccentHexBox' not in state['tree_markdown']:
                scrollbar = next(element for element in state['elements'] if element.get('role') == 'ScrollBar')
                ui.call('motion-hex-scroll', 'set_value', element_token=scrollbar['element_token'], value='100')
                state = ui.state('motion-hex-target-bottom')
            item = record.element(state, element_id='AccentHexBox')
            record.action('custom-yellow-preview', lambda: ui.call('motion-hex', 'set_value', element_token=item['element_token'], value='#F9FF20'))
            record.click('ThemeDark')
    elif case == 5:
        ui.navigate('BossKey', 'motion-boss')
        with Recorder(ui, '05-bosskey-blur-rec') as record:
            record.click(label='录制热键 Ctrl', role='Button'); time.sleep(3)
            record.action('cancel-recording', lambda: ui.call('cancel-recording', 'press_key', key='escape'))
            record.hover(label='录制热键 Ctrl', role='Button')
    elif case == 6:
        ui.navigate('Sorter', 'motion-sorter')
        with Recorder(ui, '06-sorter-lut-timeline') as record:
            record.click('AdvancedExpander'); record.click('AdvancedExpander')
            record.nav('Lut')
            for element in ('ColorModeButton', 'LightModeButton', 'ColorValueText', 'LightValueText'):
                record.hover(element)
            record.nav('Timeline')
            record.click(label='输出目录与日志设置（默认草稿内 resolve_output）', role='Button')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--case', type=int, choices=range(1, 7))
    parser.add_argument('--width', type=int, default=960)
    parser.add_argument('--height', type=int, default=700)
    parser.add_argument('--analyze-only', action='store_true')
    args = parser.parse_args()
    OUT.mkdir(parents=True, exist_ok=True)
    names = ('01-nav-stagger', '02-ctrlk-toast', '03-home-hover-btn',
             '04-switches-settings-accent', '05-bosskey-blur-rec', '06-sorter-lut-timeline')
    if not args.analyze_only:
        launched = json.loads((PHASE / 'launch-placement.json').read_text(encoding='utf-8-sig'))
        ui = VirtualUI(launched['pid'], launched['hwnd'])
        ui.resize_virtual(args.width, args.height)
    try:
        for case in ([args.case] if args.case else range(1, 7)):
            if args.analyze_only:
                report_path = OUT / (names[case - 1] + '-report.json')
                previous = json.loads(report_path.read_text(encoding='utf-8'))
                recorder = Recorder.__new__(Recorder)
                recorder.name = names[case - 1]
                recorder.geometry = previous['geometry']
                recorder.events = previous['events']
                recorder.ffmpeg, recorder.ffprobe = shutil.which('ffmpeg'), shutil.which('ffprobe')
                refreshed = recorder.analyze()
                refreshed['action_error'] = previous.get('action_error')
                refreshed['captured_at'] = previous.get('captured_at', previous['at'])
                report_path.write_text(json.dumps(refreshed, ensure_ascii=False, indent=2), encoding='utf-8')
            else:
                run_case(ui, case)
    finally:
        names = ('01-nav-stagger', '02-ctrlk-toast', '03-home-hover-btn',
                 '04-switches-settings-accent', '05-bosskey-blur-rec', '06-sorter-lut-timeline')
        reports = [json.loads((OUT / (name + '-report.json')).read_text(encoding='utf-8'))
                   for name in names if (OUT / (name + '-report.json')).is_file()]
        report = {'at': stamp(), 'cases': reports, 'status': 'PASS' if len(reports) == 6 and all(row.get('status') == 'PASS' and not row.get('action_error') for row in reports) else 'FAIL',
            'unverified': ['老板键隐藏恢复真实触发', '整理扫描真实任务', '时间线转换亮度扫亮', '全部动效曲线逐帧量化', '按压Pointer事件', '系统动画关闭']}
        (OUT / 'motion-verify-report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        print(json.dumps({'videos': len(reports), 'capture_pass': sum(row['capture_60fps_pass'] for row in reports), 'report': str(OUT / 'motion-verify-report.json')}))
    return int(report['status'] != 'PASS')


if __name__ == '__main__':
    sys.exit(main())
