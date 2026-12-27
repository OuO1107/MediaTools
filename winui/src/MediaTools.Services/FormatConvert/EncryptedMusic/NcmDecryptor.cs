#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace MediaTools.Services.FormatConvert.EncryptedMusic;

/// <summary>
/// 网易云音乐 .ncm 还原实现（参考 Unlock Music MIT 原理独立实现）：
/// 校验魔数、AES-128-ECB 解开 RC4 密钥盒、解析可选元数据与封面偏移、按流式块无损还原原始音频。
/// </summary>
public static class NcmDecryptor
{
    private static readonly byte[] MagicHeader = "CTENFDAM"u8.ToArray();
    private static readonly byte[] CoreKey =
    {
        0x68, 0x7A, 0x48, 0x52, 0x41, 0x6D, 0x73, 0x6F,
        0x35, 0x6B, 0x49, 0x6E, 0x62, 0x61, 0x78, 0x57
    };
    private static readonly byte[] MetaKey =
    {
        0x23, 0x31, 0x34, 0x6C, 0x6A, 0x6B, 0x5F, 0x21,
        0x5C, 0x5D, 0x26, 0x30, 0x55, 0x3C, 0x27, 0x28
    };

    public static EncryptedDecryptOutcome Decrypt(
        Stream input,
        string outputTempPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!input.CanSeek)
            return EncryptedDecryptOutcome.Fail("输入流不支持定位，无法解析 NCM 文件。");

        input.Position = 0;
        long totalLength = input.Length;
        if (totalLength < 32)
            return EncryptedDecryptOutcome.Fail("NCM 文件长度不足或已损坏。");

        Span<byte> magic = stackalloc byte[8];
        if (!TryReadExact(input, magic) || !magic.SequenceEqual(MagicHeader))
            return EncryptedDecryptOutcome.Fail("不是有效的网易云 NCM 文件（文件头不匹配）。");

        // 跳过 2 字节保留间隔
        input.Seek(2, SeekOrigin.Current);

        if (!TryReadUInt32Le(input, out uint keyLen) || keyLen == 0 || keyLen > 64 * 1024)
            return EncryptedDecryptOutcome.Fail("NCM 密钥区长度无效或文件已损坏。");

        byte[] keyCipher = new byte[keyLen];
        if (!TryReadExact(input, keyCipher))
            return EncryptedDecryptOutcome.Fail("NCM 文件在密钥区意外截断。");
        for (int i = 0; i < keyCipher.Length; i++) keyCipher[i] ^= 0x64;

        byte[] rc4Key;
        try
        {
            byte[] plainKey = DecryptAesEcb(keyCipher, CoreKey);
            if (plainKey.Length <= 17)
                return EncryptedDecryptOutcome.Fail("NCM 密钥区解密结果过短。");
            rc4Key = plainKey[17..]; // 去掉 "neteasecloudmusic" 前缀
        }
        catch (CryptographicException)
        {
            return EncryptedDecryptOutcome.Fail("NCM 密钥区解密失败，文件可能已损坏。");
        }

        byte[] keyBox = BuildKeyBox(rc4Key);

        // 读取可选元数据区（解析 format 提示，但不因元数据缺失阻断音频还原）
        string? metaFormatHint = null;
        if (!TryReadUInt32Le(input, out uint metaLen) || metaLen > 16 * 1024 * 1024)
            return EncryptedDecryptOutcome.Fail("NCM 元数据区长度无效或文件已损坏。");
        if (metaLen > 0)
        {
            byte[] metaRaw = new byte[metaLen];
            if (!TryReadExact(input, metaRaw))
                return EncryptedDecryptOutcome.Fail("NCM 文件在元数据区意外截断。");
            metaFormatHint = TryParseMetaFormat(metaRaw);
        }

        // 跳过 5 字节（4 字节 CRC + 1 字节保留），再读封面帧长度和封面长度
        if (input.Position + 13 > totalLength)
            return EncryptedDecryptOutcome.Fail("NCM 文件在封面区意外截断。");

        input.Seek(5, SeekOrigin.Current);
        if (!TryReadUInt32Le(input, out uint coverFrameLen))
            return EncryptedDecryptOutcome.Fail("无法读取 NCM 封面帧长度。");
        long coverFrameStart = input.Position;
        if (!TryReadUInt32Le(input, out uint coverLen))
            return EncryptedDecryptOutcome.Fail("无法读取 NCM 封面长度。");

        // 兼容新旧两种封面帧布局：
        // - 新版扩展帧：coverFrameStart + coverFrameLen + 4
        // - 旧版经典帧（coverFrameLen == 0）：coverFrameStart + 4 + coverLen
        long candidateNew = coverFrameStart + coverFrameLen + 4L;
        long candidateLegacy = coverFrameStart + 4L + coverLen;
        long audioStart = ResolveAudioStart(input, totalLength, keyBox, candidateNew, candidateLegacy, out string sniffedExt);

        if (audioStart < 0 || audioStart >= totalLength)
            return EncryptedDecryptOutcome.Fail("无法定位 NCM 音频数据起始位置，文件可能已损坏。");

        if (string.IsNullOrEmpty(sniffedExt))
        {
            if (!string.IsNullOrWhiteSpace(metaFormatHint))
                sniffedExt = metaFormatHint.StartsWith('.') ? metaFormatHint : "." + metaFormatHint;
            else
                return EncryptedDecryptOutcome.Fail("NCM 解密后未识别出有效音频头，文件可能不完整或加密版本不受支持。");
        }

        long audioLength = totalLength - audioStart;
        input.Position = audioStart;

        byte[] buffer = new byte[65536];
        long processed = 0;
        using (var output = new FileStream(outputTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
        {
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i < read; i++)
                {
                    buffer[i] ^= keyBox[(processed + i) & 0xFF];
                }
                output.Write(buffer, 0, read);
                processed += read;
                if (audioLength > 0)
                    progress?.Report(Math.Clamp((double)processed / audioLength * 100.0, 0.0, 100.0));
            }
            output.Flush();
        }

        return EncryptedDecryptOutcome.Ok(sniffedExt, "网易云 NCM");
    }

    private static long ResolveAudioStart(
        Stream input,
        long totalLength,
        byte[] keyBox,
        long primaryCandidate,
        long secondaryCandidate,
        out string extension)
    {
        extension = string.Empty;
        Span<long> candidates = stackalloc long[] { primaryCandidate, secondaryCandidate };
        byte[] probe = new byte[64];

        for (int c = 0; c < candidates.Length; c++)
        {
            long pos = candidates[c];
            if (pos < 0 || pos >= totalLength) continue;
            if (c > 0 && pos == candidates[0]) continue;

            input.Position = pos;
            int read = input.Read(probe, 0, probe.Length);
            if (read < 4) continue;
            for (int i = 0; i < read; i++) probe[i] ^= keyBox[i & 0xFF];

            if (AudioFormatSniffer.TrySniffExtension(probe.AsSpan(0, read), out extension))
                return pos;
        }

        // 若两种标准偏移都没直接嗅探到魔数，回退到合理范围内的主候选以便元数据兜底判断
        if (primaryCandidate >= 0 && primaryCandidate < totalLength && primaryCandidate >= secondaryCandidate)
            return primaryCandidate;
        if (secondaryCandidate >= 0 && secondaryCandidate < totalLength)
            return secondaryCandidate;
        return -1;
    }

    internal static byte[] BuildKeyBox(ReadOnlySpan<byte> key)
    {
        byte[] box = new byte[256];
        for (int i = 0; i < 256; i++) box[i] = (byte)i;

        byte j = 0;
        for (int i = 0; i < 256; i++)
        {
            byte swap = box[i];
            j = (byte)((swap + j + key[i % key.Length]) & 0xFF);
            box[i] = box[j];
            box[j] = swap;
        }

        byte[] lookup = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            byte idx = (byte)((i + 1) & 0xFF);
            byte si = box[idx];
            byte sj = box[(idx + si) & 0xFF];
            lookup[i] = box[(si + sj) & 0xFF];
        }
        return lookup;
    }

    private static string? TryParseMetaFormat(byte[] metaRaw)
    {
        try
        {
            if (metaRaw.Length <= 22) return null;
            for (int i = 0; i < metaRaw.Length; i++) metaRaw[i] ^= 0x63;
            string b64 = Encoding.ASCII.GetString(metaRaw, 22, metaRaw.Length - 22).Trim();
            byte[] encrypted = Convert.FromBase64String(b64);
            byte[] decrypted = DecryptAesEcb(encrypted, MetaKey);
            int sep = Array.IndexOf(decrypted, (byte)':');
            if (sep < 0 || sep + 1 >= decrypted.Length) return null;
            using JsonDocument doc = JsonDocument.Parse(decrypted.AsMemory(sep + 1));
            if (doc.RootElement.TryGetProperty("format", out JsonElement formatEl))
            {
                string? fmt = formatEl.GetString()?.Trim().ToLowerInvariant();
                if (fmt is "mp3" or "flac" or "ogg" or "m4a" or "wav") return fmt;
            }
        }
        catch
        {
            // 元数据损坏或结构差异不影响按音频头嗅探还原
        }
        return null;
    }

    internal static byte[] DecryptAesEcb(byte[] cipherText, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using ICryptoTransform decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(cipherText, 0, cipherText.Length);
    }

    internal static byte[] EncryptAesEcbForTest(byte[] plainText, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using ICryptoTransform encryptor = aes.CreateEncryptor();
        return encryptor.TransformFinalBlock(plainText, 0, plainText.Length);
    }

    private static bool TryReadUInt32Le(Stream stream, out uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        if (!TryReadExact(stream, buf))
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadUInt32LittleEndian(buf);
        return true;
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
