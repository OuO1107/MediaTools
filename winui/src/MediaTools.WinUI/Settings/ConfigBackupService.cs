#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaTools.Services.AssetParser;
using MediaTools.Windows.BossKey;

namespace MediaTools.WinUI.Settings;

public sealed record InvalidConfigPath(string Label, string Key, string Path, bool IsDirectory);

public sealed record ConfigExportResult(
    string OutputPath,
    bool ContainsCredentials,
    bool HasBossKey,
    bool HasPhotoLayout,
    bool HasParserOptions,
    string? Warning);

public sealed record ConfigImportResult(
    string SourcePath,
    string SourceFormat,
    string BackupDirectory,
    bool RestoredBossKey,
    bool RestoredPhotoLayout,
    bool RestoredParserOptions,
    bool RestoredLoginState,
    IReadOnlyList<InvalidConfigPath> InvalidPaths,
    string? Warning);

public sealed record ConfigRollbackResult(string RestoredFromDirectory, int RestoredFiles, int DeletedFiles);

/// <summary>单 JSON 配置备份导出、校验导入、导入前自动备份与回滚。规则在 Rust settings.backup.*，宿主只注入凭证保护与老板键校验。</summary>
public sealed class ConfigBackupService
{
    public const string BackupFormat = "mediatools-config-backup";
    public const int BackupVersion = 1;
    public const long MaxBackupBytes = 8 * 1024 * 1024;

    private readonly string _configDirectory;
    private readonly DpapiParserAuthStore _authStore;
    private readonly string _backupsDirectory;

    public string ConfigDirectory => _configDirectory;
    public string BackupsDirectory => _backupsDirectory;

    public ConfigBackupService(string configDirectory, DpapiParserAuthStore? authStore = null)
    {
        if (string.IsNullOrWhiteSpace(configDirectory))
            throw new ArgumentException("配置目录不能为空。", nameof(configDirectory));
        _configDirectory = Path.GetFullPath(configDirectory);
        _authStore = authStore ?? new DpapiParserAuthStore(Path.Combine(_configDirectory, "asset-parser"));
        _backupsDirectory = Path.Combine(_configDirectory, "backups");
    }

    public ConfigExportResult ExportToFile(string outputPath, WinUiSettings currentSettings, string appVersion)
    {
        string? loginJson = null;
        string? loginWarning = null;
        try
        {
            ParserAuthData auth = _authStore.Load();
            loginJson = SettingsNative.Serialize(auth);
            if (!string.IsNullOrWhiteSpace(_authStore.LastWarning))
                loginWarning = "登录态未能解密读取，导出未包含凭证；恢复后请重新登录。";
        }
        catch (Exception error)
        {
            loginWarning = "登录态读取失败，已跳过：" + error.Message;
        }

        var result = SettingsNative.Call("settings.backup.export", SettingsNative.Payload(
            ("configDir", _configDirectory),
            ("outputPath", outputPath),
            ("settingsJson", SettingsNative.Serialize(currentSettings)),
            ("appVersion", appVersion),
            ("loginStateJson", loginJson),
            ("loginWarning", loginWarning)));
        return new ConfigExportResult(
            result.RequiredString("outputPath"),
            result.RequiredBool("containsCredentials"),
            result.RequiredBool("hasBossKey"),
            result.RequiredBool("hasPhotoLayout"),
            result.RequiredBool("hasParserOptions"),
            result.OptionalString("warning"));
    }

    public ConfigImportResult ImportFromFile(string inputPath)
    {
        var prepared = SettingsNative.Call("settings.backup.prepareimport",
            SettingsNative.Payload(("inputPath", inputPath)));
        string kind = prepared.RequiredString("kind");
        string sourcePath = prepared.RequiredString("sourcePath");
        string sourceFormat = prepared.RequiredString("sourceFormat");
        string settingsJson = prepared.RequiredString("settingsJson");
        string? bossKeyJson = prepared.OptionalString("bossKeyJson");
        string? photoLayoutJson = prepared.OptionalString("photoLayoutJson");
        string? parserOptionsJson = prepared.OptionalString("parserOptionsJson");
        string? loginStateJson = prepared.OptionalString("loginStateJson");
        string? warning = prepared.OptionalString("warning");
        bool legacyCandidate = prepared["legacyBossKeyCandidate"]?.GetValue<bool>() == true;

        if (bossKeyJson is not null)
        {
            try
            {
                using var bossDoc = JsonDocument.Parse(bossKeyJson);
                BossKeyPreferences.ValidateJson(bossDoc.RootElement);
            }
            catch (InvalidDataException) when (legacyCandidate)
            {
                bossKeyJson = null;
                warning = "已迁移旧版设置；旧老板键热键或窗口绑定不完整，请在老板键页重新确认。";
            }
        }
        ParserAuthData? auth = null;
        if (loginStateJson is not null)
        {
            auth = JsonSerializer.Deserialize<ParserAuthData>(loginStateJson, SettingsNative.IndentedCaseInsensitive);
        }

        string? backupDir = null;
        bool restoredBossKey = false;
        bool restoredPhotoLayout = false;
        bool restoredParserOptions = false;
        bool restoredLoginState = false;
        try
        {
            var applied = SettingsNative.Call("settings.backup.applyimport", SettingsNative.Payload(
                ("configDir", _configDirectory),
                ("kind", kind),
                ("settingsJson", settingsJson),
                ("bossKeyJson", bossKeyJson),
                ("photoLayoutJson", photoLayoutJson),
                ("parserOptionsJson", parserOptionsJson)));
            backupDir = applied.RequiredString("backupDirectory");
            restoredBossKey = applied.RequiredBool("restoredBossKey");
            restoredPhotoLayout = applied.RequiredBool("restoredPhotoLayout");
            restoredParserOptions = applied.RequiredBool("restoredParserOptions");
            if (auth is not null)
            {
                _authStore.Save(auth);
                restoredLoginState = true;
            }
        }
        catch
        {
            if (backupDir is not null)
            {
                try
                {
                    SettingsNative.Call("settings.backup.restore", SettingsNative.Payload(
                        ("configDir", _configDirectory), ("backupDir", backupDir)));
                }
                catch { }
            }
            throw;
        }

        var finalized = SettingsNative.Call("settings.backup.finalizeimport", SettingsNative.Payload(
            ("configDir", _configDirectory),
            ("settingsJson", settingsJson),
            ("parserOptionsJson", parserOptionsJson),
            ("backupDirectory", backupDir)));
        IReadOnlyList<InvalidConfigPath> invalidPaths = ParseInvalidPaths(finalized);
        return new ConfigImportResult(
            sourcePath, sourceFormat, backupDir ?? "", restoredBossKey, restoredPhotoLayout,
            restoredParserOptions, restoredLoginState, invalidPaths, warning);
    }

    private static IReadOnlyList<InvalidConfigPath> ParseInvalidPaths(JsonObject payload)
    {
        if (payload["invalidPaths"] is null) return Array.Empty<InvalidConfigPath>();
        return JsonSerializer.Deserialize<List<InvalidConfigPath>>(
            payload["invalidPaths"]!.ToJsonString(), SettingsNative.IndentedCaseInsensitive)
            ?? new List<InvalidConfigPath>();
    }

    public bool CanRollback()
    {
        var result = SettingsNative.Call("settings.backup.canrollback",
            SettingsNative.Payload(("configDir", _configDirectory)));
        return result.RequiredBool("canRollback");
    }

    public ConfigRollbackResult RollbackLastImport()
    {
        var result = SettingsNative.Call("settings.backup.rollback",
            SettingsNative.Payload(("configDir", _configDirectory)));
        return new ConfigRollbackResult(
            result.RequiredString("restoredFromDirectory"),
            (int)(result["restoredFiles"]?.GetValue<long>() ?? 0),
            (int)(result["deletedFiles"]?.GetValue<long>() ?? 0));
    }

    public static IReadOnlyList<InvalidConfigPath> FindInvalidPaths(WinUiSettings settings, ParserAppOptions? parserOptions = null)
    {
        var result = SettingsNative.Call("settings.backup.findinvalidpaths", SettingsNative.Payload(
            ("settingsJson", SettingsNative.Serialize(settings)),
            ("parserOptionsJson", parserOptions is null ? null : SettingsNative.Serialize(parserOptions))));
        return ParseInvalidPaths(result);
    }
}
