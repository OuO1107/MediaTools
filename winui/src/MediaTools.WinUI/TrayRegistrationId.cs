#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MediaTools.WinUI;

internal static class TrayRegistrationId
{
    internal static Guid FromExecutable(string executablePath)
    {
        string normalizedPath = Path.GetFullPath(executablePath).ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedPath));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }
}
