#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace MediaTools.Services.FormatConvert.EncryptedMusic;

/// <summary>
/// QQ 音乐全系列还原实现（参考 Unlock Music MIT 原理独立实现）：
/// - QMC1 静态映射表（qmc0/qmc2/qmc3/qmc4/qmc6/qmc8/qmcflac/qmcogg/tkm/bkc*/微云十六进制后缀）
/// - QMC2 动态密钥（mflac/mflac0/mgg/mgg1/mggl/mmp4 等，含 V1/V2 TC-TEA 密钥派生、Map 与 RC4 流加密、QTag/长度尾标/musicex）
/// - TM 系列（tm0/tm2/tm3/tm6）
/// </summary>
public static class QmcDecryptor
{
    private const uint TeaDelta = 0x9E3779B9u;
    private static readonly byte[] V2KeyPrefix = "QQMusic EncV2,Key:"u8.ToArray();
    private static readonly byte[] DeriveV2Key1 =
    {
        0x33, 0x38, 0x36, 0x5A, 0x4A, 0x59, 0x21, 0x40,
        0x23, 0x2A, 0x24, 0x25, 0x5E, 0x26, 0x29, 0x28
    };
    private static readonly byte[] DeriveV2Key2 =
    {
        0x2A, 0x2A, 0x23, 0x21, 0x28, 0x23, 0x24, 0x25,
        0x26, 0x5E, 0x61, 0x31, 0x63, 0x5A, 0x2C, 0x54
    };

    private static readonly byte[] StaticCipherBox =
    {
        0x77, 0x48, 0x32, 0x73, 0xDE, 0xF2, 0xC0, 0xC8, 0x95, 0xEC, 0x30, 0xB2, 0x51, 0xC3, 0xE1, 0xA0,
        0x9E, 0xE6, 0x9D, 0xCF, 0xFA, 0x7F, 0x14, 0xD1, 0xCE, 0xB8, 0xDC, 0xC3, 0x4A, 0x67, 0x93, 0xD6,
        0x28, 0xC2, 0x91, 0x70, 0xCA, 0x8D, 0xA2, 0xA4, 0xF0, 0x08, 0x61, 0x90, 0x7E, 0x6F, 0xA2, 0xE0,
        0xEB, 0xAE, 0x3E, 0xB6, 0x67, 0xC7, 0x92, 0xF4, 0x91, 0xB5, 0xF6, 0x6C, 0x5E, 0x84, 0x40, 0xF7,
        0xF3, 0x1B, 0x02, 0x7F, 0xD5, 0xAB, 0x41, 0x89, 0x28, 0xF4, 0x25, 0xCC, 0x52, 0x11, 0xAD, 0x43,
        0x68, 0xA6, 0x41, 0x8B, 0x84, 0xB5, 0xFF, 0x2C, 0x92, 0x4A, 0x26, 0xD8, 0x47, 0x6A, 0x7C, 0x95,
        0x61, 0xCC, 0xE6, 0xCB, 0xBB, 0x3F, 0x47, 0x58, 0x89, 0x75, 0xC3, 0x75, 0xA1, 0xD9, 0xAF, 0xCC,
        0x08, 0x73, 0x17, 0xDC, 0xAA, 0x9A, 0xA2, 0x16, 0x41, 0xD8, 0xA2, 0x06, 0xC6, 0x8B, 0xFC, 0x66,
        0x34, 0x9F, 0xCF, 0x18, 0x23, 0xA0, 0x0A, 0x74, 0xE7, 0x2B, 0x27, 0x70, 0x92, 0xE9, 0xAF, 0x37,
        0xE6, 0x8C, 0xA7, 0xBC, 0x62, 0x65, 0x9C, 0xC2, 0x08, 0xC9, 0x88, 0xB3, 0xF3, 0x43, 0xAC, 0x74,
        0x2C, 0x0F, 0xD4, 0xAF, 0xA1, 0xC3, 0x01, 0x64, 0x95, 0x4E, 0x48, 0x9F, 0xF4, 0x35, 0x78, 0x95,
        0x7A, 0x39, 0xD6, 0x6A, 0xA0, 0x6D, 0x40, 0xE8, 0x4F, 0xA8, 0xEF, 0x11, 0x1D, 0xF3, 0x1B, 0x3F,
        0x3F, 0x07, 0xDD, 0x6F, 0x5B, 0x19, 0x30, 0x19, 0xFB, 0xEF, 0x0E, 0x37, 0xF0, 0x0E, 0xCD, 0x16,
        0x49, 0xFE, 0x53, 0x47, 0x13, 0x1A, 0xBD, 0xA4, 0xF1, 0x40, 0x19, 0x60, 0x0E, 0xED, 0x68, 0x09,
        0x06, 0x5F, 0x4D, 0xCF, 0x3D, 0x1A, 0xFE, 0x20, 0x77, 0xE4, 0xD9, 0xDA, 0xF9, 0xA4, 0x2B, 0x76,
        0x1C, 0x71, 0xDB, 0x00, 0xBC, 0xFD, 0x0C, 0x6C, 0xA5, 0x47, 0xF7, 0xF6, 0x00, 0x79, 0x4A, 0x11
    };

    private static readonly byte[] TmMagicHeader = { 0x51, 0x51, 0x4D, 0x55 }; // "QQMU"
    private static readonly byte[] TmReplaceHeader = { 0x00, 0x00, 0x00, 0x20, 0x66, 0x74, 0x79, 0x70 };

    public static EncryptedDecryptOutcome DecryptTm(
        Stream input,
        string outputTempPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!input.CanSeek)
            return EncryptedDecryptOutcome.Fail("输入流不支持定位，无法解析 TM 文件。");

        input.Position = 0;
        long totalLength = input.Length;
        if (totalLength < 16)
            return EncryptedDecryptOutcome.Fail("TM 文件长度不足或已损坏。");

        byte[] header = new byte[Math.Min(64, totalLength)];
        if (!TryReadExact(input, header))
            return EncryptedDecryptOutcome.Fail("无法读取 TM 文件头。");

        bool replaceM4a = header.AsSpan(0, 4).SequenceEqual(TmMagicHeader);
        string detectedExt;
        if (replaceM4a)
        {
            detectedExt = ".m4a";
        }
        else if (!AudioFormatSniffer.TrySniffExtension(header, out detectedExt))
        {
            return EncryptedDecryptOutcome.Fail("不是有效的 QQ 音乐 TM 文件（未识别出 QQMU 头或有效音频格式）。");
        }

        input.Position = replaceM4a ? 8 : 0;
        byte[] buffer = new byte[65536];
        long processed = 0;
        using (var output = new FileStream(outputTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
        {
            if (replaceM4a)
            {
                output.Write(TmReplaceHeader, 0, TmReplaceHeader.Length);
                processed = 8;
            }
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
                processed += read;
                if (totalLength > 0)
                    progress?.Report(Math.Clamp((double)processed / totalLength * 100.0, 0.0, 100.0));
            }
            output.Flush();
        }

        return EncryptedDecryptOutcome.Ok(detectedExt, "QQ 音乐 TM");
    }

    public static EncryptedDecryptOutcome DecryptQmc(
        Stream input,
        string sourcePath,
        string outputTempPath,
        IReadOnlyDictionary<string, string>? externalEKeys,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!input.CanSeek)
            return EncryptedDecryptOutcome.Fail("输入流不支持定位，无法解析 QQ 音乐加密文件。");

        input.Position = 0;
        long fileSize = input.Length;
        if (fileSize < 16)
            return EncryptedDecryptOutcome.Fail("文件长度不足，无法识别为有效 QQ 音乐加密音频。");

        // 检查是否已经是未加密的标准音频
        byte[] plainProbe = new byte[Math.Min(64, fileSize)];
        if (TryReadExact(input, plainProbe) && AudioFormatSniffer.TrySniffExtension(plainProbe, out string plainExt))
        {
            CopyWithCipher(input, fileSize, outputTempPath, null, progress, cancellationToken);
            return EncryptedDecryptOutcome.Ok(plainExt, "QQ 音乐（未加密原音频）");
        }

        // 读取末尾 4 字节尾标
        input.Position = fileSize - 4;
        byte[] suffix = new byte[4];
        if (!TryReadExact(input, suffix))
            return EncryptedDecryptOutcome.Fail("无法读取文件尾标。");

        string suffixAscii = Encoding.ASCII.GetString(suffix);
        long audioLen = fileSize;
        IQmcStreamCipher? cipher = null;
        string? explicitError = null;
        string schemeLabel = "QQ 音乐 QMC";

        if (suffixAscii == "QTag")
        {
            if (TryParseQTag(input, fileSize, out byte[]? derivedKey, out long qtagAudioLen, out string? qtagErr))
            {
                audioLen = qtagAudioLen;
                cipher = CreateCipherFromDerivedKey(derivedKey!);
                schemeLabel = "QQ 音乐 QMC2 (QTag)";
            }
            else
            {
                explicitError = qtagErr ?? "QTag 尾标解析失败。";
            }
        }
        else if (suffixAscii == "STag")
        {
            if (TryLookupExternalKey(externalEKeys, Path.GetFileName(sourcePath), out string? extKey)
                && TryDeriveKey(Encoding.UTF8.GetBytes(extKey!), out byte[]? dk, out _))
            {
                audioLen = fileSize;
                cipher = CreateCipherFromDerivedKey(dk!);
                schemeLabel = "QQ 音乐 QMC2 (STag)";
            }
            else
            {
                explicitError = "该 QQ 音乐文件使用 STag 尾标（不含内置密钥），需本机 QQ 音乐外部密钥才能还原。";
            }
        }
        else if (suffix.AsSpan().SequenceEqual("cex\0"u8))
        {
            if (TryParseMusicExTag(input, fileSize, out long musicExAudioLen, out string? mediaFileName, out string? musicExErr))
            {
                audioLen = musicExAudioLen;
                if ((TryLookupExternalKey(externalEKeys, mediaFileName, out string? extKey)
                     || TryLookupExternalKey(externalEKeys, Path.GetFileName(sourcePath), out extKey))
                    && TryDeriveKey(Encoding.UTF8.GetBytes(extKey!), out byte[]? dk, out _))
                {
                    cipher = CreateCipherFromDerivedKey(dk!);
                    schemeLabel = "QQ 音乐 QMC2 (musicex)";
                }
                else
                {
                    explicitError = "该新版 QQ 音乐文件（musicex 尾标）未内置密钥，且未在本机找到对应密钥记录（新版客户端密钥由受保护 MMKV 管理）。";
                }
            }
            else
            {
                explicitError = musicExErr ?? "musicex 尾标解析失败。";
            }
        }
        else
        {
            // 先查外部密钥（如旧版无尾标文件）
            if (TryLookupExternalKey(externalEKeys, Path.GetFileName(sourcePath), out string? extKey)
                && TryDeriveKey(Encoding.UTF8.GetBytes(extKey!), out byte[]? extDerived, out _))
            {
                IQmcStreamCipher candidate = CreateCipherFromDerivedKey(extDerived!);
                if (TryValidateCipher(input, fileSize, candidate, out _))
                {
                    cipher = candidate;
                    audioLen = fileSize;
                    schemeLabel = "QQ 音乐 QMC2 (外部密钥)";
                }
            }

            // 再尝试末尾 4 字节 LE 长度前缀内嵌 ekey（常见 mflac / mgg）
            if (cipher is null)
            {
                uint rawKeyLen = BinaryPrimitives.ReadUInt32LittleEndian(suffix);
                if (rawKeyLen > 0 && rawKeyLen <= 0xFFFF && rawKeyLen + 4 < fileSize)
                {
                    long candidateAudioLen = fileSize - 4 - rawKeyLen;
                    input.Position = candidateAudioLen;
                    byte[] rawKeyBytes = new byte[rawKeyLen];
                    if (TryReadExact(input, rawKeyBytes))
                    {
                        ReadOnlySpan<byte> trimmed = TrimTrailingZeros(rawKeyBytes);
                        if (trimmed.Length >= 16 && TryDeriveKey(trimmed, out byte[]? derivedKey, out _))
                        {
                            IQmcStreamCipher candidate = CreateCipherFromDerivedKey(derivedKey!);
                            if (TryValidateCipher(input, candidateAudioLen, candidate, out _))
                            {
                                cipher = candidate;
                                audioLen = candidateAudioLen;
                                schemeLabel = derivedKey!.Length > 300 ? "QQ 音乐 QMC2 (RC4)" : "QQ 音乐 QMC2 (Map)";
                            }
                        }
                    }
                }
            }

            // 最后尝试 QMC1 静态表（qmc0/qmc3/qmcflac/qmcogg/tkm 等）
            if (cipher is null)
            {
                IQmcStreamCipher staticCipher = new StaticQmcCipher();
                if (TryValidateCipher(input, fileSize, staticCipher, out _))
                {
                    cipher = staticCipher;
                    audioLen = fileSize;
                    schemeLabel = "QQ 音乐 QMC1";
                }
            }
        }

        if (cipher is null)
        {
            return EncryptedDecryptOutcome.Fail(
                explicitError ?? "无法解开该 QQ 音乐加密文件：未匹配已知内置密钥或静态表，可能为新版无内嵌密钥格式。");
        }

        if (!TryValidateCipher(input, audioLen, cipher, out string detectedExt))
        {
            return EncryptedDecryptOutcome.Fail("QQ 音乐密钥校验未通过，解密结果不是有效音频头。");
        }

        CopyWithCipher(input, audioLen, outputTempPath, cipher, progress, cancellationToken);
        return EncryptedDecryptOutcome.Ok(detectedExt, schemeLabel);
    }

    public static bool TryCreateCipherFromEKey(string ekey, out IQmcStreamCipher? cipher, out string? error)
    {
        cipher = null;
        if (string.IsNullOrWhiteSpace(ekey))
        {
            error = "密钥为空。";
            return false;
        }
        if (!TryDeriveKey(Encoding.UTF8.GetBytes(ekey.Trim()), out byte[]? derivedKey, out error) || derivedKey is null)
            return false;
        cipher = CreateCipherFromDerivedKey(derivedKey);
        return true;
    }

    internal static IQmcStreamCipher CreateCipherFromDerivedKey(byte[] derivedKey)
    {
        if (derivedKey.Length > 300) return new Rc4QmcCipher(derivedKey);
        if (derivedKey.Length > 0) return new MapQmcCipher(derivedKey);
        return new StaticQmcCipher();
    }

    internal static bool TryDeriveKey(ReadOnlySpan<byte> rawKeyUtf8, out byte[]? derivedKey, out string? error)
    {
        derivedKey = null;
        error = null;
        try
        {
            string b64 = Encoding.ASCII.GetString(rawKeyUtf8).Trim();
            byte[] decoded = Convert.FromBase64String(b64);
            if (decoded.AsSpan().StartsWith(V2KeyPrefix))
            {
                if (!TryDeriveKeyV2(decoded.AsSpan(V2KeyPrefix.Length), out byte[]? v2Out, out error))
                    return false;
                decoded = v2Out!;
            }
            return TryDeriveKeyV1(decoded, out derivedKey, out error);
        }
        catch (FormatException)
        {
            error = "内嵌密钥 Base64 格式无效。";
            return false;
        }
        catch (Exception ex)
        {
            error = "密钥派生失败：" + ex.Message;
            return false;
        }
    }

    private static bool TryDeriveKeyV1(ReadOnlySpan<byte> rawKeyDec, out byte[]? result, out string? error)
    {
        result = null;
        error = null;
        if (rawKeyDec.Length < 16)
        {
            error = "密钥长度不足。";
            return false;
        }

        byte[] simpleKey = SimpleMakeKey(106, 8);
        byte[] teaKey = new byte[16];
        for (int i = 0; i < 8; i++)
        {
            teaKey[i << 1] = simpleKey[i];
            teaKey[(i << 1) + 1] = rawKeyDec[i];
        }

        if (!TryDecryptTencentTea(rawKeyDec.Slice(8), teaKey, out byte[]? decrypted, out error))
            return false;

        result = new byte[8 + decrypted!.Length];
        rawKeyDec.Slice(0, 8).CopyTo(result);
        decrypted.CopyTo(result.AsSpan(8));
        return true;
    }

    private static bool TryDeriveKeyV2(ReadOnlySpan<byte> raw, out byte[]? result, out string? error)
    {
        result = null;
        if (!TryDecryptTencentTea(raw, DeriveV2Key1, out byte[]? step1, out error)) return false;
        if (!TryDecryptTencentTea(step1!, DeriveV2Key2, out byte[]? step2, out error)) return false;
        try
        {
            string innerB64 = Encoding.ASCII.GetString(step2!).TrimEnd('\0').Trim();
            result = Convert.FromBase64String(innerB64);
            return true;
        }
        catch (FormatException)
        {
            error = "V2 密钥二级 Base64 解码失败。";
            return false;
        }
    }

    internal static byte[] SimpleMakeKey(byte salt, int length)
    {
        byte[] buf = new byte[length];
        for (int i = 0; i < length; i++)
        {
            double tmp = Math.Tan(salt + i * 0.1);
            buf[i] = (byte)(Math.Abs(tmp) * 100.0);
        }
        return buf;
    }

    internal static bool TryDecryptTencentTea(ReadOnlySpan<byte> input, ReadOnlySpan<byte> key, out byte[]? output, out string? error)
    {
        const int saltLen = 2;
        const int zeroLen = 7;
        output = null;
        error = null;

        if (input.Length < 16 || (input.Length & 7) != 0 || key.Length != 16)
        {
            error = "TC-TEA 密文或密钥长度无效。";
            return false;
        }

        uint k0 = BinaryPrimitives.ReadUInt32BigEndian(key.Slice(0, 4));
        uint k1 = BinaryPrimitives.ReadUInt32BigEndian(key.Slice(4, 4));
        uint k2 = BinaryPrimitives.ReadUInt32BigEndian(key.Slice(8, 4));
        uint k3 = BinaryPrimitives.ReadUInt32BigEndian(key.Slice(12, 4));

        Span<byte> dest = stackalloc byte[8];
        TeaDecryptBlock(input.Slice(0, 8), dest, k0, k1, k2, k3);

        int padLen = dest[0] & 0x07;
        int outLen = input.Length - 1 - padLen - saltLen - zeroLen;
        if (outLen < 0)
        {
            error = "TC-TEA 填充长度异常。";
            return false;
        }

        byte[] result = new byte[outLen];
        Span<byte> ivPrev = stackalloc byte[8];
        ivPrev.Clear();
        Span<byte> ivCur = stackalloc byte[8];
        input.Slice(0, 8).CopyTo(ivCur);

        int inPos = 8;
        int destIdx = 1 + padLen;

        bool NextBlock(Span<byte> d, Span<byte> prev, Span<byte> cur, ReadOnlySpan<byte> src, ref int pos, ref int idx)
        {
            if (pos + 8 > src.Length) return false;
            cur.CopyTo(prev);
            src.Slice(pos, 8).CopyTo(cur);
            for (int b = 0; b < 8; b++) d[b] ^= cur[b];
            TeaDecryptBlock(d, d, k0, k1, k2, k3);
            pos += 8;
            idx = 0;
            return true;
        }

        for (int i = 0; i < saltLen;)
        {
            if (destIdx < 8) { destIdx++; i++; }
            else if (!NextBlock(dest, ivPrev, ivCur, input, ref inPos, ref destIdx))
            {
                error = "TC-TEA 盐区越界。";
                return false;
            }
        }

        int outPos = 0;
        while (outPos < outLen)
        {
            if (destIdx < 8)
            {
                result[outPos++] = (byte)(dest[destIdx] ^ ivPrev[destIdx]);
                destIdx++;
            }
            else if (!NextBlock(dest, ivPrev, ivCur, input, ref inPos, ref destIdx))
            {
                error = "TC-TEA 数据区越界。";
                return false;
            }
        }

        for (int i = 0; i < zeroLen;)
        {
            if (destIdx < 8)
            {
                if (dest[destIdx] != ivPrev[destIdx])
                {
                    error = "TC-TEA 尾部零校验失败。";
                    return false;
                }
                destIdx++;
                i++;
            }
            else if (!NextBlock(dest, ivPrev, ivCur, input, ref inPos, ref destIdx))
            {
                error = "TC-TEA 尾部校验区越界。";
                return false;
            }
        }

        output = result;
        return true;
    }

    internal static byte[] EncryptTencentTeaForTest(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> key)
    {
        const int saltLen = 2;
        const int zeroLen = 7;
        uint k0 = BinaryPrimitives.ReadUInt32BigEndian(key.Slice(0, 4));
        uint k1 = BinaryPrimitives.ReadUInt32BigEndian(key.Slice(4, 4));
        uint k2 = BinaryPrimitives.ReadUInt32BigEndian(key.Slice(8, 4));
        uint k3 = BinaryPrimitives.ReadUInt32BigEndian(key.Slice(12, 4));

        int padLen = (plain.Length + 1 + saltLen + zeroLen) % 8;
        if (padLen != 0) padLen = 8 - padLen;

        int total = 1 + padLen + saltLen + plain.Length + zeroLen;
        byte[] buf = new byte[total];
        buf[0] = (byte)((0xA8) | (padLen & 0x07));
        for (int i = 1; i < 1 + padLen + saltLen; i++) buf[i] = (byte)(0x31 + i);
        plain.CopyTo(buf.AsSpan(1 + padLen + saltLen));
        // trailing 7 zeros already zeroed

        byte[] output = new byte[total];
        Span<byte> ivPrev = stackalloc byte[8];
        Span<byte> ivCur = stackalloc byte[8];
        Span<byte> block = stackalloc byte[8];
        ivPrev.Clear();
        ivCur.Clear();

        for (int pos = 0; pos < total; pos += 8)
        {
            for (int b = 0; b < 8; b++) block[b] = (byte)(buf[pos + b] ^ ivCur[b]);
            TeaEncryptBlock(block, block, k0, k1, k2, k3);
            for (int b = 0; b < 8; b++) block[b] ^= ivPrev[b];
            block.CopyTo(output.AsSpan(pos, 8));
            for (int b = 0; b < 8; b++) ivPrev[b] = (byte)(buf[pos + b] ^ ivCur[b]);
            block.CopyTo(ivCur);
        }
        return output;
    }

    private static void TeaDecryptBlock(ReadOnlySpan<byte> input, Span<byte> output, uint k0, uint k1, uint k2, uint k3)
    {
        uint v0 = BinaryPrimitives.ReadUInt32BigEndian(input.Slice(0, 4));
        uint v1 = BinaryPrimitives.ReadUInt32BigEndian(input.Slice(4, 4));
        uint sum = unchecked(TeaDelta * 16u);
        for (int i = 0; i < 16; i++)
        {
            v1 = unchecked(v1 - (((v0 << 4) + k2) ^ (v0 + sum) ^ ((v0 >> 5) + k3)));
            v0 = unchecked(v0 - (((v1 << 4) + k0) ^ (v1 + sum) ^ ((v1 >> 5) + k1)));
            sum = unchecked(sum - TeaDelta);
        }
        BinaryPrimitives.WriteUInt32BigEndian(output.Slice(0, 4), v0);
        BinaryPrimitives.WriteUInt32BigEndian(output.Slice(4, 4), v1);
    }

    private static void TeaEncryptBlock(ReadOnlySpan<byte> input, Span<byte> output, uint k0, uint k1, uint k2, uint k3)
    {
        uint v0 = BinaryPrimitives.ReadUInt32BigEndian(input.Slice(0, 4));
        uint v1 = BinaryPrimitives.ReadUInt32BigEndian(input.Slice(4, 4));
        uint sum = 0;
        for (int i = 0; i < 16; i++)
        {
            sum = unchecked(sum + TeaDelta);
            v0 = unchecked(v0 + (((v1 << 4) + k0) ^ (v1 + sum) ^ ((v1 >> 5) + k1)));
            v1 = unchecked(v1 + (((v0 << 4) + k2) ^ (v0 + sum) ^ ((v0 >> 5) + k3)));
        }
        BinaryPrimitives.WriteUInt32BigEndian(output.Slice(0, 4), v0);
        BinaryPrimitives.WriteUInt32BigEndian(output.Slice(4, 4), v1);
    }

    private static bool TryParseQTag(Stream input, long fileSize, out byte[]? derivedKey, out long audioLen, out string? error)
    {
        derivedKey = null;
        audioLen = 0;
        error = null;
        if (fileSize < 12)
        {
            error = "QTag 文件过小。";
            return false;
        }
        input.Position = fileSize - 8;
        Span<byte> lenBuf = stackalloc byte[4];
        if (!TryReadExact(input, lenBuf))
        {
            error = "无法读取 QTag 长度。";
            return false;
        }
        uint metaLen = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (metaLen == 0 || metaLen > 0xFFFF || metaLen + 8 >= fileSize)
        {
            error = "QTag 元数据长度无效。";
            return false;
        }
        audioLen = fileSize - 8 - metaLen;
        input.Position = audioLen;
        byte[] rawMeta = new byte[metaLen];
        if (!TryReadExact(input, rawMeta))
        {
            error = "无法读取 QTag 内容。";
            return false;
        }
        string[] items = Encoding.UTF8.GetString(rawMeta).Split(',');
        if (items.Length < 1 || string.IsNullOrWhiteSpace(items[0]))
        {
            error = "QTag 中未包含密钥字段。";
            return false;
        }
        return TryDeriveKey(Encoding.UTF8.GetBytes(items[0].Trim()), out derivedKey, out error);
    }

    private static bool TryParseMusicExTag(Stream input, long fileSize, out long audioLen, out string? mediaFileName, out string? error)
    {
        audioLen = 0;
        mediaFileName = null;
        error = null;
        if (fileSize < 16)
        {
            error = "musicex 尾标过短。";
            return false;
        }
        input.Position = fileSize - 16;
        Span<byte> tail = stackalloc byte[16];
        if (!TryReadExact(input, tail) || !tail.Slice(8, 8).SequenceEqual("musicex\0"u8))
        {
            error = "musicex 尾标魔数不匹配。";
            return false;
        }
        uint tagSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(0, 4));
        uint tagVersion = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(4, 4));
        if (tagVersion != 1 || tagSize < 0xC0 || tagSize >= fileSize)
        {
            error = $"不支持的 musicex 尾标版本（v{tagVersion}，长度 {tagSize}）。";
            return false;
        }
        audioLen = fileSize - tagSize;
        input.Position = audioLen;
        byte[] tagBytes = new byte[tagSize];
        if (!TryReadExact(input, tagBytes))
        {
            error = "无法读取 musicex 尾标内容。";
            return false;
        }
        mediaFileName = ReadUtf16LeAsciiString(tagBytes.AsSpan(0x48, Math.Min(100, tagBytes.Length - 0x48)));
        return true;
    }

    private static string ReadUtf16LeAsciiString(ReadOnlySpan<byte> span)
    {
        var sb = new StringBuilder();
        for (int i = 0; i + 1 < span.Length; i += 2)
        {
            ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(i, 2));
            if (ch == 0) break;
            sb.Append((char)ch);
        }
        return sb.ToString();
    }

    private static bool TryLookupExternalKey(IReadOnlyDictionary<string, string>? map, string? name, out string? ekey)
    {
        ekey = null;
        if (map is null || map.Count == 0 || string.IsNullOrWhiteSpace(name)) return false;
        if (map.TryGetValue(name, out string? direct) && !string.IsNullOrWhiteSpace(direct))
        {
            ekey = direct;
            return true;
        }
        string normalized = name.Normalize(NormalizationForm.FormC);
        if (map.TryGetValue(normalized, out string? normHit) && !string.IsNullOrWhiteSpace(normHit))
        {
            ekey = normHit;
            return true;
        }
        return false;
    }

    private static bool TryValidateCipher(Stream input, long audioLen, IQmcStreamCipher cipher, out string detectedExt)
    {
        detectedExt = string.Empty;
        if (audioLen < 16) return false;
        int probeLen = (int)Math.Min(64, audioLen);
        byte[] probe = new byte[probeLen];
        input.Position = 0;
        if (!TryReadExact(input, probe)) return false;
        cipher.Decrypt(probe, 0);
        return AudioFormatSniffer.TrySniffExtension(probe, out detectedExt);
    }

    private static void CopyWithCipher(
        Stream input,
        long audioLen,
        string outputTempPath,
        IQmcStreamCipher? cipher,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        input.Position = 0;
        byte[] buffer = new byte[65536];
        long processed = 0;
        using var output = new FileStream(outputTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        while (processed < audioLen)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int toRead = (int)Math.Min(buffer.Length, audioLen - processed);
            int read = input.Read(buffer, 0, toRead);
            if (read <= 0) break;
            cipher?.Decrypt(buffer.AsSpan(0, read), processed);
            output.Write(buffer, 0, read);
            processed += read;
            if (audioLen > 0)
                progress?.Report(Math.Clamp((double)processed / audioLen * 100.0, 0.0, 100.0));
        }
        output.Flush();
    }

    private static ReadOnlySpan<byte> TrimTrailingZeros(ReadOnlySpan<byte> span)
    {
        int end = span.Length;
        while (end > 0 && span[end - 1] == 0) end--;
        return span.Slice(0, end);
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

    public interface IQmcStreamCipher
    {
        void Decrypt(Span<byte> buffer, long offset);
    }

    internal sealed class StaticQmcCipher : IQmcStreamCipher
    {
        public void Decrypt(Span<byte> buffer, long offset)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                long pos = offset + i;
                if (pos > 0x7FFF) pos %= 0x7FFF;
                int idx = (int)((pos * pos + 27) & 0xFF);
                buffer[i] ^= StaticCipherBox[idx];
            }
        }
    }

    internal sealed class MapQmcCipher : IQmcStreamCipher
    {
        private readonly byte[] _key;
        private readonly int _size;

        public MapQmcCipher(byte[] key)
        {
            _key = key;
            _size = key.Length;
        }

        public void Decrypt(Span<byte> buffer, long offset)
        {
            for (int i = 0; i < buffer.Length; i++)
            {
                long pos = offset + i;
                if (pos > 0x7FFF) pos %= 0x7FFF;
                int idx = (int)((pos * pos + 71214) % _size);
                byte val = _key[idx];
                int rot = ((idx & 0x7) + 4) & 0x7;
                byte mask = (byte)((val << rot) | (val >> rot));
                buffer[i] ^= mask;
            }
        }
    }

    internal sealed class Rc4QmcCipher : IQmcStreamCipher
    {
        private const int SegmentSize = 5120;
        private const int FirstSegmentSize = 128;

        private readonly byte[] _key;
        private readonly byte[] _initialBox;
        private readonly int _n;
        private readonly uint _hash;

        public Rc4QmcCipher(byte[] key)
        {
            _key = key;
            _n = key.Length;
            _initialBox = new byte[_n];
            for (int i = 0; i < _n; i++) _initialBox[i] = (byte)(i & 0xFF);

            int j = 0;
            for (int i = 0; i < _n; i++)
            {
                j = (j + _initialBox[i] + key[i % _n]) % _n;
                (_initialBox[i], _initialBox[j]) = (_initialBox[j], _initialBox[i]);
            }

            uint hash = 1;
            for (int i = 0; i < _n; i++)
            {
                uint v = key[i];
                if (v == 0) continue;
                uint next = unchecked(hash * v);
                if (next == 0 || next <= hash) break;
                hash = next;
            }
            _hash = hash;
        }

        public void Decrypt(Span<byte> buffer, long offset)
        {
            int toProcess = buffer.Length;
            int processed = 0;
            long curOffset = offset;

            if (curOffset < FirstSegmentSize)
            {
                int blockSize = (int)Math.Min(toProcess, FirstSegmentSize - curOffset);
                DecryptFirstSegment(buffer.Slice(processed, blockSize), curOffset);
                curOffset += blockSize;
                processed += blockSize;
                toProcess -= blockSize;
                if (toProcess == 0) return;
            }

            if (curOffset % SegmentSize != 0)
            {
                int blockSize = (int)Math.Min(toProcess, SegmentSize - (curOffset % SegmentSize));
                DecryptSegment(buffer.Slice(processed, blockSize), curOffset);
                curOffset += blockSize;
                processed += blockSize;
                toProcess -= blockSize;
                if (toProcess == 0) return;
            }

            while (toProcess > SegmentSize)
            {
                DecryptSegment(buffer.Slice(processed, SegmentSize), curOffset);
                curOffset += SegmentSize;
                processed += SegmentSize;
                toProcess -= SegmentSize;
            }

            if (toProcess > 0)
                DecryptSegment(buffer.Slice(processed, toProcess), curOffset);
        }

        private void DecryptFirstSegment(Span<byte> buf, long offset)
        {
            for (int i = 0; i < buf.Length; i++)
                buf[i] ^= _key[GetSegmentSkip(offset + i)];
        }

        private void DecryptSegment(Span<byte> buf, long offset)
        {
            byte[] box = new byte[_n];
            Buffer.BlockCopy(_initialBox, 0, box, 0, _n);

            int j = 0;
            int k = 0;
            int skipLen = (int)(offset % SegmentSize) + GetSegmentSkip(offset / SegmentSize);
            for (int i = -skipLen; i < buf.Length; i++)
            {
                j = (j + 1) % _n;
                k = (box[j] + k) % _n;
                (box[j], box[k]) = (box[k], box[j]);
                if (i >= 0)
                    buf[i] ^= box[(box[j] + box[k]) % _n];
            }
        }

        private int GetSegmentSkip(long id)
        {
            int seed = _key[(int)(id % _n)];
            if (seed == 0) return 0;
            double val = (double)_hash / ((id + 1) * seed) * 100.0;
            if (double.IsNaN(val) || double.IsInfinity(val)) return 0;
            return (int)((long)val % _n);
        }
    }
}
