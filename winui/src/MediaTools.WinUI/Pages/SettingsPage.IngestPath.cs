#nullable enable

using System;
using System.IO;
using MediaTools.Core;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Ingest;
using MediaTools.WinUI.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MediaTools.WinUI.Pages;

public sealed partial class SettingsPage
{
    private void MoveUpdateSectionToTop()
    {
        if (UpdateSection is null || UpdateTopHost is null) return;
        if (UpdateSection.Parent is StackPanel oldParent) oldParent.Children.Remove(UpdateSection);
        UpdateTopHost.Children.Add(UpdateSection);
    }

    private void ShowIngestPathSettings(WinUiSettings saved)
    {
        if (IngestTemplateBox is null) return;
        bool enabled = !AppPaths.IsTestIsolationEnabled && _settings.CanSave;
        _updatingIngestTemplate = true;
        try
        {
            IngestTemplateBox.Text = IngestPathTemplate.NormalizeTemplate(saved.Workspace.IngestPathTemplate);
            HorizontalFolderBox.Text = SortBatchNaming.NormalizeFolderName(saved.Sorter.HorizontalFolderName,
                SortBatchNaming.DefaultHorizontalFolderName);
            VerticalFolderBox.Text = SortBatchNaming.NormalizeFolderName(saved.Sorter.VerticalFolderName,
                SortBatchNaming.DefaultVerticalFolderName);
            IngestTemplateBox.IsEnabled = HorizontalFolderBox.IsEnabled = VerticalFolderBox.IsEnabled = enabled;
        }
        finally { _updatingIngestTemplate = false; }
        ValidateIngestPathInputs(ReadIngestPreviewRoot(), persist: false);
    }

    private string ReadIngestPreviewRoot()
    {
        if (AppPaths.IsTestIsolationEnabled) return Path.Combine(AppPaths.TestRoot, "CardDestination");
        string configured = _settings.Snapshot.Workspace.IngestDestinationRoot;
        return string.IsNullOrWhiteSpace(configured) ? CardIngestService.DefaultDestinationRoot : configured;
    }

    private void OnIngestTemplateChanged(object sender, TextChangedEventArgs args)
    {
        if (_updating || _updatingIngestTemplate) return;
        ValidateIngestPathInputs(ReadIngestPreviewRoot(), persist: true);
    }

    private void OnIngestTemplateLostFocus(object sender, RoutedEventArgs args)
    {
        if (_updating || _updatingIngestTemplate) return;
        if (ValidateIngestPathInputs(ReadIngestPreviewRoot(), persist: true))
        {
            _updatingIngestTemplate = true;
            try { IngestTemplateBox.Text = IngestPathTemplate.NormalizeTemplate(IngestTemplateBox.Text); }
            finally { _updatingIngestTemplate = false; }
        }
    }

    private void OnFolderNameChanged(object sender, TextChangedEventArgs args)
    {
        if (_updating || _updatingIngestTemplate) return;
        ValidateIngestPathInputs(ReadIngestPreviewRoot(), persist: true);
    }

    private void OnFolderNameLostFocus(object sender, RoutedEventArgs args)
    {
        if (_updating || _updatingIngestTemplate) return;
        if (!ValidateIngestPathInputs(ReadIngestPreviewRoot(), persist: true)) return;
        _updatingIngestTemplate = true;
        try
        {
            if (SortBatchNaming.TryNormalizeFolderName(HorizontalFolderBox.Text, out string horizontal, out _))
                HorizontalFolderBox.Text = horizontal;
            if (SortBatchNaming.TryNormalizeFolderName(VerticalFolderBox.Text, out string vertical, out _))
                VerticalFolderBox.Text = vertical;
        }
        finally { _updatingIngestTemplate = false; }
    }

    private bool ValidateIngestPathInputs(string root, bool persist)
    {
        bool valid = true;
        string template = IngestPathTemplate.NormalizeTemplate(IngestTemplateBox.Text);
        try
        {
            IngestTemplatePreview.Text = IngestPathTemplate.Resolve(root, template, DateTimeOffset.Now,
                IngestPathTemplate.SampleProject);
            IngestTemplateError.Text = string.Empty;
            IngestTemplateError.Visibility = Visibility.Collapsed;
        }
        catch (ArgumentException error)
        {
            valid = false;
            IngestTemplatePreview.Text = "模板暂不可用";
            IngestTemplateError.Text = error.Message;
            IngestTemplateError.Visibility = Visibility.Visible;
        }

        bool horizontalValid = SortBatchNaming.TryNormalizeFolderName(HorizontalFolderBox.Text,
            out string horizontal, out string horizontalError);
        bool verticalValid = SortBatchNaming.TryNormalizeFolderName(VerticalFolderBox.Text,
            out string vertical, out string verticalError);
        if (horizontalValid && verticalValid)
        {
            FolderNameError.Text = string.Empty;
            FolderNameError.Visibility = Visibility.Collapsed;
        }
        else
        {
            valid = false;
            FolderNameError.Text = (horizontalValid ? string.Empty : "横版：" + horizontalError + " ")
                + (verticalValid ? string.Empty : "竖版：" + verticalError);
            FolderNameError.Visibility = Visibility.Visible;
        }
        if (!valid || !persist || _updating || !_settings.CanSave) return valid;

        var candidate = _settings.Snapshot;
        candidate.Workspace.IngestPathTemplate = template;
        candidate.Sorter.HorizontalFolderName = horizontal;
        candidate.Sorter.VerticalFolderName = vertical;
        try
        {
            _settings.SaveDeferred(candidate);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ShowError("收卡路径设置未保存：" + error.Message, "保存失败");
            return false;
        }
        return true;
    }
}
