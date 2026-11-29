#!/usr/bin/env python3
"""设置互保与真实扫描→协调器接缝补测，不改原自测，不运行项目构建。"""
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
WINUI = ROOT / 'winui'


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    stamp = datetime.now(ZoneInfo('Asia/Shanghai')).strftime('%Y%m%d-%H%M%S-%f')
    work = BASE / ('seams-' + stamp)
    work.mkdir()
    env = dict(os.environ, DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1',
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1', PYTHONDONTWRITEBYTECODE='1', TZ='Asia/Shanghai')
    for name in ['HOME', 'USERPROFILE', 'APPDATA', 'LOCALAPPDATA', 'XDG_CONFIG_HOME', 'XDG_DATA_HOME',
                 'XDG_CACHE_HOME', 'DOTNET_CLI_HOME', 'TMPDIR', 'TMP', 'TEMP']:
        directory = work / name.lower()
        directory.mkdir()
        env[name] = str(directory)
    tools = work / 'tools'
    tools.mkdir()
    ffprobe = shutil.which('ffprobe')
    assert ffprobe
    # 既有 Windows 工具名仅在本次子进程 PATH 中映射到系统 ffprobe。
    (tools / 'ffprobe.exe').symlink_to(ffprobe)
    env['PATH'] = str(tools) + os.pathsep + env.get('PATH', '')
    sdk = WINUI / '.tools/dotnet-10.0.100'
    host = sdk / 'dotnet'
    compiler = sdk / 'sdk/10.0.100/Roslyn/bincore/csc.dll'
    refs = sorted((sdk / 'packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0').glob('*.dll'))
    sources = sorted((WINUI / 'src/MediaTools.WinUI/Ingest').glob('*.cs')) + sorted((WINUI / 'src/MediaTools.WinUI/Settings').glob('*.cs'))
    for name in ['MediaTools.Shared', 'MediaTools.Services', 'MediaTools.Windows']:
        project = WINUI / 'src' / name / (name + '.csproj')
        sources += [(project.parent / node.attrib['Include'].replace('\\', '/')).resolve()
                    for node in ET.parse(project).findall('./ItemGroup/Compile')]
    sources = list(dict.fromkeys(sources))
    tests = [BASE / 'SettingsReconcileSelfTest.cs', BASE / 'CoordinatorSeamSelfTest.cs']
    before = {str(path): sha(path) for path in sources + tests}
    report = {'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(), 'steps': [], 'sources': before,
              'scope': '非Windows真实文件操作及协调器；不代替UI运行/真机/项目构建'}
    try:
        ffmpeg = shutil.which('ffmpeg')
        assert ffmpeg, '本机 ffmpeg 不可用，不下载替代'
        fixture = work / 'horizontal.mp4'
        command = [ffmpeg, '-nostdin', '-v', 'error', '-f', 'lavfi', '-i',
                   'color=c=black:s=160x90:d=0.1', '-frames:v', '1', '-c:v', 'mpeg4', str(fixture)]
        generated = subprocess.run(command, cwd=work, env=env, text=True,
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60)
        report['fixture'] = {'command': command, 'rc': generated.returncode, 'output': generated.stdout}
        assert generated.returncode == 0, '本单独立视频夹具生成失败'
        for name, args, marker in [
            ('SettingsReconcileSelfTest', [work / 'settings'], 'PASS_SETTINGS_RECONCILE checks=14'),
            ('CoordinatorSeamSelfTest', [work / 'coordinator', fixture], 'PASS_COORDINATOR_SEAM checks=18'),
        ]:
            output = work / (name + '.dll')
            rsp = work / (name + '.rsp')
            options = ['-nologo', '-nostdlib+', '-target:exe', '-nullable:disable', '-langversion:14',
                       '-warnaserror+', '-nowarn:1701,1702', '-main:' + name, '-out:"' + str(output) + '"']
            options += ['-reference:"' + str(path) + '"' for path in refs]
            options += ['"' + str(path) + '"' for path in sources + [BASE / (name + '.cs')]]
            rsp.write_text('\n'.join(options) + '\n')
            output.with_suffix('.runtimeconfig.json').write_text(json.dumps({'runtimeOptions': {
                'tfm': 'net10.0', 'framework': {'name': 'Microsoft.NETCore.App', 'version': '10.0.0'}}}))
            for label, command in [('compile', [host, compiler, '-noconfig', '@' + str(rsp)]),
                                   ('run', [host, output, *args])]:
                result = subprocess.run(list(map(str, command)), cwd=work, env=env, text=True,
                                        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=180)
                report['steps'].append({'suite': name, 'label': label, 'command': list(map(str, command)),
                                        'rc': result.returncode, 'output': result.stdout})
                print(name, label, 'rc=' + str(result.returncode), flush=True)
                print(result.stdout, end='', flush=True)
                assert result.returncode == 0, name + ':' + label
                if label == 'run':
                    assert marker in result.stdout, '断言数不符，保留本次输出'
        assert all(sha(Path(path)) == digest for path, digest in before.items())
        report['result'] = 'PASS_SEAMS_NON_WINDOWS_ONLY'
        code = 0
    except (OSError, AssertionError, subprocess.TimeoutExpired) as error:
        report.update(result='FAIL', error=str(error))
        code = 1
    (work / 'report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2) + '\n')
    print(report['result'], work / 'report.json')
    return code


if __name__ == '__main__':
    raise SystemExit(main())
