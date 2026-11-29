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
            [JsonRequired] public int Version { get; set; } = 2;
            public uint Modifiers { get; set; }
            public uint Key { get; set; }
            public BossKeyBinding[] Bindings { get; set; } = Array.Empty<BossKeyBinding>();
            public BossKeyOptions Options { get; set; } = new();
        }
        private readonly string? _file;
        private BossKeyBinding[] _bindings = Array.Empty<BossKeyBinding>();
        public BossKeyBinding[] Bindings => _bindings.ToArray();
        public BossKeyOptions Options { get; private set; } = new();
        public BossKeyChord Saved { get; private set; } = BossKeyChord.Default;
        public string? LoadError { get; }
        public bool HasSaved { get; private set; }
        public bool CanSave => _file is not null && LoadError is null;

        public BossKeyPreferences(string? directory)
        {
            if (directory is null) { LoadError = "隔离设置目录不可用；老板键设置不能保存。"; return; }
            _file = Path.Combine(directory, "bosskey.json");
            try
            {
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(_file), new JsonSerializerOptions {
                    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
                });
                if (document is null || document.Version is not (1 or 2) || document.Options is null
                    || !new BossKeyChord(document.Modifiers, document.Key).IsValid)
                    throw new InvalidDataException("老板键文件版本或组合无效。");
                BossKeyPacket.ValidateBindings(document.Bindings);
                Saved = new BossKeyChord(document.Modifiers, document.Key);
                _bindings = document.Bindings.ToArray();
                Options = document.Options;
                HasSaved = true;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            { LoadError = $"老板键文件读取失败（0x{error.HResult:X8}）；原文件未改，修复后重启。"; }
        }

        public void Save(BossKeyChord chord) => Save(chord, _bindings, Options);
        public void SaveConfiguration(BossKeyBinding[] bindings, BossKeyOptions options) => Save(Saved, bindings, options);

        private void Save(BossKeyChord chord, BossKeyBinding[] bindings, BossKeyOptions options)
        {
            if (!CanSave || _file is null) throw new InvalidOperationException(LoadError ?? "老板键设置不可写。");
            if (!chord.IsValid) throw new ArgumentException("热键无效。", nameof(chord));
            ArgumentNullException.ThrowIfNull(options);
            BossKeyPacket.ValidateBindings(bindings);
            BossKeyBinding[] copy = bindings.ToArray();
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, new Document {
                        Modifiers = chord.Modifiers, Key = chord.Key, Bindings = copy, Options = options
                    });
                    stream.Flush(true);
                }
                File.Move(temporary, _file, true);
                Saved = chord;
                _bindings = copy;
                Options = options;
                HasSaved = true;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
