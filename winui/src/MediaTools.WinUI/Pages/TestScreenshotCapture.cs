#nullable enable
using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MediaTools.WinUI.Pages;

internal static class TestScreenshotCapture
{
    public static async Task CaptureAsync(string pageName)
    {
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            || !string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE"), pageName, StringComparison.Ordinal)) return;
        if (StudioShell.Current?.Content is UIElement target) await CaptureElementAsync(pageName, target);
    }

    public static async Task CaptureElementAsync(string pageName, UIElement target)
    {
        if (!global::MediaTools.Core.AppPaths.IsTestIsolationEnabled
            || !string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PAGE"), pageName, StringComparison.Ordinal)) return;
        string? outputPath = Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_PATH");
        if (string.IsNullOrWhiteSpace(outputPath)) return;
        try
        {
            await Task.Delay(500);
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(target);
            uint width = (uint)bitmap.PixelWidth;
            uint height = (uint)bitmap.PixelHeight;
            if (width == 0 || height == 0) return;
            global::Windows.Storage.Streams.IBuffer pixels = await bitmap.GetPixelsAsync();
            byte[] bytes = new byte[(int)pixels.Length];
            using (global::Windows.Storage.Streams.DataReader reader = global::Windows.Storage.Streams.DataReader.FromBuffer(pixels)) reader.ReadBytes(bytes);
            string fullPath = Path.GetFullPath(outputPath);
            string directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            global::Windows.Storage.StorageFolder folder = await global::Windows.Storage.StorageFolder.GetFolderFromPathAsync(directory);
            global::Windows.Storage.StorageFile file = await folder.CreateFileAsync(Path.GetFileName(fullPath), global::Windows.Storage.CreationCollisionOption.ReplaceExisting);
            using global::Windows.Storage.Streams.IRandomAccessStream stream = await file.OpenAsync(global::Windows.Storage.FileAccessMode.ReadWrite);
            global::Windows.Graphics.Imaging.BitmapEncoder encoder = await global::Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(global::Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, global::Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, width, height, 96, 96, bytes);
            await encoder.FlushAsync();
            if (string.Equals(Environment.GetEnvironmentVariable("MEDIATOOLS_UI_CAPTURE_EXIT"), "1", StringComparison.Ordinal))
            {
                await Task.Delay(100);
                StudioShell.Current?.CloseForExit();
            }
        }
        catch (Exception error)
        {
            MediaTools.Core.Logging.AppLog.Warn("截图验收",
                error.GetType().Name + " 写入页面截图失败，页面=" + pageName + "。", error);
        }
    }
}
