#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MediaTools.Services.FormatConvert.EncryptedMusic;

/// <summary>
/// 酷狗本地数据库 KGMusicV3.db 纯托管只读解密与解析器：
/// 1. 按页（1024 字节）AES-128-CBC 解密数据库镜像；
/// 2. 直接解析 SQLite 3 B-tree 表结构读取 ShareFileItems(EncryptionKeyId, EncryptionKey)，
///    无需原生 sqlite3 DLL，不修改原数据库文件。
/// </summary>
public static class KugouDbReader
{
    public const int PageSize = 0x400;
    private static readonly byte[] SqliteHeader = Encoding.ASCII.GetBytes("SQLite format 3\0");
    private static readonly byte[] DefaultMasterKey =
    {
        0x1D, 0x61, 0x31, 0x45, 0xB2, 0x47, 0xBF, 0x7F,
        0x3D, 0x18, 0x96, 0x72, 0x14, 0x4F, 0xE4, 0xBF,
        0x00, 0x00, 0x00, 0x00,
        0x73, 0x41, 0x6C, 0x54
    };

    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (DateTime LastWriteUtc, long Length, Dictionary<string, string> Keys)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static string? FindDefaultDatabasePath(string? kggFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(kggFilePath))
        {
            string? dir = Path.GetDirectoryName(kggFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                string adjacent = Path.Combine(dir, "KGMusicV3.db");
                if (File.Exists(adjacent)) return adjacent;
            }
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            string candidate = Path.Combine(appData, "Kugou8", "KGMusicV3.db");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static bool TryReadEKeys(string dbPath, out Dictionary<string, string> keys, out string? error)
    {
        keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = null;
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
        {
            error = "未找到本地酷狗密钥库 KGMusicV3.db。";
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(dbPath);
            var info = new FileInfo(fullPath);
            DateTime writeUtc = info.LastWriteTimeUtc;
            long length = info.Length;

            lock (CacheLock)
            {
                if (Cache.TryGetValue(fullPath, out var cached)
                    && cached.LastWriteUtc == writeUtc && cached.Length == length)
                {
                    keys = cached.Keys;
                    return true;
                }
            }

            byte[] buffer;
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                buffer = new byte[fs.Length];
                int offset = 0;
                while (offset < buffer.Length)
                {
                    int read = fs.Read(buffer, offset, buffer.Length - offset);
                    if (read <= 0) break;
                    offset += read;
                }
            }

            if (!TryDecryptDatabaseInPlace(buffer, out error))
                return false;

            if (!TryExtractShareFileKeys(buffer, out Dictionary<string, string> parsed, out error))
                return false;

            lock (CacheLock)
            {
                Cache[fullPath] = (writeUtc, length, parsed);
            }
            keys = parsed;
            return true;
        }
        catch (Exception ex)
        {
            error = "读取酷狗密钥库失败：" + ex.Message;
            return false;
        }
    }

    public static bool TryDecryptDatabaseInPlace(byte[] buffer, out string? error)
    {
        error = null;
        if (buffer.Length < 100)
        {
            error = "数据库文件长度过小。";
            return false;
        }

        if (buffer.AsSpan(0, SqliteHeader.Length).SequenceEqual(SqliteHeader))
            return true; // 已是明文 SQLite

        if (buffer.Length < PageSize || (buffer.Length % PageSize) != 0)
        {
            error = $"酷狗数据库文件大小不是 {PageSize} 字节的整数倍（{buffer.Length} 字节）。";
            return false;
        }

        if (!TryDecryptPage1(buffer.AsSpan(0, PageSize), out error))
            return false;

        int pageCount = buffer.Length / PageSize;
        for (uint page = 2; page <= (uint)pageCount; page++)
        {
            int offset = (int)(page - 1) * PageSize;
            DecryptPageSpan(buffer.AsSpan(offset, PageSize), page);
        }

        return true;
    }

    internal static byte[] EncryptDatabaseForTest(byte[] plainSqlite)
    {
        if (plainSqlite.Length < PageSize || (plainSqlite.Length % PageSize) != 0)
            throw new ArgumentException("测试 SQLite 数据库页大小必须为 1024 字节的整数倍。", nameof(plainSqlite));

        byte[] encrypted = (byte[])plainSqlite.Clone();
        // Page 1: 备份 0x10..0x18，加密 0x10..0x400，再把明文 0x10..0x18 放回 0x10..0x18、把密文前 8 字节移到 0x08..0x10
        byte[] headerPlain10 = encrypted[0x10..0x18];
        EncryptPageSpan(encrypted.AsSpan(0x10, PageSize - 0x10), 1);
        Buffer.BlockCopy(encrypted, 0x10, encrypted, 0x08, 8);
        Buffer.BlockCopy(headerPlain10, 0, encrypted, 0x10, 8);
        // 0x00..0x08 覆盖非 SQLite 标识
        for (int i = 0; i < 8; i++) encrypted[i] = (byte)(0xA1 + i);

        int pageCount = encrypted.Length / PageSize;
        for (uint page = 2; page <= (uint)pageCount; page++)
        {
            int offset = (int)(page - 1) * PageSize;
            EncryptPageSpan(encrypted.AsSpan(offset, PageSize), page);
        }
        return encrypted;
    }

    private static bool TryDecryptPage1(Span<byte> page1, out string? error)
    {
        error = null;
        uint o10 = BinaryPrimitives.ReadUInt32LittleEndian(page1.Slice(0x10, 4));
        uint o14 = BinaryPrimitives.ReadUInt32LittleEndian(page1.Slice(0x14, 4));
        uint v6 = ((o10 & 0xFFu) << 8) | ((o10 & 0xFF00u) << 16);
        bool valid = o14 == 0x20204000u && unchecked(v6 - 0x200u) <= 0xFE00u && ((v6 - 1u) & v6) == 0u;
        if (!valid)
        {
            error = "酷狗数据库首页头校验失败（版本不受支持或文件已损坏）。";
            return false;
        }

        Span<byte> expectedHeader = stackalloc byte[8];
        page1.Slice(0x10, 8).CopyTo(expectedHeader);
        page1.Slice(0x08, 8).CopyTo(page1.Slice(0x10, 8));

        DecryptPageSpan(page1.Slice(0x10), 1);

        if (!page1.Slice(0x10, 8).SequenceEqual(expectedHeader))
        {
            error = "酷狗数据库首页 AES 解密校验失败。";
            return false;
        }

        SqliteHeader.CopyTo(page1);
        return true;
    }

    private static uint DeriveIvSeed(uint seed)
    {
        uint left = unchecked(seed * 0x9EF4u);
        uint right = unchecked((seed / 0xCE26u) * 0x7FFFFF07u);
        uint value = unchecked(left - right);
        return (value & 0x8000_0000u) == 0 ? value : unchecked(value + 0x7FFFFF07u);
    }

    private static byte[] DerivePageIv(uint page)
    {
        Span<byte> ivBuf = stackalloc byte[16];
        uint state = page + 1;
        for (int i = 0; i < 16; i += 4)
        {
            state = DeriveIvSeed(state);
            BinaryPrimitives.WriteUInt32LittleEndian(ivBuf.Slice(i, 4), state);
        }
        return MD5.HashData(ivBuf);
    }

    private static byte[] DerivePageKey(uint page)
    {
        Span<byte> mk = stackalloc byte[DefaultMasterKey.Length];
        DefaultMasterKey.CopyTo(mk);
        BinaryPrimitives.WriteUInt32LittleEndian(mk.Slice(0x10, 4), page);
        return MD5.HashData(mk);
    }

    private static void DecryptPageSpan(Span<byte> data, uint page)
    {
        using var aes = Aes.Create();
        aes.Key = DerivePageKey(page);
        aes.IV = DerivePageIv(page);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        byte[] tmp = data.ToArray();
        using ICryptoTransform dec = aes.CreateDecryptor();
        byte[] plain = dec.TransformFinalBlock(tmp, 0, tmp.Length);
        plain.AsSpan(0, data.Length).CopyTo(data);
    }

    private static void EncryptPageSpan(Span<byte> data, uint page)
    {
        using var aes = Aes.Create();
        aes.Key = DerivePageKey(page);
        aes.IV = DerivePageIv(page);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        byte[] tmp = data.ToArray();
        using ICryptoTransform enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(tmp, 0, tmp.Length);
        cipher.AsSpan(0, data.Length).CopyTo(data);
    }

    /// <summary>纯托管只读扫描 SQLite 3 表，提取 ShareFileItems 中的 EncryptionKeyId → EncryptionKey。</summary>
    public static bool TryExtractShareFileKeys(byte[] sqliteBytes, out Dictionary<string, string> keys, out string? error)
    {
        keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = null;

        if (sqliteBytes.Length < 100 || !sqliteBytes.AsSpan(0, SqliteHeader.Length).SequenceEqual(SqliteHeader))
        {
            error = "不是有效的 SQLite 3 数据库。";
            return false;
        }

        int rawPageSize = BinaryPrimitives.ReadUInt16BigEndian(sqliteBytes.AsSpan(16, 2));
        int pageSize = rawPageSize == 1 ? 65536 : rawPageSize;
        if (pageSize < 512 || pageSize > 65536 || (pageSize & (pageSize - 1)) != 0)
        {
            error = $"SQLite 页大小无效：{pageSize}。";
            return false;
        }

        int reservedSpace = sqliteBytes[20];
        int usableSize = pageSize - reservedSpace;
        if (usableSize < 480)
        {
            error = "SQLite 可用页空间无效。";
            return false;
        }

        int textEncoding = (int)BinaryPrimitives.ReadUInt32BigEndian(sqliteBytes.AsSpan(56, 4));
        Encoding encoding = textEncoding switch
        {
            2 => Encoding.Unicode,
            3 => Encoding.BigEndianUnicode,
            _ => Encoding.UTF8
        };

        var masterRows = ReadTableRows(sqliteBytes, pageSize, usableSize, 1, encoding);
        int targetRootPage = -1;
        string? createSql = null;
        foreach (object?[] row in masterRows)
        {
            if (row.Length < 5) continue;
            string? type = row[0] as string;
            string? tblName = row[2] as string;
            if (string.Equals(type, "table", StringComparison.OrdinalIgnoreCase)
                && string.Equals(tblName, "ShareFileItems", StringComparison.OrdinalIgnoreCase))
            {
                if (row[3] is long rp && rp > 0)
                    targetRootPage = (int)rp;
                createSql = row[4] as string;
                break;
            }
        }

        if (targetRootPage <= 0 || string.IsNullOrWhiteSpace(createSql))
        {
            error = "酷狗数据库中未找到 ShareFileItems 表。";
            return false;
        }

        List<string> columns = ParseCreateTableColumnNames(createSql);
        int idIndex = columns.FindIndex(c => c.Equals("EncryptionKeyId", StringComparison.OrdinalIgnoreCase));
        int keyIndex = columns.FindIndex(c => c.Equals("EncryptionKey", StringComparison.OrdinalIgnoreCase));
        if (idIndex < 0 || keyIndex < 0)
        {
            error = "ShareFileItems 表结构缺少 EncryptionKeyId 或 EncryptionKey 列。";
            return false;
        }

        var rows = ReadTableRows(sqliteBytes, pageSize, usableSize, targetRootPage, encoding);
        foreach (object?[] row in rows)
        {
            if (idIndex >= row.Length || keyIndex >= row.Length) continue;
            string? keyId = row[idIndex] as string;
            string? encKey = row[keyIndex] as string;
            if (!string.IsNullOrWhiteSpace(keyId) && !string.IsNullOrWhiteSpace(encKey))
            {
                keys[keyId.Trim()] = encKey.Trim();
            }
        }

        return true;
    }

    private static List<object?[]> ReadTableRows(byte[] db, int pageSize, int usableSize, int rootPage, Encoding encoding)
    {
        var results = new List<object?[]>();
        var visited = new HashSet<int>();
        WalkTablePage(db, pageSize, usableSize, rootPage, encoding, visited, results);
        return results;
    }

    private static void WalkTablePage(
        byte[] db,
        int pageSize,
        int usableSize,
        int pageNumber,
        Encoding encoding,
        HashSet<int> visited,
        List<object?[]> results)
    {
        if (pageNumber <= 0 || !visited.Add(pageNumber)) return;
        long pageStartLong = (long)(pageNumber - 1) * pageSize;
        if (pageStartLong < 0 || pageStartLong + pageSize > db.Length) return;
        int pageStart = (int)pageStartLong;
        int headerOffset = pageNumber == 1 ? 100 : 0;
        if (headerOffset + 8 > usableSize) return;

        byte pageType = db[pageStart + headerOffset];
        int cellCount = BinaryPrimitives.ReadUInt16BigEndian(db.AsSpan(pageStart + headerOffset + 3, 2));

        if (pageType == 0x05) // Table interior page
        {
            if (headerOffset + 12 > usableSize) return;
            int rightMost = (int)BinaryPrimitives.ReadUInt32BigEndian(db.AsSpan(pageStart + headerOffset + 8, 4));
            int ptrOffset = pageStart + headerOffset + 12;
            for (int i = 0; i < cellCount; i++)
            {
                if (ptrOffset + i * 2 + 2 > pageStart + usableSize) break;
                int cellOff = BinaryPrimitives.ReadUInt16BigEndian(db.AsSpan(ptrOffset + i * 2, 2));
                int absCell = pageStart + cellOff;
                if (absCell + 4 > pageStart + usableSize) continue;
                int childPage = (int)BinaryPrimitives.ReadUInt32BigEndian(db.AsSpan(absCell, 4));
                WalkTablePage(db, pageSize, usableSize, childPage, encoding, visited, results);
            }
            WalkTablePage(db, pageSize, usableSize, rightMost, encoding, visited, results);
        }
        else if (pageType == 0x0D) // Table leaf page
        {
            int ptrOffset = pageStart + headerOffset + 8;
            for (int i = 0; i < cellCount; i++)
            {
                if (ptrOffset + i * 2 + 2 > pageStart + usableSize) break;
                int cellOff = BinaryPrimitives.ReadUInt16BigEndian(db.AsSpan(ptrOffset + i * 2, 2));
                int pos = pageStart + cellOff;
                int pageEnd = pageStart + usableSize;
                if (pos >= pageEnd) continue;

                if (!TryReadVarint(db, ref pos, pageEnd, out long payloadSize) || payloadSize <= 0 || payloadSize > 16 * 1024 * 1024)
                    continue;
                if (!TryReadVarint(db, ref pos, pageEnd, out _)) // rowid
                    continue;

                byte[]? payload = AssemblePayload(db, pageSize, usableSize, pos, pageEnd, (int)payloadSize);
                if (payload is null) continue;
                object?[]? record = DecodeRecord(payload, encoding);
                if (record is not null) results.Add(record);
            }
        }
    }

    private static byte[]? AssemblePayload(byte[] db, int pageSize, int usableSize, int pos, int pageEnd, int payloadSize)
    {
        int x = usableSize - 35;
        if (payloadSize <= x)
        {
            if (pos + payloadSize > pageEnd) return null;
            byte[] inline = new byte[payloadSize];
            Buffer.BlockCopy(db, pos, inline, 0, payloadSize);
            return inline;
        }

        int m = ((usableSize - 12) * 32 / 255) - 23;
        int k = m + ((payloadSize - m) % (usableSize - 4));
        int localLen = k <= x ? k : m;
        if (localLen < 0 || pos + localLen + 4 > pageEnd) return null;

        byte[] assembled = new byte[payloadSize];
        Buffer.BlockCopy(db, pos, assembled, 0, localLen);
        int written = localLen;
        int overflowPage = (int)BinaryPrimitives.ReadUInt32BigEndian(db.AsSpan(pos + localLen, 4));
        int guard = 0;

        while (written < payloadSize && overflowPage > 0 && guard++ < 4096)
        {
            long ovStartLong = (long)(overflowPage - 1) * pageSize;
            if (ovStartLong < 0 || ovStartLong + usableSize > db.Length) return null;
            int ovStart = (int)ovStartLong;
            overflowPage = (int)BinaryPrimitives.ReadUInt32BigEndian(db.AsSpan(ovStart, 4));
            int chunk = Math.Min(usableSize - 4, payloadSize - written);
            Buffer.BlockCopy(db, ovStart + 4, assembled, written, chunk);
            written += chunk;
        }

        return written == payloadSize ? assembled : null;
    }

    private static object?[]? DecodeRecord(byte[] payload, Encoding encoding)
    {
        int pos = 0;
        if (!TryReadVarint(payload, ref pos, payload.Length, out long headerSize)
            || headerSize < pos || headerSize > payload.Length)
            return null;

        var serialTypes = new List<long>();
        int headerEnd = (int)headerSize;
        while (pos < headerEnd)
        {
            if (!TryReadVarint(payload, ref pos, headerEnd, out long st)) return null;
            serialTypes.Add(st);
        }

        var values = new object?[serialTypes.Count];
        int dataPos = headerEnd;
        for (int i = 0; i < serialTypes.Count; i++)
        {
            long st = serialTypes[i];
            if (st == 0) { values[i] = null; }
            else if (st == 8) { values[i] = 0L; }
            else if (st == 9) { values[i] = 1L; }
            else if (st is >= 1 and <= 6)
            {
                int byteLen = st switch { 1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 6, _ => 8 };
                if (dataPos + byteLen > payload.Length) return null;
                values[i] = ReadSignedBigEndianInt(payload.AsSpan(dataPos, byteLen));
                dataPos += byteLen;
            }
            else if (st == 7)
            {
                if (dataPos + 8 > payload.Length) return null;
                values[i] = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(dataPos, 8)));
                dataPos += 8;
            }
            else if (st >= 12)
            {
                int len = (int)((st - 12) / 2);
                if (len < 0 || dataPos + len > payload.Length) return null;
                if ((st & 1) == 1)
                    values[i] = encoding.GetString(payload, dataPos, len);
                else
                    values[i] = payload.AsSpan(dataPos, len).ToArray();
                dataPos += len;
            }
        }
        return values;
    }

    private static long ReadSignedBigEndianInt(ReadOnlySpan<byte> bytes)
    {
        long value = (bytes[0] & 0x80) != 0 ? -1L : 0L;
        for (int i = 0; i < bytes.Length; i++)
            value = (value << 8) | bytes[i];
        return value;
    }

    private static bool TryReadVarint(byte[] data, ref int pos, int limit, out long value)
    {
        value = 0;
        for (int i = 0; i < 9; i++)
        {
            if (pos >= limit) return false;
            byte b = data[pos++];
            if (i == 8)
            {
                value = (value << 8) | b;
                return true;
            }
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    private static List<string> ParseCreateTableColumnNames(string sql)
    {
        var names = new List<string>();
        int open = sql.IndexOf('(');
        int close = sql.LastIndexOf(')');
        if (open < 0 || close <= open) return names;

        string body = sql.Substring(open + 1, close - open - 1);
        int depth = 0;
        int start = 0;
        for (int i = 0; i <= body.Length; i++)
        {
            char ch = i < body.Length ? body[i] : ',';
            if (ch == '(') depth++;
            else if (ch == ')') depth = Math.Max(0, depth - 1);
            else if (ch == ',' && depth == 0)
            {
                string part = body.Substring(start, i - start).Trim();
                start = i + 1;
                if (part.Length == 0) continue;
                string token = ExtractLeadingIdentifier(part);
                if (token.Length == 0) continue;
                if (token.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
                    || token.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase)
                    || token.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase)
                    || token.Equals("FOREIGN", StringComparison.OrdinalIgnoreCase)
                    || token.Equals("CHECK", StringComparison.OrdinalIgnoreCase))
                    continue;
                names.Add(token);
            }
        }
        return names;
    }

    private static string ExtractLeadingIdentifier(string definition)
    {
        if (definition.Length == 0) return string.Empty;
        char first = definition[0];
        if (first is '"' or '`' or '[')
        {
            char close = first == '[' ? ']' : first;
            int end = definition.IndexOf(close, 1);
            return end > 1 ? definition.Substring(1, end - 1) : string.Empty;
        }
        int idx = 0;
        while (idx < definition.Length && !char.IsWhiteSpace(definition[idx]) && definition[idx] != '(')
            idx++;
        return definition.Substring(0, idx);
    }
}
