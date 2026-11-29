#nullable enable

using System;
using System.Buffers.Binary;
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

    // 仅状态/命令；不接受路径、外部 HWND、进程执行文本或业务载荷。
    public sealed class BossKeyPacket
    {
        [JsonRequired] public int Version { get; set; } = 1;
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
        [JsonIgnore] public BossKeyChord Chord => new(Modifiers, Key);

        public void Validate()
        {
            if (Version != 1 || Id < 0 || Detail is null || Detail.Length > 512
                || Kind is not ("hello" or "ping" or "apply" or "suspend" or "resume" or "restore" or "stop" or "status")
                || ((Kind is "apply" or "hello" or "status") && !Chord.IsValid))
                throw new InvalidDataException("老板键协议版本、命令或字段无效。");
        }
    }

    public sealed class BossKeyIdentityException : Exception
    {
        public const int AgentExitCode = 10;
        public BossKeyIdentityException(string message) : base(message) { }
    }

    public sealed class BossKeyAgentExitException : Exception
    {
        public int ExitCode { get; }
        public BossKeyAgentExitException(int code) : base(code == BossKeyIdentityException.AgentExitCode
            ? "小进程身份核验拒绝：账号/交互会话/主进程身份不匹配，不支持改账号授权。请用启动主界面的同一账号重试。"
            : $"小进程在握手前已退出（代码{code}），不是握手超时。") => ExitCode = code;
    }

    public static class BossKeyWire
    {
        public const int MaximumFrame = 4096;
        private static readonly JsonSerializerOptions Options = new() {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

        public static async Task WriteAsync(Stream stream, BossKeyPacket packet, CancellationToken token)
        {
            packet.Validate();
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packet, Options);
            if (bytes.Length > MaximumFrame) throw new InvalidDataException("老板键消息过长。");
            byte[] size = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            await stream.WriteAsync(size, token).ConfigureAwait(false);
            await stream.WriteAsync(bytes, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        public static async Task<BossKeyPacket> ReadAsync(Stream stream, CancellationToken token)
        {
            byte[] size = new byte[4];
            await stream.ReadExactlyAsync(size, token).ConfigureAwait(false);
            int length = BinaryPrimitives.ReadInt32LittleEndian(size);
            if (length < 2 || length > MaximumFrame) throw new InvalidDataException("老板键消息长度无效。");
            byte[] bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            BossKeyPacket packet = JsonSerializer.Deserialize<BossKeyPacket>(bytes, Options)
                ?? throw new InvalidDataException("老板键消息为空。");
            packet.Validate();
            return packet;
        }
    }
}
