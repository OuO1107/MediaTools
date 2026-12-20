#nullable enable
using MediaTools.Services.Watermark;

namespace MediaTools.WinUI.Pages;

internal interface IPhotoLayoutSettingsSource
{
    WatermarkOptions GetWatermarkOptions();
}

internal sealed class AppPhotoLayoutSettingsSource : IPhotoLayoutSettingsSource
{
    public WatermarkOptions GetWatermarkOptions()
        => ((App)Microsoft.UI.Xaml.Application.Current).Settings.Snapshot.Watermark;
}
