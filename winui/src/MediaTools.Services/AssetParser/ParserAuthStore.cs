#nullable enable
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MediaTools.Services.AssetParser;

public interface IParserAuthStore
{
    ParserAuthData Load();
    void Save(ParserAuthData state);
}

[SupportedOSPlatform("windows")]
public sealed class DpapiParserAuthStore : IParserAuthStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MediaTools.AssetParser.Auth.v1");
    private readonly object _sync = new();
    private readonly string _path;

    public DpapiParserAuthStore(string? directory = null)
    {
        string root = directory ?? Path.Combine(global::MediaTools.Core.AppPaths.AppFolder, "asset-parser");
        _path = Path.Combine(Path.GetFullPath(root), "auth.dpapi");
    }

    public ParserAuthData Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_path)) return new ParserAuthData();
            var info = new FileInfo(_path);
            if (info.Length is <= 0 or > 65536) throw new InvalidDataException("素材解析账号密文无效。");
            byte[] encrypted = File.ReadAllBytes(_path);
            byte[]? plaintext = null;
            try
            {
                plaintext = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                return JsonSerializer.Deserialize<ParserAuthData>(plaintext) ?? new ParserAuthData();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encrypted);
                if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    public void Save(ParserAuthData state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Email.Length > 320 || state.Password.Length > 4096 || state.SessionId.Length > 8192)
            throw new ArgumentException("素材解析账号信息无效。");
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        byte[]? encrypted = null;
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            encrypted = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
            lock (_sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(encrypted);
                    stream.Flush(true);
                }
                File.Move(temporary, _path, true);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void SaveCredentials(string email, string password)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            throw new ArgumentException("请填写邮箱和密码。");
        ParserAuthData state = Load();
        state.Email = email.Trim();
        state.Password = password;
        state.SessionId = string.Empty;
        Save(state);
    }

    public void Clear()
    {
        lock (_sync)
        {
            if (File.Exists(_path)) File.Delete(_path);
        }
    }
}
