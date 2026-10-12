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

using MediaTools.Core.Logging;

namespace MediaTools.Modules.BossKey
{
    public class WindowItem : INotifyPropertyChanged
    {
        private readonly WindowSnapshot _snapshot;

        public WindowItem(WindowSnapshot snapshot)
        {
            _snapshot = snapshot;
            Status = snapshot.Status;
        }

        public long Hwnd { get { return _snapshot.Hwnd.ToInt64(); } }
        public string HandleText { get { return WindowRecord.FormatHandle(Hwnd); } }
        public string Title { get { return _snapshot.Title; } }
        public string ProcessName { get { return _snapshot.ProcessName; } }
        public int ProcessId { get { return _snapshot.ProcessId; } }
        public string ProcessPath { get { return _snapshot.ProcessPath; } }
        public string ProcessLabel
        {
            get
            {
                if (ProcessId > 0)
                {
                    return ProcessName + " (" + ProcessId.ToString() + ")";
                }
                return ProcessName;
            }
        }
        public string ClassName { get { return _snapshot.ClassName; } }
        public string Status { get; private set; }

        public WindowRecord ToRecord()
        {
            WindowRecord record = new WindowRecord();
            record.Hwnd = Hwnd;
            record.Title = Title;
            record.ProcessName = ProcessName;
            record.ProcessId = ProcessId;
            record.ProcessPath = ProcessPath;
            record.ClassName = ClassName;
            record.BoundAtLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            return record;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(name));
            }
        }
    }

    public class HotkeyWindowTarget
    {
        public HotkeyWindowTarget(WindowRecord record, bool exists, bool isVisible)
        {
            Record = record;
            Exists = exists;
            IsVisible = isVisible;
        }

        public WindowRecord Record { get; private set; }
        public IntPtr Handle { get { return new IntPtr(Record.Hwnd); } }
        public string HandleText { get { return Record == null ? "" : Record.HandleText; } }
        public bool Exists { get; private set; }
        public bool IsVisible { get; private set; }
    }

    public class BoundWindowItem : INotifyPropertyChanged
    {
        public BoundWindowItem(WindowRecord record)
        {
            Record = record;
            RefreshStatus();
        }

        public WindowRecord Record { get; private set; }
        public IntPtr Handle { get { return new IntPtr(Record.Hwnd); } }
        public string HandleText { get { return Record.HandleText; } }
        public string ShortTitle { get { return MainWindowShorten(Record.Title, 32); } }
        public string FriendlyName
        {
            get
            {
                string process = string.IsNullOrEmpty(Record.ProcessName) ? "未知进程" : Record.ProcessName;
                if (Record.ProcessId > 0)
                {
                    process += " (" + Record.ProcessId.ToString() + ")";
                }
                string title = string.IsNullOrEmpty(Record.Title) ? "(无标题窗口)" : MainWindowShorten(Record.Title, 34);
                return process + " - " + title;
            }
        }
        public bool Exists { get; private set; }
        public bool IsVisible { get; private set; }
        public string Status { get; private set; }

        public bool ResolveIfNeeded(IntPtr ownHandle)
        {
            try
            {
                if (Record.Hwnd != 0)
                {
                    IntPtr current = Handle;
                    if (Win32.IsWindow(current))
                    {
                        WindowSnapshot currentSnapshot = Win32.GetWindowSnapshot(current, false);
                        if (Win32.IsLikelySameWindow(Record, currentSnapshot))
                        {
                            Win32.UpdateRecordFromSnapshot(Record, currentSnapshot);
                            return false;
                        }

                        AppLog.Warn("Bound HWND looks recycled. OldHwnd=" + HandleText +
                            ", BoundProcess=" + Record.ProcessName +
                            ", CurrentProcess=" + currentSnapshot.ProcessName);
                    }
                }

                WindowSnapshot match = Win32.FindBestWindowMatch(Record, ownHandle);
                if (match == null)
                {
                    return false;
                }

                long oldHwnd = Record.Hwnd;
                Win32.UpdateRecordFromSnapshot(Record, match);
                OnPropertyChanged("HandleText");
                OnPropertyChanged("ShortTitle");
                OnPropertyChanged("FriendlyName");
                AppLog.Info("Bound window auto-resolved. OldHwnd=" + WindowRecord.FormatHandle(oldHwnd) +
                    ", NewHwnd=" + HandleText +
                    ", ProcessId=" + Record.ProcessId.ToString() +
                    ", ProcessName=" + Record.ProcessName +
                    ", Title=" + Record.Title);
                return oldHwnd != Record.Hwnd;
            }
            catch (Exception ex)
            {
                AppLog.Error("Bound window resolve failed.", ex);
                return false;
            }
        }

        public void RefreshStatus()
        {
            IntPtr hwnd = Handle;
            Exists = Record.Hwnd != 0 && Win32.IsWindow(hwnd);
            if (!Exists)
            {
                IsVisible = false;
                Status = "已失效";
            }
            else if (!Win32.IsWindowVisible(hwnd))
            {
                IsVisible = false;
                Status = "已隐藏";
            }
            else if (Win32.IsIconic(hwnd))
            {
                IsVisible = true;
                Status = "已最小化";
            }
            else
            {
                IsVisible = true;
                Status = "可见";
            }

            OnPropertyChanged("Exists");
            OnPropertyChanged("IsVisible");
            OnPropertyChanged("Status");
        }

        private static string MainWindowShorten(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            {
                return value;
            }
            return value.Substring(0, maxLength - 1) + "…";
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(name));
            }
        }
    }

}
