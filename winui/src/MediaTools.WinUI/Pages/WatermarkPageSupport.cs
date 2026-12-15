#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using MediaTools.Services.Watermark;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MediaTools.WinUI.Pages;

public sealed class WatermarkRow(WatermarkQueueItem item, Action<WatermarkRow> changed) : INotifyPropertyChanged
{
    public WatermarkQueueItem Item { get; } = item;
    private readonly string _rowId = Guid.NewGuid().ToString("N");
    public string ChoiceId => "WatermarkOverride_" + _rowId;
    public string RemoveId => "WatermarkRemove_" + _rowId;
    public string Name => Path.GetFileName(Item.SourcePath);
    public string Dimensions => $"{Item.DisplayWidth} × {Item.DisplayHeight}   {(Item.DetectedOrientation == OrientationChoice.Portrait ? "竖版" : "横版")}";
    public string Status => Item.Status;
    public string Detail { get; private set; } = "";
    public Brush? StatusBrush { get; private set; }
    public int Choice
    {
        get => (int)Item.OverrideMode;
        set
        {
            if (value is < 0 or > 3 || Choice == value) return;
            Item.OverrideMode = (OrientationChoice)value;
            changed(this);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    internal void SetStatus(FrameworkElement page, string status, string? detail = null, bool warning = false)
    {
        Item.Status = status;
        Detail = detail ?? status;
        StatusBrush = StudioMotion.Brush(page, warning ? "StudioWarningBrush" : "StudioTextSecondaryBrush");
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}
