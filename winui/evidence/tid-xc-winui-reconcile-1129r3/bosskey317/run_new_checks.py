#!/usr/bin/env python3
"""r5 两处生产路径回归；--baseline 编译本单改前备份，不回滚工作源码。"""
from pathlib import Path
from datetime import datetime
from zoneinfo import ZoneInfo
import argparse
import hashlib
import json
import os
import re
import runpy
import subprocess
import sys

HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[2]
DOTNET = Path('/home/hatch/workspace/fish/wt-mediatools-winui/winui/.tools/dotnet-10.0.100/dotnet')
method = runpy.run_path(str(HERE / 'run_regressions.py'))['method']


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--baseline', action='store_true')
    parser.add_argument('--mode', choices=('retry', 'pause', 'all'), default='all')
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    work = HERE / (('new-baseline-' if args.baseline else 'new-') + args.mode + '-' + stamp)
    work.mkdir()
    source_dir = (HERE / 'before' if args.baseline else WINUI) / 'src/MediaTools.Windows'
    report = {'task_id': 'tid-xc-winui-bosskeyfix-1129r5', 'at': stamp, 'baseline': args.baseline,
              'mode': args.mode, 'suites': [], 'not_run': ['Windows 实消息/进程复用/真实 helper 管道及 UAC', '正式构建/XAML/MSBuild']}
    env = dict(os.environ)
    for folder in ('home', 'config', 'tmp'):
        (work / folder).mkdir()
    env.update(HOME=str(work / 'home'), DOTNET_CLI_HOME=str(work / 'home'), XDG_CONFIG_HOME=str(work / 'config'),
               TMPDIR=str(work / 'tmp'), DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
               DOTNET_NOLOGO='1', PYTHONDONTWRITEBYTECODE='1', TZ='Asia/Shanghai')
    refs = sorted((DOTNET.parent / 'packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0').glob('*.dll'))
    if not refs:
        raise SystemExit('既有 SDK 引用缺失；不安装、不还原。')
    try:
        for mode in (('retry', 'pause') if args.mode == 'all' else (args.mode,)):
            folder = work / mode
            folder.mkdir()
            if mode == 'retry':
                files = [source_dir / ('BossKey' + name + '.cs') for name in ('Protocol', 'Session', 'Preferences')]
                files.append(HERE / 'BossKeyRetrySelfTest.cs')
                input_files = files
            else:
                native = source_dir / 'BossKeyNative.cs'
                source = native.read_text()
                extracted = '\n'.join([
                    method(source, 'private static int Identity(BossKeyBinding window)'),
                    source[source.index('private static bool WindowOwner('):source.index('private static int ProcessIdentity(')].strip(),
                    method(source, 'private static int ProcessIdentity(BossKeyBinding window)')])
                prepare = method(source, 'public string Prepare(BossKeyBinding[] windows, bool hideTray)')
                (folder / 'production-methods.txt').write_text(extracted + '\n' + prepare + '\n')
                generated = folder / 'PauseProbe.cs'
                template = (HERE / 'PauseProbe.template.cs').read_text()
                generated.write_text(template.replace('/*__IDENTITY_METHODS__*/', extracted).replace('/*__PREPARE_METHOD__*/', prepare))
                files = [generated, source_dir / 'BossKeyProtocol.cs']
                input_files = files + [native, HERE / 'PauseProbe.template.cs']
            hashes = {str(p): sha(p) for p in input_files}
            dll = folder / 'Probe.dll'
            options = ['-nologo', '-nostdlib+', '-target:exe', '-langversion:14', '-warnaserror+', f'-out:"{dll}"']
            rsp = folder / 'compile.rsp'
            rsp.write_text('\n'.join(options + [f'-reference:"{p}"' for p in refs] + [f'"{p}"' for p in files]) + '\n')
            dll.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions': {
                'tfm': 'net10.0', 'framework': {'name': 'Microsoft.NETCore.App', 'version': '10.0.0'}}}))
            suite = {'mode': mode, 'sources': hashes, 'steps': []}
            report['suites'].append(suite)
            commands = [([DOTNET, DOTNET.parent / 'sdk/10.0.100/Roslyn/bincore/csc.dll', '-noconfig', '@' + str(rsp)], 'compile'),
                        ([DOTNET, dll, folder / 'fixture'] if mode == 'retry' else [DOTNET, dll], 'execute')]
            for command, label in commands:
                result = subprocess.run(list(map(str, command)), cwd=WINUI.parent, env=env, text=True,
                                        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
                text = result.stdout
                suite['steps'].append({'label': label, 'command': list(map(str, command)), 'returncode': result.returncode, 'output': text})
                (folder / (label + '.log')).write_text(text)
                print(text, end='', flush=True)
                if label == 'execute':
                    match = re.search(r'R5_\w+ assertions=(\d+) failed=(\d+)', text)
                    if match:
                        suite['assertions'], suite['failed'] = map(int, match.groups())
                        suite['failed_labels'] = [line for line in text.splitlines() if line.startswith('FAIL ')]
                if result.returncode:
                    break
            suite['sources_stable'] = all(sha(Path(p)) == value for p, value in hashes.items())
            suite['compiled'] = suite['steps'][0]['returncode'] == 0
            suite['passed'] = suite['compiled'] and len(suite['steps']) == 2 and suite['steps'][1]['returncode'] == 0 and suite.get('failed') == 0 and suite['sources_stable']
        report['result'] = 'PASS_NON_WINDOWS_ONLY' if all(s['passed'] for s in report['suites']) else 'FAIL'
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        report.update(result='ERROR', error=str(error))
    target = work / 'report.json'
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
    print('证据：' + str(target), flush=True)
    return 0 if report['result'] == 'PASS_NON_WINDOWS_ONLY' else 1


if __name__ == '__main__':
    sys.exit(main())
