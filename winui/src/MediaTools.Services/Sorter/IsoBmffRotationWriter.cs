#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using MediaTools.Modules.Sorter;
using MediaTools.Modules.Sorter.Probing;

namespace MediaTools.Modules.Sorter;

internal sealed record IsoBmffRotationEdit(
    long MatrixOffset,
    int OriginalRotation,
    int TargetRotation,
    byte[] OriginalMatrix,
    byte[] TargetMatrix);

/// <summary>仅定位并改写 ISO BMFF 首个视频轨 tkhd 的 36 字节显示矩阵，不重编码视频流。</summary>
internal static class IsoBmffRotationWriter
{
    private const int MatrixLength = 36;

    internal static bool TryPrepare(string path, int targetRotation, out IsoBmffRotationEdit? edit)
    {
        edit = null;
        if (targetRotation is not (0 or 90 or 180 or 270) || !File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!TryFindVideoMatrix(stream, out long matrixOffset, out int originalRotation, out byte[] originalMatrix)) return false;
            byte[] targetMatrix = BuildMatrix(originalMatrix, targetRotation);
            return TryCreateEdit(matrixOffset, originalRotation, originalMatrix, targetMatrix, out edit);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool TryPrepareExact(string path, byte[] targetMatrix, out IsoBmffRotationEdit? edit)
    {
        edit = null;
        if (targetMatrix.Length != MatrixLength || !File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!TryFindVideoMatrix(stream, out long matrixOffset, out int originalRotation, out byte[] originalMatrix)) return false;
            return TryCreateEdit(matrixOffset, originalRotation, originalMatrix, targetMatrix, out edit);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool TryCreateEdit(long matrixOffset, int originalRotation, byte[] originalMatrix,
        byte[] targetMatrix, out IsoBmffRotationEdit? edit)
    {
        edit = null;
        if (!TryRotationFromMatrix(targetMatrix, out int targetRotation)) return false;
        edit = new IsoBmffRotationEdit(matrixOffset, originalRotation, targetRotation,
            originalMatrix, (byte[])targetMatrix.Clone());
        return true;
    }

    internal static bool TryReadRotation(string path, out int rotation)
    {
        rotation = 0;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return TryFindVideoMatrix(stream, out _, out rotation, out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static (SortFileIdentity Before, SortFileIdentity After) ComputeIdentities(string path, IsoBmffRotationEdit edit)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        using var before = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var after = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024];
        long position = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            before.AppendData(buffer, 0, read);
            long chunkEnd = position + read;
            long overlapStart = Math.Max(position, edit.MatrixOffset);
            long overlapEnd = Math.Min(chunkEnd, edit.MatrixOffset + MatrixLength);
            if (overlapStart >= overlapEnd)
            {
                after.AppendData(buffer, 0, read);
            }
            else
            {
                byte[] patched = new byte[read];
                Buffer.BlockCopy(buffer, 0, patched, 0, read);
                for (long absolute = overlapStart; absolute < overlapEnd; absolute++)
                    patched[absolute - position] = edit.TargetMatrix[absolute - edit.MatrixOffset];
                after.AppendData(patched, 0, read);
            }
            position = chunkEnd;
        }
        return (new SortFileIdentity(position, Convert.ToHexString(before.GetHashAndReset()).ToLowerInvariant()),
            new SortFileIdentity(position, Convert.ToHexString(after.GetHashAndReset()).ToLowerInvariant()));
    }

    internal static void Apply(string path, IsoBmffRotationEdit edit)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        byte[] current = new byte[MatrixLength];
        stream.Position = edit.MatrixOffset;
        stream.ReadExactly(current);
        if (!current.AsSpan().SequenceEqual(edit.OriginalMatrix))
            throw new IOException("旋转矩阵在写入前已变化，拒绝覆盖。");
        try
        {
            stream.Position = edit.MatrixOffset;
            stream.Write(edit.TargetMatrix, 0, MatrixLength);
            stream.Flush(true);
        }
        catch
        {
            try
            {
                stream.Position = edit.MatrixOffset;
                stream.Write(edit.OriginalMatrix, 0, MatrixLength);
                stream.Flush(true);
            }
            catch (Exception restoreError)
            {
                throw new IOException("旋转矩阵写入失败且恢复原标记失败。", new AggregateException(restoreError));
            }
            throw;
        }
        stream.Position = 0;
        if (!TryReadRotationOpen(stream, out int verified) || verified != edit.TargetRotation)
        {
            stream.Position = edit.MatrixOffset;
            stream.Write(edit.OriginalMatrix, 0, MatrixLength);
            stream.Flush(true);
            throw new IOException("旋转标记写入后复核角度不一致，已恢复原标记。");
        }
    }

    private static bool TryReadRotationOpen(FileStream stream, out int rotation)
        => TryFindVideoMatrix(stream, out _, out rotation, out _);

    private static bool TryFindVideoMatrix(FileStream stream, out long matrixOffset, out int rotation, out byte[] matrix)
    {
        matrixOffset = 0;
        rotation = 0;
        matrix = Array.Empty<byte>();
        stream.Position = 0;
        long length = stream.Length;
        for (long position = 0; position < length;)
        {
            if (!TryReadBox(stream, position, length, out Box box)) return false;
            if (box.Type == "moov")
            {
                for (long child = box.PayloadStart; child < box.End;)
                {
                    if (!TryReadBox(stream, child, box.End, out Box trak)) return false;
                    if (trak.Type == "trak" && TryReadVideoTrack(stream, trak, out matrixOffset, out rotation, out matrix))
                        return true;
                    child = trak.End;
                }
                return false;
            }
            position = box.End;
        }
        return false;
    }

    private static bool TryReadVideoTrack(FileStream stream, Box trak, out long matrixOffset,
        out int rotation, out byte[] matrix)
    {
        matrixOffset = 0;
        rotation = 0;
        matrix = Array.Empty<byte>();
        Box? tkhd = null;
        string handler = string.Empty;
        for (long position = trak.PayloadStart; position < trak.End;)
        {
            if (!TryReadBox(stream, position, trak.End, out Box child)) return false;
            if (child.Type == "tkhd") tkhd = child;
            else if (child.Type == "mdia")
            {
                for (long nested = child.PayloadStart; nested < child.End;)
                {
                    if (!TryReadBox(stream, nested, child.End, out Box mdiaChild)) return false;
                    if (mdiaChild.Type == "hdlr")
                    {
                        if (mdiaChild.PayloadStart + 12 > mdiaChild.End) return false;
                        byte[] type = new byte[4];
                        stream.Position = mdiaChild.PayloadStart + 8;
                        stream.ReadExactly(type);
                        handler = System.Text.Encoding.ASCII.GetString(type);
                    }
                    nested = mdiaChild.End;
                }
            }
            position = child.End;
        }
        if (tkhd is not Box box || handler != "vide") return false;
        stream.Position = box.PayloadStart;
        byte[] payload = new byte[(int)(box.End - box.PayloadStart)];
        stream.ReadExactly(payload);
        if (payload.Length < 84) return false;
        int version = payload[0];
        if (version is not (0 or 1)) return false;
        int relative = version == 1 ? 52 : 40;
        if (relative + MatrixLength > payload.Length) return false;
        matrix = payload.AsSpan(relative, MatrixLength).ToArray();
        if (!TryRotationFromMatrix(matrix, out rotation)) return false;
        matrixOffset = box.PayloadStart + relative;
        return true;
    }

    private static bool TryReadBox(FileStream stream, long position, long limit, out Box box)
    {
        box = default;
        if (position < 0 || position + 8 > limit) return false;
        byte[] header = new byte[16];
        stream.Position = position;
        stream.ReadExactly(header, 0, 8);
        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header);
        string type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
        long headerSize = 8;
        long size;
        if (size32 == 1)
        {
            if (position + 16 > limit) return false;
            stream.ReadExactly(header, 8, 8);
            ulong large = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
            if (large > long.MaxValue) return false;
            size = (long)large;
            headerSize = 16;
        }
        else size = size32 == 0 ? limit - position : size32;
        if (size < headerSize || position + size > limit) return false;
        box = new Box(position, position + size, position + headerSize, type);
        return true;
    }

    private static byte[] BuildMatrix(byte[] original, int rotation)
    {
        byte[] result = (byte[])original.Clone();
        (int a, int b, int c, int d) = rotation switch
        {
            0 => (65536, 0, 0, 65536),
            90 => (0, -65536, 65536, 0),
            180 => (-65536, 0, 0, -65536),
            270 => (0, 65536, -65536, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(rotation))
        };
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(0), a);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4), b);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(12), c);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(16), d);
        return result;
    }

    private static bool TryRotationFromMatrix(byte[] matrix, out int rotation)
    {
        rotation = 0;
        int a = BinaryPrimitives.ReadInt32BigEndian(matrix.AsSpan(0));
        int b = BinaryPrimitives.ReadInt32BigEndian(matrix.AsSpan(4));
        int u = BinaryPrimitives.ReadInt32BigEndian(matrix.AsSpan(8));
        int c = BinaryPrimitives.ReadInt32BigEndian(matrix.AsSpan(12));
        int d = BinaryPrimitives.ReadInt32BigEndian(matrix.AsSpan(16));
        int v = BinaryPrimitives.ReadInt32BigEndian(matrix.AsSpan(20));
        int w = BinaryPrimitives.ReadInt32BigEndian(matrix.AsSpan(32));
        if (a == 0 && b == 0) return false;
        if (!ContainerHeaderProbe.IsOrthogonalRotationMatrix(a, b, u, c, d, v, 0, 0, w)) return false;
        double degrees = -Math.Atan2(b, a) * 180.0 / Math.PI;
        if (degrees < 0) degrees += 360.0;
        int snapped = (int)Math.Round(degrees / 90.0) * 90;
        if (Math.Abs(degrees - snapped) > 0.5) return false;
        rotation = ((snapped % 360) + 360) % 360;
        return true;
    }

    private readonly record struct Box(long Start, long End, long PayloadStart, string Type);
}
