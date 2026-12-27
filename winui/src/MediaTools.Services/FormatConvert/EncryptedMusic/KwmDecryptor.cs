#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;

namespace MediaTools.Services.FormatConvert.EncryptedMusic;

/// <summary>
/// 酷我音乐 .kwm 还原实现（参考 Unlock Music MIT 原理独立实现）：
/// 解析 1024 字节头、由 0x18-0x1F 密钥生成 32 字节循环异或掩码，并兼容未加密直存的 kwm 文件。
/// </summary>
public static class KwmDecryptor
{
    private static readonly byte[] MagicHeader1 = "yeelion-kuwo-tme"u8.ToArray();
    private static readonly byte[] MagicHeader2 = Encoding.ASCII.GetBytes("yeelion-kuwo\0\0\0\0");
    private static readonly byte[] PredefinedKey = "MoOtOiTvINGwd2E6n0E1i7L5t2IoOoNk"u8.ToArray();
    private const int HeaderSize = 0x400;

    public static EncryptedDecryptOutcome Decrypt(
        Stream input,
        string outputTempPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!input.CanSeek)
            return EncryptedDecryptOutcome.Fail("输入流不支持定位，无法解析 KWM 文件。");

        input.Position = 0;
        long totalLength = input.Length;
        if (totalLength < 16)
            return EncryptedDecryptOutcome.Fail("KWM 文件长度不足或已损坏。");

        byte[] headerPrefix = new byte[Math.Min(64, totalLength)];
        if (!TryReadExact(input, headerPrefix))
            return EncryptedDecryptOutcome.Fail("无法读取 KWM 文件头。");

        // 部分酷我缓存文件本质是明文音频改后缀，直接按音频头原样还原
        if (AudioFormatSniffer.TrySniffExtension(headerPrefix, out string rawExt))
        {
            CopyStream(input, 0, totalLength, outputTempPath, null, progress, cancellationToken);
            return EncryptedDecryptOutcome.Ok(rawExt, "酷我 KWM（未加密原音频）");
        }

        if (totalLength <= HeaderSize)
            return EncryptedDecryptOutcome.Fail("KWM 文件头不完整或不含音频数据。");

        input.Position = 0;
        byte[] header = new byte[HeaderSize];
        if (!TryReadExact(input, header))
            return EncryptedDecryptOutcome.Fail("无法读取完整 KWM 文件头。");

        ReadOnlySpan<byte> magic = header.AsSpan(0, 16);
        if (!magic.SequenceEqual(MagicHeader1) && !magic.SequenceEqual(MagicHeader2))
            return EncryptedDecryptOutcome.Fail("不是受支持的酷我 KWM 文件头，可能是未知新版格式或文件已损坏。");

        byte[] mask = GenerateMask(header.AsSpan(0x18, 8));
        string headerExtHint = ParseHeaderExtensionHint(header.AsSpan(0x30, 8));

        // 预先验证解密后的音频头部，绝不输出乱码假装成功
        byte[] probe = new byte[Math.Min(64, totalLength - HeaderSize)];
        input.Position = HeaderSize;
        if (!TryReadExact(input, probe))
            return EncryptedDecryptOutcome.Fail("KWM 文件音频区意外截断。");
        for (int i = 0; i < probe.Length; i++) probe[i] ^= mask[i & 0x1F];

        string detectedExt;
        if (!AudioFormatSniffer.TrySniffExtension(probe, out detectedExt))
        {
            // 若头部声明的是 mp3 但文件以 0 填充开头，再前探 4KB 寻找音频同步帧
            if (!TrySniffWithScan(input, HeaderSize, totalLength, mask, out detectedExt))
            {
                return EncryptedDecryptOutcome.Fail(
                    "酷我 KWM 解密后未能识别有效音频头（可能为酷我新版 KWMv2 加密，当前版本暂不支持该变体）。");
            }
        }

        if (string.IsNullOrEmpty(detectedExt) && !string.IsNullOrEmpty(headerExtHint))
            detectedExt = headerExtHint;

        CopyStream(input, HeaderSize, totalLength - HeaderSize, outputTempPath, mask, progress, cancellationToken);
        return EncryptedDecryptOutcome.Ok(detectedExt, "酷我 KWM");
    }

    internal static byte[] GenerateMask(ReadOnlySpan<byte> keyBytes)
    {
        ulong keyInt = BinaryPrimitives.ReadUInt64LittleEndian(keyBytes);
        string keyStr = keyInt.ToString(System.Globalization.CultureInfo.InvariantCulture);
        byte[] padded = new byte[32];
        if (keyStr.Length > 0)
        {
            for (int i = 0; i < 32; i++)
                padded[i] = (byte)keyStr[i % keyStr.Length];
        }

        byte[] mask = new byte[32];
        for (int i = 0; i < 32; i++)
            mask[i] = (byte)(PredefinedKey[i] ^ padded[i]);
        return mask;
    }

    private static string ParseHeaderExtensionHint(ReadOnlySpan<byte> slice)
    {
        string raw = Encoding.ASCII.GetString(slice).TrimEnd('\0').Trim().ToLowerInvariant();
        int idx = 0;
        while (idx < raw.Length && char.IsDigit(raw[idx])) idx++;
        if (idx >= raw.Length) return string.Empty;
        string ext = raw[idx..];
        return ext is "mp3" or "flac" or "ogg" or "m4a" or "wav" or "ape" or "wma" or "aac" ? "." + ext : string.Empty;
    }

    private static bool TrySniffWithScan(Stream input, long audioStart, long totalLength, byte[] mask, out string extension)
    {
        extension = string.Empty;
        int len = (int)Math.Min(4096, totalLength - audioStart);
        if (len < 16) return false;
        byte[] sample = new byte[len];
        input.Position = audioStart;
        if (!TryReadExact(input, sample)) return false;
        for (int i = 0; i < sample.Length; i++) sample[i] ^= mask[i & 0x1F];

        for (int offset = 0; offset <= sample.Length - 16; offset++)
        {
            if (sample[offset] == 0) continue;
            return AudioFormatSniffer.TrySniffExtension(sample.AsSpan(offset), out extension);
        }
        return false;
    }

    private static void CopyStream(
        Stream input,
        long startOffset,
        long audioLength,
        string outputTempPath,
        byte[]? mask,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        input.Position = startOffset;
        byte[] buffer = new byte[65536];
        long processed = 0;
        using var output = new FileStream(outputTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        while (processed < audioLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, audioLength - processed);
            int read = input.Read(buffer, 0, toRead);
            if (read <= 0) break;
            if (mask is not null)
            {
                for (int i = 0; i < read; i++)
                    buffer[i] ^= mask[(int)((processed + i) & 0x1F)];
            }
            output.Write(buffer, 0, read);
            processed += read;
            if (audioLength > 0)
                progress?.Report(Math.Clamp((double)processed / audioLength * 100.0, 0.0, 100.0));
        }
        output.Flush();
    }

    private static bool TryReadExact(Stream stream, Span<byte> target)
    {
        int total = 0;
        while (total < target.Length)
        {
            int read = stream.Read(target.Slice(total));
            if (read <= 0) return false;
            total += read;
        }
        return true;
    }
}
