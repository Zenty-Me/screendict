using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace ScreenDict.Bench
{
    /// <summary>startup: cold-start probe of this exe, or ready-event startup of a target app.</summary>
    public static class StartupCommand
    {
        private const int ModAlt = 0x0001;
        private const int ModControl = 0x0002;
        private const int ModNoRepeat = 0x4000;
        private const int VkD = 0x44;
        private const int ErrorHotkeyAlreadyRegistered = 1409;

        public static int Run(string[] argv)
        {
            var args = Args.Parse(argv, 1, new[] { "app", "runs", "out", "probe-child" }, new[] { "probe" });
            if (args.Error.Length > 0) return Program.Fail("startup", args.Error);

            var childEvent = args.Get("probe-child", "");
            if (childEvent.Length > 0) return RunProbeChild(childEvent);

            var probe = args.Switch("probe");
            var app = args.Get("app", "");
            if (probe == (app.Length > 0)) return Program.Fail("startup", "use exactly one of --probe or --app <exe>");

            var runs = args.GetInt("runs", 10);
            if (runs < 1 || runs > 100) return Program.Fail("startup", "--runs must be between 1 and 100");
            if (app.Length > 0 && !File.Exists(app)) return Program.Fail("startup", "app not found: " + app);

            var outDir = Program.OutDir(args);
            var result = new BenchResult("startup");
            result.AddData(new Dictionary<string, object>
            {
                { "mode", probe ? "probe" : "app" },
                { "target", probe ? Assembly.GetEntryAssembly().Location : app },
                { "runs", runs },
                { "host", MachineInfo.Collect() }
            });

            var times = new List<double>();
            if (probe) RunProbe(result, runs, times);
            else RunApp(result, app, runs, times);

            if (times.Count > 0)
            {
                var sorted = Stats.Sorted(times);
                var p50 = Stats.NearestRank(sorted, 0.50);
                var max = sorted[sorted.Length - 1];
                result.AddData(new Dictionary<string, object>
                {
                    { "times", times },
                    { "p50", Math.Round(p50, 3) },
                    { "max", Math.Round(max, 3) }
                });
                var rows = new List<string[]> { new[] { "run", "startupMs" } };
                for (var i = 0; i < times.Count; i++)
                    rows.Add(new[] { (i + 1).ToString(CultureInfo.InvariantCulture), times[i].ToString("0.0", CultureInfo.InvariantCulture) });
                result.AddTable(rows.ToArray());

                if (probe)
                {
                    result.Pass("startup/probe/summary",
                        string.Format(CultureInfo.InvariantCulture, "runs={0} p50={1:0.0}ms max={2:0.0}ms", times.Count, p50, max));
                }
                else
                {
                    var over = 0;
                    foreach (var time in times) if (time > 300.0) over++;
                    result.Check(over == 0, "startup/app/summary",
                        string.Format(CultureInfo.InvariantCulture, "all {0} runs <= 300ms (p50={1:0.0}ms max={2:0.0}ms)", times.Count, p50, max),
                        string.Format(CultureInfo.InvariantCulture, "{0}/{1} runs > 300ms (p50={2:0.0}ms max={3:0.0}ms)", over, times.Count, p50, max));
                }
            }

            ProbeCandidateHotkey(result);
            return Program.Finish(result, outDir, "startup");
        }

        // ---- child: tray icon + temp hotkey + ready event on first idle -------------------------

        public static int RunProbeChild(string eventName)
        {
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                var hotkeyRegistered = RegisterHotKey(IntPtr.Zero, 0xBEEF, ModControl | ModAlt | ModNoRepeat, VkD);

                using (var icon = new NotifyIcon())
                {
                    icon.Icon = SystemIcons.Application;
                    icon.Text = "ScreenDict Bench Probe";
                    icon.Visible = true;

                    var fired = false;
                    EventHandler onIdle = delegate
                    {
                        if (fired) return;
                        fired = true;
                        try
                        {
                            ready.Set();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                        Application.ExitThread();
                    };
                    Application.Idle += onIdle;
                    try
                    {
                        Application.Run();
                    }
                    finally
                    {
                        Application.Idle -= onIdle;
                        icon.Visible = false;
                    }
                }

                if (hotkeyRegistered) UnregisterHotKey(IntPtr.Zero, 0xBEEF);
            }
            return 0;
        }

        // ---- parent ---------------------------------------------------------------------------

        private static void RunProbe(BenchResult result, int runs, List<double> times)
        {
            var exe = Assembly.GetEntryAssembly().Location;
            for (var i = 1; i <= runs; i++)
            {
                var id = "startup/probe/run" + i.ToString(CultureInfo.InvariantCulture);
                var name = "screendict-bench-" + Guid.NewGuid().ToString("N");
                using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name))
                {
                    var watch = Stopwatch.StartNew();
                    Process process = null;
                    try
                    {
                        var startInfo = new ProcessStartInfo(exe, "--probe-child " + name)
                        {
                            UseShellExecute = false,
                            WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
                        };
                        process = Process.Start(startInfo);
                        var signaled = ready.WaitOne(30000);
                        watch.Stop();
                        if (!signaled)
                        {
                            result.Fail(id, "ready event not set within 30000ms");
                            Kill(process);
                            continue;
                        }
                        times.Add(watch.Elapsed.TotalMilliseconds);
                        result.Pass(id, watch.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + "ms",
                            watch.Elapsed.TotalMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        watch.Stop();
                        result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                    }
                    finally
                    {
                        WaitOrKill(process, 10000);
                    }
                }
            }
        }

        private static void RunApp(BenchResult result, string app, int runs, List<double> times)
        {
            for (var i = 1; i <= runs; i++)
            {
                var id = "startup/app/run" + i.ToString(CultureInfo.InvariantCulture);
                var suffix = Guid.NewGuid().ToString("N");
                var readyName = "screendict-ready-" + suffix;
                var exitName = "screendict-exit-" + suffix;
                var dataDir = Path.Combine(Path.GetTempPath(), "sd-bench-startup-" + suffix);
                Directory.CreateDirectory(dataDir);

                using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName))
                using (var exit = new EventWaitHandle(false, EventResetMode.ManualReset, exitName))
                {
                    Process process = null;
                    var watch = new Stopwatch();
                    try
                    {
                        var startInfo = new ProcessStartInfo(app,
                            "--data-dir \"" + dataDir + "\" --ready-event " + readyName + " --exit-event " + exitName)
                        {
                            UseShellExecute = false,
                            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(app)) ?? ""
                        };
                        watch.Start();
                        process = Process.Start(startInfo);
                        var signaled = ready.WaitOne(30000);
                        watch.Stop();
                        if (!signaled)
                        {
                            result.Fail(id, "ready event not set within 30000ms");
                            Kill(process);
                            continue;
                        }
                        times.Add(watch.Elapsed.TotalMilliseconds);
                        result.Pass(id, watch.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + "ms",
                            watch.Elapsed.TotalMilliseconds);
                    }
                    catch (Exception ex)
                    {
                        watch.Stop();
                        result.Fail(id, ex.GetType().Name + ": " + ex.Message);
                    }
                    finally
                    {
                        try
                        {
                            exit.Set();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                        WaitOrKill(process, 10000);
                        TempWorkspace.DeleteQuietly(dataDir);
                    }
                }
            }
        }

        private static void ProbeCandidateHotkey(BenchResult result)
        {
            var id = 0xBEF0;
            var ok = RegisterHotKey(IntPtr.Zero, id, ModControl | ModAlt | ModNoRepeat, VkD);
            if (ok)
            {
                UnregisterHotKey(IntPtr.Zero, id);
                result.Pass("startup/hotkey_ctrl_alt_d", "free (registered and released)");
                return;
            }

            var code = Marshal.GetLastWin32Error();
            if (code == ErrorHotkeyAlreadyRegistered)
                result.Fail("startup/hotkey_ctrl_alt_d", "busy: ERROR_HOTKEY_ALREADY_REGISTERED (1409)");
            else
                result.Fail("startup/hotkey_ctrl_alt_d", "RegisterHotKey failed with win32 error " + code);
        }

        private static void WaitOrKill(Process process, int timeoutMs)
        {
            if (process == null) return;
            try
            {
                if (!process.WaitForExit(timeoutMs)) Kill(process);
            }
            catch (Exception)
            {
            }
            finally
            {
                try
                {
                    process.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }

        private static void Kill(Process process)
        {
            if (process == null) return;
            try
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit(3000);
            }
            catch (Exception)
            {
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}