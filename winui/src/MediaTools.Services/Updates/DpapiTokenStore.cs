#nullable enable
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace MediaTools.Services.Updates;

/// <summary>每用户 DPAPI 密文，独立于 settings.json；异常只报告操作结果，不包含输入。</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiTokenStore
{
    private readonly string _path;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MediaTools.GitHubReleases.v1");
    public DpapiTokenStore(string directory) => _path = Path.Combine(Path.GetFullPath(directory), "github-token.dpapi");
    public bool IsConfigured => File.Exists(_path);
    public void Save(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 1024 || token.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            throw new ArgumentException("令牌格式无效。");
        byte[] plaintext = Encoding.UTF8.GetBytes(token.Trim());
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] encrypted = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(encrypted); stream.Flush(true); }
            File.Move(temporary, _path, true);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public string? Read()
    {
        if (!IsConfigured) return null;
        if (new FileInfo(_path).Length > 16384) throw new InvalidDataException("令牌密文无效，请重新设置。");
        byte[] plaintext = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
    public void Clear() => File.Delete(_path);
}
