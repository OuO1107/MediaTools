#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace MediaTools.Services.Gpu;

/// <summary>
/// 判断视频是否适合交给 D3D11 硬件解码。只认主流硬解普遍支持的 4:2:0 规格；
/// 10bit H.264、4:2:2/4:4:4、ProRes 等专业编码与无法识别的容器一律走软件解码。
/// </summary>
internal static class HardwareDecodeSupport
{
    private const int MaxStsdBytes = 64 * 1024;

    internal static bool IsSupported(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path)) return false;
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".mp4" or ".mov" or ".m4v" or ".3gp")) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            if (!Find(stream, 0, stream.Length, "moov", out long moovStart, out long moovEnd)) return false;
            long cursor = moovStart;
            while (Find(stream, cursor, moovEnd, "trak", out long trakStart, out long trakEnd))
            {
                cursor = trakEnd;
                if (!Find(stream, trakStart, trakEnd, "mdia", out long mdiaStart, out long mdiaEnd)
                    || !Find(stream, mdiaStart, mdiaEnd, "hdlr", out long hdlrStart, out long hdlrEnd) || hdlrEnd - hdlrStart < 12)
                    return false;
                byte[] hdlr = Read(stream, hdlrStart, 12);
                if (!Is(hdlr.AsSpan(8, 4), "vide")) continue;
                if (!Find(stream, mdiaStart, mdiaEnd, "minf", out long minfStart, out long minfEnd)
                    || !Find(stream, minfStart, minfEnd, "stbl", out long stblStart, out long stblEnd)
                    || !Find(stream, stblStart, stblEnd, "stsd", out long stsdStart, out long stsdEnd))
                    return false;
                return SupportsStsd(Read(stream, stsdStart, (int)Math.Min(stsdEnd - stsdStart, MaxStsdBytes)));
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or OverflowException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    private static bool Find(FileStream stream, long start, long end, string type, out long payload, out long boxEnd)
    {
        payload = boxEnd = 0;
        Span<byte> header = stackalloc byte[16];
        long position = start;
        for (int guard = 0; guard < 4096 && position + 8 <= end; guard++)
        {
            stream.Position = position;
            stream.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            int headerSize = 8;
            if (size == 1)
            {
                if (position + 16 > end) return false;
                stream.ReadExactly(header.Slice(8, 8));
                size = BinaryPrimitives.ReadInt64BigEndian(header[8..]);
                headerSize = 16;
            }
            else if (size == 0) size = end - position;
            if (size < headerSize || size > end - position) return false;
            if (Is(header.Slice(4, 4), type))
            {
                payload = position + headerSize;
                boxEnd = position + size;
                return true;
            }
            position += size;
        }
        return false;
    }

    private static byte[] Read(FileStream stream, long position, int count)
    {
        var buffer = new byte[count];
        stream.Position = position;
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static bool SupportsStsd(ReadOnlySpan<byte> stsd)
    {
        // version/flags + entry_count，随后是 VisualSampleEntry（8 字节头 + 78 字节固定字段）。
        if (stsd.Length < 8 + 86 || BinaryPrimitives.ReadUInt32BigEndian(stsd[4..]) != 1) return false;
        ReadOnlySpan<byte> entry = stsd[8..];
        int entrySize = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(entry), (uint)entry.Length);
        if (entrySize < 86) return false;
        string codec = Encoding.ASCII.GetString(entry.Slice(4, 4));
        // QuickTime 扩展的视频样本描述会在 86 字节后附加字段，找不到配置盒时按不支持处理。
        ReadOnlySpan<byte> config = entry.Slice(86, entrySize - 86);
        return codec switch
        {
            "avc1" or "avc3" => SupportsAvc(Child(config, "avcC")),
            "hvc1" or "hev1" => SupportsHevc(Child(config, "hvcC")),
            "av01" => SupportsAv1(Child(config, "av1C")),
            "vp09" => SupportsVp9(Child(config, "vpcC")),
            _ => false
        };
    }

    private static bool SupportsAvc(ReadOnlySpan<byte> avcC) =>
        avcC.Length >= 4 && avcC[0] == 1 && avcC[1] is 66 or 77 or 88 or 100;

    private static bool SupportsHevc(ReadOnlySpan<byte> hvcC)
    {
        if (hvcC.Length < 23) return false;
        int profile = hvcC[1] & 0x1f;
        int chroma = hvcC[16] & 0x03;
        int lumaDepth = (hvcC[17] & 0x07) + 8;
        int chromaDepth = (hvcC[18] & 0x07) + 8;
        return profile is 1 or 2 && chroma == 1 && lumaDepth <= 10 && chromaDepth <= 10;
    }

    private static bool SupportsAv1(ReadOnlySpan<byte> av1C)
    {
        if (av1C.Length < 4) return false;
        int profile = av1C[1] >> 5;
        bool twelveBit = (av1C[2] & 0x20) != 0;
        bool monochrome = (av1C[2] & 0x10) != 0;
        return profile == 0 && !twelveBit && !monochrome;
    }

    private static bool SupportsVp9(ReadOnlySpan<byte> vpcC)
    {
        if (vpcC.Length < 7) return false;
        int profile = vpcC[4];
        int depth = vpcC[6] >> 4;
        return profile is 0 or 2 && depth <= 10;
    }

    private readonly record struct Box(string Type, int Start, int Length);

    private static Box[] Boxes(ReadOnlySpan<byte> data)
    {
        var boxes = new System.Collections.Generic.List<Box>();
        int position = 0;
        while (position + 8 <= data.Length && boxes.Count < 4096)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            int header = 8;
            if (size == 1)
            {
                if (position + 16 > data.Length) break;
                size = BinaryPrimitives.ReadInt64BigEndian(data[(position + 8)..]);
                header = 16;
            }
            else if (size == 0) size = data.Length - position;
            if (size < header || size > data.Length - position) break;
            boxes.Add(new Box(Encoding.ASCII.GetString(data.Slice(position + 4, 4)), position + header, (int)size - header));
            position += (int)size;
        }
        return boxes.ToArray();
    }

    private static ReadOnlySpan<byte> Child(ReadOnlySpan<byte> data, string type)
    {
        foreach (Box box in Boxes(data))
            if (box.Type == type) return data.Slice(box.Start, box.Length);
        return default;
    }

    private static bool Is(ReadOnlySpan<byte> value, string type) =>
        value.Length == 4 && value[0] == type[0] && value[1] == type[1] && value[2] == type[2] && value[3] == type[3];
}
