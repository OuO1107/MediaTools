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
    public static class DiagnosticsHelper
    {
        public static bool IsRunningElevated()
        {
            try
            {
                WindowsIdentity identity = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    public static class HotkeyFormatter
    {
        public static string ToText(uint modifiers, uint virtualKey)
        {
            List<string> parts = new List<string>();
            if ((modifiers & Win32.MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((modifiers & Win32.MOD_ALT) != 0) parts.Add("Alt");
            if ((modifiers & Win32.MOD_SHIFT) != 0) parts.Add("Shift");
            if ((modifiers & Win32.MOD_WIN) != 0) parts.Add("Win");
            parts.Add(KeyName(virtualKey));
            return string.Join(" + ", parts.ToArray());
        }

        public static uint GetWin32Modifiers(ModifierKeys keys)
        {
            uint modifiers = 0;
            if ((keys & ModifierKeys.Control) == ModifierKeys.Control) modifiers |= Win32.MOD_CONTROL;
            if ((keys & ModifierKeys.Alt) == ModifierKeys.Alt) modifiers |= Win32.MOD_ALT;
            if ((keys & ModifierKeys.Shift) == ModifierKeys.Shift) modifiers |= Win32.MOD_SHIFT;
            if ((keys & ModifierKeys.Windows) == ModifierKeys.Windows) modifiers |= Win32.MOD_WIN;
            return modifiers;
        }

        public static bool IsModifierKey(Key key)
        {
            return key == Key.LeftCtrl || key == Key.RightCtrl ||
                   key == Key.LeftAlt || key == Key.RightAlt ||
                   key == Key.LeftShift || key == Key.RightShift ||
                   key == Key.LWin || key == Key.RWin ||
                   key == Key.System;
        }

        public static bool IsFunctionKey(Key key)
        {
            return key >= Key.F1 && key <= Key.F24;
        }

        private static string KeyName(uint virtualKey)
        {
            Key key = KeyInterop.KeyFromVirtualKey((int)virtualKey);
            if (key >= Key.A && key <= Key.Z)
            {
                return key.ToString();
            }
            if (key >= Key.D0 && key <= Key.D9)
            {
                return key.ToString().Substring(1);
            }
            if (key >= Key.NumPad0 && key <= Key.NumPad9)
            {
                return "Num " + key.ToString().Substring("NumPad".Length);
            }
            if (key == Key.Space) return "Space";
            if (key == Key.Return) return "Enter";
            if (key == Key.Escape) return "Esc";
            if (key == Key.Back) return "Backspace";
            if (key == Key.Delete) return "Delete";
            if (key == Key.Insert) return "Insert";
            if (key == Key.Next) return "PageDown";
            if (key == Key.Prior) return "PageUp";
            string value = key.ToString();
            if (value.StartsWith("Oem", StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(3);
            }
            return value;
        }
    }

}
