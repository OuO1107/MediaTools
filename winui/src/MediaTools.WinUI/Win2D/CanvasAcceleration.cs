#nullable enable

using Microsoft.UI.Xaml;

namespace MediaTools.WinUI.Win2D;

internal static class CanvasAcceleration
{
    internal static bool ForceSoftwareRenderer => Application.Current is App app
        && !app.Settings.Snapshot.GpuAccelerationEnabled;
}
