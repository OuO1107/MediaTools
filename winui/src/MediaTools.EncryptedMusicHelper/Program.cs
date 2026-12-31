#nullable enable
using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.FormatConvert.EncryptedMusic;

namespace MediaTools.EncryptedMusicHelper;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || !string.Equals(args[0], "decrypt", StringComparison.OrdinalIgnoreCase))
        {
            WriteResult(false, "", "", "用法：MediaTools.EncryptedMusicHelper decrypt --input <源路径> --output <输出临时路径> [--kgg-db <路径>]");
            return 2;
        }

        string? input = null;
        string? output = null;
        string? kggDb = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--input" && i + 1 < args.Length) input = args[++i];
            else if (args[i] == "--output" && i + 1 < args.Length) output = args[++i];
            else if (args[i] == "--kgg-db" && i + 1 < args.Length) kggDb = args[++i];
        }

        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output))
        {
            WriteResult(false, "", "", "缺少 --input 或 --output 参数。");
            return 2;
        }

        var options = new EncryptedMusicDecryptOptions
        {
            KggDatabasePath = string.IsNullOrWhiteSpace(kggDb) ? null : kggDb
        };

        var lastPercent = -1;
        var progress = new Progress<double>(p =>
        {
            int rounded = Math.Clamp((int)Math.Round(p), 0, 100);
            if (rounded != lastPercent)
            {
                lastPercent = rounded;
                Console.Out.WriteLine(JsonSerializer.Serialize(new { type = "progress", percent = rounded }));
                Console.Out.Flush();
            }
        });

        try
        {
            var outcome = await EncryptedMusicDecryptor.DecryptToTempFileAsync(
                input,
                output,
                options,
                progress,
                CancellationToken.None);
            WriteResult(outcome.Success, outcome.DetectedExtension, outcome.SchemeLabel, outcome.ErrorMessage);
            return outcome.Success ? 0 : 1;
        }
        catch (Exception ex)
        {
            WriteResult(false, "", "", ex.Message);
            return 1;
        }
    }

    private static void WriteResult(bool success, string detectedExtension, string schemeLabel, string errorMessage)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(new
        {
            type = "result",
            success,
            detectedExtension,
            schemeLabel,
            errorMessage
        }));
        Console.Out.Flush();
    }
}
