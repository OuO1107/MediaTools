#!/usr/bin/env python3
"""仅暂存30件产品文件及本轮可审阅证据，不收既有脏树、二进制或夹具素材。"""
import json
from pathlib import Path
import subprocess

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]


def main():
    audit = json.loads((BASE / 'audit-pre-stage.json').read_text())
    assert audit['result'] == 'PASS_SCOPE'
    initial_staged = set(filter(None, subprocess.check_output(
        ['git', '-C', str(ROOT), 'diff', '--cached', '--name-only', '-z']).decode().split('\0')))
    plan = json.loads((BASE / 'file-plan.json').read_text())
    products = [entry['file'] for entry in plan['files']]
    assert len(products) == 30
    selected = set()
    for path in BASE.rglob('*'):
        if not path.is_file() or path.is_symlink():
            continue
        relative = path.relative_to(BASE)
        direct = len(relative.parts) == 1 and path.suffix in {'.py', '.cs', '.json', '.md', '.txt', '.log'}
        source = (relative.parts[0] in {'inputs', 'backups', 'manual-diffs'}
                  and (path.suffix in {'.cs', '.py', '.diff', '.xaml', '.txt'} or path.name == 'SHA256SUMS'))
        boss = (relative.parts[0] == 'bosskey317' and
                ((len(relative.parts) == 2 and path.suffix in {'.py', '.cs', '.json', '.log', '.diff'})
                 or (len(relative.parts) > 2 and relative.parts[1] in {'backups', 'before'} and path.suffix == '.cs')))
        report = path.name in {'report.json', 'inputs-before.json', 'legacy-classified.json', 'legacy-isolation.json', 'service-results.json'}
        compiler = path.suffix == '.rsp'
        patch = path.name.endswith('.adaptation.diff')
        if direct or source or boss or report or compiler or patch:
            selected.add(str(path.relative_to(ROOT)))
    manifest_path = BASE / 'stage-candidates.json'
    selected.add(str(manifest_path.relative_to(ROOT)))
    manifest_path.write_text(json.dumps({'product_files': products, 'evidence_files': sorted(selected),
                                         'note': '不暂存DLL、素材、运行HOME/cache、参考包或其它轮次未跟踪文件。'}, ensure_ascii=False, indent=2) + '\n')
    files = products + sorted(selected)
    assert initial_staged <= set(files), '暂存区出现本轮清单外文件，停止'
    # 既有规则忽略日志/备份；仅对已逐件核准的本轮证据显式强制加入，不改忽略规则。
    subprocess.run(['git', '-C', str(ROOT), 'add', '-f', '--', *files], check=True)
    actual = subprocess.check_output(['git', '-C', str(ROOT), 'diff', '--cached', '--name-only', '-z']).decode().split('\0')
    assert set(filter(None, actual)) == set(files)
    print('PASS_EXACT_STAGE products=' + str(len(products)) + ' evidence=' + str(len(selected))
          + ' bytes=' + str(sum((ROOT / name).stat().st_size for name in files)))


if __name__ == '__main__':
    main()
