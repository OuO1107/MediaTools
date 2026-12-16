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
sys.path.insert(0, str(HERE))
import verify_watermark_ui as desktop
from build_version import build as build_with_version


FIX_OVERLAYS = [
    'winui/src/MediaTools.Services/Sorter/OrientationSortService.cs',
    'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml',
    'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs',
    'winui/src/MediaTools.WinUI/Pages/SorterPageSupport.cs',
    'winui/src/MediaTools.WinUI/Win2D/CategoryBlocksCanvas.cs',
]


def prepare(folder, revision, fix_overlay=False, motion_overlay=False, preview_overlay=False, canvas_overlay=False):
    folder.mkdir(parents=True, exist_ok=False)
    commit = subprocess.check_output(['git', 'rev-parse', '--verify', f'{revision}^{{commit}}'], cwd=REPO, text=True).strip()
    tree = subprocess.check_output(['git', 'rev-parse', f'{commit}^{{tree}}'], cwd=REPO, text=True).strip()
    archive = subprocess.check_output(['git', 'archive', '--format=tar', commit, 'winui'], cwd=REPO)
    with tarfile.open(fileobj=io.BytesIO(archive)) as files:
        files.extractall(folder, filter='data')
    overlay_hashes = {}
    if fix_overlay:
        for relative in FIX_OVERLAYS:
            source = REPO / relative
            target = folder / relative
            shutil.copyfile(source, target)
            overlay_hashes[relative] = hashlib.sha256(source.read_bytes()).hexdigest()
        relative = 'winui/src/MediaTools.WinUI/Win2D/CategoryBlocksCanvas.cs'
        source = REPO / relative
        target = folder / relative
        shutil.copyfile(source, target)
        overlay_hashes[relative] = hashlib.sha256(source.read_bytes()).hexdigest()
    if motion_overlay:
        relative = 'winui/src/MediaTools.WinUI/MainWindow.Visuals.cs'
        source = REPO / relative
        target = folder / relative
        shutil.copyfile(source, target)
        overlay_hashes[relative] = hashlib.sha256(source.read_bytes()).hexdigest()
    if preview_overlay:
        for relative in ['winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs',
                         'winui/src/MediaTools.WinUI/Win2D/CategoryBlocksCanvas.cs']:
            source = REPO / relative
            target = folder / relative
            shutil.copyfile(source, target)
            overlay_hashes[relative] = hashlib.sha256(source.read_bytes()).hexdigest()
    if canvas_overlay:
        relative = 'winui/src/MediaTools.WinUI/Win2D/CategoryBlocksCanvas.cs'
        source = REPO / relative
        target = folder / relative
        shutil.copyfile(source, target)
        overlay_hashes[relative] = hashlib.sha256(source.read_bytes()).hexdigest()
    project = folder / 'winui/src/MediaTools.WinUI'
    manifest = {str(path.relative_to(folder)): hashlib.sha256(path.read_bytes()).hexdigest()
                for path in (folder / 'winui/src').rglob('*.cs')}
    (folder / 'sources.json').write_text(json.dumps({'commit': commit, 'tree': tree, 'source_files': manifest,
                                                       'source_overlay_sha256': overlay_hashes,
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
    revision_label = commit
    build_record = build_with_version(command, folder / 'build.log', f'desktop probe {folder.parent.name}/{folder.name}',
                                      revision_label, cwd=folder, timeout=600)
    (folder / 'build-version.json').write_text(json.dumps(build_record, ensure_ascii=False, indent=2), encoding='utf-8')
    print((folder / 'build.log').read_text('utf-8-sig', errors='replace')[-1200:], flush=True)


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
        sample = source / 'photo.jpg'
        sample.write_bytes(b'bench')
        with sample.open('r+b') as stream:
            os.fsync(stream.fileno())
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
    settle_script = r"$ErrorActionPreference='Stop';$sw=[Diagnostics.Stopwatch]::StartNew();$quiet=0;$samples=@();while($sw.Elapsed.TotalSeconds -lt 60 -and $quiet -lt 4){$cpu=Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor|Where-Object {$_.Name -eq '_Total'};$disk=Get-CimInstance Win32_PerfFormattedData_PerfDisk_LogicalDisk|Where-Object {$_.Name -eq 'D:'};$physical=Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk|Where-Object {$_.Name -match ' D:'}|Select-Object -First 1;$s=[ordered]@{cpu=$cpu.PercentProcessorTime;volume_write_bps=$disk.DiskWriteBytesPersec;volume_busy=$disk.PercentDiskTime;volume_queue=$disk.CurrentDiskQueueLength;physical_write_bps=$physical.DiskWriteBytesPersec;physical_busy=$physical.PercentDiskTime;physical_queue=$physical.CurrentDiskQueueLength};$samples+=,$s;if($s.cpu -lt 20 -and $s.volume_write_bps -lt 1048576 -and $s.volume_busy -lt 10 -and $s.volume_queue -le 1 -and $s.physical_write_bps -lt 1048576 -and $s.physical_busy -lt 10 -and $s.physical_queue -le 1){$quiet++}else{$quiet=0};if($quiet -lt 4){Start-Sleep -Milliseconds 500}};[ordered]@{quiet=($quiet -ge 4);quiet_samples=$quiet;history=$samples}|ConvertTo-Json -Compress"
    settled = subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', settle_script],
                             stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                             creationflags=subprocess.CREATE_NO_WINDOW, timeout=55)
    if settled.returncode != 0:
        raise RuntimeError('磁盘静稳探测失败：' + settled.stderr.decode('utf-8', 'replace')[-500:])
    disk_settle = json.loads(settled.stdout.decode('utf-8-sig').strip().splitlines()[-1])
    if not disk_settle['quiet']:
        raise RuntimeError('夹具写入后目标物理盘未静稳：' + json.dumps(disk_settle, ensure_ascii=False))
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
    version_build = json.loads((folder / 'build-version.json').read_text(encoding='utf-8-sig'))
    data['app_version'] = version_build['version']
    data['version_build_record_sha256'] = hashlib.sha256((folder / 'build-version.json').read_bytes()).hexdigest().upper()
    data['source_revision'] = (folder / 'commit.txt').read_text(encoding='ascii').strip()
    data['source_tree'] = json.loads((folder / 'sources.json').read_text(encoding='utf-8'))['tree']
    data['desktop_probe_sha256'] = desktop.digest(folder / 'winui/src/MediaTools.WinUI/DesktopProbe.cs')
    if data['desktop_probe_sha256'] != json.loads((folder / 'sources.json').read_text(encoding='utf-8'))['desktop_probe_sha256']:
        raise ValueError('探针哈希不一致')
    data['source_overlay_sha256'] = json.loads((folder / 'sources.json').read_text(encoding='utf-8')).get('source_overlay_sha256', {})
    data['disk_settle'] = disk_settle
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
    parser.add_argument('--fix-overlay', action='store_true')
    parser.add_argument('--motion-overlay', action='store_true')
    parser.add_argument('--preview-overlay', action='store_true')
    parser.add_argument('--canvas-overlay', action='store_true')
    parser.add_argument('--modes', nargs='+', choices=['cold', 'warm', 'ui', 'lut', 'shots', 'scroll'], default=['cold', 'warm', 'ui', 'lut', 'shots'])
    options = parser.parse_args()
    if not options.label.isalnum():
        raise ValueError('测试批次只允许字母与数字')
    package = EVIDENCE / 'desktop' / options.label / options.side
    prepare(package, options.revision or ('8ce381a' if options.side == 'before' else 'ae9bd48'), options.fix_overlay,
            options.motion_overlay, options.preview_overlay, options.canvas_overlay)
    sample = package / 'fixture'
    fixture(sample)
    for mode in options.modes:
        launch(package, sample, mode)
