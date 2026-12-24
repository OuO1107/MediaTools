#nullable enable
using System;
using System.Buffers.Binary;
using System.Text;

namespace MediaTools.Services.FormatConvert.EncryptedMusic;

/// <summary>根据解密后音频流头部魔数准确嗅探真实音频格式。</summary>
public static class AudioFormatSniffer
{
    private static readonly byte[] WmaHeader =
    {
        0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11,
        0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C
    };

    public static bool TrySniffExtension(ReadOnlySpan<byte> header, out string extension)
    {
        extension = string.Empty;
        if (header.Length < 4) return false;

        if (header.StartsWith("fLaC"u8))
        {
            extension = ".flac";
            return true;
        }

        if (header.StartsWith("ID3"u8))
        {
            extension = ".mp3";
            return true;
        }

        if (header.StartsWith("OggS"u8))
        {
            extension = ".ogg";
            return true;
        }

        if (header.Length >= 12 && header.StartsWith("RIFF"u8) && header.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            extension = ".wav";
            return true;
        }

        if (header.Length >= 16 && header.Slice(0, 16).SequenceEqual(WmaHeader))
        {
            extension = ".wma";
            return true;
        }

        if (header.StartsWith("FRM8"u8))
        {
            extension = ".dff";
            return true;
        }

        if (header.StartsWith("MAC "u8))
        {
            extension = ".ape";
            return true;
        }

        if (header.StartsWith("ADIF"u8))
        {
            extension = ".aac";
            return true;
        }

        if (TrySniffIsoBmff(header, out string? isoExt))
        {
            extension = isoExt!;
            return true;
        }

        // 无 ID3 头的裸 MPEG 帧同步字（避免把全 0xFF 误判为 MP3）
        if (IsValidMp3FrameHeader(header))
        {
            extension = ".mp3";
            return true;
        }

        // ADTS AAC 帧同步字
        if (IsValidAdtsHeader(header))
        {
            extension = ".aac";
            return true;
        }

        return false;
    }

    private static bool TrySniffIsoBmff(ReadOnlySpan<byte> header, out string? extension)
    {
        extension = null;
        if (header.Length < 12 || !header.Slice(4, 4).SequenceEqual("ftyp"u8)) return false;

        uint boxSize = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(0, 4));
        if (boxSize < 16 || boxSize > 4096 || (boxSize & 3) != 0) return false;

        string major = Encoding.ASCII.GetString(header.Slice(8, 4));
        if (major.Equals("M4A ", StringComparison.Ordinal) || major.Equals("M4B ", StringComparison.Ordinal))
        {
            extension = ".m4a";
            return true;
        }

        int scanLimit = (int)Math.Min(boxSize, (uint)header.Length);
        for (int offset = 16; offset + 4 <= scanLimit; offset += 4)
        {
            if (header.Slice(offset, 4).SequenceEqual("M4A "u8))
            {
                extension = ".m4a";
                return true;
            }
        }

        extension = ".m4a";
        return true;
    }

    private static bool IsValidMp3FrameHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4) return false;
        if (header[0] != 0xFF || (header[1] & 0xE0) != 0xE0) return false;
        int version = (header[1] >> 3) & 0x03;
        int layer = (header[1] >> 1) & 0x03;
        int bitrateIdx = (header[2] >> 4) & 0x0F;
        int sampleRateIdx = (header[2] >> 2) & 0x03;
        // version != reserved(1), layer == Layer III(1) or II(2), bitrate != 0xF, sampleRate != 0x3
        return version != 1 && (layer == 1 || layer == 2) && bitrateIdx != 0x0F && bitrateIdx != 0x00 && sampleRateIdx != 0x03;
    }

    private static bool IsValidAdtsHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 7) return false;
        if (header[0] != 0xFF || (header[1] & 0xF6) != 0xF0) return false;
        int sampleRateIdx = (header[2] >> 2) & 0x0F;
        return sampleRateIdx < 13;
    }
}
