#!/usr/bin/env python3
"""核对本单三件产品差异、基线不漂移、runner 来源与 Python 语法；不写围栏外。"""
from datetime import datetime
import argparse
import difflib
import hashlib
import json
from pathlib import Path
import subprocess
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
FENCES = {
    'src/MediaTools.Modules/Sorter/SorterService.cs',
    'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs',
    'winui/src/MediaTools.WinUI/Pages/SorterPageSupport.cs',
}


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest() if path.is_file() else None


def git(*args):
    return subprocess.check_output(['git', '--no-optional-locks', *args], cwd=ROOT)


def untracked_paths(status):
    return {line[3:].decode() for line in status.split(b'\0') if line.startswith(b'?? ')}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--label', required=True)
    args = parser.parse_args()
    work = BASE / ('scope-' + args.label + '-' + datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f'))
    work.mkdir()
    baseline = json.loads((BASE / 'baseline.json').read_bytes().decode('utf-8'))
    changed = {path for path, digest in baseline['tracked_sha256'].items() if sha(ROOT / path) != digest}
    status = git('status', '--porcelain=v1', '-z', '--untracked-files=all')
    old_untracked = untracked_paths((BASE / 'status-before.z').read_bytes())
    new_untracked = untracked_paths(status) - old_untracked
    prefix = str(BASE.relative_to(ROOT)) + '/'
    escaped = sorted(path for path in new_untracked if not path.startswith(prefix) and '.deja' not in Path(path).parts)
    checks = {'tracked_changes_exactly_three_fences': changed == FENCES, 'new_files_outside_evidence': not escaped}
    backups = []
    for record in baseline['backups']:
        actual = sha(BASE / record['backup'])
        backups.append({'path': record['path'], 'sha256': actual, 'matches_before': actual == record['sha256']})
    checks['three_backups_intact'] = all(item['matches_before'] for item in backups)
    provenance = json.loads((BASE / 'runner-provenance.json').read_bytes().decode('utf-8'))
    checks['business_test_inputs_unchanged'] = all(sha(Path(path)) == digest for path, digest in provenance['unchanged_business_test_sources'].items())
    checks['r3_runner_inputs_unchanged'] = all(sha(Path(item['source'])) == item['source_sha256'] for item in provenance['runners'])
    service_path = 'src/MediaTools.Modules/Sorter/SorterService.cs'
    old_service = (BASE / 'backups' / service_path).read_bytes().decode('utf-8')
    new_service = (ROOT / service_path).read_bytes().decode('utf-8')
    start = '        private static string WriteReport('
    end = '        private static string Csv('
    def outside_report(text):
        return text[:text.index(start)] + text[text.index(end):]
    checks['service_outside_write_report_byte_equivalent'] = outside_report(old_service) == outside_report(new_service)
    def csv_builder(text):
        begin = text.index('                StringBuilder sb = new StringBuilder();', text.index(start))
        finish = text.index('                }', begin) + len('                }')
        return text[begin:finish]
    checks['csv_columns_and_rows_unchanged'] = csv_builder(old_service) == csv_builder(new_service)
    checks['report_unique_and_exclusive_create'] = 'Guid.NewGuid().ToString("N")' in new_service[new_service.index(start):new_service.index(end)] and 'FileMode.CreateNew' in new_service[new_service.index(start):new_service.index(end)]
    page_path = 'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs'
    page_delta = '                // EndOperation 已按旧清单刷新过；同步后再按当前清单更新撤销入口。\n                UpdateControls();\n'
    old_page = (BASE / 'backups' / page_path).read_bytes().decode('utf-8')
    new_page = (ROOT / page_path).read_bytes().decode('utf-8')
    checks['page_only_scan_completion_delta'] = new_page.count(page_delta) == 1 and new_page.replace(page_delta, '') == old_page
    support_path = 'winui/src/MediaTools.WinUI/Pages/SorterPageSupport.cs'
    support_delta = '                // 服务源名已带唯一批次标识；完整保留，再加留存标识以支持同一批重复留存。\n'
    old_support = (BASE / 'backups' / support_path).read_bytes().decode('utf-8')
    new_support = (ROOT / support_path).read_bytes().decode('utf-8')
    checks['report_preservation_behavior_unchanged'] = new_support.count(support_delta) == 1 and new_support.replace(support_delta, '') == old_support
    syntax = []
    for path in sorted(BASE.glob('*.py')):
        compile(path.read_text(), str(path), 'exec')
        syntax.append(str(path.relative_to(BASE)))
    checks['python_syntax'] = True
    for path in sorted(FENCES):
        before = (BASE / 'backups' / path).read_bytes().decode('utf-8')
        after = (ROOT / path).read_bytes().decode('utf-8')
        difference = ''.join(difflib.unified_diff(before.splitlines(True), after.splitlines(True), fromfile=path + ' (before)', tofile=path + ' (after)'))
        (work / (Path(path).name + '.diff')).write_text(difference)
    diffcheck = subprocess.run(['git', 'diff', '--check', baseline['head'], '--', *sorted(FENCES)], cwd=ROOT, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    checks['product_whitespace'] = diffcheck.returncode == 0
    (work / 'status.z').write_bytes(status)
    result = {'task_id': 'tid-xc-winui-reconcile-1129r4', 'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
              'branch': git('rev-parse', '--abbrev-ref', 'HEAD').decode().strip(), 'head': git('rev-parse', 'HEAD').decode().strip(),
              'baseline_head': baseline['head'], 'changed_baseline_files': sorted(changed), 'escaped_new_files': escaped,
              'backups': backups, 'checks': checks, 'python_syntax_files': syntax,
              'current_product_sha256': {path: sha(ROOT / path) for path in sorted(FENCES)},
              'whitespace_rc': diffcheck.returncode, 'whitespace_output': diffcheck.stdout,
              'result': 'PASS_SCOPE_AND_STATIC_ONLY' if all(checks.values()) else 'FAIL'}
    (work / 'report.json').write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n')
    print(json.dumps({'checks': checks, 'changed': sorted(changed), 'result': result['result']}, ensure_ascii=False))
    print('证据：', work / 'report.json')
    return 0 if all(checks.values()) else 1


if __name__ == '__main__':
    raise SystemExit(main())
