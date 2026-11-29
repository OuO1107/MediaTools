#!/usr/bin/env python3
"""复用父单运行器；局部 csc、故障快照和系统调用观测均留在本任务内，不运行 MSBuild。"""
import argparse
from collections import Counter
from datetime import datetime
import difflib
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[1]
ROOT = WINUI.parent
TASK = HERE.name
HOST = WINUI / '.tools/dotnet-10.0.100/dotnet'
SERVICE = WINUI / 'src/MediaTools.WinUI/Ingest/CardIngestService.cs'
TEST = WINUI / 'tests/IngestVerifySelfTest.cs'
LEGACY = WINUI / 'tests/CardIngestSelfTest.cs'


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def save(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def replace_once(text, old, new):
    if text.count(old) != 1:
        raise ValueError('故障注入锚点必须唯一：' + old[:120])
    return text.replace(old, new, 1)


def local_compile(work, sources, mutation=None):
    work.mkdir(parents=True, exist_ok=False)
    report = {'task_id': TASK, 'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(),
              'sources': {}, 'steps': [], 'not_run': ['MSBuild/restore/WinUI 构建', 'Windows 界面', '真实卡']}
    snapshots = []
    for path in sources:
        data = path.read_bytes()
        final_sha256 = hashlib.sha256(data).hexdigest()
        target = work / path.name
        if mutation and path == SERVICE:
            before = data.decode('utf-8')
            after = mutation(before)
            if before == after:
                raise ValueError('负控未实际修改源快照')
            data = after.encode('utf-8')
            (work / 'mutation.patch').write_text(''.join(difflib.unified_diff(
                before.splitlines(True), after.splitlines(True), fromfile='final/' + path.name,
                tofile='negative/' + path.name)), encoding='utf-8')
        target.write_bytes(data)
        snapshots.append(target)
        report['sources'][str(path)] = {'final_sha256': final_sha256, 'snapshot': str(target),
                                      'snapshot_sha256': sha(target)}
    refs = sorted((HOST.parent / 'packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0').glob('*.dll'))
    if not refs:
        raise RuntimeError('缺少既有 .NET 引用；不安装、不 restore')
    output = work / 'Checks.dll'
    options = ['-nologo', '-nostdlib+', '-target:exe', '-langversion:14', '-warnaserror+', f'-out:"{output}"']
    options += [f'-reference:"{p}"' for p in refs] + [f'"{p}"' for p in snapshots]
    response = work / 'compile.rsp'
    response.write_text('\n'.join(options) + '\n', encoding='utf-8')
    output.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions': {
        'tfm': 'net10.0', 'framework': {'name': 'Microsoft.NETCore.App', 'version': '10.0.0'}}}) + '\n')
    env = dict(os.environ)
    env.update(TMPDIR=str(work), TMP=str(work), TEMP=str(work), TZ='Asia/Shanghai',
               DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
               COMPlus_EnableDiagnostics='0', DOTNET_NOLOGO='1', DOTNET_CLI_HOME=str(work / 'dotnet-home'))

    def run(label, command):
        command = list(map(str, command))
        result = subprocess.run(command, cwd=ROOT, env=env, capture_output=True, text=True, timeout=180)
        text = result.stdout + result.stderr
        log = work / ('step-' + str(len(report['steps']) + 1) + '.log')
        log.write_text(text, encoding='utf-8')
        report['steps'].append({'label': label, 'command': command, 'returncode': result.returncode,
                                'output': text, 'log': str(log)})
        print(text, end='', flush=True)
        return result.returncode

    code = run('局部 csc，警告视为错误', [HOST, HOST.parent / 'sdk/10.0.100/Roslyn/bincore/csc.dll',
                                          '-noconfig', '@' + str(response)])
    if code:
        report['result'] = 'FAIL_COMPILE'
        save(work / 'report.json', report)
        raise RuntimeError('局部编译失败，不把编译失败冒充负控检出')
    return report, output, run


def successful_opens(trace):
    """保留系统调用先后次序；跨线程 unfinished/resumed 必须配对，不按事件数猜测。"""
    pending = {}
    rows = []
    for line_index, line in enumerate(trace.read_text(encoding='utf-8').splitlines()):
        entry_line = line_index
        match = re.match(r'^\s*(\d+)\s+(.*)$', line)
        if not match:
            raise ValueError('无法识别 strace 行：' + line[:160])
        pid, text = match.groups()
        if text.endswith('<unfinished ...>'):
            if pid in pending:
                raise ValueError('同线程出现未配对 openat')
            pending[pid] = (text.removesuffix('<unfinished ...>'), entry_line)
            continue
        if text.startswith('<... openat resumed>'):
            if pid not in pending:
                raise ValueError('openat resumed 缺少起始记录')
            beginning, entry_line = pending.pop(pid)
            text = beginning + text.removeprefix('<... openat resumed>')
        if not text.startswith('openat('):
            if text.startswith(('+++', '---')):
                continue
            raise ValueError('未知跟踪记录：' + text[:160])
        args = re.fullmatch(r'openat\([^,]+, "((?:\\x[0-9a-f]{2})*)", ([^)]*)\)\s+=\s+(-?\d+)(?:\s+.*)?', text)
        if not args:
            raise ValueError('无法解析 openat 完整记录：' + text[:160])
        encoded, flags, result = args.groups()
        if int(result) < 0:
            continue
        # -xx 统一输出十六进制字节，中文、引号和反斜杠均不会干扰语法解析。
        path = bytes.fromhex(encoded.replace('\\x', '')).decode('utf-8')
        rows.append({'pid': int(pid), 'path': path, 'flags': flags,
                     'entry_line': entry_line, 'return_line': line_index})
    if pending:
        raise ValueError('跟踪结束仍有未配对 openat')
    return rows


def phase_counts(rows, fixture, phase):
    begin = str(fixture / (phase + '-reads.begin'))
    end = str(fixture / (phase + '-reads.end'))
    starts = [i for i, r in enumerate(rows) if r['path'] == begin]
    ends = [i for i, r in enumerate(rows) if r['path'] == end]
    if len(starts) != 1 or len(ends) != 1 or starts[0] >= ends[0]:
        raise ValueError('观测边界缺失、重复或逆序：' + phase)
    first = rows[starts[0]]['return_line']
    last = rows[ends[0]]['entry_line']
    for row in rows:
        if 'O_RDONLY' in row['flags'] and any(row['entry_line'] <= boundary <= row['return_line'] for boundary in (first, last)):
            raise ValueError('读打开跨越观测边界，不能据此证明无读回：' + row['path'])
    return Counter(r['path'] for r in rows if 'O_RDONLY' in r['flags']
                   and first < r['entry_line'] and r['return_line'] < last)


def controls(which):
    stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    group = HERE / 'artifacts' / ('controls-' + stamp)
    results = []

    def old_quarantine(text):
        # 恢复独验指出的两次完整坏副本哈希；故意直接 File.OpenRead，不能靠注入计数作弊。
        text = replace_once(text, '            string backup = file.Destination + ".收卡坏副本-"',
            '            using (var old = File.OpenRead(file.Destination)) _ = SHA256.HashData(old);\n'
            '            string backup = file.Destination + ".收卡坏副本-"')
        return replace_once(text, '            file.CorruptBackup = backup;\n',
            '            file.CorruptBackup = backup;\n'
            '            using (var old = File.OpenRead(backup)) _ = SHA256.HashData(old);\n')

    def old_cancel(text):
        text = replace_once(text, 'AllCopied => CopyFinished && EnumerationComplete && Error.Length == 0',
                            'AllCopied => CopyFinished && EnumerationComplete && !Cancelled && Error.Length == 0')
        text = replace_once(text, '                session.CopyFinished = session.EnumerationComplete && session.Error.Length == 0\n'
                            '                    && session.Files.All(file => file.IsCopied);\n', '')
        return replace_once(text, '            if (!session.CopyFinished && session.Cancelled && session.EnumerationComplete\n'
                            '                && session.Error.Length == 0 && session.Files.All(file => file.IsCopied))\n'
                            '                session.CopyFinished = true;\n', '')

    def extra_open(text):
        return replace_once(text, '                await using var source = _openReadStream(file.Source);',
            '                using (var extra = File.OpenRead(file.Source)) _ = extra.ReadByte();\n'
            '                await using var source = _openReadStream(file.Source);')

    cases = [
        ('badfile-positive', None, '同尺寸篡改', 'retry'),
        ('badfile-negative', old_quarantine, '同尺寸篡改', 'retry'),
        ('cancel-positive', None, '最后文件发布后的取消', None),
        ('cancel-negative', old_cancel, '最后文件发布后的取消', None),
        ('opens-positive', None, '先完整拷贝且无目标读回', 'copy'),
        ('opens-negative', extra_open, '先完整拷贝且无目标读回', 'copy'),
    ]
    for name, mutation, case, phase in cases:
        if which != 'all' and not name.startswith(which + '-'):
            continue
        work = group / name
        report, output, run = local_compile(work, [SERVICE, TEST], mutation)
        fixture = work / 'fixture'
        command = [HOST, output, 'service-case', fixture, case]
        trace = work / 'openat.strace'
        if phase:
            command = ['strace', '-f', '-qq', '-xx', '-s', '4096', '-e', 'trace=openat', '-o', trace] + command
        code = run('真实服务定点回归' + ('（带 strace）' if phase else ''), command)
        tests = json.loads((fixture / 'service-results.json').read_text())
        if len(tests['cases']) != 1 or case not in tests['cases'][0]['name']:
            raise RuntimeError('定点回归必须恰好执行指定的一条用例')
        report['service_results'] = tests
        violated = False
        observed = {}
        copied_reads = {}
        if phase:
            rows = successful_opens(trace)
            counts = phase_counts(rows, fixture, phase)
            if phase == 'retry':
                paths = json.loads((fixture / 'retry-open-counts.json').read_text())
                observed = {key: counts[paths[key]] for key in ('Source', 'Destination', 'CorruptBackup')}
                violated = observed != {'Source': 1, 'Destination': 0, 'CorruptBackup': 0}
            else:
                source = fixture / 'copy-first/source'
                expected = json.loads((fixture / 'copy-open-counts.json').read_text())['copyOpenCounts']
                observed = {relative: counts[str(source / relative)] for relative in expected}
                destination = fixture / 'copy-first/destination'
                copied_reads = {path: count for path, count in counts.items()
                                if path.startswith(str(destination) + '/')}
                violated = not observed or any(value != 1 for value in observed.values()) or bool(copied_reads)
                report['destination_reads'] = copied_reads
            report['observed_read_opens'] = observed
            report['trace_sha256'] = sha(trace)
            report['trace_gate'] = 'FAIL' if violated else 'PASS'
            print(name + ' 系统调用读打开计数：' + json.dumps(observed, ensure_ascii=False), flush=True)
        negative = mutation is not None
        # 负控须得到注入的精确结果；丢失事件、编译失败或无关失败不能冒充检出。
        if name == 'cancel-negative':
            passed = code == 1 and '最后正式文件发布后取消必须仍记录 CopyFinished/AllCopied' in tests['cases'][0].get('error', '')
        elif name == 'badfile-negative':
            passed = code == 0 and observed == {'Source': 1, 'Destination': 1, 'CorruptBackup': 1}
        elif name == 'opens-negative':
            passed = code == 0 and bool(observed) and all(count == 2 for count in observed.values()) and not copied_reads
        else:
            passed = code == 0 and not violated
        report['result'] = ('EXPECTED_REJECTION' if negative else 'PASS_NON_WINDOWS_ONLY') if passed else 'FAIL'
        report['source_changed_after_snapshot'] = [p for p, info in report['sources'].items()
                                                  if sha(Path(p)) != info['final_sha256']]
        if report['source_changed_after_snapshot']:
            report['result'] = 'FAIL_SOURCE_DRIFT'
            passed = False
        save(work / 'report.json', report)
        results.append({'name': name, 'passed': passed, 'result': report['result'], 'report': str(work / 'report.json')})
    target = HERE / ('controls-' + which + '-' + stamp + '.json')
    save(target, {'task_id': TASK, 'results': results, 'result': 'PASS' if results and all(r['passed'] for r in results) else 'FAIL'})
    print('证据：' + str(target))
    return 0 if results and all(r['passed'] for r in results) else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--mode', choices=['service', 'ui-types', 'legacy', 'controls', 'case'], required=True)
    parser.add_argument('--control', choices=['all', 'badfile', 'cancel', 'opens'], default='all')
    parser.add_argument('--case', default='')
    args = parser.parse_args()
    if args.mode == 'controls':
        return controls(args.control)
    if args.mode in ('legacy', 'case'):
        if args.mode == 'case' and not args.case:
            parser.error('定点运行必须指定 --case，不能空跑')
        stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
        work = HERE / 'artifacts' / (args.mode + '-' + stamp)
        report, output, run = local_compile(work, [SERVICE, LEGACY if args.mode == 'legacy' else TEST])
        command = [HOST, output, work / 'fixture'] if args.mode == 'legacy' else [HOST, output, 'service-case', work / 'fixture', args.case]
        code = run('段3旧安全自测' if args.mode == 'legacy' else '指定真实服务回归', command)
        report['source_changed_after_snapshot'] = [p for p, info in report['sources'].items() if sha(Path(p)) != info['final_sha256']]
        passed = code == 0 and not report['source_changed_after_snapshot']
        report['result'] = 'PASS_NON_WINDOWS_ONLY' if passed else 'FAIL'
        target = HERE / (args.mode + '-' + stamp + '.json')
        save(target, report)
        print('证据：' + str(target))
        return 0 if passed else 1
    runner = runpy.run_path(str(HERE / 'inherited_run_checks.py'))['main']
    runner.__globals__.update(EVIDENCE=HERE, TASK=TASK)
    sys.argv = [str(Path(__file__)), '--mode', args.mode]
    return runner()


if __name__ == '__main__':
    raise SystemExit(main())
