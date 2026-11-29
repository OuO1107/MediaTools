#nullable enable

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaTools.Windows.BossKey
{
    public sealed class BossKeyPreferences
    {
        private sealed class Document
        {
            [JsonRequired] public int Version { get; set; } = 1;
            public uint Modifiers { get; set; }
            public uint Key { get; set; }
        }
        private readonly string? _file;
        public BossKeyChord Saved { get; private set; } = BossKeyChord.Default;
        public string? LoadError { get; }
        public bool HasSaved { get; private set; }
        public bool CanSave => _file is not null && LoadError is null;

        public BossKeyPreferences(string? directory)
        {
            if (directory is null) { LoadError = "隔离设置目录不可用；热键仅可查看，不能保存。"; return; }
            _file = Path.Combine(directory, "bosskey.json");
            try
            {
                var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(_file), new JsonSerializerOptions {
                    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
                });
                if (document is null || document.Version != 1 || !new BossKeyChord(document.Modifiers, document.Key).IsValid)
                    throw new InvalidDataException("热键文件版本或组合无效。");
                Saved = new BossKeyChord(document.Modifiers, document.Key);
                HasSaved = true;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            { LoadError = $"热键文件读取失败（0x{error.HResult:X8}）；原文件未改，修复后重启。"; }
        }

        public void Save(BossKeyChord chord)
        {
            if (!CanSave || _file is null) throw new InvalidOperationException(LoadError ?? "热键设置不可写。");
            if (!chord.IsValid) throw new ArgumentException("热键无效。", nameof(chord));
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, new Document { Modifiers = chord.Modifiers, Key = chord.Key });
                    stream.Flush(true);
                }
                File.Move(temporary, _file, true);
                Saved = chord;
                HasSaved = true;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
