#!/usr/bin/env python3
"""汇总本轮实跑证据；核对原业务断言不改、旧等价合同明确替代。"""
from datetime import datetime
import hashlib
import json
from pathlib import Path
import re
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def load(path):
    return json.loads(path.read_text())


def latest(pattern):
    return sorted(BASE.glob(pattern))[-1]


def main():
    aggregate_path = latest('regression-*/report.json')
    aggregate = load(aggregate_path)
    assert aggregate['result'] == 'EXPECTED_EXITS_RECORDED_NOT_ALL_TESTS_GREEN'
    restore_path = latest('check-*/report.json')
    restore = load(restore_path)
    outputs = '\n'.join(step['output'] for step in restore['steps'])
    assert 'PASS_RESTORE_SELFTEST checks=48' in outputs and 'PASS_SORTER_PAGE_SUPPORT checks=60' in outputs
    assert restore['result'] == 'PASS_NON_WINDOWS_ONLY'
    service_path = latest('runs/service-*/report.json')
    service = load(service_path)
    assert service['summary'] == {'new_pass': 16, 'new_fail': 0, 'new_blocked_windows': 1,
                                  'legacy_pass': 17, 'legacy_obsolete_not_pass': 5, 'legacy_unexpected_fail': 0}
    assert service['service']['assertions'] == 1665 and service['input_drift'] == []
    ui_path = latest('runs/ui-types-*/report.json')
    ui = load(ui_path)
    assert ui['result'] == 'PASS_UI_TYPES_ONLY_NOT_XAML_BUILD' and ui['input_drift'] == []
    positives = [p for p in sorted(BASE.glob('after-*/report.json'))
                 if load(p)['result'] == 'PASS_REPORT_ISOLATION_AND_BUTTON_SOURCE_ONLY']
    assert positives
    positive_path = positives[-1]
    positive = load(positive_path)
    for name, digest in positive['source_sha256'].items():
        assert sha(Path(name)) == digest, '定向报告输入已漂移：' + name
    assert positive['button']['pass'] and not positive['button_baseline']['pass']
    runtime = next(step['output'] for step in positive['steps'] if step['label'] == 'runtime')
    fields = dict(re.findall(r'^([a-z_]+)=(.+)$', runtime, re.MULTILINE))
    for path_key, hash_key in [('first_path', 'first_hash_after_second_run'), ('second_path', 'second_hash')]:
        assert sha(Path(fields[path_key])).upper() == fields[hash_key]
    assert fields['first_hash_before'] == fields['first_hash_after_second_run']
    assert Path(fields['first_path']).name[:32] == Path(fields['second_path']).name[:32]
    assert sha(Path(fields['first_preserved_path'])) == sha(Path(fields['first_path']))
    assert sha(Path(fields['second_preserved_path'])) == sha(Path(fields['second_path']))
    assert 'PASS assertions=20' in runtime and 'STRESS_UNIQUE_REPORTS=96' in runtime
    scope_path = latest('scope-final-*/report.json')
    scope = load(scope_path)
    assert scope['result'] == 'PASS_SCOPE_AND_STATIC_ONLY'
    rel = 'src/MediaTools.Modules/Sorter/SorterService.cs'
    def old_equivalence(text):
        for line in ['        // 仅暴露本批已经返回的报告路径，清单收尾抛错时供跑后留存；不改变整理流程。\n',
                     '        public string LastReportPath { get; private set; } = string.Empty;\n',
                     '            LastReportPath = string.Empty;\n',
                     '                                LastReportPath = result.ReportPath;\n',
                     '                LastReportPath = result.ReportPath;\n']:
            text = text.replace(line, '')
        old = BASE.parent / 'tid-xc-winui-reconcile-1129r2/backups' / rel
        return text == old.read_text()
    assert old_equivalence((BASE / 'backups' / rel).read_text())
    assert not old_equivalence((ROOT / rel).read_text())
    result = {
        'task_id': 'tid-xc-winui-reconcile-1129r4', 'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
        'result': 'TWO_DEFECTS_FIXED_LOCAL_EVIDENCE_ONLY_WINDOWS_ACCEPTANCE_PENDING',
        'restore': {'checks_pass': 48, 'sorter_regression_checks_pass': 60, 'ui_types_rc': 0},
        'ingest': {**service['summary'], 'assertions': 1665, 'runner_rc': 2},
        'ingest_ui_types_rc': 0, 'collision': fields,
        'report_isolation_assertions': 20, 'stress_reports_unique': 96,
        'button_source_checks_pass': 6, 'button_state_model_pass': 4,
        'button_baseline_model_fail': 2,
        'legacy_source_equivalence': {
            'source': 'r3/verify_integration.py:28-35', 'before': True, 'after': False,
            'classification': 'OBSOLETE_SOURCE_EQUIVALENCE_REPLACED_NOT_PASS',
            'reason': '旧合同只准 LastReportPath 五行；本单授权修改 WriteReport，故改用本单精确差异合同。未执行或改写 r3 的整套 integration runner。',
            'replacement': str(scope_path.relative_to(BASE)), 'replacement_checks': scope['checks']},
        'unchanged_legacy_failures': [{'name': case['name'], 'classification': case.get('classification'),
                                        'reason': case.get('reason'), 'error': case.get('error')}
                                       for case in service['legacy']['cases'] if case['result'] != 'PASS'],
        'process_failures': [{'report': str(path.relative_to(BASE)), 'result': load(path)['result'],
                              'error': load(path).get('error')}
                             for path in sorted(BASE.glob('after-*/report.json')) if path not in positives],
        'reports': [{'path': str(path.relative_to(BASE)), 'sha256': sha(path)}
                    for path in [aggregate_path, restore_path, service_path, ui_path, positive_path, scope_path]],
        'not_run': ['Windows原生UI/截图', 'MSBuild/WinUI/XAML/全量构建/依赖还原', '真实卡/准确模式Python实际搬运'],
        'memory_writeback': '围栏未授权状态板/journal/WORKLOG/成员记忆；未写。新确认事实就地记录 README 与交付。',
    }
    output = BASE / 'test-summary.json'
    with output.open('x') as stream:
        stream.write(json.dumps(result, ensure_ascii=False, indent=2) + '\n')
    print(json.dumps({key: result[key] for key in ['result', 'restore', 'ingest', 'ingest_ui_types_rc', 'button_source_checks_pass', 'button_state_model_pass']}, ensure_ascii=False))
    print('最终定向证据：', positive_path)
    print('第一批：', fields['first_path'], fields['first_hash_after_second_run'])
    print('第二批：', fields['second_path'], fields['second_hash'])


if __name__ == '__main__':
    main()
