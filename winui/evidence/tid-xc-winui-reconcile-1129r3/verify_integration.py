#!/usr/bin/env python3
"""逐段证明四个手工接缝，源码事实和运行结果分开记录。"""
from datetime import datetime
import difflib
import hashlib
import json
from pathlib import Path
from zoneinfo import ZoneInfo

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
OLD = BASE.parent / 'tid-xc-winui-reconcile-1129r2'


def between(text, start, end):
    return text[text.index(start):text.index(end)]


def main():
    checks = {}
    plan = json.loads((BASE / 'file-plan.json').read_text())
    finals = []
    for entry in plan['files']:
        current = (ROOT / entry['file']).read_bytes()
        finals.append({'file': entry['file'], 'source_line': entry['line'], 'action': entry['action'],
                       'before_sha256': entry['before_sha256'], 'source': entry['source'],
                       'source_sha256': entry['source_sha256'], 'after_sha256': hashlib.sha256(current).hexdigest()})
    rel = 'src/MediaTools.Modules/Sorter/SorterService.cs'
    service = (ROOT / rel).read_text()
    stripped = service.replace('        // 仅暴露本批已经返回的报告路径，清单收尾抛错时供跑后留存；不改变整理流程。\n', '')
    stripped = stripped.replace('        public string LastReportPath { get; private set; } = string.Empty;\n', '')
    stripped = stripped.replace('            LastReportPath = string.Empty;\n', '')
    stripped = stripped.replace('                                LastReportPath = result.ReportPath;\n', '')
    stripped = stripped.replace('                LastReportPath = result.ReportPath;\n', '')
    checks['SorterService 除属性和三处赋值外逐字等于主树改前，包括完整 onlyFiles 白名单链'] = stripped == (OLD / 'backups' / rel).read_text()
    checks['LastReportPath 返回分支早于清单 Finish，准确 RESULT 分支立即保存'] = (
        service.index('                LastReportPath = result.ReportPath;') < service.index('                session.Finish(result.Success);')
        and 'result.ReportPath = summary.report_path ?? string.Empty;\n                                LastReportPath = result.ReportPath;' in service)

    rel = 'winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs'
    coordinator = (ROOT / rel).read_text()
    old = (BASE / 'backups' / rel).read_text()
    original_body = old[old.index('            try\n', old.index('        public Task<SortResult> SortAsync(')):]
    current_body = coordinator[coordinator.index('            try\n', coordinator.index('public Task<SortResult> SortAsync(SorterService')):]
    checks['接收实例重载的完整业务方法体及全部检查点/清单/Recent/Revision 收尾逐字保留'] = original_body == current_body
    checks['原入口仅新建实例后转调，新重载不再新建或清缓存'] = (
        'CancellationToken cancellation) => SortAsync(new SorterService(), root, options, onlyFiles, progress, log, cancellation);' in coordinator
        and coordinator.count('new SorterService()') == 1 and 'ClearSessionCache' not in coordinator)
    checks['MutateAsync 与 VerifyAsync 原租约实现逐字保留'] = coordinator[:coordinator.index('        public Task<SortResult> SortAsync(')] == old[:old.index('        public Task<SortResult> SortAsync(')]

    rel = 'winui/src/MediaTools.WinUI/Settings/WinUiSettings.cs'
    settings = (ROOT / rel).read_text()
    settings_source = (ROOT.parent / 'wt-settings' / rel).read_text()
    stripped_settings = settings
    for line in ['        public bool IngestCopyXml { get; set; }\n',
                 '        public bool IngestCopyAndSort { get; set; } = true;\n',
                 '                IngestCopyXml = IngestCopyXml,\n',
                 '                IngestCopyAndSort = IngestCopyAndSort,\n']:
        assert stripped_settings.count(line) == 1
        stripped_settings = stripped_settings.replace(line, '')
    checks['设置线完整结果加回主树收卡两个字段及 Copy；去掉这四行即与源设置版逐字相同'] = stripped_settings == settings_source
    (BASE / 'manual-diffs/WinUiSettings.cs.diff').write_text(''.join(difflib.unified_diff(
        (OLD / 'backups' / rel).read_text().splitlines(True), settings.splitlines(True),
        fromfile='main-before/' + rel, tofile='reconciled/' + rel)))

    rel = 'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs'
    page = (ROOT / rel).read_text()
    old_page = (OLD / 'backups' / rel).read_text()
    undo = between(page, '        private async void OnUndo(', '        private CancellationTokenSource BeginOperation(')
    undo = undo.replace('            InvalidateScan("撤销会改变文件状态，需重新扫描；也可直接开始整理。");\n', '')
    checks['撤销方法除作废扫描一行外逐字保留主树，包括确认后的 Revision 重核及 MutateAsync'] = undo == between(old_page, '        private async void OnUndo(', '        private CancellationTokenSource BeginOperation(')
    start = between(page, '        private async void OnStart(', '        private async void OnUndo(')
    checks['页面消费一次预扫描服务并交给协调器，无页面裸 Run 绕过'] = (
        'var sorter = _scanService ?? new SorterService();' in start
        and start.index('_scanService = null;') < start.index('_tasks.SortAsync(sorter, root, options, null,')
        and 'sorter.Run(' not in page and 'feedback.ReportProgress, Log, cancellation.Token' in start)
    checks['异常报告与实际排序使用同一个 sorter 变量，不猜最新 CSV'] = 'reportPath = sorter.LastReportPath;' in start and 'runReport.PreserveFileReport(reportPath, logFolder)' in start
    checks['CSV 收尾成功或异常均进入 finally 同步共享清单并 EndOperation'] = (
        'catch (Exception error)\n                {\n                    ShowPageError("CSV 报告收尾失败"' in start
        and 'if (_tasks.Revision != revision) SyncSharedManifest();' in start
        and start.index('ShowPageError("CSV 报告收尾失败"') < start.index('if (_tasks.Revision != revision) SyncSharedManifest();'))
    checks['锁条件同时保留共享写者和报告打开状态'] = 'IsBusy || _selecting || _confirming || _openingReport || _tasks.IsMutating' in page
    checks['共享 Revision 改变及扫描期间漏过共享通知均作废旧扫描'] = (
        'InvalidateScan("共用整理记录已变化' in page
        and '扫描忙时跳过的共享通知在此补同步' in page)
    result = {'at': datetime.now(ZoneInfo('Asia/Shanghai')).isoformat(), 'source_checks': checks,
              'passed': sum(checks.values()), 'total': len(checks),
              'kind': '逐段源码等价性，不能代替业务运行或 Windows UI 验收',
              'files': finals, 'result': 'PASS_INTEGRATION_SOURCE' if all(checks.values()) else 'FAIL'}
    (BASE / 'integration-source.json').write_text(json.dumps(result, ensure_ascii=False, indent=2) + '\n')
    print(result['result'], str(result['passed']) + '/' + str(result['total']))
    for label, passed in checks.items():
        if not passed:
            print('FAIL', label)
    return 0 if all(checks.values()) else 1


if __name__ == '__main__':
    raise SystemExit(main())
