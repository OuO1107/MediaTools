#!/usr/bin/env python3
"""从 r3 生成本单隔离 runner；不回写来源，不改 C# 业务断言。"""
from datetime import datetime
import difflib
import hashlib
import json
from pathlib import Path
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
SOURCE = BASE.parent / 'tid-xc-winui-reconcile-1129r3'
FENCES = [
    'src/MediaTools.Modules/Sorter/SorterService.cs',
    'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs',
    'winui/src/MediaTools.WinUI/Pages/SorterPageSupport.cs',
]


def main():
    adaptations = {
        'verify_restore.py': [
            ('WINUI = ROOT / "winui"', 'WINUI = ROOT / "winui"\nINPUTS = EVIDENCE.parent / "tid-xc-winui-reconcile-1129r3"'),
            ('"task_id": "tid-xc-winui-reconcile-1129r3"', '"task_id": "tid-xc-winui-reconcile-1129r4"'),
            ('[EVIDENCE / "RestoreSelfTest.cs"]', '[INPUTS / "RestoreSelfTest.cs"]'),
            ('EVIDENCE / "run_settings_checks.py"', 'INPUTS / "run_settings_checks.py"'),
            ('EVIDENCE / "reference-packages"', 'INPUTS / "reference-packages"'),
            ('baseline = json.loads((EVIDENCE / "source-baseline.json").read_text())',
             'baseline = json.loads((EVIDENCE / "baseline.json").read_text())["tracked_sha256"]'),
            ('expected_paths = {entry["file"] for entry in json.loads((EVIDENCE / "file-plan.json").read_text())["files"]}',
             'expected_paths = set(' + repr(FENCES) + ')'),
        ],
        'run_ingest_checks.py': [
            ('TASK = "tid-xc-winui-reconcile-1129r3"',
             'TASK = "tid-xc-winui-reconcile-1129r4"\nINPUTS = BASE.parent / "tid-xc-winui-reconcile-1129r3"'),
            ('BASE / "IngestSkipSelfTest.cs"', 'INPUTS / "IngestSkipSelfTest.cs"'),
            ('BASE / "reference-packages"', 'INPUTS / "reference-packages"'),
            ('BASE / "run_settings_checks.py"', 'INPUTS / "run_settings_checks.py"'),
        ],
    }
    records = []
    for name, replacements in adaptations.items():
        source = SOURCE / name
        raw = source.read_bytes()
        original = raw.decode()
        adapted = original
        for old, new in replacements:
            assert adapted.count(old) == 1, (name, old)
            adapted = adapted.replace(old, new)
        target = BASE / name
        with target.open('x') as out:
            out.write(adapted)
        backup = BASE / 'backups/runners' / name
        backup.parent.mkdir(parents=True, exist_ok=True)
        with backup.open('xb') as out:
            out.write(raw)
        diff = ''.join(difflib.unified_diff(original.splitlines(True), adapted.splitlines(True),
                                           fromfile=str(source), tofile=str(target)))
        (BASE / (name + '.adaptation.diff')).write_text(diff)
        records.append({'source': str(source), 'copy': str(target),
                        'source_sha256': hashlib.sha256(raw).hexdigest(),
                        'adapted_sha256': hashlib.sha256(target.read_bytes()).hexdigest(),
                        'replacements': len(replacements), 'business_assertions_changed': False})
    result = {'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(), 'runners': records,
              'scope_contract': 'r3 的整合前 baseline/30 件围栏换为本单开工 baseline/3 件围栏；非业务断言放宽',
              'unchanged_business_test_sources': {str(path): hashlib.sha256(path.read_bytes()).hexdigest() for path in [
                  SOURCE / 'RestoreSelfTest.cs', SOURCE / 'IngestSkipSelfTest.cs',
                  ROOT / 'winui/tests/SorterPageSupportSelfTest.cs', ROOT / 'winui/tests/IngestVerifySelfTest.cs']}}
    (BASE / 'runner-provenance.json').write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n')
    print('已生成两个隔离 runner；C# 业务断言零改动；差异见 *.adaptation.diff')


if __name__ == '__main__':
    main()
