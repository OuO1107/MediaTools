"""Package the slim GPUI preview build.

External tools (ffmpeg, ffprobe, libmpv, orientation model, ONNX runtime) are
resolved at runtime from WinGet / %LocalAppData%\\MediaTools\\Dependencies in
line with the WinUI build and must not be shipped in the archive.

The legacy .NET self-contained `bosskey/` and `decrypt-worker/` publish
directories are replaced wholesale by the Rust binaries from
`desktop/target/release/`; only `MediaTools.WinUI.exe`, bundled parse-video,
the still-.NET EncryptedMusicHelper plus its shared root runtime, and those
two Rust executables are packed.
"""
from pathlib import Path
import zipfile, hashlib, datetime, sys, json, subprocess

base = Path(__file__).resolve().parents[1] / 'desktop' / 'target'
manifest = json.loads((Path(__file__).resolve().parent / 'gpui-tools.json').read_text(encoding='utf8'))
stage = base / 'gpui-preview-stage'
run = base / sys.argv[1]
app = run / 'app'
run.mkdir()
app.mkdir()
assert not list(app.iterdir())
report = run / 'package.jsonl'


def log(event, **values):
    obj = dict(time=datetime.datetime.now().astimezone().isoformat(timespec='seconds'), event=event, **values)
    with report.open('a', encoding='utf8') as f:
        print(json.dumps(obj, default=str, ensure_ascii=False), file=f)
    print(event, str(values)[:230], flush=True)


def sha(file):
    with file.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()


def excluded(rel):
    if any(rel.startswith(prefix) for prefix in manifest['excludedPrefixes']):
        return True
    return rel in manifest['excludedPaths']


exe = base / 'release' / 'mt-app.exe'
name = 'MediaTools.WinUI.exe'
rust_dirs = tuple(manifest['rustRuntimeDirectories'])
rust_bins = {entry['path']: base / entry['source'] for entry in manifest['rustBinaries']}
assert set(rust_bins) == {
    'bosskey/MediaTools.BossKeyAgent.exe',
    'decrypt-worker/MediaTools.DecryptWorker.exe',
}, 'unexpected Rust process layout'
all_stage = {f.relative_to(stage).as_posix(): f for f in stage.rglob('*') if f.is_file() and f.suffix.lower() not in {'.pdb', '.ilk'}}
replaced_runtime = {rel: f for rel, f in all_stage.items() if rel.startswith(rust_dirs)}
all_stage = {rel: f for rel, f in all_stage.items() if not rel.startswith(rust_dirs)}
files = {rel: f for rel, f in all_stage.items() if not excluded(rel)}
excluded_files = {rel: f for rel, f in all_stage.items() if excluded(rel)}
assert not any(excluded(rel) for rel in files), 'excluded path leaked into package'
files[name] = exe
for dest, source in rust_bins.items():
    assert source.is_file() and source.stat().st_size > 0, source
    files[dest] = source
must = [
    name, 'MediaTools.WinUI.dll', 'MediaTools.WinUI.deps.json', 'MediaTools.WinUI.runtimeconfig.json',
    'rust_lut_backend.dll', 'MediaTools.EncryptedMusicHelper.exe',
    'bosskey/MediaTools.BossKeyAgent.exe', 'decrypt-worker/MediaTools.DecryptWorker.exe',
    'Tools/parse-video.exe',
]
for rel in must:
    assert files[rel].stat().st_size > 0, rel
must_not = [
    'Tools/ffmpeg.exe', 'Tools/ffprobe.exe', 'ffmpeg-shared', 'Tools/libmpv-2.dll',
    'Assets/Models/orientation.onnx', 'Dependencies/onnx-runtime', 'bosskey/DirectML.dll',
    'bosskey/onnxruntime.dll',
    # 子进程只允许落 bosskey/ 与 decrypt-worker/ 子目录；根目录不得再出现同名
    # exe 或旧 .NET apphost 配套文件（T1/B1：定位错根目录旧残留的复发闸门）。
    'MediaTools.BossKeyAgent.exe', 'MediaTools.BossKeyAgent.dll',
    'MediaTools.BossKeyAgent.deps.json', 'MediaTools.BossKeyAgent.runtimeconfig.json',
    'MediaTools.DecryptWorker.exe', 'MediaTools.DecryptWorker.dll',
    'MediaTools.DecryptWorker.deps.json', 'MediaTools.DecryptWorker.runtimeconfig.json',
    'MediaTools.BossKeyAgent', 'MediaTools.DecryptWorker',
]
for rel in must_not:
    assert not any(k == rel or k.startswith(rel + '/') for k in files), rel
# The two process directories contain exactly one native .NET-free executable
# each; no old apphost assemblies, runtimeconfig/deps JSON, CLR or private DLLs.
for rel in files:
    if rel.startswith(rust_dirs):
        assert rel in rust_bins, f'stale runtime file leaked into package: {rel}'
assert not any(
    f.lower().endswith(('settings.json', 'auth.dpapi', 'history.json', 'mcp-state.json'))
    for f in files
)
for entry in manifest['bundled']:
    assert sha(files[entry['path']]).upper() == entry['sha256'].upper(), entry['path']
commit = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=base).decode().strip()
log(
    'pack', command=sys.argv, code_commit=commit, release_source=exe, stage=stage,
    file_count=len(files), uncompressed=sum(f.stat().st_size for f in files.values()),
    excluded_file_count=len(excluded_files), excluded_bytes=sum(f.stat().st_size for f in excluded_files.values()),
    replaced_runtime_file_count=len(replaced_runtime),
    replaced_runtime_bytes=sum(f.stat().st_size for f in replaced_runtime.values()),
    rust_binaries=[dict(path=dest, source=str(source), bytes=source.stat().st_size) for dest, source in rust_bins.items()],
    zip_method='ZIP_DEFLATED level 1', clean_dir=app, initial_files=len(list(app.iterdir())),
)
archive = run / 'MediaTools-1.0.140-gpui-preview-win-x64.zip'
with zipfile.ZipFile(archive, 'x', compression=zipfile.ZIP_DEFLATED, compresslevel=1) as z:
    for key in sorted(files):
        z.write(files[key], key)
archive_sha = sha(archive)
log('zip', path=archive, size=archive.stat().st_size, sha256=archive_sha)
(run / 'SHA256SUMS.txt').write_text(archive_sha + '  ' + archive.name + '\n', encoding='ascii')
with zipfile.ZipFile(archive) as z:
    assert len(z.namelist()) == len(files) and set(z.namelist()) == set(files)
    assert not list(app.iterdir())
    z.extractall(app)
out = {}
for key in sorted(files):
    dest = app / key
    digest = sha(dest)
    assert digest == sha(files[key]), key
    out[key] = dict(bytes=dest.stat().st_size, sha256=digest)
    if key in must:
        log('verified', path=key, **out[key])
(run / 'files.json').write_text(json.dumps(out, indent=2, ensure_ascii=False) + '\n', encoding='utf8')
log(
    'unpack', path=app, verified_sha256=len(out), mismatches=0, exit_code=0,
    excluded=[{'path': k, 'bytes': v.stat().st_size} for k, v in sorted(excluded_files.items())],
)
