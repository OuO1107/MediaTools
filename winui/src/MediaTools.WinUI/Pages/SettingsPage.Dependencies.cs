#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core.Settings;
using MediaTools.Services;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace MediaTools.WinUI.Pages;

public sealed partial class SettingsPage
{
    private readonly Dictionary<string, ToolCardView> _toolCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _busyTools = new(StringComparer.OrdinalIgnoreCase);
    private bool _toolCardsInitialized;

    private static string ResolveModel(WinUiSettings settings)
        => string.IsNullOrWhiteSpace(settings.OnnxModelPath)
            ? Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx")
            : settings.OnnxModelPath;

    private async Task InitializeToolCardsAsync()
    {
        if (_toolCardsInitialized) return;
        _toolCardsInitialized = true;
        ToolCardsHost.Children.Clear();
        foreach (MediaToolDefinition tool in MediaDependencies.Catalog)
        {
            ToolCardView card = CreateToolCard(tool);
            _toolCards.Add(tool.Id, card);
            ToolCardsHost.Children.Add(card.Root);
        }

        WinUiSettings current = _settings.Snapshot;
        bool migrated = false;
        foreach (MediaToolDefinition tool in MediaDependencies.Catalog)
        {
            if (current.ToolInstallations.TryGetValue(tool.Id, out ToolInstallationRecord? existing)
                && !string.IsNullOrWhiteSpace(existing?.Path) && File.Exists(existing.Path))
                continue;
            string? path = ReadConfiguredPath(current, tool.Id);
            if (string.IsNullOrWhiteSpace(path) && tool.Id == "orientation-model")
            {
                string bundledModel = Path.Combine(AppContext.BaseDirectory, "Assets", "Models", "orientation.onnx");
                if (File.Exists(bundledModel)) path = bundledModel;
            }
            if (string.IsNullOrWhiteSpace(path) && tool.Id == "parse-video")
            {
                string bundledParser = Path.Combine(AppContext.BaseDirectory, "tools", "parse-video.exe");
                if (File.Exists(bundledParser)) path = bundledParser;
            }
            if ((string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                && (tool.Id == "onnx-runtime" || tool.Id == "orientation-model" || tool.Id == "parse-video"))
            {
                global::MediaTools.Core.Logging.AppLog.Info("Settings", $"开始自动探测外部工具：{tool.Id}");
                try { path = await Task.Run(() => MediaDependencies.FindTool(tool.Id, path)); }
                catch (Exception error)
                {
                    global::MediaTools.Core.Logging.AppLog.Warn("Settings", $"外部工具探测失败：{tool.Id}，HRESULT=0x{error.HResult:X8}", error);
                    _toolCards[tool.Id].Feedback.Text = global::MediaTools.Core.AppPaths.FormatStorageError($"自动探测 {tool.DisplayName}", path, error);
                    continue;
                }
            }
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            try
            {
                global::MediaTools.Core.Logging.AppLog.Info("Settings", $"开始校验外部工具：{tool.Id} 路径={path}");
                string version = await Task.Run(() => MediaDependencies.ValidateTool(tool.Id, path));
                global::MediaTools.Core.Logging.AppLog.Info("Settings", $"外部工具校验通过：{tool.Id} 路径={path}");
                SaveInstallationRecord(current, tool, path, version);
                migrated = true;
            }
            catch (Exception error)
            {
                global::MediaTools.Core.Logging.AppLog.Warn("Settings", $"外部工具校验失败：{tool.Id} 路径={path}，HRESULT=0x{error.HResult:X8}", error);
                _toolCards[tool.Id].Feedback.Text = global::MediaTools.Core.AppPaths.FormatStorageError($"校验 {tool.DisplayName}", path, error);
            }
        }
        if (migrated)
        {
            try { _settings.Save(current); }
            catch (Exception error) { ShowError("工具路径迁移未保存：" + error.Message, "设置未保存"); }
        }
        RenderToolCards();
        StudioMotion.Wire(ToolCardsHost);
    }

    private ToolCardView CreateToolCard(MediaToolDefinition tool)
    {
        var path = new TextBlock
        {
            Text = "尚未扫描",
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsTextSelectionEnabled = true
        };
        var version = new TextBlock { Text = "版本：未验证", FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var feedback = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var status = new TextBlock { Text = "缺失", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var statusTag = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            BorderThickness = new Thickness(1),
            Child = status
        };
        var title = new TextBlock
        {
            Text = tool.DisplayName,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var heading = new Grid { ColumnSpacing = 10 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.Children.Add(title);
        Grid.SetColumn(statusTag, 1);
        heading.Children.Add(statusTag);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Button download = MakeToolButton("下载", "Download", OnDownloadTool);
        Button scan = MakeToolButton("扫描", "Scan", OnScanTool);
        Button choose = MakeToolButton("选文件夹", "Choose", OnChooseToolFolder);
        Button update = MakeToolButton("检查更新", "Update", OnCheckToolUpdate);
        Button official = MakeToolButton("官网", "Official", OnOpenToolOfficial);
        foreach (Button button in new[] { download, scan, choose, update, official }) actions.Children.Add(button);

        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(heading);
        content.Children.Add(path);
        content.Children.Add(version);
        content.Children.Add(feedback);
        content.Children.Add(actions);
        var border = new Border
        {
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            BorderBrush = StudioMotion.Brush(ToolCardsHost, "StudioCardBevelBorderBrush"),
            Background = StudioMotion.Brush(ToolCardsHost, "StudioSurfaceCardBrush"),
            Child = content
        };
        AutomationProperties.SetAutomationId(border, "SettingsToolCard_" + tool.Id);
        AutomationProperties.SetAutomationId(download, "SettingsToolDownload_" + tool.Id);
        AutomationProperties.SetAutomationId(scan, "SettingsToolScan_" + tool.Id);
        AutomationProperties.SetAutomationId(choose, "SettingsToolChoose_" + tool.Id);
        AutomationProperties.SetAutomationId(update, "SettingsToolUpdate_" + tool.Id);
        AutomationProperties.SetAutomationId(official, "SettingsToolOfficial_" + tool.Id);
        string? configuredPath = ReadConfiguredPath(_settings.Snapshot, tool.Id);
        ToolTipService.SetToolTip(path, configuredPath ?? "尚未扫描");
        return new ToolCardView(tool, border, status, statusTag, path, version, feedback, download, scan, choose, update, official);
    }

    private Button MakeToolButton(string label, string action, RoutedEventHandler handler)
    {
        var button = new Button
        {
            Content = label,
            Style = Application.Current.Resources["StudioCompactButtonStyle"] as Style,
            IsEnabled = _settings.CanSave && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
        };
        AutomationProperties.SetAutomationId(button, "SettingsTool" + action + "_" + label);
        button.Click += handler;
        return button;
    }

    private void RenderToolCards()
    {
        WinUiSettings settings = _settings.Snapshot;
        foreach (ToolCardView card in _toolCards.Values)
        {
            ToolInstallationRecord? installation = settings.ToolInstallations.TryGetValue(card.Tool.Id, out ToolInstallationRecord? saved)
                ? saved : null;
            string? path = !string.IsNullOrWhiteSpace(installation?.Path)
                ? installation.Path
                : ReadConfiguredPath(settings, card.Tool.Id);
            bool ready = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
            bool invalidRecorded = !string.IsNullOrWhiteSpace(path) && !ready;
            card.Status.Text = ready ? "就绪" : "缺失";
            card.Status.Foreground = StudioMotion.Brush(card.Status, ready ? "StudioSuccessBrush" : "StudioErrorBrush");
            card.StatusTag.Background = StudioMotion.Brush(card.StatusTag, ready ? "StudioSuccessSubtleBrush" : "StudioErrorSubtleBrush");
            card.StatusTag.BorderBrush = StudioMotion.Brush(card.StatusTag, ready ? "StudioSuccessBorderBrush" : "StudioErrorBorderBrush");
            card.Path.Text = ready ? path! : invalidRecorded ? "路径已失效，请重选或重新下载：" + path : "当前路径：未下载（点击下载或选文件夹）";
            card.Path.Foreground = StudioMotion.Brush(card.Path, invalidRecorded ? "StudioErrorBrush" : "StudioTextSecondaryBrush");
            card.Version.Text = installation is null || string.IsNullOrWhiteSpace(installation.Version)
                ? "版本：未验证 · 清单 " + card.Tool.Version
                : "版本：" + installation.Version;
            ToolTipService.SetToolTip(card.Path, card.Path.Text);
            bool hasCatalogUpdate = ready && installation is not null
                && !string.IsNullOrWhiteSpace(installation.Version)
                && IsNewer(NormalizeVersion(card.Tool.Version), NormalizeVersion(installation.Version));
            card.Download.Content = hasCatalogUpdate ? "更新" : "下载";
            card.Download.IsEnabled = _settings.CanSave && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && (!ready || hasCatalogUpdate) && !_busyTools.Contains(card.Tool.Id);
            card.Scan.IsEnabled = _settings.CanSave && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && !_busyTools.Contains(card.Tool.Id);
            card.Choose.IsEnabled = _settings.CanSave && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                && !_busyTools.Contains(card.Tool.Id);
            card.Update.IsEnabled = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && !_busyTools.Contains(card.Tool.Id);
            card.Official.IsEnabled = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            card.Feedback.Visibility = string.IsNullOrWhiteSpace(card.Feedback.Text) ? Visibility.Collapsed : Visibility.Visible;
        }
        DependencyStatus.Text = DescribeToolReadiness(settings);
    }

    private static string DescribeToolReadiness(WinUiSettings settings)
    {
        int ready = settings.ToolInstallations.Values.Count(record => !string.IsNullOrWhiteSpace(record.Path) && File.Exists(record.Path));
        return $"{ready}/{MediaDependencies.Catalog.Count} 项已校验；缺失项只在使用时提示。";
    }

    private async void OnDownloadTool(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.Tag is not string id || !_toolCards.TryGetValue(id, out ToolCardView? card)) return;
        await RunToolActionAsync(card, async progress =>
        {
            // 下载前先扫旧落点与清单路径（例如 Dependencies\orientation-v2.onnx），命中直接复用，不重下 80 MB、不建受限子目录。
            string? configured = ReadConfiguredPath(_settings.Snapshot, id);
            bool forceCatalogUpdate = string.Equals(card.Download.Content as string, "更新", StringComparison.Ordinal);
            if (!forceCatalogUpdate)
            {
                string? existing = await Task.Run(() => MediaDependencies.FindTool(id, configured));
                if (existing is not null)
                {
                    string existingVersion = await Task.Run(() => MediaDependencies.ValidateTool(id, existing));
                    SaveInstallation(card.Tool, existing, existingVersion, card);
                    card.Feedback.Text = $"已检测到本地已有文件，已直接复用：{existing}";
                    return true;
                }
            }
            string cache = global::MediaTools.Core.AppPaths.ResolveWritableDependenciesDirectory(out string? fallbackNotice);
            if (!string.IsNullOrWhiteSpace(fallbackNotice)) progress?.Report(fallbackNotice);
            string path = await MediaDependencies.DownloadToolAsync(id, cache, progress, CancellationToken.None);
            string version = await Task.Run(() => MediaDependencies.ValidateTool(id, path));
            if (id == "orientation-model")
            {
                string model = path;
                await Task.Run(() => { using var classifier = new MediaTools.Services.Gpu.OnnxOrientationClassifier(model, false); });
            }
            SaveInstallation(card.Tool, path, version, card);
            if (!string.IsNullOrWhiteSpace(fallbackNotice))
                card.Feedback.Text = $"{fallbackNotice}；已就绪：{path}";
            return true;
        });
    }

    private async void OnScanTool(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.Tag is not string id || !_toolCards.TryGetValue(id, out ToolCardView? card)) return;
        await RunToolActionAsync(card, async _ =>
        {
            string? configured = ReadConfiguredPath(_settings.Snapshot, id);
            string? path = await Task.Run(() => MediaDependencies.FindTool(id, configured));
            if (path is null) throw new FileNotFoundException($"扫描后仍未找到 {card.Tool.DisplayName}。可选择本地文件夹或单独下载该项。");
            string version = await Task.Run(() => MediaDependencies.ValidateTool(id, path));
            SaveInstallation(card.Tool, path, version, card);
            return true;
        });
    }

    private async void OnChooseToolFolder(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.Tag is not string id || !_toolCards.TryGetValue(id, out ToolCardView? card)) return;
        try
        {
            var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;
            await RunToolActionAsync(card, async _ =>
            {
                string? path = await Task.Run(() => MediaDependencies.FindToolInFolder(id, folder.Path, 2));
                if (path is null) throw new FileNotFoundException($"所选文件夹及其下两层没有 {card.Tool.DisplayName}。");
                string version = await Task.Run(() => MediaDependencies.ValidateTool(id, path));
                SaveInstallation(card.Tool, path, version, card);
                return true;
            });
        }
        catch (Exception error)
        {
            card.Feedback.Text = error is IOException or UnauthorizedAccessException
                ? global::MediaTools.Core.AppPaths.FormatStorageError($"选择 {card.Tool.DisplayName} 目录", null, error)
                : error.Message;
            RenderToolCards();
        }
    }

    private async void OnCheckToolUpdate(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.Tag is not string id || !_toolCards.TryGetValue(id, out ToolCardView? card)) return;
        await RunToolActionAsync(card, async _ =>
        {
            string latest = await MediaDependencies.GetLatestVersionAsync(id);
            string installed = NormalizeVersion(card.Version.Text);
            string baseline = NormalizeVersion(card.Tool.Version);
            string current = string.IsNullOrWhiteSpace(installed) ? baseline : installed;
            if (IsNewer(latest, current))
                card.Feedback.Text = string.IsNullOrWhiteSpace(installed)
                    ? $"官网最新 {latest}；清单当前可校验版本为 {card.Tool.Version}。可从官网获取新版本后扫描登记。"
                    : $"官网有更新 {latest}；当前已校验版本为 {installed}。可从官网获取新版本后扫描登记。";
            else if (!string.IsNullOrWhiteSpace(installed))
                card.Feedback.Text = $"当前版本 {installed}，官网最新 {latest}。";
            else
                card.Feedback.Text = $"清单可校验版本为 {card.Tool.Version}；官网最新 {latest}。";
            RenderToolCards();
            return true;
        });
    }

    private async void OnOpenToolOfficial(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.Tag is not string id) return;
        MediaToolDefinition tool = MediaDependencies.GetTool(id);
        await global::Windows.System.Launcher.LaunchUriAsync(new Uri(tool.OfficialUrl));
    }

    private async Task RunToolActionAsync(ToolCardView card, Func<IProgress<string>?, Task<bool>> action)
    {
        if (!_busyTools.Add(card.Tool.Id)) return;
        card.Feedback.Text = string.Empty;
        var progress = new Progress<string>(message =>
        {
            card.Feedback.Text = message;
            card.Feedback.Visibility = Visibility.Visible;
        });
        RenderToolCards();
        try { await action(progress); }
        catch (OperationCanceledException) { card.Feedback.Text = "操作已取消。"; }
        catch (Exception error)
        {
            string friendly = error is IOException or UnauthorizedAccessException
                ? (error is IOException && error.InnerException is AggregateException
                    ? error.Message
                    : global::MediaTools.Core.AppPaths.FormatStorageError($"{card.Tool.DisplayName} 操作", null, error))
                : error.Message;
            card.Feedback.Text = friendly;
            _app.ReportRuntimeFailure($"{card.Tool.DisplayName} 工具操作失败。", error);
        }
        finally
        {
            _busyTools.Remove(card.Tool.Id);
            RenderToolCards();
        }
    }

    private void SaveInstallation(MediaToolDefinition tool, string path, string version, ToolCardView card)
    {
        bool saved = SaveSettings(candidate => SaveInstallationRecord(candidate, tool, path, version), immediate: true);
        if (!saved) return;
        if (tool.Id.Equals("onnx-runtime", StringComparison.OrdinalIgnoreCase)
            && !MediaTools.Services.Gpu.OnnxOrientationClassifier.ConfigureRuntimePath(path))
            card.Feedback.Text = "路径已保存，重新启动后启用新的推理库。";
        else card.Feedback.Text = "校验通过并已保存。";
    }

    private static void SaveInstallationRecord(WinUiSettings settings, MediaToolDefinition tool, string path, string version)
    {
        if (tool.Id == "mpv")
        {
            ToolPathSettings.SaveMpvInstallation(settings, path, version, DateTimeOffset.Now);
            return;
        }
        settings.ToolInstallations[tool.Id] = new ToolInstallationRecord
        {
            Path = Path.GetFullPath(path),
            Version = version,
            VerifiedAt = DateTimeOffset.Now
        };
        switch (tool.Id)
        {
            case "ffmpeg": settings.Tools.FfmpegPath = path; break;
            case "ffprobe": settings.Tools.FfprobePath = path; break;
            case "orientation-model": settings.OnnxModelPath = path; break;
            case "onnx-runtime": settings.OnnxRuntimePath = path; break;
            case "parse-video": settings.Tools.ParseVideoPath = path; break;
        }
    }

    private static string? ReadConfiguredPath(WinUiSettings settings, string id)
    {
        if (id == "mpv") return ToolPathSettings.ResolveMpvPath(settings);
        if (settings.ToolInstallations.TryGetValue(id, out ToolInstallationRecord? record)
            && !string.IsNullOrWhiteSpace(record?.Path)) return record.Path;
        return id switch
        {
            "ffmpeg" => settings.Tools.FfmpegPath,
            "mpv" => settings.Tools.MpvPath,
            "ffprobe" => settings.Tools.FfprobePath,
            "orientation-model" => settings.OnnxModelPath,
            "onnx-runtime" => settings.OnnxRuntimePath,
            "parse-video" => settings.Tools.ParseVideoPath,
            _ => null
        };
    }

    private static string NormalizeVersion(string text)
    {
        Match match = Regex.Match(text ?? string.Empty, @"\d+(?:\.\d+){0,3}");
        return match.Success ? match.Value : string.Empty;
    }

    private static bool IsNewer(string candidate, string current)
        => Version.TryParse(candidate, out Version? next) && Version.TryParse(current, out Version? previous) && next > previous;

    private void OnConfigureTools(object sender, RoutedEventArgs args) => ToolCardsHost.StartBringIntoView();

    private sealed class ToolCardView
    {
        public MediaToolDefinition Tool { get; }
        public Border Root { get; }
        public TextBlock Status { get; }
        public Border StatusTag { get; }
        public TextBlock Path { get; }
        public TextBlock Version { get; }
        public TextBlock Feedback { get; }
        public Button Download { get; }
        public Button Scan { get; }
        public Button Choose { get; }
        public Button Update { get; }
        public Button Official { get; }

        public ToolCardView(MediaToolDefinition tool, Border root, TextBlock status, Border statusTag,
            TextBlock path, TextBlock version, TextBlock feedback, Button download, Button scan,
            Button choose, Button update, Button official)
        {
            Tool = tool;
            Root = root;
            Status = status;
            StatusTag = statusTag;
            Path = path;
            Version = version;
            Feedback = feedback;
            Download = download;
            Scan = scan;
            Choose = choose;
            Update = update;
            Official = official;
            foreach (Button button in new[] { download, scan, choose, update, official }) button.Tag = tool.Id;
        }
    }
}
