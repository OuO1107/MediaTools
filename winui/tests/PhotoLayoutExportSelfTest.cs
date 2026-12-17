#nullable enable
using System.Security.Cryptography;
using System.Text.Json;
using MediaTools.Services.PhotoLayout;
using MediaTools.Windows.PhotoLayout;
using MediaTools.Windows.Watermark;

internal static class PhotoLayoutExportSelfTest
{
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS {++_checks} {message}");
    }

    public static async Task Main(string[] args)
    {
        string root = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine("evidence", "layout1"));
        string fixture = Path.Combine(root, "fixture");
        string[] sources = [Path.Combine(fixture, "IMG_2.jpg"), Path.Combine(fixture, "IMG_10.jpg")];
        Check(sources.All(File.Exists), "两张验收原片已就绪");
        string[] originalHashes = sources.Select(Hash).ToArray();
        var photos = new List<PhotoLayoutPhoto>();
        foreach (string source in sources)
        {
            (int width, int height) = await WicImageProbe.ReadAsync(source, default);
            photos.Add(new PhotoLayoutPhoto
            {
                SourcePath = source,
                PixelWidth = width,
                PixelHeight = height,
                Width = width / 10.0,
                Height = height / 10.0,
                X = 0,
                Y = photos.Sum(photo => photo.Height)
            });
        }

        IReadOnlyList<PhotoLayoutGroup> groups = PhotoLayoutEngine.GetGroups(photos);
        Check(groups.Count == 1 && groups[0].Photos.Count == 2, "贴合两张照片形成一个组");
        string layoutState = Path.Combine(root, "testroot-fixed", "Roaming", "MediaTools", "photo-layout.json");
        Directory.CreateDirectory(Path.GetDirectoryName(layoutState)!);
        await File.WriteAllTextAsync(layoutState, JsonSerializer.Serialize(photos,
            new JsonSerializerOptions { WriteIndented = true }));

        string outputDirectory = Path.Combine(root, "export-test");
        Directory.CreateDirectory(outputDirectory);
        int index = 1;
        string output;
        do output = Path.Combine(outputDirectory, $"拼版{index++:00}.jpg"); while (File.Exists(output));
        PhotoLayoutExportResult result = await new WicPhotoLayoutExporter().ExportJpegAsync(groups[0], output);
        Check(File.Exists(output), "成品 JPG 已生成");
        Check(result.Bytes <= WicPhotoLayoutExporter.MaximumFileBytes, "成品未超过 3MB 硬上限");
        Check(result.Width > 0 && result.Height > 0 && result.Quality >= 48, "输出尺寸与编码质量有效");
        Check((await WicImageProbe.ReadAsync(output, default)) == (result.Width, result.Height), "成品可由 WIC 重新解码");
        Check(sources.Select(Hash).SequenceEqual(originalHashes), "原片内容未被改写");

        var evidence = new
        {
            DateLocal = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            GroupCount = groups.Count,
            PhotoCount = groups[0].Photos.Count,
            Output = Path.GetFullPath(output),
            GroupedCanvasState = Path.GetFullPath(layoutState),
            result.Width,
            result.Height,
            result.Bytes,
            result.Quality,
            MaximumBytes = WicPhotoLayoutExporter.MaximumFileBytes,
            SourceSha256 = originalHashes
        };
        await File.WriteAllTextAsync(Path.Combine(root, "export-test-result.json"),
            JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PHOTO_LAYOUT_EXPORT_OK output={output} size={result.Width}x{result.Height} bytes={result.Bytes} checks={_checks}");
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
