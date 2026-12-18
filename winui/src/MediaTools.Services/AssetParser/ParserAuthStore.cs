#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaTools.Core;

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
    private readonly IReadOnlyList<string> _candidatePaths;
    private string _path;

    public string ActivePath { get { lock (_sync) return _path; } }
    public bool FallbackUsed { get { lock (_sync) return FallbackError is not null || !string.Equals(_path, _candidatePaths[0], StringComparison.OrdinalIgnoreCase); } }
    public Exception? FallbackError { get; private set; }
    public string? FallbackNotice { get; private set; }
    public string? LastWarning { get; private set; }
    public IReadOnlyList<string> CandidatePaths => _candidatePaths;

    public DpapiParserAuthStore(string? directory = null, string? fallbackDirectory = null)
    {
        _candidatePaths = BuildCandidatePaths(directory, fallbackDirectory);
        _path = _candidatePaths[0];
    }

    private static IReadOnlyList<string> BuildCandidatePaths(string? directory, string? fallbackDirectory)
    {
        var raw = new List<string>();
        if (directory is not null)
        {
            raw.Add(Path.Combine(Path.GetFullPath(directory), "auth.dpapi"));
            if (!string.IsNullOrWhiteSpace(fallbackDirectory))
                raw.Add(Path.Combine(Path.GetFullPath(fallbackDirectory), "auth.dpapi"));
        }
        else if (AppPaths.IsTestIsolationEnabled)
        {
            raw.Add(Path.Combine(AppPaths.AppFolder, "asset-parser", "auth.dpapi"));
        }
        else
        {
            // 旧位置优先（%APPDATA%\MediaTools\asset-parser），再依次尝试 LocalAppData / 当前已选数据根 / Temp。
            if (!string.IsNullOrWhiteSpace(AppPaths.LegacyAppFolder))
                raw.Add(Path.Combine(AppPaths.LegacyAppFolder, "asset-parser", "auth.dpapi"));
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
                raw.Add(Path.Combine(local, AppPaths.AppName, "asset-parser", "auth.dpapi"));
            foreach (string root in AppPaths.GetDataFolderCandidates())
                raw.Add(Path.Combine(root, "asset-parser", "auth.dpapi"));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string item in raw)
        {
            string full = Path.GetFullPath(item);
            if (seen.Add(full)) list.Add(full);
        }
        return list;
    }

    public ParserAuthData Load()
    {
        lock (_sync)
        {
            LastWarning = null;
            // 按顺序找第一个可读的 auth.dpapi（旧位置优先，自动兼容 fallback）。
            foreach (string candidate in _candidatePaths)
            {
                bool exists;
                try { exists = File.Exists(candidate); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LastWarning = AppPaths.FormatStorageError("读取账号文件", candidate, ex);
                    continue;
                }
                if (!exists) continue;

                try
                {
                    var info = new FileInfo(candidate);
                    if (info.Length is <= 0 or > 65536)
                        throw new InvalidDataException($"素材解析账号密文无效（路径：{candidate}）。");
                    byte[] encrypted = File.ReadAllBytes(candidate);
                    byte[]? plaintext = null;
                    try
                    {
                        plaintext = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                        _path = candidate;
                        return JsonSerializer.Deserialize<ParserAuthData>(plaintext) ?? new ParserAuthData();
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(encrypted);
                        if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LastWarning = AppPaths.FormatStorageError("读取账号文件", candidate, ex);
                }
                catch (CryptographicException ex)
                {
                    LastWarning = $"已保存的账号密文无法用当前 Windows 账户解密（路径：{candidate}），请重新保存。（0x{ex.HResult:X8}）";
                }
            }
            return new ParserAuthData();
        }
    }

    public void Save(ParserAuthData state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Email.Length > 320 || state.Password.Length > 4096 || state.SessionId.Length > 8192)
            throw new ArgumentException("素材解析账号信息无效，请检查邮箱与密码长度。");
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(state);
        byte[]? encrypted = null;
        try
        {
            encrypted = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
            lock (_sync)
            {
                var ordered = new List<string>();
                ordered.Add(_path);
                foreach (string candidate in _candidatePaths)
                    if (!ordered.Any(p => string.Equals(p, candidate, StringComparison.OrdinalIgnoreCase)))
                        ordered.Add(candidate);

                var failures = new List<(string Path, Exception Error)>();
                foreach (string target in ordered)
                {
                    try
                    {
                        WriteEncrypted(target, encrypted);
                        bool fellBack = !string.Equals(target, _candidatePaths[0], StringComparison.OrdinalIgnoreCase);
                        _path = target;
                        if (fellBack && failures.Count > 0)
                        {
                            FallbackError = failures[0].Error;
                            FallbackNotice = AppPaths.FormatStorageError("写入默认账号目录", failures[0].Path, failures[0].Error)
                                + $" 已自动保存至备用目录：{target}";
                        }
                        else if (fellBack)
                        {
                            FallbackNotice = $"账号已加密保存至备用目录：{target}";
                        }
                        else
                        {
                            FallbackError = null;
                            FallbackNotice = null;
                        }
                        return;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        failures.Add((target, error));
                    }
                }
                throw AppPaths.BuildAllPathsFailedException("保存素材解析账号", failures);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    private static void WriteEncrypted(string target, byte[] encrypted)
    {
        string directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(true);
            }
            File.Move(temporary, target, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void SaveCredentials(string email, string password)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            throw new ArgumentException("请填写邮箱和密码。");
        ParserAuthData state;
        try { state = Load(); }
        catch (Exception) { state = new ParserAuthData(); }
        state.Email = email.Trim();
        state.Password = password;
        state.SessionId = string.Empty;
        Save(state);
    }

    public void Clear()
    {
        lock (_sync)
        {
            var failures = new List<(string Path, Exception Error)>();
            foreach (string candidate in _candidatePaths)
            {
                try
                {
                    if (File.Exists(candidate)) File.Delete(candidate);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures.Add((candidate, ex));
                }
            }
            if (failures.Count > 0 && failures.Count == _candidatePaths.Count)
                throw AppPaths.BuildAllPathsFailedException("清除素材解析账号", failures);
            if (failures.Count > 0)
                LastWarning = AppPaths.FormatStorageError("清除部分账号文件", failures[0].Path, failures[0].Error);
        }
    }
}
