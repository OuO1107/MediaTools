using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;
using Drawing = System.Drawing;

namespace MediaTools.Modules.BossKey
{
    [DataContract]
    public class BossKeyState
    {
        [DataMember]
        public HotkeySettings Hotkey;

        [DataMember]
        public List<WindowRecord> BoundWindows;

        [DataMember]
        public List<WindowRecord> LastHiddenWindows;

        [DataMember]
        public bool StartWithWindows;

        [DataMember]
        public bool StartMinimized;

        [DataMember]
        public bool StartAsAdministrator;

        [DataMember]
        public bool MinimizeToTray;

        [DataMember]
        public bool HiddenSession;

        [DataMember]
        public int SettingsVersion;

        public BossKeyState()
        {
            Hotkey = new HotkeySettings();
            BoundWindows = new List<WindowRecord>();
            LastHiddenWindows = new List<WindowRecord>();
            MinimizeToTray = true;
            StartAsAdministrator = true;
            SettingsVersion = 5;
        }

        public void EnsureDefaults()
        {
            if (Hotkey == null)
            {
                Hotkey = new HotkeySettings();
            }
            Hotkey.EnsureDefaults();
            if (BoundWindows == null)
            {
                BoundWindows = new List<WindowRecord>();
            }
            if (LastHiddenWindows == null)
            {
                LastHiddenWindows = new List<WindowRecord>();
            }
            if (SettingsVersion < 2)
            {
                StartAsAdministrator = true;
                SettingsVersion = 2;
            }
            if (SettingsVersion < 3)
            {
                StartAsAdministrator = false;
                SettingsVersion = 3;
            }
            if (SettingsVersion < 4)
            {
                StartAsAdministrator = true;
                SettingsVersion = 4;
            }
            if (SettingsVersion < 5)
            {
                SettingsVersion = 5;
            }
        }
    }

    [DataContract]
    public class HotkeySettings
    {
        [DataMember]
        public uint Modifiers;

        [DataMember]
        public uint Key;

        [DataMember]
        public string Display;

        public HotkeySettings()
        {
            Modifiers = Win32.MOD_CONTROL | Win32.MOD_ALT;
            Key = 0x48;
            Display = "Ctrl + Alt + H";
        }

        public void EnsureDefaults()
        {
            if (Key == 0)
            {
                Modifiers = Win32.MOD_CONTROL | Win32.MOD_ALT;
                Key = 0x48;
            }
            Display = HotkeyFormatter.ToText(Modifiers, Key);
        }
    }

    /// <summary>
    /// 已绑定的窗口记录。
    ///
    /// <b>成员必须是属性，不能用字段</b>（历史 bug）：
    /// 本类原本全是 <c>[DataMember] public string Title;</c> 这样的<b>公有字段</b>，
    /// 而 WPF 的绑定引擎（ListView 的 DisplayMemberPath、ItemTemplate 里的
    /// <c>{Binding Title}</c>）<b>只走属性反射、不读字段</b>。
    /// 路径解析失败<b>不抛异常也不写日志</b>，只是安静地生成一个空 TextBlock ——
    /// 表现是「已绑定窗口」列表里只有一条什么都没有的灰带，
    /// 而 ListViewItem 高度、行数全都正常（44px），肉眼很难判断是绑定失败还是没数据。
    ///
    /// 改成 auto 属性后<b>序列化完全兼容</b>：SettingsStore 用的是
    /// <c>DataContractJsonSerializer</c>，它认的是 <see cref="DataMemberAttribute"/> 标记，
    /// 与成员是字段还是属性无关。已落盘的 settings.json 能正常反序列化。
    /// </summary>
    [DataContract]
    public class WindowRecord
    {
        [DataMember]
        public long Hwnd { get; set; }

        [DataMember]
        public string Title { get; set; }

        [DataMember]
        public string ProcessName { get; set; }

        [DataMember]
        public int ProcessId { get; set; }

        [DataMember]
        public long ProcessStartTimeUtcTicks { get; set; }

        [DataMember]
        public string ProcessPath { get; set; }

        [DataMember]
        public string ClassName { get; set; }

        [DataMember]
        public string BoundAtLocal { get; set; }

        [DataMember]
        public string HiddenAtLocal { get; set; }

        [DataMember]
        public string LastAction { get; set; }

        [DataMember]
        public bool HasPreHideState { get; set; }

        [DataMember]
        public bool WasVisibleBeforeHide { get; set; }

        [DataMember]
        public bool WasMinimizedBeforeHide { get; set; }

        [DataMember]
        public bool WasForegroundBeforeHide { get; set; }

        [DataMember]
        public bool WasInTaskbarBeforeHide { get; set; }

        [DataMember]
        public bool WasTrayOnlyBeforeHide { get; set; }

        [DataMember]
        public List<TrayIconRecord> HiddenTrayIcons { get; set; }

        [DataMember]
        public List<AudioMuteRecord> HiddenAudioSessions { get; set; }

        /// <summary>
        /// 上次按规则成功匹配到真实窗口的本地时间。
        /// 用于判断这条绑定是不是已经变成僵尸（程序卸了 / 窗口类名改了）。
        /// 旧配置迁移上来时是 null，首次重绑成功会补上。
        /// </summary>
        [DataMember]
        public string LastMatchedLocal { get; set; }

        /// <summary>
        /// 连续重绑失败的次数。进程没启动是正常情况（不算失效），
        /// 只有长时间一直匹配不上才会累加到这里并触发清理。
        /// </summary>
        [DataMember]
        public int RuleMissCount { get; set; }

        public string HandleText { get { return FormatHandle(Hwnd); } }

        /// <summary>
        /// 绑定规则（进程名 + 类名 + 进程路径）。这是跨重启识别窗口的依据，
        /// Hwnd 只是「本次会话的快捷方式」，每次进程重启都会变。
        /// </summary>
        public string RuleKey { get { return Win32.GetRuleKey(this); } }

        /// <summary>规则是否完整到足以跨重启重新认出窗口。</summary>
        public bool HasUsableRule
        {
            get
            {
                return !string.IsNullOrEmpty(ProcessName) || !string.IsNullOrEmpty(ProcessPath);
            }
        }

        /// <summary>
        /// 兜底显示文本。
        ///
        /// <b>为什么必须显式写 ToString</b>：本类的成员是<b>公有字段</b>（带
        /// <see cref="DataMemberAttribute"/>，改属性会破坏已落盘的 JSON 兼容），
        /// 而 WPF 的绑定引擎<b>只走属性、不读字段</b>。
        /// 于是 ListView 的 <c>DisplayMemberPath = "Title"</c> 解析失败，
        /// 静默回退到 <c>Object.ToString()</c> —— 默认实现返回
        /// "MediaTools.Modules.BossKey.WindowRecord"，界面上就是一串类型名。
        ///
        /// 类比：同目录的 WindowSnapshot 已经改成 auto 属性解决同类问题；
        /// 这里因为序列化契约不能改，只能靠 ToString 兜底。
        /// </summary>
        public override string ToString()
        {
            return string.IsNullOrEmpty(Title) ? "(无标题)" : Title;
        }

        public WindowRecord Clone()
        {
            return new WindowRecord
            {
                Hwnd = Hwnd,
                Title = Title,
                ProcessName = ProcessName,
                ProcessId = ProcessId,
                ProcessStartTimeUtcTicks = ProcessStartTimeUtcTicks,
                ProcessPath = ProcessPath,
                ClassName = ClassName,
                BoundAtLocal = BoundAtLocal,
                HiddenAtLocal = HiddenAtLocal,
                LastAction = LastAction,
                HasPreHideState = HasPreHideState,
                WasVisibleBeforeHide = WasVisibleBeforeHide,
                WasMinimizedBeforeHide = WasMinimizedBeforeHide,
                WasForegroundBeforeHide = WasForegroundBeforeHide,
                WasInTaskbarBeforeHide = WasInTaskbarBeforeHide,
                WasTrayOnlyBeforeHide = WasTrayOnlyBeforeHide,
                HiddenTrayIcons = CloneTrayIcons(HiddenTrayIcons),
                HiddenAudioSessions = CloneAudioRecords(HiddenAudioSessions)
            };
        }

        private static List<TrayIconRecord> CloneTrayIcons(List<TrayIconRecord> icons)
        {
            if (icons == null)
            {
                return null;
            }

            List<TrayIconRecord> result = new List<TrayIconRecord>();
            foreach (TrayIconRecord icon in icons)
            {
                if (icon != null)
                {
                    result.Add(icon.Clone());
                }
            }
            return result;
        }

        private static List<AudioMuteRecord> CloneAudioRecords(List<AudioMuteRecord> records)
        {
            if (records == null)
            {
                return null;
            }

            List<AudioMuteRecord> result = new List<AudioMuteRecord>();
            foreach (AudioMuteRecord record in records)
            {
                if (record != null)
                {
                    result.Add(record.Clone());
                }
            }
            return result;
        }

        public static string FormatHandle(long hwnd)
        {
            return "0x" + hwnd.ToString(IntPtr.Size == 8 ? "X16" : "X8");
        }
    }

    [DataContract]
    public class TrayIconRecord
    {
        [DataMember]
        public long ToolbarHwnd;

        [DataMember]
        public int CommandId;

        [DataMember]
        public long OwnerHwnd;

        [DataMember]
        public int ProcessId;

        public TrayIconRecord Clone()
        {
            return new TrayIconRecord
            {
                ToolbarHwnd = ToolbarHwnd,
                CommandId = CommandId,
                OwnerHwnd = OwnerHwnd,
                ProcessId = ProcessId
            };
        }
    }

    [DataContract]
    public class AudioMuteRecord
    {
        [DataMember]
        public int ProcessId;

        [DataMember]
        public bool WasMuted;

        public AudioMuteRecord Clone()
        {
            return new AudioMuteRecord
            {
                ProcessId = ProcessId,
                WasMuted = WasMuted
            };
        }
    }

}
