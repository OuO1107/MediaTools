#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Platform;
using MediaTools.Modules.Lut;
using MediaTools.Modules.Scripting;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.Storage;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class LutSplitPage : Page
    {
        private readonly SettingsService _settings;
        private readonly DispatcherTimer _previewTimer;
        private CancellationTokenSource? _operation;
        private bool _ready;
        private bool _active;
        private bool _selecting;
        private bool _lutReady;
        private bool _previewPending;
        private string _inputPath = string.Empty;
        private string _imagePath = string.Empty;

        private bool IsLocked => _selecting || _operation is not null;
        private string Mode => (ModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "color";

        public LutSplitPage()
        {
            InitializeComponent();
            _settings = ((App)Application.Current).Settings;
            NavigationCacheMode = NavigationCacheMode.Required;
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _previewTimer.Tick += OnPreviewTick;
            _ready = true;
            UpdateParameterText();
            UpdateControls();
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            _active = true;
            if (_lutReady && _imagePath.Length > 0 && ResultImage.Source is null) _previewPending = true;
            UpdateControls();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            _active = false;
            _previewTimer.Stop();
            _operation?.Cancel();
            base.OnNavigatedFrom(args);
        }

        private void UpdateControls()
        {
            PickLutButton.IsEnabled = !IsLocked;
            ModeBox.IsEnabled = !IsLocked;
            ColorSlider.IsEnabled = !IsLocked;
            LightSlider.IsEnabled = !IsLocked;
            ProtectSlider.IsEnabled = !IsLocked;
            SlogBox.IsEnabled = !IsLocked;
            ResetButton.IsEnabled = !IsLocked;
            PickImageButton.IsEnabled = !IsLocked && _lutReady;
            RefreshButton.IsEnabled = !IsLocked && _lutReady && _imagePath.Length > 0;
            ExportButton.IsEnabled = !IsLocked && _lutReady;
            ExportAllButton.IsEnabled = !IsLocked && _lutReady;
            GoSettingsButton.IsEnabled = !IsLocked;
            CancelButton.Visibility = _operation is null ? Visibility.Collapsed : Visibility.Visible;
            CancelButton.IsEnabled = _operation is not null && !_operation.IsCancellationRequested;
            if (_active && !IsLocked && _previewPending) _previewTimer.Start();
        }

        private async void OnPickLut(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            string? path = await PickFileAsync(new[] { ".cube" });
            if (path is null || !_active) return;
            _inputPath = path;
            LutPathBox.Text = path;
            _lutReady = false;
            _previewPending = false;
            ClearPreview();
            LutInfoText.Text = "正在校验 .cube…";
            await RunOperationAsync(Capture("inspect"), result =>
            {
                _lutReady = true;
                LutInfoText.Text = $"{result.Title} · {result.Size} × {result.Size} × {result.Size}";
                if (_imagePath.Length > 0) _previewPending = true;
                return Task.CompletedTask;
            });
            if (!_lutReady) LutInfoText.Text = "LUT 未加载。请检查错误提示或重新选择文件。";
        }

        private async void OnPickImage(object sender, RoutedEventArgs args)
        {
            if (IsLocked || !_lutReady) return;
            string? path = await PickFileAsync(new[] { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp" });
            if (path is null || !_active) return;
            _imagePath = path;
            ImagePathText.Text = path + "\n最长边 900 像素，仅静态预览，不改写原图。";
            ClearPreview();
            await PreviewAsync();
        }

        private async Task<string?> PickFileAsync(IEnumerable<string> extensions)
        {
            _selecting = true;
            _previewTimer.Stop();
            UpdateControls();
            try
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                foreach (string extension in extensions) picker.FileTypeFilter.Add(extension);
                var result = await picker.PickSingleFileAsync();
                return result?.Path;
            }
            catch (Exception error)
            {
                ShowError("选择文件失败", error.Message);
                return null;
            }
            finally { _selecting = false; UpdateControls(); }
        }

        private LutSplitRequest Capture(string action, string output = "", string? mode = null) =>
            new LutSplitRequest(action, _inputPath, output, mode ?? Mode,
                (int)Math.Round(ColorSlider.Value), (int)Math.Round(LightSlider.Value),
                (int)Math.Round(ProtectSlider.Value), SlogBox.IsChecked == true,
                action == "preview" ? _imagePath : string.Empty);

        private void OnParameterChanged(object sender, RangeBaseValueChangedEventArgs args) => ParametersChanged();
        private void OnModeChanged(object sender, SelectionChangedEventArgs args) => ParametersChanged();
        private void OnSlogChanged(object sender, RoutedEventArgs args) => ParametersChanged();

        private void ParametersChanged()
        {
            if (!_ready) return;
            UpdateParameterText();
            QueuePreview();
        }

        private void UpdateParameterText()
        {
            ColorValueText.Text = $"{ColorSlider.Value:0}%";
            LightValueText.Text = $"{LightSlider.Value:0}%";
            ProtectValueText.Text = $"{ProtectSlider.Value:0}%";
            PreviewModeText.Text = (ModeBox.SelectedItem as ComboBoxItem)?.Content as string ?? "当前模式";
            ModeHintText.Text = Mode switch
            {
                "original" => "原 LUT 效果不受三根滑杆及 S-Log 保守开关影响。",
                "light" => "只应用亮度变化；颜色强度不影响此模式。",
                "rebuild" => "重组颜色与亮度；S-Log 保守模式会限制重组的光影强度。",
                _ => "保留输入亮度，分离 LUT 的颜色变化；光影强度不影响此模式。"
            };
        }

        private void QueuePreview()
        {
            _previewTimer.Stop();
            ResultImage.Source = null;
            ResultEmptyText.Visibility = Visibility.Visible;
            ResultEmptyText.Text = _imagePath.Length > 0 ? "参数已改变，等待更新预览…" : "加载 LUT 和图片后显示结果";
            _previewPending = _lutReady && _imagePath.Length > 0;
            if (_active && !IsLocked && _previewPending) _previewTimer.Start();
        }

        private void OnReset(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            _ready = false;
            ModeBox.SelectedIndex = 2;
            ColorSlider.Value = 100;
            LightSlider.Value = 100;
            ProtectSlider.Value = 0;
            SlogBox.IsChecked = false;
            _ready = true;
            ParametersChanged();
        }

        private async void OnPreviewTick(object? sender, object args)
        {
            _previewTimer.Stop();
            if (_active && !IsLocked && _previewPending) await PreviewAsync();
        }

        private async void OnRefresh(object sender, RoutedEventArgs args)
        {
            if (!IsLocked) await PreviewAsync();
        }

        private async Task PreviewAsync()
        {
            if (IsLocked || !_lutReady || _imagePath.Length == 0) return;
            _previewPending = false;
            _previewTimer.Stop();
            ResultImage.Source = null;
            ResultEmptyText.Visibility = Visibility.Visible;
            ResultEmptyText.Text = "正在生成静态预览…";
            string directory = Path.Combine(Path.GetTempPath(), "MediaTools.WinUI", "LutPreview", Guid.NewGuid().ToString("N"));
            try
            {
                await RunOperationAsync(Capture("preview", directory), async result =>
                {
                    BitmapImage original = await ReadBitmapAsync(Path.Combine(directory, "original.png"));
                    BitmapImage preview = await ReadBitmapAsync(Path.Combine(directory, "preview.png"));
                    if (!_active || _operation?.IsCancellationRequested != false) return;
                    OriginalImage.Source = original;
                    ResultImage.Source = preview;
                    OriginalEmptyText.Visibility = Visibility.Collapsed;
                    ResultEmptyText.Visibility = Visibility.Collapsed;
                });
                if (ResultImage.Source is null) ResultEmptyText.Text = "预览未生成。请检查错误提示后刷新。";
            }
            catch (Exception error)
            {
                ShowError("静态预览失败", error.Message);
                ResultEmptyText.Text = "预览未生成，请重新选择图片或刷新。";
            }
            finally
            {
                // 仅清理本次 GUID 目录内已知的两个临时文件；不递归删除其它内容。
                try
                {
                    foreach (string name in new[] { "original.png", "preview.png" })
                    {
                        string path = Path.Combine(directory, name);
                        if (File.Exists(path)) File.Delete(path);
                    }
                    if (Directory.Exists(directory)) Directory.Delete(directory);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    DetailsText.Text += "\n临时预览清理失败：" + directory + "\n" + error.Message;
                    PageFeedback.Title = "临时预览未清理";
                    PageFeedback.Message = "处理日志中保留了位置；原始图片未改写。";
                    PageFeedback.Severity = InfoBarSeverity.Warning;
                    PageFeedback.IsOpen = true;
                }
            }
        }

        private static async Task<BitmapImage> ReadBitmapAsync(string path)
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }

        private async void OnExport(object sender, RoutedEventArgs args) => await ExportAsync(all: false);
        private async void OnExportAll(object sender, RoutedEventArgs args) => await ExportAsync(all: true);

        private async Task ExportAsync(bool all)
        {
            if (IsLocked || !_lutReady) return;
            _previewTimer.Stop();
            _selecting = true;
            UpdateControls();
            string? output = null;
            try
            {
                if (all)
                {
                    var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                    output = (await picker.PickSingleFolderAsync())?.Path;
                }
                else
                {
                    LutSplitRequest suggestion = Capture("export");
                    var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
                    {
                        SuggestedFileName = LutSplitService.SuggestedFileName(suggestion.InputPath, suggestion.Mode,
                            suggestion.ColorStrength, suggestion.LightStrength, suggestion.Protect),
                        DefaultFileExtension = ".cube"
                    };
                    picker.FileTypeChoices.Add("Cube LUT", new List<string> { ".cube" });
                    output = (await picker.PickSaveFileAsync())?.Path;
                }
            }
            catch (Exception error) { ShowError("选择导出位置失败", error.Message); }
            finally { _selecting = false; UpdateControls(); }
            if (output is null || !_active) return;
            await RunOperationAsync(Capture("export", output, all ? "all" : Mode), result =>
            {
                StatusText.Text = result.Message + "\n" + string.Join("\n", result.Outputs);
                return Task.CompletedTask;
            });
        }

        private async Task RunOperationAsync(LutSplitRequest request, Func<LutSplitResult, Task> onSuccess)
        {
            if (IsLocked || !_active) return;
            using var source = new CancellationTokenSource();
            _operation = source;
            _previewTimer.Stop();
            PageFeedback.IsOpen = false;
            OperationProgress.IsIndeterminate = true;
            OperationProgress.Visibility = Visibility.Visible;
            StatusText.Text = request.Action == "inspect" ? "正在加载 LUT…" : request.Action == "preview" ? "正在生成静态预览…" : "正在导出 LUT…";
            DetailsText.Text = string.Empty;
            UpdateControls();
            try
            {
                ToolStatus python = LutSplitService.LocatePython(_settings.Snapshot.Tools);
                var progress = new Progress<PythonProgress>(value =>
                {
                    if (!_active || _operation != source || source.IsCancellationRequested) return;
                    OperationProgress.IsIndeterminate = false;
                    OperationProgress.Value = value.Percent;
                    StatusText.Text = value.Message;
                });
                LutSplitResult result = await Task.Run(() => new LutSplitService().Run(request, python,
                    value => ((IProgress<PythonProgress>)progress).Report(value), () => source.IsCancellationRequested));
                DetailsText.Text = result.Details.Length > 0 ? result.Details : result.Message;
                if (source.IsCancellationRequested)
                {
                    StatusText.Text = "已请求取消。导出可能已留下产物，请核对目标目录；未回滚或删除导出文件。";
                    return;
                }
                if (!result.Success)
                {
                    StatusText.Text = result.Cancelled ? "已取消处理。" : "处理失败，请检查提示与日志。";
                    if (!result.Cancelled) ShowError("LUT 处理失败", result.Message);
                    return;
                }
                StatusText.Text = result.Message;
                await onSuccess(result);
            }
            catch (Exception error)
            {
                StatusText.Text = "处理失败，请检查提示后重试。";
                ShowError("LUT 处理失败", error.Message);
            }
            finally
            {
                _operation = null;
                OperationProgress.Visibility = Visibility.Collapsed;
                UpdateControls();
            }
        }

        private void OnCancel(object sender, RoutedEventArgs args)
        {
            _operation?.Cancel();
            StatusText.Text = "正在取消；已导出的文件不会自动删除。";
            UpdateControls();
        }

        private void OnGoSettings(object sender, RoutedEventArgs args)
        {
            if (IsLocked) return;
            if (Frame.Navigate(typeof(SettingsPage), "tools")) Frame.BackStack.Clear();
            else ShowError("无法打开设置", "请从侧栏打开设置的外部工具组。");
        }

        private void ClearPreview()
        {
            OriginalImage.Source = null;
            ResultImage.Source = null;
            OriginalEmptyText.Visibility = Visibility.Visible;
            ResultEmptyText.Visibility = Visibility.Visible;
            ResultEmptyText.Text = "加载 LUT 和图片后显示结果";
        }

        private void ShowError(string title, string message)
        {
            PageFeedback.Title = title;
            PageFeedback.Message = message;
            PageFeedback.Severity = InfoBarSeverity.Error;
            PageFeedback.IsOpen = true;
        }
    }
}
