"""合成库基准。各条件顺序执行，每轮启动新进程，保留原始帧记录。"""
import argparse
import json
from pathlib import Path
import subprocess
import statistics

parser = argparse.ArgumentParser()
parser.add_argument('root', type=Path)
parser.add_argument('label')
parser.add_argument('--repeat', type=int, default=3)
parser.add_argument('--bench', type=Path)
parser.add_argument('--only', nargs='+')
args = parser.parse_args()
root = args.root.resolve()
exe = args.bench or root / 'artifacts/bin/Bench/release/Bench.exe'
results = root / args.label
results.mkdir(exist_ok=True)
scenarios = ['transcode', 'remux', 'boss-ipc', 'worker-ipc', 'ingest', 'settings', 'updates']
if args.only and 'pipe' in args.only:
    scenarios.extend(['pipe 0', 'pipe 1048576', 'pipe 65536'])
for fps, width in [(60, 1920), (30, 3840)]:
    for backend in ['mpv', 'ffmpeg']:
        for mode in ['raw', 'lut']:
            scenarios.append(f'{backend} {fps} {width} {mode}')


def summarize(data):
    if not isinstance(data.get('frames'), list):
        return data
    frames = data['frames']
    elapsed = frames[-1]['arrived'] - frames[0]['arrived']
    advance = frames[-1]['PositionMs'] - frames[0]['PositionMs']
    return dict(hw=data['hw'], backend=data['backend'], frames=len(frames),
                fps=round((len(frames) - 1) * 1000 / elapsed, 3), speed=round(advance / elapsed, 4),
                firstMs=round(frames[0]['arrived'], 3), dropped=data['DroppedTotal'],
                renderMs=round(statistics.median(f['renderMs'] for f in frames[1:]), 3),
                acquireMs=round(statistics.median(f['acquisitionMs'] for f in frames[1:]), 3))


for i in range(1, args.repeat + 1):
    for case in scenarios:
        if args.only and case.split()[0] not in args.only:
            continue
        label = f"{case.replace(' ', '-')}-{i}"
        dest = results / (label + '.json')
        if dest.exists():
            raise FileExistsError(dest)
        run = subprocess.run([exe, root, *case.split()], capture_output=True, timeout=75,
                             creationflags=subprocess.CREATE_NO_WINDOW)
        if run.stderr:
            (results / (label + '.err')).write_bytes(run.stderr)
        if run.returncode:
            print(label, run.returncode, run.stderr.decode('utf-8', 'replace')[:1000], flush=True)
            raise SystemExit(1)
        row = json.loads(run.stdout)
        dest.write_bytes(run.stdout)
        print(label, summarize(row['data']), flush=True)
