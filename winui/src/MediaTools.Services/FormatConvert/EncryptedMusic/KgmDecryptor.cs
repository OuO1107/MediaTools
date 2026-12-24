#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MediaTools.Services.FormatConvert.EncryptedMusic;

/// <summary>
/// 酷狗音乐 .kgm / .kgma / .vpr / .kge / .kgg 还原实现（参考 Unlock Music MIT 原理独立实现）：
/// - KGM v3（含 .kgm/.kgma/.vpr/.kge，含 VPR 掩码差值兼容）
/// - KGM v5 / .kgg（结合本机 KGMusicV3.db 解密查 ekey + QMC2 流还原）
/// </summary>
public static class KgmDecryptor
{
    internal static readonly byte[] KgmMagic =
    {
        0x7C, 0xD5, 0x32, 0xEB, 0x86, 0x02, 0x7F, 0x4B,
        0xA8, 0xAF, 0xA6, 0x8E, 0x0F, 0xFF, 0x99, 0x14
    };
    internal static readonly byte[] VprMagic =
    {
        0x05, 0x28, 0xBC, 0x96, 0xE9, 0xE4, 0x5A, 0x43,
        0x91, 0xAA, 0xBD, 0xD0, 0x7A, 0xF5, 0x36, 0x31
    };
    private static readonly byte[] VprMaskDiff =
    {
        0x25, 0xDF, 0xE8, 0xA6, 0x75, 0x1E, 0x75, 0x0E,
        0x2F, 0x80, 0xF3, 0x2D, 0xB8, 0xB6, 0xE3, 0x11,
        0x00
    };
    internal static readonly byte[] V3Slot1Key = { 0x6C, 0x2C, 0x2F, 0x27 };

    public static EncryptedDecryptOutcome Decrypt(
        Stream input,
        string sourcePath,
        string outputTempPath,
        string? explicitKggDbPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!input.CanSeek)
            return EncryptedDecryptOutcome.Fail("输入流不支持定位，无法解析酷狗加密文件。");

        input.Position = 0;
        long fileSize = input.Length;
        if (fileSize < 0x44)
            return EncryptedDecryptOutcome.Fail("酷狗文件长度不足或已损坏。");

        byte[] header = new byte[0x48];
        int headerRead = input.Read(header, 0, Math.Min(header.Length, (int)Math.Min(fileSize, header.Length)));
        if (headerRead < 0x3C)
            return EncryptedDecryptOutcome.Fail("无法读取酷狗文件头。");

        bool isKgm = header.AsSpan(0, 16).SequenceEqual(KgmMagic);
        bool isVpr = header.AsSpan(0, 16).SequenceEqual(VprMagic);
        if (!isKgm && !isVpr)
            return EncryptedDecryptOutcome.Fail("不是有效的酷狗 KGM / VPR / KGG 文件（文件头魔数不匹配）。");

        uint audioOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x10, 4));
        uint cryptoVersion = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x14, 4));
        uint cryptoSlot = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x18, 4));

        if (audioOffset >= fileSize)
            return EncryptedDecryptOutcome.Fail("酷狗文件音频偏移超出文件范围。");

        long audioLength = fileSize - audioOffset;

        if (cryptoVersion == 3)
        {
            if (cryptoSlot != 1)
                return EncryptedDecryptOutcome.Fail($"不支持的酷狗 v3 加密槽位（slot={cryptoSlot}）。");

            byte[] slotBox = KugouMd5(V3Slot1Key);
            byte[] fileBox = new byte[17];
            KugouMd5(header.AsSpan(0x2C, 16)).CopyTo(fileBox, 0);
            fileBox[16] = 0x6B;

            // 先试标准 v3；若是 VPR 且标准 v3 无法嗅探有效音频头，再试叠加 VprMaskDiff
            bool applyVprDiff = false;
            if (!TryProbeV3(input, audioOffset, audioLength, slotBox, fileBox, false, out string detectedExt))
            {
                if (isVpr && TryProbeV3(input, audioOffset, audioLength, slotBox, fileBox, true, out detectedExt))
                {
                    applyVprDiff = true;
                }
                else
                {
                    return EncryptedDecryptOutcome.Fail("酷狗 v3 解密后未能识别有效音频头，文件可能已损坏或属于未知变体。");
                }
            }

            DecryptV3Stream(input, audioOffset, audioLength, outputTempPath, slotBox, fileBox, applyVprDiff, progress, cancellationToken);
            return EncryptedDecryptOutcome.Ok(detectedExt, isVpr ? "酷狗 VPR" : "酷狗 KGM v3");
        }

        if (cryptoVersion == 5)
        {
            if (headerRead < 0x48)
                return EncryptedDecryptOutcome.Fail("酷狗 KGG (v5) 文件头不完整。");

            uint audioHashLen = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0x44, 4));
            if (audioHashLen == 0 || audioHashLen > 256 || 0x48L + audioHashLen > fileSize)
                return EncryptedDecryptOutcome.Fail("酷狗 KGG (v5) audio_hash 长度无效。");

            input.Position = 0x48;
            byte[] hashBytes = new byte[audioHashLen];
            if (!TryReadExact(input, hashBytes))
                return EncryptedDecryptOutcome.Fail("无法读取酷狗 KGG (v5) audio_hash。");

            string audioHash = Encoding.ASCII.GetString(hashBytes).TrimEnd('\0').Trim();
            if (string.IsNullOrWhiteSpace(audioHash))
                return EncryptedDecryptOutcome.Fail("酷狗 KGG (v5) 缺少 audio_hash。");

            string? dbPath = !string.IsNullOrWhiteSpace(explicitKggDbPath)
                ? explicitKggDbPath
                : KugouDbReader.FindDefaultDatabasePath(sourcePath);

            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
                return EncryptedDecryptOutcome.Fail("未找到本地酷狗密钥库 KGMusicV3.db（KGG 需在本机酷狗客户端下载或播放过该歌曲）。");

            if (!KugouDbReader.TryReadEKeys(dbPath, out Dictionary<string, string> keys, out string? dbError))
                return EncryptedDecryptOutcome.Fail(dbError ?? "读取本地酷狗密钥库失败。");

            if (!keys.TryGetValue(audioHash, out string? ekey) || string.IsNullOrWhiteSpace(ekey))
                return EncryptedDecryptOutcome.Fail($"本地酷狗密钥库中未找到该曲目的密钥记录（请先在本机酷狗客户端播放一次）。");

            if (!QmcDecryptor.TryCreateCipherFromEKey(ekey, out QmcDecryptor.IQmcStreamCipher? cipher, out string? keyErr)
                || cipher is null)
                return EncryptedDecryptOutcome.Fail("酷狗 KGG 密钥解析失败：" + (keyErr ?? "未知错误"));

            // 校验音频头
            int probeLen = (int)Math.Min(64, audioLength);
            byte[] probe = new byte[probeLen];
            input.Position = audioOffset;
            if (!TryReadExact(input, probe))
                return EncryptedDecryptOutcome.Fail("无法读取酷狗 KGG 音频头部。");
            cipher.Decrypt(probe, 0);
            if (!AudioFormatSniffer.TrySniffExtension(probe, out string detectedExt))
                return EncryptedDecryptOutcome.Fail("酷狗 KGG 解密后未识别出有效音频头（密钥不匹配或文件已损坏）。");

            input.Position = audioOffset;
            byte[] buffer = new byte[65536];
            long processed = 0;
            using (var output = new FileStream(outputTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                while (processed < audioLength)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(buffer.Length, audioLength - processed);
                    int read = input.Read(buffer, 0, toRead);
                    if (read <= 0) break;
                    cipher.Decrypt(buffer.AsSpan(0, read), processed);
                    output.Write(buffer, 0, read);
                    processed += read;
                    if (audioLength > 0)
                        progress?.Report(Math.Clamp((double)processed / audioLength * 100.0, 0.0, 100.0));
                }
                output.Flush();
            }

            return EncryptedDecryptOutcome.Ok(detectedExt, "酷狗 KGG (v5)");
        }

        return EncryptedDecryptOutcome.Fail($"不支持的酷狗加密版本（version={cryptoVersion}）。");
    }

    internal static byte[] KugouMd5(ReadOnlySpan<byte> input)
    {
        byte[] digest = MD5.HashData(input);
        byte[] result = new byte[16];
        for (int i = 0; i < 16; i += 2)
        {
            result[i] = digest[14 - i];
            result[i + 1] = digest[14 - i + 1];
        }
        return result;
    }

    private static bool TryProbeV3(
        Stream input,
        long audioOffset,
        long audioLength,
        byte[] slotBox,
        byte[] fileBox,
        bool applyVprDiff,
        out string detectedExt)
    {
        detectedExt = string.Empty;
        int len = (int)Math.Min(64, audioLength);
        if (len < 4) return false;
        byte[] probe = new byte[len];
        input.Position = audioOffset;
        if (!TryReadExact(input, probe)) return false;
        DecryptV3Chunk(probe, 0, slotBox, fileBox, applyVprDiff);
        return AudioFormatSniffer.TrySniffExtension(probe, out detectedExt);
    }

    private static void DecryptV3Stream(
        Stream input,
        long audioOffset,
        long audioLength,
        string outputTempPath,
        byte[] slotBox,
        byte[] fileBox,
        bool applyVprDiff,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        input.Position = audioOffset;
        byte[] buffer = new byte[65536];
        long processed = 0;
        using var output = new FileStream(outputTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        while (processed < audioLength)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, audioLength - processed);
            int read = input.Read(buffer, 0, toRead);
            if (read <= 0) break;
            DecryptV3Chunk(buffer.AsSpan(0, read), processed, slotBox, fileBox, applyVprDiff);
            output.Write(buffer, 0, read);
            processed += read;
            if (audioLength > 0)
                progress?.Report(Math.Clamp((double)processed / audioLength * 100.0, 0.0, 100.0));
        }
        output.Flush();
    }

    private static void DecryptV3Chunk(Span<byte> chunk, long offset, byte[] slotBox, byte[] fileBox, bool applyVprDiff)
    {
        for (int i = 0; i < chunk.Length; i++)
        {
            long pos = offset + i;
            byte b = chunk[i];
            b ^= fileBox[(int)(pos % fileBox.Length)];
            b ^= (byte)(b << 4);
            b ^= slotBox[(int)(pos % slotBox.Length)];
            uint uPos = (uint)pos;
            b ^= (byte)(uPos ^ (uPos >> 8) ^ (uPos >> 16) ^ (uPos >> 24));
            if (applyVprDiff)
                b ^= VprMaskDiff[(int)(pos % VprMaskDiff.Length)];
            chunk[i] = b;
        }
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
