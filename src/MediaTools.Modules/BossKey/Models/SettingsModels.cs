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

    [DataContract]
    public class WindowRecord
    {
        [DataMember]
        public long Hwnd;

        [DataMember]
        public string Title;

        [DataMember]
        public string ProcessName;

        [DataMember]
        public int ProcessId;

        [DataMember]
        public long ProcessStartTimeUtcTicks;

        [DataMember]
        public string ProcessPath;

        [DataMember]
        public string ClassName;

        [DataMember]
        public string BoundAtLocal;

        [DataMember]
        public string HiddenAtLocal;

        [DataMember]
        public string LastAction;

        [DataMember]
        public bool HasPreHideState;

        [DataMember]
        public bool WasVisibleBeforeHide;

        [DataMember]
        public bool WasMinimizedBeforeHide;

        [DataMember]
        public bool WasForegroundBeforeHide;

        [DataMember]
        public bool WasInTaskbarBeforeHide;

        [DataMember]
        public bool WasTrayOnlyBeforeHide;

        [DataMember]
        public List<TrayIconRecord> HiddenTrayIcons;

        [DataMember]
        public List<AudioMuteRecord> HiddenAudioSessions;

        public string HandleText { get { return FormatHandle(Hwnd); } }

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
