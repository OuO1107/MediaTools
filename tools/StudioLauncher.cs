using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class StudioLauncher
{
    private const string Title = "MediaTools";
    private const string Family = "Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, [Out] IntPtr[] names,
        ref uint length, IntPtr buffer);

    private static bool HasWindowsRuntime()
    {
        uint count = 0, length = 0;
        if (GetPackagesByPackageFamily(Family, ref count, null, ref length, IntPtr.Zero) != 122) return false;
        var names = new IntPtr[count];
        IntPtr buffer = Marshal.AllocHGlobal(checked((int)length * 2));
        try
        {
            if (GetPackagesByPackageFamily(Family, ref count, names, ref length, buffer) != 0) return false;
            for (int index = 0; index < count; index++)
            {
                string[] fields = Marshal.PtrToStringUni(names[index]).Split('_');
                Version version;
                if (fields.Length > 2 && fields[2] == "x64" && Version.TryParse(fields[1], out version)
                    && version >= new Version(2, 7, 0, 0)) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static bool HasDotnet()
    {
        using (var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
        using (var installed = registry.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64"))
        {
            string root = installed == null ? null : installed.GetValue("InstallLocation") as string;
            if (string.IsNullOrEmpty(root)) root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
            string shared = Path.Combine(root, "shared", "Microsoft.NETCore.App");
            return Directory.Exists(shared) && Directory.EnumerateDirectories(shared, "10.0.*").Any(folder =>
                !Path.GetFileName(folder).Contains("-") && File.Exists(Path.Combine(folder, "coreclr.dll")));
        }
    }

    private static async Task InstallAsync(string name, string url, string checksum, string arguments, Label status)
    {
        string file = Path.Combine(Path.GetTempPath(), "MediaTools-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            status.Text = "正在下载 " + name;
            using (var client = new WebClient())
            {
                client.DownloadProgressChanged += (sender, args) => status.Text = "正在下载 " + name + "   " + args.ProgressPercentage + "%";
                await client.DownloadFileTaskAsync(new Uri(url), file);
            }
            using (var hash = SHA256.Create())
            using (var stream = File.OpenRead(file))
            {
                string actual = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
                if (!actual.Equals(checksum, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(name + " 校验失败，已停止安装。");
                status.Text = "正在安装 " + name;
                using (var installer = Process.Start(new ProcessStartInfo(file, arguments)
                { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden }))
                {
                    if (installer == null) throw new InvalidOperationException(name + " 安装程序未能启动。");
                    if (!await Task.Run(() => installer.WaitForExit(5 * 60 * 1000)))
                    {
                        // 运行库安装由系统管理。超时后不终止进程，也不删除仍在使用的安装包。
                        file = null;
                        throw new TimeoutException(name + " 安装等待超过 5 分钟，安装程序可能仍在运行。请稍后重新打开启动器检查运行库状态。");
                    }
                    if (installer.ExitCode == 3010) throw new InvalidOperationException("运行库安装后需要重启电脑。");
                    if (installer.ExitCode != 0) throw new InvalidOperationException(name + " 安装失败，退出码 " + installer.ExitCode);
                }
            }
        }
        finally { if (file != null) File.Delete(file); }
    }

    private static bool Prepare(bool dotnet, bool windows)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
        string missing = string.Join("、", new[] { dotnet ? null : ".NET 10", windows ? null : "Windows App Runtime 2.7" }.Where(name => name != null));
        if (MessageBox.Show("此电脑需要 " + missing + "。从微软下载并安装后打开 MediaTools？", Title,
            MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return false;
        bool ready = false;
        using (var dialog = new Form { Text = Title, Width = 420, Height = 116, StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, ControlBox = false })
        {
            var status = new Label { Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleCenter };
            dialog.Controls.Add(status);
            dialog.Shown += async (sender, args) =>
            {
                try
                {
                    if (!dotnet) await InstallAsync(".NET 10", "https://download.microsoft.com/download/ffd45c1d-8bfb-4336-b17b-9b4d099046f1/820034e4-4b5b-422a-80a6-8b3ffafbf58d/dotnet-runtime-10.0.15-win-x64.exe",
                        "59B0DA003D18B76E8DCC0DC05BF7E54A0E6E83E7C569D57E1EE5C270664BB128", "/install /passive /norestart", status);
                    if (!windows) await InstallAsync("Windows App Runtime 2.7", "https://aka.ms/windowsappsdk/2.7/2.7.0/windowsappruntimeinstall-x64.exe",
                        "ed1ac8aa9497473389a288017c7fc352c382ba8df6c08f36ddb5815bff283b2a", "--quiet", status);
                    if (!HasWindowsRuntime() || !HasDotnet()) throw new InvalidOperationException("未检测到运行库，请重启后重试。");
                    ready = true;
                }
                catch (Exception error) { MessageBox.Show(dialog, error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error); }
                finally { dialog.Close(); }
            };
            dialog.ShowDialog();
        }
        return ready;
    }

    private static int WaitAndRelaunch(string[] args)
    {
        if (args.Length < 3) return 2;
        int parentPid;
        long startTicks;
        if (!int.TryParse(args[1], out parentPid) || !long.TryParse(args[2], out startTicks)) return 2;
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        string appExe = Path.Combine(directory, "MediaTools.WinUI.exe");
        try
        {
            using (var parent = Process.GetProcessById(parentPid))
            {
                if (parent.StartTime.ToUniversalTime().Ticks == startTicks)
                {
                    if (!parent.WaitForExit(45000)) return 3;
                }
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }

        bool testIsolation = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"));
        var forward = new System.Collections.Generic.List<string>();
        for (int i = 3; i < args.Length; i++)
        {
            if (args[i].StartsWith("--studio-test-root=", StringComparison.OrdinalIgnoreCase)) testIsolation = true;
            forward.Add(args[i]);
        }

        // 确保单实例键释放完毕，且非隔离模式下绝不启动第二个重复进程。
        System.Threading.Thread.Sleep(150);
        if (!testIsolation)
        {
            string expectedPath = Path.GetFullPath(appExe);
            foreach (var proc in Process.GetProcessesByName("MediaTools.WinUI"))
            {
                try
                {
                    string file = proc.MainModule != null ? proc.MainModule.FileName : null;
                    if (!string.IsNullOrEmpty(file) && string.Equals(Path.GetFullPath(file), expectedPath, StringComparison.OrdinalIgnoreCase))
                        return 0;
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }

        var argBuilder = new System.Text.StringBuilder();
        for (int i = 0; i < forward.Count; i++)
        {
            if (i > 0) argBuilder.Append(' ');
            argBuilder.Append(QuoteArgument(forward[i]));
        }
        using (Process.Start(new ProcessStartInfo(appExe, argBuilder.ToString())
            { WorkingDirectory = directory, UseShellExecute = false })) return 0;
    }

    private static string QuoteArgument(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        if (value.IndexOfAny(new[] { ' ', '\t', '"', '\\' }) < 0) return value;
        var sb = new System.Text.StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\') { backslashes++; }
            else if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); backslashes = 0; }
            else { if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; } sb.Append(c); }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length >= 3 && string.Equals(args[0], "--wait-relaunch", StringComparison.OrdinalIgnoreCase))
                return WaitAndRelaunch(args);
            bool dotnet = HasDotnet(), windows = HasWindowsRuntime();
            if (args.Length == 1 && args[0] == "--check") return (dotnet ? 0 : 1) + (windows ? 0 : 2);
            Application.EnableVisualStyles();
            if ((!dotnet || !windows) && !Prepare(dotnet, windows)) return 1;
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            using (Process.Start(new ProcessStartInfo(Path.Combine(directory, "MediaTools.WinUI.exe"))
                { WorkingDirectory = directory, UseShellExecute = false })) return 0;
        }
        catch (Exception error)
        {
            if (args.Length == 0) MessageBox.Show(error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 4;
        }
    }
}
