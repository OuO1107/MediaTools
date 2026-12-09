#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using MediaTools.Modules.Lut;
using MediaTools.Services.Lut;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace MediaTools.WinUI.Pages;

public sealed partial class LutSplitPage
{
    private GpuLutPreviewEngine? _gpuPreview;
    private bool _gpuEnabled;
    private CubeLut? _cachedCube;
    private string _cachedCubePath = string.Empty;
    private DateTime _cachedCubeWrite;
    // 映射结果按「cube + 模式 + 三个滑杆 + S-Log」缓存：连续拖滑杆时不再每次重算 64³ 映射。
    private CubeLut? _cachedMapped;
    private string _cachedMappingKey = string.Empty;

    private async Task<(WriteableBitmap Original, WriteableBitmap Preview, string Backend)> RenderGpuAsync(LutSplitRequest request)
    {
        bool enabled = _settings.Snapshot.GpuAccelerationEnabled;
        if (_gpuPreview is null || _gpuEnabled != enabled)
        {
            _gpuPreview?.Dispose();
            _gpuPreview = await Task.Run(() => new GpuLutPreviewEngine(enableGpu: enabled));
            _gpuEnabled = enabled;
            _cachedMapped = null;
            _cachedMappingKey = string.Empty;
        }
        var file = await StorageFile.GetFileFromPathAsync(request.ImagePath);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        double factor = Math.Min(1, 900.0 / Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight));
        uint width = Math.Max(1, (uint)Math.Round(decoder.OrientedPixelWidth * factor));
        uint height = Math.Max(1, (uint)Math.Round(decoder.OrientedPixelHeight * factor));
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
            new BitmapTransform { ScaledWidth = width, ScaledHeight = height },
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        byte[] rgba = pixels.DetachPixelData();
        DateTime write = File.GetLastWriteTimeUtc(request.InputPath);
        if (_cachedCube is null || _cachedCubePath != request.InputPath || _cachedCubeWrite != write)
        {
            _cachedCube = await Task.Run(() => CubeLut.Load(request.InputPath));
            _cachedCubePath = request.InputPath;
            _cachedCubeWrite = write;
            _cachedMapped = null;
            _cachedMappingKey = string.Empty;
        }
        var settings = new LutPreviewSettings(request.Mode, request.ColorStrength, request.LightStrength,
            request.Protect, request.SlogConservative);
        string key = string.Join('|', request.InputPath, write.Ticks, settings.Mode, settings.ColorStrength,
            settings.LightStrength, settings.Protect, settings.SlogConservative);
        if (_cachedMapped is null || _cachedMappingKey != key)
        {
            CubeLut source = _cachedCube;
            _cachedMapped = await Task.Run(() => LutPreviewMapper.Map(source, settings));
            _cachedMappingKey = key;
        }
        // strength 必须显式给 1：模式和三个滑杆已经全部烘进 mapped，再由 0 强度二次混合会把效果抹平。
        byte[] rendered = await _gpuPreview!.RenderAsync(rgba, (int)width, (int)height, _cachedMapped, 1f);
        return (ToBitmap(rgba, (int)width, (int)height), ToBitmap(rendered, (int)width, (int)height), _gpuPreview.DisplayBackend);
    }

    private static WriteableBitmap ToBitmap(byte[] rgba, int width, int height)
    {
        var bitmap = new WriteableBitmap(width, height);
        byte[] bgra = new byte[rgba.Length];
        for (int offset = 0; offset < rgba.Length; offset += 4)
        {
            int alpha = rgba[offset + 3];
            bgra[offset] = (byte)(rgba[offset + 2] * alpha / 255);
            bgra[offset + 1] = (byte)(rgba[offset + 1] * alpha / 255);
            bgra[offset + 2] = (byte)(rgba[offset] * alpha / 255);
            bgra[offset + 3] = (byte)alpha;
        }
        using var output = bitmap.PixelBuffer.AsStream();
        output.Write(bgra);
        bitmap.Invalidate();
        return bitmap;
    }
}
