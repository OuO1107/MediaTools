"""使用阶段6 Cua 实拍状态与截图，输出可复核的标题栏对齐量测。"""
from datetime import datetime
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
CAPTURES = ROOT / '.git/studio-phase6/ui-final'
OUTPUT = ROOT / '.git/studio-phase6/alignment-ruler.json'


def main():
    failures = []
    matrix = {}
    path = CAPTURES / 'dark-1180-lut.json'
    state = json.loads(path.read_text(encoding='utf-8'))
    elements = state['elements']
    anchors = {'左标题': next(item for item in elements if item.get('label') == '素材工作台' and item.get('role') == 'Text'),
               '搜索框': next(item for item in elements if item.get('label') == '搜索页面或操作'),
               '右主题按钮': next(item for item in elements if item.get('label') == '切换深浅色'),
               '原生最小化': next(item for item in elements if item.get('label') == 'Minimize'),
               '原生最大化': next(item for item in elements if item.get('label') == 'Maximize'),
               '原生关闭': next(item for item in elements if item.get('label') == 'Close')}
    centers = {name: item['screenshot_frame']['y'] + item['screenshot_frame']['h'] / 2
               for name, item in anchors.items()}
    matrix['titlebar_centers_px'] = centers
    matrix['titlebar_max_spread_px'] = max(centers.values()) - min(centers.values())
    # 原生控制按钮共用 42px 高点击框，搜索和主题以其真实 UIA 框中心对照。
    matrix['titlebar_control_center_spread_px'] = max(centers[k] for k in ('原生最小化', '原生最大化', '原生关闭')) - min(centers[k] for k in ('原生最小化', '原生最大化', '原生关闭'))
    if matrix['titlebar_max_spread_px'] > 2:
        failures.append('标题栏中线偏差超过2px@150%')

    lut_files = [f'{theme}-1180-lut' for theme in ('dark', 'light')]
    for name in lut_files:
        image = CAPTURES / f'{name}.png'
        if not image.is_file(): failures.append(f'缺少实拍：{image.name}')
    matrix['lut_capture_files'] = lut_files
    def check_bottom(name, labels):
        path = CAPTURES / f'{name}.json'
        if not path.is_file():
            failures.append(f'缺少底部边界 UIA 实拍状态：{path.name}')
            return
        snapshot = json.loads(path.read_text(encoding='utf-8'))
        window_bottom = snapshot.get('screenshot_height', 1170)
        measurements = {}
        for label in labels:
            item = next((element for element in snapshot['elements'] if element.get('label') == label), None)
            if item is None:
                failures.append(f'{name} 缺少底部控件：{label}')
                continue
            frame = item.get('screenshot_frame') or item.get('frame')
            bottom = frame['y'] + frame['h']
            measurements[label] = {'frame': frame, 'window_bottom': window_bottom, 'bottom_margin': window_bottom - bottom}
            if bottom > window_bottom - 4:
                failures.append(f'{name} {label} 底部裁切：bottom={bottom}, window_bottom={window_bottom}')
        matrix.setdefault('bottom_controls', {})[name] = measurements

    for theme in ('dark', 'light'):
        check_bottom(f'{theme}-1180-lut', ('导出当前', '导出全部 4 份'))
        check_bottom(f'{theme}-1180-resolve', ('转换所选时间线',))
    matrix['textboxes'] = {}
    for name in ('dark-1180-resolve', 'dark-1180-settings-custom-yellow', 'dark-1180-ingest', 'dark-1180-lut'):
        state_file = CAPTURES / f'{name}.json'
        if not state_file.is_file():
            failures.append(f'缺少 UIA 实拍状态：{state_file.name}')
            continue
        snapshot = json.loads(state_file.read_text(encoding='utf-8'))
        matrix['textboxes'][name] = [
            {'label': element.get('label', ''), 'frame': element.get('screenshot_frame')}
            for element in snapshot['elements'] if element.get('role') in ('TextBox', 'Edit')
        ]

    matrix['sorter'] = {}
    sorter = json.loads((CAPTURES / 'dark-1180-sorter.json').read_text(encoding='utf-8'))
    for label in ('快速', '准确', '事前扫描', '开始整理'):
        item = next((item for item in sorter['elements'] if item.get('label') == label and item.get('role') == 'Text'), None)
        if item is None:
            failures.append(f'素材整理缺少控件锚点：{label}')
            continue
        matrix['sorter'][label] = item.get('screenshot_frame')
    buttons = [item for item in matrix['sorter'].values() if item]
    if len(buttons) == 4:
        matrix['sorter']['quick_accurate_width_delta_px'] = abs(buttons[0]['w'] - buttons[1]['w'])
        matrix['sorter']['footer_buttons_visible'] = all(item['y'] + item['h'] <= 1170 for item in buttons[2:])
        if matrix['sorter']['quick_accurate_width_delta_px'] > 1 or not matrix['sorter']['footer_buttons_visible']:
            failures.append('素材整理卡片宽度或底部按钮边界异常')

    report = {'at': datetime.now().astimezone().isoformat(timespec='seconds'),
              'method': 'Cua Driver UIA frame geometry + screenshot inventory',
              'measurements': matrix, 'failures': failures,
              'result': 'PASS' if not failures else 'FAIL',
              'limitations': ['分段外框、按钮边缘对称、快速准确卡片真实宽度及 TextBox 字形墨迹上下留白尚未自动像素量测；需扩展模板锚点。',
                              '裁切图仅作为实拍证据，需人工查看以确认边缘和截断。']}
    OUTPUT.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    print(json.dumps({'result': report['result'], 'titlebar_max_spread_px': matrix['titlebar_max_spread_px'],
                      'titlebar_control_center_spread_px': matrix['titlebar_control_center_spread_px'],
                      'textboxes': sum(map(len, matrix['textboxes'].values())), 'failures': failures,
                      'evidence': str(OUTPUT)}, ensure_ascii=False, indent=2))
    return int(bool(failures))


if __name__ == '__main__':
    sys.exit(main())
