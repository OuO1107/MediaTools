#!/usr/bin/env python3
"""将逐段人工核准的整理接缝应用到主树；锚点漂移立即停止。"""
import difflib
import hashlib
import json
from pathlib import Path

BASE = Path(__file__).resolve().parent
ROOT = BASE.parents[2]
OLD = BASE.parent / 'tid-xc-winui-reconcile-1129r2'
SOURCE = ROOT.parent / 'wt-sorttl'


def replace(text, old, new):
    assert text.count(old) == 1, old
    return text.replace(old, new)


def method(text, start, end):
    return text[text.index(start):text.index(end)]


def main():
    changes = {}
    rel = 'src/MediaTools.Modules/Sorter/SorterService.cs'
    before = (ROOT / rel).read_text()
    assert before == (OLD / 'backups' / rel).read_text()
    text = replace(before, '        public string LastManifestPath { get; private set; } = string.Empty;',
                   '        public string LastManifestPath { get; private set; } = string.Empty;\n'
                   '        // 仅暴露本批已经返回的报告路径，清单收尾抛错时供跑后留存；不改变整理流程。\n'
                   '        public string LastReportPath { get; private set; } = string.Empty;')
    text = replace(text, '            LastManifestPath = string.Empty;\n',
                   '            LastManifestPath = string.Empty;\n            LastReportPath = string.Empty;\n')
    text = replace(text, '                result.ManifestPath = session.ManifestPath;\n',
                   '                LastReportPath = result.ReportPath;\n                result.ManifestPath = session.ManifestPath;\n')
    text = replace(text, '                                result.ReportPath = summary.report_path ?? string.Empty;\n',
                   '                                result.ReportPath = summary.report_path ?? string.Empty;\n                                LastReportPath = result.ReportPath;\n')
    changes[rel] = (before, text)

    rel = 'winui/src/MediaTools.WinUI/Ingest/IngestTaskCoordinator.cs'
    before = (ROOT / rel).read_text()
    assert before == (BASE / 'backups' / rel).read_text()
    text = replace(before,
        '            CancellationToken cancellation) => MutateAsync(async () =>\n        {\n            var sorter = new SorterService();',
        '            CancellationToken cancellation) => SortAsync(new SorterService(), root, options, onlyFiles, progress, log, cancellation);\n\n'
        '        // 页面仅传入本批预扫描实例；检查点、清单关联及共享写租约仍统一在此收口。\n'
        '        public Task<SortResult> SortAsync(SorterService sorter, string root, SorterOptions options,\n'
        '            IReadOnlyCollection<string>? onlyFiles, Action<SortProgress> progress, Action<string> log,\n'
        '            CancellationToken cancellation) => MutateAsync(async () =>\n        {')
    changes[rel] = (before, text)

    rel = 'winui/src/MediaTools.WinUI/Pages/SorterPage.xaml.cs'
    before = (ROOT / rel).read_text()
    assert before == (OLD / 'backups' / rel).read_text()
    source = (SOURCE / rel).read_text()
    text = replace(before, 'using MediaTools.Core.Platform;', 'using MediaTools.Core;\nusing MediaTools.Core.Platform;')
    text = replace(text, '        private SorterFeedback? _feedback;\n',
        '        private SorterFeedback? _feedback;\n'
        '        private SorterService? _scanService;\n        private string _scanSignature = string.Empty;\n'
        '        private string _fileReportPath = string.Empty;\n        private string _runLogPath = string.Empty;\n'
        '        private bool _openingReport;\n')
    text = replace(text, 'IsBusy || _selecting || _confirming || _tasks.IsMutating;',
                   'IsBusy || _selecting || _confirming || _openingReport || _tasks.IsMutating;')
    text = replace(text, '            _sharedRevision = _tasks.Revision;\n',
                   '            _sharedRevision = _tasks.Revision;\n            InvalidateScan("共用整理记录已变化，需重新扫描；也可直接开始整理。");\n')
    text = replace(text, '            finally { _updatingSettings = false; }\n',
                   '            finally { _updatingSettings = false; }\n            ValidateScan();\n')
    text = replace(text, '                _settings.Save(candidate);\n                SamplesSelector',
                   '                _settings.Save(candidate);\n                ValidateScan();\n                SamplesSelector')
    text = replace(text, '            _viewState = state;\n',
                   '            _viewState = state;\n            // 事前扫描不清空或替换上一批整理结果与日志。\n'
                   '            if (state == SorterViewState.Scanning) { UpdateControls(); return; }\n')
    text = replace(text, '            PickFolderButton.IsEnabled = !IsLocked;\n',
                   '            PickFolderButton.IsEnabled = !IsLocked;\n'
                   '            ScanButton.IsEnabled = !IsLocked && _settings.CanSave && !string.IsNullOrWhiteSpace(_root);\n')
    text = replace(text, 'bool canCancel = IsBusy && _viewState is SorterViewState.Running or SorterViewState.Undoing;',
                   'bool canCancel = IsBusy && _viewState is SorterViewState.Scanning or SorterViewState.Running or SorterViewState.Undoing;')
    text = replace(text, '            OpenOutputCheck.IsEnabled = !IsLocked && _settings.CanSave;\n',
                   '            OpenOutputCheck.IsEnabled = !IsLocked && _settings.CanSave;\n'
                   '            OpenCsvReportButton.IsEnabled = !IsLocked && !string.IsNullOrWhiteSpace(_fileReportPath);\n'
                   '            OpenRunLogButton.IsEnabled = !IsLocked && !string.IsNullOrWhiteSpace(_runLogPath);\n')
    text = replace(text, '            _root = path;\n',
                   '            if (!string.Equals(_root, path, StringComparison.OrdinalIgnoreCase))\n'
                   '                InvalidateScan("目标目录已改变，需重新扫描；也可直接开始整理。");\n            _root = path;\n')
    scan = method(source, '        private string CurrentScanSignature()', '        private async void OnStart(')
    scan = replace(scan, '                EndOperation();\n',
                   '                EndOperation();\n                // 扫描忙时跳过的共享通知在此补同步，不能保留过期扫描。\n                SyncSharedManifest();\n')
    text = replace(text, '        private async void OnStart(', scan + '        private async void OnStart(')
    setup = method(source, '            ValidateScan();\n            // 仅复用', '            try\n            {\n                var cancellation = BeginOperation(feedback, "正在准备工具')
    setup = replace(setup, '            var feedback =', '            int revision = _tasks.Revision;\n            var feedback =')
    text = replace(text, method(text, '            // 每批独立服务', '            try\n            {\n                var cancellation = BeginOperation(feedback, "正在准备工具'), setup)
    text = replace(text,
        '                SortResult result = await _tasks.SortAsync(root, options, null,\n                    feedback.ReportProgress, feedback.Log, cancellation.Token);',
        '                await Task.Run(() =>\n                {\n'
        '                    try { logFolder = AppPaths.LogFolder; runReport.Start(logFolder); }\n'
        '                    catch (Exception error) { runReport.RecordError("应用日志目录不可用：" + error.Message); }\n'
        '                    Log("目标目录：" + root);\n'
        '                    Log(reusedScan ? "将尝试复用事前扫描会话；执行前由服务重新核验文件状态，实际命中见缓存日志。" : "本次直接整理，未复用事前扫描。");\n'
        '                });\n'
        '                SortResult result = await _tasks.SortAsync(sorter, root, options, null,\n'
        '                    feedback.ReportProgress, Log, cancellation.Token);\n                outcome = result.Message;')
    text = replace(text, '            catch (OperationCanceledException error)\n            {\n                ShowState',
                   '            catch (OperationCanceledException error)\n            {\n                outcome = "整理已停止：" + error.Message;\n                ShowState')
    text = replace(text, '            catch (Exception error)\n            {\n                ShowState(SorterViewState.Failed);\n                ResultText.Text = "整理失败："',
                   '            catch (Exception error)\n            {\n                outcome = "整理失败：" + error.Message;\n                ShowState(SorterViewState.Failed);\n                ResultText.Text = "整理失败："')
    original_final = method(text, '                    // 清单只在此处回收一次', '        private async void OnUndo(')
    source_report = method(source, '                    await Task.Run(() =>\n                    {\n                        // 服务报告已写', '                    // 清单只在此处回收一次')
    original_cleanup = original_final[:original_final.index('                }\n                finally\n')]
    final = source_report + '''                }
                catch (Exception error)
                {
                    ShowPageError("CSV 报告收尾失败", error.Message);
                    resultDetails += "\\nCSV 报告收尾失败：" + error.Message;
                    showDetails = true;
                }
                finally
                {
                    try
                    {
''' + ''.join('    ' + line if line.strip() else line for line in original_cleanup.splitlines(True)) + '''                    }
                    finally
                    {
                        EndOperation();
                    }
                }
            }
        }

'''
    text = replace(text, original_final, final)
    text = replace(text, '            var feedback = new SorterFeedback();\n            try',
                   '            InvalidateScan("撤销会改变文件状态，需重新扫描；也可直接开始整理。");\n'
                   '            var feedback = new SorterFeedback();\n            try')
    text = replace(text, 'bool hasProgress)\n', 'bool hasProgress, bool isScan = false)\n')
    text = replace(text,
        '            ShowState(hasProgress ? SorterViewState.Running : SorterViewState.Undoing);\n'
        '            DetailsText.Text = string.Empty;\n            DetailsExpander.IsExpanded = false;',
        '            ShowState(isScan ? SorterViewState.Scanning : hasProgress ? SorterViewState.Running : SorterViewState.Undoing);\n'
        '            if (!isScan)\n            {\n                DetailsText.Text = string.Empty;\n                DetailsExpander.IsExpanded = false;\n            }')
    text = replace(text, '                || _viewState != SorterViewState.Running) return;',
                   '                || _viewState is not (SorterViewState.Running or SorterViewState.Scanning)) return;')
    text = replace(text, '            if (_viewState is not (SorterViewState.Running or SorterViewState.Undoing)) return;',
                   '            if (_viewState is not (SorterViewState.Scanning or SorterViewState.Running or SorterViewState.Undoing)) return;')
    text = replace(text, '            StatusText.Text = "正在请求安全停止，请等待当前文件处理结束；已完成项保留在清单中。";',
                   '            StatusText.Text = _viewState == SorterViewState.Scanning ? "正在取消扫描，未整理文件。"\n'
                   '                : "正在请求安全停止，请等待当前文件处理结束；已完成项保留在清单中。";')
    text = replace(text, '        private async Task OpenDirectoryAsync(',
                   method(source, '        private async void OnOpenCsvReport(', '        private async Task OpenDirectoryAsync(')
                   + '        private async Task OpenDirectoryAsync(')
    changes[rel] = (before, text)

    results = []
    for rel, (before, after) in changes.items():
        (ROOT / rel).write_text(after)
        patch = BASE / 'manual-diffs' / (Path(rel).name + '.diff')
        patch.parent.mkdir(exist_ok=True)
        patch.write_text(''.join(difflib.unified_diff(before.splitlines(True), after.splitlines(True), fromfile='main-before/' + rel, tofile='reconciled/' + rel)))
        results.append({'file': rel, 'sha256': hashlib.sha256((ROOT / rel).read_bytes()).hexdigest(), 'patch': str(patch.relative_to(BASE))})
    (BASE / 'merge-results.json').write_text(json.dumps(results, ensure_ascii=False, indent=2) + '\n')
    print('PASS_MERGE_SEAMS files=' + str(len(results)))


if __name__ == '__main__':
    main()
