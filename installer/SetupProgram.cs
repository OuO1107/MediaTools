using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace MediaTools.Installer
{
    internal static class SetupProgram
    {
        private const string PayloadResource = "MediaTools.Payload.zip";
        private const string UninstallerResource = "MediaTools.Uninstall.exe";
        private const string VersionResource = "MediaTools.Version.txt";
        private const string PayloadHashResource = "MediaTools.Payload.sha256";

        private sealed class Options
        {
            public bool Silent;
            public bool NoLaunch;
            public bool CreateDesktopShortcut = true;
            public bool CreateStartMenuShortcut = true;
            public string InstallDir;
            public string DesktopDir;
            public string StartMenuDir;
            public string RegistryKeyName = InstallHelpers.DefaultRegistryKeyName;
            public string LogPath;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            Options opts = ParseArgs(args);
            string version = ReadEmbeddedText(VersionResource).Trim();
            if (string.IsNullOrEmpty(version)) version = "0.0.0";
            try
            {
                opts.RegistryKeyName = InstallHelpers.ValidateRegistryKeyName(opts.RegistryKeyName);
                if (string.IsNullOrWhiteSpace(opts.InstallDir))
                    opts.InstallDir = InstallHelpers.DefaultInstallDirectory;

                if (opts.Silent)
                {
                    InstallHelpers.WriteLog(opts.LogPath, "SETUP_SILENT_BEGIN version=" + version + " dir=" + opts.InstallDir);
                    InstallManifest manifest = ExecuteInstall(opts, version, null);
                    InstallHelpers.WriteLog(opts.LogPath, "SETUP_SILENT_OK files=" + manifest.Files.Count + " shortcuts=" + manifest.Shortcuts.Count);
                    if (!opts.NoLaunch) LaunchInstalledApp(manifest.InstallDirectory);
                    return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                return RunSetupGui(opts, version);
            }
            catch (Exception error)
            {
                InstallHelpers.WriteLog(opts.LogPath, "SETUP_ERROR: " + error);
                if (!opts.Silent)
                {
                    try { MessageBox.Show(error.Message, "安装 MediaTools 失败", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
                }
                return 3;
            }
        }

        private static Options ParseArgs(string[] args)
        {
            var opts = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase)) opts.Silent = true;
                else if (string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase)) opts.NoLaunch = true;
                else if (string.Equals(a, "--no-desktop-shortcut", StringComparison.OrdinalIgnoreCase)) opts.CreateDesktopShortcut = false;
                else if (string.Equals(a, "--no-startmenu-shortcut", StringComparison.OrdinalIgnoreCase)) opts.CreateStartMenuShortcut = false;
                else if (string.Equals(a, "--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.InstallDir = args[++i];
                else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase)) opts.InstallDir = a.Substring(3);
                else if (string.Equals(a, "--desktop-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.DesktopDir = args[++i];
                else if (string.Equals(a, "--startmenu-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.StartMenuDir = args[++i];
                else if (string.Equals(a, "--reg-key-name", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.RegistryKeyName = args[++i];
                else if (string.Equals(a, "--log", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.LogPath = args[++i];
            }
            return opts;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForSystem();

        private static float GetDpiScale()
        {
            try
            {
                uint dpi = GetDpiForSystem();
                if (dpi >= 96 && dpi <= 480) return dpi / 96F;
            }
            catch { }
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    if (g.DpiX > 0) return g.DpiX / 96F;
                }
            }
            catch { }
            return 1F;
        }

        private static int RunSetupGui(Options opts, string version)
        {
            int exitCode = 0;
            bool installed = false;
            string finalDir = null;

            using (var form = new Form())
            {
                float scale = GetDpiScale();
                Func<int, int> s = delegate(int px) { return (int)Math.Round(px * scale); };

                form.AutoScaleMode = AutoScaleMode.None;
                form.Text = "安装 MediaTools v" + version;
                form.ClientSize = new Size(s(560), s(344));
                form.StartPosition = FormStartPosition.CenterScreen;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.MaximizeBox = false;
                form.Font = new Font("Microsoft YaHei UI", 9.5F);
                form.BackColor = Color.FromArgb(248, 249, 251);
                try { form.Icon = Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName); } catch { }

                var header = new Panel
                {
                    Dock = DockStyle.Top,
                    Height = s(76),
                    BackColor = Color.White
                };
                var title = new Label
                {
                    Text = "MediaTools 安装程序",
                    Font = new Font("Microsoft YaHei UI", 13.5F, FontStyle.Bold),
                    ForeColor = Color.FromArgb(18, 18, 22),
                    Location = new Point(s(24), s(14)),
                    AutoSize = true
                };
                var subtitle = new Label
                {
                    Text = "版本 v" + version + " · Windows x64 · " + DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"),
                    ForeColor = Color.FromArgb(100, 100, 112),
                    Location = new Point(s(24), s(46)),
                    AutoSize = true
                };
                var divider = new Panel
                {
                    Dock = DockStyle.Bottom,
                    Height = Math.Max(1, s(1)),
                    BackColor = Color.FromArgb(228, 228, 234)
                };
                header.Controls.AddRange(new Control[] { title, subtitle, divider });

                var lblDir = new Label
                {
                    Text = "安装位置：",
                    Location = new Point(s(24), s(94)),
                    AutoSize = true
                };
                var txtDir = new TextBox
                {
                    Name = "InstallDirBox",
                    Text = opts.InstallDir,
                    Location = new Point(s(24), s(118)),
                    Size = new Size(s(416), s(28))
                };
                var btnBrowse = new Button
                {
                    Name = "BrowseButton",
                    Text = "浏览…",
                    Location = new Point(s(448), s(116)),
                    Size = new Size(s(88), s(30))
                };
                btnBrowse.Click += delegate
                {
                    using (var dialog = new FolderBrowserDialog())
                    {
                        dialog.Description = "选择 MediaTools 安装目录";
                        dialog.SelectedPath = Directory.Exists(txtDir.Text) ? txtDir.Text : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                        if (dialog.ShowDialog(form) == DialogResult.OK)
                            txtDir.Text = dialog.SelectedPath;
                    }
                };

                var chkDesktop = new CheckBox
                {
                    Name = "DesktopShortcutCheck",
                    Text = "创建桌面快捷方式",
                    Checked = opts.CreateDesktopShortcut,
                    Location = new Point(s(24), s(160)),
                    AutoSize = true
                };
                var chkStartMenu = new CheckBox
                {
                    Name = "StartMenuShortcutCheck",
                    Text = "创建开始菜单快捷方式",
                    Checked = opts.CreateStartMenuShortcut,
                    Location = new Point(s(210), s(160)),
                    AutoSize = true
                };
                var chkLaunch = new CheckBox
                {
                    Name = "LaunchAfterInstallCheck",
                    Text = "安装完成后启动 MediaTools",
                    Checked = !opts.NoLaunch,
                    Location = new Point(s(24), s(190)),
                    AutoSize = true
                };

                var status = new Label
                {
                    Name = "StatusLabel",
                    Text = "准备就绪。安装会保留现有用户设置、素材与缓存。",
                    ForeColor = Color.FromArgb(63, 63, 70),
                    Location = new Point(s(24), s(226)),
                    Size = new Size(s(512), s(22)),
                    AutoEllipsis = true
                };
                var progress = new ProgressBar
                {
                    Name = "InstallProgress",
                    Location = new Point(s(24), s(252)),
                    Size = new Size(s(512), s(18)),
                    Minimum = 0,
                    Maximum = 100
                };

                var btnInstall = new Button
                {
                    Name = "InstallButton",
                    Text = "立即安装",
                    Location = new Point(s(340), s(292)),
                    Size = new Size(s(94), s(34)),
                    BackColor = Color.FromArgb(20, 20, 26),
                    ForeColor = Color.White,
                    FlatStyle = FlatStyle.Flat
                };
                btnInstall.FlatAppearance.BorderSize = 0;

                var btnCancel = new Button
                {
                    Name = "CancelButton",
                    Text = "取消",
                    Location = new Point(s(444), s(292)),
                    Size = new Size(s(92), s(34))
                };
                btnCancel.Click += delegate
                {
                    if (installed && chkLaunch.Checked && !string.IsNullOrEmpty(finalDir))
                        LaunchInstalledApp(finalDir);
                    form.Close();
                };

                btnInstall.Click += async delegate
                {
                    if (installed)
                    {
                        if (chkLaunch.Checked && !string.IsNullOrEmpty(finalDir))
                            LaunchInstalledApp(finalDir);
                        form.Close();
                        return;
                    }
                    opts.InstallDir = txtDir.Text;
                    opts.CreateDesktopShortcut = chkDesktop.Checked;
                    opts.CreateStartMenuShortcut = chkStartMenu.Checked;
                    opts.NoLaunch = !chkLaunch.Checked;

                    btnInstall.Enabled = false;
                    btnBrowse.Enabled = false;
                    txtDir.Enabled = false;
                    chkDesktop.Enabled = false;
                    chkStartMenu.Enabled = false;
                    btnCancel.Enabled = false;
                    form.ControlBox = false;

                    try
                    {
                        InstallManifest manifest = await Task.Run(delegate
                        {
                            return ExecuteInstall(opts, version, delegate(int pct, string msg)
                            {
                                form.BeginInvoke((Action)delegate
                                {
                                    progress.Value = Math.Max(0, Math.Min(100, pct));
                                    status.Text = msg;
                                });
                            });
                        });
                        installed = true;
                        finalDir = manifest.InstallDirectory;
                        progress.Value = 100;
                        status.Text = "安装完成！已创建快捷方式并登记卸载信息。";
                        btnInstall.Text = "完成";
                        btnInstall.Enabled = true;
                        btnCancel.Enabled = false;
                        btnCancel.Visible = false;
                        btnInstall.Location = new Point(s(444), s(292));
                        form.ControlBox = true;
                    }
                    catch (Exception ex)
                    {
                        exitCode = 3;
                        InstallHelpers.WriteLog(opts.LogPath, "SETUP_ERROR: " + ex);
                        status.Text = "安装失败：" + ex.Message;
                        btnInstall.Enabled = true;
                        btnBrowse.Enabled = true;
                        txtDir.Enabled = true;
                        chkDesktop.Enabled = true;
                        chkStartMenu.Enabled = true;
                        btnCancel.Enabled = true;
                        form.ControlBox = true;
                        MessageBox.Show(form, ex.Message, "安装 MediaTools 失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                };

                form.Controls.AddRange(new Control[]
                {
                    header, lblDir, txtDir, btnBrowse, chkDesktop, chkStartMenu, chkLaunch, status, progress, btnInstall, btnCancel
                });
                form.AcceptButton = btnInstall;
                form.ShowDialog();
            }
            return exitCode;
        }

        private sealed class PayloadEntry
        {
            public string Relative;
            public bool IsDirectory;
            public long Length;
            public string StagePath;
            public string Sha256;
        }

        private sealed class ShortcutSpec
        {
            public string LinkPath;
            public string TargetPath;
            public string WorkingDir;
            public string IconPath;
            public string Description;
        }

        private sealed class TxFileEntry
        {
            public string FullPath;
            public string Relative;
            public string Label;
            public bool Existed;
            public string BackupPath;
            public string OriginalSha256;
            public string StagedPath;
            public string StagedSha256;
            public bool IsDeleteOnly;
            public bool Modified;
            public bool DeletePerformed;
        }

        private sealed class TxShortcutEntry
        {
            public string FullPath;
            public string TargetPath;
            public string WorkingDir;
            public string IconPath;
            public string Description;
            public bool Existed;
            public string BackupPath;
            public string OriginalSha256;
            public bool Modified;
            public string TempPath;
            public bool TempCreated;
        }

        private sealed class InstallTransaction
        {
            public string Id;
            public string InstallDir;
            public string ManifestPath;
            public string LogPath;
            public string RegistryKeyName;
            public string RegistryKeyPath;
            public bool FirstInstall;
            public string StageDir;
            public string BackupDir;
            public string JournalPath;
            public List<string> CreatedDirectories = new List<string>();
            public List<TxFileEntry> Files = new List<TxFileEntry>();
            public TxFileEntry Uninstaller;
            public TxFileEntry Manifest;
            public List<TxShortcutEntry> Shortcuts = new List<TxShortcutEntry>();
            public InstallHelpers.RegistryEntrySnapshot RegistrySnapshot;
            public bool RegistryTouched;
            public string State = "prepared";
            public bool InstallDirCreated;
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string HashFileRead(string path)
        {
            InstallHelpers.AssertNoReparsePointInChain(path);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(fs);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void CopyFileToBackup(string source, string backup, out string hash)
        {
            InstallHelpers.AssertNoReparsePointInChain(source);
            InstallHelpers.AssertNoReparsePointInChain(backup);
            if (InstallHelpers.PathEntryExistsNoFollow(backup))
                throw new IOException("备份临时路径已存在，拒绝覆盖：" + backup);
            string dir = Path.GetDirectoryName(backup);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) throw new DirectoryNotFoundException("备份目录不存在：" + dir);
            using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[81920];
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    dst.Write(buffer, 0, read);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                dst.Flush(true);
                hash = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void RestoreBackupToTarget(TxFileEntry entry)
        {
            if (!entry.Existed) throw new InvalidOperationException("没有原文件备份可恢复：" + entry.FullPath);
            if (!InstallHelpers.IsRegularFileNoFollow(entry.BackupPath))
                throw new IOException("回滚失败：备份文件缺失或不是常规文件：" + entry.BackupPath);
            string backupHash = HashFileRead(entry.BackupPath);
            if (!string.Equals(backupHash, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚失败：备份文件哈希与原始记录不一致：" + entry.BackupPath);
            InstallHelpers.AssertNoReparsePointInChain(entry.FullPath);
            string parent = Path.GetDirectoryName(entry.FullPath);
            if (!string.IsNullOrEmpty(parent)) InstallHelpers.EnsureDirectoryPath(parent, null);
            if (InstallHelpers.PathEntryExistsNoFollow(entry.FullPath) && !InstallHelpers.IsRegularFileNoFollow(entry.FullPath))
                throw new IOException("回滚失败：原文件位置变成链接或目录：" + entry.FullPath);
            using (var src = new FileStream(entry.BackupPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(entry.FullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(true);
            }
            string restoredHash = HashFileRead(entry.FullPath);
            if (!string.Equals(restoredHash, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚失败：恢复后哈希不一致：" + entry.FullPath);
        }

        private static void RestoreShortcut(TxShortcutEntry entry)
        {
            if (!entry.Existed) throw new InvalidOperationException("没有原快捷方式备份可恢复：" + entry.FullPath);
            if (!InstallHelpers.IsRegularFileNoFollow(entry.BackupPath))
                throw new IOException("回滚失败：快捷方式备份缺失或不是常规文件：" + entry.BackupPath);
            if (!string.Equals(HashFileRead(entry.BackupPath), entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚失败：快捷方式备份哈希不一致：" + entry.BackupPath);
            InstallHelpers.AssertNoReparsePointInChain(entry.FullPath);
            string parent = Path.GetDirectoryName(entry.FullPath);
            if (!string.IsNullOrEmpty(parent)) InstallHelpers.EnsureDirectoryPath(parent, null);
            if (InstallHelpers.PathEntryExistsNoFollow(entry.FullPath) && !InstallHelpers.IsRegularFileNoFollow(entry.FullPath))
                throw new IOException("回滚失败：快捷方式位置变成链接或目录：" + entry.FullPath);
            using (var src = new FileStream(entry.BackupPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(entry.FullPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(true);
            }
            if (!string.Equals(HashFileRead(entry.FullPath), entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚失败：快捷方式恢复后哈希不一致：" + entry.FullPath);
        }

        private static void DeleteOwnedDirectoryTree(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !InstallHelpers.PathEntryExistsNoFollow(path)) return;
            InstallHelpers.AssertNoReparsePointInChain(path);
            uint attrs = InstallHelpers.GetAttributesNoFollow(path);
            if ((attrs & 0x400) != 0 || (attrs & 0x10) == 0)
                throw new IOException("清理拒绝链接或非目录对象：" + path);
            foreach (string child in Directory.GetFileSystemEntries(path))
            {
                uint childAttrs = InstallHelpers.GetAttributesNoFollow(child);
                if (childAttrs == 0xFFFFFFFF) continue;
                if ((childAttrs & 0x400) != 0)
                    throw new IOException("清理拒绝链接或联接：" + child);
                if ((childAttrs & 0x10) != 0) DeleteOwnedDirectoryTree(child);
                else
                {
                    File.SetAttributes(child, FileAttributes.Normal);
                    File.Delete(child);
                }
            }
            Directory.Delete(path, false);
        }

        private static void RequireSafeRegularForWrite(string path, string label)
        {
            InstallHelpers.AssertNoReparsePointInChain(path);
            uint attrs = InstallHelpers.GetAttributesNoFollow(path);
            if (attrs == 0xFFFFFFFF) return;
            if ((attrs & 0x400) != 0)
                throw new InvalidOperationException(label + "包含符号链接或目录联接，已拒绝写入：" + path);
            if ((attrs & 0x10) != 0)
                throw new IOException(label + "被目录占用：" + path);
        }

        private static void WriteJournal(InstallTransaction txn)
        {
            var root = new Dictionary<string, object>();
            root["TransactionId"] = txn.Id;
            root["State"] = txn.State;
            root["InstallDir"] = txn.InstallDir;
            root["StageDir"] = txn.StageDir;
            root["BackupDir"] = txn.BackupDir;
            root["RegistryKeyName"] = txn.RegistryKeyName;
            root["RegistryKeyPath"] = txn.RegistryKeyPath;
            root["FirstInstall"] = txn.FirstInstall;
            root["RegistryTouched"] = txn.RegistryTouched;
            root["CreatedAt"] = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("o");
            var files = new List<Dictionary<string, object>>();
            foreach (TxFileEntry f in txn.Files)
            {
                var item = new Dictionary<string, object>();
                item["Label"] = f.Label;
                item["Path"] = f.FullPath;
                item["Existed"] = f.Existed;
                item["BackupPath"] = f.BackupPath ?? "";
                item["OriginalSha256"] = f.OriginalSha256 ?? "";
                item["StagedSha256"] = f.StagedSha256 ?? "";
                item["IsDeleteOnly"] = f.IsDeleteOnly;
                item["Modified"] = f.Modified;
                item["DeletePerformed"] = f.DeletePerformed;
                files.Add(item);
            }
            root["Files"] = files;
            var shortcuts = new List<Dictionary<string, object>>();
            foreach (TxShortcutEntry sc in txn.Shortcuts)
            {
                var item = new Dictionary<string, object>();
                item["Path"] = sc.FullPath;
                item["Existed"] = sc.Existed;
                item["BackupPath"] = sc.BackupPath ?? "";
                item["OriginalSha256"] = sc.OriginalSha256 ?? "";
                item["Modified"] = sc.Modified;
                shortcuts.Add(item);
            }
            root["Shortcuts"] = shortcuts;
            root["CreatedDirectories"] = txn.CreatedDirectories;
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            byte[] bytes = new UTF8Encoding(false).GetBytes(serializer.Serialize(root));
            InstallHelpers.AssertNoReparsePointInChain(txn.JournalPath);
            string dir = txn.InstallDir;
            string temp = Path.Combine(dir, "." + Path.GetFileName(txn.JournalPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            InstallHelpers.AssertNoReparsePointInChain(temp);
            if (InstallHelpers.PathEntryExistsNoFollow(temp))
                throw new IOException("事务日志临时路径已存在：" + temp);
            bool tempCreated = false;
            try
            {
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    tempCreated = true;
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                InstallHelpers.AssertNoReparsePointInChain(txn.JournalPath);
                if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath))
                {
                    RequireSafeRegularForWrite(txn.JournalPath, "事务日志");
                    File.Replace(temp, txn.JournalPath, null, true);
                    tempCreated = false;
                }
                else
                {
                    File.Move(temp, txn.JournalPath);
                    tempCreated = false;
                }
            }
            finally
            {
                if (tempCreated && InstallHelpers.PathEntryExistsNoFollow(temp) && InstallHelpers.IsRegularFileNoFollow(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }

        private static TxFileEntry AddTrackedFile(InstallTransaction txn, string fullPath, string relative, string label,
            string stagedPath, string stagedSha256, bool isDeleteOnly)
        {
            var entry = new TxFileEntry
            {
                FullPath = fullPath,
                Relative = relative,
                Label = label,
                StagedPath = stagedPath,
                StagedSha256 = stagedSha256 ?? "",
                IsDeleteOnly = isDeleteOnly
            };
            txn.Files.Add(entry);
            return entry;
        }

        private static void BackUpTrackedFile(InstallTransaction txn, TxFileEntry entry, ref int backupIndex)
        {
            InstallHelpers.AssertNoReparsePointInChain(entry.FullPath);
            if (!InstallHelpers.PathEntryExistsNoFollow(entry.FullPath))
            {
                entry.Existed = false;
                InstallHelpers.WriteLog(txn.LogPath, "BACKUP_ABSENT label=" + entry.Label + " path=" + entry.FullPath);
                return;
            }
            RequireSafeRegularForWrite(entry.FullPath, "安装目标");
            string backup = Path.Combine(txn.BackupDir, "f-" + (++backupIndex).ToString("D4") + ".bak");
            string hash;
            CopyFileToBackup(entry.FullPath, backup, out hash);
            entry.Existed = true;
            entry.BackupPath = backup;
            entry.OriginalSha256 = hash;
            InstallHelpers.WriteLog(txn.LogPath, "BACKUP_FILE label=" + entry.Label + " path=" + entry.FullPath + " sha256=" + hash);
        }

        private static void BackUpShortcut(InstallTransaction txn, TxShortcutEntry entry, ref int backupIndex)
        {
            InstallHelpers.AssertNoReparsePointInChain(entry.FullPath);
            if (!InstallHelpers.PathEntryExistsNoFollow(entry.FullPath))
            {
                entry.Existed = false;
                InstallHelpers.WriteLog(txn.LogPath, "BACKUP_ABSENT label=shortcut path=" + entry.FullPath);
                return;
            }
            RequireSafeRegularForWrite(entry.FullPath, "快捷方式");
            string backup = Path.Combine(txn.BackupDir, "s-" + (++backupIndex).ToString("D4") + ".bak");
            string hash;
            CopyFileToBackup(entry.FullPath, backup, out hash);
            entry.Existed = true;
            entry.BackupPath = backup;
            entry.OriginalSha256 = hash;
            InstallHelpers.WriteLog(txn.LogPath, "BACKUP_FILE label=shortcut path=" + entry.FullPath + " sha256=" + hash);
        }

        private static void CommitReplace(InstallTransaction txn, TxFileEntry entry)
        {
            if (string.IsNullOrEmpty(entry.StagedPath) || !InstallHelpers.IsRegularFileNoFollow(entry.StagedPath))
                throw new IOException("暂存文件缺失：" + entry.Label);
            string stagedHash = HashFileRead(entry.StagedPath);
            if (!string.Equals(stagedHash, entry.StagedSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("暂存文件哈希校验失败：" + entry.Label);
            string parent = Path.GetDirectoryName(entry.FullPath);
            if (string.IsNullOrEmpty(parent)) throw new IOException("目标父目录为空：" + entry.FullPath);
            InstallHelpers.EnsureDirectoryPath(parent, txn.CreatedDirectories);
            RequireSafeRegularForWrite(entry.FullPath, "安装目标");
            bool replaced = InstallHelpers.PathEntryExistsNoFollow(entry.FullPath);
            if (replaced) File.Replace(entry.StagedPath, entry.FullPath, null, true);
            else File.Move(entry.StagedPath, entry.FullPath);
            entry.Modified = true;
            InstallHelpers.WriteLog(txn.LogPath, "COMMIT_FILE label=" + entry.Label + " path=" + entry.FullPath + " mode=" + (replaced ? "replace" : "create") + " sha256=" + stagedHash);
        }

        private static void CommitShortcut(InstallTransaction txn, TxShortcutEntry entry)
        {
            string parent = Path.GetDirectoryName(entry.FullPath);
            if (string.IsNullOrEmpty(parent)) throw new IOException("快捷方式父目录为空：" + entry.FullPath);
            InstallHelpers.EnsureDirectoryPath(parent, txn.CreatedDirectories);
            RequireSafeRegularForWrite(entry.FullPath, "快捷方式");
            string temp = Path.Combine(parent, "." + Guid.NewGuid().ToString("N") + ".mt-tmp.lnk");
            if (InstallHelpers.PathEntryExistsNoFollow(temp))
                throw new IOException("快捷方式临时路径已存在：" + temp);
            entry.TempPath = temp;
            entry.TempCreated = true;
            InstallHelpers.CreateShortcut(temp, entry.TargetPath, entry.WorkingDir, entry.IconPath, entry.Description);
            if (!InstallHelpers.IsRegularFileNoFollow(temp))
                throw new IOException("快捷方式临时文件未正确创建：" + temp);
            bool replaced = InstallHelpers.PathEntryExistsNoFollow(entry.FullPath);
            if (replaced) File.Replace(temp, entry.FullPath, null, true);
            else File.Move(temp, entry.FullPath);
            entry.TempCreated = false;
            entry.Modified = true;
            InstallHelpers.WriteLog(txn.LogPath, "COMMIT_SHORTCUT path=" + entry.FullPath + " mode=" + (replaced ? "replace" : "create"));
        }

        private static List<PayloadEntry> BuildPayloadEntries(ZipArchive archive, string installDir)
        {
            var entries = new List<PayloadEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string raw = entry.FullName ?? "";
                if (string.IsNullOrEmpty(raw)) continue;
                string rel = raw.Replace('/', '\\');
                bool isDir = entry.Name.Length == 0 || rel.EndsWith("\\", StringComparison.Ordinal);
                string trimmed = rel.TrimEnd('\\');
                if (trimmed.Length == 0) continue;
                string normalized = InstallHelpers.NormalizeRelativePathStrict(trimmed);
                if (InstallHelpers.IsProtectedUserRelativePath(normalized))
                    throw new InvalidDataException("安装包异常包含用户数据路径：" + raw);
                if (string.Equals(normalized, InstallHelpers.UninstallRelativeDir, StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith(InstallHelpers.UninstallRelativeDir + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装包异常占用卸载目录：" + raw);
                if (!seen.Add(normalized))
                    throw new InvalidDataException("安装包包含重复路径：" + raw);
                entries.Add(new PayloadEntry
                {
                    Relative = normalized,
                    IsDirectory = isDir,
                    Length = isDir ? 0 : entry.Length
                });
            }
            return entries;
        }

        private static List<ShortcutSpec> BuildShortcutSpecs(Options opts, string installDir)
        {
            var list = new List<ShortcutSpec>();
            string launcherPath = Path.Combine(installDir, InstallHelpers.LauncherExeName);
            string iconPath = Path.Combine(installDir, InstallHelpers.IconRelativePath);
            if (opts.CreateDesktopShortcut)
            {
                string desktopDir = !string.IsNullOrWhiteSpace(opts.DesktopDir)
                    ? Path.GetFullPath(opts.DesktopDir)
                    : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnk = Path.Combine(desktopDir, "MediaTools.lnk");
                list.Add(new ShortcutSpec { LinkPath = InstallHelpers.NormalizeAbsolutePathStrict(lnk, "桌面快捷方式"), TargetPath = launcherPath, WorkingDir = installDir, IconPath = iconPath, Description = "MediaTools 素材工作台" });
            }
            if (opts.CreateStartMenuShortcut)
            {
                string startMenuDir = !string.IsNullOrWhiteSpace(opts.StartMenuDir)
                    ? Path.GetFullPath(opts.StartMenuDir)
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs");
                string lnk = Path.Combine(startMenuDir, "MediaTools.lnk");
                list.Add(new ShortcutSpec { LinkPath = InstallHelpers.NormalizeAbsolutePathStrict(lnk, "开始菜单快捷方式"), TargetPath = launcherPath, WorkingDir = installDir, IconPath = iconPath, Description = "MediaTools 素材工作台" });
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ShortcutSpec spec in list)
            {
                if (!seen.Add(spec.LinkPath))
                    throw new InvalidDataException("快捷方式目标路径重复：" + spec.LinkPath);
            }
            return list;
        }

        private static List<string> ComputeManifestDirectories(List<PayloadEntry> entries)
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PayloadEntry entry in entries)
            {
                string rel = entry.IsDirectory ? entry.Relative : (Path.GetDirectoryName(entry.Relative) ?? "");
                while (!string.IsNullOrEmpty(rel))
                {
                    dirs.Add(rel);
                    rel = Path.GetDirectoryName(rel) ?? "";
                }
            }
            dirs.Add(InstallHelpers.UninstallRelativeDir);
            return dirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static InstallManifest ExecuteInstall(Options opts, string version, Action<int, string> report)
        {
            string installDir = InstallHelpers.NormalizeDirectoryPath(opts.InstallDir);
            if (InstallHelpers.IsAppRunningInDirectory(installDir))
                throw new InvalidOperationException("检测到该目录中的 MediaTools 正在运行。请先退出应用后再安装或升级。");

            if (report != null) report(5, "正在校验安装包…");
            Assembly asm = Assembly.GetExecutingAssembly();
            string expectedHash = ReadEmbeddedText(PayloadHashResource).Trim();
            string tempZip = Path.Combine(Path.GetTempPath(), "MediaTools-Payload-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                using (Stream payload = asm.GetManifestResourceStream(PayloadResource))
                {
                    if (payload == null) throw new InvalidDataException("安装包缺少嵌入的程序资源。");
                    InstallHelpers.AssertNoReparsePointInChain(tempZip);
                    if (InstallHelpers.PathEntryExistsNoFollow(tempZip))
                        throw new IOException("安装载荷临时路径已存在，拒绝覆盖：" + tempZip);
                    using (var fs = new FileStream(tempZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        payload.CopyTo(fs);
                        fs.Flush(true);
                    }
                }

                if (!string.IsNullOrEmpty(expectedHash))
                {
                    using (var sha = SHA256.Create())
                    using (var fs = File.OpenRead(tempZip))
                    {
                        string actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                        if (!string.Equals(actual, expectedHash.ToLowerInvariant(), StringComparison.Ordinal))
                            throw new InvalidDataException("安装包校验失败（SHA-256 不一致），已中止安装。");
                    }
                }

                using (ZipArchive archive = ZipFile.OpenRead(tempZip))
                {
                    string manifestPath = Path.Combine(installDir, InstallHelpers.UninstallRelativeDir, InstallHelpers.ManifestFileName);
                    string uninstallDir = Path.Combine(installDir, InstallHelpers.UninstallRelativeDir);
                    string uninstallExe = Path.Combine(uninstallDir, InstallHelpers.UninstallExeName);
                    List<PayloadEntry> entries;
                    List<string> oldRelativeFiles = new List<string>();
                    List<ShortcutSpec> shortcutSpecs;
                    InstallManifest previous = null;

                    try
                    {
                        InstallHelpers.ValidateDirectoryChain(installDir);
                        if (InstallHelpers.PathEntryExistsNoFollow(installDir) && !InstallHelpers.IsDirectoryNoFollow(installDir))
                            throw new InvalidOperationException("安装目录不是常规目录或包含链接，已拒绝：" + installDir);
                        if (InstallHelpers.PathEntryExistsNoFollow(uninstallDir) && !InstallHelpers.IsDirectoryNoFollow(uninstallDir))
                            throw new InvalidOperationException("uninstall 路径不是常规目录或包含链接，已拒绝：" + uninstallDir);
                        if (InstallHelpers.PathEntryExistsNoFollow(uninstallExe + ".tmp"))
                            throw new IOException("检测到既存临时文件或链接，已拒绝覆盖：" + uninstallExe + ".tmp");
                        if (InstallHelpers.PathEntryExistsNoFollow(manifestPath))
                        {
                            previous = InstallHelpers.ReadManifest(manifestPath);
                            if (previous == null) throw new InvalidDataException("已有安装清单缺失。");
                            InstallHelpers.ValidateManifest(previous, installDir);
                        }
                        else if (InstallHelpers.PathEntryExistsNoFollow(uninstallDir) && !Directory.Exists(uninstallDir))
                        {
                            throw new IOException("uninstall 路径无效：" + uninstallDir);
                        }

                        entries = BuildPayloadEntries(archive, installDir);
                        var required = new[] { InstallHelpers.MainExeName, InstallHelpers.LauncherExeName, @"updates\Install-Update.ps1", "MediaTools.WinUI.pri", InstallHelpers.IconRelativePath };
                        foreach (string req in required)
                        {
                            string normReq = InstallHelpers.NormalizeRelativePathStrict(req);
                            bool found = false;
                            foreach (PayloadEntry pe in entries)
                            {
                                if (!pe.IsDirectory && string.Equals(pe.Relative, normReq, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                            }
                            if (!found) throw new InvalidDataException("安装载荷缺少关键程序文件：" + req);
                        }

                        foreach (PayloadEntry entry in entries)
                        {
                            string target = InstallHelpers.ResolveChildPath(installDir, entry.Relative);
                            if (entry.IsDirectory)
                            {
                                if (InstallHelpers.PathEntryExistsNoFollow(target) && !InstallHelpers.IsDirectoryNoFollow(target))
                                    throw new IOException("目标目录路径被文件或链接占用：" + target);
                                continue;
                            }
                            RequireSafeRegularForWrite(target, "安装目标");
                            string legacyTemp = target + ".mt-install.tmp";
                            if (InstallHelpers.PathEntryExistsNoFollow(legacyTemp))
                                throw new IOException("检测到既存临时文件或链接，已拒绝覆盖：" + legacyTemp);
                        }

                        var newSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (PayloadEntry entry in entries)
                            if (!entry.IsDirectory) newSet.Add(entry.Relative);
                        if (previous != null)
                        {
                            foreach (string rel in previous.Files)
                            {
                                string normalized = InstallHelpers.NormalizeRelativePathStrict(rel);
                                if (newSet.Contains(normalized) || InstallHelpers.IsProtectedUserRelativePath(normalized)) continue;
                                string full = InstallHelpers.ResolveChildPath(installDir, normalized);
                                if (!InstallHelpers.PathEntryExistsNoFollow(full)) continue;
                                RequireSafeRegularForWrite(full, "旧版本程序文件");
                                oldRelativeFiles.Add(normalized);
                            }
                        }

                        shortcutSpecs = BuildShortcutSpecs(opts, installDir);
                        foreach (ShortcutSpec spec in shortcutSpecs)
                        {
                            string parent = Path.GetDirectoryName(spec.LinkPath);
                            if (string.IsNullOrEmpty(parent)) throw new IOException("快捷方式父目录为空：" + spec.LinkPath);
                            InstallHelpers.ValidateDirectoryChain(parent);
                            RequireSafeRegularForWrite(spec.LinkPath, "快捷方式");
                            if (InstallHelpers.PathEntryExistsNoFollow(spec.LinkPath + ".mt-install.tmp"))
                                throw new IOException("检测到既存快捷方式临时文件或链接，已拒绝覆盖：" + spec.LinkPath + ".mt-install.tmp");
                        }
                    }
                    catch (Exception preflightError)
                    {
                        InstallHelpers.WriteLog(opts.LogPath, "PREFLIGHT_REJECTED: " + preflightError.Message);
                        throw;
                    }

                    var txn = new InstallTransaction
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        InstallDir = installDir,
                        ManifestPath = manifestPath,
                        LogPath = opts.LogPath,
                        RegistryKeyName = opts.RegistryKeyName,
                        RegistryKeyPath = InstallHelpers.UninstallRegistryParent + "\\" + InstallHelpers.ValidateRegistryKeyName(opts.RegistryKeyName),
                        FirstInstall = previous == null,
                        StageDir = Path.Combine(installDir, ".mt-stage-" + Guid.NewGuid().ToString("N")),
                        BackupDir = Path.Combine(installDir, ".mt-backup-" + Guid.NewGuid().ToString("N")),
                        JournalPath = Path.Combine(installDir, ".mt-txn-" + Guid.NewGuid().ToString("N") + ".json")
                    };

                    try
                    {
                        bool hadInstallDir = InstallHelpers.PathEntryExistsNoFollow(installDir);
                        InstallHelpers.EnsureDirectoryPath(installDir, txn.CreatedDirectories);
                        txn.InstallDirCreated = !hadInstallDir;
                        InstallHelpers.EnsureDirectoryPath(txn.StageDir, txn.CreatedDirectories);
                        InstallHelpers.EnsureDirectoryPath(txn.BackupDir, txn.CreatedDirectories);
                        if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath))
                            throw new IOException("事务日志路径已存在，拒绝覆盖：" + txn.JournalPath);
                        txn.RegistrySnapshot = InstallHelpers.CaptureUninstallEntry(opts.RegistryKeyName);
                        InstallHelpers.WriteLog(opts.LogPath, "TXN_BEGIN id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite") + " stage=" + txn.StageDir + " backup=" + txn.BackupDir + " journal=" + txn.JournalPath);
                        WriteJournal(txn);

                        // Stage payload into private staging directory (no user target touched yet).
                        if (report != null) report(10, "正在暂存程序文件…");
                        long totalBytes = 0;
                        using (var sha = SHA256.Create())
                        {
                            int totalEntries = entries.Count;
                            int processed = 0;
                            foreach (PayloadEntry entry in entries)
                            {
                                processed++;
                                if (entry.IsDirectory)
                                {
                                    string stageDirPath = InstallHelpers.ResolveChildPath(txn.StageDir, entry.Relative);
                                    InstallHelpers.EnsureDirectoryPath(stageDirPath, null);
                                    continue;
                                }
                                string stageFile = InstallHelpers.ResolveChildPath(txn.StageDir, entry.Relative);
                                string stageParent = Path.GetDirectoryName(stageFile);
                                InstallHelpers.EnsureDirectoryPath(stageParent, null);
                                ZipArchiveEntry zipEntry = archive.GetEntry(entry.Relative.Replace('\\', '/'));
                                if (zipEntry == null)
                                {
                                    bool matched = false;
                                    foreach (ZipArchiveEntry candidate in archive.Entries)
                                    {
                                        if (string.Equals(candidate.FullName.Replace('/', '\\').TrimEnd('\\'), entry.Relative, StringComparison.OrdinalIgnoreCase))
                                        { zipEntry = candidate; matched = true; break; }
                                    }
                                    if (!matched) throw new InvalidDataException("安装载荷条目无法定位：" + entry.Relative);
                                }
                                if (InstallHelpers.PathEntryExistsNoFollow(stageFile))
                                    throw new IOException("暂存文件路径已存在，拒绝覆盖：" + stageFile);
                                byte[] hash;
                                using (Stream input = zipEntry.Open())
                                using (var output = new FileStream(stageFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                using (SHA256 entrySha = SHA256.Create())
                                {
                                    byte[] buffer = new byte[81920];
                                    int read;
                                    long written = 0;
                                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                                    {
                                        entrySha.TransformBlock(buffer, 0, read, null, 0);
                                        output.Write(buffer, 0, read);
                                        written += read;
                                    }
                                    entrySha.TransformFinalBlock(new byte[0], 0, 0);
                                    output.Flush(true);
                                    hash = entrySha.Hash;
                                    if (written != zipEntry.Length) throw new IOException("暂存文件长度不一致：" + entry.Relative);
                                }
                                entry.StagePath = stageFile;
                                entry.Sha256 = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                                totalBytes += entry.Length;
                                if (report != null && (processed % 5 == 0 || processed == totalEntries))
                                    report(10 + (int)(processed * 45L / Math.Max(1, totalEntries)), "正在暂存程序文件（" + processed + "/" + totalEntries + "）…");
                            }
                        }

                        // Stage uninstaller resource.
                        if (report != null) report(58, "正在准备卸载程序…");
                        string stageUninstaller = Path.Combine(txn.StageDir, "MediaTools.Uninstall.exe");
                        InstallHelpers.AssertNoReparsePointInChain(stageUninstaller);
                        if (InstallHelpers.PathEntryExistsNoFollow(stageUninstaller))
                            throw new IOException("暂存卸载程序路径已存在：" + stageUninstaller);
                        string uninstallerSha;
                        using (Stream uninstStream = asm.GetManifestResourceStream(UninstallerResource))
                        {
                            if (uninstStream == null) throw new InvalidDataException("安装包缺少卸载程序资源。");
                            using (SHA256 sha = SHA256.Create())
                            using (var fs = new FileStream(stageUninstaller, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                byte[] buffer = new byte[81920];
                                int read;
                                while ((read = uninstStream.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    sha.TransformBlock(buffer, 0, read, null, 0);
                                    fs.Write(buffer, 0, read);
                                }
                                sha.TransformFinalBlock(new byte[0], 0, 0);
                                fs.Flush(true);
                                uninstallerSha = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                            }
                        }
                        long uninstallerSize = new FileInfo(stageUninstaller).Length;
                        totalBytes += uninstallerSize;

                        // Verify every required staged file exists before touching targets.
                        foreach (PayloadEntry entry in entries)
                        {
                            if (entry.IsDirectory) continue;
                            if (!InstallHelpers.IsRegularFileNoFollow(entry.StagePath))
                                throw new IOException("暂存后缺少程序文件：" + entry.Relative);
                        }

                        // Build tracked target list.
                        foreach (PayloadEntry entry in entries)
                        {
                            if (entry.IsDirectory) continue;
                            string target = InstallHelpers.ResolveChildPath(installDir, entry.Relative);
                            AddTrackedFile(txn, target, entry.Relative, entry.Relative, entry.StagePath, entry.Sha256, false);
                        }
                        foreach (string oldRel in oldRelativeFiles)
                        {
                            string full = InstallHelpers.ResolveChildPath(installDir, oldRel);
                            AddTrackedFile(txn, full, oldRel, "old:" + oldRel, null, null, true);
                        }
                        txn.Uninstaller = AddTrackedFile(txn, uninstallExe, @"uninstall\" + InstallHelpers.UninstallExeName, "uninstaller", stageUninstaller, uninstallerSha, false);
                        txn.Manifest = AddTrackedFile(txn, manifestPath, @"uninstall\" + InstallHelpers.ManifestFileName, "manifest", null, null, false);

                        // Backup all existing targets before any destructive step.
                        int backupIndex = 0;
                        foreach (TxFileEntry entry in txn.Files)
                            BackUpTrackedFile(txn, entry, ref backupIndex);
                        foreach (ShortcutSpec spec in shortcutSpecs)
                        {
                            var sc = new TxShortcutEntry
                            {
                                FullPath = spec.LinkPath,
                                TargetPath = spec.TargetPath,
                                WorkingDir = spec.WorkingDir,
                                IconPath = spec.IconPath,
                                Description = spec.Description
                            };
                            txn.Shortcuts.Add(sc);
                            BackUpShortcut(txn, sc, ref backupIndex);
                        }
                        txn.State = "backed-up";
                        WriteJournal(txn);
                        InstallHelpers.WriteLog(opts.LogPath, "BACKUP_COMPLETE files=" + txn.Files.Count + " shortcuts=" + txn.Shortcuts.Count + " journal=" + txn.JournalPath);

                        // Commit payload files.
                        txn.State = "committing";
                        WriteJournal(txn);
                        int commitIndex = 0;
                        int commitTotal = 0;
                        foreach (TxFileEntry f in txn.Files) if (!f.IsDeleteOnly) commitTotal++;
                        foreach (TxFileEntry f in txn.Files)
                        {
                            if (f.IsDeleteOnly) continue;
                            if (ReferenceEquals(f, txn.Uninstaller) || ReferenceEquals(f, txn.Manifest)) continue;
                            CommitReplace(txn, f);
                            commitIndex++;
                            WriteJournal(txn);
                            if (report != null && (commitIndex % 5 == 0 || commitIndex == commitTotal))
                                report(58 + (int)(commitIndex * 25L / Math.Max(1, commitTotal)), "正在提交程序文件（" + commitIndex + "/" + commitTotal + "）…");
                        }

                        // Remove obsolete previous-manifest program files.
                        foreach (TxFileEntry f in txn.Files)
                        {
                            if (!f.IsDeleteOnly) continue;
                            if (!InstallHelpers.PathEntryExistsNoFollow(f.FullPath)) continue;
                            RequireSafeRegularForWrite(f.FullPath, "旧版本程序文件");
                            File.SetAttributes(f.FullPath, FileAttributes.Normal);
                            File.Delete(f.FullPath);
                            f.DeletePerformed = true;
                            InstallHelpers.WriteLog(opts.LogPath, "COMMIT_DELETE_OLD path=" + f.FullPath);
                            WriteJournal(txn);
                        }

                        // Commit uninstaller.
                        InstallHelpers.EnsureDirectoryPath(uninstallDir, txn.CreatedDirectories);
                        CommitReplace(txn, txn.Uninstaller);
                        WriteJournal(txn);

                        // Commit shortcuts.
                        if (report != null) report(88, "正在创建快捷方式…");
                        foreach (TxShortcutEntry sc in txn.Shortcuts)
                        {
                            CommitShortcut(txn, sc);
                            WriteJournal(txn);
                        }

                        // Commit manifest (validated + safe atomic write).
                        var manifest = new InstallManifest
                        {
                            ProductName = InstallHelpers.ProductName,
                            Version = version,
                            InstallDirectory = installDir,
                            RegistryKeyName = opts.RegistryKeyName,
                            InstalledAt = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("o"),
                            Files = entries.Where(e => !e.IsDirectory).Select(e => e.Relative).ToList(),
                            Directories = ComputeManifestDirectories(entries),
                            Shortcuts = txn.Shortcuts.Select(s => s.FullPath).ToList()
                        };
                        InstallHelpers.ValidateManifest(manifest, installDir);
                        if (report != null) report(94, "正在写入安装清单…");
                        InstallHelpers.WriteManifestAtomic(manifestPath, manifest);
                        txn.Manifest.Modified = true;
                        InstallHelpers.WriteLog(opts.LogPath, "COMMIT_MANIFEST path=" + manifestPath);
                        WriteJournal(txn);

                        // Registry registration last.
                        if (report != null) report(97, "正在登记卸载信息…");
                        txn.RegistryTouched = true;
                        WriteJournal(txn);
                        InstallHelpers.RegisterUninstallEntry(manifest, totalBytes);
                        InstallHelpers.WriteLog(opts.LogPath, "COMMIT_REGISTRY key=" + txn.RegistryKeyPath);
                        WriteJournal(txn);

                        // Verify committed state.
                        foreach (TxFileEntry f in txn.Files)
                        {
                            if (f.IsDeleteOnly)
                            {
                                if (f.DeletePerformed && InstallHelpers.PathEntryExistsNoFollow(f.FullPath))
                                    throw new IOException("旧版本文件未能清理：" + f.FullPath);
                                continue;
                            }
                            if (!InstallHelpers.IsRegularFileNoFollow(f.FullPath))
                                throw new IOException("提交后缺少文件：" + f.FullPath);
                            if (ReferenceEquals(f, txn.Manifest))
                            {
                                InstallManifest readBack = InstallHelpers.ReadManifest(manifestPath);
                                InstallHelpers.ValidateManifest(readBack, installDir);
                            }
                            else
                            {
                                string actualHash = HashFileRead(f.FullPath);
                                if (!string.Equals(actualHash, f.StagedSha256, StringComparison.OrdinalIgnoreCase))
                                    throw new IOException("提交后哈希不一致：" + f.FullPath);
                            }
                        }
                        foreach (TxShortcutEntry sc in txn.Shortcuts)
                        {
                            if (!InstallHelpers.IsRegularFileNoFollow(sc.FullPath))
                                throw new IOException("提交后缺少快捷方式：" + sc.FullPath);
                            string target = InstallHelpers.TryReadShortcutTarget(sc.FullPath);
                            if (!string.Equals(target, sc.TargetPath, StringComparison.OrdinalIgnoreCase))
                                throw new IOException("提交后快捷方式目标不一致：" + sc.FullPath);
                        }

                        // Complete: remove journal/stage/backup.
                        DeleteOwnedDirectoryTree(txn.StageDir);
                        DeleteOwnedDirectoryTree(txn.BackupDir);
                        if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath))
                        {
                            RequireSafeRegularForWrite(txn.JournalPath, "事务日志");
                            File.Delete(txn.JournalPath);
                        }
                        bool cleanupOk = !InstallHelpers.PathEntryExistsNoFollow(txn.StageDir)
                            && !InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir)
                            && !InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath);
                        if (!cleanupOk) throw new IOException("安装后临时事务目录未能完全清理。");
                        InstallHelpers.WriteLog(opts.LogPath, "TRANSACTION_COMMITTED id=" + txn.Id + " journalRemoved=true stageRemoved=true backupRemoved=true files=" + manifest.Files.Count + " shortcuts=" + manifest.Shortcuts.Count);
                        if (report != null) report(100, "安装完成。");
                        InstallHelpers.WriteLog(opts.LogPath, "INSTALL_OK dir=" + installDir + " version=" + version + " files=" + manifest.Files.Count + " bytes=" + totalBytes);
                        return manifest;
                    }
                    catch (Exception error)
                    {
                        bool rollbackVerified = false;
                        string rollbackError = "";
                        try { rollbackVerified = RollbackTransaction(txn, error); }
                        catch (Exception rbError) { rollbackError = rbError.ToString(); }
                        if (rollbackVerified)
                        {
                            InstallHelpers.WriteLog(opts.LogPath, "INSTALL_FAILED_ROLLED_BACK: " + error.Message);
                            throw new InvalidOperationException("安装失败，已回滚并核对原状态：" + error.Message, error);
                        }
                        InstallHelpers.WriteLog(opts.LogPath, "INSTALL_FAILED_ROLLBACK_VERIFY_FAILED: " + error.Message + " | rollback=" + rollbackError);
                        throw new InvalidOperationException("安装失败且回滚核对未通过：" + error.Message + (string.IsNullOrEmpty(rollbackError) ? "" : " / " + rollbackError), error);
                    }
                }
            }
            finally
            {
                try
                {
                    if (InstallHelpers.PathEntryExistsNoFollow(tempZip) && InstallHelpers.IsRegularFileNoFollow(tempZip))
                        File.Delete(tempZip);
                }
                catch { }
            }
        }

        private static bool RollbackTransaction(InstallTransaction txn, Exception original)
        {
            int restoredFiles = 0;
            int removedCreatedFiles = 0;
            int verifiedOriginalFiles = 0;
            int verifiedAbsentFiles = 0;
            int restoredShortcuts = 0;
            int removedCreatedShortcuts = 0;
            int verifiedShortcuts = 0;
            int removedCreatedDirs = 0;
            int keptNonEmptyDirs = 0;
            bool registryVerified = true;
            try
            {
                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_BEGIN id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite") + " reason=" + original.GetType().Name + ": " + original.Message);

                foreach (TxFileEntry f in txn.Files)
                {
                    if (f.Modified)
                    {
                        if (f.Existed)
                        {
                            RestoreBackupToTarget(f);
                            restoredFiles++;
                            InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_RESTORE_FILE label=" + f.Label + " path=" + f.FullPath + " sha256=" + f.OriginalSha256);
                        }
                        else if (InstallHelpers.PathEntryExistsNoFollow(f.FullPath))
                        {
                            RequireSafeRegularForWrite(f.FullPath, "回滚清理目标");
                            File.SetAttributes(f.FullPath, FileAttributes.Normal);
                            File.Delete(f.FullPath);
                            removedCreatedFiles++;
                            InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_REMOVE_CREATED_FILE label=" + f.Label + " path=" + f.FullPath);
                        }
                    }
                    else if (f.DeletePerformed && f.Existed)
                    {
                        RestoreBackupToTarget(f);
                        restoredFiles++;
                        InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_RESTORE_OLD_FILE path=" + f.FullPath + " sha256=" + f.OriginalSha256);
                    }
                }

                foreach (TxFileEntry f in txn.Files)
                {
                    if (f.Existed)
                    {
                        if (!InstallHelpers.IsRegularFileNoFollow(f.FullPath))
                            throw new IOException("回滚核对失败：原文件不存在或类型改变：" + f.FullPath);
                        string actual = HashFileRead(f.FullPath);
                        if (!string.Equals(actual, f.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("回滚核对失败：文件哈希不一致：" + f.FullPath);
                        verifiedOriginalFiles++;
                    }
                    else
                    {
                        if (InstallHelpers.PathEntryExistsNoFollow(f.FullPath))
                            throw new IOException("回滚核对失败：首次安装残留文件：" + f.FullPath);
                        verifiedAbsentFiles++;
                    }
                }

                foreach (TxShortcutEntry sc in txn.Shortcuts)
                {
                    if (sc.TempCreated && InstallHelpers.PathEntryExistsNoFollow(sc.TempPath))
                    {
                        RequireSafeRegularForWrite(sc.TempPath, "快捷方式临时文件");
                        File.Delete(sc.TempPath);
                    }
                    if (sc.Modified)
                    {
                        if (sc.Existed)
                        {
                            RestoreShortcut(sc);
                            restoredShortcuts++;
                        }
                        else if (InstallHelpers.PathEntryExistsNoFollow(sc.FullPath))
                        {
                            RequireSafeRegularForWrite(sc.FullPath, "快捷方式");
                            File.SetAttributes(sc.FullPath, FileAttributes.Normal);
                            File.Delete(sc.FullPath);
                            removedCreatedShortcuts++;
                        }
                    }
                    if (sc.Existed)
                    {
                        if (!InstallHelpers.IsRegularFileNoFollow(sc.FullPath)
                            || !string.Equals(HashFileRead(sc.FullPath), sc.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("回滚核对失败：快捷方式状态不一致：" + sc.FullPath);
                    }
                    else if (InstallHelpers.PathEntryExistsNoFollow(sc.FullPath))
                    {
                        throw new IOException("回滚核对失败：首次安装残留快捷方式：" + sc.FullPath);
                    }
                    verifiedShortcuts++;
                }

                if (txn.RegistryTouched)
                {
                    InstallHelpers.RestoreUninstallEntry(txn.RegistrySnapshot);
                    registryVerified = InstallHelpers.VerifyUninstallEntryMatches(txn.RegistrySnapshot);
                    if (!registryVerified)
                        throw new IOException("回滚核对失败：卸载登记项与原始快照不一致。");
                    InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_REGISTRY_VERIFIED key=" + txn.RegistryKeyPath + " existed=" + txn.RegistrySnapshot.Existed);
                }

                // Cleanup owned temporary objects.
                DeleteOwnedDirectoryTree(txn.StageDir);
                DeleteOwnedDirectoryTree(txn.BackupDir);
                if (InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath))
                {
                    RequireSafeRegularForWrite(txn.JournalPath, "事务日志");
                    File.Delete(txn.JournalPath);
                }

                var dirs = new List<string>(txn.CreatedDirectories);
                dirs.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                foreach (string dir in dirs)
                {
                    if (!InstallHelpers.PathEntryExistsNoFollow(dir)) continue;
                    if (!InstallHelpers.IsDirectoryNoFollow(dir))
                        throw new IOException("回滚核对失败：创建的目录变成链接或文件：" + dir);
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir, false);
                        removedCreatedDirs++;
                        InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_REMOVE_CREATED_DIR path=" + dir);
                    }
                    else
                    {
                        keptNonEmptyDirs++;
                        InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_KEEP_NONEMPTY_DIR path=" + dir);
                    }
                }

                bool stageGone = !InstallHelpers.PathEntryExistsNoFollow(txn.StageDir);
                bool backupGone = !InstallHelpers.PathEntryExistsNoFollow(txn.BackupDir);
                bool journalGone = !InstallHelpers.PathEntryExistsNoFollow(txn.JournalPath);
                if (!stageGone || !backupGone || !journalGone)
                    throw new IOException("回滚核对失败：临时事务对象仍有残留。");
                if (txn.FirstInstall && txn.InstallDirCreated && InstallHelpers.PathEntryExistsNoFollow(txn.InstallDir))
                    throw new IOException("回滚核对失败：首次安装未清理安装目录：" + txn.InstallDir);

                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_VERIFIED id=" + txn.Id + " mode=" + (txn.FirstInstall ? "first-install" : "overwrite")
                    + " originalFilesVerified=" + verifiedOriginalFiles + " verifiedAbsentFiles=" + verifiedAbsentFiles
                    + " restoredFiles=" + restoredFiles + " removedCreatedFiles=" + removedCreatedFiles
                    + " shortcutsVerified=" + verifiedShortcuts + " restoredShortcuts=" + restoredShortcuts + " removedCreatedShortcuts=" + removedCreatedShortcuts
                    + " registryVerified=" + registryVerified + " createdDirsRemoved=" + removedCreatedDirs + " keptNonEmptyDirs=" + keptNonEmptyDirs
                    + " stageRemoved=" + stageGone + " backupRemoved=" + backupGone + " journalRemoved=" + journalGone);
                return true;
            }
            catch (Exception rollbackError)
            {
                InstallHelpers.WriteLog(txn.LogPath, "ROLLBACK_VERIFY_FAILED id=" + txn.Id + " originalError=" + original.Message + " rollbackError=" + rollbackError);
                return false;
            }
        }

        private static void RecordRelativeDirs(string installDir, string directory, HashSet<string> relativeDirs)
        {
            string root = Path.GetFullPath(installDir).TrimEnd(Path.DirectorySeparatorChar);
            string cursor = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
            while (cursor.Length > root.Length && cursor.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                relativeDirs.Add(cursor.Substring(root.Length + 1));
                cursor = Path.GetDirectoryName(cursor);
                if (cursor == null) break;
                cursor = cursor.TrimEnd(Path.DirectorySeparatorChar);
            }
        }

        private static string ReadEmbeddedText(string resourceName)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
            {
                if (stream == null) return "";
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        private static void LaunchInstalledApp(string installDir)
        {
            string launcher = Path.Combine(installDir, InstallHelpers.LauncherExeName);
            if (!File.Exists(launcher)) return;
            var info = new ProcessStartInfo(launcher)
            {
                WorkingDirectory = installDir,
                UseShellExecute = false
            };
            using (Process.Start(info)) { }
        }
    }
}
