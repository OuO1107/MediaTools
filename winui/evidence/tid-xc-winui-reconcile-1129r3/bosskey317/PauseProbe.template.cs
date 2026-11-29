#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Microsoft.Win32.SafeHandles;
using MediaTools.Windows.BossKey;

internal sealed class PauseProbe
{
    private sealed record TrayButton(nint Toolbar, int ExplorerPid, int Command, nint Owner, int OwnerPid, bool Hidden, long ExplorerStartTicks);
    private sealed record TraySnapshot(TrayButton Button, BossKeyBinding Target, long ExplorerStartTicks);
    private sealed class Audio { public string Mute(BossKeyBinding[] windows) => ""; }
    private readonly Audio _audio = new();
    private readonly List<TraySnapshot> _tray = new();
    private static readonly Dictionary<nint, uint> Owners = new();
    private static readonly List<nint> Posted = new();
    private static string _path = "", _className = "Editor";
    private static long _createdTicks;
    private static int _pid, _identityError, _identityChecks;
    private static nint _visiting;
    private static bool _swapOwnerAfterIdentity, _payloadValid;
    private static Action<nint>? _beforeVisit;
    private static Action? _atPost;
    private static int _count, _failed;
    private static BossKeyBinding Reset()
    {
        using Process current = Process.GetCurrentProcess();
        _pid = current.Id; _createdTicks = current.StartTime.ToUniversalTime().Ticks;
        _path = @"C:\Apps\Editor.exe"; _identityError = 0; _identityChecks = 0;
        _beforeVisit = null; _atPost = null; _swapOwnerAfterIdentity = false; _payloadValid = true;
        Owners.Clear(); Posted.Clear();
        foreach (nint window in new nint[] { 101, 102, 201, 202 }) Owners.Add(window, (uint)_pid);
        Owners.Add(301, (uint)(_pid + 100000));
        return new() { Handle = 101, ProcessId = _pid, ProcessStartTicks = _createdTicks,
            ProcessPath = _path, ClassName = "Editor", Title = "原窗口" };
    }
    private static void Check(bool value, string label)
    { _count++; if (!value) _failed++; Console.WriteLine((value ? "PASS " : "FAIL ") + label); }
    private static bool IsWindow(nint window) => Owners.ContainsKey(window);
    private static uint GetWindowThreadProcessId(nint window, out uint pid)
    { return Owners.TryGetValue(window, out pid) ? 1u : 0u; }
    private static int GetClassName(nint window, StringBuilder name, int capacity)
    { name.Append(_className); return _className.Length; }
    private static SafeProcessHandle OpenProcess(uint access, bool inherit, int pid) => new((nint)1, false);
    private static bool QueryFullProcessImageName(SafeProcessHandle handle, uint flags, StringBuilder path, ref uint length)
    { path.Append(_path); length = (uint)_path.Length; return true; }
    private static bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exit, out long kernel, out long user)
    {
        created = new DateTime(_createdTicks, DateTimeKind.Utc).ToFileTimeUtc(); exit = kernel = user = 0;
        if (_swapOwnerAfterIdentity && _visiting != 0) Owners[_visiting] = (uint)(_pid + 100000);
        return true;
    }
    private static string CurrentSid() => "fixture-sid";
    // 仅替换 Windows 账号/会话边界；生产 ProcessIdentity 的路径与两次启动时间比较仍原文执行。
    private static void VerifyProcess(Process process, long ticks, string sid)
    {
        _identityChecks++;
        if (_identityError != 0) throw new Win32Exception(_identityError);
        if (process.Id != _pid || process.StartTime.ToUniversalTime().Ticks != ticks || sid != "fixture-sid")
            throw new BossKeyIdentityException("夹具身份不符");
    }
    private static bool PostMessage(nint window, uint message, nint wParam, nint lParam)
    {
        _atPost?.Invoke(); Posted.Add(window);
        _payloadValid &= message == 0x0319 && wParam == window && lParam == (nint)(47 << 16);
        return true;
    }
    private static bool Visit(nint window, Func<nint, nint, bool> callback)
    { _visiting = window; _beforeVisit?.Invoke(window); return callback(window, 0); }
    private static void EnumWindows(Func<nint, nint, bool> callback, nint unused)
    { foreach (nint window in new nint[] { 101, 102, 301 }) if (!Visit(window, callback)) break; }
    private static void EnumChildWindows(nint parent, Func<nint, nint, bool> callback, nint unused)
    { if (parent == 101) foreach (nint window in new nint[] { 201, 202 }) if (!Visit(window, callback)) break; }
    private static List<TrayButton> ScanTray(out string warning) { warning = ""; return new(); }
    private static bool ChangeTray(TraySnapshot saved, bool hide, out int error) { error = 0; return true; }
    private static void Checkpoint() { }

    /*__IDENTITY_METHODS__*/
    /*__PREPARE_METHOD__*/

    internal static int Main()
    {
        BossKeyBinding target = Reset();
        new PauseProbe().Prepare(new[] { target }, false);
        Check(Posted.SequenceEqual(new nint[] { 101, 201, 202, 102 }), "有效原进程的顶层及子窗口各暂停一次，排除其他 PID");
        Check(_payloadValid, "保持明确暂停 47，不改为播放暂停切换");
        foreach (string change in new[] { "path", "start", "error5", "error87", "error1460" })
        {
            target = Reset();
            _beforeVisit = window => {
                if (window != 101) return;
                switch (change)
                {
                    case "path": _path = @"C:\Apps\Reused.exe"; break;
                    case "start": _createdTicks++; break;
                    case "error5": _identityError = 5; break;
                    case "error87": _identityError = 87; break;
                    case "error1460": _identityError = 1460; break;
                }
            };
            new PauseProbe().Prepare(new[] { target }, false);
            Check(Posted.Count == 0, "收集身份后变化不得收到暂停消息 " + change);
        }
        foreach (string change in new[] { "path", "start", "unknown" })
        {
            target = Reset();
            _beforeVisit = window => {
                if (window != 201) return;
                if (change == "path") _path = @"C:\Apps\Another.exe";
                else if (change == "start") _createdTicks++;
                else _identityError = 5;
            };
            new PauseProbe().Prepare(new[] { target }, false);
            Check(Posted.SequenceEqual(new nint[] { 101 }), "每条消息重核：首窗发送后变化拦住子窗及后续顶层窗 " + change);
        }
        foreach (string change in new[] { "path", "start", "unknown" })
        {
            target = Reset();
            _beforeVisit = window => {
                if (window != 202) return;
                if (change == "path") _path = @"C:\Apps\SecondChildReused.exe";
                else if (change == "start") _createdTicks++;
                else _identityError = 87;
            };
            new PauseProbe().Prepare(new[] { target }, false);
            Check(Posted.SequenceEqual(new nint[] { 101, 201 }), "第二子窗口发送前身份变化只阻止该窗口及之后消息 " + change);
        }
        target = Reset(); _path = @"C:\Apps\AlreadyReused.exe";
        new PauseProbe().Prepare(new[] { target }, false);
        Check(Posted.Count == 0, "初始身份已变仍 fail-closed");
        target = Reset();
        _beforeVisit = _ => _swapOwnerAfterIdentity = true;
        new PauseProbe().Prepare(new[] { target }, false);
        Check(Posted.Count == 0, "进程复核后窗口归属已换，最后归属守卫拒绝发送");
        target = Reset();
        _atPost = () => _path = @"C:\Apps\TooLate.exe";
        new PauseProbe().Prepare(new[] { target }, false);
        Check(Posted.Count >= 1, "残余窗口演示：最后核验之后才变仍可能发送，不宣称消除竞态");
        Console.WriteLine($"R5_PAUSE assertions={_count} failed={_failed}; 生产 Prepare/Identity/ProcessIdentity/WindowOwner 原文，Win32 边界为替身。");
        return _failed == 0 ? 0 : 1;
    }
}
