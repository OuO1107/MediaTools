using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MediaTools.Installer
{
    internal static class UninstallProgram
    {
        private sealed class Options
        {
            public bool Silent;
            public bool Worker;
            public string TargetDir;
            public string ManifestPath;
            public string LogPath;
            public int ParentPid;
            public long ParentTicks;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            Options opts = ParseArgs(args);
            try
            {
                if (string.IsNullOrWhiteSpace(opts.TargetDir))
                {
                    string selfDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
                    if (string.Equals(Path.GetFileName(selfDir), InstallHelpers.UninstallRelativeDir, StringComparison.OrdinalIgnoreCase))
                        opts.TargetDir = Path.GetDirectoryName(selfDir);
                    else
                        opts.TargetDir = selfDir;
                }
                opts.TargetDir = InstallHelpers.NormalizeDirectoryPath(opts.TargetDir);
                string defaultManifestPath = Path.Combine(opts.TargetDir, InstallHelpers.UninstallRelativeDir, InstallHelpers.ManifestFileName);
                if (string.IsNullOrWhiteSpace(opts.ManifestPath))
                    opts.ManifestPath = defaultManifestPath;
                opts.ManifestPath = Path.GetFullPath(opts.ManifestPath);
                string fullDefaultManifestPath = Path.GetFullPath(defaultManifestPath);
                if (!opts.Worker)
                {
                    if (!string.Equals(opts.ManifestPath, fullDefaultManifestPath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("卸载清单路径必须位于安装目录 uninstall 子目录，已拒绝读取：" + opts.ManifestPath);
                }
                else
                {
                    string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (!string.Equals(opts.ManifestPath, fullDefaultManifestPath, StringComparison.OrdinalIgnoreCase)
                        && !opts.ManifestPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("卸载工作进程清单路径无效，已拒绝读取：" + opts.ManifestPath);
                }
                InstallHelpers.AssertNoReparsePointInChain(opts.ManifestPath);
                InstallManifest manifest = InstallHelpers.ReadManifest(opts.ManifestPath);
                if (manifest == null)
                    throw new FileNotFoundException("找不到安装清单，无法安全卸载：" + opts.ManifestPath);
                InstallHelpers.ValidateManifest(manifest, opts.TargetDir);
                if (!string.Equals(
                    Path.GetFullPath(manifest.InstallDirectory).TrimEnd(Path.DirectorySeparatorChar),
                    opts.TargetDir, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("安装清单路径与当前卸载目录不一致，已中止卸载以保护其他文件。");

                if (!opts.Worker)
                {
                    if (!opts.Silent)
                    {
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        if (!ConfirmUninstallGui(manifest)) return 1;
                    }
                    if (InstallHelpers.IsAppRunningInDirectory(opts.TargetDir))
                    {
                        string msg = "检测到该目录中的 MediaTools 正在运行。请先退出应用后再卸载。";
                        InstallHelpers.WriteLog(opts.LogPath, "ABORT: " + msg);
                        if (!opts.Silent) MessageBox.Show(msg, "卸载 MediaTools", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return 2;
                    }
                    return SpawnTempWorkerAndExit(opts);
                }

                WaitForParentExit(opts);
                if (opts.Silent)
                {
                    ExecuteUninstall(manifest, opts, null);
                    ScheduleSelfCleanup();
                    return 0;
                }
                else
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    int code = RunUninstallProgressGui(manifest, opts);
                    ScheduleSelfCleanup();
                    return code;
                }
            }
            catch (Exception error)
            {
                InstallHelpers.WriteLog(opts.LogPath, "ERROR: " + error);
                if (!opts.Silent)
                {
                    try { MessageBox.Show(error.Message, "卸载失败", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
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
                else if (string.Equals(a, "--worker", StringComparison.OrdinalIgnoreCase)) opts.Worker = true;
                else if (string.Equals(a, "--target", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.TargetDir = args[++i];
                else if (string.Equals(a, "--manifest", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.ManifestPath = args[++i];
                else if (string.Equals(a, "--log", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) opts.LogPath = args[++i];
                else if (string.Equals(a, "--parent-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) int.TryParse(args[++i], out opts.ParentPid);
                else if (string.Equals(a, "--parent-ticks", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) long.TryParse(args[++i], out opts.ParentTicks);
            }
            return opts;
        }

        private static void WaitForParentExit(Options opts)
        {
            if (opts.ParentPid <= 0) return;
            try
            {
                using (Process parent = Process.GetProcessById(opts.ParentPid))
                {
                    if (opts.ParentTicks <= 0 || parent.StartTime.ToUniversalTime().Ticks == opts.ParentTicks)
                        parent.WaitForExit(30000);
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

        private static int SpawnTempWorkerAndExit(Options opts)
        {
            string selfExe = Process.GetCurrentProcess().MainModule.FileName;
            string tempCopy = Path.Combine(Path.GetTempPath(), "MediaTools-Uninstall-" + Guid.NewGuid().ToString("N") + ".exe");
            InstallHelpers.AssertNoReparsePointInChain(tempCopy);
            if (InstallHelpers.PathEntryExistsNoFollow(tempCopy)) throw new IOException("卸载临时路径已存在，拒绝覆盖：" + tempCopy);
            File.Copy(selfExe, tempCopy, false);
            string tempManifest = Path.Combine(Path.GetTempPath(), "MediaTools-Manifest-" + Guid.NewGuid().ToString("N") + ".json");
            InstallHelpers.AssertNoReparsePointInChain(tempManifest);
            if (InstallHelpers.PathEntryExistsNoFollow(tempManifest)) throw new IOException("卸载清单临时路径已存在，拒绝覆盖：" + tempManifest);
            File.Copy(opts.ManifestPath, tempManifest, false);

            string parentPid, parentTicks;
            using (Process current = Process.GetCurrentProcess())
            {
                parentPid = current.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                parentTicks = current.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            var sb = new System.Text.StringBuilder();
            sb.Append("--worker --target \"").Append(opts.TargetDir).Append("\"");
            sb.Append(" --manifest \"").Append(tempManifest).Append("\"");
            sb.Append(" --parent-pid ").Append(parentPid);
            sb.Append(" --parent-ticks ").Append(parentTicks);
            if (opts.Silent) sb.Append(" --silent");
            if (!string.IsNullOrWhiteSpace(opts.LogPath))
                sb.Append(" --log \"").Append(Path.GetFullPath(opts.LogPath)).Append("\"");

            var info = new ProcessStartInfo(tempCopy, sb.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = opts.Silent ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
                WorkingDirectory = Path.GetTempPath()
            };
            using (Process worker = Process.Start(info))
            {
                if (worker == null) throw new InvalidOperationException("无法启动卸载工作进程。");
                InstallHelpers.WriteLog(opts.LogPath, "WORKER_SPAWNED pid=" + worker.Id + " exe=" + tempCopy);
            }
            // 工作进程等待本进程退出后再删除被占用的原卸载程序；本进程必须立即结束。
            return 0;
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

        private static bool ConfirmUninstallGui(InstallManifest manifest)
        {
            using (var form = new Form())
            {
                float scale = GetDpiScale();
                Func<int, int> s = delegate(int px) { return (int)Math.Round(px * scale); };

                form.AutoScaleMode = AutoScaleMode.None;
                form.Text = "卸载 MediaTools v" + manifest.Version;
                form.ClientSize = new Size(s(500), s(238));
                form.StartPosition = FormStartPosition.CenterScreen;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.MaximizeBox = false;
                form.MinimizeBox = true;
                form.Font = new Font("Microsoft YaHei UI", 9.5F);
                form.BackColor = Color.FromArgb(248, 249, 251);

                var title = new Label
                {
                    Text = "卸载 MediaTools v" + manifest.Version,
                    Font = new Font("Microsoft YaHei UI", 12.5F, FontStyle.Bold),
                    Location = new Point(s(24), s(20)),
                    AutoSize = true
                };
                var info = new Label
                {
                    Text = "安装目录：" + manifest.InstallDirectory + Environment.NewLine + Environment.NewLine
                        + "仅移除安装器创建的程序文件、快捷方式和卸载登记。" + Environment.NewLine
                        + "用户设置、素材、缓存和目录内自定义文件将完整保留。",
                    Location = new Point(s(24), s(58)),
                    Size = new Size(s(452), s(100))
                };
                var stamp = new Label
                {
                    Text = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"),
                    ForeColor = Color.FromArgb(100, 100, 110),
                    Location = new Point(s(24), s(188)),
                    AutoSize = true
                };
                var btnUninstall = new Button
                {
                    Text = "卸载",
                    DialogResult = DialogResult.OK,
                    Location = new Point(s(284), s(180)),
                    Size = new Size(s(92), s(34))
                };
                var btnCancel = new Button
                {
                    Text = "取消",
                    DialogResult = DialogResult.Cancel,
                    Location = new Point(s(384), s(180)),
                    Size = new Size(s(92), s(34))
                };
                form.Controls.AddRange(new Control[] { title, info, stamp, btnUninstall, btnCancel });
                form.AcceptButton = btnUninstall;
                form.CancelButton = btnCancel;
                return form.ShowDialog() == DialogResult.OK;
            }
        }

        private static int RunUninstallProgressGui(InstallManifest manifest, Options opts)
        {
            int exitCode = 0;
            using (var form = new Form())
            {
                float scale = GetDpiScale();
                Func<int, int> s = delegate(int px) { return (int)Math.Round(px * scale); };

                form.AutoScaleMode = AutoScaleMode.None;
                form.Text = "卸载 MediaTools v" + manifest.Version;
                form.ClientSize = new Size(s(500), s(200));
                form.StartPosition = FormStartPosition.CenterScreen;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.MaximizeBox = false;
                form.ControlBox = false;
                form.Font = new Font("Microsoft YaHei UI", 9.5F);
                form.BackColor = Color.FromArgb(248, 249, 251);

                var status = new Label
                {
                    Text = "正在准备卸载…",
                    Location = new Point(s(24), s(24)),
                    Size = new Size(s(452), s(46))
                };
                var bar = new ProgressBar
                {
                    Location = new Point(s(24), s(80)),
                    Size = new Size(s(452), s(20)),
                    Minimum = 0,
                    Maximum = 100
                };
                var stamp = new Label
                {
                    Text = "v" + manifest.Version + " · " + DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"),
                    ForeColor = Color.FromArgb(100, 100, 110),
                    Location = new Point(s(24), s(148)),
                    AutoSize = true
                };
                var btnClose = new Button
                {
                    Text = "完成",
                    Location = new Point(s(384), s(140)),
                    Size = new Size(s(92), s(34)),
                    Enabled = false
                };
                btnClose.Click += delegate { form.Close(); };
                form.Controls.AddRange(new Control[] { status, bar, stamp, btnClose });

                form.Shown += async delegate
                {
                    try
                    {
                        await Task.Run(delegate
                        {
                            ExecuteUninstall(manifest, opts, delegate(int pct, string msg)
                            {
                                form.BeginInvoke((Action)delegate
                                {
                                    bar.Value = Math.Max(0, Math.Min(100, pct));
                                    status.Text = msg;
                                });
                            });
                        });
                        status.Text = "卸载完成。用户设置、素材和缓存已完整保留。";
                        bar.Value = 100;
                    }
                    catch (Exception ex)
                    {
                        exitCode = 3;
                        InstallHelpers.WriteLog(opts.LogPath, "ERROR: " + ex);
                        status.Text = "卸载未完成：" + ex.Message;
                    }
                    finally
                    {
                        btnClose.Enabled = true;
                        form.ControlBox = true;
                    }
                };
                form.ShowDialog();
            }
            return exitCode;
        }

        private static void RequireSafeRegularFileForDelete(string fullPath, string label)
        {
            InstallHelpers.AssertNoReparsePointInChain(fullPath);
            uint attrs = InstallHelpers.GetAttributesNoFollow(fullPath);
            if (attrs == 0xFFFFFFFF) return;
            if ((attrs & 0x400) != 0)
                throw new InvalidOperationException(label + "包含符号链接或目录联接，已中止卸载：" + fullPath);
            if ((attrs & 0x10) != 0)
                throw new InvalidDataException(label + "是目录而不是文件，已中止卸载：" + fullPath);
        }

        private static void ExecuteUninstall(InstallManifest manifest, Options opts, Action<int, string> report)
        {
            string installDir = InstallHelpers.NormalizeDirectoryPath(opts.TargetDir);
            InstallHelpers.ValidateManifest(manifest, installDir);
            if (!InstallHelpers.IsDirectoryNoFollow(installDir))
                throw new InvalidDataException("安装目录不是常规目录，已中止卸载：" + installDir);

            if (InstallHelpers.IsAppRunningInDirectory(installDir))
                throw new InvalidOperationException("检测到该目录中的 MediaTools 正在运行。请先退出应用后再卸载。");

            string uninstallDir = Path.Combine(installDir, InstallHelpers.UninstallRelativeDir);
            string defaultManifestPath = Path.Combine(uninstallDir, InstallHelpers.ManifestFileName);
            string installedUninstallExe = Path.Combine(uninstallDir, InstallHelpers.UninstallExeName);

            // 预检：在任何删除/日志落盘前对完整清单做规范化、根内限制与所有权验证。
            var filesToDelete = new List<string>();
            var protectedFiles = new List<string>();
            foreach (string relative in manifest.Files)
            {
                string normalized = InstallHelpers.NormalizeRelativePathStrict(relative);
                string full = InstallHelpers.ResolveChildPath(installDir, normalized);
                InstallHelpers.AssertNoSemanticPathAlias(installDir, full, normalized, "清单文件条目");
                string canonicalRelative = string.Empty;
                if (InstallHelpers.IsProtectedUserFullPath(installDir, full, out canonicalRelative))
                {
                    protectedFiles.Add(canonicalRelative);
                    continue;
                }
                if (!InstallHelpers.PathEntryExistsNoFollow(full)) continue;
                RequireSafeRegularFileForDelete(full, "清单文件条目");
                filesToDelete.Add(full);
            }
            if (InstallHelpers.PathEntryExistsNoFollow(uninstallDir) && !InstallHelpers.IsDirectoryNoFollow(uninstallDir))
                throw new InvalidOperationException("uninstall 路径不是常规目录，已中止卸载：" + uninstallDir);
            if (InstallHelpers.PathEntryExistsNoFollow(defaultManifestPath))
                RequireSafeRegularFileForDelete(defaultManifestPath, "卸载清单");
            if (InstallHelpers.PathEntryExistsNoFollow(installedUninstallExe))
                RequireSafeRegularFileForDelete(installedUninstallExe, "卸载程序");

            var shortcutsToDelete = new List<string>();
            string normPrefix = installDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (string lnk in manifest.Shortcuts)
            {
                string full = InstallHelpers.NormalizeAbsolutePathStrict(lnk, "快捷方式");
                if (!InstallHelpers.PathEntryExistsNoFollow(full)) continue;
                RequireSafeRegularFileForDelete(full, "快捷方式");
                string target = InstallHelpers.TryReadShortcutTarget(full);
                if (target != null && target.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase))
                    shortcutsToDelete.Add(full);
                else
                    InstallHelpers.WriteLog(opts.LogPath, "SKIP_SHORTCUT_MISMATCH " + full + " target=" + (target ?? ""));
            }

            var directoriesToTry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string relative in manifest.Directories)
            {
                string normalized = InstallHelpers.NormalizeRelativePathStrict(relative);
                string full = InstallHelpers.ResolveChildPath(installDir, normalized);
                InstallHelpers.AssertNoSemanticPathAlias(installDir, full, normalized, "清单目录条目");
                string ignoredProtectedDir = string.Empty; if (InstallHelpers.IsProtectedUserFullPath(installDir, full, out ignoredProtectedDir)) continue;
                if (!InstallHelpers.PathEntryExistsNoFollow(full)) continue;
                if (!InstallHelpers.IsDirectoryNoFollow(full))
                    throw new InvalidOperationException("清单目录条目不是常规目录或包含链接，已中止卸载：" + full);
                directoriesToTry.Add(full);
            }
            directoriesToTry.Add(uninstallDir);
            directoriesToTry.Add(installDir);

            InstallHelpers.WriteLog(opts.LogPath, "UNINSTALL_BEGIN target=" + installDir + " version=" + manifest.Version);
            foreach (string relative in protectedFiles)
                InstallHelpers.WriteLog(opts.LogPath, "SKIP_PROTECTED " + relative);

            int removedFiles = 0;
            int totalFiles = filesToDelete.Count + 2;
            int index = 0;
            foreach (string full in filesToDelete)
            {
                index++;
                RequireSafeRegularFileForDelete(full, "清单文件条目");
                if (InstallHelpers.PathEntryExistsNoFollow(full))
                {
                    File.SetAttributes(full, FileAttributes.Normal);
                    File.Delete(full);
                    removedFiles++;
                }
                if (report != null && (index % 5 == 0 || index == filesToDelete.Count))
                    report((int)(index * 70L / Math.Max(1, totalFiles)), "正在移除程序文件（" + index + "/" + filesToDelete.Count + "）…");
            }

            // 移除卸载清单与卸载程序本身（位于 uninstall 子目录）
            foreach (string full in new[] { defaultManifestPath, installedUninstallExe })
            {
                if (!InstallHelpers.PathEntryExistsNoFollow(full)) continue;
                RequireSafeRegularFileForDelete(full, "卸载组件");
                File.SetAttributes(full, FileAttributes.Normal);
                File.Delete(full);
                removedFiles++;
            }

            int removedShortcuts = 0;
            foreach (string lnk in shortcutsToDelete)
            {
                if (!InstallHelpers.PathEntryExistsNoFollow(lnk)) continue;
                RequireSafeRegularFileForDelete(lnk, "快捷方式");
                File.SetAttributes(lnk, FileAttributes.Normal);
                File.Delete(lnk);
                removedShortcuts++;
                InstallHelpers.WriteLog(opts.LogPath, "REMOVED_SHORTCUT " + lnk);
            }
            if (report != null) report(85, "正在移除卸载登记…");

            InstallHelpers.RemoveUninstallEntryIfOwned(manifest.RegistryKeyName, installDir);
            InstallHelpers.WriteLog(opts.LogPath, "REMOVED_REGISTRY key=" + manifest.RegistryKeyName);

            // 从深到浅只删除空目录（若用户留下 data / Dependencies / 自定义文件则保留目录）
            foreach (string dir in directoriesToTry.OrderByDescending(d => d.Length))
            {
                if (!InstallHelpers.PathEntryExistsNoFollow(dir)) continue;
                if (!InstallHelpers.IsDirectoryNoFollow(dir)) continue;
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir, false);
                        InstallHelpers.WriteLog(opts.LogPath, "REMOVED_EMPTY_DIR " + dir);
                    }
                    else
                    {
                        InstallHelpers.WriteLog(opts.LogPath, "KEEP_NONEMPTY_DIR " + dir);
                    }
                }
                catch { }
            }

            // 清理暂存到 TEMP 的清单副本（仅本轮 worker 自己创建的临时副本）
            try
            {
                string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (opts.ManifestPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
                    && InstallHelpers.PathEntryExistsNoFollow(opts.ManifestPath)
                    && InstallHelpers.IsRegularFileNoFollow(opts.ManifestPath))
                {
                    InstallHelpers.AssertNoReparsePointInChain(opts.ManifestPath);
                    File.Delete(opts.ManifestPath);
                }
            }
            catch { }

            if (report != null) report(100, "卸载完成。");
            InstallHelpers.WriteLog(opts.LogPath, "UNINSTALL_OK removedFiles=" + removedFiles + " removedShortcuts=" + removedShortcuts);
        }

        private static void ScheduleSelfCleanup()
        {
            try
            {
                string selfExe = Process.GetCurrentProcess().MainModule.FileName;
                if (!selfExe.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) return;
                int pid = Process.GetCurrentProcess().Id;
                string pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                if (!File.Exists(pwsh)) return;
                string escaped = selfExe.Replace("'", "''");
                string cmd = "try { Wait-Process -Id " + pid + " -Timeout 10 -ErrorAction SilentlyContinue } catch {}; Start-Sleep -Milliseconds 300; Remove-Item -LiteralPath '" + escaped + "' -Force -ErrorAction SilentlyContinue";
                var info = new ProcessStartInfo(pwsh, "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + cmd + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (Process.Start(info)) { }
            }
            catch { }
        }
    }
}
