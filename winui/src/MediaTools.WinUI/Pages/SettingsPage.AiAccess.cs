#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.WinUI.Mcp;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Foundation;

namespace MediaTools.WinUI.Pages;

public sealed partial class SettingsPage
{
    private readonly DispatcherTimer _aiStatusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private string? _pendingJumpSection;
    private long _programmaticScrollUntilTick;
    private string _activeSectionKey = SettingsSectionNavSupport.KeyAppearance;

    private void InitializeAiAccessAndNav()
    {
        _aiStatusTimer.Tick += (_, _) => UpdateAiAccessStatusBadge();
        SetActiveJumpButton(SettingsSectionNavSupport.KeyAppearance);
    }

    private void StartAiAccessPolling()
    {
        UpdateAiAccessStatusBadge();
        if (!AppPaths.IsTestIsolationEnabled && !_aiStatusTimer.IsEnabled)
            _aiStatusTimer.Start();
    }

    private void StopAiAccessPolling()
    {
        if (_aiStatusTimer.IsEnabled)
            _aiStatusTimer.Stop();
    }

    private string ResolveSettingsConfigDirectory()
    {
        if (_settings.FilePath is string path && !string.IsNullOrWhiteSpace(path))
            return Path.GetDirectoryName(path) ?? AppPaths.AppFolder;
        return AppPaths.AppFolder;
    }

    private void RefreshAiAccessSection()
    {
        if (AiAccessToggle is null || AiMcpCommandPreview is null) return;
        WinUiSettings saved = _settings.Snapshot;
        AiAccessToggle.IsOn = saved.AiAccess.Enabled;
        AiAccessToggle.IsEnabled = _settings.CanSave;
        string exePath = McpSkillGuide.ResolveExecutablePath();
        AiMcpCommandPreview.Text = $"\"{exePath}\" --mcp";
        UpdateAiAccessStatusBadge();
    }

    private void UpdateAiAccessStatusBadge()
    {
        if (AiAccessStatusText is null || AiAccessStatusBadge is null) return;
        bool enabled = _settings.Snapshot.AiAccess.Enabled;
        if (!enabled)
        {
            AiAccessStatusText.Text = "已关闭";
            AiAccessStatusText.Foreground = StudioMotion.Brush(AiAccessStatusText, "StudioTextSecondaryBrush");
            AiAccessStatusBadge.Background = StudioMotion.Brush(AiAccessStatusBadge, "StudioSurfaceInsetBrush");
            AiAccessStatusBadge.BorderBrush = StudioMotion.Brush(AiAccessStatusBadge, "StudioBorderBrush");
            return;
        }

        McpConnectionState state = AppPaths.IsTestIsolationEnabled
            ? new McpConnectionState(false, null, string.Empty, null)
            : McpPresenceTracker.ReadState(ResolveSettingsConfigDirectory());

        if (state.IsConnected)
        {
            AiAccessStatusText.Text = string.IsNullOrWhiteSpace(state.ClientName)
                ? "已连接"
                : $"已连接 · {state.ClientName}";
            AiAccessStatusText.Foreground = StudioMotion.Brush(AiAccessStatusText, "StudioSuccessBrush");
            AiAccessStatusBadge.Background = StudioMotion.Brush(AiAccessStatusBadge, "StudioSuccessSubtleBrush");
            AiAccessStatusBadge.BorderBrush = StudioMotion.Brush(AiAccessStatusBadge, "StudioSuccessBorderBrush");
        }
        else
        {
            AiAccessStatusText.Text = "已开启 · 等待连接";
            AiAccessStatusText.Foreground = StudioMotion.Brush(AiAccessStatusText, "StudioAccentBrush");
            AiAccessStatusBadge.Background = StudioMotion.Brush(AiAccessStatusBadge, "StudioAccentSubtleBrush");
            AiAccessStatusBadge.BorderBrush = StudioMotion.Brush(AiAccessStatusBadge, "StudioAccentBorderBrush");
        }
    }

    private void OnAiAccessToggled(object sender, RoutedEventArgs args)
    {
        if (_updating || !_settings.CanSave || AiAccessToggle is null) return;
        bool enabled = AiAccessToggle.IsOn;
        if (SaveSettings(candidate => candidate.AiAccess.Enabled = enabled, immediate: true))
        {
            UpdateAiAccessStatusBadge();
            Shell?.ShowToast(enabled ? "已允许 AI 客户端通过 MCP 访问" : "已关闭 AI 客户端访问",
                enabled ? ToastSeverity.Success : ToastSeverity.Info);
        }
    }

    private void OnCopyAiSetupPrompt(object sender, RoutedEventArgs args)
    {
        string text = McpSkillGuide.BuildAiSetupPrompt(McpSkillGuide.ResolveExecutablePath());
        CopyTextToClipboard(text, "已复制给 AI 的配置指令（含本机程序路径与 --mcp）");
    }

    private void OnCopyMcpJsonConfig(object sender, RoutedEventArgs args)
    {
        string text = McpSkillGuide.BuildMcpJsonConfig(McpSkillGuide.ResolveExecutablePath());
        CopyTextToClipboard(text, "已复制 MCP 客户端 JSON 配置（含本机路径，分享前先脱敏）");
    }

    private void OnCopyMcpCliCommand(object sender, RoutedEventArgs args)
    {
        string text = McpSkillGuide.BuildCliRegisterCommands(McpSkillGuide.ResolveExecutablePath());
        CopyTextToClipboard(text, "已复制 Claude Code 与 Codex 两条 MCP 注册命令");
    }

    private void OnCopySkillManual(object sender, RoutedEventArgs args)
    {
        string markdown = McpSkillGuide.BuildSkillMarkdown(
            McpSkillGuide.ResolveExecutablePath(),
            StudioUpdateCoordinator.CurrentVersion);
        CopyTextToClipboard(markdown, "已复制 SKILL.md 全文（内含本机路径，分享前先脱敏）");
    }

    private async void OnExportSkillManual(object sender, RoutedEventArgs args)
    {
        if (XamlRoot is null) return;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedFileName = "MediaTools-SKILL.md",
                DefaultFileExtension = ".md"
            };
            picker.FileTypeChoices.Add("Markdown 技能说明书", new List<string> { ".md" });
            var picked = await picker.PickSaveFileAsync();
            if (picked is null || string.IsNullOrWhiteSpace(picked.Path)) return;

            string markdown = McpSkillGuide.BuildSkillMarkdown(
                McpSkillGuide.ResolveExecutablePath(),
                StudioUpdateCoordinator.CurrentVersion);
            await File.WriteAllTextAsync(picked.Path, markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Shell?.ShowToast("已导出 SKILL.md（含本机路径，分享前请先脱敏）：" + Path.GetFileName(picked.Path), ToastSeverity.Success);
        }
        catch (Exception error)
        {
            ShowError("导出 AI 技能说明书失败：" + error.Message, "导出失败");
        }
    }

    private void CopyTextToClipboard(string content, string toastMessage)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(content);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            Shell?.ShowToast(toastMessage, ToastSeverity.Success);
        }
        catch (Exception error)
        {
            ShowError("写入剪贴板失败：" + error.Message, "复制失败");
        }
    }

    // ─────────────────────────── 左侧快捷跳转导航 ───────────────────────────

    private (string Key, ToggleButton Button, FrameworkElement Anchor)[] GetSectionNavEntries() => new[]
    {
        (SettingsSectionNavSupport.KeyAppearance, SettingsJumpAppearance, (FrameworkElement)AppearanceHeader),
        (SettingsSectionNavSupport.KeyTools, SettingsJumpTools, (FrameworkElement)ToolsHeader),
        (SettingsSectionNavSupport.KeyUpdate, SettingsJumpUpdate, (FrameworkElement)UpdateHeader),
        (SettingsSectionNavSupport.KeyWorkspace, SettingsJumpWorkspace, (FrameworkElement)WorkspaceHeader),
        (SettingsSectionNavSupport.KeyBackup, SettingsJumpBackup, (FrameworkElement)BackupHeader),
        (SettingsSectionNavSupport.KeyAiAccess, SettingsJumpAiAccess, (FrameworkElement)AiAccessHeader),
        (SettingsSectionNavSupport.KeyAbout, SettingsJumpAbout, (FrameworkElement)AboutHeader)
    };

    private void UpdateSettingsNavRailLayout()
    {
        if (SettingsNavRail is null) return;
        bool showRail = ActualWidth >= 840;
        SettingsNavRail.Visibility = showRail ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSectionJumpClick(object sender, RoutedEventArgs args)
    {
        if (sender is not ToggleButton { Tag: string key }) return;
        JumpToSection(key, disableAnimation: false);
    }

    private void JumpToSection(string sectionKey, bool disableAnimation)
    {
        if (SettingsScroll is null || PageContent is null) return;
        var entries = GetSectionNavEntries();
        FrameworkElement? anchor = null;
        foreach (var entry in entries)
        {
            if (string.Equals(entry.Key, sectionKey, StringComparison.OrdinalIgnoreCase))
            {
                anchor = entry.Anchor;
                break;
            }
        }
        if (anchor is null) return;

        try
        {
            Point offset = anchor.TransformToVisual(PageContent).TransformPoint(new Point(0, 0));
            double targetY = Math.Max(0, offset.Y - 12);
            _programmaticScrollUntilTick = Environment.TickCount64 + (disableAnimation ? 400 : 650);
            SetActiveJumpButton(sectionKey);
            SettingsScroll.ChangeView(null, targetY, null, disableAnimation);
        }
        catch
        {
            anchor.StartBringIntoView();
            SetActiveJumpButton(sectionKey);
        }
    }

    private void OnSettingsScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
    {
        if (Environment.TickCount64 < _programmaticScrollUntilTick) return;
        UpdateActiveSectionHighlight();
    }

    private void UpdateActiveSectionHighlight()
    {
        if (!IsLoaded || SettingsScroll is null || PageContent is null) return;
        var entries = GetSectionNavEntries();
        var tops = new double[entries.Length];
        try
        {
            for (int i = 0; i < entries.Length; i++)
                tops[i] = entries[i].Anchor.TransformToVisual(PageContent).TransformPoint(new Point(0, 0)).Y;
        }
        catch
        {
            return;
        }

        int activeIdx = SettingsSectionNavSupport.ResolveActiveSectionIndex(
            SettingsScroll.VerticalOffset,
            SettingsScroll.ScrollableHeight,
            tops);

        if (activeIdx >= 0 && activeIdx < entries.Length)
            SetActiveJumpButton(entries[activeIdx].Key);
    }

    private void SetActiveJumpButton(string key)
    {
        if (SettingsJumpAppearance is null) return;
        bool alreadySynced = string.Equals(_activeSectionKey, key, StringComparison.OrdinalIgnoreCase);
        _activeSectionKey = key;
        foreach (var entry in GetSectionNavEntries())
        {
            bool shouldCheck = string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase);
            if (!alreadySynced || entry.Button.IsChecked != shouldCheck)
                entry.Button.IsChecked = shouldCheck;
        }
    }
}
