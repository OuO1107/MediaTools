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
    public class WindowSnapshot
    {
        public IntPtr Hwnd;
        public string Title;
        public string ProcessName;
        public int ProcessId;
        public string ProcessPath;
        public string ClassName;
        public string Status;
    }

    public class MediaPauseResult
    {
        public bool Success;
        public int Targets;

        public void AddAttempt(bool sent)
        {
            Targets++;
            Success = Success || sent;
        }

        public void Add(MediaPauseResult other)
        {
            if (other == null)
            {
                return;
            }
            Targets += other.Targets;
            Success = Success || other.Success;
        }
    }

}
