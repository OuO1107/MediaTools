"""从原始结果复核三轮中位、时钟倍率和逐帧一致性。"""
import json
from pathlib import Path
from statistics import median
import sys
import zipfile

root = Path(sys.argv[1])
files = ['before.json', 'after.json', 'stages137.json']


def read(name):
    return json.loads((root / name).read_bytes())


def show(case, rows):
    assert len(rows) == 3
    print(case, {key: round(median(row[key] for row in rows), 4) for key in rows[0]})


before, after = [read(name)['data']['hashes'] for name in files[:2]]
assert len(before) == 120 and before == after
print('120/120 RGBA SHA256 equal')
for folder in ['final137', 'player137', 'pipe137b', 'fix1']:
    groups = {}
    for path in sorted((root / folder).glob('*.json')):
        files.append(path.relative_to(root).as_posix())
        data = read(path.relative_to(root))['data']
        case = path.stem.rsplit('-', 1)[0]
        if 'children' in data:
            probe, encode = data['children']
            assert all(p['ExitCode'] == 0 for p in (probe, encode))
            assert probe['ProcessName'] == 'svc137ffprobe' and encode['ProcessName'] == 'svc137ffmpeg'
            assert data['UsedTranscode'] == (case == 'transcode')
            sample = dict(ms=data['ms'], ffmpeg=encode['ms'], ffprobe=probe['ms'],
                          external=100*(encode['ms']+probe['ms'])/data['ms'])
        elif case == 'worker-ipc':
            assert data['ExitCode'] == 0
            sample = dict(ms=data['ms'], connect=data['connectedMs'], share=100*data['connectedMs']/data['ms'])
        elif case == 'boss-ipc':
            sample = dict(ms=data['ms'], wire=data['wireMs'], status=data['statusMs'], share=100*data['wireMs']/data['ms'])
        elif isinstance(data.get('frames'), list):
            frames = data['frames']
            elapsed = frames[-1]['arrived'] - frames[0]['arrived']
            advance = frames[-1]['PositionMs'] - frames[0]['PositionMs']
            assert frames[-1]['PositionMs'] >= 6000
            if data['grade']:
                assert data['backend'] == 'D3D11-GPU'
            if case.startswith('mpv'):
                assert data['hw'] == 'd3d11va-copy'
            sample = dict(fps=(len(frames)-1)*1000/elapsed, speed=advance/elapsed,
                          first=frames[0]['arrived'], render=median(f['renderMs'] for f in frames[1:]))
        elif case.startswith('pipe'):
            assert data['bytes'] == 120*3840*2160*4
            sample = dict(fps=data['fps'])
        else:
            sample = dict(ms=data['ms'])
        groups.setdefault(case, []).append(sample)
    for case, rows in groups.items():
        show(folder+'/'+case, rows)
    assert len(groups) == dict(final137=7, player137=8, pipe137b=3, fix1=4)[folder]
stages = read('stages137.json')
for case in sorted({s['case'] for s in stages}):
    show(case, [dict(fps=s['fps']) for s in stages if s['case'] == case])
if len(sys.argv) > 2:
    with zipfile.ZipFile(sys.argv[2], 'x', compression=zipfile.ZIP_DEFLATED) as archive:
        for name in files:
            archive.write(root / name, name)
        log = (root / 'player-build.log').read_text(encoding='utf-8')
        archive.writestr('player-build-result.txt', log[log.rindex('已成功生成。'):])
