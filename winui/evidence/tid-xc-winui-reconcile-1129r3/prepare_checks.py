#!/usr/bin/env python3
"""复制已封存自测到 r3，新产物仅写本轮，业务断言保持原样。"""
import difflib
import hashlib
import json
from pathlib import Path
import shutil

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
OLD = BASE.parent / 'tid-xc-winui-reconcile-1129r2'
SORT = ROOT.parent / 'wt-sorttl/winui/evidence/tid-xc-winui-sorttlrestore-1129r4'
records = []


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def copy(source, target, replacements=()):
    assert not target.exists(), str(target)
    target.parent.mkdir(parents=True, exist_ok=True)
    if replacements:
        original = source.read_text()
        text = original
        for old, new in replacements:
            assert text.count(old) == 1, old
            text = text.replace(old, new)
        target.write_text(text)
        target.with_suffix(target.suffix + '.adaptation.diff').write_text(''.join(difflib.unified_diff(
            original.splitlines(True), text.splitlines(True), fromfile=str(source), tofile=str(target))))
    else:
        shutil.copy2(source, target)
    records.append({'source': str(source), 'source_sha256': sha(source), 'copy': str(target),
                    'copy_sha256': sha(target), 'adaptations': len(replacements)})


def main():
    for directory in ['inputs', 'reference-packages']:
        for source in (OLD / directory).rglob('*'):
            if source.is_file():
                copy(source, BASE / source.relative_to(OLD))
    for name in ['run_settings_checks.py', 'run_ingest_checks.py', 'IngestSkipSelfTest.cs', 'SettingsReconcileSelfTest.cs']:
        changes = [('tid-xc-winui-reconcile-1129r2', 'tid-xc-winui-reconcile-1129r3')] if name == 'run_ingest_checks.py' else []
        copy(OLD / name, BASE / name, changes)
    for source in (OLD / 'bosskey317').rglob('*'):
        if source.is_file() and not source.name.endswith('.diff'):
            changes = [('tid-xc-winui-reconcile-1129r2', 'tid-xc-winui-reconcile-1129r3')] if source.name == 'run_all.py' else []
            copy(source, BASE / source.relative_to(OLD), changes)
    start_path = BASE / 'bosskey317/START.json'
    old_start = json.loads(start_path.read_text())
    # r3 聚合器只改任务归属；仍逐件冻结所有输入并另留来源哈希。
    start_path.rename(BASE / 'bosskey317/START.r2.json')
    old_start['copied_suite'] = {name: sha(BASE / 'bosskey317' / name) for name in old_start['copied_suite']}
    start_path.write_text(json.dumps(old_start, ensure_ascii=False, indent=2) + '\n')
    for name in ['RestoreSelfTest.cs', 'ExtraRestoreSelfTest.cs', 'ReviewRegressionSelfTest.cs', 'verify_extra.py']:
        copy(SORT / name, BASE / name)
    source = SORT / 'verify_restore.py'
    original = source.read_text()
    model_start = original.index('        model = ui / "Settings/WinUiSettings.cs"')
    model_end = original.index('        uisources += shared', model_start)
    generator = '''        spec = importlib.util.spec_from_file_location("fixbatch_generator", WINUI / "tools/run_fixbatch_checks.py")'''
    old_fence = '''        expected_paths = {"winui/src/MediaTools.WinUI/Pages/" + name + suffix for name in ("SorterPage", "TimelinePage")
                          for suffix in (".xaml", ".xaml.cs", "Support.cs")}
        # 王姐 r4 追认既有 LastReportPath 接缝；不改产品逻辑及测试断言。
        expected_paths.add("src/MediaTools.Modules/Sorter/SorterService.cs")'''
    copy(source, BASE / source.name, [
        ('"tid-xc-winui-sorttlrestore-1129r4"', '"tid-xc-winui-reconcile-1129r3"'),
        ('cwd=ROOT, env=env', 'cwd=work, env=env'),
        (generator, '''        spec = importlib.util.spec_from_file_location("settings_generator", EVIDENCE / "run_settings_checks.py")'''),
        (original[model_start:model_end], '        # 合后模型和颜色类型已在 uisources 内，绝不借副本替代。\n'),
        ('        report["ui_sources"] =', '        uirefs += sorted((EVIDENCE / "reference-packages").glob("download-*/extracted/lib/net10.0*/*.dll"))\n        report["ui_sources"] ='),
        (old_fence, '        expected_paths = {entry["file"] for entry in json.loads((EVIDENCE / "file-plan.json").read_text())["files"]}'),
    ])
    copy(SORT / 'verify_review.py', BASE / 'verify_review.py', [
        ('"ToolOptions tools = new ToolOptions();" in scan and "ToolOptions tools = new ToolOptions();" in start',
         '"ToolOptions tools = new ToolOptions();" in scan and "_tasks.SortAsync(sorter, root, options, null," in start and "var tools = new ToolOptions();" in (ROOT / "winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs").read_text()'),
    ])
    before = json.loads((BASE / 'main-before.json').read_text())
    (BASE / 'source-baseline.json').write_text(json.dumps({name: item['sha256'] for name, item in before.items()}, indent=2) + '\n')
    (BASE / 'runner-provenance.json').write_text(json.dumps({'note': 'C# 业务断言未改；沿用 Timeline 一条隔离文案适配。整理页自动工具定位静态合同改查协调器原逻辑及传实例接线；围栏改为本单30件；所有 UI 类型使用合后主树。', 'files': records}, ensure_ascii=False, indent=2) + '\n')
    print('PASS_PREPARE_RUNNERS files=' + str(len(records)))


if __name__ == '__main__':
    main()
