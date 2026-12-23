#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaTools.Windows.BossKey
{
    // 与设置分离的写前恢复账本；锁持有到 helper 退出，拒绝两个实例互相覆盖旧账。
    internal sealed class BossKeyRecoveryStore : IDisposable
    {
        private readonly string _file;
        private readonly FileStream _lease;
        internal BossKeyRecoveryStore(string directory)
        {
            Directory.CreateDirectory(directory);
            _file = Path.Combine(directory, "pending.json");
            _lease = CreateFile(Path.Combine(directory, "recovery.lock"), FileMode.OpenOrCreate);
        }
        private static FileStream CreateFile(string file, FileMode mode)
        {
            if (!OperatingSystem.IsWindows()) return new FileStream(file, mode, FileAccess.ReadWrite, FileShare.None);
            // 显式管理员所有权，避免普通令牌凭文件所有者隐含的 WRITE_DAC 改写提权恢复指令。
            var security = new FileSecurity();
            security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)");
            return FileSystemAclExtensions.Create(new FileInfo(file), mode, FileSystemRights.FullControl,
                FileShare.None, 4096, FileOptions.None, security);
        }
        private static void VerifyFile(string file)
        {
            if (!OperatingSystem.IsWindows()) return;
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("老板键账本文件是重解析点，拒绝读取。");
            FileSecurity security = FileSystemAclExtensions.GetAccessControl(new FileInfo(file), AccessControlSections.Owner | AccessControlSections.Access);
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            if (security.GetOwner(typeof(SecurityIdentifier))?.Value != "S-1-5-32-544" || !security.AreAccessRulesProtected || rules.Count != 2)
                throw new InvalidDataException("老板键账本文件权限或来源无效，保留原件并停止启动。");
            foreach (FileSystemAccessRule rule in rules)
                if (rule.IdentityReference.Value is not ("S-1-5-18" or "S-1-5-32-544")
                    || rule.AccessControlType != AccessControlType.Allow || rule.FileSystemRights != FileSystemRights.FullControl
                    || rule.IsInherited || rule.InheritanceFlags != InheritanceFlags.None || rule.PropagationFlags != PropagationFlags.None)
                    throw new InvalidDataException("老板键账本文件 ACL 无效，拒绝读取。");
        }
        internal string? Read()
        {
            try
            {
                VerifyFile(_file);
                using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 4 * 1024 * 1024)
                    throw new InvalidDataException("老板键恢复账本超限；保留原文件，停止启动。");
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException) { return null; } // 只有确定不存在才是空账；权限/I/O 错误向上传播。
        }
        internal void Save(string? document)
        {
            if (document is null) { File.Delete(_file); return; }
            if (System.Text.Encoding.UTF8.GetByteCount(document) > 4 * 1024 * 1024)
                throw new InvalidDataException("老板键恢复账本超限，未继续隐藏。");
            string temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = CreateFile(temporary, FileMode.CreateNew))
                using (var writer = new StreamWriter(stream, System.Text.Encoding.UTF8, 4096, leaveOpen: true))
                {
                    writer.Write(document); writer.Flush(); stream.Flush(true);
                }
                File.Move(temporary, _file, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        public void Dispose() => _lease.Dispose();
    }

    public sealed class BossKeyPreferences
    {
        private sealed class Document
        {
            [JsonRequired] public int Version { get; set; } = 4;
            public uint Modifiers { get; set; }
            public uint Key { get; set; }
            public BossKeyBinding[] Bindings { get; set; } = Array.Empty<BossKeyBinding>();
            public BossKeyBinding[]? TargetWindows { get; set; }
            public BossKeyBinding? Binding { get; set; }
            public BossKeyOptions Options { get; set; } = new();
            public BossKeyPreset[] Presets { get; set; } = Array.Empty<BossKeyPreset>();
            public string SelectedPresetId { get; set; } = "";
        }
        private readonly string? _file;
        private BossKeyBinding[] _bindings = Array.Empty<BossKeyBinding>();
        private BossKeyPreset[] _presets = Array.Empty<BossKeyPreset>();
        public BossKeyBinding[] Bindings => _bindings.ToArray();
        public BossKeyPreset[] Presets => _presets.Select(p => p with { TargetWindows = p.TargetWindows.ToArray() }).ToArray();
        public string SelectedPresetId { get; private set; } = "";
        public BossKeyOptions Options { get; private set; } = new();
        public BossKeyChord Saved { get; private set; } = BossKeyChord.Default;
        public string? LoadError { get; private set; }
        public bool IsIsolatedReadOnly { get; }
        public bool RequiresHotkeyRebind { get; private set; }
        public bool HasSaved { get; private set; }
        public bool CanSave => _file is not null && (LoadError is null || RequiresHotkeyRebind);

        private static void EnsureTestPath(string path)
        {
            string full = Path.GetFullPath(path);
            string root = global::MediaTools.Core.AppPaths.TestRoot;
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("隔离老板键设置路径越出 TestRoot。");
            for (string? cursor = Path.GetDirectoryName(full); cursor is not null; cursor = Path.GetDirectoryName(cursor))
            {
                if ((Directory.Exists(cursor) || File.Exists(cursor))
                    && (File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("隔离老板键设置路径包含重解析点。");
                if (cursor.Equals(root, StringComparison.OrdinalIgnoreCase)) return;
            }
            throw new IOException("隔离老板键设置路径根校验失败。");
        }

        public BossKeyPreferences(string? directory)
        {
            if (directory is null) { LoadError = "隔离设置目录不可用；老板键设置不能保存。"; return; }
            _file = Path.Combine(directory, "bosskey.json");
            try
            {
                if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                {
                    EnsureTestPath(_file);
                    IsIsolatedReadOnly = true;
                    LoadError = "隔离模式老板键已关闭；不读取或修改真实偏好。";
                    return;
                }
                JsonElement config;
                bool migrated = false;
                try { config = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(_file)); }
                catch (FileNotFoundException)
                {
                    using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "settings.json")));
                    if (!settings.RootElement.TryGetProperty("LegacyMigration", out var record) || record.ValueKind != JsonValueKind.Object
                        || !record.TryGetProperty("BossKeyCandidate", out var candidate)) return;
                    config = candidate.Clone();
                    migrated = true;
                }
                var document = config.Deserialize<Document>(new JsonSerializerOptions {
                    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
                });
                if (document is null || document.Version is not (1 or 2 or 4) || document.Options is null
                    || (!migrated && !new BossKeyChord(document.Modifiers, document.Key).IsValid))
                    throw new InvalidDataException("老板键文件版本或组合无效。");
                BossKeyBinding[] bindings = document.TargetWindows ?? document.Bindings ?? Array.Empty<BossKeyBinding>();
                // 早期单目标字段自动扩为集合，保留热键与保护配置。
                if (bindings.Length == 0 && document.Binding is not null)
                    bindings = new[] { document.Binding };
                BossKeyPreset[] presets = document.Presets ?? Array.Empty<BossKeyPreset>();
                var chord = new BossKeyChord(document.Modifiers, document.Key);
                BossKeyWire.ValidateConfiguration(bindings, document.Options, presets, document.SelectedPresetId ?? "", chord);
                Saved = chord;
                _bindings = bindings.ToArray();
                Options = document.Options;
                if (!config.TryGetProperty(nameof(Document.Options), out var options)
                    || !options.TryGetProperty(nameof(BossKeyOptions.MatchByProcessName), out _))
                    Options = Options with { MatchByProcessName = document.Version == 4 };
                _presets = presets.Select(p => p with { TargetWindows = p.TargetWindows.ToArray() }).ToArray();
                SelectedPresetId = document.SelectedPresetId ?? "";
                HasSaved = true;
                RequiresHotkeyRebind = migrated && !Saved.IsValid;
                if (RequiresHotkeyRebind) LoadError = "旧热键不可用，请录制并应用新热键后再启动守护。";
                else if (!migrated && (document.Version != 4 || document.Binding is not null || document.TargetWindows is null))
                    Save(Saved, _bindings, Options, _presets, SelectedPresetId);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (InvalidDataException error) { LoadError = $"{error.Message}原文件未改，修复后重启。"; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { LoadError = global::MediaTools.Core.AppPaths.IsTestIsolationEnabled ? "隔离模式老板键已关闭。" : $"老板键文件读取失败（0x{error.HResult:X8}）；原文件未改，修复后重启。"; }
        }

        public static void ValidateJson(JsonElement config)
        {
            if (config.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("老板键配置必须是 JSON 对象。");
            var document = config.Deserialize<Document>(new JsonSerializerOptions
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            });
            if (document is null || document.Version is not (1 or 2 or 4) || document.Options is null)
                throw new InvalidDataException("老板键文件版本或选项无效。");
            var chord = new BossKeyChord(document.Modifiers, document.Key);
            if (!chord.IsValid)
                throw new InvalidDataException("老板键热键组合无效。");
            BossKeyBinding[] bindings = document.TargetWindows ?? document.Bindings ?? Array.Empty<BossKeyBinding>();
            if (bindings.Length == 0 && document.Binding is not null)
                bindings = new[] { document.Binding };
            BossKeyPreset[] presets = document.Presets ?? Array.Empty<BossKeyPreset>();
            BossKeyWire.ValidateConfiguration(bindings, document.Options, presets, document.SelectedPresetId ?? "", chord);
        }

        public void Save(BossKeyChord chord) => Save(chord, _bindings, Options, _presets, SelectedPresetId);
        public void SaveConfiguration(BossKeyBinding[] bindings, BossKeyOptions options) => Save(Saved, bindings, options, _presets, SelectedPresetId);
        public void SaveSceneConfiguration(BossKeyBinding[] bindings, BossKeyOptions options, BossKeyPreset[] presets, string selectedPresetId) =>
            Save(Saved, bindings, options, presets, selectedPresetId);

        private void Save(BossKeyChord chord, BossKeyBinding[] bindings, BossKeyOptions options, BossKeyPreset[] presets, string selectedPresetId)
        {
            if (global::MediaTools.Core.AppPaths.IsTestIsolationEnabled)
                throw new InvalidOperationException("隔离模式禁止保存老板键偏好。");
            if (!CanSave || _file is null) throw new InvalidOperationException(LoadError ?? "老板键设置不可写。");
            if (!chord.IsValid) throw new ArgumentException("热键无效。", nameof(chord));
            ArgumentNullException.ThrowIfNull(options);
            BossKeyWire.ValidateConfiguration(bindings, options, presets, selectedPresetId, chord);
            BossKeyBinding[] copy = bindings.ToArray();
            BossKeyPreset[] presetCopy = presets.Select(p => p with { TargetWindows = p.TargetWindows.ToArray() }).ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, new Document {
                        Version = 4, Modifiers = chord.Modifiers, Key = chord.Key, Bindings = copy, TargetWindows = copy,
                        Options = options, Presets = presetCopy, SelectedPresetId = selectedPresetId
                    });
                    stream.Flush(true);
                }
                File.Move(temporary, _file, true);
                Saved = chord;
                _bindings = copy;
                Options = options;
                _presets = presetCopy;
                SelectedPresetId = selectedPresetId;
                HasSaved = true;
                RequiresHotkeyRebind = false;
                LoadError = null;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
