"""按全量验证方案生成可复查的本地合成素材，目录必须为新建目录。"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import shutil
import subprocess

import numpy as np
from PIL import Image, ImageDraw, ImageFont

SEED = 20261226


def digest(path):
    with path.open('rb') as source:
        return hashlib.file_digest(source, 'sha256').hexdigest()


def make_image(folder, index):
    w, h = [(4320, 3240), (4500, 3000), (4800, 2700)][index % 3]
    if index % 2:
        w, h = h, w
    orientation = (1, 6, 8)[index // 4 % 3]
    rng = np.random.default_rng(SEED + index)
    picture = Image.fromarray(rng.integers(0, 256, size=(h, w, 3), dtype=np.uint8))
    draw = ImageDraw.Draw(picture)
    for x, y, color in [(0, 0, 'red'), (w-240, 0, 'lime'), (0, h-240, 'blue'), (w-240, h-240, 'yellow')]:
        draw.rectangle((x, y, x+239, y+239), fill=color)
    draw.text((w//2, h//2), f'{index+1:03}', font=ImageFont.truetype('arialbd.ttf', 480),
              fill='white', anchor='mm', stroke_width=18, stroke_fill='black')
    exif = Image.Exif()
    exif[274] = orientation
    path = folder / f'大图 {index+1:03}.jpg'
    picture.save(path, quality=94, exif=exif)
    with Image.open(path) as check:
        check.load()
        assert check.size == (w, h) and check.getexif()[274] == orientation
    assert 10*1024**2 <= path.stat().st_size <= 20*1024**2, path
    return dict(width=w, height=h, exif=orientation, path=path)


def execute(*args):
    return subprocess.check_output(args, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))


def make_video(folder, index):
    ext = ('mp4', 'mov', 'mkv', 'webm')[index % 4]
    sound = index // 4 % 2 == 1
    size = '288x512' if index // 8 % 2 else '512x288'
    name = '长文件名 范例 ' * 6 if index % 17 == 0 else ''
    path = folder / f'视频 {index+1:03} {name}测试.{ext}'
    source = f'testsrc2=s={size}:r=24,noise=alls=9:allf=t:all_seed={SEED+index}'
    args = ['ffmpeg', '-nostdin', '-v', 'error', '-f', 'lavfi', '-i', source]
    if sound:
        args += ['-f', 'lavfi', '-i', f'sine=frequency={350+index}:sample_rate=48000',
                 '-c:a', 'libopus' if ext == 'webm' else 'aac']
    if ext == 'webm':
        args += ['-c:v', 'libvpx-vp9', '-deadline', 'realtime', '-cpu-used', '6',
                 '-b:v', '700k', '-minrate', '700k', '-maxrate', '700k', '-bufsize', '700k']
    else:
        args += ['-c:v', 'libx264', '-preset', 'veryfast', '-b:v', '700k', '-minrate', '700k',
                 '-maxrate', '700k', '-bufsize', '700k', '-x264-params', 'nal-hrd=cbr']
    execute(*args, '-flags:v', '+bitexact', '-fflags', '+bitexact', '-threads', '1', '-t', '0.8', str(path))
    data = json.loads(execute('ffprobe', '-v', 'error', '-show_entries',
                              'stream=codec_type,codec_name,width,height:format=duration', '-of', 'json', str(path)))
    execute('ffmpeg', '-v', 'error', '-xerror', '-threads', '1', '-i', str(path), '-f', 'null', '-')
    assert 0.2 <= float(data['format']['duration']) <= 1
    assert any(s['codec_type'] == 'audio' for s in data['streams']) == sound
    assert 50*1024 <= path.stat().st_size <= 500*1024, (path, path.stat().st_size)
    return dict(path=path, **data)


def generate(root, resume_photos=False):
    if root.exists() and not resume_photos:
        raise FileExistsError(f'refusing to reuse fixture root: {root}')
    if not root.exists():
        root.mkdir(parents=True)
    items = []
    for group, count, create in [('photos', 100, make_image), ('videos', 200, make_video)]:
        folder = root/group
        if resume_photos and group == 'photos':
            files = sorted(folder.glob('大图 *.jpg'))
            if len(files) != count:
                raise ValueError(f'expected {count} generated photos to resume, found {len(files)}')
            for path in files:
                with Image.open(path) as photo:
                    photo.load()
                    assert 10*1024**2 <= path.stat().st_size <= 20*1024**2
                    assert photo.getexif().get(274) in (1, 6, 8)
            for path in files:
                items.append(dict(file=path.relative_to(root).as_posix(), bytes=path.stat().st_size,
                                  sha256=digest(path)))
            print(group, count, 'verified existing generated photos', flush=True)
            continue
        if folder.exists() and group == 'videos' and resume_photos:
            for path in folder.iterdir():
                if not path.is_file() or not path.name.startswith('视频 ') or path.suffix.lower() not in {'.mp4', '.mov', '.mkv', '.webm'}:
                    raise ValueError(f'refusing to replace unexpected file in generated video fixture: {path}')
                path.unlink()
        else:
            folder.mkdir()
        with ThreadPoolExecutor(3) as pool:
            for row in pool.map(lambda i: create(folder, i), range(count)):
                path = row.pop('path')
                items.append(dict(file=path.relative_to(root).as_posix(), bytes=path.stat().st_size,
                                  sha256=digest(path), **row))
        print(group, count, 'decoded', flush=True)
    shutil.copytree(root/'videos', root/'folder200')
    for row in items[:]:
        if row['file'].startswith('videos/'):
            items.append(dict(row, file=row['file'].replace('videos/', 'folder200/')))
    (root/'manifest.json').write_text(json.dumps(dict(seed=SEED, items=items), ensure_ascii=False, indent=2), encoding='utf8')


def verify(root):
    items = json.loads((root/'manifest.json').read_text(encoding='utf8'))['items']
    assert len({r['sha256'] for r in items}) == 300 and len(items) == 500
    for group in ('photos', 'videos', 'folder200'):
        files = {root/r['file']: r for r in items if r['file'].startswith(group+'/')}
        assert files.keys() == set((root/group).iterdir())
        for path, row in files.items():
            assert path.stat().st_size == row['bytes'] and digest(path) == row['sha256'], path
        sizes = [r['bytes'] for r in files.values()]
        print(group, len(files), 'min', min(sizes), 'max', max(sizes), 'total', sum(sizes), 'SHA256 OK')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('root', type=Path)
    parser.add_argument('--verify', action='store_true')
    parser.add_argument('--resume-photos', action='store_true')
    args = parser.parse_args()
    if not args.verify:
        generate(args.root, args.resume_photos)
    verify(args.root)
