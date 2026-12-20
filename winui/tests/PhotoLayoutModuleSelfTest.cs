#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.PhotoLayout;

internal static class PhotoLayoutModuleSelfTest
{
    private static int _checks;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS {++_checks} {name}");
    }

    private static async Task Main(string[] args)
    {
        string fixtureRoot = args.Length > 0
            ? Path.GetFullPath(args[0])
            : Path.Combine(AppContext.BaseDirectory, "PhotoLayoutModuleFixtures");

        string testRoot = Path.Combine(fixtureRoot, "PhotoLayoutModuleSelfTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);
        try
        {
            CheckWorkspaceLayoutAndState(testRoot);
            await CheckFaultBoundaryAsync();
            await CheckExportWorkflowAsync(testRoot);
            await CheckExportRollbackAsync(testRoot);
        }
        finally
        {
            if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true);
        }

        Console.WriteLine($"PASS_PHOTO_LAYOUT_MODULE checks={_checks}");
    }

    private static void CheckWorkspaceLayoutAndState(string testRoot)
    {
        string input = Path.Combine(testRoot, "input");
        string state = Path.Combine(testRoot, "state");
        Directory.CreateDirectory(input);
        foreach (string name in new[] { "tile1.jpg", "tile2.jpg", "tile3.jpg", "portrait.jpg" })
            File.WriteAllBytes(Path.Combine(input, name), []);

        var dimensions = new Dictionary<string, (int Width, int Height)>(StringComparer.OrdinalIgnoreCase)
        {
            ["tile1.jpg"] = (720, 360),
            ["tile2.jpg"] = (450, 300),
            ["tile3.jpg"] = (460, 460),
            ["portrait.jpg"] = (300, 600)
        };
        var workspace = CreateWorkspace(state, dimensions);
        PhotoLayoutImportResult imported = workspace.ImportAsync([input], (_, _) =>
            Task.FromResult(PhotoLayoutImportChoice.Both)).GetAwaiter().GetResult();
        Check(imported.Applied && workspace.Landscape.Count == 3 && workspace.Portrait.Count == 1,
            "导入保留横图、方图及竖图，并按方向分组");
        Check(workspace.Photos.Select(photo => photo.Id).SequenceEqual(workspace.Landscape.Select(photo => photo.Id)),
            "导入后活动组为横图");
        Check(workspace.SwitchGroup(true) && workspace.Photos.Single().SourcePath.EndsWith("portrait.jpg", StringComparison.Ordinal),
            "活动组可切换为竖图");
        Check(workspace.SwitchGroup(false), "活动组可切回横图");

        IPhotoLayoutTile firstTile = workspace.Photos[0];
        var otherWorkspace = CreateWorkspace(Path.Combine(state, "other"), dimensions);
        PhotoLayoutImportResult otherImport = otherWorkspace.ImportAsync([input], (_, _) =>
            Task.FromResult(PhotoLayoutImportChoice.Both)).GetAwaiter().GetResult();
        Check(otherImport.Applied
            && !workspace.SetPhotoOffset(otherWorkspace.Photos[0], 0.5, 0.5)
            && !workspace.SetPhotoCrop(otherWorkspace.Photos[0], 2, 0.25, 0.25)
            && !workspace.Relink(otherWorkspace.Photos[0], firstTile.SourcePath, firstTile.PixelWidth, firstTile.PixelHeight)
            && workspace.ProbeImageAsync(firstTile.SourcePath).GetAwaiter().GetResult() == (720, 360),
            "模块拒绝另一工作区的照片引用且不暴露内部类型");

        workspace.SetExportSettings(new PhotoLayoutExportSettings { OutputWidth = 1380 });
        foreach ((PhotoLayoutOrientation mode, double expectedHeight, double firstTileWidth) in new[]
        {
            (PhotoLayoutOrientation.Horizontal, 300d, 600d),
            (PhotoLayoutOrientation.Vertical, 3020d, 1380d),
            (PhotoLayoutOrientation.Grid, 1380d, 682.5d),
            (PhotoLayoutOrientation.Justified, 1251d, 1380d)
        })
        {
            var layout = new PhotoLayoutModeState(mode, false, 15, 0, 0);
            workspace.ChangeLayout(layout);
            PhotoLayoutBounds bounds = workspace.CalculateLayout();
            Check(Math.Abs(bounds.Width - 1380) < 0.001 && Math.Abs(bounds.Height - expectedHeight) < 0.001
                && Math.Abs(workspace.Photos[0].Width - firstTileWidth) < 0.001,
                $"{mode} 布局边界及首张照片尺寸保持现有计算");
        }

        IPhotoLayoutTile first = workspace.Photos[0];
        Guid[] originalOrder = workspace.Photos.Select(photo => photo.Id).ToArray();
        string beforeMove = workspace.CaptureUndo();
        workspace.RecordUndo(beforeMove);
        Check(workspace.MovePhoto(first, workspace.Photos.Count), "可按目标槽位移动照片");
        Check(workspace.Photos[^1].Id == first.Id && workspace.CanUndo, "换序提交后照片位于末尾并记录历史");
        Check(workspace.ApplyHistory(true) && workspace.Photos.Select(photo => photo.Id).SequenceEqual(originalOrder)
            && workspace.CanRedo, "撤销恢复原顺序并可重做");
        Check(workspace.ApplyHistory(false) && workspace.Photos[^1].Id == first.Id, "重做恢复换序结果");

        workspace.SetExportSettings(new PhotoLayoutExportSettings
        {
            OutputWidth = 1380,
            OutputDirectory = Path.Combine(testRoot, "exports"),
            MaximumFileSizeMegabytes = 7,
            Ppi = 0
        });
        workspace.SetWatermark(new PhotoLayoutWatermark
        {
            SourcePath = "  " + Path.Combine(testRoot, "mark.png") + "  ",
            TopEnabled = true,
            WidthPercent = 500,
            Opacity = -1,
            SplitRatio = double.NaN,
            TopXPercent = -10
        });
        workspace.EditWatermark(watermark =>
        {
            watermark.WidthPercent = 250;
            watermark.Opacity = 2;
        });
        PhotoLayoutWatermark normalizedPreview = workspace.GetWatermark();
        PhotoLayoutWatermark? normalizedBatch = workspace.PrepareExport().Watermark;
        workspace.SaveCanvas();
        workspace.SaveExportSettings();
        workspace.SaveWatermark();

        var restored = CreateWorkspace(state, dimensions);
        restored.RestorePreferences();
        restored.RestoreCanvas();
        Check(restored.Layout == workspace.Layout && restored.ReadSavedLayout() == workspace.Layout,
            "保存并恢复布局模式及活动组");
        Check(restored.ReadSavedPhotoIds().SequenceEqual(workspace.AllPhotos.Select(photo => photo.Id)),
            "保存并恢复两组照片及换序结果");
        Check(restored.GetExportSettings().OutputWidth == 1380
            && restored.GetExportSettings().OutputDirectory == Path.Combine(testRoot, "exports")
            && restored.GetExportSettings().MaximumFileSizeMegabytes == 7
            && restored.GetExportSettings().Ppi == 1,
            "导出设置在隔离目录中保存并恢复");
        Check(restored.GetWatermark() is { TopEnabled: true, SourcePath: var mark }
            && mark == Path.Combine(testRoot, "mark.png")
            && restored.GetWatermark() is { WidthPercent: 100, Opacity: 1, SplitRatio: 0.5, TopXPercent: 0 }
            && normalizedPreview is { WidthPercent: 100, Opacity: 1, SplitRatio: 0.5, TopXPercent: 0 }
            && normalizedPreview.SourcePath == Path.Combine(testRoot, "mark.png"),
            "水印预览设置在隔离目录中保存并恢复");
        Check(normalizedBatch is { WidthPercent: 100, Opacity: 1, SplitRatio: 0.5, TopXPercent: 0 }
            && normalizedBatch.SourcePath == Path.Combine(testRoot, "mark.png"),
            "实际导出批次携带规范化后的水印副本");
    }

    private static async Task CheckFaultBoundaryAsync()
    {
        var log = new List<(string Operation, Exception Error)>();
        var notices = new List<(string Operation, Exception Error)>();
        var signalOrder = new List<string>();
        var boundary = new FaultBoundary(
            (operation, error) => { signalOrder.Add("log"); log.Add((operation, error)); },
            (operation, error) => { signalOrder.Add("notify"); notices.Add((operation, error)); });
        int nextActions = 0;

        var synchronousError = new IOException("同步注入错误");
        boundary.Run("读取拼版设置", () => throw synchronousError);
        boundary.Run("切换拼版模式", () => nextActions++);
        Check(log.Count == 1 && notices.Count == 1
            && ReferenceEquals(log[0].Error, synchronousError)
            && ReferenceEquals(notices[0].Error, synchronousError)
            && signalOrder.SequenceEqual(["log", "notify"])
            && log[0].Operation == "读取拼版设置",
            "同步异常按先记日志再提示的顺序保留同一异常");
        Check(nextActions == 1, "同步异常后其他页面操作仍可继续");

        var notifyFailure = new IOException("提示 UI 注入错误");
        var notifyFailureBoundary = new FaultBoundary(
            (operation, error) => log.Add((operation, error)),
            (_, _) => throw notifyFailure);
        int followupAction = 0;
        notifyFailureBoundary.Run("同步页面操作", () => throw synchronousError);
        boundary.Run("导出后操作", () => followupAction++);
        Check(log.Any(entry => entry.Operation == "同步页面操作" && ReferenceEquals(entry.Error, synchronousError))
            && log.Any(entry => entry.Operation == "同步页面操作（提示失败）" && ReferenceEquals(entry.Error, notifyFailure)),
            "用户提示自身失败时记录提示异常，且原异常先行记日志");
        Check(followupAction == 1, "提示失败后后续操作仍可继续");

        var asyncStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asynchronousError = new InvalidDataException("await 后注入错误");
        Task action = boundary.RunAsync("异步读取原图", async () =>
        {
            asyncStarted.SetResult();
            await release.Task;
            throw asynchronousError;
        });
        await asyncStarted.Task;
        Check(!action.IsCompleted, "故障边界等待实际异步工作完成");
        release.SetResult();
        await action;
        await boundary.RunAsync("继续操作", () =>
        {
            followupAction++;
            return Task.CompletedTask;
        });
        Check(ReferenceEquals(log[^1].Error, asynchronousError)
            && ReferenceEquals(notices[^1].Error, asynchronousError)
            && log[^1].Operation == "异步读取原图",
            "真正 await 后的异常被日志和提示捕获为同一异常");
        Check(followupAction == 2, "异步异常后后续操作仍可继续");

        int dispatches = 0;
        var dispatchedLog = new List<string>();
        var dispatchedNotices = new List<(string Operation, Exception Error)>();
        var dispatchBoundary = new FaultBoundary(
            (operation, _) => dispatchedLog.Add(operation),
            (operation, error) => dispatchedNotices.Add((operation, error)),
            action => { dispatches++; action(); return true; });
        var dispatchedError = new InvalidOperationException("派发注入错误");
        dispatchBoundary.Run("界面线程派发", () => throw dispatchedError);
        Check(dispatches == 1 && dispatchedNotices.Count == 1
            && ReferenceEquals(dispatchedNotices[0].Error, dispatchedError)
            && dispatchedLog.SequenceEqual(["界面线程派发"]),
            "提示经调度器派发后保留原异常");

        var rejectedNotices = 0;
        var rejectedBoundary = new FaultBoundary(
            (operation, _) => dispatchedLog.Add(operation),
            (_, _) => rejectedNotices++,
            _ => false);
        rejectedBoundary.Run("队列关闭", () => throw dispatchedError);
        Check(rejectedNotices == 0
            && dispatchedLog.Any(operation => operation == "队列关闭（提示派发失败）"),
            "TryEnqueue 返回 false 时记录派发失败，不静默吞掉");

        var throwingNotices = 0;
        var dispatchFailure = new InvalidOperationException("调度器抛出异常");
        var throwingDispatch = new FaultBoundary(
            (operation, _) => dispatchedLog.Add(operation),
            (_, _) => throwingNotices++,
            _ => throw dispatchFailure);
        throwingDispatch.Run("调度器异常", () => throw dispatchedError);
        Check(throwingNotices == 0
            && dispatchedLog.Contains("调度器异常"),
            "提示调度器自身抛错时被边界捕获并记录");

        var queuedNotifyFailure = new IOException("派发后界面提示抛错");
        var queuedNotifyLog = new List<string>();
        var queuedNotify = new FaultBoundary(
            (operation, _) => queuedNotifyLog.Add(operation),
            (_, _) => throw queuedNotifyFailure,
            action => { action(); return true; });
        queuedNotify.Run("派发后提示", () => throw dispatchedError);
        Check(queuedNotifyLog.SequenceEqual(["派发后提示", "派发后提示（提示失败）"]),
            "派发执行后的提示异常仍被兜底记录，不逃出 FaultBoundary");
    }

    private static async Task CheckExportWorkflowAsync(string testRoot)
    {
        string output = Path.Combine(testRoot, "workflow-output");
        var settings = new PhotoLayoutExportSettings { Format = PhotoLayoutExportFormat.Png };
        var raster = new ProbeRasterExporter
        {
            FailFirstPng = true
        };
        var workspace = new PhotoLayoutWorkspace(raster, (_, _) => Task.FromResult((320, 240)),
            Path.Combine(testRoot, "workflow-state"));
        PhotoLayoutPhoto photo = new() { SourcePath = Path.Combine(testRoot, "workflow-photo.jpg"), PixelWidth = 320, PixelHeight = 240 };
        workspace.ImportAsync([CreateInput(testRoot, photo.SourcePath)], (_, _) =>
            Task.FromResult(PhotoLayoutImportChoice.Both)).GetAwaiter().GetResult();
        workspace.SetExportSettings(settings);
        PhotoLayoutExportBatch batch = workspace.PrepareExport();
        var messages = new List<string>();
        var choices = new Queue<PhotoLayoutPngChoice>([PhotoLayoutPngChoice.UseJpeg]);
        IReadOnlyList<string>? committed = null;
        await workspace.ExportAsync(output, batch, new PhotoLayoutExportCallbacks(messages.Add,
                (_, _) => { }, _ => Task.FromResult(choices.Dequeue()), () =>
                {
                    settings.Format = PhotoLayoutExportFormat.Jpeg;
                    workspace.SetExportSettings(settings);
                })
            { Committed = paths => committed = paths }, default);

        Check(raster.Calls == 2 && raster.Formats.SequenceEqual([PhotoLayoutExportFormat.Png, PhotoLayoutExportFormat.Jpeg]),
            "PNG 超限后按选择切换 JPG 并从新设置重试");
        Check(committed is { Count: 1 } && File.Exists(committed[0])
            && Path.GetFileName(committed[0]) == "拼版01.jpg",
            "工作流提交输出并通过提交回调交还结果");
        Check(messages.Last().StartsWith("已导出", StringComparison.Ordinal), "成功时保留原导出提示");
        Check(Directory.GetFiles(output, "*.stage").Length == 0, "导出结束清除临时文件");
    }

    private static async Task CheckExportRollbackAsync(string testRoot)
    {
        string input = Path.Combine(testRoot, "rollback-input");
        string output = Path.Combine(testRoot, "rollback-output");
        Directory.CreateDirectory(input);
        string landscapePath = Path.Combine(input, "landscape.jpg");
        string portraitPath = Path.Combine(input, "portrait.jpg");
        File.WriteAllBytes(landscapePath, []);
        File.WriteAllBytes(portraitPath, []);

        var raster = new ProbeRasterExporter { FailPortrait = true };
        var workspace = new PhotoLayoutWorkspace(raster, (path, _) => Task.FromResult(
            Path.GetFileName(path) == "portrait.jpg" ? (300, 600) : (600, 300)),
            Path.Combine(testRoot, "rollback-state"));
        await workspace.ImportAsync([input], (_, _) => Task.FromResult(PhotoLayoutImportChoice.Both));
        workspace.SetExportSettings(new PhotoLayoutExportSettings { Format = PhotoLayoutExportFormat.Jpeg });
        var feedback = new List<string>();
        await workspace.ExportAsync(output, workspace.PrepareExport(), new PhotoLayoutExportCallbacks(feedback.Add,
            (_, _) => { }, _ => Task.FromResult(PhotoLayoutPngChoice.Cancel), () => { }), default);

        Check(raster.Calls == 2 && feedback.Last().StartsWith("导出失败：", StringComparison.Ordinal),
            "第二组导出异常按失败提示终止整批");
        Check(Directory.Exists(output) && Directory.GetFiles(output).Length == 0,
            "第二组导出失败时首组暂存文件回滚且没有半成品");
    }

    private static string CreateInput(string root, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return path;
    }

    private static PhotoLayoutWorkspace CreateWorkspace(string stateDirectory,
        IReadOnlyDictionary<string, (int Width, int Height)> dimensions)
        => new(new ProbeRasterExporter(), (path, _) =>
        {
            if (!dimensions.TryGetValue(Path.GetFileName(path), out var size))
                throw new InvalidDataException("测试夹具未登记照片尺寸：" + Path.GetFileName(path));
            return Task.FromResult(size);
        }, stateDirectory);

    private sealed class ProbeRasterExporter : IPhotoLayoutRasterExporter
    {
        internal bool FailFirstPng { get; init; }
        internal bool FailPortrait { get; init; }
        internal int Calls { get; private set; }
        internal List<PhotoLayoutExportFormat> Formats { get; } = [];

        public Task<PhotoLayoutExportResult> ExportAsync(PhotoLayoutGroup group, string destination,
            PhotoLayoutExportSettings settings, PhotoLayoutWatermark? watermark = null,
            System.Threading.CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Formats.Add(settings.Format);
            if (FailPortrait && group.Photos[0].PixelHeight > group.Photos[0].PixelWidth)
                throw new IOException("竖图组注入失败");
            if (FailFirstPng && Calls == 1)
                throw new PhotoLayoutExportLimitException(PhotoLayoutExportFormat.Png, 8, 7);
            File.WriteAllBytes(destination, [1, 2, 3]);
            return Task.FromResult(new PhotoLayoutExportResult(320, 240, 3, 92));
        }
    }
}
