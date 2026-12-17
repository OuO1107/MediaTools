#nullable enable
using System.IO;
using System.Text.Json;

namespace MediaTools.Services.PhotoLayout;

public static class PhotoLayoutJsonStore
{
    public static T? Load<T>(string path, long maximumBytes, JsonSerializerOptions options)
    {
        if (!File.Exists(path)) return default;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > maximumBytes) throw new InvalidDataException("照片拼版状态文件超过安全大小限制。");
        return JsonSerializer.Deserialize<T>(stream, options);
    }

    public static void SaveAtomic<T>(string path, T value, JsonSerializerOptions options)
    {
        string? directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory)) throw new IOException("照片拼版状态保存路径无效。");
        Directory.CreateDirectory(directory);
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, options));
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
