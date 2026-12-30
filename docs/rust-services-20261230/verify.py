"""复算服务层自测与生产入口对照。Python 3.10+，只读取归档，不访问本机配置。"""
from pathlib import Path
from statistics import median
from zipfile import ZipFile
import hashlib
import json
import re


def normalize_cube(data):
    cache = data['dircache']['value']
    ticks = cache[3].pop('ticks')
    for item in cache[5]['items']:
        assert item.pop('LastWriteTimeUtcTicks') == ticks
    for key in ('keys', 'payloadKeys'):
        cache[4][key].sort()
    cache[5]['norm'] = re.sub(r'\\(before|after2)\\out\\', r'\\out\\', cache[5]['norm'])
    for case in ('frame_extract_ok', 'frame_extract_junk'):
        text = json.dumps(data[case], ensure_ascii=False)
        text = re.sub(r' @ [0-9a-fA-F]{16}\]', ' @ ptr]', text)
        data[case] = json.loads(re.sub(r'\.frame-[0-9a-f]{32}', '.frame-id', text))
    return data


def compare_services(read, baseline):
    fields = {'ingest': ('SourceHash', 'SourceLength'), 'settings': ('rounds', 'ThemeMode'),
              'updates': ('rounds',), 'transcode': ('UsedTranscode', 'bytes'),
              'remux': ('UsedTranscode', 'bytes')}
    for case, keys in fields.items():
        old, new = [], []
        for run in range(1, 4):
            name = f'{case}-{run}.json'
            a = json.loads(baseline.read('final137/' + name))['data']
            b = read('services/' + name)['data']
            assert all(a[k] == b[k] for k in keys), name
            old.append(a['ms'])
            new.append(b['ms'])
        print(case, 'ms', round(median(old), 2), round(median(new), 2))
    for run in range(1, 4):
        assert read('services/common-before.json')['data'] == read(f'services/common-{run}.json')['data']
        assert read('services/settings-before.json') == read(f'services/settings-after-{run}.json')
    before, after = [read(f'parity/lut-{label}.json') for label in ('before', 'after2')]
    assert len(before) == 213 and normalize_cube(before) == normalize_cube(after)
    media = read('parity/format.json')
    assert media['valid_media_count'] == media['valid_media_decoded_fingerprint_equal_count'] == 22
    assert media['selftest_pass_lines_equal'] and not media['only_post'] and not media['only_baseline']
    for mode, result in read('parity/orient.json').items():
        assert result['same_count'] and not result['diffs'] and result['files'] == 6
        old, new = [read(f'parity/orient/production-{state}-{mode}.json') for state in ('baseline', 'migrated')]
        assert old == new and len(old['files']) == 6
    assert read('parity/sortplan.json')['functional_checks_equal']
    verification = read('ingest-check/service-results.json')
    assert verification['result'] == 'PASS' and verification['assertions'] == 312
    for case in ('remux', 'transcode'):
        outputs = read('services/media-hashes.json')[case]
        assert len(outputs) == 6 and len({row['streams'] for row in outputs}) == 1
        if case == 'transcode':
            assert len({row['file'] for row in outputs}) == 1


def compare_timeline(archive, read, revision):
    count = 0
    for case in ('normal_default', 'normal_single', 'stress500_single', 'stress1000_single', 'controls_normal'):
        before, after = [read(f'resolve/{version}-{case}.json') for version in ('pre', 'post')]
        assert 'b994c4a' in before['apiVersion'] and revision in after['apiVersion']
        for result in (before, after):
            assert result['allChecksPassed'] and not result['errors']
            assert result['passedCheckCount'] == result['checkCount'] > 0
        if case == 'controls_normal':
            steps = [report['controls']['steps'] for report in (before, after)]
            assert [step['success'] for step in steps[0]] == [True, False, False, False, True]
            for left, right in zip(*steps, strict=True):
                for key in ('step', 'success', 'progress_percents'):
                    assert left.get(key) == right.get(key)
                if not left['success']:
                    assert left['message'] == right['message']
            continue
        old, new = [report['run']['conversions'][0] for report in (before, after)]
        assert old['success'] and new['success']
        for key in ('progress_percents', 'log_count', 'published_file_count', 'requestedOutputTypes'):
            assert old[key] == new[key], (case, key)
        folders = [f'resolve/{version}/{case}/' for version in ('pre', 'post')]
        names = [{f[len(folder):] for f in archive.namelist() if f.startswith(folder)} for folder in folders]
        assert names[0] == names[1] and len(names[0]) == old['published_file_count']
        for name in sorted(names[0]):
            pair = []
            for folder, row in zip(folders, (old, new)):
                value = archive.read(folder + name)
                directory = row['output_directory']
                if name.endswith('.json'):
                    value = json.loads(value.decode('utf-8-sig').replace(json.dumps(directory)[1:-1], 'OUTPUT'))
                elif name.endswith('.txt'):
                    value = value.replace(directory.encode(), b'OUTPUT')
                pair.append(value)
            assert pair[0] == pair[1], (case, name)
            count += 1
        print(case, 'ms', old['elapsed_ms'], new['elapsed_ms'])
    assert count == 21
    print('Resolve: 21/21, controls OK')


def compare_policies(read, revision):
    before, after = [read('parity/policy/' + variant + '.json') for variant in ('before', 'after')]
    assert 'b994c4a' in before.pop('version') and revision in after.pop('version')
    assert before == after
    counts = {key: len(rows) for key, rows in after.items()}
    assert counts == {'vectors': 7, 'votes': 30, 'covers': 7}
    print('Policy', counts)
    files = read('parity/zip-orient/after-files.json')
    assert files['MediaTools.Services.dll'].upper() == read('release/zip-player.json')['runtimeAfter']['servicesSha256']
    assert files['rust_lut_backend.dll'].upper() == read('player/files.json')['rust_lut_backend.dll']
    for mode in ('accurate', 'fast', 'live'):
        pair = [read(f'parity/zip-orient/{version}-{mode}.json') for version in ('before', 'after')]
        for rows in pair:
            if mode == 'live':
                assert rows[1]['Success'] and rows[1]['targetInsideHorizontal'] and rows[1]['readOk']
                assert rows[2]['Success'] and rows[2]['sha256Restored'] and rows[2]['RotationRestoredCount'] == 1
                assert rows[2]['sha256Before'] == rows[2]['sha256After']
                for key in ('target', 'ManifestPath'):
                    del rows[1][key]
            else:
                assert len(rows[0]['files']) == 6
                if mode == 'accurate':
                    assert all(file['framesUsed'] > 0 for file in rows[0]['files'])
        assert pair[0] == pair[1], mode
        print('ZIP orientation', mode, 'OK')


def verify_release(archive, read, revision, package):
    release = read('release/github.json')
    versions = read('release/github-list.json')
    assert [v['tagName'] for v in versions if v['isLatest']] == ['v1.0.134']
    assert release['tagName'] == 'v1.0.138' and release['targetCommitish'] == revision
    assert release['isPrerelease'] and not release['isDraft']
    assert release['body'].strip() == archive.read('release/notes.md').decode('utf-8').strip()
    assert not re.search(r'[\x00-\x09\x0b-\x1f\x7f-\x9f]', release['body'])
    assert len(release['assets']) == 3
    assert {item['name'] for item in release['assets']} == set(package['sha256'])
    for item in release['assets']:
        assert item['state'] == 'uploaded' and item['size'] > 0
        assert item['digest'] == 'sha256:' + package['sha256'][item['name']]
    refs = {ref: commit for commit, ref in (line.split() for line in archive.read('release/refs.txt').decode('utf-8-sig').splitlines())}
    assert refs['refs/tags/v1.0.138'] == revision
    assert refs['refs/heads/OuO1107/onnx-rust-20261230'] == revision
    assert refs['refs/heads/main'] == '9a9338df18880855ee1262945e685ff3d8e2fafb'
    print(release['url'], '3/3 uploaded')


def compare_player(read, revision):
    files = read('player/files.json')
    reference = None
    for variant in ('pre', 'mid', 'integrated'):
        wall = []
        for run in range(1, 4):
            name = f'player/sequence/{variant}-seq-r{run}.json'
            result = read(name)
            runtime = result['runtimeAfter']
            if variant == 'integrated':
                assert runtime['servicesSha256'] == files['MediaTools.Services.dll']
                assert runtime['servicesVersion'] == '1.0.138+' + revision
                assert any(m['module'].lower() == 'rust_lut_backend.dll' and
                           m['sha256'] == files['rust_lut_backend.dll'] for m in runtime['loadedModules'])
            pool, stats = result['pool'], result['stats']
            assert pool['RentCount'] == pool['ReturnCount'] == 120
            assert pool['OutstandingCount'] == pool['DuplicateReturnCount'] == 0
            assert stats['Produced'] == stats['Yielded'] == stats['Accounted'] == 120
            assert stats['DroppedTotal'] == 0
            frames = result['frames']
            assert len(frames) == len({row['Sha256'] for row in frames}) == 120
            for i, row in enumerate(frames):
                assert row['Index'] == i and row['PositionMs'] == round(1000 * i / 30)
                assert (row['Width'], row['Height'], row['Bytes']) == (3840, 2160, 33177600)
            hashes = [row['Sha256'] for row in frames]
            if reference is None:
                reference = hashes
            assert reference == hashes, name
            wall.append(result['playbackWallMs'])
        print(variant, '120/120 × 3, wall ms', round(median(wall), 2))
    bundled = read('release/zip-player.json')
    assert bundled['runtimeAfter']['servicesVersion'] == '1.0.138+' + revision
    assert any(m['module'].lower() == 'rust_lut_backend.dll' and m['sha256'] == files['rust_lut_backend.dll']
               for m in bundled['runtimeAfter']['loadedModules'])
    assert [row['Sha256'] for row in bundled['frames']] == reference
    assert bundled['positionsExact'] and bundled['stats']['DroppedTotal'] == 0
    assert bundled['pool']['RentCount'] == bundled['pool']['ReturnCount'] == 120
    assert bundled['pool']['OutstandingCount'] == bundled['pool']['DuplicateReturnCount'] == 0
    print('ZIP: 120/120')
    for backend in ('ffmpeg', 'mpv'):
        for grade in ('raw', 'lut'):
            for version in ('baseline', 'integrated'):
                rows = []
                for run in range(1, 4):
                    data = read(f'player/timing/{version}-{backend}-{grade}-r{run}.json')
                    frames = data['frames']
                    elapsed = frames[-1]['ArrivedMs'] - frames[0]['ArrivedMs']
                    advance = frames[-1]['PositionMs'] - frames[0]['PositionMs']
                    assert data['framesCount'] == len(frames) > 1 and elapsed > 0
                    assert data['pool']['OutstandingCount'] == data['pool']['DuplicateReturnCount'] == 0
                    assert data['pool']['RentCount'] == data['pool']['ReturnCount']
                    runtime = data['runtimeAfter']
                    if version == 'integrated':
                        assert runtime['servicesSha256'] == files['MediaTools.Services.dll']
                        assert any(m['module'].lower() == 'rust_lut_backend.dll' and
                                   m['sha256'] == files['rust_lut_backend.dll'] for m in runtime['loadedModules'])
                    else:
                        assert 'b994c4a' in runtime['servicesVersion']
                    if grade == 'lut':
                        assert data['backend'] == 'D3D11-GPU'
                    if backend == 'mpv':
                        assert data['hw'] == 'd3d11va-copy'
                    if backend == 'ffmpeg':
                        assert len(frames) + data['dropped']['DroppedTotal'] == 120
                        assert data['dropped']['Accounted'] == data['dropped']['Produced'] == 120
                    drops = data['dropped']['DroppedTotal'] if backend == 'ffmpeg' else None
                    rows.append(((len(frames) - 1) * 1000 / elapsed, advance / elapsed, elapsed,
                                 median(frame['RenderMs'] for frame in frames[1:]), drops))
                print(backend, grade, version, 'fps / speed / ms / render ms',
                      [round(median(col), 4) for col in list(zip(*rows))[:4]],
                      'fps', [round(row[0], 3) for row in rows],
                      'drops', [row[4] for row in rows] if backend == 'ffmpeg' else 'n/a')


def compare_renderer(read, revision):
    files = read('player/files.json')
    for kind in ('ffmpeg', 'mpv'):
        for state in ('cold', 'warm'):
            for index in (1, 2, 3):
                row = read(f'player/renderer/{kind}-{state}-{index}.json')
                runtime = row['runtimeAfter']
                assert revision in runtime['servicesVersion']
                assert runtime['servicesSha256'] == files['MediaTools.Services.dll']
                assert any(m['module'].lower() == 'rust_lut_backend.dll' and m['sha256'] == files['rust_lut_backend.dll']
                           for m in runtime['loadedModules'])
                assert (row['warmupMs'] > 0) == (state == 'warm') and row['backend'] == 'D3D11-GPU'
                assert row['pool']['OutstandingCount'] == row['pool']['DuplicateReturnCount'] == 0
                assert row['pool']['RentCount'] == row['pool']['ReturnCount']
                frames = row['frames']
                elapsed = frames[-1]['ArrivedMs'] - frames[0]['ArrivedMs']
                assert len(frames) == row['framesCount'] and elapsed > 0
                fps = (len(frames) - 1) * 1000 / elapsed
                gaps = None
                if kind == 'ffmpeg':
                    gaps = [(i, round((b['PositionMs'] - a['PositionMs']) * 0.03) - 1)
                            for i, (a, b) in enumerate(zip(frames, frames[1:])) if b['PositionMs'] - a['PositionMs'] > 50]
                    missing = sum(count for _, count in gaps)
                    assert missing == row['dropped']['DroppedByChannel'] == row['dropped']['DroppedTotal']
                    assert len(frames) + missing == row['dropped']['Produced'] == row['dropped']['Accounted'] == 120
                else:
                    assert row['hw'] == 'd3d11va-copy'
                print(kind, state, index, 'fps', round(fps, 3), 'warmup/first/rest ms',
                      round(row['warmupMs'], 1), round(frames[0]['RenderMs'], 1),
                      round(median(f['RenderMs'] for f in frames[1:]), 1), 'gaps after frame', gaps)


def main():
    if not __debug__:
        raise RuntimeError('复核需要 Python 断言，请关闭 -O。')
    folder = Path(__file__).parent
    with ZipFile(folder / 'verification.zip') as archive, ZipFile(folder / 'baseline.zip') as baseline:
        def read(name):
            return json.loads(archive.read(name))

        assert hashlib.sha256((folder / 'baseline.zip').read_bytes()).hexdigest() == 'fe58712b5844901d8e5719954a2ebc17c04dcd3d4cb2917f746248c72e5afea4'
        digests = read('sha256.json')
        assert set(digests) | {'sha256.json'} == set(archive.namelist())
        for name, digest in digests.items():
            assert hashlib.sha256(archive.read(name)).hexdigest() == digest, name
        gates = read('gates.json')
        revision = gates[-1]['revision']
        assert revision == 'e2a19efedb623cea3398c760d28f6e23260bcd23'
        assert len(gates) == 20 and gates[-1]['rust'] == 169 and len(gates[-1]['skips']) == 3
        for gate in gates:
            assert gate['rust'] > 0 and gate['warnings'] == gate['errors'] == 0
            prefix = 'gates/' + gate['label'] + '/'
            rust, dotnet, full = [archive.read(prefix + name + '.log').decode('utf-8-sig')
                                  for name in ('rust', 'dotnet', 'full')]
            assert f"test result: ok. {gate['rust']} passed; 0 failed" in rust and 'warning:' not in rust
            assert '0 个警告' in dotnet and '0 个错误' in dotnet
            assert gate['end'] == full.strip().splitlines()[-1] == 'selftest full ok'
            assert gate['cases'] == len(re.findall('^== ', full, re.M)) == 21
            assert gate['skips'] == [line for line in full.splitlines() if line.startswith('SKIP')]
        print(len(gates), 'gates', revision, gates[-1]['rust'], 'Rust tests', len(gates[-1]['skips']), 'SKIP records')
        package = read('release/artifacts.json')
        assert package['revision'] == revision
        assert package['files'] == 97 and len(package['assemblies']) == 6
        verify_release(archive, read, revision, package)
        assert package['native'] == read('player/files.json')['rust_lut_backend.dll']
        checksums = archive.read('release/SHA256SUMS.txt')
        assert hashlib.sha256(checksums).hexdigest() == package['sha256']['SHA256SUMS.txt']
        for line in checksums.decode('utf-8-sig').splitlines():
            digest, name = line.split('  ')
            assert package['sha256'][name] == digest
        for length in (258, 259, 260, 261, 272, 298):
            output = archive.read(f'long-paths/{length}.log').decode('utf-8')
            assert f'STAGING {length} ' in output and 'PASS_PHOTO_LAYOUT_MODULE checks=35' in output
        for label in ('baseline', 'post'):
            log = archive.read(f'parity/updates/{label}/UpdateServiceSelfTest.log').decode('utf-8-sig')
            sequence = next(line for line in log.splitlines() if line.startswith('UPDATE_CHANGED_SEQUENCE:'))
            assert sequence in full and 'total=17' in sequence
        cpu = [archive.read(f'parity/cpu-{label}.log').decode('utf-8-sig').splitlines()
               for label in ('before', 'after')]
        assert len(cpu[0]) == 25 and cpu[0] == cpu[1]
        for case, marker in [('card', 'PASS 58 assertions'), ('stage3', 'PASS_STAGE3_INGEST checks=55'),
                             ('verify', 'PASS 312 assertions'), ('prod', 'PASS_PROD_SYNTHETIC')]:
            output = archive.read(f'ingest-check/{case}.log').decode('utf-8-sig')
            assert marker in output and not re.search('^FAIL', output, re.M)
            if case == 'prod':
                assert len(re.findall('^PASS ', output, re.M)) == 22
        update = [archive.read(f'parity/updateio-{label}.txt').decode('utf-8-sig').splitlines()
                  for label in ('baseline', 'final')]
        assert all('37 assertions' in rows[-1] for rows in update)
        assert len(update[0]) == len(update[1])
        for left, right in zip(update[0][1:], update[1][1:]):
            assert re.sub(r'/[a-f0-9]{32}', '/id', left) == re.sub(r'/[a-f0-9]{32}', '/id', right)
        compare_policies(read, revision)
        compare_services(read, baseline)
        compare_timeline(archive, read, revision)
        compare_player(read, revision)
        compare_renderer(read, revision)
    print('PASS')


if __name__ == '__main__':
    main()
