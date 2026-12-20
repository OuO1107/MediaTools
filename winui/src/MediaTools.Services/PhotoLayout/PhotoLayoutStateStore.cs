#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaTools.Core;
using MediaTools.Core.Logging;

namespace MediaTools.Services.PhotoLayout;

internal sealed class PhotoLayoutStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _statePath;
    private readonly string _watermarkStatePath;
    private readonly string _exportSettingsPath;
    private readonly string _orientationStatePath;

    internal PhotoLayoutStateStore(string? directory)
    {
        string root = directory ?? AppPaths.AppFolder;
        _statePath = Path.Combine(root, "photo-layout.json");
        _watermarkStatePath = Path.Combine(root, "photo-layout-watermark.json");
        _exportSettingsPath = Path.Combine(root, "photo-layout-export-settings.json");
        _orientationStatePath = Path.Combine(root, "photo-layout-orientation.json");
    }

    internal PhotoLayoutModeState LoadLayout()
    {
        if (!File.Exists(_orientationStatePath)) return default;
        try
        {
            JsonElement value = PhotoLayoutJsonStore.Load<JsonElement>(_orientationStatePath, 1024, JsonOptions);
            // 旧版方向文件只有一个枚举值，照片仍沿用原来的列表格式。
            PhotoLayoutModeState saved = value.ValueKind == JsonValueKind.Number
                ? new(value.Deserialize<PhotoLayoutOrientation>(), false, 0, 0, 0)
                : value.Deserialize<PhotoLayoutModeState>();
            return new(Enum.IsDefined(saved.Mode) ? saved.Mode : PhotoLayoutOrientation.Horizontal, saved.Portrait,
                Math.Clamp(saved.Gap, 0, 1000), Math.Clamp(saved.Rows, 0, 2000), Math.Clamp(saved.Columns, 0, 2000));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            AppLog.Warn("照片拼版", "拼版设置读取失败：" + error.Message);
            return default;
        }
    }

    internal PhotoLayoutPhoto[] LoadPhotos()
    {
        if (!File.Exists(_statePath)) return [];
        try
        {
            return PhotoLayoutJsonStore.Load<PhotoLayoutPhoto[]>(_statePath, 32 * 1024 * 1024, JsonOptions)?
                .Where(photo => photo is not null && photo.Id != Guid.Empty && !string.IsNullOrWhiteSpace(photo.SourcePath)
                    && photo.PixelWidth > 0 && photo.PixelHeight > 0)
                .DistinctBy(photo => photo.Id).ToArray() ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            AppLog.Warn("照片拼版", "画布状态读取失败：" + error.Message);
            return [];
        }
    }

    internal PhotoLayoutWatermark LoadWatermark()
    {
        if (!File.Exists(_watermarkStatePath)) return new();
        try
        {
            PhotoLayoutWatermark settings = PhotoLayoutJsonStore.Load<PhotoLayoutWatermark>(
                _watermarkStatePath, 1024 * 1024, JsonOptions) ?? new();
            settings.Normalize();
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            AppLog.Warn("照片拼版", "水印设置读取失败：" + error.Message);
            return new();
        }
    }

    internal PhotoLayoutExportSettings LoadExportSettings()
    {
        if (!File.Exists(_exportSettingsPath)) return new() { OpenOutputFolder = true };
        try
        {
            PhotoLayoutExportSettings settings = PhotoLayoutJsonStore.Load<PhotoLayoutExportSettings>(
                _exportSettingsPath, 1024 * 1024, JsonOptions) ?? new();
            settings.Normalize();
            return settings;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            AppLog.Warn("照片拼版", "导出设置读取失败：" + error.Message);
            return new();
        }
    }

    internal void SaveCanvas(System.Collections.Generic.IEnumerable<PhotoLayoutPhoto> photos, PhotoLayoutModeState layout)
    {
        if (AppPaths.IsTestIsolationEnabled && (!AppPaths.IsPathWithinTestRoot(_statePath)
            || !AppPaths.IsPathWithinTestRoot(_orientationStatePath)))
            throw new IOException("测试隔离模式禁止写入测试目录外的拼版状态。");
        PhotoLayoutJsonStore.SaveAtomic(_statePath, photos.ToArray(), JsonOptions);
        PhotoLayoutJsonStore.SaveAtomic(_orientationStatePath, layout, JsonOptions);
    }

    internal void SaveWatermark(PhotoLayoutWatermark watermark)
    {
        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(_watermarkStatePath))
            throw new IOException("测试隔离模式禁止写入测试目录外的水印设置。");
        watermark.Normalize();
        PhotoLayoutJsonStore.SaveAtomic(_watermarkStatePath, watermark, JsonOptions);
    }

    internal void SaveExportSettings(PhotoLayoutExportSettings settings)
    {
        if (AppPaths.IsTestIsolationEnabled && !AppPaths.IsPathWithinTestRoot(_exportSettingsPath))
            throw new IOException("测试隔离模式禁止写入测试目录外的导出设置。");
        settings.Normalize();
        PhotoLayoutJsonStore.SaveAtomic(_exportSettingsPath, settings, JsonOptions);
    }
}
