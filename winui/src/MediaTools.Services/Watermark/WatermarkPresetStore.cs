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
        var file = preset.Slot(portrait).CachedFileName;
        return ValidName(file) ? Path.Combine(Folder(preset.Id), file) : "";
    }

    public static bool IsReady(WatermarkPreset preset, bool portrait) => File.Exists(FilePath(preset, portrait));

    public static async Task<WatermarkSlot> ImportAsync(WatermarkPreset preset, bool portrait, string path,
        Func<string, CancellationToken, Task<(int Width, int Height)>> validate, CancellationToken token)
    {
        if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择带透明区域的 PNG 水印。");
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
            return preset.Slot(portrait) with { CachedFileName = name, OriginalFileName = Path.GetFileName(path),
                Width = size.Width, Height = size.Height };
        }
        finally { File.Delete(temp); }
    }

    public static void RemoveCache(Guid id, WatermarkSlot slot)
    {
        if (!ValidName(slot.CachedFileName)) return;
        string folder = Folder(id);
        if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
        File.Delete(Path.Combine(folder, slot.CachedFileName));
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }
}
