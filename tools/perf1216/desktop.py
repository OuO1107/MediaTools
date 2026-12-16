import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import time
import uuid
from datetime import datetime

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
EVIDENCE = REPO / 'evidence' / 'mediatools-perf-1216'
sys.path.insert(0, str(HERE.parent))
import verify_watermark_ui as desktop


def prepare(folder, revision):
    folder.mkdir(parents=True, exist_ok=False)
    commit = subprocess.check_output(['git', 'rev-parse', '--verify', f'{revision}^{{commit}}'], cwd=REPO, text=True).strip()
    tree = subprocess.check_output(['git', 'rev-parse', f'{commit}^{{tree}}'], cwd=REPO, text=True).strip()
    archive = subprocess.check_output(['git', 'archive', '--format=tar', commit, 'winui'], cwd=REPO)
    with tarfile.open(fileobj=io.BytesIO(archive)) as files:
        files.extractall(folder, filter='data')
    project = folder / 'winui/src/MediaTools.WinUI'
    manifest = {str(path.relative_to(folder)): hashlib.sha256(path.read_bytes()).hexdigest()
                for path in (folder / 'winui/src').rglob('*.cs')}
    (folder / 'sources.json').write_text(json.dumps({'commit': commit, 'tree': tree, 'source_files': manifest,
                                                       'desktop_probe_sha256': hashlib.sha256((HERE / 'DesktopProbe.cs').read_bytes()).hexdigest()},
                                                      indent=2), encoding='utf-8')
    (folder / 'commit.txt').write_text(commit + '\n', encoding='ascii')
    shutil.copyfile(HERE / 'DesktopProbe.cs', project / 'DesktopProbe.cs')
    for filename, anchor, addition in [
        ('MainWindow.xaml.cs', 'StartupTrace.Mark("Studio.ShellLoaded page=" + _currentPage);', 'RunDesktopProbe();'),
        ('MainWindow.Visuals.cs', 'internal static void Wire(DependencyObject root)\n    {', 'MainWindow.WireCalls++;')]:
        path = project / filename
        text = path.read_text('utf-8-sig')
        if text.count(anchor) != 1:
            raise RuntimeError(filename + ' 探针定位失败')
        path.write_text(text.replace(anchor, anchor + '\n        ' + addition), encoding='utf-8')
    command = ['dotnet', 'build', 'winui/MediaTools.WinUI.sln', '-c', 'Release', '-p:Platform=x64', '-m:1', '--nologo', '-v', 'minimal']
    with (folder / 'build.log').open('wb') as log:
        completed = subprocess.run(command, cwd=folder, stdout=log, stderr=subprocess.STDOUT,
                                   creationflags=subprocess.CREATE_NO_WINDOW, timeout=240)
    print((folder / 'build.log').read_text('utf-8-sig', errors='replace')[-1200:], flush=True)
    completed.check_returncode()


def fixture(root):
    config = desktop.fixtures(root)
    for name in ['CardSource', 'CardDestination', 'SorterInput', 'Drafts', 'TimelineOutput', 'Media', 'Library', 'Tools', 'StartupDiagnostics']:
        (root / name).mkdir(exist_ok=True)
    settings = json.loads(config.read_text(encoding='utf-8'))
    settings['Shell'].update(LastPage='home', Width=1360, Height=920, NarrowPaneOpen=False)
    settings.update(IngestCopyAndSort=False, IngestOpenOutputFolder=False, SorterOpenOutputFolder=False,
                    Workspace=dict(DraftRoot=str(root / 'Drafts'), IngestDestinationRoot=str(root / 'CardDestination'),
                                   FavoriteLuts=[str(root / 'Library' / f'{index:04}.cube') for index in range(0, 600, 3)]))
    config.write_text(json.dumps(settings), encoding='utf-8')
    for index in range(12):
        draft = root / 'Drafts' / f'perf-{index:02}'
        draft.mkdir()
        ranges = [dict(target_timerange=dict(start=number*400000, duration=400000)) for number in range(50)]
        (draft / 'draft_content.json').write_text(json.dumps(dict(fps=25, duration=20000000, tracks=[dict(type='video', segments=ranges)])))
    for index in range(1000):
        source = root / 'SorterInput' / f'{index:04}'
        source.mkdir()
        (source / 'photo.jpg').write_bytes(b'bench')
    for index in range(320):
        (root / 'CardSource' / f'{index:04}.jpg').write_bytes(bytes([index % 256]) * 65536)
    for index in range(600):
        (root / 'Library' / f'{index:04}.cube').write_text('LUT_3D_SIZE 2\n' + ''.join(f'{red} {green} {blue}\n' for blue in range(2) for green in range(2) for red in range(2)))
    photos = root / 'WatermarkFixture'
    for index in range(96):
        shutil.copyfile(photos / '01-landscape.jpg', photos / f'other-{index:02}.jpg')
    for tool in ['ffmpeg', 'ffprobe']:
        shutil.copyfile(shutil.which(tool), root / 'Tools' / (tool + '.exe'))
    subprocess.run([str(root / 'Tools/ffmpeg.exe'), '-nostdin', '-v', 'error', '-f', 'lavfi', '-i',
                    'testsrc2=size=1280x720:rate=25:duration=3', '-preset', 'ultrafast', '-c:v', 'libx264',
                    str(root / 'Media/video.mp4')], check=True, creationflags=subprocess.CREATE_NO_WINDOW)
    subprocess.run([str(root / 'Tools/ffmpeg.exe'), '-nostdin', '-v', 'error', '-f', 'lavfi', '-i',
                    'testsrc2=size=6000x4000', '-frames:v', '1', '-update', '1', str(root / 'Media/large.jpg')],
                   check=True, creationflags=subprocess.CREATE_NO_WINDOW)


def launch(folder, root, mode):
    binary = folder / 'winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe'
    if not binary.is_file() or not root.resolve().is_relative_to(EVIDENCE.resolve()):
        raise RuntimeError('测试包或隔离根不正确')
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith(('MEDIATOOLS_', 'MEDIA_TOOLS_'))}
    env.update(MEDIATOOLS_TEST_ROOT=str(root), MEDIATOOLS_DIAGNOSTICS_DIRECTORY=str(root / 'StartupDiagnostics'),
               MEDIA_TOOLS_TEST_NO_BOSSKEY='1', MEDIA_TOOLS_DISABLE_UPDATES='1', MT_BENCH_MODE=mode,
               MT_BENCH_START=str(time.perf_counter_ns() // 100))
    name = 'StudioQA_' + uuid.uuid4().hex
    handle = desktop.USER.CreateDesktopW(name, None, None, 0, 0x01ff, None)
    if not handle:
        raise desktop.native.WinError(desktop.native.get_last_error())
    try:
        proc = desktop.create_process(name, [binary], env)
        print(mode, root, proc.pid, flush=True)
        desktop.stop(proc, 180000)
        ended = time.perf_counter_ns() // 100
    finally:
        desktop.USER.CloseDesktop(handle)
    report = root / (mode + '.json')
    data = json.loads(report.read_text(encoding='utf-8-sig'))
    if 'failure' in data:
        raise RuntimeError(data['failure'])
    data['exitMs'] = (ended - int((root / (mode + '.exit')).read_text())) / 10000
    data['dll'] = desktop.digest(binary.with_suffix('.dll'))
    data['source_revision'] = (folder / 'commit.txt').read_text(encoding='ascii').strip()
    data['source_tree'] = json.loads((folder / 'sources.json').read_text(encoding='utf-8'))['tree']
    data['desktop_probe_sha256'] = desktop.digest(folder / 'winui/src/MediaTools.WinUI/DesktopProbe.cs')
    if data['desktop_probe_sha256'] != json.loads((folder / 'sources.json').read_text(encoding='utf-8'))['desktop_probe_sha256']:
        raise ValueError('探针哈希不一致')
    data['pid'] = proc.pid
    data['desktop'] = name
    data['at'] = datetime.now().astimezone().isoformat()
    report.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding='utf-8')
    print('OK', mode, data['exitMs'], flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('side', choices=['before', 'after'])
    parser.add_argument('label')
    parser.add_argument('--revision')
    parser.add_argument('--modes', nargs='+', choices=['cold', 'warm', 'ui', 'lut', 'shots'], default=['cold', 'warm', 'ui', 'lut', 'shots'])
    options = parser.parse_args()
    if not options.label.isalnum():
        raise ValueError('测试批次只允许字母与数字')
    package = EVIDENCE / 'desktop' / options.label / options.side
    prepare(package, options.revision or ('8ce381a' if options.side == 'before' else 'ae9bd48'))
    sample = package / 'fixture'
    fixture(sample)
    for mode in options.modes:
        launch(package, sample, mode)
