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
    public static class AudioSessionManager
    {
        private static readonly Guid IAudioSessionManager2Id = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        private static readonly Guid AudioContext = new Guid("B055B055-B055-4000-9000-000000000001");
        private const int CLSCTX_ALL = 23;
        private const int AudioSessionStateActive = 1;

        public static List<AudioMuteRecord> MuteProcess(int processId)
        {
            List<AudioMuteRecord> records = new List<AudioMuteRecord>();
            if (processId <= 0)
            {
                return records;
            }

            WithProcessVolumes(processId, delegate(ISimpleAudioVolume volume)
            {
                bool muted;
                volume.GetMute(out muted);
                records.Add(new AudioMuteRecord { ProcessId = processId, WasMuted = muted });
                if (!muted)
                {
                    Guid context = AudioContext;
                    volume.SetMute(true, ref context);
                }
            });

            AppLog.Info("Audio mute attempted. ProcessId=" + processId.ToString() +
                ", Sessions=" + records.Count.ToString());
            return records;
        }

        public static bool HasActiveAudio(int processId)
        {
            bool active = false;
            if (processId <= 0)
            {
                return false;
            }

            WithProcessSessionControls(processId, delegate(IAudioSessionControl2 control)
            {
                int state;
                if (control.GetState(out state) == 0 && state == AudioSessionStateActive)
                {
                    active = true;
                }
            });
            return active;
        }

        public static void RestoreMute(List<AudioMuteRecord> records)
        {
            if (records == null || records.Count == 0)
            {
                return;
            }

            HashSet<int> restored = new HashSet<int>();
            foreach (AudioMuteRecord record in records)
            {
                if (record == null || record.ProcessId <= 0 || restored.Contains(record.ProcessId))
                {
                    continue;
                }

                restored.Add(record.ProcessId);
                bool targetMute = records.Where(x => x != null && x.ProcessId == record.ProcessId).Any(x => x.WasMuted);
                WithProcessVolumes(record.ProcessId, delegate(ISimpleAudioVolume volume)
                {
                    Guid context = AudioContext;
                    volume.SetMute(targetMute, ref context);
                });
                AppLog.Info("Audio mute restored. ProcessId=" + record.ProcessId.ToString() +
                    ", Muted=" + targetMute.ToString());
            }
        }

        private delegate void VolumeAction(ISimpleAudioVolume volume);
        private delegate void SessionAction(IAudioSessionControl2 control);

        private static void WithProcessVolumes(int processId, VolumeAction action)
        {
            WithProcessSessionControls(processId, delegate(IAudioSessionControl2 control)
            {
                ISimpleAudioVolume volume = control as ISimpleAudioVolume;
                if (volume != null)
                {
                    action(volume);
                }
            });
        }

        private static void WithProcessSessionControls(int processId, SessionAction action)
        {
            object enumeratorObject = null;
            IMMDevice device = null;
            IAudioSessionManager2 manager = null;
            IAudioSessionEnumerator sessions = null;
            try
            {
                enumeratorObject = new MMDeviceEnumerator();
                IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)enumeratorObject;
                int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);
                if (hr != 0 || device == null)
                {
                    hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device);
                }
                if (hr != 0 || device == null)
                {
                    AppLog.Warn("Audio endpoint not available. HRESULT=" + hr.ToString());
                    return;
                }

                object managerObject;
                Guid iid = IAudioSessionManager2Id;
                hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out managerObject);
                if (hr != 0 || managerObject == null)
                {
                    AppLog.Warn("Audio session manager activation failed. HRESULT=" + hr.ToString());
                    return;
                }
                manager = (IAudioSessionManager2)managerObject;

                hr = manager.GetSessionEnumerator(out sessions);
                if (hr != 0 || sessions == null)
                {
                    AppLog.Warn("Audio session enumeration failed. HRESULT=" + hr.ToString());
                    return;
                }

                int count;
                sessions.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl control = null;
                    try
                    {
                        sessions.GetSession(i, out control);
                        IAudioSessionControl2 control2 = control as IAudioSessionControl2;
                        if (control2 == null)
                        {
                            continue;
                        }

                        uint sessionProcessId;
                        control2.GetProcessId(out sessionProcessId);
                        if ((int)sessionProcessId != processId)
                        {
                            continue;
                        }

                        action(control2);
                    }
                    finally
                    {
                        if (control != null)
                        {
                            Marshal.ReleaseComObject(control);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("Audio session operation failed. ProcessId=" + processId.ToString(), ex);
            }
            finally
            {
                if (sessions != null) Marshal.ReleaseComObject(sessions);
                if (manager != null) Marshal.ReleaseComObject(manager);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumeratorObject != null) Marshal.ReleaseComObject(enumeratorObject);
            }
        }

        private enum EDataFlow
        {
            eRender = 0,
            eCapture = 1,
            eAll = 2
        }

        private enum ERole
        {
            eConsole = 0,
            eMultimedia = 1,
            eCommunications = 2
        }

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator
        {
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppDevice);

            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

            [PreserveSig]
            int RegisterEndpointNotificationCallback(IntPtr pClient);

            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

            [PreserveSig]
            int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);

            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

            [PreserveSig]
            int GetState(out int pdwState);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        private interface IAudioSessionManager2
        {
            [PreserveSig]
            int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl);

            [PreserveSig]
            int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out ISimpleAudioVolume audioVolume);

            [PreserveSig]
            int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);

            [PreserveSig]
            int RegisterSessionNotification(IntPtr sessionNotification);

            [PreserveSig]
            int UnregisterSessionNotification(IntPtr sessionNotification);

            [PreserveSig]
            int RegisterDuckNotification(string sessionId, IntPtr duckNotification);

            [PreserveSig]
            int UnregisterDuckNotification(IntPtr duckNotification);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig]
            int GetCount(out int sessionCount);

            [PreserveSig]
            int GetSession(int sessionCount, out IAudioSessionControl session);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
        private interface IAudioSessionControl
        {
            [PreserveSig]
            int GetState(out int state);

            [PreserveSig]
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);

            [PreserveSig]
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);

            [PreserveSig]
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);

            [PreserveSig]
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);

            [PreserveSig]
            int GetGroupingParam(out Guid groupingId);

            [PreserveSig]
            int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);

            [PreserveSig]
            int RegisterAudioSessionNotification(IntPtr newNotifications);

            [PreserveSig]
            int UnregisterAudioSessionNotification(IntPtr newNotifications);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
        private interface IAudioSessionControl2
        {
            [PreserveSig]
            int GetState(out int state);

            [PreserveSig]
            int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);

            [PreserveSig]
            int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);

            [PreserveSig]
            int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);

            [PreserveSig]
            int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);

            [PreserveSig]
            int GetGroupingParam(out Guid groupingId);

            [PreserveSig]
            int SetGroupingParam(ref Guid groupingId, ref Guid eventContext);

            [PreserveSig]
            int RegisterAudioSessionNotification(IntPtr newNotifications);

            [PreserveSig]
            int UnregisterAudioSessionNotification(IntPtr newNotifications);

            [PreserveSig]
            int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

            [PreserveSig]
            int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);

            [PreserveSig]
            int GetProcessId(out uint retVal);

            [PreserveSig]
            int IsSystemSoundsSession();

            [PreserveSig]
            int SetDuckingPreference(bool optOut);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
        private interface ISimpleAudioVolume
        {
            [PreserveSig]
            int SetMasterVolume(float level, ref Guid eventContext);

            [PreserveSig]
            int GetMasterVolume(out float level);

            [PreserveSig]
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);

            [PreserveSig]
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
        }
    }

}
