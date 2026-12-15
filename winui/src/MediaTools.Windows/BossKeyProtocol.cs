#nullable enable

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Windows.BossKey
{
    public readonly record struct BossKeyChord(uint Modifiers, uint Key)
    {
        public static BossKeyChord Default => new(3, 0x48);
        public bool IsValid => (Modifiers & ~15u) == 0 && Key >= 8 && Key <= 0xFE
            && Key is not (0x10 or 0x11 or 0x12 or 0x1B or 0x5B or 0x5C or 0x7B
                or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5)
            && (Modifiers != 0 || (Key >= 0x70 && Key <= 0x87));

        public override string ToString()
        {
            string value = ((Modifiers & 2) != 0 ? "Ctrl + " : "")
                + ((Modifiers & 1) != 0 ? "Alt + " : "")
                + ((Modifiers & 4) != 0 ? "Shift + " : "")
                + ((Modifiers & 8) != 0 ? "Win + " : "");
            return value + (Key >= 0x70 && Key <= 0x87 ? "F" + (Key - 0x6F)
                : Key >= 0x30 && Key <= 0x39 || Key >= 0x41 && Key <= 0x5A ? ((char)Key).ToString()
                : Key >= 0x60 && Key <= 0x69 ? "Num " + (Key - 0x60)
                : Key switch {
                    0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x20 => "Space", 0x21 => "PageUp", 0x22 => "PageDown", 0x23 => "End", 0x24 => "Home",
                    0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down", 0x2D => "Insert", 0x2E => "Delete",
                    0x6A => "Num *", 0x6B => "Num +", 0x6C => "Num Separator", 0x6D => "Num -", 0x6E => "Num .", 0x6F => "Num /",
                    0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/", 0xC0 => "`",
                    0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'", _ => $"VK 0x{Key:X2}"
                });
        }
    }

    // HWND 仅作缓存；执行前仍须从本会话窗口表复核路径、PID 和启动时间。
    public sealed record BossKeyBinding
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N");
        public string ProcessPath { get; init; } = "";
        public long ProcessStartTicks { get; init; }
        public int ProcessId { get; init; }
        public long Handle { get; init; }
        public string Title { get; init; } = "";
        public string ClassName { get; init; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool NeedsReselection { get; init; }
        [JsonIgnore] public string Display => Title + "\n" + ProcessPath + (NeedsReselection ? " · 匹配冲突，请重新选择" : Handle == 0 ? " · 未定位，启动后自动重试" : "");
        public bool IsValid => Guid.TryParseExact(Id, "N", out _) && ProcessId > 0 && ProcessStartTicks > 0
            && ProcessStartTicks <= DateTime.MaxValue.Ticks && Handle >= 0
            && !string.IsNullOrWhiteSpace(ProcessPath) && ProcessPath.Length <= 1024
            && !ProcessPath.Contains('\0') && Title is not null && Title.Length <= 512
            && ClassName is not null && ClassName.Length is > 0 and <= 256;
        [JsonIgnore] public string ProcessName => Path.GetFileName(ProcessPath);
        public override string ToString() => Display;
    }

    public sealed record BossKeyOptions
    {
        public bool RestoreOnExit { get; init; } = true;
        public bool HideSelf { get; init; }
        public bool HideTray { get; init; }
        public bool MatchByProcessName { get; init; } = true;
        public bool PauseMedia { get; init; } = true;
    }

    public sealed record BossKeyPreset
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N");
        public string Name { get; init; } = "";
        public BossKeyBinding[] TargetWindows { get; init; } = Array.Empty<BossKeyBinding>();

        public bool IsValid => Guid.TryParseExact(Id, "N", out _) && !string.IsNullOrWhiteSpace(Name)
            && Name.Trim().Length <= 40 && !Name.Contains('\0') && TargetWindows is not null;
    }

    // 只传老板键目标和有界命令；不接受执行文本、业务文件或任意文件读写请求。
    public sealed class BossKeyPacket
    {
        [JsonRequired] public int Version { get; set; } = 2;
        public int Id { get; set; }
        public string Kind { get; set; } = "";
        public uint Modifiers { get; set; }
        public uint Key { get; set; }
        public bool Registered { get; set; }
        public bool Suspended { get; set; }
        public bool Hidden { get; set; }
        public bool Ok { get; set; }
        public int Error { get; set; }
        public string Detail { get; set; } = "";
        public BossKeyBinding[] Bindings { get; set; } = Array.Empty<BossKeyBinding>();
        public BossKeyPreset[] Presets { get; set; } = Array.Empty<BossKeyPreset>();
        public string SelectedPresetId { get; set; } = "";
        public BossKeyBinding[] Candidates { get; set; } = Array.Empty<BossKeyBinding>();
        public BossKeyOptions Options { get; set; } = new();
        public int HiddenCount { get; set; }
        [JsonIgnore] public BossKeyChord Chord => new(Modifiers, Key);

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool MoreCandidates { get; set; }
        public const int MaximumBindings = 64;
        public const int MaximumCandidates = 128;
        public static void ValidateBindings(IReadOnlyList<BossKeyBinding>? bindings, int maximum = MaximumBindings)
        {
            if (bindings is null || bindings.Count > maximum || bindings.Any(b => b is null || !b.IsValid)
                || bindings.Select(b => b.Id).Distinct(StringComparer.Ordinal).Count() != bindings.Count)
                throw new InvalidDataException("绑定窗口清单无效或超过上限。");
        }

        public void Validate()
        {
            ValidateFields();
            if (Kind is "hello" or "configure" or "status") BossKeyWire.Encode(this);
        }

        internal void ValidateFields()
        {
            if (Version != 2 || Id < 0 || Detail is null || Detail.Length > 512 || Options is null || SelectedPresetId is null
                || HiddenCount < 0 || HiddenCount > 65
                || Kind is not ("hello" or "ping" or "apply" or "suspend" or "resume" or "toggle" or "restore" or "stop"
                    or "configure" or "enumerate" or "foreground" or "status")
                || ((Kind is "apply" or "hello" or "status") && !Chord.IsValid))
                throw new InvalidDataException("老板键协议版本、命令或字段无效。");
            ValidateBindings(Bindings);
            if (Presets is null || Presets.Length > 64 || Presets.Any(p => p is null || !p.IsValid))
                throw new InvalidDataException("老板键场景预设无效或超过上限。");
            foreach (BossKeyPreset preset in Presets) ValidateBindings(preset.TargetWindows);
            if (Presets.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != Presets.Length
                || Presets.Select(p => p.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Presets.Length
                || (SelectedPresetId.Length != 0 && Presets.All(p => p.Id != SelectedPresetId)))
                throw new InvalidDataException("老板键场景名称重复或当前场景不存在。");
            ValidateBindings(Candidates, MaximumCandidates);
            if (MoreCandidates && Candidates.Length is 0 or >= MaximumCandidates)
                throw new InvalidDataException("窗口分页数据无效。");
            if (Kind != "status" && Candidates.Length != 0)
                throw new InvalidDataException("请求不能伪造候选窗口列表。");
            if (Kind is not ("hello" or "configure" or "status") && (Bindings.Length != 0 || Presets.Length != 0 || SelectedPresetId.Length != 0))
                throw new InvalidDataException("此命令不能修改绑定清单。");
        }
    }

    public sealed class BossKeyIdentityException : Exception
    {
        public const int AgentExitCode = 10;
        public BossKeyIdentityException(string message) : base(message) { }
    }

    public sealed class BossKeyAgentExitException : Exception
    {
        /// <summary>守护进程在握手窗口内没等到 hello 就退出；与"未预期异常（1）"区分开。</summary>
        public const int HandshakeTimeoutExitCode = 3;
        public const int ElevationRequiredExitCode = 4;
        public const int InvalidParametersExitCode = 5;
        public int ExitCode { get; }
        public BossKeyAgentExitException(int code) : base(code switch
        {
            ElevationRequiredExitCode => "老板键没有获得管理员授权。请点“启动守护”，在 Windows 授权窗口选择“是”；取消授权时不会注册快捷键。",
            InvalidParametersExitCode => "老板键启动信息无效。请退出应用后重新打开；仍失败时请重新解压完整候选包，不要单独复制小进程。",
            2 => "老板键小进程未能启动。请退出应用后重新打开，并在 Windows 授权窗口选择“是”；仍失败时请保留诊断日志。",
            BossKeyIdentityException.AgentExitCode => "小进程身份核验拒绝：账号/交互会话/主进程身份不匹配，不支持改账号授权。请用启动主界面的同一账号重试。",
            HandshakeTimeoutExitCode => "小进程未在握手窗口内完成 hello（代码3：握手等待超时），本次未注册热键，可直接重试。",
            _ => $"小进程在握手前已退出（代码{code}），不是握手超时。"
        }) => ExitCode = code;
    }

    public static class BossKeyWire
    {
        public const int MaximumFrame = 1024 * 1024; // 有界窗口清单；不允许无界 JSON 分配。
        private static readonly JsonSerializerOptions Options = new() {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

        internal static byte[] Encode(BossKeyPacket packet)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet, Options);
            if (bytes.Length > MaximumFrame)
                throw new InvalidDataException("老板键消息超过 1 MiB，请减少场景或绑定窗口后重试。");
            return bytes;
        }

        // 按实际握手和配置包的字段编码，并为后续请求保留最长序号。
        internal static void ValidateConfiguration(BossKeyBinding[] bindings, BossKeyOptions options,
            BossKeyPreset[] presets, string selectedPresetId, BossKeyChord chord)
        {
            new BossKeyPacket {
                Id = int.MaxValue, Kind = "configure", Modifiers = chord.Modifiers, Key = chord.Key,
                Bindings = bindings, Options = options, Presets = presets, SelectedPresetId = selectedPresetId
            }.Validate();
        }

        // 每页最多 16 个候选，即使 65 个窗口的路径、标题、类名均按六字节转义也有余量。
        public static async Task WriteStatusAsync(Stream stream, BossKeyPacket status, CancellationToken token)
        {
            if (status.Kind != "status" || status.MoreCandidates) throw new InvalidDataException("无效的老板键回复。");
            status.ValidateFields();
            var candidates = status.Candidates;
            const int pageSize = 16;
            try
            {
                for (int offset = 0; ; offset += pageSize)
                {
                    status.Candidates = candidates.Skip(offset).Take(pageSize).ToArray();
                    status.MoreCandidates = offset + pageSize < candidates.Length;
                    await WriteAsync(stream, status, token).ConfigureAwait(false);
                    if (!status.MoreCandidates) break;
                }
            }
            finally { status.Candidates = candidates; status.MoreCandidates = false; }
        }

        public static async Task<BossKeyPacket> ReadStatusAsync(Stream stream, int id, bool enumerate, CancellationToken token)
        {
            async Task<BossKeyPacket> ReadPage()
            {
                var page = await ReadAsync(stream, token).ConfigureAwait(false);
                if (page.Kind != "status" || page.Id != id || (page.Registered && page.Suspended)
                    || (page.MoreCandidates && !enumerate))
                    throw new InvalidDataException("老板键回复类型、序号或状态不匹配。");
                return page;
            }
            BossKeyPacket first = await ReadPage().ConfigureAwait(false);
            if (!first.MoreCandidates) return first;
            var all = new List<BossKeyBinding>(first.Candidates);
            BossKeyPacket next;
            do
            {
                next = await ReadPage().ConfigureAwait(false);
                if (next.Candidates.Length == 0 || all.Count + next.Candidates.Length > BossKeyPacket.MaximumCandidates)
                    throw new InvalidDataException("窗口分页数量无效或超过上限。");
                all.AddRange(next.Candidates);
            } while (next.MoreCandidates);
            BossKeyPacket.ValidateBindings(all, BossKeyPacket.MaximumCandidates);
            first.Candidates = all.ToArray();
            first.MoreCandidates = false;
            return first;
        }

        public static async Task WriteAsync(Stream stream, BossKeyPacket packet, CancellationToken token)
        {
            packet.ValidateFields();
            byte[] bytes = Encode(packet);
            byte[] size = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            await stream.WriteAsync(size, token).ConfigureAwait(false);
            await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        public static async Task<BossKeyPacket> ReadAsync(Stream stream, CancellationToken token)
        {
            byte[] size = new byte[4];
            // 命名管道上被 token 取消的 ReadExactlyAsync 会读到 0 字节并抛 EndOfStreamException，
            // 让"超时"伪装成"对端退出"。这里显式循环，把取消和对端关闭分开。
            if (!await ReadExactAsync(stream, size, token).ConfigureAwait(false))
                throw new EndOfStreamException("老板键对端已关闭管道。");
            int length = BinaryPrimitives.ReadInt32LittleEndian(size);
            if (length < 2 || length > MaximumFrame) throw new InvalidDataException("老板键消息长度无效。");
            byte[] bytes = new byte[length];
            if (!await ReadExactAsync(stream, bytes, token).ConfigureAwait(false))
                throw new EndOfStreamException("老板键对端在消息中途关闭管道。");
            BossKeyPacket packet = JsonSerializer.Deserialize<BossKeyPacket>(bytes, Options)
                ?? throw new InvalidDataException("老板键消息为空。");
            packet.ValidateFields(); // 读入长度已在分配前校验。
            return packet;
        }

        /// <summary>读满缓冲；返回 false 表示对端在读完前关闭（真正的 EOF），取消一律抛 OperationCanceledException。</summary>
        private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken token)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                token.ThrowIfCancellationRequested();
                int read;
                try { read = await stream.ReadAsync(buffer.AsMemory(offset), token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (IOException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
                if (read == 0)
                {
                    token.ThrowIfCancellationRequested();
                    return false;
                }
                offset += read;
            }
            return true;
        }
    }
}
