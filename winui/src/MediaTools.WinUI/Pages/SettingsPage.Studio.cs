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
    private bool _probing;
    private long _gpuProbeVersion;

    private void ShowAccentSettings(WinUiSettings saved)
    {
        bool testIsolation = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
        if (testIsolation)
        {
            saved = new WinUiSettings { FollowAccentColor = false, CustomAccentColor = AccentColorSettings.DefaultColor,
                GpuAccelerationEnabled = false };
        }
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
            preset.Ring.BorderBrush = selected ? StudioMotion.Brush(preset.Button, "StudioTextPrimaryBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            preset.Ring.BorderThickness = new Thickness(1.5);
        }
        bool selectedPreset = presets.Any(preset => string.Equals(color, preset.Color, StringComparison.OrdinalIgnoreCase));
        AccentColorPickerButton.BorderBrush = selectedPreset
            ? new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            : StudioMotion.Brush(AccentColorPickerButton, "StudioTextPrimaryBrush");
        AccentColorPickerButton.BorderThickness = selectedPreset ? new Thickness(0) : new Thickness(1.5);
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
        GpuAccelerationStatus status = await Task.Run(service.Probe);
        string model = ResolveModel(settings);
        string modelStatus = await Task.Run(() =>
        {
            if (!File.Exists(model)) return "准确方向识别需要模型，可在下方一键配置。";
            try
            {
                using var classifier = new OnnxOrientationClassifier(model, settings.GpuAccelerationEnabled);
                return $"模型校验通过 · {(classifier.UsedDirectMl ? "DirectML" : "CPU")} · {new FileInfo(model).Length / 1048576.0:0.0} MB";
            }
            catch (Exception error) { return "模型不可用：" + error.Message; }
        });
        if (!IsLoaded || version != _gpuProbeVersion) return;
        GpuAccelerationStatus.Text = status.Enabled ? "GPU 总控已启用" : "GPU 总控已关闭";
        GpuAdapterStatus.Text = $"{status.AdapterName} · DirectML {(status.DirectMlAvailable ? "可用" : "不可用")} · D3D11 {(status.D3D11Available ? "可用" : "不可用")} · Win2D {(status.Win2DAvailable ? "可用" : "不可用")}";
        GpuBackendDetails.Text = modelStatus;
        ToolTipService.SetToolTip(OnnxModelPathBox, model);
        GpuAccelerationStatus.Foreground = StudioMotion.Brush(GpuAccelerationStatus,
            status.Enabled && status.DirectMlAvailable ? "StudioSuccessBrush" : "StudioWarningBrush");
        ShowStatusTag(GpuAccelerationStatus, status.Enabled && status.DirectMlAvailable);
    }
    private void ApplyPageLayout()
    {
        bool narrow = ActualWidth < 760, wide = ActualWidth >= 1080;
        PageContent.Padding = narrow ? new(14,18,14,30) : wide ? new(38,30,38,44) : new(22,24,22,36);
        PageContent.MaxWidth = 780 + PageContent.Padding.Left + PageContent.Padding.Right;
        PageContent.Width = Math.Max(0, ActualWidth - 14);
    }
    private async Task ProbeToolsAsync()
    {
        if (_probing) return;
        _probing = true;
        try
        {
            var tools = _settings.Snapshot.Tools;
            var results = await Task.WhenAll(
                Task.Run(() => SettingsPageSupport.Probe(tools, "ffprobe")), Task.Run(() => SettingsPageSupport.Probe(tools, "ffmpeg")));
            // 探测期间路径变更时丢弃旧结果，下一次按最新设置重查。
            var current = _settings.Snapshot.Tools;
            if (tools.FfprobePath != current.FfprobePath || tools.FfmpegPath != current.FfmpegPath)
            { _probing = false; await ProbeToolsAsync(); return; }
            ShowProbe(results[0], FfprobeStatus, FfprobePathText); ShowProbe(results[1], FfmpegStatus, FfmpegPathText);
            if (_configuration is null) DependencyStatus.Text = DescribeTools(results[1].Found, results[0].Found, File.Exists(ResolveModel(_settings.Snapshot)));
        }
        finally { _probing = false; }
    }
    private static void ShowProbe(ToolStatus result, TextBlock status, TextBlock path)
    {
        status.Text = result.Found ? "● OK" : "● 缺依赖";
        status.Foreground = StudioMotion.Brush(status, result.Found ? "StudioSuccessBrush" : "StudioWarningBrush");
        ShowStatusTag(status, result.Found);
        ToolTipService.SetToolTip(status, result.Found ? result.Version : result.Impact);
        path.Text = string.IsNullOrEmpty(result.Path) ? "自动探测：未找到可执行文件" : result.Path;
        ToolTipService.SetToolTip(path, path.Text);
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
        SaveSettings(c => c.Updates.AutoCheckUpdates = AutoUpdateToggle.IsOn);
    }
    private void OnUpdateChannelClick(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowSavedSettings(); return; }
        if (sender is ToggleButton { Tag: string channel }) SaveSettings(c => c.Updates.Channel = channel);
    }
    private async void OnCheckUpdate(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            ShowError("隔离测试期间已停用在线更新。");
            return;
        }
        if (MainWindow.ActiveShell is MainWindow shell) await shell.Updates.CheckAsync();
    }
    private async void OnDownloadUpdate(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowError("隔离测试期间已停用在线更新下载。"); return; }
        if (MainWindow.ActiveShell is MainWindow shell) await shell.Updates.DownloadAsync();
    }
    private async void OnInstallUpdate(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowError("隔离测试期间已停用程序安装。"); return; }
        if (MainWindow.ActiveShell is MainWindow shell) await shell.Updates.InstallAsync();
    }
    private void OnCancelUpdate(object sender, RoutedEventArgs args)
    {
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) MainWindow.ActiveShell?.Updates.CancelDownload();
    }
    private void OnSkipUpdate(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
        var updates = MainWindow.ActiveShell?.Updates;
        if (updates?.Snapshot.Release is UpdateRelease release && SaveSettings(c => c.Updates.SkippedVersion = release.Version.Value)) updates.MarkSkipped();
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
        // 错误原因只在下方错误卡显示一次；版本行只保留上次检查时间。
        UpdateStateText.Text = "win-x64 · Dylan-1107/MediaTools · " + (state.State == UpdateState.Error ? "检查未完成" : state.Message)
            + (state.CheckedAt is DateTimeOffset at ? " · " + at.ToLocalTime().ToString("MM-dd HH:mm") : "");
        bool wasVisible = UpdateCard.Visibility == Visibility.Visible;
        UpdateCard.Visibility = state.State is UpdateState.Available or UpdateState.Downloading or UpdateState.ReadyToInstall or UpdateState.Error ? Visibility.Visible : Visibility.Collapsed;
        if (!wasVisible && UpdateCard.Visibility == Visibility.Visible) StudioMotion.Reveal(UpdateCard, 0, 300);
        UpdateTitle.Text = state.State == UpdateState.Error ? state.Message : state.Release is UpdateRelease release ? "新版本 v" + release.Version : state.Message;
        UpdateTitle.Foreground = StudioMotion.Brush(UpdateTitle, state.State == UpdateState.Error ? "StudioErrorBrush" : "StudioTextPrimaryBrush");
        UpdateCard.Background = StudioMotion.Brush(UpdateCard, state.State == UpdateState.Error ? "StudioSurfaceInsetBrush" : "StudioAccentSubtleBrush");
        UpdateCard.BorderBrush = StudioMotion.Brush(UpdateCard, state.State == UpdateState.Error ? "StudioErrorBrush" : "StudioAccentBorderBrush");
        UpdateMeta.Text = state.Release is UpdateRelease item ? $"{item.Package.Size / 1048576.0:0.#} MB · {item.PublishedAt.ToLocalTime():yyyy-MM-dd}" : "";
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
    private void ShowTokenState()
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            TokenStatus.Text = "隔离测试期间已停用访问令牌";
            TokenEntry.Visibility = Visibility.Collapsed;
            ResetTokenButton.Visibility = ClearTokenButton.Visibility = Visibility.Collapsed;
            TokenPassword.Password = string.Empty;
            return;
        }
        var store = MainWindow.ActiveShell?.Updates.TokenStore;
        bool configured = store?.IsConfigured == true;
        TokenStatus.Text = store is null ? "本地设置目录不可用" : configured ? "已配置 · Windows 当前用户加密" : "未配置";
        TokenEntry.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        ResetTokenButton.Visibility = ClearTokenButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        TokenPassword.Password = string.Empty;
    }
    private void OnResetToken(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
        TokenEntry.Visibility = Visibility.Visible;
        TokenPassword.Password = string.Empty;
    }
    private void OnTokenLostFocus(object sender, RoutedEventArgs args)
    {
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            && !string.IsNullOrWhiteSpace(TokenPassword.Password)) OnSaveToken(sender, args);
    }
    private void OnSaveToken(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
        {
            TokenPassword.Password = string.Empty;
            return;
        }
        try
        {
            var store = MainWindow.ActiveShell?.Updates.TokenStore ?? throw new InvalidOperationException();
            if (string.IsNullOrWhiteSpace(TokenPassword.Password)) { ShowError("请输入新的访问令牌。", "令牌未保存"); return; }
            store.Save(TokenPassword.Password); ShowTokenState(); MainWindow.ActiveShell?.ShowToast("访问令牌已加密保存");
        }
        catch (Exception) { ShowError("令牌未保存，请检查本地目录权限后重试。", "令牌未保存"); }
        finally { TokenPassword.Password = string.Empty; }
    }
    private void OnClearToken(object sender, RoutedEventArgs args)
    {
        if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
        try { MainWindow.ActiveShell?.Updates.TokenStore?.Clear(); ShowTokenState(); MainWindow.ActiveShell?.ShowToast("访问令牌已清除"); }
        catch (Exception) { ShowError("无法清除访问令牌，请检查本地目录权限。", "清除失败"); }
    }
}
