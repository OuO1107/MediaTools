"""离线核对同帧预测、最终分类、ORT 节点与三进程测量。Python 3.11+。"""
import hashlib
import json
from collections import Counter
from pathlib import Path, PureWindowsPath
from statistics import median
import struct
from zipfile import ZipFile

ROOT = Path(__file__).parent
RAW = ROOT / 'raw.zip'
CASES = {'scan': (1100, 298), 'large': (3, 9), 'single_video': (1, 3), 'single_image': (1, 0)}
METRICS = ['wall_s', 'job_cpu_total_s', 'job_peak_mem_mib', 'io_read_bytes', 'io_write_bytes']


def get(name):
    return json.loads(archive.read(name))


def files(folder, case, index=1):
    data = get(f'{folder}/run{index}.json')
    run, = data['Runs']
    assert data['Workers'] == 32
    assert (run['Files'], run['FramesUsed']) == CASES[case], folder
    if run['FramesUsed']:
        assert 'directml=true' in run['AdapterLog'].lower() and 'RTX 3060' in run['AdapterLog']
    details = {str(PureWindowsPath(row['Path']).relative_to(data['Root'])):
               tuple(row[key] for key in ['Category', 'Review', 'FramesUsed', 'Error', 'Bytes'])
               for row in run['FileDetails']}
    assert len(details) == run['Files'] == len(run['FileDetails'])
    assert sum(row[2] for row in details.values()) == run['FramesUsed']
    return details


def predictions(side, case):
    folder = f'diagnostic/{side}/{case}'
    assert files(folder, case) == expected[case]
    records = {}
    for line in archive.read(folder + '/predictions.jsonl').splitlines():
        row = json.loads(line)
        key = row['relative'], row['position']
        assert key not in records and row['UsedDirectMl']
        if row['position'] != 'vote':
            assert len(bytes.fromhex(row['tensor'])) == 32
        values = [*row['Probabilities'], row['HorizontalScore'], row['VerticalScore'], row['Confidence']]
        records[key] = row['tensor'], row['decision'], struct.pack('<6fd', *values)
    required = set()
    for path, (_, _, count, _, _) in expected[case].items():
        assert count in (0, 1, 3)
        if count:
            required.add((path, '50%'))
        if count == 3:
            required.update((path, phase) for phase in ('20%', '80%', 'vote'))
    assert records.keys() == required, required.symmetric_difference(records)
    return records


def metrics(case, side):
    folder = f'{side}/{case}'
    rows = []
    for i in range(1, 4):
        job = get(f'{folder}/runner{i}.json')
        assert job['job_assigned'] and not job['timed_out'] and job['exit_code'] == 0
        data = get(f'{folder}/run{i}.json')
        values = {key: job[key] for key in METRICS}
        if case == 'onnx':
            assert data['Sessions'] == 1 and data['Calls'] == 20 and data['DirectMl']
            assert 'RTX 3060' in data['Adapter']
            values.update(ms=data['PerCallMs'], create_ms=data['CreateMs'])
        else:
            actual = files(folder, case, i)
            diff = sorted(path for path in actual.keys() | expected[case].keys() if actual.get(path) != expected[case].get(path))
            assert not diff, (folder, i, diff)
            run = data['Runs'][0]
            values.update(ms=run['ElapsedMs'])
            if case.startswith('single_'):
                values.update(identify_ms=run['FileDetails'][0]['IdentifyMs'])
        rows.append(values)
    results = {}
    for key in rows[0]:
        samples = [row[key] for row in rows]
        results[key] = [median(samples), min(samples), max(samples)]
    return results


if __name__ == '__main__':
    if not __debug__:
        raise RuntimeError('复核需启用断言')
    with ZipFile(RAW) as archive:
        expected = {case: files(('original/' if case in ('scan', 'large') else 'reference/') + case, case) for case in CASES}
        results = {'raw_sha256': hashlib.sha256(RAW.read_bytes()).hexdigest()}
        for case in [*CASES, 'onnx']:
            sides = ['reference', 'rust'] if case.startswith('single_') else ['original', 'reference', 'rust']
            results[case] = {side: metrics(case, side) for side in sides}
        scan = expected['scan']
        results['scan']['categories'] = Counter(row[0] for row in scan.values())
        results['scan']['review'] = sum(row[1] for row in scan.values())
        results['scan']['errors'] = sum(bool(row[3]) for row in scan.values())
        hashes = get('rust/scan/inputs.json')
        assert all(str(PureWindowsPath('SorterInput') / path) in hashes for path in scan)
        assert hashes[str(PureWindowsPath('Tools/orientation.onnx'))] == 'cffe911c1dff47fbfbbd90110aaab9c07134645c460d35b3ae8832079bea91ba'
        for case in ('scan','large'):
            old, new = predictions('csharp', case), predictions('rust', case)
            changes = sorted(key for key in old if old[key] != new[key])
            assert not changes, changes
            votes = sum(phase == 'vote' for _, phase in old)
            results[case].update(frames=len(old)-votes, votes=votes, differences=len(changes))
        manifest = get('manifest.json')
        csharp = get('diagnostic/csharp/manifest.json')
        assert csharp['Analyzer.cs'] == get('diagnostic/rust/manifest.json')['Analyzer.cs']
        assert csharp['Classifier.cs'] == get('diagnostic/reference/manifest.json')['Classifier.cs']
        for side in ('reference','csharp','rust'):
            other = get(f'diagnostic/{side}/manifest.json')
            for file in ('onnxruntime.dll', 'DirectML.dll', 'rust_lut_backend.dll', 'BugBatchABackendSelfTest.exe'):
                assert manifest[file] == other[file], (file, side)
        packaged = get('package136/manifest.json')
        for file in ('MediaTools.Services.dll', 'rust_lut_backend.dll', 'DirectML.dll'):
            assert packaged[file] == manifest[file]
        assert packaged['onnxruntime.dll'] != manifest['onnxruntime.dll']
        for variant in ('profile', 'package136'):
            assert files(variant, 'scan') == expected['scan']
            assert 'provider=DmlExecutionProvider' in get(variant + '/run1.json')['Runs'][0]['AdapterLog']
            profiles = [path for path in archive.namelist() if path.startswith(variant + '/onnx-')]
            events = [event for path in profiles for event in get(path)]
            nodes = [event['args'] for event in events if event['cat'] == 'Node']
            assert len(nodes) == CASES['scan'][1] + len(profiles) and profiles
            assert len(nodes) == sum(e['name'] == 'model_run' for e in events)
            assert all(n['provider'] == 'DmlExecutionProvider' and n['op_name'].startswith('DmlFusedNode')
                       and n['input_type_shape'] == [{'float':[1,3,384,384]}] and n['output_type_shape'] == [{'float':[1,4]}] for n in nodes)
            results[variant] = dict(sessions=len(profiles), dml_nodes=len(nodes),
                                    cpu_nodes=sum(n['provider'] == 'CPUExecutionProvider' for n in nodes))
        assert b'16 passed; 0 failed' in archive.read('rust-final.log')
        assert '0 个错误' in archive.read('build-final.log').decode('utf-8')
        assert '0 个警告' in archive.read('build-final.log').decode('utf-8')
        assert b'selftest full ok' in archive.read('full-final.log')
    print(json.dumps(results, indent=2))
