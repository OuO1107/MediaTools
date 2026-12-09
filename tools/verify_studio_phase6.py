"""合流后的全量回归；复用既有门禁与自测，原始产物只写本项目 .git。"""
from datetime import datetime, timezone, timedelta
import json
import os
from pathlib import Path
import shutil
import sys

import verify_studio_phase3 as phase3
import verify_studio_shell as shared

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-phase6'


def main():
    os.environ['PYTHONIOENCODING'] = 'utf-8'
    os.environ['PYTHONUTF8'] = '1'
    run = OUT / ('regressions-' + datetime.now().strftime('%Y%m%d-%H%M%S'))
    phase3.OUT = run
    # 原收卡自测把夹具写到当前目录；只隔离其运行目录，不改旧测试及断言。
    original_run = shared.run
    def isolated_run(label, command, timeout=180):
        previous_root = shared.ROOT
        try:
            if label == 'run-Stage3IngestSelfTest':
                shared.ROOT = run / 'ingest-working'
                shared.ROOT.mkdir(parents=True, exist_ok=True)
            return original_run(label, command, timeout)
        finally:
            shared.ROOT = previous_root
    shared.run = isolated_run
    try:
        code = phase3.main()
    finally:
        shared.run = original_run
    shared.EVIDENCE = run
    report_path = run / 'results.json'
    report = json.loads(report_path.read_text(encoding='utf-8'))
    results = report['commands']
    baseline = run / 'csharp/TimelinePageSupportSelfTest'
    command = next(r['command'] for r in results if r['label'] == 'csc-TimelinePageSupportSelfTest')
    multi = run / 'csharp/Stage5BossKeyMultiTargetSelfTest'
    multi.mkdir(parents=True)
    multi_rsp = (baseline / 'compile.rsp').read_text(encoding='utf-8').replace('TimelinePageSupportSelfTest', 'Stage5BossKeyMultiTargetSelfTest')
    (multi / 'compile.rsp').write_text(multi_rsp, encoding='utf-8')
    results.append(shared.run('csc-Stage5BossKeyMultiTargetSelfTest', [*command[:3], '@' + str(multi / 'compile.rsp')]))
    if results[-1]['exit_code'] == 0:
        shutil.copyfile(baseline / 'TimelinePageSupportSelfTest.runtimeconfig.json', multi / 'Stage5BossKeyMultiTargetSelfTest.runtimeconfig.json')
        for dependency in list(baseline.glob('System.Security*.dll')) + list(baseline.glob('MediaTools.*.dll')):
            shutil.copyfile(dependency, multi / dependency.name)
        results.append(shared.run('run-Stage5BossKeyMultiTargetSelfTest', ['dotnet', multi / 'Stage5BossKeyMultiTargetSelfTest.dll', multi / 'fixture']))
    # 阶段4仍用原自测源码及原参数，只将编译输出和现有Python定位到隔离证据区。
    folder = run / 'csharp/Stage4TimelineLutSelfTest'
    folder.mkdir(parents=True)
    rsp = (baseline / 'compile.rsp').read_text(encoding='utf-8')
    rsp = rsp.replace('TimelinePageSupportSelfTest', 'Stage4TimelineLutSelfTest')
    # 无控制台进程默认使用系统代码页；保持原测试不变，用UTF-8入口匹配脚本明确的输出编码。
    entry = folder / 'Utf8Entry.cs'
    entry.write_text('using System; using System.Text; internal static class Phase6Utf8Entry { public static int Main(string[] args) { Console.OutputEncoding = Encoding.UTF8; return Stage4TimelineLutSelfTest.Main(args); } }', encoding='utf-8')
    rsp = rsp.replace('-main:Stage4TimelineLutSelfTest', '-main:Phase6Utf8Entry')
    rsp += '\n"' + str(entry) + '"'
    for name in ('Stage4Interaction', 'Stage4DraftDisplay', 'Stage4Waveform', 'Stage4CubeMetadata'):
        rsp += '\n"' + str(ROOT / 'winui/src/MediaTools.WinUI/Pages' / (name + '.cs')) + '"'
    (folder / 'compile.rsp').write_text(rsp, encoding='utf-8')
    results.append(shared.run('csc-Stage4TimelineLutSelfTest', [*command[:3], '@' + str(folder / 'compile.rsp')]))
    if results[-1]['exit_code'] == 0:
        shutil.copyfile(baseline / 'TimelinePageSupportSelfTest.runtimeconfig.json', folder / 'Stage4TimelineLutSelfTest.runtimeconfig.json')
        for dependency in list(baseline.glob('System.Security*.dll')) + list(baseline.glob('MediaTools.*.dll')):
            shutil.copyfile(dependency, folder / dependency.name)
        python = OUT / 'python/Scripts/python.exe'
        results.append(shared.run('numpy-existing-environment', [python, '-c', 'import numpy, PIL; print(numpy.__version__, PIL.__version__)']))
        if results[-1]['exit_code'] == 0:
            results.append(shared.run('run-Stage4TimelineLutSelfTest', ['dotnet', folder / 'Stage4TimelineLutSelfTest.dll', ROOT,
                folder / 'fixture', python, shutil.which('ffmpeg')]))
    report['at'] = datetime.now(timezone(timedelta(hours=8))).isoformat(timespec='seconds')
    report['commands'] = results
    report['result'] = 'PASS' if code == 0 and all(r['exit_code'] == 0 for r in results) else 'FAIL'
    report_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    print(report['result'] + ': ' + str(report_path))
    return int(report['result'] != 'PASS')


if __name__ == '__main__':
    if len(sys.argv) == 3 and sys.argv[1] == '--sorter-c2':
        phase3.c2.OUT = Path(sys.argv[2]).resolve()
        phase3.c2.OUT.mkdir(parents=True, exist_ok=True)
        result = phase3.c2.run()
        (phase3.c2.OUT / 'archive-smoke.json').write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding='utf-8')
        print(json.dumps(result, ensure_ascii=False, indent=2))
    else:
        sys.exit(main())
