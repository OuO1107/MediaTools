#!/usr/bin/env python3
"""段5生产纯逻辑与真实引用局部csc；不调用MSBuild、不运行Win32或UAC。"""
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

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = 'tid-xc-winui-s5-1127'


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--mode', choices=('logic', 'platform-types', 'ui-types'), default='logic')
    parser.add_argument('--report', type=Path)
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    base = WINUI / 'evidence' / TASK
    target = (args.report or base / (args.mode + '-' + stamp + '.json')).resolve()
    if not target.is_relative_to(base.resolve()) or target.exists():
        parser.error('只能写本段证据内的新报告')
    work = base / (args.mode + '-work-' + stamp)
    work.mkdir(parents=True)
    target.parent.mkdir(parents=True, exist_ok=True)
    host = WINUI / '.tools/dotnet-10.0.100/dotnet'
    compiler = host.parent / 'sdk/10.0.100/Roslyn/bincore/csc.dll'
    netrefs = host.parent / 'packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0'
    report = {'task_id': TASK, 'at': stamp, 'mode': args.mode, 'steps': [],
              'not_run': ['MSBuild/Windows完整构建/XAML编译', 'Win32/UAC/命名管道真实连接/热键', '真实看护拉起/窗口隐藏恢复/界面截图']}
    try:
        if not compiler.is_file() or not netrefs.is_dir():
            raise RuntimeError('缺少既有SDK；本工具不安装、不还原。')
        refs = sorted(netrefs.glob('*.dll'))
        windows = WINUI / 'src/MediaTools.Windows'
        sources = [windows / ('BossKey' + name + '.cs') for name in ('Protocol', 'Session', 'Preferences')]
        if args.mode == 'logic':
            sources.append(WINUI / 'tests/BossKeySelfTest.cs')
        else:
            sources = sorted(windows.glob('*.cs')) + sorted((WINUI / 'src/MediaTools.BossKeyAgent').glob('*.cs'))
        if args.mode == 'ui-types':
            ui = WINUI / 'src/MediaTools.WinUI'
            sources.extend(sorted(ui.rglob('*.cs')))
            refs.append(WINUI / 'evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll')
            refs.extend(sorted((WINUI / '.tools/sorter-api-s2').glob('*/Microsoft*.dll')))
            refs.extend(sorted((WINUI / '.tools/sorter-api-s2').glob('*/WinRT.Runtime.dll')))
            for project in ('MediaTools.Shared','MediaTools.Services'):
                path = WINUI / 'src' / project / (project + '.csproj')
                for node in ET.parse(path).findall('./ItemGroup/Compile'):
                    sources.append((path.parent / node.attrib['Include'].replace('\\','/')).resolve())
            spec = importlib.util.spec_from_file_location('s4_fields', WINUI / 'tools/run_timeline_checks.py')
            if spec is None or spec.loader is None:
                raise RuntimeError('无法加载既有XAML字段工具')
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            generated = work / 'XamlGeneratedFields.cs'
            module.generate_fields(ui, generated)
            sources.append(generated)
        hashes = {str(p.relative_to(ROOT)): digest(p) for p in sources}
        references = {str(p.relative_to(ROOT)): digest(p) for p in refs}
        report.update(sources=hashes, references=references)
        output = work / 'BossKeyChecks.dll'
        response = work / 'compile.rsp'
        options = ['-nologo','-nostdlib+','-target:' + ('exe' if args.mode=='logic' else 'library'),
                   '-langversion:14','-nullable:disable','-warnaserror+','-nowarn:1701,1702',f'-out:"{output}"']
        options.extend(f'-reference:"{p}"' for p in refs)
        options.extend(f'"{p}"' for p in sources)
        response.write_text('\n'.join(options)+'\n')
        for folder in ('home','config','tmp'):
            (work/folder).mkdir()
        env=dict(os.environ)
        env.update(HOME=str(work/'home'),DOTNET_CLI_HOME=str(work/'home'),XDG_CONFIG_HOME=str(work/'config'),
                   TMPDIR=str(work/'tmp'),DOTNET_CLI_TELEMETRY_OPTOUT='1',DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
                   DOTNET_NOLOGO='1',TZ='Asia/Shanghai')
        def run(label: str, command: list):
            values=list(map(str,command))
            result=subprocess.run(values,cwd=WINUI,env=env,text=True,stdout=subprocess.PIPE,stderr=subprocess.STDOUT,timeout=120)
            report['steps'].append({'label':label,'command':values,'returncode':result.returncode,'output':result.stdout})
            print(result.stdout,end='',flush=True)
            if result.returncode:
                raise RuntimeError(label+'失败')
        run('局部csc真实引用，警告视为错误',[host,compiler,'-noconfig','@'+str(response)])
        if args.mode=='logic':
            output.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions':{
                'tfm':'net10.0','framework':{'name':'Microsoft.NETCore.App','version':'10.0.0'}}}))
            run('生产纯逻辑隔离自检',[host,output,work/'fixture'])
        if any(digest(ROOT/p)!=v for p,v in hashes.items()) or any(digest(ROOT/p)!=v for p,v in references.items()):
            raise RuntimeError('检查期间源码或引用变更，不能用旧编译证据作证')
        report['result']='PASS_NON_WINDOWS_ONLY'; code=0
    except (OSError,RuntimeError,ET.ParseError,subprocess.TimeoutExpired) as error:
        report.update(result='FAIL',error=str(error)); print('FAIL '+str(error),file=sys.stderr); code=1
    target.write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n')
    print('证据：'+str(target.relative_to(ROOT)))
    return code

if __name__=='__main__':
    sys.exit(main())
