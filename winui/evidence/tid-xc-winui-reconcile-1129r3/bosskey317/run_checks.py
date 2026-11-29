#!/usr/bin/env python3
"""本单可复用局部 Roslyn 自检；不运行 MSBuild、不还原依赖、不写其它任务证据。"""
import argparse
from datetime import datetime
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
WINUI = HERE.parents[2]
ROOT = WINUI.parent
SHARED_TOOLS = Path('/home/hatch/workspace/fish/wt-mediatools-winui/winui/.tools')


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--mode', choices=('logic', 'platform-types', 'ui-types', 'exit-baseline', 'recovery'), default='logic')
    parser.add_argument('--dotnet', type=Path, default=SHARED_TOOLS / 'dotnet-10.0.100/dotnet')
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    work = HERE / (args.mode + '-' + stamp)
    work.mkdir()
    report = {'task_id': 'tid-xc-winui-bosskeyfix-1129r3', 'at': stamp, 'mode': args.mode, 'steps': [],
              'not_run': ['MSBuild/全量构建/依赖还原/XAML 编译', 'Windows 真窗口/托盘/媒体/UAC/热键/注销', 'WinUI 真机截图']}
    try:
        host = args.dotnet.resolve()
        compiler = host.parent / 'sdk/10.0.100/Roslyn/bincore/csc.dll'
        netrefs = host.parent / 'packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0'
        if not compiler.is_file() or not netrefs.is_dir():
            raise RuntimeError('未发现既有 SDK；停止，不安装、不还原。')
        refs = sorted(netrefs.glob('*.dll'))
        windows = WINUI / 'src/MediaTools.Windows'
        sources = [windows / ('BossKey' + name + '.cs') for name in ('Protocol', 'Session', 'Preferences')]
        executable = args.mode in ('logic', 'exit-baseline', 'recovery')
        if args.mode == 'exit-baseline':
            sources = [HERE / 'backups/src/MediaTools.Windows' / ('BossKey' + name + '.cs') for name in ('Protocol', 'Session', 'Preferences')]
            sources.append(HERE / 'BossKeyExitSelfTest.cs')
        elif args.mode == 'recovery':
            sources.append(windows / 'BossKeyNative.cs')
            sources.append(HERE / 'BossKeyExitSelfTest.cs')
        elif args.mode == 'logic':
            sources.extend([HERE / 'BossKeyRestoreSelfTest.cs', WINUI / 'tests/BossKeySelfTest.cs'])
        else:
            sources = sorted(windows.glob('BossKey*.cs')) + sorted((WINUI / 'src/MediaTools.BossKeyAgent').glob('*.cs'))
        if args.mode == 'ui-types':
            ui = WINUI / 'src/MediaTools.WinUI'
            sources.extend(sorted(ui.rglob('*.cs')))
            refs.append(WINUI / 'evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll')
            refs.extend(sorted((SHARED_TOOLS / 'sorter-api-s2').glob('*/Microsoft*.dll')))
            refs.extend(sorted((SHARED_TOOLS / 'sorter-api-s2').glob('*/WinRT.Runtime.dll')))
            refs.extend(sorted((HERE.parent / 'reference-packages').glob('download-*/extracted/lib/net10.0*/*.dll')))
            for project in ('MediaTools.Shared', 'MediaTools.Services'):
                path = WINUI / 'src' / project / (project + '.csproj')
                for node in ET.parse(path).findall('./ItemGroup/Compile'):
                    sources.append((path.parent / node.attrib['Include'].replace('\\', '/')).resolve())
            spec = importlib.util.spec_from_file_location('fields', HERE.parent / 'run_settings_checks.py')
            if spec is None or spec.loader is None:
                raise RuntimeError('既有 XAML 字段工具不可加载')
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            generated = work / 'XamlGeneratedFields.cs'
            module.generate_fields(ui, generated)
            # 这些字段由 XAML 使用，局部夹具并不执行真正的 XAML 生成器；只标注夹具，不压生产警告。
            generated.write_text('#pragma warning disable CS0414 // 仅 XAML 合成字段的未使用警告；非生产源码。\n' + generated.read_text())
            report['fixture_note'] = '首次 UI 检查仅因八个既有 XAML 合成字段 CS0414 失败；生成夹具局部标注，不修改生产配置。'
            sources.append(generated)
        hashes = {str(path): digest(path) for path in sources}
        refhashes = {str(path): digest(path) for path in refs}
        report.update(sources=hashes, references=refhashes)
        output = work / 'BossKeyChecks.dll'
        response = work / 'compile.rsp'
        options = ['-nologo', '-nostdlib+', '-target:' + ('exe' if executable else 'library'),
                   '-langversion:14', '-nullable:disable', '-warnaserror+', '-nowarn:1701,1702', f'-out:"{output}"']
        if executable:
            options.append('-main:' + ('BossKeyRestoreSelfTest' if args.mode == 'logic' else 'BossKeyExitSelfTest'))
        if args.mode == 'exit-baseline':
            options.append('-define:BASELINE')
        options.extend(f'-reference:"{path}"' for path in refs)
        options.extend(f'"{path}"' for path in sources)
        response.write_text('\n'.join(options) + '\n')
        for folder in ('home', 'config', 'tmp'):
            (work / folder).mkdir()
        env = dict(os.environ)
        env.update(HOME=str(work / 'home'), DOTNET_CLI_HOME=str(work / 'home'), XDG_CONFIG_HOME=str(work / 'config'),
                   TMPDIR=str(work / 'tmp'), DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
                   DOTNET_NOLOGO='1', TZ='Asia/Shanghai', PYTHONDONTWRITEBYTECODE='1')
        def run(label, command):
            values = list(map(str, command))
            result = subprocess.run(values, cwd=ROOT, env=env, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            report['steps'].append({'label': label, 'command': values, 'returncode': result.returncode, 'output': result.stdout})
            print(result.stdout, end='', flush=True)
            if result.returncode:
                raise RuntimeError(label + '失败')
        run('局部 csc，真实引用，警告视为错误', [host, compiler, '-noconfig', '@' + str(response)])
        if executable:
            output.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions': {
                'tfm': 'net10.0', 'framework': {'name': 'Microsoft.NETCore.App', 'version': '10.0.0'}}}))
            run('生产服务隔离自检', [host, output, work / 'fixture'])
        if any(digest(Path(path)) != value for path, value in {**hashes, **refhashes}.items()):
            raise RuntimeError('自检期间源码或引用变动，证据无效')
        report['result'] = 'PASS_NON_WINDOWS_ONLY'
        code = 0
    except (OSError, RuntimeError, ET.ParseError, subprocess.TimeoutExpired) as error:
        report.update(result='FAIL', error=str(error))
        print('FAIL ' + str(error), file=sys.stderr)
        code = 1
    target = work / 'report.json'
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
    print('证据：' + str(target.relative_to(ROOT)))
    return code


if __name__ == '__main__':
    sys.exit(main())
