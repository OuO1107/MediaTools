"""阶段 3 可重复回归入口；所有合成夹具、编译与输出仅存本项目 .git/studio-phase3。"""
from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

import verify_studio_shell as shared
import verify_sorter_c2 as c2

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-phase3' / ('regressions-' + datetime.now().strftime('%Y%m%d-%H%M%S'))


def main():
    OUT.mkdir(parents=True)
    shared.EVIDENCE = OUT
    results = []
    static = shared.static_check()
    (OUT / 'studio-shell.json').write_text(json.dumps(static, ensure_ascii=False, indent=2), encoding='utf-8')
    for name in ('verify-theme-keys', 'verify-resource-refs'):
        results.append(shared.run(name, [shutil.which('pwsh'), '-NoProfile', '-File', 'tools/' + name + '.ps1']))
    results.append(shared.run('sorter-undo', [sys.executable, '-X', 'utf8', '-B', 'tools/verify_sorter_undo.py', '--evidence-root', OUT / 'undo', '--case', 'all']))
    # 复用原验收脚本的相同入口，仅重定向其固定历史输出目录，避免改写历史证据。
    c2.OUT = OUT / 'c2'
    c2.OUT.mkdir()
    try:
        report = c2.run()
        (c2.OUT / 'archive-smoke.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        results.append({'label': 'verify_sorter_c2', 'exit_code': 0})
    except Exception as error:
        results.append({'label': 'verify_sorter_c2', 'exit_code': 1, 'error': str(error)})
    results.extend(shared.csharp_checks(('BossKeyAutoControllerSelfTest', 'SorterPageSupportSelfTest',
        'TimelinePageSupportSelfTest', 'StudioShellSelfTest', 'UpdateServiceSelfTest', 'Stage3IngestSelfTest')))
    dotnet = Path(shutil.which('dotnet'))
    version = subprocess.check_output([str(dotnet), '--version'], text=True).strip()
    csc = dotnet.parent / 'sdk' / version / 'Roslyn/bincore/csc.dll'
    refs = max((dotnet.parent / 'packs/Microsoft.NETCore.App.Ref').glob('10.*/ref/net10.0'))
    folder = OUT / 'csharp/Win2DProjectionSelfTest'
    folder.mkdir(parents=True)
    target = folder / 'Win2DProjectionSelfTest.dll'
    sources = [ROOT / 'src/MediaTools.Modules/Sorter/SorterModels.cs',
               ROOT / 'winui/src/MediaTools.WinUI/Win2D/CategoryBlockProjection.cs',
               ROOT / 'winui/tests/Win2DProjectionSelfTest.cs']
    options = ['-nologo', '-nostdlib+', '-target:exe', '-langversion:14', '-nullable:disable', '-warnaserror+', f'-out:"{target}"']
    options += [f'-reference:"{p}"' for p in sorted(refs.glob('*.dll'))]
    options += [f'"{p}"' for p in sources]
    rsp = folder / 'compile.rsp'
    rsp.write_text('\n'.join(options), encoding='utf-8')
    results.append(shared.run('csc-Win2DProjectionSelfTest', [dotnet, csc, '-noconfig', '@' + str(rsp)]))
    if results[-1]['exit_code'] == 0:
        target.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions': {
            'tfm': 'net10.0', 'framework': {'name': 'Microsoft.NETCore.App', 'version': '10.0.0'}}}), encoding='utf-8')
        results.append(shared.run('run-Win2DProjectionSelfTest', [dotnet, target]))
    report = {'at': datetime.now().astimezone().isoformat(), 'static': static, 'commands': results}
    (OUT / 'results.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    print('证据：' + str(OUT))
    return int(any(r['exit_code'] for r in results))


if __name__ == '__main__':
    sys.exit(main())
