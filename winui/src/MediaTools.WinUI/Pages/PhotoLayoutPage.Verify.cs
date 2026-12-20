#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.PhotoLayout;
using MediaTools.Windows.Watermark;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace MediaTools.WinUI.Pages;

// 仅 tools/verify_photolayout_desktop.py 在独立桌面和专用数据目录中启用。
public sealed partial class PhotoLayoutPage
{
    private sealed class FaultInjectingWorkspace(IPhotoLayoutWorkspace inner) : IPhotoLayoutWorkspace
    {
        public IReadOnlyList<string> ImageExtensions => inner.ImageExtensions;
        public PhotoLayoutModeState Layout => inner.Layout;
        public PhotoLayoutOptions Options => inner.Options;
        public IReadOnlyList<IPhotoLayoutTile> Photos => inner.Photos;
        public IReadOnlyList<IPhotoLayoutTile> Landscape => inner.Landscape;
        public IReadOnlyList<IPhotoLayoutTile> Portrait => inner.Portrait;
        public IEnumerable<IPhotoLayoutTile> AllPhotos => inner.AllPhotos;
        public bool HasBoth => inner.HasBoth;
        public bool CanUndo => inner.CanUndo;
        public bool CanRedo => inner.CanRedo;
        public int UndoCount => inner.UndoCount;
        public PhotoLayoutExportSettings GetExportSettings() => inner.GetExportSettings();
        public PhotoLayoutWatermark GetWatermark() => inner.GetWatermark();
        public void SetExportSettings(PhotoLayoutExportSettings settings) => inner.SetExportSettings(settings);
        public void EditExportSettings(Action<PhotoLayoutExportSettings> update) => inner.EditExportSettings(update);
        public void SetWatermark(PhotoLayoutWatermark watermark) => inner.SetWatermark(watermark);
        public void EditWatermark(Action<PhotoLayoutWatermark> update) => inner.EditWatermark(update);
        public void RestorePreferences() => inner.RestorePreferences();
        public void RestoreCanvas() => inner.RestoreCanvas();
        public void SaveExportSettings() => inner.SaveExportSettings();
        public void SaveWatermark() => inner.SaveWatermark();
        public void SaveCanvas() => inner.SaveCanvas();
        public PhotoLayoutModeState ReadSavedLayout() => inner.ReadSavedLayout();
        public IReadOnlyList<Guid> ReadSavedPhotoIds() => inner.ReadSavedPhotoIds();
        public bool ChangeLayout(PhotoLayoutModeState next)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_PHOTO_LAYOUT_FAULT_INJECT"), "1", StringComparison.Ordinal))
                throw new IOException("PHOTO_LAYOUT_FAULT_PROBE");
            return inner.ChangeLayout(next);
        }
        public string? GetImportDirectorySummary(out string fullTooltip) => inner.GetImportDirectorySummary(out fullTooltip);
        public string? GetOutputDirectory() => inner.GetOutputDirectory();
        public string GetPrintSizeHint(PhotoLayoutBounds bounds) => inner.GetPrintSizeHint(bounds);
        public PhotoLayoutBounds CalculateLayout() => inner.CalculateLayout();
        public (int Rows, int Columns) ResolveGrid() => inner.ResolveGrid();
        public PhotoLayoutModeState WithGridDimension(bool changeRows, int value) => inner.WithGridDimension(changeRows, value);
        public bool SwitchGroup(bool portrait) => inner.SwitchGroup(portrait);
        public void Clear() => inner.Clear();
        public string CaptureUndo() => inner.CaptureUndo();
        public void RecordUndo(string snapshot) => inner.RecordUndo(snapshot);
        public bool ApplyHistory(bool undo) => inner.ApplyHistory(undo);
        public bool MovePhoto(IPhotoLayoutTile photo, int slot) => inner.MovePhoto(photo, slot);
        public bool SetPhotoOffset(IPhotoLayoutTile photo, double x, double y) => inner.SetPhotoOffset(photo, x, y);
        public bool SetPhotoCrop(IPhotoLayoutTile photo, double scale, double x, double y) => inner.SetPhotoCrop(photo, scale, x, y);
        public bool Relink(IPhotoLayoutTile photo, string path, int width, int height) => inner.Relink(photo, path, width, height);
        public Task<(int Width, int Height)> ProbeImageAsync(string path, System.Threading.CancellationToken cancellationToken = default)
            => inner.ProbeImageAsync(path, cancellationToken);
        public Task<PhotoLayoutImportResult> ImportAsync(IEnumerable<string> paths, Func<int, int, Task<PhotoLayoutImportChoice>> choose)
            => inner.ImportAsync(paths, choose);
        public PhotoLayoutExportBatch PrepareExport() => inner.PrepareExport();
        public Task ExportAsync(string directory, PhotoLayoutExportBatch batch, PhotoLayoutExportCallbacks callbacks, System.Threading.CancellationToken shutdown)
            => inner.ExportAsync(directory, batch, callbacks, shutdown);
    }

    private sealed class NoOpExplorerLauncher : IFileExplorerLauncher
    {
        public int? Reveal(string targetFile)
        {
            MediaTools.Core.Logging.AppLog.Info("照片拼版", "SUPPRESSED Explorer external desktop side effect");
            return null;
        }
    }

    private static bool IsVerificationRun => AppPaths.IsTestIsolationEnabled
        && Environment.GetEnvironmentVariable("MEDIATOOLS_PHOTO_LAYOUT_VERIFY") == "1";
    private PhotoLayoutImportChoice _testChoice;

    private static IPhotoLayoutWorkspace WrapWorkspaceForVerification(IPhotoLayoutWorkspace workspace)
    {
        if (!IsVerificationRun) return workspace;
        string? fault = Environment.GetEnvironmentVariable("MEDIATOOLS_PHOTO_LAYOUT_FAULT_INJECT");
        if (string.Equals(fault, "constructor", StringComparison.Ordinal))
            throw new IOException("PHOTO_LAYOUT_CONSTRUCTOR_FAULT_PROBE");
        return string.Equals(fault, "1", StringComparison.Ordinal)
            ? new FaultInjectingWorkspace(workspace) : workspace;
    }

    private static IPhotoLayoutOutputFolderOpener CreateOutputFolderOpener()
        => IsVerificationRun
            && string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_VERIFY_SUPPRESS_EXPLORER"), "1", StringComparison.Ordinal)
            ? new PhotoLayoutOutputFolderOpener(new NoOpExplorerLauncher())
            : new PhotoLayoutOutputFolderOpener(new MediaTools.Windows.PhotoLayout.ExplorerFileLauncher());

    private static bool IsFaultReplayRun => IsVerificationRun
        && string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_PHOTO_LAYOUT_FAULT_INJECT"), "1", StringComparison.Ordinal);

    private Task RunVerificationAsync()
        => IsFaultReplayRun ? VerifyFaultIsolationAsync() : VerifyPhotoLayoutAsync();

    private static string? TestPhotoFixture()
    {
        string? fixture = Environment.GetEnvironmentVariable("MEDIATOOLS_PHOTO_LAYOUT_FIXTURE");
        if (!string.IsNullOrWhiteSpace(fixture)) return fixture;
        foreach (string argument in Environment.GetCommandLineArgs())
        {
            const string prefix = "--studio-photo-layout-fixture=";
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return argument[prefix.Length..];
        }
        return null;
    }

    private static string Evidence(string name) => Path.Combine(AppPaths.TestRoot, name);

    private static void LogCheck(string message) => File.AppendAllText(Evidence("verify.log"),
        $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidDataException(message);
        LogCheck("PASS " + message);
    }

    private async Task ScreenshotAsync(string name, UIElement? element = null)
    {
        string path = Evidence(name + ".png");
        Environment.SetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PATH", path);
        await TestScreenshotCapture.CaptureElementAsync("photolayout", element ?? XamlRoot.Content);
        var (width, height) = await _workspace.ProbeImageAsync(path);
        Check(width > 100 && height > 100, $"{name}.png {width}x{height}");
    }

    private async Task VerifyChoiceAsync(ContentDialog dialog, StackPanel choices)
    {
        try
        {
            await Task.Delay(350);
            if (_testChoice == PhotoLayoutImportChoice.Landscape) await ScreenshotAsync("mixed", dialog);
            Button selected = choices.Children.OfType<Button>().Single(button => Equals(button.Tag, _testChoice));
            LogCheck("点击 " + selected.Content);
            ((IInvokeProvider)new ButtonAutomationPeer(selected)).Invoke();
        }
        catch { dialog.Hide(); throw; }
    }

    private async Task VerifyFaultIsolationAsync()
    {
        string directory = AppPaths.TestRoot;
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE", "photolayout");
        Environment.SetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PATH", Path.Combine(directory, "fault-prompt.png"));
        try
        {
            LogFaultProbe(directory, "START");
            await Task.Delay(300);
            OnLayoutModeClick(GridButton, new RoutedEventArgs());
            await Task.Delay(450);
            await TestScreenshotCapture.CaptureElementAsync("photolayout", XamlRoot.Content);
            bool prompt = !string.IsNullOrWhiteSpace(Feedback.Text)
                && Feedback.Text.Contains("PHOTO_LAYOUT_FAULT_PROBE", StringComparison.Ordinal);
            LogFaultProbe(directory, prompt ? "PROMPT_PRESENT" : "PROMPT_MISSING");
            if (!prompt) throw new InvalidDataException("故障隔离提示未出现");
            if (!File.Exists(Path.Combine(directory, "fault-prompt.png")))
                throw new InvalidDataException("故障提示截图未生成");
            if (Shell?.NavigateTo("home") != true) throw new InvalidOperationException("返回首页失败");
            await Task.Delay(750);
            Environment.SetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE", "home");
            Environment.SetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PATH", Path.Combine(directory, "after-navigation.png"));
            await TestScreenshotCapture.CaptureAsync("home");
            if (!File.Exists(Path.Combine(directory, "after-navigation.png")))
                throw new InvalidDataException("导航后页面截图未生成");
            MediaTools.Core.Logging.AppLog.Flush();
            LogFaultProbe(directory, "LOG_FLUSH_REQUESTED");
            File.WriteAllText(Path.Combine(directory, "fault-result.txt"), "PASS_PHOTO_LAYOUT_FAULT" + Environment.NewLine);
        }
        catch (Exception error)
        {
            LogFaultProbe(directory, "FAIL " + error);
            File.WriteAllText(Path.Combine(directory, "fault-result.txt"), "FAIL_PHOTO_LAYOUT_FAULT" + Environment.NewLine + error);
            Environment.ExitCode = 1;
        }
        finally { Application.Current.Exit(); }
    }

    private static void LogFaultProbe(string directory, string message)
        => File.AppendAllText(Path.Combine(directory, "fault-probe.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");

    private async Task VerifyPhotoLayoutAsync()
    {
        try
        {
            await Task.Delay(650);
            LogCheck($"WinUI {typeof(PhotoLayoutPage).Assembly.GetName().Version} {ActualTheme} PID={Environment.ProcessId}");
            string fixture = TestPhotoFixture() ?? throw new InvalidDataException("缺少照片夹具");
            foreach (PhotoLayoutImportChoice choice in new[] { PhotoLayoutImportChoice.Landscape, PhotoLayoutImportChoice.Portrait, PhotoLayoutImportChoice.Both })
            {
                _testChoice = choice;
                await ImportPathsAsync([fixture]);
                Check(_landscape.Count == (choice == PhotoLayoutImportChoice.Portrait ? 0 : 9)
                    && _portrait.Count == (choice == PhotoLayoutImportChoice.Landscape ? 0 : 3)
                    && _landscape.All(p => p.PixelHeight <= p.PixelWidth) && _portrait.All(p => p.PixelHeight > p.PixelWidth)
                    && _visuals.Count == Photos.Count && _visuals.Values.All(v => v.Image.Source is not null),
                    $"{choice}: 横={_landscape.Count} 竖={_portrait.Count} 预览={_visuals.Count} {Feedback.Text}");
            }
            Check(_landscape.Count(p => p.PixelHeight == p.PixelWidth) == 1 && DirectionPicker.Visibility == Visibility.Visible,
                "方图归横组，混合导入显示方向切换");
            await SwitchGroupAsync(false);
            await Task.Delay(200);
            double right = LandscapeGroup.TransformToVisual(DirectionPicker).TransformPoint(new Point(LandscapeGroup.ActualWidth, 0)).X;
            double left = PortraitGroup.TransformToVisual(DirectionPicker).TransformPoint(new Point(0, 0)).X;
            Check(LandscapeGroup.ActualWidth > 0 && PortraitGroup.ActualWidth > 0 && left > right
                && PortraitGroup.Opacity < LandscapeGroup.Opacity && Photos.Count == 9,
                $"横组活动，竖组灰显，两个按钮间距 {left - right:0.#} DIP");
            GapBox.Value = 8;
            ExportWidth.Value = 1200;
            Check(Options.OutputWidth == 1200 && Options.Gap == 8 && _bounds.Width == 1200, "间距 8，宽度 1200");
            Check(OpenOutputFolderCheck.IsChecked == true, "首次使用默认打开导出目录");
            foreach (var button in new[] { HorizontalButton, VerticalButton, GridButton, JustifiedButton })
            {
                OnLayoutModeClick(button, new RoutedEventArgs());
                Check(button.IsChecked == true && _layout.Mode.ToString() == (string)button.Tag, $"切换 {_layout.Mode}");
                if (button == GridButton)
                {
                    Check(GridRows.Value == 3 && GridColumns.Value == 3, "9 张自动 3×3");
                    GridRows.Value = 2;
                    Check(GridColumns.Value == 5 && Photos[5].Y > 0, "手动 2 行 → 5 列");
                    GridColumns.Value = 6;
                    Check(GridRows.Value == 2 && Photos[5].Y == 0 && Photos[6].Y > 0, "手动 6 列 → 保留 2 行");
                    OnAutoGrid(AutoGrid, new RoutedEventArgs());
                }
                if (button != HorizontalButton) await Task.Delay(2300);
                await ScreenshotAsync(_layout.Mode.ToString());
                await VerifyDragAsync((int)_layout.Mode + 1);
                if (button == GridButton) await VerifyCropAndCancelAsync();
                OpenOutputFolderCheck.IsChecked = button == JustifiedButton;
                await VerifyExportAsync();
                OpenOutputFolderCheck.IsChecked = true;
            }
            await VerifyGroupSwitchAsync();
            LogCheck("PASS_PHOTOLAYOUT_UI");
        }
        catch (Exception error)
        {
            LogCheck($"FAIL {error} 反馈={Feedback.Text}");
            Environment.ExitCode = 1;
        }
        finally { Application.Current.Exit(); }
    }

    private async Task VerifyGroupSwitchAsync()
    {
        Guid[] other = _landscape.Select(photo => photo.Id).ToArray();
        ((IInvokeProvider)new ButtonAutomationPeer(PortraitGroup)).Invoke();
        await Task.Delay(450);
        Check(Photos == _portrait && _visuals.Count == 3 && _visuals.Values.All(v => v.Image.Source is not null)
            && LandscapeGroup.Opacity < PortraitGroup.Opacity, "点击切至竖组，显示三张预览，横组灰显");
        await Task.Delay(2000);
        await ScreenshotAsync("portrait");
        await VerifyDragAsync(5);
        Check(_landscape.Select(photo => photo.Id).SequenceEqual(other), "竖图换位后横组 ID 和顺序完全一致");
        var saved = _workspace.ReadSavedPhotoIds();
        Check(_workspace.ReadSavedLayout() == _layout && saved.SequenceEqual(AllPhotos.Select(p => p.Id)),
            "再读存档，方向、模式、设置及两组顺序一致");
    }

    private Point At(IPhotoLayoutTile photo, double fraction = 0.5) =>
        new((photo.X + photo.Width * fraction - _originX) * _zoom, (photo.Y + photo.Height * fraction - _originY) * _zoom);

    private async Task VerifyDragAsync(int number)
    {
        await Task.Delay(150);
        IPhotoLayoutTile[] before = Photos.ToArray();
        var first = before[0];
        var start = At(first);
        var end = At(before[^1], 0.8);
        Grid source = _visuals[first.Id].Root;
        var hostPoint = LayoutCanvas.TransformToVisual(XamlRoot.Content).TransformPoint(start);
        Check(VisualTreeHelper.FindElementsInHostCoordinates(hostPoint, LayoutCanvas).Contains(source),
            $"按下点命中 {Path.GetFileName(first.SourcePath)}");
        int releaseCount = 0;
        bool clearBeforeCaptureLost = false;
        int historyCount = _workspace.UndoCount;
        // 独立桌面没有系统输入光标，用实际控件的坐标回放，并在释放时同步重入捕获丢失。
        uint id = (uint)number;
        void Release()
        {
            releaseCount++;
            clearBeforeCaptureLost = _drag is null;
            if (releaseCount == 1) CaptureLost(id);
        }
        Check(BeginPhotoDrag(source, id, start, () => true, Release), $"页面坐标回放 {number}：{start} → {end}");
        for (int step = 1; step <= 6; step++)
            UpdateDrag(_drag!, new Point(start.X + (end.X - start.X) * step / 6, start.Y + (end.Y - start.Y) * step / 6));
        Check(_insertionMarker.Visibility == Visibility.Visible && Photos.SequenceEqual(before), "预览期间数组顺序未变");
        FinishDrag(end);
        Check(clearBeforeCaptureLost && releaseCount == 1 && _workspace.UndoCount == historyCount + 1,
            $"松手同步重入 CaptureLost，释放 {releaseCount} 次，提交 {_workspace.UndoCount - historyCount} 次");
        Check(_drag is null && Photos.SequenceEqual(before.Skip(1).Append(first)),
            $"{_layout.Mode} 换位 {number}：{string.Join(",", Photos.Select(p => Path.GetFileNameWithoutExtension(p.SourcePath)))}");
    }

    private async Task VerifyCropAndCancelAsync()
    {
        var photo = Photos[0];
        var source = _visuals[photo.Id].Root;
        var end = At(Photos[^1], 0.8);
        var order = Photos.ToArray();
        BeginPhotoDrag(source, 10, At(photo), () => true, source.ReleasePointerCaptures);
        UpdateDrag(_drag!, end);
        Check(source.Opacity < 1 && _insertionMarker.Visibility == Visibility.Visible, "拖动跟随和插入线");
        await ScreenshotAsync("drag");
        ChangeLayout(_layout with { Mode = PhotoLayoutOrientation.Vertical });
        Check(_layout.Mode == PhotoLayoutOrientation.Grid && _drag is not null, "拖动期间阻止跨模式提交");
        EscapeDrag();
        Check(Photos.SequenceEqual(order) && _drag is null && source.Opacity == 1, "Esc 取消恢复原位");
        BeginPhotoDrag(source, 10, At(photo), () => true, source.ReleasePointerCaptures);
        UpdateDrag(_drag!, end);
        CaptureLost(10);
        Check(_drag is null && Photos.SequenceEqual(order), "独立触发 CaptureLost 不提交");
        BeginPhotoDrag(source, 10, At(photo), () => true, source.ReleasePointerCaptures);
        UpdateDrag(_drag!, end);
        FinishDrag(new Point(-2, -2));
        Check(Photos.SequenceEqual(order) && _insertionMarker.Visibility == Visibility.Collapsed, "拖出画布恢复原位");
        ZoomPhoto(photo, new Point(source.Width * 0.75, source.Height * 0.25), 240);
        double zoom = photo.ImageScale, pan = photo.ImageOffsetY;
        Check(zoom > 1 && pan < 0, $"网格取景 zoom={zoom} offsetY={pan}");
        BeginPhotoDrag(source, 10, At(photo), () => true, source.ReleasePointerCaptures);
        UpdateDrag(_drag!, end);
        FinishDrag(end);
        Check(Photos[^1] == photo && Photos[^1].ImageScale == zoom && Photos[^1].ImageOffsetY == pan,
            "带取景参数换位，取景保留");
        Undo();
        Check(Photos.Select(p => p.Id).SequenceEqual(order.Select(p => p.Id)), "撤销换位");
        Redo();
        Check(Photos[^1].Id == photo.Id && Photos[^1].ImageOffsetY == pan, "重做保留取景");
    }

    private async Task VerifyExportAsync()
    {
        string directory = CurrentOutputDirectory()!;
        int previous = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.jpg").Length : 0;
        await ExportAsync();
        string[] paths = Directory.GetFiles(directory, "*.jpg").Order().Skip(previous).ToArray();
        Check(paths.Length == 2, $"{_layout.Mode} 导出 {paths.Length} 张 · {Feedback.Text}");
        for (int i = 0; i < 2; i++)
        {
            var expected = _workspace.PrepareExport().GetBounds(i);
            var (width, height) = await _workspace.ProbeImageAsync(paths[i]);
            Check(width == 1200 && height == (int)Math.Round(expected.Height),
                $"{_layout.Mode} {Path.GetFileName(paths[i])} {width}x{height} 预期 1200x{expected.Height:0}");
        }
    }
}
