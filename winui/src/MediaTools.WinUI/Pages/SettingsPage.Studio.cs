#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using MediaTools.WinUI.Settings;
using MediaTools.Core.Platform;
using MediaTools.Services.Updates;
using MediaTools.Services.Gpu;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.UI;

namespace MediaTools.WinUI.Pages;

public sealed partial class SettingsPage
{
    private long _gpuProbeVersion;

    private void ShowAccentSettings(WinUiSettings saved)
    {
        _updatingAccentControls = true;
        AccentFollowToggle.IsOn = saved.FollowAccentColor;
        GpuAccelerationToggle.IsOn = saved.GpuAccelerationEnabled;
        AccentFollowBadge.Text = saved.FollowAccentColor ? "WIN11 系统色" : "自定义色";
        AccentFollowNote.Text = saved.FollowAccentColor
            ? "已开启 · 实时监听 Windows 主题色变化"
            : "已关闭 · 使用下方手动指定的强调色";
        AccentRowTitle.Text = saved.FollowAccentColor ? "预览不同系统主题色" : "自定义强调色";
        AccentHexBox.Text = saved.CustomAccentColor;
        AccentColorPicker.Color = ToColor(saved.CustomAccentColor);
        _updatingAccentControls = false;
        UpdateAccentPresetSelection(saved.CustomAccentColor);
    }

    private void OnAccentPresetClick(object sender, RoutedEventArgs args)
    {
        if (_updatingAccentControls || sender is not Button { Tag: string color }
            || !AccentColorSettings.TryNormalize(color, out string normalized)) return;
        CommitAccentColor(normalized);
    }

    private void OnAccentHexChanged(object sender, TextChangedEventArgs args)
    {
        if (_updatingAccentControls || !AccentColorSettings.TryNormalize(AccentHexBox.Text, out string normalized)) return;
        PreviewAccentColor(normalized);
    }

    private void OnAccentHexKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != global::Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        CommitAccentHex();
    }

    private void OnAccentHexLostFocus(object sender, RoutedEventArgs args)
    {
        CommitAccentHex();
    }

    private void CommitAccentHex()
    {
        if (_updatingAccentControls) return;
        if (AccentColorSettings.TryNormalize(AccentHexBox.Text, out string normalized)) CommitAccentColor(normalized);
        else if (_hasAccentPreview) _app.ApplyTheme();
        _hasAccentPreview = false;
    }

    private void OnAccentColorPickerChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (_updatingAccentControls) return;
        string normalized = $"#{args.NewColor.R:X2}{args.NewColor.G:X2}{args.NewColor.B:X2}";
        _updatingAccentControls = true;
        AccentHexBox.Text = normalized;
        _updatingAccentControls = false;
        PreviewAccentColor(normalized);
        CommitAccentColor(normalized);
    }

    private void PreviewAccentColor(string color)
    {
        _app.ApplyAccentPreview(color);
        _hasAccentPreview = true;
        UpdateAccentPresetSelection(color);
    }

    private void CommitAccentColor(string color)
    {
        _updatingAccentControls = true;
        AccentHexBox.Text = color;
        AccentColorPicker.Color = ToColor(color);
        _updatingAccentControls = false;
        _hasAccentPreview = false;
        if (!SaveSettings(candidate =>
        {
            candidate.FollowAccentColor = false;
            candidate.CustomAccentColor = color;
        }, appearance: true)) _app.ApplyTheme();
    }

    private void UpdateAccentPresetSelection(string color)
    {
        (Button Button, Border Ring, string Color)[] presets =
        {
            (AccentBlueButton, AccentBlueRing, "#0078D4"),
            (AccentTealButton, AccentTealRing, "#0F7B6C"),
            (AccentOrangeButton, AccentOrangeRing, "#FF6B35"),
            (AccentVioletButton, AccentVioletRing, "#8B5CF6"),
            (AccentRoseButton, AccentRoseRing, "#E11D48"),
            (AccentYellowButton, AccentYellowRing, "#EAB308")
        };
        foreach (var preset in presets)
        {
            bool selected = string.Equals(color, preset.Color, StringComparison.OrdinalIgnoreCase);
            preset.Ring.BorderBrush = selected ? StudioMotion.Brush(preset.Button, "StudioAccentBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            preset.Ring.BorderThickness = new Thickness(1.5);
        }
        bool selectedPreset = presets.Any(preset => string.Equals(color, preset.Color, StringComparison.OrdinalIgnoreCase));
        AccentPickerRing.BorderBrush = selectedPreset
            ? new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            : StudioMotion.Brush(AccentColorPickerButton, "StudioAccentBrush");
        AccentPickerRing.BorderThickness = new Thickness(1.5);
    }

    private static Color ToColor(string value)
    {
        string normalized = AccentColorSettings.Normalize(value, AccentColorSettings.DefaultColor);
        return Color.FromArgb(255,
            byte.Parse(normalized.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(normalized.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(normalized.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }

    private async Task ProbeGpuAccelerationAsync()
    {
        long version = ++_gpuProbeVersion;
        var settings = _settings.Snapshot;
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
        var service = new GpuAccelerationService
        {
            EnableGpuAcceleration = settings.GpuAccelerationEnabled,
            OnnxModelPath = settings.OnnxModelPath
        };
        global::MediaTools.Core.Logging.AppLog.Info("Settings", "GPU Probe 开始。");
        GpuAccelerationStatus status = await Task.Run(service.Probe);
        global::MediaTools.Core.Logging.AppLog.Info("Settings", $"GPU Probe 完成：{status.AdapterName} DML={status.DirectMlAvailable}");
        string model = ResolveModel(settings);
        string? runtimePath = MediaToolStatus.ReadConfiguredPath(settings, "onnx-runtime");
        string modelStatus = await Task.Run(() => ValidateModelLightweight(model, runtimePath, status));
        if (!IsLoaded || version != _gpuProbeVersion) return;
        GpuAccelerationStatus.Text = status.Enabled ? "GPU 总控已启用" : "GPU 总控已关闭";
        GpuAdapterStatus.Text = $"{status.AdapterName} · DirectML {(status.DirectMlAvailable ? "可用" : "不可用")} · D3D11 {(status.D3D11Available ? "可用" : "不可用")} · Win2D {(status.Win2DAvailable ? "可用" : "不可用")}";
        GpuBackendDetails.Text = modelStatus;
        GpuAccelerationStatus.Foreground = StudioMotion.Brush(GpuAccelerationStatus,
            status.Enabled && status.DirectMlAvailable ? "StudioSuccessBrush" : "StudioWarningBrush");
        ShowStatusTag(GpuAccelerationStatus, status.Enabled && status.DirectMlAvailable);
    }

    /// <summary>
    /// 设置页轻量模型校验：只校验文件存在、体积与 ONNX Protobuf 头部及推理库路径，
    /// 不拉起 onnxruntime.dll / DirectML 会话，避免仅打开设置页就常驻 150–250 MB 原生推理内存。
    /// </summary>
    private static string ValidateModelLightweight(string modelPath, string? configuredRuntimePath, GpuAccelerationStatus gpu)
    {
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            return "准确方向识别需要模型，可在下方「外部工具」一键下载或指定。";
        try
        {
            var info = new FileInfo(modelPath);
            if (info.Length < 1024)
                return "模型文件体积异常，请重新下载方向识别模型。";
            using (var stream = new FileStream(modelPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int firstByte = stream.ReadByte();
                // ONNX ModelProto 首字段通常为 ir_version (varint field 1 => 0x08) 或 producer/graph 等合法 Protobuf wire tag。
                int wireType = firstByte >= 0 ? (firstByte & 0x07) : -1;
                if (firstByte <= 0 || wireType is not (0 or 2))
                    return "模型文件头不符合 ONNX 格式，请重新下载。";
            }
            bool runtimeReady = (!string.IsNullOrWhiteSpace(configuredRuntimePath) && File.Exists(configuredRuntimePath))
                || MediaTools.Services.MediaDependencies.FindTool("onnx-runtime", configuredRuntimePath) is string found && File.Exists(found);
            double sizeMb = info.Length / 1048576.0;
            if (!runtimeReady)
                return $"模型文件已就绪（{sizeMb:0.0} MB）· 尚未下载 ONNX 推理库，请在下方补齐";
            string backend = gpu.Enabled && gpu.DirectMlAvailable ? "DirectML 就绪" : "CPU 模式";
            return $"模型轻量校验通过 · {backend} · {sizeMb:0.0} MB（推理时按需加载）";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "模型不可读：" + error.Message;
        }
    }
    private void ApplyPageLayout()
    {
        UpdateSettingsNavRailLayout();
        double railWidth = SettingsNavRail is not null && SettingsNavRail.Visibility == Visibility.Visible
            ? SettingsNavRail.Width
            : 0;
        double contentAreaWidth = Math.Max(0, ActualWidth - railWidth);
        bool narrow = contentAreaWidth < 760, wide = contentAreaWidth >= 1040;
        PageContent.Padding = narrow ? new(14, 68, 14, 24) : wide ? new(28, 70, 28, 32) : new(20, 70, 20, 28);
        HeaderTimeText.Visibility = contentAreaWidth < 640 ? Visibility.Collapsed : Visibility.Visible;
        double maxWidth = 800 + PageContent.Padding.Left + PageContent.Padding.Right;
        PageContent.MaxWidth = maxWidth;
        PageContent.Width = Math.Min(maxWidth, Math.Max(0, contentAreaWidth - 16));
    }
    private static void ShowStatusTag(TextBlock status, bool ready)
    {
        if (status.Parent is not Border border) return;
        border.Height = 22;
        border.Padding = new Thickness(8, 0, 8, 0);
        border.Background = StudioMotion.Brush(status, ready ? "StudioSuccessSubtleBrush" : "StudioWarningSubtleBrush");
        border.BorderBrush = StudioMotion.Brush(status, ready ? "StudioSuccessBorderBrush" : "StudioWarningBorderBrush");
        status.VerticalAlignment = VerticalAlignment.Center;
    }
    private void OnAutoUpdateToggled(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            AutoUpdateToggle.IsOn = false;
            return;
        }
        if (SaveSettings(c => c.Updates.AutoCheckUpdates = AutoUpdateToggle.IsOn))
            Shell?.Updates.NotifySettingsChanged(triggerCheck: AutoUpdateToggle.IsOn);
    }
    private void OnAutoInstallToggled(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            AutoInstallToggle.IsOn = false;
            return;
        }
        if (SaveSettings(c => c.Updates.AutoInstallUpdates = AutoInstallToggle.IsOn))
            Shell?.Updates.ApplyAutomaticUpdateForCurrentSnapshot();
    }
    private void OnUpdateIntervalChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updatingUpdateInterval || _updating || global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            || !_settings.CanSave || double.IsNaN(args.NewValue)) return;
        int hours = UpdateSchedulePolicy.NormalizeIntervalHours((int)Math.Round(args.NewValue));
        if (!SaveSettings(c => c.Updates.CheckIntervalHours = hours)) return;
        _updatingUpdateInterval = true;
        try { UpdateIntervalBox.Value = hours; }
        finally { _updatingUpdateInterval = false; }
        Shell?.Updates.NotifySettingsChanged(triggerCheck: false);
    }
    private void OnUpdateChannelClick(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowSavedSettings(); return; }
        if (sender is ToggleButton { Tag: string channel } && SaveSettings(c => c.Updates.Channel = channel))
            Shell?.Updates.NotifySettingsChanged(triggerCheck: true);
    }
    private async void OnCheckUpdate(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            ShowError("隔离测试期间已停用在线更新。");
            return;
        }
        if (Shell is { } shell) await shell.Updates.CheckAsync();
    }
    private async void OnDownloadUpdate(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowError("隔离测试期间已停用在线更新下载。"); return; }
        if (Shell is { } shell) await shell.Updates.DownloadAsync();
    }
    private async void OnInstallUpdate(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowError("隔离测试期间已停用程序安装。"); return; }
        if (Shell is { } shell) await shell.Updates.InstallAsync();
    }
    private void OnCancelUpdate(object sender, RoutedEventArgs args)
    {
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) Shell?.Updates.CancelDownload();
    }
    private void OnSkipUpdate(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
        var updates = Shell?.Updates;
        if (updates?.Snapshot.Release is UpdateRelease release && SaveSettings(c => c.Updates.SkippedVersion = release.Version.Value, immediate: true)) updates.MarkSkipped();
    }
    private void OnOpenReleases(object sender, RoutedEventArgs args)
    {
        try
        {
            var start = new ProcessStartInfo(GitHubReleaseSource.ReleasesPage) { UseShellExecute = true };
            if (Process.Start(start) is { } process) process.Dispose();
            else throw new InvalidOperationException("系统未能启动默认浏览器。");
        }
        catch (Exception error) { ShowLaunchError(error); }
    }
    private void ShowUpdate(UpdateSnapshot state)
    {
        bool busy = state.State is UpdateState.Checking or UpdateState.Downloading;
        CheckUpdateButton.IsEnabled = !busy;
        CheckUpdateButton.Content = state.State == UpdateState.Checking ? "检查中…" : state.State == UpdateState.Error ? "重试" : "检查更新";
        // 错误原因只在下方错误卡显示一次；版本行只保留失败类别与上次检查时间。
        string stateLabel = state.State == UpdateState.Error ? (state.Release is null ? "检查失败" : "更新失败") : state.Message;
        UpdateStateText.Text = "win-x64 · " + GitHubReleaseSource.Repository + " · " + stateLabel
            + (state.CheckedAt is DateTimeOffset at ? " · " + at.ToLocalTime().ToString("MM-dd HH:mm") : "");
        bool wasVisible = UpdateCard.Visibility == Visibility.Visible;
        UpdateCard.Visibility = state.State is UpdateState.Available or UpdateState.Downloading or UpdateState.ReadyToInstall or UpdateState.Error ? Visibility.Visible : Visibility.Collapsed;
        if (!wasVisible && UpdateCard.Visibility == Visibility.Visible) StudioMotion.Reveal(UpdateCard, 0, 300);
        UpdateTitle.Text = state.State == UpdateState.Error ? state.Message : state.Release is UpdateRelease release ? "新版本 v" + release.Version : state.Message;
        UpdateTitle.Foreground = StudioMotion.Brush(UpdateTitle, state.State == UpdateState.Error ? "StudioErrorBrush" : "StudioTextPrimaryBrush");
        UpdateCard.Background = StudioMotion.Brush(UpdateCard, state.State == UpdateState.Error ? "StudioSurfaceInsetBrush" : "StudioAccentSubtleBrush");
        UpdateCard.BorderBrush = StudioMotion.Brush(UpdateCard, state.State == UpdateState.Error ? "StudioErrorBrush" : "StudioAccentBorderBrush");
        UpdateMeta.Text = state.Release is UpdateRelease item
            ? (item.Package.Size > 0 ? $"{item.Package.Size / 1048576.0:0.#} MB · " : "") + item.PublishedAt.ToLocalTime().ToString("yyyy-MM-dd")
            : "";
        UpdateNotes.Text = string.Join("\n", (state.Release?.Notes ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => "• " + line.Trim().TrimStart('-', '*', '•', ' ')));
        UpdateMeta.Visibility = state.Release is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateNotes.Visibility = UpdateNotes.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ManualDownloadButton.Visibility = state.State == UpdateState.Error ? Visibility.Visible : Visibility.Collapsed;
        bool downloading = state.State == UpdateState.Downloading;
        UpdateProgress.Visibility = UpdateSpeed.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        UpdateProgress.IsIndeterminate = !state.Percent.HasValue; UpdateProgress.Value = state.Percent ?? 0;
        UpdateSpeed.Text = $"{state.Bytes / 1048576.0:0.#} / {state.Total / 1048576.0:0.#} MB · {state.BytesPerSecond / 1048576.0:0.#} MB/s";
        DownloadUpdateButton.Visibility = SkipUpdateButton.Visibility = state.State == UpdateState.Available ? Visibility.Visible : Visibility.Collapsed;
        CancelUpdateButton.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
        InstallUpdateButton.Visibility = state.State == UpdateState.ReadyToInstall ? Visibility.Visible : Visibility.Collapsed;
        InstallUpdateButton.Content = "重启并安装 v" + state.Release?.Version;
    }

    internal void Reveal()
    {
        StudioMotion.Wire(this);
        StudioMotion.Reveal(PageContent.Children[0] as FrameworkElement ?? PageContent, 0, fadeIn: false);
        StudioMotion.Reveal(PageContent.Children[1] as FrameworkElement ?? PageContent, 0, fadeIn: false);
        // 设置组按 0/40/80ms 错峰，后续组保持 80ms，避免长页等待。
        if (SettingsEditor.Content is StackPanel groups)
        {
            int index = 0;
            foreach (var child in groups.Children)
            {
                if (child is FrameworkElement part) StudioMotion.Reveal(part, Math.Min(index, 2) * 40, fadeIn: false);
                if (child is Border) index++;
            }
        }
    }
}
