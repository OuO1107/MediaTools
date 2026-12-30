#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.PhotoLayout;

namespace MediaTools.Services.Watermark;

public static class WatermarkPresetStore
{
    private sealed class NameRequest { public string? Name { get; set; } }
    private sealed class BoolResponse { public bool Value { get; set; } }
    private sealed class FilePathRequest
    {
        public WatermarkPresetWire Preset { get; set; } = new();
        public bool Portrait { get; set; }
        public string BaseRoot { get; set; } = string.Empty;
    }
    private sealed class FilePathResponse { public string Path { get; set; } = string.Empty; }
    private sealed class SelectValidateRequest { public string Path { get; set; } = string.Empty; }
    private sealed class SelectPathResponse { public string FileName { get; set; } = string.Empty; }
    private sealed class SlotSelectedRequest
    {
        public WatermarkSlotWire Slot { get; set; } = new();
        public string Path { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
    }
    private sealed class SlotResponse { public WatermarkSlotResult Slot { get; set; } = new(); }
    private sealed class CachePlanRequest
    {
        public WatermarkPresetWire Draft { get; set; } = new();
        public string Name { get; set; } = string.Empty;
        public string BaseRoot { get; set; } = string.Empty;
    }
    private sealed class CachePlanResponse
    {
        public WatermarkPresetResult Saved { get; set; } = new();
        public string LandscapePath { get; set; } = string.Empty;
        public string PortraitPath { get; set; } = string.Empty;
    }
    private sealed class ImportBeginRequest
    {
        public string PresetId { get; set; } = string.Empty;
        public string BaseRoot { get; set; } = string.Empty;
        public string SourcePath { get; set; } = string.Empty;
    }
    private sealed class ImportBeginResponse
    {
        public string Name { get; set; } = string.Empty;
        public string Destination { get; set; } = string.Empty;
        public string Temporary { get; set; } = string.Empty;
    }
    private sealed class ImportCommitRequest { public string Temporary { get; set; } = string.Empty; public string Destination { get; set; } = string.Empty; }
    private sealed class ImportCleanupRequest { public string Temporary { get; set; } = string.Empty; }
    private sealed class RemoveCacheRequest
    {
        public WatermarkPresetWire Preset { get; set; } = new();
        public string BaseRoot { get; set; } = string.Empty;
    }

    internal static string BaseRoot => Path.Combine(AppPaths.IsTestIsolationEnabled
        ? Path.Combine(AppPaths.TestRoot, "Local") : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MediaTools", "Watermarks");

    internal static bool ValidName(string? name)
    {
        BoolResponse response = PhotoNativeBridge.Execute<NameRequest, BoolResponse>(
            "photo.watermark.preset.valid-name", new NameRequest { Name = name });
        return response.Value;
    }

    public static string FilePath(WatermarkPreset preset, bool portrait)
    {
        FilePathResponse response = PhotoNativeBridge.Execute<FilePathRequest, FilePathResponse>(
            "photo.watermark.preset.file-path", new FilePathRequest
            {
                Preset = WatermarkNativeMapping.From(preset),
                Portrait = portrait,
                BaseRoot = BaseRoot
            });
        return response.Path ?? string.Empty;
    }

    public static bool IsReady(WatermarkPreset preset, bool portrait)
    {
        BoolResponse response = PhotoNativeBridge.Execute<FilePathRequest, BoolResponse>(
            "photo.watermark.preset.ready", new FilePathRequest
            {
                Preset = WatermarkNativeMapping.From(preset),
                Portrait = portrait,
                BaseRoot = BaseRoot
            });
        return response.Value;
    }

    public static async Task<WatermarkSlot> SelectAsync(WatermarkSlot slot, string path,
        Func<string, CancellationToken, Task<(int Width, int Height)>> validate, CancellationToken token)
    {
        try
        {
            PhotoNativeBridge.Execute<SelectValidateRequest, SelectPathResponse>(
                "photo.watermark.preset.select-validate", new SelectValidateRequest { Path = path });
        }
        catch (PhotoNativeException error)
        {
            throw new InvalidDataException(error.Message, error);
        }
        var size = await validate(path, token).ConfigureAwait(false);
        SlotResponse response = PhotoNativeBridge.Execute<SlotSelectedRequest, SlotResponse>(
            "photo.watermark.preset.slot-selected", new SlotSelectedRequest
            {
                Slot = WatermarkNativeMapping.From(slot),
                Path = path,
                Width = size.Width,
                Height = size.Height
            });
        return WatermarkNativeMapping.ToSlot(WatermarkNativeMapping.ToWire(response.Slot));
    }

    public static async Task<WatermarkPreset> CacheCopyAsync(WatermarkPreset draft, string name,
        Func<string, CancellationToken, Task<(int Width, int Height)>> validate, CancellationToken token)
    {
        CachePlanResponse plan;
        try
        {
            plan = PhotoNativeBridge.Execute<CachePlanRequest, CachePlanResponse>(
                "photo.watermark.preset.cache-plan", new CachePlanRequest
                {
                    Draft = WatermarkNativeMapping.From(draft),
                    Name = name,
                    BaseRoot = BaseRoot
                });
        }
        catch (PhotoNativeException error)
        {
            throw new InvalidOperationException(error.Message, error);
        }
        WatermarkPreset saved = WatermarkNativeMapping.ToPreset(WatermarkNativeMapping.ToWire(plan.Saved));
        try
        {
            saved.LandscapeSlot = await ImportAsync(saved, false, plan.LandscapePath, validate, token).ConfigureAwait(false);
            saved.PortraitSlot = await ImportAsync(saved, true, plan.PortraitPath, validate, token).ConfigureAwait(false);
            return saved;
        }
        catch
        {
            RemoveCache(saved);
            throw;
        }
    }

    private static async Task<WatermarkSlot> ImportAsync(WatermarkPreset preset, bool portrait, string path,
        Func<string, CancellationToken, Task<(int Width, int Height)>> validate, CancellationToken token)
    {
        ImportBeginResponse begin;
        try
        {
            begin = PhotoNativeBridge.Execute<ImportBeginRequest, ImportBeginResponse>(
                "photo.watermark.preset.import-begin", new ImportBeginRequest
                {
                    PresetId = preset.Id.ToString(),
                    BaseRoot = BaseRoot,
                    SourcePath = path
                });
        }
        catch (PhotoNativeException error)
        {
            throw new IOException(error.Message, error);
        }
        try
        {
            var size = await validate(begin.Temporary, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try
            {
                PhotoNativeBridge.Execute<ImportCommitRequest, NativeEmptyResponse>(
                    "photo.watermark.preset.import-commit", new ImportCommitRequest
                    {
                        Temporary = begin.Temporary,
                        Destination = begin.Destination
                    });
            }
            catch (PhotoNativeException error)
            {
                throw new IOException(error.Message, error);
            }
            return preset.Slot(portrait) with
            {
                PendingPath = null,
                CachedFileName = begin.Name,
                Width = size.Width,
                Height = size.Height
            };
        }
        finally
        {
            try
            {
                PhotoNativeBridge.Execute<ImportCleanupRequest, NativeEmptyResponse>(
                    "photo.watermark.preset.import-cleanup", new ImportCleanupRequest { Temporary = begin.Temporary });
            }
            catch (PhotoNativeException error)
            {
                throw new IOException(error.Message, error);
            }
        }
    }

    public static void RemoveCache(WatermarkPreset preset)
    {
        try
        {
            PhotoNativeBridge.Execute<RemoveCacheRequest, NativeEmptyResponse>(
                "photo.watermark.preset.remove-cache", new RemoveCacheRequest
                {
                    Preset = WatermarkNativeMapping.From(preset),
                    BaseRoot = BaseRoot
                });
        }
        catch (PhotoNativeException error)
        {
            throw new IOException(error.Message, error);
        }
    }
}
