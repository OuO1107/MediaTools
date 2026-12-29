#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Native;
using MediaTools.Services.Watermark;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace MediaTools.Windows.Watermark;

public sealed class WicWatermarkProcessor
{
    public static async Task<SoftwareBitmap> PreviewAsync(string path, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = WicImageProbe.Open(path);
        var decoder = await WicImageProbe.DecodeAsync(stream, Path.GetExtension(path), token);
        double ratio = Math.Min(1, (double)Math.Max(1, maxEdge) / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * ratio)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * ratio)),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        if (token.IsCancellationRequested) bitmap.Dispose();
        token.ThrowIfCancellationRequested();
        return bitmap;
    }

    /// <summary>
    /// Validates every input with the shared WIC probe and sends all valid
    /// watermark items in one native batch request. Failures stay per item.
    /// </summary>
    public async Task<IReadOnlyList<WatermarkRenderOutcome>> RenderBatchAsync(
        IReadOnlyList<WatermarkRenderItem> items, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(items);
        token.ThrowIfCancellationRequested();
        var outcomes = new WatermarkRenderOutcome?[items.Count];
        var valid = new List<(int OriginalIndex, WatermarkRenderItem Item)>();
        // The same PNG stamp is commonly used by every item in a batch. Probe
        // it once per distinct path for this request; the native batch reuses
        // the decoded stamp pixels across all items as well.
        var stampErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < items.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            WatermarkRenderItem item = items[index];
            try
            {
                // Keep the shared probe validation so unsupported extensions, mismatched
                // codecs, animated PNG/WebP and oversized images are rejected before pixels move.
                using (var input = WicImageProbe.Open(item.SourcePath))
                    _ = await WicImageProbe.DecodeAsync(input, Path.GetExtension(item.SourcePath), token).ConfigureAwait(false);
                if (stampErrors.TryGetValue(item.WatermarkPath, out string? stampError))
                {
                    if (stampError.Length > 0) throw new InvalidDataException(stampError);
                }
                else
                {
                    try
                    {
                        using var mark = WicImageProbe.Open(item.WatermarkPath);
                        _ = await WicImageProbe.DecodeAsync(mark, ".png", token).ConfigureAwait(false);
                        stampErrors[item.WatermarkPath] = string.Empty;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception stampFailure)
                    {
                        stampErrors[item.WatermarkPath] = stampFailure.Message;
                        throw;
                    }
                }
                valid.Add((index, item with { Index = valid.Count }));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                outcomes[index] = new WatermarkRenderOutcome(index, false, false, false, error.Message, null, true);
            }
        }
        token.ThrowIfCancellationRequested();
        if (valid.Count == 0)
            return Array.ConvertAll(outcomes, outcome => outcome!);

        var request = new WatermarkRenderBatchRequest(valid.Select(entry => entry.Item).ToArray());
        var response = await Task.Run(() => NativeBackendHost.Execute<WatermarkRenderBatchRequest, NativeBatch<WatermarkRenderData>>(
            "watermark.render.batch", request, null,
            () => token.IsCancellationRequested ? 1 : 0), token).ConfigureAwait(false);
        if (response.Cancelled && response.Payload is null || token.IsCancellationRequested)
            throw new OperationCanceledException(token);
        if (response.TimedOut && response.Payload is null)
            throw new TimeoutException(response.Error ?? "水印处理超时。");
        NativeBatch<WatermarkRenderData> batch = response.Payload
            ?? throw new IOException(response.Error ?? "水印后端没有返回结果。");
        if (batch.Items is null || batch.Items.Length != valid.Count)
            throw new InvalidOperationException("水印后端返回的结果数量无效。");
        var seen = new bool[valid.Count];
        foreach (NativeItem<WatermarkRenderData> result in batch.Items)
        {
            if (result is null || result.Index < 0 || result.Index >= valid.Count || seen[result.Index])
                throw new InvalidOperationException("水印后端返回的结果无效。");
            seen[result.Index] = true;
            int original = valid[result.Index].OriginalIndex;
            WatermarkRenderData? data = result.Data is null ? null : result.Data with { Index = original };
            outcomes[original] = new WatermarkRenderOutcome(original, result.Ok, result.Cancelled,
                result.TimedOut, result.Error ?? response.Error, data, false);
        }
        if (Array.IndexOf(seen, false) >= 0)
            throw new InvalidOperationException("水印后端返回的结果不完整。");
        return Array.ConvertAll(outcomes, outcome => outcome!);
    }

    public async Task RenderAsync(string source, string png, string tempPath, string extension, int quality,
        bool keepMetadata, double opacity, (int X, int Y, int Width, int Height) rect, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var item = new WatermarkRenderItem(0, source, png, tempPath, extension.ToLowerInvariant(), quality,
            keepMetadata, opacity, rect.X, rect.Y, rect.Width, rect.Height);
        IReadOnlyList<WatermarkRenderOutcome> outcomes = await RenderBatchAsync([item], token).ConfigureAwait(false);
        if (outcomes.Count != 1 || outcomes[0].Index != 0)
            throw new InvalidOperationException("水印后端返回的结果无效。");
        ThrowIfFailed(outcomes[0], token);
    }

    internal static void ThrowIfFailed(WatermarkRenderOutcome outcome, CancellationToken token)
    {
        if (outcome.Cancelled) throw new OperationCanceledException(token);
        if (outcome.TimedOut) throw new TimeoutException(outcome.Error ?? "水印处理超时。");
        if (!outcome.Ok || outcome.Data is null)
        {
            string message = outcome.Error ?? "水印处理失败。";
            if (outcome.ValidationError || message.Contains("水印", StringComparison.Ordinal)
                || message.Contains("输出格式", StringComparison.Ordinal)
                || message.StartsWith("图片", StringComparison.Ordinal))
                throw new InvalidDataException(message);
            throw new IOException(message);
        }
    }
}
