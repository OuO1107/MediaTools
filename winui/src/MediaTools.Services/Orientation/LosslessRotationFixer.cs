#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Orientation;

public sealed record RotationFixResult(bool Success, string SourcePath, string CopyPath, string Message);

/// <summary>对暂存副本无重编码改写旋转矩阵，保持输入字节不变。</summary>
/// <remarks>
/// ffmpeg.exe 是**可选**依赖：干净电脑上没有它时构造依然成功，只有真正需要
/// “无损修正错误旋转标签”时才在 <see cref="FixCopyAsync"/> 里给出明确原因。
/// </remarks>
public sealed class LosslessRotationFixer
{
    private readonly string _ffmpeg;
    public LosslessRotationFixer(string? ffmpegPath)
        => _ffmpeg = string.IsNullOrWhiteSpace(ffmpegPath) ? string.Empty : Path.GetFullPath(ffmpegPath);

    public bool IsAvailable => _ffmpeg.Length > 0 && File.Exists(_ffmpeg);

    public async Task<RotationFixResult> FixCopyAsync(string source, string destination,
        CancellationToken cancellation = default, int rotation = 0)
    {
        source = Path.GetFullPath(source);
        destination = Path.GetFullPath(destination);
        if (rotation is not (0 or 90 or 180 or 270)) throw new ArgumentOutOfRangeException(nameof(rotation));
        if (_ffmpeg.Length == 0) throw new FileNotFoundException("找不到 FFmpeg 程序，无法做无损旋转修正；可关闭该开关后重试。", "ffmpeg.exe");
        if (!File.Exists(_ffmpeg)) throw new FileNotFoundException("找不到 FFmpeg 程序。", _ffmpeg);        if (!File.Exists(source)) throw new FileNotFoundException("源文件不存在。", source);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("修正副本目标已存在，拒绝覆盖。");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".rotation-fix-" + Guid.NewGuid().ToString("N") + ".mp4");
        try
        {
            var start = new ProcessStartInfo(_ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "-nostdin", "-v", "error", "-noautorotate", "-display_rotation:v:0", rotation.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "-i", source, "-map", "0", "-c", "copy", "-metadata:s:v:0", "rotate=" + rotation, "-n", temporary }
            };
            using var process = new Process { StartInfo = start };
            process.Start();
            Task<string> stderr = process.StandardError.ReadToEndAsync(cancellation);
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(temporary))
                return new(false, source, destination, "FFmpeg stream-copy 失败：" + await stderr.ConfigureAwait(false));
            File.Move(temporary, destination, overwrite: false);
            return new(true, source, destination, "分类副本已无重编码地清除旋转标签。");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
