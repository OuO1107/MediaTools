#nullable enable
using System;
using System.IO;
using System.Text;

namespace MediaTools.Services.Resolve;

/// <summary>
/// 主进程与短生命周期 <c>MediaTools.DecryptWorker</c> 子进程之间的命名管道二进制协议。
/// 独立于 stdout/stderr，避免剪映原生 DLL 向标准输出打印日志破坏协议帧。
/// </summary>
internal static class JianyingDecryptProtocol
{
    internal const int Magic = 0x5244594A; // "JYDR"
    internal const int CmdDecrypt = 1;
    internal const int CmdQuit = 2;

    internal const byte StatusOk = 0;
    internal const byte StatusFailed = 1;
    internal const byte StatusException = 2;

    internal const int MaxPayloadBytes = 256 * 1024 * 1024;
    internal const int MaxTextBytes = 64 * 1024;

    /// <summary>草稿是否加密（首字节不是 '{' / '['，也不是带 UTF-8 BOM 的这两种）。</summary>
    internal static bool LooksLikeJson(ReadOnlySpan<byte> payload)
    {
        int index = 0;
        if (payload.Length >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF) index = 3;
        while (index < payload.Length && (payload[index] == (byte)' ' || payload[index] == (byte)'\t'
            || payload[index] == (byte)'\r' || payload[index] == (byte)'\n')) index++;
        return index < payload.Length && (payload[index] == (byte)'{' || payload[index] == (byte)'[');
    }

    internal static void WriteDecryptRequest(Stream stream, string directory, byte[] payload)
    {
        if (payload.Length > MaxPayloadBytes)
            throw new InvalidDataException("剪映解密输入超过 256 MiB 协议上限。");
        byte[] dirBytes = Encoding.UTF8.GetBytes(directory);
        if (dirBytes.Length > MaxTextBytes)
            throw new InvalidDataException("剪映组件路径过长。");
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(CmdDecrypt);
        writer.Write(dirBytes.Length);
        writer.Write(dirBytes);
        writer.Write(payload.Length);
        writer.Write(payload);
        writer.Flush();
    }

    internal static void WriteQuitRequest(Stream stream)
    {
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(CmdQuit);
        writer.Flush();
    }

    internal static bool TryReadRequest(Stream stream, out int command, out string directory, out byte[] payload)
    {
        command = 0;
        directory = string.Empty;
        payload = Array.Empty<byte>();
        byte[] header = new byte[8];
        int read = ReadHeader(stream, header);
        if (read == 0) return false;
        if (read < 8) throw new EndOfStreamException("解密请求帧头不完整。");
        int magic = BitConverter.ToInt32(header, 0);
        if (magic != Magic) throw new InvalidDataException("解密协议魔数不匹配。");
        command = BitConverter.ToInt32(header, 4);
        if (command == CmdQuit) return true;
        if (command != CmdDecrypt) throw new InvalidDataException("未知解密指令：" + command);

        int dirLen = ReadInt32(stream);
        if (dirLen < 0 || dirLen > MaxTextBytes) throw new InvalidDataException("组件目录长度非法。");
        byte[] dirBytes = ReadExactBytes(stream, dirLen);
        directory = Encoding.UTF8.GetString(dirBytes);

        int payloadLen = ReadInt32(stream);
        if (payloadLen < 0 || payloadLen > MaxPayloadBytes) throw new InvalidDataException("密文长度超出协议上限。");
        payload = ReadExactBytes(stream, payloadLen);
        return true;
    }

    internal static void WriteResponse(Stream stream, byte status, string detail, byte[] plaintext)
    {
        if (plaintext.Length > MaxPayloadBytes)
            throw new InvalidDataException("解密明文超过 256 MiB 协议上限。");
        byte[] detailBytes = Encoding.UTF8.GetBytes(detail ?? string.Empty);
        if (detailBytes.Length > MaxTextBytes)
            detailBytes = detailBytes[..MaxTextBytes];
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(status);
        writer.Write(detailBytes.Length);
        writer.Write(detailBytes);
        writer.Write(plaintext.Length);
        writer.Write(plaintext);
        writer.Flush();
    }

    internal static (byte Status, string Detail, byte[] Plaintext) ReadResponse(Stream stream)
    {
        byte[] header = ReadExactBytes(stream, 5);
        int magic = BitConverter.ToInt32(header, 0);
        if (magic != Magic) throw new InvalidDataException("解密响应魔数不匹配。");
        byte status = header[4];

        int detailLen = ReadInt32(stream);
        if (detailLen < 0 || detailLen > MaxTextBytes) throw new InvalidDataException("响应诊断文本长度非法。");
        string detail = detailLen == 0 ? string.Empty : Encoding.UTF8.GetString(ReadExactBytes(stream, detailLen));

        int plainLen = ReadInt32(stream);
        if (plainLen < 0 || plainLen > MaxPayloadBytes) throw new InvalidDataException("响应明文长度超出协议上限。");
        byte[] plaintext = plainLen == 0 ? Array.Empty<byte>() : ReadExactBytes(stream, plainLen);
        return (status, detail, plaintext);
    }

    private static int ReadHeader(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0) return total;
            total += n;
        }
        return total;
    }

    private static int ReadInt32(Stream stream)
    {
        byte[] buf = ReadExactBytes(stream, 4);
        return BitConverter.ToInt32(buf, 0);
    }

    private static byte[] ReadExactBytes(Stream stream, int count)
    {
        if (count == 0) return Array.Empty<byte>();
        byte[] buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = stream.Read(buffer, offset, count - offset);
            if (n == 0) throw new EndOfStreamException("解密子进程管道提前关闭。");
            offset += n;
        }
        return buffer;
    }
}
