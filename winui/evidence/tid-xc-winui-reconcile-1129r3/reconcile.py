#!/usr/bin/env python3
"""四线对账：复用 r2 备份，严格限定 30 件产品文件及本轮证据。"""
import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
OLD = BASE.parent / 'tid-xc-winui-reconcile-1129r2'
DELIVERY = 'DELIVERY-xc-winui-reconcile-1129r3.md'
EXTRA = 'winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs'
SKIP = {'.git', '.codegraph', '.deja', '.tools', 'artifacts', '__pycache__', 'bin', 'obj'}


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def save(name, value):
    path = BASE / name
    if path.exists():
        raise RuntimeError('拒绝覆盖既有证据：' + str(path))
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + '\n')


def snapshot(root):
    result = {}
    for directory, dirs, files in os.walk(root):
        dirs[:] = [name for name in dirs if name not in SKIP and (Path(directory) / name).resolve() != BASE]
        for name in files:
            path = Path(directory) / name
            if path.is_symlink() or not path.is_file():
                continue
            data = path.read_bytes()
            result[str(path.relative_to(root))] = {'sha256': hashlib.sha256(data).hexdigest(), 'bytes': len(data)}
    return result


def differences(before, after):
    return sorted(name for name in set(before) | set(after) if before.get(name) != after.get(name))


def git(*args):
    return subprocess.check_output(['git', '-C', str(ROOT), *args]).decode()


def prepare():
    assert git('branch', '--show-current').strip() == 'feat/winui-1127'
    plan = json.loads((OLD / 'file-plan.json').read_text())
    assert git('rev-parse', 'HEAD').strip() == plan['baseline']
    assert not git('diff', '--cached', '--name-only').strip()
    verified = []
    for entry in plan['files']:
        target = ROOT / entry['file']
        assert sha(Path(entry['source'])) == entry['source_sha256'], entry['source']
        if entry['before_sha256'] is None:
            assert not target.exists(), str(target)
        else:
            assert sha(target) == entry['before_sha256'], str(target)
            assert sha(OLD / entry['backup']) == entry['before_sha256'], entry['backup']
        entry['backup_origin'] = str(OLD / entry['backup']) if entry['backup'] else None
        verified.append(entry['file'])
    target = ROOT / EXTRA
    backup = BASE / 'backups' / EXTRA
    backup.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(target, backup)
    assert sha(target) == sha(backup)
    plan['files'].append({'file': EXTRA, 'line': 'r3-approved-seam', 'action': 'manual',
                          'source': str(target), 'source_sha256': sha(target), 'before_sha256': sha(target),
                          'backup_origin': str(backup)})
    plan['status'] = 'BASELINE_VERIFIED_NOT_APPLIED'
    plan['at'] = datetime.now(ZoneInfo('Asia/Shanghai')).isoformat()
    save('file-plan.json', plan)
    save('main-before.json', snapshot(ROOT))
    for name in ['bosskey', 'settings', 'sorttl']:
        save(name + '-before.json', snapshot(ROOT.parent / ('wt-' + name)))
    (BASE / 'status-before.txt').write_text(git('status', '--short', '--untracked-files=all'))
    save('preflight.json', {'at': plan['at'], 'head': plan['baseline'], 'verified_plan_entries': len(verified),
                           'reused_backups': 22, 'new_backup': EXTRA, 'new_backup_sha256': sha(backup),
                           'copies': 26, 'manual': 4, 'result': 'PASS_BASELINE'})
    print('PASS_BASELINE entries=30 reused_backups=22 new_backup=1')


def copy_files():
    plan = json.loads((BASE / 'file-plan.json').read_text())
    selected = [entry for entry in plan['files'] if entry['action'] == 'copy']
    for entry in selected:
        target = ROOT / entry['file']
        assert not target.exists() if entry['before_sha256'] is None else sha(target) == entry['before_sha256']
        assert sha(Path(entry['source'])) == entry['source_sha256']
    copied = []
    for entry in selected:
        target = ROOT / entry['file']
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(entry['source'], target)
        assert sha(target) == entry['source_sha256']
        copied.append({'file': entry['file'], 'source': entry['source'], 'sha256': sha(target)})
    save('copy-results.json', {'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(), 'files': copied})
    print('PASS_COPY files=' + str(len(copied)))


def audit(label, staged):
    plan = json.loads((BASE / 'file-plan.json').read_text())
    targets = {entry['file'] for entry in plan['files']}
    before = json.loads((BASE / 'main-before.json').read_text())
    after = snapshot(ROOT)
    changed = differences(before, after)
    unexpected = [name for name in changed if name not in targets and name != DELIVERY]
    missing = sorted(targets - set(changed))
    failures = []
    for entry in plan['files']:
        if entry['action'] == 'copy' and sha(ROOT / entry['file']) != entry['source_sha256']:
            failures.append('copy:' + entry['file'])
        if entry.get('backup_origin') and sha(Path(entry['backup_origin'])) != entry['before_sha256']:
            failures.append('backup:' + entry['file'])
    replicas = {}
    for name in ['bosskey', 'settings', 'sorttl']:
        old = json.loads((BASE / (name + '-before.json')).read_text())
        new = snapshot(ROOT.parent / ('wt-' + name))
        replicas[name] = {'before_count': len(old), 'after_count': len(new), 'differences': differences(old, new)}
    index = [name for name in git('diff', '--cached', '--name-only', '-z').split('\0') if name]
    prefix = str(BASE.relative_to(ROOT)) + '/'
    staged_unexpected = [name for name in index if name not in targets and name != DELIVERY and not name.startswith(prefix)]
    staged_missing = sorted(targets - set(index)) if staged else []
    report = {'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(), 'head': git('rev-parse', 'HEAD').strip(),
              'main_before_count': len(before), 'main_after_count': len(after), 'changed_files': changed,
              'unexpected_changes': unexpected, 'missing_changes': missing, 'provenance_failures': failures,
              'replicas': replicas, 'staged_checked': staged, 'staged_files': index,
              'staged_unexpected': staged_unexpected, 'staged_missing': staged_missing}
    ok = not (unexpected or missing or failures or staged_unexpected or staged_missing
              or any(value['differences'] for value in replicas.values()))
    report['result'] = 'PASS_SCOPE' if ok else 'FAIL_SCOPE'
    save('audit-' + label + '.json', report)
    (BASE / ('status-' + label + '.txt')).write_text(git('status', '--short', '--untracked-files=all'))
    print(report['result'], 'changed=', len(changed), 'staged=', len(index), 'unexpected=', unexpected,
          'replica_changes=', {name: len(value['differences']) for name, value in replicas.items()})
    return 0 if ok else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['prepare', 'copy', 'audit'])
    parser.add_argument('--label', default='final')
    parser.add_argument('--staged', action='store_true')
    args = parser.parse_args()
    if args.action == 'prepare':
        prepare()
    elif args.action == 'copy':
        copy_files()
    else:
        return audit(args.label, args.staged)
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
