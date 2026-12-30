"""同一段 4K 视频、同一滤镜，分离解码、帧编码与跨进程传输。"""
import json
from pathlib import Path
import subprocess
import sys
import time

root = Path(sys.argv[1])
base = [root / 'tools/svc137ffmpeg.exe', '-nostdin', '-hide_banner', '-loglevel', 'error',
        '-err_detect', 'ignore_err', '-fflags', '+discardcorrupt+genpts', '-ss', '0.000',
        '-i', root / 'input/p30.mp4', '-map', '0:V:0', '-an', '-sn', '-dn', '-frames:v', '120']
filters = ['-vf', "fps=30,scale='min(3840,iw)':'min(2160,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos",
           '-threads', '0', '-pix_fmt', 'rgba']
pam = filters + ['-c:v', 'pam', '-f', 'image2pipe', 'pipe:1']
raw = filters + ['-c:v', 'rawvideo', '-f', 'rawvideo', 'pipe:1']
cases = [('decode', ['-f', 'null', 'pipe:1'], False), ('rgba', filters + ['-f', 'null', 'pipe:1'], False),
         ('pam', pam, False), ('pam-ipc', pam, True), ('raw', raw, False), ('raw-ipc', raw, True)]
results = []
buffer = bytearray(1024 * 1024)
for i in range(3):
    for case, flags, read in cases if i % 2 == 0 else reversed(cases):
        size = 0
        start = time.perf_counter()
        with subprocess.Popen(base + flags, stdout=subprocess.PIPE if read else subprocess.DEVNULL,
                              creationflags=subprocess.CREATE_NO_WINDOW) as child:
            if read:
                while count := child.stdout.readinto(buffer):
                    size += count
                assert size >= 120 * 3840 * 2160 * 4
            assert child.wait(timeout=45) == 0
        elapsed = time.perf_counter() - start
        results.append(dict(case=case, run=i+1, ms=elapsed*1000, fps=120/elapsed, size=size))
        print(case, i+1, round(120/elapsed, 2), size, flush=True)
with (root / sys.argv[2]).open('x') as out:
    json.dump(results, out, indent=2)
