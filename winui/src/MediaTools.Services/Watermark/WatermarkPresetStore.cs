#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;

namespace MediaTools.Services.Watermark;

public static class WatermarkPresetStore
{
    private static string Folder(Guid id) => Path.Combine(AppPaths.IsTestIsolationEnabled
        ? Path.Combine(AppPaths.TestRoot, "Local") : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MediaTools", "Watermarks", id.ToString("N"));

    internal static bool ValidName(string? name) => name is { Length: 36 } && name.EndsWith(".png", StringComparison.Ordinal)
        && Guid.TryParseExact(name[..32], "N", out _);

    public static string FilePath(WatermarkPreset preset, bool portrait)
    {
        var slot = preset.Slot(portrait);
        if (slot.PendingPath != null) return slot.PendingPath;
        var file = slot.CachedFileName;
        return ValidName(file) ? Path.Combine(Folder(preset.Id), file) : "";
    }

    public static bool IsReady(WatermarkPreset preset, bool portrait) => File.Exists(FilePath(preset, portrait));

    public static async Task<WatermarkSlot> SelectAsync(WatermarkSlot slot, string path,
        Func<string, CancellationToken, Task<(int Width, int Height)>> validate, CancellationToken token)
    {
        if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择带透明区域的 PNG 水印。");
        var size = await validate(path, token).ConfigureAwait(false);
        return slot with { PendingPath = path, CachedFileName = "", OriginalFileName = Path.GetFileName(path),
            Width = size.Width, Height = size.Height };
    }

    public static async Task<WatermarkPreset> CacheCopyAsync(WatermarkPreset draft, string name,
        Func<string, CancellationToken, Task<(int Width, int Height)>> validate, CancellationToken token)
    {
        if (!IsReady(draft, false) || !IsReady(draft, true))
            throw new InvalidOperationException("请先配齐横版和竖版水印。");
        var saved = draft.Copy() with { Id = Guid.NewGuid(), Name = name };
        try
        {
            saved.LandscapeSlot = await ImportAsync(saved, false, FilePath(draft, false), validate, token).ConfigureAwait(false);
            saved.PortraitSlot = await ImportAsync(saved, true, FilePath(draft, true), validate, token).ConfigureAwait(false);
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
        string folder = Folder(preset.Id);
        Directory.CreateDirectory(folder);
        string name = Guid.NewGuid().ToString("N") + ".png";
        string destination = Path.Combine(folder, name);
        string temp = destination + ".part";
        try
        {
            await using (var input = File.OpenRead(path))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(output, token).ConfigureAwait(false);
            var size = await validate(temp, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination);
            return preset.Slot(portrait) with { PendingPath = null, CachedFileName = name,
                Width = size.Width, Height = size.Height };
        }
        finally { File.Delete(temp); }
    }

    public static void RemoveCache(WatermarkPreset preset)
    {
        RemoveCache(preset.Id, preset.LandscapeSlot);
        RemoveCache(preset.Id, preset.PortraitSlot);
    }

    private static void RemoveCache(Guid id, WatermarkSlot slot)
    {
        if (!ValidName(slot.CachedFileName)) return;
        string folder = Folder(id);
        if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
        File.Delete(Path.Combine(folder, slot.CachedFileName));
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }
}
