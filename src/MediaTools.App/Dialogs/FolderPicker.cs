using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MediaTools.App.Dialogs
{
    /// <summary>
    /// 文件夹选择器（2026-10-19 新增）。
    ///
    /// <b>为什么不再用 System.Windows.Forms.FolderBrowserDialog</b>：
    /// 它默认走的是**旧式** SHBrowseForFolder 树形对话框 —— 左侧一棵树、底部一行按钮，
    /// 那是 Windows XP/7 的形态。Win11 的资源管理器、VS Code、Everything 用的都是
    /// IFileOpenDialog + FOS_PICKFOLDERS（Vista 起的「通用文件对话框」）：
    /// 地址栏、面包屑、搜索框、左侧导航窗格、深色模式全部跟随系统。
    ///
    /// <b>为什么不用 Microsoft.Win32.OpenFileDialog</b>：WPF 自带的那个封装只暴露
    /// 「打开文件」语义，没有 FOS_PICKFOLDERS 开关，选不了目录。
    ///
    /// <b>线程要求</b>：COM 的通用文件对话框要求 STA。调用方都是 UI 线程（WPF 的
    /// 主线程天然是 STA），本类不做线程切换；若从后台线程调用会直接返回 null 并记日志，
    /// 而不是抛 COM 异常把上层流程打断。
    /// </summary>
    public static class FolderPicker
    {
        private const uint FOS_PICKFOLDERS = 0x00000020;
        private const uint FOS_FORCEFILESYSTEM = 0x00000040;
        private const uint FOS_PATHMUSTEXIST = 0x00000800;
        private const uint FOS_NOCHANGEDIR = 0x00000008;
        private const uint SIGDN_FILESYSPATH = 0x80058000;

        private static readonly Guid CLSIDFileOpenDialog = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
        private static readonly Guid IIDIShellItem = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");

        /// <summary>
        /// 弹出系统文件夹选择器。返回选中目录的完整路径；用户取消或调用失败时返回 null。
        /// </summary>
        /// <param name="title">对话框标题（显示在标题栏）。</param>
        /// <param name="initialPath">初始定位的目录；不存在或为空时忽略。</param>
        public static string Pick(string title, string initialPath)
        {
            if (System.Threading.Thread.CurrentThread.GetApartmentState() != System.Threading.ApartmentState.STA)
            {
                Core.Logging.AppLog.Warn("FolderPicker", "非 STA 线程调用文件夹选择器，已跳过。");
                return null;
            }

            IFileOpenDialog dialog = null;
            IShellItem result = null;
            try
            {
                dialog = (IFileOpenDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSIDFileOpenDialog));

                uint options;
                dialog.GetOptions(out options);
                dialog.SetOptions(options | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM
                    | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);

                if (!string.IsNullOrEmpty(title)) dialog.SetTitle(title);
                // 不调 SetOkButtonLabel：按钮文案交给系统语言包（中文系统「选择文件夹」、
                // 英文系统「Select Folder」）。写死中文会在英文系统上出现半中半英 ——
                // 这正是原来注释里说要避免、代码却照做了的那件事。

                IShellItem start = null;
                if (!string.IsNullOrEmpty(initialPath) && System.IO.Directory.Exists(initialPath))
                {
                    // 局部副本：Guid 是静态只读字段，不能直接 ref（CS0199）。
                    Guid shellItemIid = IIDIShellItem;
                    if (SHCreateItemFromParsingName(initialPath, IntPtr.Zero, ref shellItemIid, out start) == 0
                        && start != null)
                    {
                        dialog.SetFolder(start);
                    }
                }

                IntPtr owner = OwnerHandle();
                int hr = dialog.Show(owner);
                // 取消返回 0x800704C7（ERROR_CANCELLED 的 HRESULT），不是异常，按取消处理。
                if (hr != 0) return null;

                dialog.GetResult(out result);
                if (result == null) return null;

                string path;
                result.GetDisplayName(SIGDN_FILESYSPATH, out path);
                return string.IsNullOrEmpty(path) ? null : path;
            }
            catch (Exception ex)
            {
                Core.Logging.AppLog.Warn("FolderPicker", "打开文件夹选择器失败：" + ex.Message, ex);
                return null;
            }
            finally
            {
                if (result != null) Marshal.ReleaseComObject(result);
                if (dialog != null) Marshal.ReleaseComObject(dialog);
            }
        }

        private static IntPtr OwnerHandle()
        {
            try
            {
                Window owner = Application.Current == null ? null : Application.Current.MainWindow;
                if (owner == null) return IntPtr.Zero;
                return new WindowInteropHelper(owner).Handle;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string path,
            IntPtr pbc,
            ref Guid riid,
            out IShellItem shellItem);

        // ── COM 接口声明 ──────────────────────────────────────────────────────
        // 注意：接口方法**必须按 vtable 顺序完整声明**，不能只声明用到的那几个 ——
        // InterfaceIsIUnknown 的托管封送是按槽位号调用的，漏一个方法后面全部错位。
        // IFileOpenDialog 的 vtable = IUnknown + IModalWindow.Show + IFileDialog 全部方法
        //   + GetResults / GetSelectedItems，所以这里合并成一个接口按序声明。

        [ComImport]
        [Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            // IModalWindow
            [PreserveSig] int Show(IntPtr parent);

            // IFileDialog
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);

            // IFileOpenDialog
            void GetResults(out IntPtr ppenum);
            void GetSelectedItems(out IntPtr ppsai);
        }

        [ComImport]
        [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }
    }
}
