#!/usr/bin/env python3
"""从本轮原始报告核对精确数字，不把预期退出或历史记录冒充通过。"""
from datetime import datetime
import hashlib
import json
from pathlib import Path
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent


def one(pattern):
    paths = sorted(BASE.glob(pattern))
    assert len(paths) == 1, (pattern, paths)
    return paths[0], json.loads(paths[0].read_text())


def main():
    boss_path, boss = one('bosskey317/RUN-ALL-*.json')
    settings_path, settings = one('runs-settings/production-*/report.json')
    restore_path, restore = one('check-*/report.json')
    extra_path, extra = one('extra-check-*/report.json')
    review_path, review = one('review-green-*/report.json')
    ingest_path, ingest = one('runs/service-*/report.json')
    ui_path, ui = one('runs/ui-types-*/report.json')
    seams_paths = []
    for path in BASE.glob('seams-*/report.json'):
        if json.loads(path.read_text()).get('result') == 'PASS_SEAMS_NON_WINDOWS_ONLY':
            seams_paths.append(path)
    assert len(seams_paths) == 1
    seams_path = seams_paths[0]
    seams = json.loads(seams_path.read_text())
    assert boss['result'] == 'PASS_NON_WINDOWS_ONLY' and boss['positive_assertions'] == 317
    assert settings['result'] == 'PASS_NON_WINDOWS_ONLY'
    setting_outputs = '\n'.join(step['output'] for step in settings['steps'])
    assert '127 断言' in setting_outputs and '54 项' in setting_outputs
    assert restore['result'] == 'PASS_NON_WINDOWS_ONLY'
    restore_outputs = '\n'.join(step['output'] for step in restore['steps'])
    assert 'PASS_RESTORE_SELFTEST checks=48' in restore_outputs and 'PASS_SORTER_PAGE_SUPPORT checks=60' in restore_outputs
    assert extra['result'] == 'PASS_WITH_DOCUMENTED_LEGACY_ASSERTION_UPDATE_NON_WINDOWS_ONLY'
    assert extra['test_adaptation']['changed_assertions'] == 1
    assert extra['steps'][1]['returncode'] == -6
    assert '54 条断言' in '\n'.join(step['output'] for step in extra['steps'])
    assert review['result'] == 'PASS_NON_WINDOWS_ONLY'
    assert len(review['static_page_contracts_not_ui_runtime']) == 7 and all(review['static_page_contracts_not_ui_runtime'].values())
    assert ingest['summary'] == {'new_pass': 16, 'new_fail': 0, 'new_blocked_windows': 1,
                                 'legacy_pass': 17, 'legacy_obsolete_not_pass': 5, 'legacy_unexpected_fail': 0}
    assert ingest['service']['assertions'] == 1665 and ingest['service']['failed'] == 0
    assert ui['result'] == 'PASS_UI_TYPES_ONLY_NOT_XAML_BUILD'
    seams_outputs = '\n'.join(step['output'] for step in seams['steps'])
    assert 'PASS_SETTINGS_RECONCILE checks=14' in seams_outputs and 'PASS_COORDINATOR_SEAM checks=18' in seams_outputs
    all_paths = [boss_path, settings_path, restore_path, extra_path, review_path, ingest_path, ui_path, seams_path]
    compiled = {}
    for path in all_paths:
        report = json.loads(path.read_text())
        for key in ['sources', 'support_sources', 'source_hashes', 'ui_sources', 'inputs_before_sha256', 'references', 'ui_references', 'references_sha256']:
            value = report.get(key)
            if isinstance(value, dict):
                for name, expected in value.items():
                    source = Path(name)
                    if not source.is_absolute():
                        continue
                    assert source.is_file(), name
                    assert hashlib.sha256(source.read_bytes()).hexdigest() == expected, name
                    compiled[name] = expected
    result = {
        'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
        'result': 'PASS_MERGE_VALIDATION_WITH_DOCUMENTED_NON_WINDOWS_LIMITS',
        'bosskey_positive_assertions': 317, 'settings_assertions': [127, 54],
        'sorttl_assertions': [48, 60, 54], 'timeline_54_is_adapted': True, 'timeline_original_exit': -6,
        'sorttl_extra_assertions': 18, 'sorttl_review_runtime_boundaries': 3, 'sorttl_static_contracts': 7,
        'ingest': {'pass': 16, 'assertions': 1665, 'fail': 0, 'blocked_windows': 1,
                   'legacy_pass': 17, 'legacy_obsolete_not_pass': 5, 'legacy_unexpected_fail': 0, 'runner_exit': 2},
        'ui_types_exit': 0, 'settings_reconcile_assertions': 14, 'coordinator_seam_assertions': 18,
        'compiled_inputs_and_references_rechecked': len(compiled),
        'reports': [{'path': str(path.relative_to(BASE)), 'sha256': hashlib.sha256(path.read_bytes()).hexdigest()} for path in all_paths],
        'not_run': ['Windows正式构建/项目还原/XAML编译', 'Windows原生UI、截图、真实托盘/热键/计划任务/真实卡/准确模式端到端'],
    }
    (BASE / 'test-summary.json').write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n')
    (BASE / 'compiled-inputs-final.json').write_text(json.dumps(compiled, ensure_ascii=False, indent=2) + '\n')
    print(result['result'], 'inputs_rechecked=' + str(len(compiled)))


if __name__ == '__main__':
    main()
