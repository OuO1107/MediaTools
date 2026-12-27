#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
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

/// <summary>单 JSON 配置备份导出、校验导入、导入前自动备份与回滚。不包含日志、缓存、整理批次、大工具本体。</summary>
public sealed class ConfigBackupService
{
    public const string BackupFormat = "mediatools-config-backup";
    public const int BackupVersion = 1;
    public const long MaxBackupBytes = 8 * 1024 * 1024;
    private const int MaxRetainedBackups = 10;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] PhotoLayoutFiles =
    {
        "photo-layout-orientation.json",
        "photo-layout-watermark.json",
        "photo-layout-export-settings.json"
    };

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
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("导出路径不能为空。", nameof(outputPath));
        string fullOutput = Path.GetFullPath(outputPath);
        if (!string.Equals(Path.GetExtension(fullOutput), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("配置备份导出文件必须为单个 .json 文件。");

        var settingsCopy = currentSettings.Copy();
        settingsCopy.Normalize();
        // 排除整理批次引用与历史一次性迁移原文，避免携带无用大文本或失效批次指针。
        settingsCopy.Sorter.LastManifestPath = string.Empty;
        settingsCopy.LegacyMigration = null;

        string? warning = null;
        JsonElement? bossKeyElement = TryReadBossKeyElement(ref warning);
        PhotoLayoutBackupSection? photoLayout = TryReadPhotoLayoutSection(ref warning);
        ParserAppOptions? parserOptions = TryReadParserOptions(ref warning);
        ParserAuthData? loginState = TryReadLoginState(ref warning);
        bool containsCredentials = loginState is not null
            && (!string.IsNullOrWhiteSpace(loginState.Email)
                || !string.IsNullOrEmpty(loginState.Password)
                || !string.IsNullOrEmpty(loginState.SessionId));

        var envelope = new BackupEnvelope
        {
            Format = BackupFormat,
            BackupVersion = BackupVersion,
            ExportedAt = DateTimeOffset.Now,
            AppVersion = appVersion ?? string.Empty,
            ContainsCredentials = containsCredentials,
            Settings = settingsCopy,
            BossKey = bossKeyElement,
            PhotoLayout = photoLayout,
            ParserOptions = parserOptions,
            LoginState = containsCredentials ? loginState : null
        };

        string directory = Path.GetDirectoryName(fullOutput)!;
        Directory.CreateDirectory(directory);
        string temp = fullOutput + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, envelope, JsonOptions);
                stream.Flush(true);
            }
            File.Move(temp, fullOutput, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }

        return new ConfigExportResult(
            fullOutput,
            containsCredentials,
            bossKeyElement is not null,
            photoLayout is not null,
            parserOptions is not null,
            warning);
    }

    public ConfigImportResult ImportFromFile(string inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            throw new InvalidDataException("请选择一个 .json 备份文件。");
        string fullInput = Path.GetFullPath(inputPath);
        if (!string.Equals(Path.GetExtension(fullInput), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("导入只接受单个 .json 文件。");
        if (!File.Exists(fullInput))
            throw new FileNotFoundException("找不到指定的备份文件。", fullInput);

        var fileInfo = new FileInfo(fullInput);
        if (fileInfo.Length <= 0)
            throw new InvalidDataException("备份文件为空，未修改现有配置。");
        if (fileInfo.Length > MaxBackupBytes)
            throw new InvalidDataException("备份文件过大（超过 8 MB），未修改现有配置。");

        string rawJson;
        using (var stream = new FileStream(fullInput, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var reader = new StreamReader(stream))
            rawJson = reader.ReadToEnd();

        ParsedImport parsed = ParseAndValidate(rawJson, fullInput);

        // 先创建自动备份；若后续任意写入失败，立刻回滚，保证现有配置绝不被冲坏。
        string backupDir = CreatePreImportBackup();
        bool restoredBossKey = false;
        bool restoredPhotoLayout = false;
        bool restoredParserOptions = false;
        bool restoredLoginState = false;
        try
        {
            Directory.CreateDirectory(_configDirectory);

            WriteJsonAtomic(Path.Combine(_configDirectory, "settings.json"), parsed.Settings);

            if (parsed.BossKey is { } bossKeyJson)
            {
                WriteJsonAtomic(Path.Combine(_configDirectory, "bosskey.json"), bossKeyJson);
                restoredBossKey = true;
            }

            if (parsed.PhotoLayout is { } layout)
            {
                if (layout.Orientation is { } ori)
                {
                    WriteJsonAtomic(Path.Combine(_configDirectory, "photo-layout-orientation.json"), ori);
                    restoredPhotoLayout = true;
                }
                if (layout.Watermark is { } wm)
                {
                    WriteJsonAtomic(Path.Combine(_configDirectory, "photo-layout-watermark.json"), wm);
                    restoredPhotoLayout = true;
                }
                if (layout.ExportSettings is { } exp)
                {
                    WriteJsonAtomic(Path.Combine(_configDirectory, "photo-layout-export-settings.json"), exp);
                    restoredPhotoLayout = true;
                }
            }

            if (parsed.ParserOptions is { } parserOpts)
            {
                MergeParserOptions(parserOpts);
                restoredParserOptions = true;
            }

            if (parsed.LoginState is { } auth)
            {
                _authStore.Save(auth);
                restoredLoginState = true;
            }
        }
        catch
        {
            try { RestoreFromBackupDirectory(backupDir); }
            catch { /* 保留备份目录供人工排查 */ }
            throw;
        }

        PruneOldBackups();
        IReadOnlyList<InvalidConfigPath> invalidPaths = FindInvalidPaths(parsed.Settings, parsed.ParserOptions);
        return new ConfigImportResult(
            fullInput,
            parsed.SourceFormat,
            backupDir,
            restoredBossKey,
            restoredPhotoLayout,
            restoredParserOptions,
            restoredLoginState,
            invalidPaths,
            parsed.Warning);
    }

    public bool CanRollback() => FindLatestBackupDirectory() is not null;

    public ConfigRollbackResult RollbackLastImport()
    {
        string backupDir = FindLatestBackupDirectory()
            ?? throw new InvalidOperationException("当前没有可回滚的导入前备份。");
        var (restored, deleted) = RestoreFromBackupDirectory(backupDir);
        try { Directory.Delete(backupDir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new ConfigRollbackResult(backupDir, restored, deleted);
    }

    public static IReadOnlyList<InvalidConfigPath> FindInvalidPaths(WinUiSettings settings, ParserAppOptions? parserOptions = null)
    {
        var list = new List<InvalidConfigPath>();
        void CheckDir(string label, string key, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!Directory.Exists(path)) list.Add(new InvalidConfigPath(label, key, path, IsDirectory: true));
        }
        void CheckFile(string label, string key, string? path, bool allowBuiltIn = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (allowBuiltIn && path.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase)) return;
            if (!File.Exists(path)) list.Add(new InvalidConfigPath(label, key, path, IsDirectory: false));
        }

        CheckDir("收卡默认根目录", "ingest", settings.Workspace.IngestDestinationRoot);
        CheckDir("剪映草稿目录", "draft", settings.Workspace.DraftRoot);
        CheckDir("LUT 文件夹库", "lut-folder", settings.Workspace.LutFolder);
        CheckDir("素材整理上次目录", "sorter", settings.Sorter.LastRoot);
        CheckDir("达芬奇输出目录", "resolve-out", settings.Resolve.OutputDirectory);
        CheckDir("水印自定义输出目录", "watermark-out", settings.Watermark.CustomOutputDirectory);
        CheckDir("格式转换输出目录", "format-convert-out", settings.FormatConvert.OutputDirectory);
        if (parserOptions is not null)
            CheckDir("素材解析下载目录", "parser-download", parserOptions.DownloadDirectory);

        CheckFile("最近剪映草稿", "recent-draft", settings.Workspace.LastSelectedDraft);
        CheckFile("最近 LUT 文件", "recent-lut", settings.Workspace.LutPath, allowBuiltIn: true);
        CheckFile("最近参考素材", "recent-ref", settings.Workspace.ReferencePath);
        foreach (string fav in settings.Workspace.FavoriteLuts)
            CheckFile("收藏 LUT", "favorite-lut", fav, allowBuiltIn: true);
        foreach (string recent in settings.Workspace.RecentLuts)
            CheckFile("最近使用 LUT", "recent-lut-item", recent, allowBuiltIn: true);

        CheckFile("工具 ffmpeg", "tool-ffmpeg", settings.Tools.FfmpegPath);
        CheckFile("工具 ffprobe", "tool-ffprobe", settings.Tools.FfprobePath);
        CheckFile("工具 mpv", "tool-mpv", settings.Tools.MpvPath);
        CheckFile("工具 Python", "tool-python", settings.Tools.PythonPath);
        CheckFile("方向识别模型", "tool-orientation-model", settings.OnnxModelPath);
        CheckFile("ONNX 推理库", "tool-onnx-runtime", settings.OnnxRuntimePath);
        foreach (var pair in settings.ToolInstallations)
        {
            if (pair.Value is null || string.IsNullOrWhiteSpace(pair.Value.Path)) continue;
            if (!File.Exists(pair.Value.Path) && list.All(x => !string.Equals(x.Path, pair.Value.Path, StringComparison.OrdinalIgnoreCase)))
                list.Add(new InvalidConfigPath($"工具记录 ({pair.Key})", "tool-" + pair.Key, pair.Value.Path, IsDirectory: false));
        }

        return list;
    }

    private sealed record ParsedImport(
        string SourceFormat,
        WinUiSettings Settings,
        JsonElement? BossKey,
        PhotoLayoutBackupSection? PhotoLayout,
        ParserAppOptions? ParserOptions,
        ParserAuthData? LoginState,
        string? Warning);

    private static ParsedImport ParseAndValidate(string rawJson, string sourcePath)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("备份文件不是有效的 JSON（已保留现有配置）：" + error.Message, error);
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("备份文件根节点必须是 JSON 对象（已保留现有配置）。");

            // 1. 新版统一单 JSON 备份格式
            if (TryGetPropertyIgnoreCase(root, "format", out JsonElement fmtProp)
                && fmtProp.ValueKind == JsonValueKind.String
                && string.Equals(fmtProp.GetString(), BackupFormat, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryGetPropertyIgnoreCase(root, "backupVersion", out JsonElement bvProp)
                    || bvProp.ValueKind != JsonValueKind.Number
                    || !bvProp.TryGetInt32(out int bv)
                    || bv != BackupVersion)
                {
                    throw new InvalidDataException("备份版本不受支持，未修改现有配置。");
                }

                BackupEnvelope envelope;
                try
                {
                    envelope = root.Deserialize<BackupEnvelope>(JsonOptions)
                        ?? throw new InvalidDataException("备份内容不能为空。");
                }
                catch (JsonException error)
                {
                    throw new InvalidDataException("备份字段格式无效（已保留现有配置）：" + error.Message, error);
                }

                if (envelope.Settings is null || envelope.Settings.Version != 1)
                    throw new InvalidDataException("备份中的设置段缺失或版本不受支持，未修改现有配置。");
                envelope.Settings.Sorter.LastManifestPath = string.Empty;
                envelope.Settings.Normalize();

                JsonElement? bossKey = null;
                if (envelope.BossKey is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } bk)
                {
                    BossKeyPreferences.ValidateJson(bk);
                    bossKey = bk.Clone();
                }

                if (envelope.LoginState is { } auth
                    && (auth.Email.Length > 320 || auth.Password.Length > 4096 || auth.SessionId.Length > 8192))
                {
                    throw new InvalidDataException("备份中的登录态字段长度异常，未修改现有配置。");
                }

                PhotoLayoutBackupSection? layout = envelope.PhotoLayout;
                if (layout is not null)
                {
                    if (layout.Orientation is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined and not JsonValueKind.Object and not JsonValueKind.Number })
                        throw new InvalidDataException("备份字段 photoLayout.orientation 格式无效，未修改现有配置。");
                    ValidateOptionalObject(layout.Watermark, "photoLayout.watermark");
                    ValidateOptionalObject(layout.ExportSettings, "photoLayout.exportSettings");
                }

                return new ParsedImport(
                    "单 JSON 配置备份 v1",
                    envelope.Settings,
                    bossKey,
                    layout,
                    envelope.ParserOptions,
                    envelope.LoginState,
                    null);
            }

            // 2. 兼容直接导入旧版 WPF settings.json（SettingsVersion == 1）
            if (root.TryGetProperty("SettingsVersion", out JsonElement legacyVer)
                && legacyVer.ValueKind == JsonValueKind.Number
                && legacyVer.TryGetInt32(out int legacyVersion)
                && legacyVersion == 1
                && !root.TryGetProperty("Version", out _))
            {
                WinUiSettings migrated = LegacySettingsMigration.Plan(rawJson, sourcePath);
                JsonElement? bossKey = null;
                string? warning = "已按旧版 WPF 配置兼容迁移；请核对老板键与已失效路径。";
                if (migrated.LegacyMigration is { HotkeyNeedsRebind: false } rec
                    && rec.BossKeyCandidate.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        BossKeyPreferences.ValidateJson(rec.BossKeyCandidate);
                        bossKey = rec.BossKeyCandidate.Clone();
                    }
                    catch (InvalidDataException)
                    {
                        warning = "已迁移旧版设置；旧老板键热键或窗口绑定不完整，请在老板键页重新确认。";
                    }
                }
                migrated.Sorter.LastManifestPath = string.Empty;
                return new ParsedImport("旧版 WPF settings.json", migrated, bossKey, null, null, null, warning);
            }

            // 3. 兼容直接导入 WinUI settings.json（Version == 1）
            if (root.TryGetProperty("Version", out JsonElement winUiVer)
                && winUiVer.ValueKind == JsonValueKind.Number
                && winUiVer.TryGetInt32(out int ver)
                && ver == 1)
            {
                WinUiSettings settings;
                try
                {
                    settings = root.Deserialize<WinUiSettings>(JsonOptions)
                        ?? throw new InvalidDataException("设置文件不能为 null。");
                }
                catch (JsonException error)
                {
                    throw new InvalidDataException("设置文件结构无效（已保留现有配置）：" + error.Message, error);
                }
                settings.Sorter.LastManifestPath = string.Empty;
                settings.Normalize();
                return new ParsedImport(
                    "旧版 WinUI settings.json",
                    settings,
                    null,
                    null,
                    null,
                    null,
                    "已兼容导入旧版 settings.json；老板键与登录态保持当前本机原状。");
            }

            throw new InvalidDataException("无法识别此 JSON 文件的格式或版本（已保留现有配置）。");
        }
    }

    private static void ValidateOptionalObject(JsonElement? element, string name)
    {
        if (element is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined and not JsonValueKind.Object })
            throw new InvalidDataException($"备份字段 {name} 必须是 JSON 对象，未修改现有配置。");
    }

    private string[] GetTrackedRelativePaths()
    {
        var list = new List<string> { "settings.json", "bosskey.json" };
        list.AddRange(PhotoLayoutFiles);
        list.Add(Path.Combine("asset-parser", "history.json"));
        list.Add(Path.Combine("asset-parser", "auth.dpapi"));
        return list.ToArray();
    }

    private string CreatePreImportBackup()
    {
        Directory.CreateDirectory(_backupsDirectory);
        string folder = Path.Combine(_backupsDirectory, $"before-import-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}");
        int seq = 1;
        while (Directory.Exists(folder))
            folder = Path.Combine(_backupsDirectory, $"before-import-{DateTimeOffset.Now:yyyyMMdd-HHmmss-fff}-{seq++}");
        Directory.CreateDirectory(folder);

        var entries = new List<BackupManifestEntry>();
        foreach (string relative in GetTrackedRelativePaths())
        {
            string livePath = Path.Combine(_configDirectory, relative);
            bool existed = File.Exists(livePath);
            entries.Add(new BackupManifestEntry(relative, existed));
            if (existed)
            {
                string backupPath = Path.Combine(folder, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                File.Copy(livePath, backupPath, overwrite: true);
            }
        }
        var manifest = new BackupManifest(DateTimeOffset.Now, entries);
        WriteJsonAtomic(Path.Combine(folder, "manifest.json"), manifest);
        return folder;
    }

    private (int Restored, int Deleted) RestoreFromBackupDirectory(string backupDir)
    {
        string manifestPath = Path.Combine(backupDir, "manifest.json");
        if (!File.Exists(manifestPath))
            throw new InvalidDataException("备份目录缺少 manifest.json，无法自动回滚。");
        var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath), JsonOptions)
            ?? throw new InvalidDataException("备份清单损坏，无法自动回滚。");
        int restored = 0, deleted = 0;
        foreach (BackupManifestEntry entry in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(entry.RelativePath) || Path.IsPathRooted(entry.RelativePath)
                || entry.RelativePath.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException("备份清单包含非法路径，已中止回滚。");
            string livePath = Path.Combine(_configDirectory, entry.RelativePath);
            if (entry.Existed)
            {
                string savedPath = Path.Combine(backupDir, entry.RelativePath);
                if (!File.Exists(savedPath))
                    throw new FileNotFoundException("备份文件缺失，无法回滚：" + entry.RelativePath, savedPath);
                Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
                string temp = livePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.Copy(savedPath, temp, overwrite: false);
                    File.Move(temp, livePath, overwrite: true);
                }
                finally { TryDeleteFile(temp); }
                restored++;
            }
            else if (File.Exists(livePath))
            {
                File.Delete(livePath);
                deleted++;
            }
        }
        return (restored, deleted);
    }

    private string? FindLatestBackupDirectory()
    {
        if (!Directory.Exists(_backupsDirectory)) return null;
        return Directory.EnumerateDirectories(_backupsDirectory, "before-import-*")
            .Where(dir => File.Exists(Path.Combine(dir, "manifest.json")))
            .OrderByDescending(dir => Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private void PruneOldBackups()
    {
        if (!Directory.Exists(_backupsDirectory)) return;
        var old = Directory.EnumerateDirectories(_backupsDirectory, "before-import-*")
            .Where(dir => File.Exists(Path.Combine(dir, "manifest.json")))
            .OrderByDescending(dir => Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase)
            .Skip(MaxRetainedBackups)
            .ToArray();
        foreach (string dir in old)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private JsonElement? TryReadBossKeyElement(ref string? warning)
    {
        string path = Path.Combine(_configDirectory, "bosskey.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.Clone();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendWarning(ref warning, "老板键配置暂不可读，已跳过该段：" + error.Message);
            return null;
        }
    }

    private PhotoLayoutBackupSection? TryReadPhotoLayoutSection(ref string? warning)
    {
        JsonElement? ReadOne(string fileName, ref string? w)
        {
            string path = Path.Combine(_configDirectory, fileName);
            if (!File.Exists(path)) return null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                AppendWarning(ref w, $"拼版配置 {fileName} 读取失败，已跳过。");
                return null;
            }
        }
        JsonElement? ori = ReadOne("photo-layout-orientation.json", ref warning);
        JsonElement? wm = ReadOne("photo-layout-watermark.json", ref warning);
        JsonElement? exp = ReadOne("photo-layout-export-settings.json", ref warning);
        return ori is null && wm is null && exp is null ? null : new PhotoLayoutBackupSection(ori, wm, exp);
    }

    private ParserAppOptions? TryReadParserOptions(ref string? warning)
    {
        string path = Path.Combine(_configDirectory, "asset-parser", "history.json");
        if (!File.Exists(path)) return null;
        try
        {
            var data = JsonSerializer.Deserialize<ParserLocalData>(File.ReadAllText(path), JsonOptions);
            return data?.Options;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            AppendWarning(ref warning, "素材解析下载目录设置暂不可读，已跳过。");
            return null;
        }
    }

    private ParserAuthData? TryReadLoginState(ref string? warning)
    {
        try
        {
            ParserAuthData auth = _authStore.Load();
            if (!string.IsNullOrWhiteSpace(_authStore.LastWarning))
                AppendWarning(ref warning, "登录态未能解密读取，导出未包含凭证；恢复后请重新登录。");
            return auth;
        }
        catch (Exception error)
        {
            AppendWarning(ref warning, "登录态读取失败，已跳过：" + error.Message);
            return null;
        }
    }

    private void MergeParserOptions(ParserAppOptions importedOptions)
    {
        string path = Path.Combine(_configDirectory, "asset-parser", "history.json");
        ParserLocalData data;
        if (File.Exists(path))
        {
            try
            {
                data = JsonSerializer.Deserialize<ParserLocalData>(File.ReadAllText(path), JsonOptions) ?? new ParserLocalData();
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                data = new ParserLocalData();
            }
        }
        else
        {
            data = new ParserLocalData();
        }
        data.Options = new ParserAppOptions
        {
            DownloadDirectory = importedOptions.DownloadDirectory?.Trim() ?? string.Empty,
            DownloadMode = string.IsNullOrWhiteSpace(importedOptions.DownloadMode) ? "manual" : importedOptions.DownloadMode.Trim(),
            ParseSource = ParserSource.Normalize(importedOptions.ParseSource),
            OpenFolderAfterDownload = importedOptions.OpenFolderAfterDownload,
            AutoDownloadAudio = importedOptions.AutoDownloadAudio,
            AutoDownloadVideo = importedOptions.AutoDownloadVideo,
            AutoDownloadImage = importedOptions.AutoDownloadImage,
            AutoDownloadText = importedOptions.AutoDownloadText
        };
        data.History ??= new List<ParserHistoryEntry>();
        WriteJsonAtomic(path, data);
    }

    private static void WriteJsonAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, JsonOptions);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { TryDeleteFile(temp); }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void AppendWarning(ref string? warning, string line)
    {
        warning = string.IsNullOrWhiteSpace(warning) ? line : warning + Environment.NewLine + line;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private sealed class BackupEnvelope
    {
        [JsonPropertyName("format")]
        public string Format { get; set; } = BackupFormat;
        [JsonPropertyName("backupVersion")]
        public int BackupVersion { get; set; } = ConfigBackupService.BackupVersion;
        [JsonPropertyName("exportedAt")]
        public DateTimeOffset ExportedAt { get; set; }
        [JsonPropertyName("appVersion")]
        public string AppVersion { get; set; } = string.Empty;
        [JsonPropertyName("containsCredentials")]
        public bool ContainsCredentials { get; set; }
        [JsonPropertyName("settings")]
        public WinUiSettings? Settings { get; set; }
        [JsonPropertyName("bossKey")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? BossKey { get; set; }
        [JsonPropertyName("photoLayout")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PhotoLayoutBackupSection? PhotoLayout { get; set; }
        [JsonPropertyName("parserOptions")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ParserAppOptions? ParserOptions { get; set; }
        [JsonPropertyName("loginState")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ParserAuthData? LoginState { get; set; }
    }

    private sealed record PhotoLayoutBackupSection(
        [property: JsonPropertyName("orientation"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Orientation,
        [property: JsonPropertyName("watermark"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Watermark,
        [property: JsonPropertyName("exportSettings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? ExportSettings);

    private sealed record BackupManifestEntry(string RelativePath, bool Existed);
    private sealed record BackupManifest(DateTimeOffset CreatedAt, List<BackupManifestEntry> Files);
}
