#nullable enable
using System;
using System.IO;
using System.Numerics;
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

    private async Task<(WriteableBitmap Original, WriteableBitmap Preview, string Backend)> RenderGpuAsync(LutSplitRequest request)
    {
        bool enabled = _settings.Snapshot.GpuAccelerationEnabled;
        if (_gpuPreview is null || _gpuEnabled != enabled)
        {
            _gpuPreview?.Dispose();
            _gpuPreview = await Task.Run(() => new GpuLutPreviewEngine(enableGpu: enabled));
            _gpuEnabled = enabled;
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
        }
        CubeLut mapped = await Task.Run(() => MapPreviewCube(_cachedCube, request));
        byte[] rendered = await _gpuPreview.RenderAsync(rgba, (int)width, (int)height, mapped);
        return (ToBitmap(rgba, (int)width, (int)height), ToBitmap(rendered, (int)width, (int)height), _gpuPreview.ActiveBackend);
    }

    private static CubeLut MapPreviewCube(CubeLut source, LutSplitRequest request)
    {
        var values = new Vector3[source.Values.Length];
        float protect = request.Protect / 100f;
        float color = Math.Clamp(request.ColorStrength / 100f * (1 - protect * .45f) * (request.SlogConservative ? .85f : 1), 0, 2);
        float light = Math.Clamp(request.LightStrength / 100f * (1 - protect * .35f), 0, 2);
        if (request.SlogConservative && request.Mode == "rebuild") light = Math.Min(light, .35f);
        var weights = new Vector3(.2126f, .7152f, .0722f);
        for (int index = 0; index < values.Length; index++)
        {
            var input = new Vector3(index % source.Size, index / source.Size % source.Size, index / (source.Size * source.Size)) / (source.Size - 1);
            Vector3 output = Vector3.Clamp(source.Values[index], Vector3.Zero, Vector3.One);
            float before = Vector3.Dot(input, weights), after = Vector3.Dot(output, weights);
            Vector3 chroma = input + ((output - new Vector3(after)) - (input - new Vector3(before))) * color;
            chroma += new Vector3(before - Vector3.Dot(chroma, weights));
            float target = before + (after - before) * light;
            Vector3 rebuilt = chroma + new Vector3(target - before);
            rebuilt += new Vector3(target - Vector3.Dot(rebuilt, weights));
            values[index] = Vector3.Clamp(request.Mode switch
            {
                "original" => output,
                "color" => chroma,
                "light" => input + new Vector3(target - before),
                _ => rebuilt
            }, Vector3.Zero, Vector3.One);
        }
        return source with { Values = values };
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
