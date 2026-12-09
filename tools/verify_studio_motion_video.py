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
import statistics
from datetime import datetime

from PIL import Image, ImageChops, ImageStat, ImageDraw
from verify_studio_phase6_ui import VirtualUI, OUT as PHASE
from studio_virtual_display import virtual_display
from studio_dxgi_capture import capture_target, capture_arguments
from studio_motion_fixture import settings_path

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
        self.checks = []
        self.geometry = ui.geometry()
        self.target = capture_target(self.geometry['physical_rect'])
        self.ffmpeg, self.ffprobe = shutil.which('ffmpeg'), shutil.which('ffprobe')
        assert self.ffmpeg and self.ffprobe, '缺少 FFmpeg / ffprobe'

    def __enter__(self):
        state = self.ui.state('motion-preflight')
        self.ui.element(state, element_id='NavHome')
        driver('set_agent_cursor_enabled', {'session': self.ui.scope['session'], 'enabled': False})
        ctypes.windll.winmm.timeBeginPeriod(1)
        self.log = (OUT / (self.name + '-ffmpeg.log')).open('wb')
        self.started = time.monotonic()
        self.process = subprocess.Popen([self.ffmpeg, '-hide_banner', '-y', *capture_arguments(self.target),
            str(OUT / (self.name + '.mp4'))],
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
        self.events.append({'label': 'hover-' + (element_id or label),
            'status': 'OS_BACKGROUND_HOVER_BOUNDARY',
            'reason': 'Cua 0.73.3 window move_cursor 仅移动代理浮层；desktop 会移动真实鼠标，禁止执行。'})

    def click(self, element_id=None, label=None, role=None):
        state = self.ui.state('motion-click-target')
        item = self.element(state, element_id, label, role)
        return self.action('click-' + (element_id or label), lambda: self.ui.call('motion-click',
            'click', element_token=item['element_token']))

    def key(self, key, element_id=None):
        arguments = {'key': key}
        if element_id:
            state = self.ui.state('motion-key-target')
            arguments['element_token'] = self.element(state, element_id=element_id)['element_token']
        try:
            return self.action('key-' + key, lambda: self.ui.call('motion-key', 'press_key', **arguments))
        except AssertionError as error:
            if element_id and 'background_unavailable' in str(error):
                self.events.append({'label': 'key-' + key + '-' + element_id,
                    'status': 'OS_BACKGROUND_INPUT_BOUNDARY', 'evidence': str(error),
                    'logic_evidence': str(PHASE / 'motion-state-selftest/result.json')})
            else:
                self.checks.append({'label': 'key-' + key, 'pass': False, 'evidence': str(error)})
            return None

    def check(self, label, passed, evidence):
        self.checks.append({'label': label, 'pass': bool(passed), 'evidence': evidence})

    def value(self, element_id, value):
        state = self.ui.state('motion-value-target')
        item = self.element(state, element_id=element_id)
        return self.action('value-' + element_id, lambda: self.ui.call('motion-value', 'set_value',
            element_token=item['element_token'], value=value))

    def nav(self, page):
        return self.click(element_id='Nav' + page)

    def __exit__(self, kind, value, traceback):
        time.sleep(.7)
        self.process.communicate(b'q', timeout=30)
        self.log.close()
        ctypes.windll.winmm.timeEndPeriod(1)
        metadata = self.analyze() if any('dispatch_seconds' in event for event in self.events) else {
            'at': stamp(), 'video': str(OUT / (self.name + '.mp4')), 'capture': self.target,
            'geometry': self.geometry, 'events': self.events, 'action_checks': self.checks,
            'capture_60fps_pass': False, 'status': 'FAIL', 'reason': '没有成功触发动作，禁止生成空白联系表冒充验收'}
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
            'action_checks': self.checks,
            'capture': self.target, 'encoder': 'h264_nvenc', 'dup_frames': False,
            'frames': len(pts), 'pts_duration': pts[-1]-pts[0], 'measured_capture_fps': fps,
            'pts_monotonic': all(delta > 0 for delta in deltas),
            'max_pts_interval': max(deltas, default=0),
            'capture_60fps_pass': False,
            'events': self.events, 'status': 'CAPTURED_NOT_FULL_MOTION_ACCEPTANCE',
            'limitation': '60fps 采集与像素变化不等于应用60fps呈现，也不证明全部曲线匹配。'}
        (OUT / (self.name + '-pts.json')).write_text(json.dumps(pts), encoding='utf-8')
        decoded = subprocess.run([self.ffmpeg, '-v', 'error', '-i', str(video),
            '-vf', 'crop=iw-110:ih-220:100:200,scale=180:120',
            '-fps_mode', 'passthrough', '-f', 'rawvideo', '-pix_fmt', 'gray', '-'], capture_output=True,
            creationflags=subprocess.CREATE_NO_WINDOW, check=True).stdout
        size = 180 * 120
        assert len(decoded) == len(pts) * size, '解码帧数与原始 PTS 帧数不一致'
        changes = []
        for offset in range(size, len(decoded), size):
            before = Image.frombytes('L', (180, 120), decoded[offset-size:offset])
            after = Image.frombytes('L', (180, 120), decoded[offset:offset+size])
            changes.append(round(ImageStat.Stat(ImageChops.difference(before, after)).mean[0], 6))
        active_results = []
        for event in self.events:
            if 'dispatch_seconds' not in event:
                continue
            candidates = [index for index in range(1, len(pts))
                          if event['dispatch_seconds'] - .25 <= pts[index] <= event['returned_seconds'] + .8
                          and changes[index - 1] > .02]
            clusters = []
            for index in candidates:
                if not clusters or pts[index] - pts[clusters[-1][-1]] > .08:
                    clusters.append([])
                clusters[-1].append(index)
            selected = max(clusters, key=lambda cluster: sum(changes[index - 1] for index in cluster), default=[])
            active_pts = [pts[index] for index in selected]
            intervals = [after - before for before, after in zip(active_pts, active_pts[1:])]
            measured = {'label': event['label'], 'changed_frames': len(active_pts),
                'region': '内容区，排除标题栏、左侧 Cua 叠层与概览实时时钟；差分均值大于 0.02 灰度级',
                'all_clusters': [[pts[cluster[0]], pts[cluster[-1]], len(cluster)] for cluster in clusters],
                'first_changed_pts': active_pts[0] if active_pts else None,
                'last_changed_pts': active_pts[-1] if active_pts else None,
                'median_interval_ms': statistics.median(intervals) * 1000 if intervals else None,
                'p95_interval_ms': sorted(intervals)[max(0, int(len(intervals) * .95 + .999999) - 1)] * 1000 if intervals else None,
                'max_interval_ms': max(intervals) * 1000 if intervals else None,
                'long_intervals': [{'before_pts': before, 'after_pts': after, 'interval_ms': (after - before) * 1000}
                                   for before, after in zip(active_pts, active_pts[1:]) if after - before >= .034],
                'active_60hz_pass': bool(intervals) and abs(statistics.median(intervals) - 1 / 60) < .003
                    and max(intervals) < .034}
            active_results.append(measured)
            event['visual_start_pts'] = max(0, (active_pts[0] - 1 / 60) if active_pts else event['dispatch_seconds'])
        report['active_windows'] = active_results
        rows = []
        assert self.events, '录制没有完成任何动作；拒绝生成空白联系表'
        for index, event in enumerate(self.events):
            if 'dispatch_seconds' not in event:
                continue
            snapshots = []
            offsets = [0, .08, .12, .24, .4, .7]
            for offset in offsets:
                position = min(pts[-1], event['visual_start_pts'] + offset)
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
        report['adjacent_frames'] = {'pairs': len(changes), 'changed_pairs': sum(value > 0 for value in changes),
                                    'max_mean_pixel_delta': max(changes, default=0)}
        report['capture_60fps_pass'] = bool(active_results) and all(item['active_60hz_pass'] for item in active_results)
        report['status'] = 'PASS' if report['capture_60fps_pass'] and all(item['pass'] for item in self.checks) else 'FAIL'
        return report


def run_case(ui, case):
    if case == 1:
        ui.navigate('Settings', 'motion-nav-precondition')
        with Recorder(ui, '01-nav-stagger') as record:
            for page in ('Home', 'Ingest', 'Sorter', 'Timeline', 'Lut', 'BossKey', 'Settings'):
                record.nav(page)
            record.hover('NavHome'); record.hover('StudioSearch'); record.hover('NavSettings')
    elif case == 2:
        ui.navigate('Home', 'motion-command-home')
        with Recorder(ui, '02-ctrlk-toast') as record:
            record.action('ctrl-k-open', lambda: ui.call('command-open', 'hotkey', keys=['ctrl', 'k']))
            before = ui.state('motion-command-before-arrow')
            record.key('down')
            after = ui.state('motion-command-after-arrow')
            record.check('command-keyboard-selection', before['tree_markdown'] != after['tree_markdown'],
                         'motion-command-before-arrow / motion-command-after-arrow')
            record.key('up')
            record.hover(label='素材整理', role='ListItem')
            record.click(label='素材整理', role='ListItem')
            record.click('NavHome')
            record.nav('Settings')
            settings = settings_path()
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
            record.key('space', element_id='StudioTheme')
            record.click('StudioTheme')
            record.click('StudioTheme')
    elif case == 4:
        ui.navigate('Settings', 'motion-settings')
        with Recorder(ui, '04-switches-settings-accent') as record:
            for element in ('AccentFollowToggle', 'AccentFollowToggle', 'CloseToTrayToggle', 'CloseToTrayToggle'):
                record.click(element)
            for element in ('AccentBlueButton', 'AccentTealButton', 'AccentOrangeButton', 'AccentVioletButton', 'AccentRoseButton', 'AccentYellowButton', 'AccentColorPickerButton'):
                record.hover(element)
            record.click('ThemeLight')
            record.click('ThemeDark')
            record.click('AccentYellowButton')
            state = ui.state('motion-hex-target')
            if not any(element.get('automation_id') == 'AccentHexBox' for element in state['elements']) and 'id=AccentHexBox' not in state['tree_markdown']:
                scrollbar = next(element for element in state['elements'] if element.get('role') == 'ScrollBar')
                ui.call('motion-hex-scroll', 'set_value', element_token=scrollbar['element_token'], value='100')
                state = ui.state('motion-hex-target-bottom')
            item = record.element(state, element_id='AccentHexBox')
            record.action('custom-yellow-preview', lambda: ui.call('motion-hex', 'set_value', element_token=item['element_token'], value='#EAB308'))
            record.click('AccentColorPickerButton')
            record.key('escape')
            record.click('ThemeDark')
    elif case == 5:
        ui.navigate('BossKey', 'motion-boss')
        with Recorder(ui, '05-bosskey-blur-rec') as record:
            record.click('HeaderStatusPill')
            state = ui.state('motion-boss-connected')
            if 'id=StartButton' in state['tree_markdown'] and record.element(state, element_id='StartButton').get('enabled', True):
                record.click('StartButton')
            deadline = time.monotonic() + 25
            while time.monotonic() < deadline:
                state = ui.state('motion-boss-ready')
                if record.element(state, element_id='ChooseWindowButton').get('enabled', True):
                    break
            record.click('ChooseWindowButton')
            state = ui.state('motion-boss-picker')
            record.value('WindowSearchBox', 'MediaTools Motion Isolated Target')
            state = ui.state('motion-boss-picker-filtered')
            candidates = [item for item in state['elements'] if item.get('role') == 'ListItem'
                          and 'Motion Isolated Target' in item.get('label', '')]
            assert len(candidates) == 1, state['tree_markdown']
            record.action('bind-isolated-target', lambda: ui.call('motion-boss-select', 'click', element_token=candidates[0]['element_token']))
            record.click(label='完成', role='Button')
            record.click('ToggleButton')
            state = ui.state('motion-boss-hidden')
            record.check('boss-real-hide', '已隐藏' in state['tree_markdown'], 'motion-boss-hidden')
            record.click('ToggleButton')
            state = ui.state('motion-boss-restored')
            record.check('boss-real-restore', '守护中' in state['tree_markdown'], 'motion-boss-restored')
            record.click(label='录制热键 Ctrl', role='Button'); time.sleep(3)
            record.click('HeaderStatusPill')
            record.click('RecordButton')
            record.key('space', element_id='HeaderStatusPill')
            record.hover(label='录制热键 Ctrl', role='Button')
            record.click('StopButton')
    elif case == 6:
        ui.navigate('Sorter', 'motion-sorter')
        with Recorder(ui, '06-sorter-lut-timeline') as record:
            record.click('ScanButton')
            deadline = time.monotonic() + 45
            while time.monotonic() < deadline:
                state = ui.state('motion-sorter-scan-state')
                if '扫描可复用' in state['tree_markdown']:
                    break
            record.check('real-sorter-scan', '扫描可复用' in state['tree_markdown'], 'motion-sorter-scan-state')
            record.click('AdvancedExpander')
            state = ui.state('motion-sorter-safe-options')
            record.check('sorter-delete-originals-option-disabled', not record.element(state, element_id='DeleteOriginalsToggle').get('selected', False),
                         'motion-sorter-safe-options；仅核验选项，不证明服务保留原件')
            if record.element(state, element_id='OpenOutputCheck').get('selected', False):
                record.click('OpenOutputCheck')
            record.click('AdvancedExpander')
            record.click('StartButton')
            deadline = time.monotonic() + 90
            while time.monotonic() < deadline:
                state = ui.state('motion-sorter-completed')
                if '整理完成。' in state['tree_markdown']:
                    break
            record.check('real-sorter-operation-completed', '整理完成。' in state['tree_markdown'], 'motion-sorter-completed；素材块必须另经联系表视觉验收')
            record.nav('Lut')
            for element in ('ColorModeButton', 'LightModeButton', 'ColorValueText', 'LightValueText'):
                record.hover(element)
            record.click('LightModeButton'); record.click('ColorModeButton')
            record.nav('Timeline')
            record.click(label='输出目录与日志设置（默认草稿内 resolve_output）', role='Button')
            state = ui.state('motion-timeline-output-setting')
            if record.element(state, element_id='OpenAfterBox').get('selected', False):
                record.click('OpenAfterBox')
            record.click('ScanButton')
            time.sleep(2)
            state = ui.state('motion-timeline-found')
            record.check('real-timeline-discovered', '真实转换样本' in state['tree_markdown'], 'motion-timeline-found')
            record.click('ConvertButton')
            time.sleep(3)
            state = ui.state('motion-timeline-completed')
            record.check('real-timeline-converted', '已生成达芬奇 XML' in state['tree_markdown'], 'motion-timeline-completed')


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
                recorder.target = previous['capture']
                recorder.events = previous['events']
                recorder.checks = previous.get('action_checks', [])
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
            'hover_boundary': 'OS_BACKGROUND_HOVER_BOUNDARY',
            'input_boundary': 'OS_BACKGROUND_INPUT_BOUNDARY',
            'logic_selftest': str(PHASE / 'motion-state-selftest/result.json'),
            'visual_review': str(OUT / 'visual-review.json'),
            'action_check_scope': 'action_checks 仅核验对应 UI 状态文本或选项；不替代动效视觉验收及文件系统完整性核验。',
            'unverified': ['全部动效曲线逐帧量化', '真实物理光标 hover 与按压Pointer事件',
                           '逐项视觉结论见 visual-review.json，未确认项禁止视为通过'],
            'measurement_note': '静止期零补帧，整段平均fps仅供记录；活跃窗口中位/P95/峰值与逐个长间隔全部保留，阈值未放宽。单次切页或IO唤醒是否构成峰值须结合联系表判读，不由脚本猜测。'}
        (OUT / 'motion-verify-report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        print(json.dumps({'videos': len(reports), 'capture_pass': sum(row['capture_60fps_pass'] for row in reports), 'report': str(OUT / 'motion-verify-report.json')}))
    return int(report['status'] != 'PASS')


if __name__ == '__main__':
    sys.exit(main())
