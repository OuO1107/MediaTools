#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using MediaTools.Windows.BossKey;

namespace MediaTools.Windows.BossKey
{
    internal sealed class BossKeyRecoveryStore : IDisposable
    {
        private readonly string _file;
        internal BossKeyRecoveryStore(string directory)
        {
            Directory.CreateDirectory(directory);
            _file = Path.Combine(directory, "tray-test.json");
            if (File.Exists(_file)) throw new IOException("需要全新的老板键测试目录。");
        }
        internal string? Read() => File.Exists(_file) ? File.ReadAllText(_file) : null;
        internal void Save(string? document)
        {
            if (document is null) File.Delete(_file);
            else File.WriteAllText(_file, document);
        }
        public void Dispose() { }
    }
}

public static class StudioTrayDesktop
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Handle;
        public uint Kind;
        public nuint Command;
        public nint Data;
        public uint Time;
        public int Left, Top;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Point { public int Left, Top; }

    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] public static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] public static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int left, int top);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int left, int top, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);

    public static void Click(bool right, bool twice)
    {
        for (int index = 0; index < (twice ? 2 : 1); index++)
        {
            if (index != 0) Thread.Sleep(65);
            mouse_event(right ? 8u : 2u, 0, 0, 0, 0);
            mouse_event(right ? 16u : 4u, 0, 0, 0, 0);
        }
    }

    private static string Toggle(BossKeySession session, bool hide)
    {
        keybd_event(0x87, 0, 0, 0);
        keybd_event(0x87, 0, 2, 0);
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 2000)
        {
            if (PeekMessage(out var message, -1, 0x312, 0x312, 1) && (message.Data >> 16) == 0x87)
            {
                session.Toggle((int)message.Command);
                var status = session.Status(1);
                if (!status.Ok || session.HasHidden != hide) throw new InvalidOperationException(status.Detail);
                return status.Detail;
            }
            Thread.Sleep(15);
        }
        throw new TimeoutException("没有收到 F24 热键消息。");
    }

    public static string CheckBossKey(nint window, int processId, string directory)
    {
        BossKeyNative.VerifyWindow(window, processId);
        using var native = new BossKeyNative(window, processId, BossKeyNative.CurrentSid(), Process.GetCurrentProcess().SessionId, directory);
        var session = new BossKeySession(native);
        try
        {
            session.Configure(Array.Empty<BossKeyBinding>(), new BossKeyOptions { HideSelf = true, PauseMedia = false });
            session.Apply(new BossKeyChord(0, 0x87));
            if (!session.Registered) throw new InvalidOperationException(session.Status(1).Detail);
            string hidden = Toggle(session, true);
            if (IsWindowVisible(window)) throw new InvalidOperationException("老板键没有隐藏测试窗口。");
            string restored = Toggle(session, false);
            BossKeyNative.VerifyWindow(window, processId);
            if (!IsWindowVisible(window)) throw new InvalidOperationException("老板键没有恢复测试窗口。");
            return $"F24 {hidden} visible=False → {restored} visible=True";
        }
        finally { session.Close(); }
    }
}
