#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.WinUI.Settings;
using global::Windows.System;

namespace MediaTools.WinUI.Pages
{
    public sealed partial class SettingsPage : Page, IStudioRevealable, IStudioShellAware
    {
        private IStudioShellHost? _shell;
        private IStudioShellHost? Shell => _shell ?? StudioShell.Current;
        void IStudioShellAware.SetShellHost(IStudioShellHost? host) => _shell = host;
        void IStudioRevealable.Reveal() => Reveal();
        private bool _updating = true;
        private bool _changingStartup;
        private bool _choosingTool;
        private bool _bringToolsIntoView;
        private bool _updatingAccentControls;
        private bool _hasAccentPreview;
        private bool _updatingFontControls;
        private bool _fontDialogOpen;
        private bool _fontsLoaded;
        private IReadOnlyList<UiFontOption> _uiFonts = Array.Empty<UiFontOption>();
        private readonly App _app;
        private readonly SettingsService _settings;

        public SettingsPage()
        {
            _app = (App)Application.Current;
            _settings = _app.Settings;
            InitializeComponent();
            InitializeParserAccountSettings();
            NavigationCacheMode = NavigationCacheMode.Required;
            UiErrorBlackBox.Attach(this, "设置");
            foreach (Button button in new[] { AccentBlueButton, AccentTealButton, AccentOrangeButton, AccentVioletButton, AccentRoseButton, AccentYellowButton })
            {
                button.PointerEntered += (_, _) => StudioMotion.ScaleTo(button, 1.15f, 150, cssEase: true);
                button.PointerExited += (_, _) => StudioMotion.ScaleTo(button, 1f, 150, cssEase: true);
            }
            SettingsEditor.IsEnabled = _settings.CanSave;
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                AccentFollowToggle.IsEnabled = false;
                GpuAccelerationToggle.IsEnabled = false;
                ConfigureToolsButton.IsEnabled = false;
                StartWithWindowsToggle.IsEnabled = false;
                StartMinimizedToggle.IsEnabled = false;
                CloseToTrayToggle.IsEnabled = false;
                AutoUpdateToggle.IsEnabled = false;
                StableChannel.IsEnabled = PrereleaseChannel.IsEnabled = false;
                CheckUpdateButton.IsEnabled = OpenReleasesButton.IsEnabled = false;
                OnnxModelPathBox.IsEnabled = false;
                ManualTools.IsEnabled = false;
            }
            SettingsLocation.Text = _settings.FilePath ?? "本地设置目录不可用。";
            VersionText.Text = StudioVersionLabel.Compact(StudioUpdateCoordinator.CurrentVersion);
            CurrentVersionText.Text = StudioVersionLabel.Compact(StudioUpdateCoordinator.CurrentVersion);
            HeaderVersionText.Text = StudioVersionLabel.Compact(StudioUpdateCoordinator.CurrentVersion);
            UpdateHeaderTime();
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) UpdateCard.Visibility = Visibility.Collapsed;
            SizeChanged += (_, _) => ApplyPageLayout();
            Loaded += OnPageLoaded;
            if (_settings.LoadError is not null) ShowError(_settings.LoadError, "设置只读", notify: false);
            else if (_app.RuntimeWarning is string warning) ShowError(warning, "运行提示", notify: false);
        }

        protected override void OnNavigatedTo(NavigationEventArgs args)
        {
            base.OnNavigatedTo(args);
            ShowSavedSettings();
            _settings.DeferredSaveFailed += OnDeferredSaveFailed;
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            _bringToolsIntoView = args.Parameter is string section && section == "tools";
            if (_bringToolsIntoView && IsLoaded)
            {
                _bringToolsIntoView = false;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (IsLoaded) ToolsHeader.StartBringIntoView();
                });
            }
            if (Shell is { } shell)
            {
                shell.ThemeModeChanged += SyncThemeSelection;
                shell.Updates.Changed += ShowUpdate;
                ShowUpdate(shell.Updates.Snapshot);
            }
        }

        private void OnDeferredSaveFailed(Exception error) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            ShowSavedSettings();
            try { _app.ApplyTheme(); }
            catch (Exception themeError) { _app.ReportRuntimeFailure("恢复外观失败。", themeError); }
            ShowError("偏好更改未写入，已恢复上次保存的设置。" + error.Message, "保存失败", notify: false);
        });

        protected override void OnNavigatedFrom(NavigationEventArgs args)
        {
            _settings.DeferredSaveFailed -= OnDeferredSaveFailed;
            if (Shell is { } shell)
            {
                shell.ThemeModeChanged -= SyncThemeSelection;
                shell.Updates.Changed -= ShowUpdate;
            }
            if (_hasAccentPreview && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) _app.ApplyTheme();
            _hasAccentPreview = false;
            base.OnNavigatedFrom(args);
        }

        private async void OnPageLoaded(object sender, RoutedEventArgs args)
        {
            try
            {
                global::MediaTools.Core.Logging.AppLog.Info("Settings", "设置页 Loaded 开始。");
                ApplyPageLayout();
                await InitializeUiFontPickerAsync();
                bool runGpuProbe = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                    || string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_SETTINGS_GPU_PROBE"), "1", StringComparison.Ordinal);
                if (runGpuProbe)
                {
                    try
                    {
                        global::MediaTools.Core.Logging.AppLog.Info("Settings", "设置页 GPU 探测开始。");
                        await ProbeGpuAccelerationAsync();
                        global::MediaTools.Core.Logging.AppLog.Info("Settings", "设置页 GPU 探测结束。");
                    }
                    catch (Exception error)
                    {
                        _app.ReportRuntimeFailure("设置页显卡状态探测失败，其他设置仍可使用。", error);
                        if (IsLoaded)
                        {
                            GpuAccelerationStatus.Text = "显卡状态暂不可用";
                            GpuAdapterStatus.Text = "检测失败，其他设置仍可使用。";
                            GpuBackendDetails.Text = "显卡状态探测失败。";
                            GpuAccelerationStatus.Foreground = StudioMotion.Brush(GpuAccelerationStatus, "StudioWarningBrush");
                            ShowStatusTag(GpuAccelerationStatus, ready: false);
                        }
                    }
                }
                if (!IsLoaded) return;
                try
                {
                    global::MediaTools.Core.Logging.AppLog.Info("Settings", "设置页外部工具卡初始化开始。");
                    await InitializeToolCardsAsync();
                    global::MediaTools.Core.Logging.AppLog.Info("Settings", "设置页外部工具卡初始化结束。");
                }
                catch (Exception error)
                {
                    _app.ReportRuntimeFailure("设置页外部工具卡初始化失败。", error);
                    if (IsLoaded)
                    {
                        DependencyStatus.Text = "外部工具状态暂不可用，设置仍可使用。";
                        ShowError("外部工具卡加载失败，其他设置仍可使用。", "工具列表加载失败", notify: false);
                    }
                }
                if (!IsLoaded) return;
                bool captureTools = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
                    && string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE"), "settings-tools", StringComparison.Ordinal);
                if (_bringToolsIntoView || captureTools)
                {
                    await Task.Delay(100);
                    if (!IsLoaded) return;
                    _bringToolsIntoView = false;
                    if (captureTools) ToolCardsHost.StartBringIntoView();
                    else ToolsHeader.StartBringIntoView();
                }
                await TestScreenshotCapture.CaptureAsync("settings-tools");
                global::MediaTools.Core.Logging.AppLog.Info("Settings", "设置页 Loaded 完成。");
            }
            catch (Exception error)
            {
                _app.ReportRuntimeFailure("设置页加载过程中发生错误。", error);
                if (IsLoaded) ShowError("页面部分信息加载失败，其他设置仍可使用。", "设置页加载提示", notify: false);
            }
        }

        private void UpdateHeaderTime()
        {
            if (HeaderTimeText is not null)
                HeaderTimeText.Text = "· " + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
        }

        private void ShowSavedSettings(bool refreshTools = true)
        {
            UpdateHeaderTime();
            _updating = true;
            try
            {
                var saved = _settings.Snapshot;
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    saved.ThemeMode = _settings.Snapshot.ThemeMode;
                    saved.CustomAccentColor = _settings.Snapshot.CustomAccentColor;
                    saved.FollowAccentColor = false;
                    saved.Startup = new StartupOptions { StartWithWindows = false, StartMinimized = false, MinimizeToTrayOnClose = false };
                    saved.Tools = new ToolOptions { FfmpegPath = string.Empty, FfprobePath = string.Empty };
                    saved.Updates = new UpdateOptions { AutoCheckUpdates = false, Channel = "Stable", SkippedVersion = string.Empty };
                    saved.OnnxModelPath = string.Empty;
                    saved.Workspace = new WorkspaceOptions
                    {
                        DraftRoot = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Drafts"),
                        IngestDestinationRoot = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "CardDestination"),
                        LastSelectedDraft = string.Empty, LutPath = string.Empty, ReferencePath = string.Empty
                    };
                    saved.Resolve = new ResolveOptions { DraftRoot = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "Drafts"),
                        OutputDirectory = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "TimelineOutput"), OpenOutputAfterConvert = false };
                    saved.Sorter.LastRoot = Path.Combine(global::MediaTools.Core.AppPaths.TestRoot, "SorterInput");
                    saved.Sorter.LastManifestPath = string.Empty;
                    saved.Sorter.DeleteOriginalsAfterVerify = false;
                    saved.SorterOpenOutputFolder = false;
                    saved.IngestOpenOutputFolder = false;
                    saved.IngestCopyXml = false;
                    saved.IngestCopyAndSort = false;
                }
                SyncThemeSelection(saved.ThemeMode);
                StartWithWindowsToggle.IsOn = saved.Startup.StartWithWindows;
                StartWithWindowsToggle.IsEnabled = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
                StartMinimizedToggle.IsOn = saved.Startup.StartMinimized;
                CloseToTrayToggle.IsOn = saved.Startup.MinimizeToTrayOnClose;
                StartMinimizedToggle.IsEnabled = CloseToTrayToggle.IsEnabled = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
                AutoUpdateToggle.IsOn = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled && saved.Updates.AutoCheckUpdates;
                AutoUpdateToggle.IsEnabled = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
                StableChannel.IsChecked = saved.Updates.Channel != "Prerelease";
                PrereleaseChannel.IsChecked = !StableChannel.IsChecked;
                StableChannel.IsEnabled = PrereleaseChannel.IsEnabled = !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    DependencyStatus.Text = "隔离测试期间已停用工具探测";
                    FfmpegPathText.Text = FfprobePathText.Text = OnnxModelPathBox.Text = string.Empty;
                }
                else if (refreshTools) RenderToolCards();
                ShowAccentSettings(saved);
                SyncUiFontSelection(saved.UiFontFamily);
                ShowWorkspaceOverview(saved);
                RefreshBackupSection();
            }
            finally { _updating = false; }
        }

        private void ShowWorkspaceOverview(WinUiSettings saved)
        {
            if (WorkspaceIngestPathText is null) return;
            bool isolated = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            void BindRow(TextBlock text, Button reselectBtn, Button openBtn, Button clearBtn, string path, string fallback)
            {
                bool has = !string.IsNullOrWhiteSpace(path);
                bool exists = has && Directory.Exists(path);
                bool invalid = has && !exists;
                text.Text = !has ? fallback : invalid ? path + "（路径已失效，请重选）" : path;
                text.Foreground = StudioMotion.Brush(text, invalid ? "StudioErrorBrush" : "StudioTextSecondaryBrush");
                ToolTipService.SetToolTip(text, text.Text);
                reselectBtn.IsEnabled = !isolated && _settings.CanSave;
                openBtn.IsEnabled = !isolated && exists;
                clearBtn.IsEnabled = !isolated && _settings.CanSave && has;
            }
            BindRow(WorkspaceIngestPathText, ReselectWorkspaceIngestButton, OpenWorkspaceIngestButton, ClearWorkspaceIngestButton,
                saved.Workspace.IngestDestinationRoot, "未自定义（按默认收卡根目录）");
            BindRow(WorkspaceDraftPathText, ReselectWorkspaceDraftButton, OpenWorkspaceDraftButton, ClearWorkspaceDraftButton,
                saved.Workspace.DraftRoot, "尚未记忆剪映草稿目录");
            BindRow(WorkspaceLutPathText, ReselectWorkspaceLutButton, OpenWorkspaceLutButton, ClearWorkspaceLutButton,
                saved.Workspace.LutFolder, "尚未导入 LUT 文件夹库");
            BindRow(WorkspaceSorterPathText, ReselectWorkspaceSorterButton, OpenWorkspaceSorterButton, ClearWorkspaceSorterButton,
                saved.Sorter.LastRoot, "尚未记忆素材整理目录");
        }

        private async void OnReselectWorkspacePath(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || !_settings.CanSave || sender is not Button { Tag: string key }) return;
            try
            {
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                var folder = await picker.PickSingleFolderAsync();
                if (folder is null) return;
                bool ok = SaveSettings(candidate =>
                {
                    switch (key)
                    {
                        case "ingest": candidate.Workspace.IngestDestinationRoot = folder.Path; break;
                        case "draft": candidate.Workspace.DraftRoot = folder.Path; break;
                        case "lut": candidate.Workspace.LutFolder = folder.Path; break;
                        case "sorter": candidate.Sorter.LastRoot = folder.Path; break;
                    }
                });
                if (ok)
                {
                    RefreshBackupSection();
                    Shell?.ShowToast("已更新该工作区路径", ToastSeverity.Success);
                }
            }
            catch (Exception error)
            {
                ShowError("选择文件夹失败：" + error.Message, "未能更新路径");
            }
        }

        private void OnOpenWorkspacePath(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || sender is not Button { Tag: string key }) return;
            var saved = _settings.Snapshot;
            string path = key switch
            {
                "ingest" => saved.Workspace.IngestDestinationRoot,
                "draft" => saved.Workspace.DraftRoot,
                "lut" => saved.Workspace.LutFolder,
                "sorter" => saved.Sorter.LastRoot,
                _ => string.Empty
            };
            if (string.IsNullOrWhiteSpace(path)) return;
            try { OpenPath(path); }
            catch (Exception error) { ShowLaunchError(error); }
        }

        private void OnClearWorkspacePath(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || !_settings.CanSave || sender is not Button { Tag: string key }) return;
            bool ok = SaveSettings(candidate =>
            {
                switch (key)
                {
                    case "ingest": candidate.Workspace.IngestDestinationRoot = string.Empty; break;
                    case "draft": candidate.Workspace.DraftRoot = string.Empty; candidate.Workspace.LastSelectedDraft = string.Empty; break;
                    case "lut": candidate.Workspace.LutFolder = string.Empty; break;
                    case "sorter": candidate.Sorter.LastRoot = string.Empty; break;
                }
            });
            if (ok) Shell?.ShowToast("已清除该工作区路径记忆");
        }

        private void OnOpenShortcutsFromSettings(object sender, RoutedEventArgs args) => Shell?.OpenShortcuts();

        private async Task InitializeUiFontPickerAsync()
        {
            if (_fontsLoaded)
            {
                SyncUiFontSelection(_settings.Snapshot.UiFontFamily);
                return;
            }
            _updatingFontControls = true;
            UiFontComboBox.IsEnabled = false;
            try
            {
                IReadOnlyList<UiFontOption> installed = await Task.Run(UiFontCatalog.EnumerateSystemFonts);
                var items = new List<UiFontOption>(installed.Count + 1)
                {
                    new(UiFontCatalog.DefaultFontId, UiFontCatalog.DefaultDisplayName, Array.Empty<int>())
                };
                items.AddRange(installed);
                _uiFonts = items;
                UiFontComboBox.ItemsSource = _uiFonts;
                _fontsLoaded = true;
                SyncUiFontSelection(_settings.Snapshot.UiFontFamily);
            }
            catch (Exception error)
            {
                _app.ReportRuntimeFailure("读取系统已安装字体失败。", error);
                UiFontStatus.Text = "字体列表暂不可用：" + error.Message;
            }
            finally
            {
                _updatingFontControls = false;
                UiFontComboBox.IsEnabled = _settings.CanSave;
            }
        }

        private void SyncUiFontSelection(string savedFontFamily)
        {
            if (UiFontComboBox is null || UiFontStatus is null) return;
            bool wasUpdating = _updatingFontControls;
            _updatingFontControls = true;
            try
            {
                string saved = UiFontCatalog.NormalizeFontFamily(savedFontFamily);
                if (_fontsLoaded && _uiFonts.Count > 0)
                {
                    UiFontOption? match = saved.Length == 0
                        ? _uiFonts[0]
                        : UiFontCatalog.FindFamily(_uiFonts, saved);
                    if (match is not null)
                    {
                        UiFontComboBox.SelectedItem = match;
                    }
                    else
                    {
                        UiFontComboBox.SelectedItem = _uiFonts[0];
                    }
                }
                UpdateUiFontStatus(saved);
            }
            finally { _updatingFontControls = wasUpdating; }
        }

        private void UpdateUiFontStatus(string savedFontFamily)
        {
            string active = UiFontRuntime.ActiveFontFamily;
            string saved = UiFontCatalog.NormalizeFontFamily(savedFontFamily);
            string activeLabel = UiFontRuntime.HasCustomFont && UiFontRuntime.ActiveFontOption is not null
                ? $"{UiFontRuntime.ActiveFontOption.DisplayName} · {UiFontCatalog.FormatWeightSummary(UiFontRuntime.ActiveFontOption)}"
                : UiFontCatalog.DefaultDisplayName;
            if (!string.Equals(active, saved, StringComparison.OrdinalIgnoreCase))
            {
                UiFontOption? pendingOpt = saved.Length == 0 ? null : UiFontCatalog.FindFamily(_uiFonts, saved);
                string pendingName = saved.Length == 0 ? UiFontCatalog.DefaultDisplayName : (pendingOpt?.DisplayName ?? saved);
                string pendingWeights = pendingOpt is null ? string.Empty : $"（{UiFontCatalog.FormatWeightSummary(pendingOpt)}）";
                UiFontStatus.Text = $"当前：{activeLabel} · 下次启动生效：{pendingName}{pendingWeights}";
            }
            else
            {
                UiFontStatus.Text = $"当前：{activeLabel}";
            }
        }

        private async void OnUiFontSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_updating || _updatingFontControls || _fontDialogOpen || !_fontsLoaded || !_settings.CanSave) return;
            if (UiFontComboBox.SelectedItem is not UiFontOption selected) return;
            string target = UiFontCatalog.NormalizeFontFamily(selected.FamilyName);
            string previousSaved = UiFontCatalog.NormalizeFontFamily(_settings.Snapshot.UiFontFamily);
            if (string.Equals(target, previousSaved, StringComparison.OrdinalIgnoreCase)) return;

            bool savedOk = SaveSettings(candidate => candidate.UiFontFamily = target, immediate: true);
            if (!savedOk)
            {
                SyncUiFontSelection(previousSaved);
                return;
            }
            UpdateUiFontStatus(target);

            // 若所选字体与当前运行字体完全一致（例如改回系统默认后未重启），无需再弹重启确认框。
            if (string.Equals(target, UiFontRuntime.ActiveFontFamily, StringComparison.OrdinalIgnoreCase))
            {
                Shell?.ShowToast("已恢复当前界面字体设置");
                return;
            }

            await PromptRestartForFontAsync(selected);
        }

        private async Task PromptRestartForFontAsync(UiFontOption selected)
        {
            if (_fontDialogOpen || XamlRoot is null) return;
            _fontDialogOpen = true;
            try
            {
                string weightLine = selected.IsDefault
                    ? "将恢复使用 Windows 系统默认字体与字重。"
                    : UiFontCatalog.FormatWeightSummary(selected);
                string dialogStamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
                string dialogVersion = StudioVersionLabel.Compact(StudioUpdateCoordinator.CurrentVersion);
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = ActualTheme,
                    Title = "重启以应用界面字体",
                    Content = new TextBlock
                    {
                        Text = $"已选择：{selected.DisplayName}\n{weightLine}\n\n选择“确认重启”将保存设置并重启应用，立即生效；选择“稍后重启”将保持当前界面不变，下次启动时加载。\n\nMediaTools {dialogVersion} · {dialogStamp}",
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 380
                    },
                    PrimaryButtonText = "确认重启",
                    SecondaryButtonText = "稍后重启",
                    PrimaryButtonStyle = (Style)Application.Current.Resources["StudioPrimaryButtonStyle"],
                    DefaultButton = ContentDialogButton.Primary
                };
                ContentDialogResult result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    if (Shell is { } shell)
                        await shell.RequestRestartAsync();
                }
                else
                {
                    Shell?.ShowToast("字体设置已保存，将在下次启动时生效");
                }
            }
            catch (Exception error)
            {
                _app.ReportRuntimeFailure("显示字体重启确认框失败，设置已保存；请稍后手动重启。", error);
                Shell?.ShowToast("字体设置已保存，将在下次启动时生效");
            }
            finally
            {
                _fontDialogOpen = false;
            }
        }

        internal void SyncThemeSelection(string mode)
        {
            bool wasUpdating = _updating;
            _updating = true;
            try { ThemeSelector.SelectedIndex = mode == "Light" ? 1 : mode == "Dark" ? 2 : 0; }
            finally { _updating = wasUpdating; }
        }

        private void OnThemeChanged(object sender, SelectionChangedEventArgs args)
        {
            if (ThemeSelector.SelectedIndex < 0) return;
            SaveSettings(candidate => candidate.ThemeMode = ThemeSelector.SelectedIndex == 1 ? "Light"
                : ThemeSelector.SelectedIndex == 2 ? "Dark" : "System", appearance: true);
        }

        private void OnAccentFollowToggled(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled || _updating || !_settings.CanSave) return;
            SaveSettings(candidate => candidate.FollowAccentColor = AccentFollowToggle.IsOn, appearance: true);
        }

        private void OnGpuAccelerationToggled(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowSavedSettings(); return; }
            if (_updating || !_settings.CanSave) return;
            if (SaveSettings(candidate => candidate.GpuAccelerationEnabled = GpuAccelerationToggle.IsOn))
                _ = ProbeGpuAccelerationAsync();
        }

        private void OnOnnxModelPathLostFocus(object sender, RoutedEventArgs args) => SaveOnnxModelPath();

        private void OnOnnxModelPathKeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { args.Handled = true; OnnxModelPathBox.Text = string.Empty; return; }
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            SaveOnnxModelPath();
        }

        private void SaveOnnxModelPath()
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                OnnxModelPathBox.Text = string.Empty;
                return;
            }
            if (_updating || !_settings.CanSave) return;
            string path = OnnxModelPathBox.Text.Trim();
            if (path == _settings.Snapshot.OnnxModelPath) return;
            if (path.Length > 0 && (!Path.IsPathFullyQualified(path) || !File.Exists(path)
                || !Path.GetExtension(path).Equals(".onnx", StringComparison.OrdinalIgnoreCase)))
            {
                OnnxModelPathBox.Text = _settings.Snapshot.OnnxModelPath;
                ShowError("模型路径无效，请选择现有的 .onnx 文件。", "方向识别模型未保存");
                return;
            }
            if (SaveSettings(candidate => candidate.OnnxModelPath = path))
                _ = ProbeGpuAccelerationAsync();
        }

        private async void OnChooseOnnxModel(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            if (_choosingTool) return;
            _choosingTool = true;
            try
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                picker.FileTypeFilter.Add(".onnx");
                var file = await picker.PickSingleFileAsync();
                if (file is not null && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    OnnxModelPathBox.Text = file.Path;
                    SaveOnnxModelPath();
                }
            }
            catch (Exception error) { ShowError(error.Message, "选择模型失败"); }
            finally { _choosingTool = false; }
        }

        private void OnStartMinimizedToggled(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowSavedSettings(); return; }
            SaveSettings(candidate => candidate.Startup.StartMinimized = StartMinimizedToggle.IsOn);
        }

        private void OnCloseToTrayToggled(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) { ShowSavedSettings(); return; }
            SaveSettings(candidate => candidate.Startup.MinimizeToTrayOnClose = CloseToTrayToggle.IsOn);
        }

        private async void OnStartWithWindowsToggled(object sender, RoutedEventArgs args)
        {
            if (_updating || _changingStartup || !_settings.CanSave) return;
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
            {
                ShowSavedSettings();
                StartWithWindowsToggle.IsEnabled = false;
                ShowError("自动化隔离期间禁止修改系统开机启动。", "隔离保护");
                return;
            }
            bool enabled = StartWithWindowsToggle.IsOn;
            _changingStartup = true;
            SettingsEditor.IsEnabled = false;
            try
            {
                if (enabled && _settings.Snapshot.LegacyMigration is { StartupHandoffPending: true })
                {
                    var confirm = new ContentDialog
                    {
                        XamlRoot = XamlRoot, Title = "接管旧版开机启动？",
                        Content = "将停用旧版自启并启用 Studio，避免两个版本一起启动。",
                        PrimaryButtonText = "接管", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
                    };
                    if (await confirm.ShowAsync() == ContentDialogResult.Primary) await LegacyStartupHandoff.CompleteAsync(_settings);
                    ShowSavedSettings();
                    return;
                }
                // 先落盘设置，确保自启任务异常绝不会导致“整页未保存”。
                if (!SaveSettings(candidate => candidate.Startup.StartWithWindows = enabled, immediate: true))
                    return;
                StartupRegistration registration = new();
                try
                {
                    await Task.Run(() => registration.SetEnabled(enabled));
                    Shell?.ShowToast(enabled ? "设置已保存，开机自启已启用" : "设置已保存，开机自启已关闭");
                }
                catch (Exception error)
                {
                    _app.ReportRuntimeFailure($"开机自启任务配置失败（任务：{registration.TaskName}，路径：{registration.Executable}）。", error);
                    string detail = global::MediaTools.Core.AppPaths.FormatStorageError(
                        $"设置已保存，但开机自启任务配置（任务：{registration.TaskName}）",
                        registration.Executable, error);
                    ShowError(detail + " 当前其他设置已正常保存，无需手动打开任务计划程序。", "自启任务提示");
                }
            }
            finally
            {
                _changingStartup = false;
                SettingsEditor.IsEnabled = _settings.CanSave && !global::MediaTools.Core.AppPaths.IsTestIsolationEnabled;
            }
        }

        private bool SaveSettings(Action<WinUiSettings> change, bool appearance = false, bool immediate = false, bool refreshTools = false)
        {
            // 初始化/恢复快照触发的事件不能反向覆盖其他段。
            if (_updating || !_settings.CanSave) return false;
            var candidate = _settings.Snapshot;
            change(candidate);
            try
            {
                if (immediate) _settings.Save(candidate);
                else _settings.SaveDeferred(candidate);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or JsonException or InvalidOperationException or NotSupportedException)
            {
                if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                    _app.ReportRuntimeFailure("更改未保存，已恢复上次设置。", error);
                // 不在 RadioButtons 的 SelectionChanged 内同步改回 SelectedIndex；
                // 控件内部还未完成选择，重入会留下旧索引与新按钮不一致。
                // 等本次选择完成后，再统一回放已保存快照。
                DispatcherQueue.TryEnqueue(() => ShowSavedSettings());
                string message = global::MediaTools.Core.AppPaths.FormatStorageError("保存设置", _settings.FilePath, error);
                ShowError(message + " 已恢复上次保存的设置。");
                return false;
            }
            if (appearance)
            {
                try { _app.ApplyTheme(); }
                catch (Exception error)
                {
                    if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                        _app.ReportRuntimeFailure("外观已保存但应用失败，请重启后重试。", error);
                    ShowSavedSettings();
                    ShowError("外观已保存，但当前窗口应用失败。请重启后重试。" + $"（0x{error.HResult:X8}）", "外观应用失败");
                    return true;
                }
            }
            ShowSavedSettings(refreshTools);
            SettingsFeedback.IsOpen = false;
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                ToolTipService.SetToolTip(SettingsLocation, "隔离设置只保存在本轮 TestRoot 中。");
            else if (refreshTools) RenderToolCards();
            return true;
        }

        private void ShowTools(ToolOptions tools)
        {
            // 只查路径，不启动用户选择的程序。定位沿用转换页/旧版的共用实现。
            ShowTool(tools.FfprobePath, ToolLocator.LocateFfprobe(tools, probeVersion: false), FfprobeStatus, FfprobePathText);
            ShowTool(tools.FfmpegPath, ToolLocator.LocateFfmpeg(tools, probeVersion: false), FfmpegStatus, FfmpegPathText);
        }

        private static void ShowTool(string configured, ToolStatus found, TextBlock status, TextBlock path)
        {
            status.Text = found.Found ? "● OK" : "● 缺依赖";
            status.Foreground = StudioMotion.Brush(status, found.Found ? "StudioSuccessBrush" : "StudioWarningBrush");
            ToolTipService.SetToolTip(status, found.Found ? "已定位可执行文件" : found.Impact);
            path.Text = found.Found ? found.Path : string.IsNullOrWhiteSpace(configured) ? "自动探测：未找到可执行文件" : configured;
            if (found.Found && !string.IsNullOrWhiteSpace(configured)
                && !string.Equals(configured, found.Path, StringComparison.OrdinalIgnoreCase))
                path.Text = "指定路径不可用：" + configured + Environment.NewLine + "当前自动检测：" + found.Path;
            ToolTipService.SetToolTip(path, path.Text);
        }

        private async void OnChooseTool(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            if (_choosingTool || !_settings.CanSave || sender is not Button button || button.Tag is not string tool) return;
            _choosingTool = true;
            button.IsEnabled = false;
            try
            {
                var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId);
                picker.FileTypeFilter.Add(".exe");
                var file = await picker.PickSingleFileAsync();
                if (file is not null) SaveToolPath(tool, file.Path);
            }
            catch (Exception error)
            {
                _app.ReportRuntimeFailure("选择工具文件失败。", error);
                ShowError("选择工具文件失败，请重试。" + $"（0x{error.HResult:X8}）", "无法选择文件");
            }
            finally { _choosingTool = false; button.IsEnabled = true; }
        }

        private void OnResetTool(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            if (sender is Button button && button.Tag is string tool) SaveToolPath(tool, string.Empty);
        }

        private void SaveToolPath(string tool, string path) => SaveSettings(candidate =>
        {
            if (tool == "ffprobe") candidate.Tools.FfprobePath = path;
            else if (tool == "ffmpeg") candidate.Tools.FfmpegPath = path;
        }, refreshTools: true);

        private void OnOpenLogsFolder(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            try
            {
                Directory.CreateDirectory(_app.LogDirectory);
                OpenPath(_app.LogDirectory);
            }
            catch (Exception error) { ShowLaunchError(error); }
        }

        private void OnOpenSettingsFile(object sender, RoutedEventArgs args)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled) return;
            if (_settings.FilePath is not string file || !File.Exists(file))
            {
                ShowError("设置文件尚未生成。首次成功更改设置后即可打开；原文件没有被创建或覆盖。", "设置文件不存在");
                return;
            }
            try { OpenPath(file); }
            catch (Exception error) { ShowLaunchError(error); }
        }

        // 统一走 explorer.exe（UseShellExecute=false）：本进程里 UseShellExecute=true 的 ShellExecuteEx
        // 路径会抛 InvalidOperationException(0x80131509)，跟"路径不存在/权限不足"完全无关。
        private static void OpenPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("目标路径为空。", nameof(path));
            if (Directory.Exists(path)) { LaunchExplorer(path, select: false); return; }
            if (File.Exists(path)) { LaunchExplorer(path, select: true); return; }
            throw new FileNotFoundException("目标路径不存在：" + path, path);
        }

        private static void LaunchExplorer(string path, bool select)
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = false
            };
            start.ArgumentList.Add(select ? "/select," + path : path);
            if (Process.Start(start) is { } process) process.Dispose();
            else throw new InvalidOperationException("系统未能启动资源管理器。");
        }

        private void ShowLaunchError(Exception error)
        {
            // 按异常类型给准确方向，不再一律让用户"查路径和权限"。
            string advice = error switch
            {
                FileNotFoundException or DirectoryNotFoundException => "目标不存在，请先确认文件或目录已生成后重试。",
                System.ComponentModel.Win32Exception win32 => $"系统拒绝打开（Windows 错误 {win32.NativeErrorCode}），请检查路径是否存在及目录权限。",
                _ => "系统未能启动资源管理器，请重试。"
            };
            _app.ReportRuntimeFailure("打开文件或目录失败。", error);
            ShowError(advice + $"（0x{error.HResult:X8}）", "无法打开");
        }

        private void ShowError(string message, string title = "设置未保存", bool notify = true)
        {
            SettingsFeedback.Title = title;
            SettingsFeedback.Message = message;
            SettingsFeedback.IsOpen = true;
            if (notify) Shell?.ShowToast(title + "：" + message, ToastSeverity.Error);
        }
    }
}
