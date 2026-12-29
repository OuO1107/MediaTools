#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Native;
using MediaTools.Services.PhotoLayout;

namespace MediaTools.Windows.PhotoLayout;

public sealed class WicPhotoLayoutExporter : IPhotoLayoutRasterExporter
{
    public const long MaximumFileBytes = 3L * 1024 * 1024;
    private const long MaximumPixels = 40_000_000;
    private const int MaximumDimension = 16_000;

    public async Task<PhotoLayoutExportResult> ExportJpegAsync(PhotoLayoutGroup group, string destination,
        CancellationToken cancellationToken = default)
        => await ExportAsync(group, destination, new PhotoLayoutExportSettings(), null, cancellationToken);

    public async Task<PhotoLayoutExportResult> ExportJpegAsync(PhotoLayoutGroup group, string destination,
        PhotoLayoutWatermark? watermark, CancellationToken cancellationToken = default)
        => await ExportAsync(group, destination, new PhotoLayoutExportSettings(), watermark, cancellationToken);

    public async Task<PhotoLayoutExportResult> ExportAsync(PhotoLayoutGroup group, string destination,
        PhotoLayoutExportSettings settings, PhotoLayoutWatermark? watermark = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();
        if (File.Exists(destination)) throw new IOException("目标文件已存在，已取消以免覆盖。 ");
        string? directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("导出路径无效。", nameof(destination));
        Directory.CreateDirectory(directory);
        string stagingDirectory = Path.Combine(directory, $".photolayout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);
        string temporary = Path.Combine(stagingDirectory, "output" + (settings.Format == PhotoLayoutExportFormat.Png ? ".png" : ".jpg"));
        try
        {
            IReadOnlyList<PhotoLayoutExportResult> results = await ExportBatchAsync(
                [new PhotoLayoutRasterJob(group, temporary, settings, watermark)], cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(temporary)) throw new IOException("拼版后端未生成临时文件。");
            File.Move(temporary, destination, false);
            return results[0];
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception) { }
            try
            {
                if (Directory.Exists(stagingDirectory)) Directory.Delete(stagingDirectory, recursive: false);
            }
            catch (Exception) { }
        }
    }

    public async Task<IReadOnlyList<PhotoLayoutExportResult>> ExportBatchAsync(
        IReadOnlyList<PhotoLayoutRasterJob> jobs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Count == 0) return [];
        var items = new PhotoLayoutBackendItem[jobs.Count];
        var temporaryPaths = new string[jobs.Count];
        for (int index = 0; index < jobs.Count; index++)
        {
            PhotoLayoutRasterJob job = jobs[index] ?? throw new ArgumentException("拼版导出任务为空。", nameof(jobs));
            PhotoLayoutGroup group = job.Group ?? throw new ArgumentException("拼版导出任务为空。", nameof(jobs));
            PhotoLayoutExportSettings settings = job.Settings ?? throw new ArgumentException("拼版导出设置无效。", nameof(jobs));
            settings.Normalize();
            string destination = job.TemporaryPath;
            if (File.Exists(destination)) throw new IOException("目标文件已存在，已取消以免覆盖。 ");
            string? directory = Path.GetDirectoryName(destination);
            if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("导出路径无效。", nameof(jobs));
            Directory.CreateDirectory(directory);

            PhotoLayoutWatermark? watermark = job.Watermark;
            PhotoLayoutBounds bounds = group.Bounds;
            double naturalWidth = bounds.Width * group.PixelsPerUnit;
            double naturalHeight = bounds.Height * group.PixelsPerUnit;
            if (!double.IsFinite(naturalWidth) || !double.IsFinite(naturalHeight) || naturalWidth <= 0 || naturalHeight <= 0)
                throw new InvalidDataException("拼版像素尺寸无效。 ");
            double scale = settings.OutputWidth > 0 ? settings.OutputWidth / naturalWidth : 1;
            scale = Math.Min(scale, Math.Min(MaximumDimension / naturalWidth, MaximumDimension / naturalHeight));
            scale = Math.Min(scale, Math.Sqrt(MaximumPixels / (naturalWidth * naturalHeight)));
            if (!double.IsFinite(scale) || scale <= 0) throw new InvalidDataException("拼版像素尺寸超出安全范围。 ");

            (byte blue, byte green, byte red) = settings.GetBackgroundColor();
            watermark?.Normalize();
            bool png = settings.Format == PhotoLayoutExportFormat.Png;
            var photos = new PhotoLayoutBackendPhoto[group.Photos.Count];
            for (int photoIndex = 0; photoIndex < photos.Length; photoIndex++)
            {
                PhotoLayoutPhoto photo = group.Photos[photoIndex];
                photos[photoIndex] = new PhotoLayoutBackendPhoto(photo.SourcePath, photo.X, photo.Y, photo.Width, photo.Height,
                    photo.ImageScale, photo.ImageOffsetX, photo.ImageOffsetY, photo.RotationDegrees);
            }
            PhotoLayoutBackendWatermark? mark = watermark is null ? null : new PhotoLayoutBackendWatermark(
                watermark.SourcePath, watermark.SplitRatio, watermark.TopEnabled, watermark.BottomEnabled,
                watermark.WidthPercent, watermark.TopXPercent, watermark.TopYPercent,
                watermark.BottomXPercent, watermark.BottomYPercent, watermark.Opacity);
            items[index] = new PhotoLayoutBackendItem(index, destination, png ? "png" : "jpeg",
                settings.GetMaximumFileBytes(), settings.Ppi, settings.OutputWidth, blue, green, red,
                png && settings.TransparentBackground,
                new PhotoLayoutBackendBounds(bounds.Left, bounds.Top, bounds.Width, bounds.Height),
                group.PixelsPerUnit, photos, mark);
            temporaryPaths[index] = destination;
        }

        bool keepOutputs = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await Task.Run(() => NativeBackendHost.Execute<PhotoLayoutBackendRequest, NativeBatch<PhotoLayoutBackendData>>(
                "layout.export.batch", new PhotoLayoutBackendRequest(items), null,
                () => cancellationToken.IsCancellationRequested ? 1 : 0), cancellationToken).ConfigureAwait(false);
            if (response.Cancelled && response.Payload is null || cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);
            if (response.TimedOut && response.Payload is null)
                throw new TimeoutException(response.Error ?? "拼版导出超时。");
            NativeBatch<PhotoLayoutBackendData> batch = response.Payload
                ?? throw new IOException(response.Error ?? "拼版后端没有返回结果。");
            if (batch.Items is null || batch.Items.Length != jobs.Count)
                throw new InvalidOperationException("拼版后端返回的结果数量无效。");
            var byIndex = new NativeItem<PhotoLayoutBackendData>?[jobs.Count];
            foreach (NativeItem<PhotoLayoutBackendData> item in batch.Items)
            {
                if (item is null || item.Index < 0 || item.Index >= jobs.Count || byIndex[item.Index] is not null)
                    throw new InvalidOperationException("拼版后端返回的结果无效。");
                byIndex[item.Index] = item;
            }
            for (int index = 0; index < jobs.Count; index++)
            {
                NativeItem<PhotoLayoutBackendData> item = byIndex[index]
                    ?? throw new InvalidOperationException("拼版后端返回的结果不完整。");
                if (item.Cancelled) throw new OperationCanceledException(cancellationToken);
                if (item.TimedOut) throw new TimeoutException(item.Error ?? response.Error ?? "拼版导出超时。");
                if (!item.Ok || item.Data is null)
                {
                    string message = item.Error ?? response.Error ?? "拼版导出失败。";
                    if (message.StartsWith("拼版水印来源不可用", StringComparison.Ordinal))
                        throw new FileNotFoundException(message, jobs[index].Watermark?.SourcePath);
                    if (message.Contains("上限", StringComparison.Ordinal) || message.Contains("尺寸", StringComparison.Ordinal)
                        || message.Contains("无法读取", StringComparison.Ordinal) || message.Contains("像素", StringComparison.Ordinal))
                        throw new InvalidDataException(message);
                    throw new IOException(message);
                }
            }
            var results = new List<PhotoLayoutExportResult>(jobs.Count);
            for (int index = 0; index < jobs.Count; index++)
            {
                PhotoLayoutBackendData data = byIndex[index]!.Data!;
                string temporary = temporaryPaths[index];
                if (!File.Exists(temporary)) throw new IOException("拼版后端未生成临时文件。");
                long bytes = new FileInfo(temporary).Length;
                bool png = items[index].Format == "png";
                long maximum = items[index].MaximumFileBytes;
                if (png && bytes > maximum)
                    throw new PhotoLayoutExportLimitException(PhotoLayoutExportFormat.Png, bytes, maximum);
                if (!png && bytes > maximum)
                    throw new InvalidDataException($"这组成品仍超过 {jobs[index].Settings.MaximumFileSizeMegabytes:0.##}MB 上限，未生成超限文件。 ");
                results.Add(new PhotoLayoutExportResult(data.Width, data.Height, bytes, data.Quality));
            }
            cancellationToken.ThrowIfCancellationRequested();
            keepOutputs = true;
            return results;
        }
        finally
        {
            if (!keepOutputs)
            {
                foreach (string path in temporaryPaths)
                {
                    if (path is null) continue;
                    try { if (File.Exists(path)) File.Delete(path); }
                    catch (Exception) { }
                }
            }
        }
    }
}
