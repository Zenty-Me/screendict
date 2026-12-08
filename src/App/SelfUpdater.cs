using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.App
{
    /// <summary>
    /// Scriptless self-updater: stages the verified binary beside the live executable as
    /// ".update.exe", hands off to it via --apply-update so it swaps the executable after the old
    /// instance exits, then cleans up ".update.exe" and ".bak" on the restarted instance.
    /// </summary>
    internal static class SelfUpdater
    {
        private const int WaitOldProcessMs = 15000;
        private const int SwapRetryAttempts = 50;
        private const int SwapRetryDelayMs = 200;
        private const int CleanupRetryAttempts = 24;
        private const int CleanupRetryDelayMs = 250;

        public static bool CanWriteDirectory(string exePath)
        {
            try
            {
                string full = Path.GetFullPath(exePath);
                string dir = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;

                string probe = Path.Combine(dir, ".screendict-write-" + Guid.NewGuid().ToString("N"));
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64, FileOptions.DeleteOnClose))
                {
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool StageUpdate(string targetExePath, byte[] bytes, out string stagedPath, out string error)
        {
            stagedPath = "";
            error = "";
            try
            {
                string fullTarget = Path.GetFullPath(targetExePath);
                stagedPath = UpdatePolicy.GetStagedPath(fullTarget);
                DeleteQuietly(stagedPath);

                using (var fs = new FileStream(stagedPath, FileMode.Create, FileAccess.Write,
                    FileShare.None, 81920, FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                return true;
            }
            catch (Exception ex)
            {
                DeleteQuietly(stagedPath);
                error = "写入更新临时文件失败：" + ex.Message;
                return false;
            }
        }

        public static bool LaunchApplyUpdate(string stagedExePath, int currentPid, string targetExePath,
            string startupDataDir, string currentVersionText, out string error)
        {
            error = "";
            try
            {
                string fullTarget = Path.GetFullPath(targetExePath);
                var sb = new StringBuilder();
                sb.Append("--apply-update ")
                  .Append(currentPid)
                  .Append(' ')
                  .Append(StartupPolicy.QuoteArg(fullTarget));

                if (!string.IsNullOrWhiteSpace(startupDataDir))
                    sb.Append(" --data-dir ").Append(StartupPolicy.QuoteArg(startupDataDir));
                if (!string.IsNullOrWhiteSpace(currentVersionText))
                    sb.Append(" --updated-from ").Append(StartupPolicy.QuoteArg(currentVersionText));

                var start = new ProcessStartInfo
                {
                    FileName = stagedExePath,
                    Arguments = sb.ToString(),
                    WorkingDirectory = Path.GetDirectoryName(fullTarget) ?? "",
                    UseShellExecute = false
                };
                Process.Start(start);
                return true;
            }
            catch (Exception ex)
            {
                error = "无法启动新版本更新程序（可能被安全软件拦截）：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Entry point for the staged ".update.exe" binary before acquiring the single-instance mutex.
        /// </summary>
        public static int RunApplyUpdate(AppOptions options)
        {
            string currentExe = "";
            string targetExe = options == null ? "" : (options.ApplyUpdateTarget ?? "");
            try { currentExe = Path.GetFullPath(Application.ExecutablePath); }
            catch (Exception) { return 2; }

            if (options == null || !UpdatePolicy.IsValidApplyTarget(currentExe, targetExe))
                return 2;

            string fullTarget = Path.GetFullPath(targetExe);
            WaitForOldProcess(options.ApplyUpdatePid, Path.GetFileNameWithoutExtension(fullTarget));

            string swapError;
            if (!TrySwapFiles(currentExe, fullTarget, out swapError, SwapRetryAttempts, SwapRetryDelayMs))
            {
                CrashLog.Write(options.DataDir, new IOException("self-update swap failed: " + swapError));
                // Best effort: restore the user's running app if the original executable is intact.
                if (File.Exists(fullTarget))
                    TryStartRestarted(fullTarget, options.StartupDataDir, false, null);
                try
                {
                    MessageBox.Show(
                        "自动更新替换文件失败：" + swapError + "\n已保留原版本。",
                        "ScreenDict 更新",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                catch (Exception) { }
                return 1;
            }

            if (!TryStartRestarted(fullTarget, options.StartupDataDir, true, options.UpdatedFromVersion))
            {
                CrashLog.Write(options.DataDir, new IOException("self-update failed to relaunch updated binary"));
                return 1;
            }

            return 0;
        }

        /// <summary>
        /// Moves targetExe -> targetExe.bak and copies stagedExe -> targetExe. Rolls back if copy fails.
        /// </summary>
        internal static bool TrySwapFiles(string stagedExe, string targetExe, out string error,
            int retryAttempts, int retryDelayMs)
        {
            error = "";
            string backupPath = UpdatePolicy.GetBackupPath(targetExe);
            bool movedToBackup = false;

            try
            {
                DeleteQuietly(backupPath);

                Exception lastMoveError = null;
                for (int attempt = 0; attempt < Math.Max(1, retryAttempts); attempt++)
                {
                    try
                    {
                        if (File.Exists(targetExe))
                        {
                            DeleteQuietly(backupPath);
                            File.Move(targetExe, backupPath);
                            movedToBackup = true;
                        }
                        lastMoveError = null;
                        break;
                    }
                    catch (IOException ex) { lastMoveError = ex; }
                    catch (UnauthorizedAccessException ex) { lastMoveError = ex; }

                    Thread.Sleep(retryDelayMs);
                }

                if (lastMoveError != null)
                {
                    error = lastMoveError.Message;
                    return false;
                }

                File.Copy(stagedExe, targetExe, true);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (movedToBackup && File.Exists(backupPath))
                {
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        try
                        {
                            DeleteQuietly(targetExe);
                            File.Move(backupPath, targetExe);
                            break;
                        }
                        catch (Exception) { Thread.Sleep(100); }
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Removes only the adjacent ".update.exe" and ".bak" files left by a completed update.
        /// Retries briefly while the exiting helper releases its image lock.
        /// </summary>
        public static void CleanupArtifactsAsync(string currentExePath)
        {
            string full;
            try { full = Path.GetFullPath(currentExePath); }
            catch (Exception) { return; }

            string staged = UpdatePolicy.GetStagedPath(full);
            string backup = UpdatePolicy.GetBackupPath(full);

            Task.Run(delegate
            {
                for (int attempt = 0; attempt < CleanupRetryAttempts; attempt++)
                {
                    bool stagedLeft = TryDeleteIfExists(staged);
                    bool backupLeft = TryDeleteIfExists(backup);
                    if (!stagedLeft && !backupLeft) return;
                    Thread.Sleep(CleanupRetryDelayMs);
                }
            });
        }

        public static void OpenReleasePage(string url)
        {
            string safe = UpdatePolicy.IsAllowedReleasePageUrl(url) ? url : UpdatePolicy.ReleasesPageUrl;
            try
            {
                Process.Start(new ProcessStartInfo(safe) { UseShellExecute = true });
            }
            catch (Exception) { }
        }

        public static void DeleteQuietly(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception) { }
        }

        private static bool TryDeleteIfExists(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                File.Delete(path);
                return false;
            }
            catch (Exception)
            {
                return File.Exists(path);
            }
        }

        private static void WaitForOldProcess(int pid, string expectedProcessName)
        {
            if (pid <= 0) return;
            try
            {
                using (Process old = Process.GetProcessById(pid))
                {
                    if (!string.IsNullOrEmpty(expectedProcessName) &&
                        !string.Equals(old.ProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
                        return;
                    if (!old.HasExited)
                        old.WaitForExit(WaitOldProcessMs);
                }
            }
            catch (ArgumentException) { /* already exited */ }
            catch (InvalidOperationException) { /* already exited */ }
            catch (Win32Exception) { /* fallback to file-lock retry loop */ }
        }

        private static bool TryStartRestarted(string targetExe, string startupDataDir,
            bool cleanupUpdate, string updatedFromVersion)
        {
            try
            {
                var sb = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(startupDataDir))
                    sb.Append("--data-dir ").Append(StartupPolicy.QuoteArg(startupDataDir));

                if (cleanupUpdate)
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append("--cleanup-update");
                }

                if (!string.IsNullOrWhiteSpace(updatedFromVersion))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append("--updated-from ").Append(StartupPolicy.QuoteArg(updatedFromVersion));
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = targetExe,
                    Arguments = sb.ToString(),
                    WorkingDirectory = Path.GetDirectoryName(targetExe) ?? "",
                    UseShellExecute = false
                });
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
