using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.App
{
    internal static class Program
    {
        private const string MutexName = "Local\\ScreenDict";

        [STAThread]
        private static int Main(string[] args)
        {
            // .NET Framework 4.8 quirk: without the opt-in, a WPF island (ElementHost /
            // HwndSource) keeps the DPI it was first created at instead of rescaling when the
            // window moves to a monitor with a different DPI. Set it before any UI exists.
            // mscorlib only; this must not load a presentation assembly.
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);

            AppOptions options = AppOptions.Parse(args);
            if (options.ApplyUpdate)
                return SelfUpdater.RunApplyUpdate(options);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += OnThreadException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainException;

            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew) return 0; // another instance already owns the tray

                EventWaitHandle ready = OpenEvent(options.ReadyEventName);
                EventWaitHandle exit = OpenEvent(options.ExitEventName);
                EventWaitHandle review = OpenEvent(options.ReviewEventName);
                TrayContext context = null;
                EventHandler onIdle = null;
                try
                {
                    context = new TrayContext(options);

                    TrayContext owner = context;
                    bool announced = false;
                    onIdle = delegate
                    {
                        if (announced) return;
                        announced = true;
                        owner.NotifyReady(ready);
                    };
                    Application.Idle += onIdle;
                    if (exit != null) context.WatchExit(exit);
                    if (review != null) context.WatchReview(review);
                    Application.Run(context);
                }
                catch (Exception ex)
                {
                    CrashLog.Write(options.DataDir, ex);
                }
                finally
                {
                    if (onIdle != null) Application.Idle -= onIdle;
                    if (context != null) context.Shutdown();
                    if (ready != null) ready.Dispose();
                    if (exit != null) exit.Dispose();
                    if (review != null) review.Dispose();
                    try { mutex.ReleaseMutex(); }
                    catch (ApplicationException) { /* not owned anymore */ }
                }
            }

            return 0;
        }

        private static EventWaitHandle OpenEvent(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try { return new EventWaitHandle(false, EventResetMode.ManualReset, name); }
            catch (Exception) { return null; }
        }

        private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
        {
            CrashLog.Write(null, e.Exception);
        }

        private static void OnDomainException(object sender, UnhandledExceptionEventArgs e)
        {
            CrashLog.Write(null, e.ExceptionObject as Exception);
        }
    }

    internal sealed class AppOptions
    {
        public string DataDir { get; private set; }

        /// <summary>
        /// Normalized non-default data directory for the startup command, or null when the
        /// default location applies. Kept separate from <see cref="DataDir"/> because the
        /// startup entry must not bake in the implicit default.
        /// </summary>
        public string StartupDataDir { get; private set; }

        public string ReadyEventName { get; private set; }
        public string ExitEventName { get; private set; }
        public string ReviewEventName { get; private set; }
        public bool ApplyUpdate { get; private set; }
        public int ApplyUpdatePid { get; private set; }
        public string ApplyUpdateTarget { get; private set; }
        public bool CleanupUpdate { get; private set; }
        public string UpdatedFromVersion { get; private set; }

        public static AppOptions Parse(string[] args)
        {
            string defaultDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "screendict");
            var options = new AppOptions { DataDir = defaultDataDir };
            string explicitDataDir = null;

            for (int i = 0; args != null && i < args.Length; i++)
            {
                string arg = args[i] ?? "";
                switch (arg.ToLowerInvariant())
                {
                    case "--data-dir":
                        string dir = NextValue(args, ref i);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            options.DataDir = dir;
                            explicitDataDir = dir;
                        }
                        break;
                    case "--ready-event":
                        options.ReadyEventName = NextValue(args, ref i);
                        break;
                    case "--exit-event":
                        options.ExitEventName = NextValue(args, ref i);
                        break;
                    case "--review-event":
                        options.ReviewEventName = NextValue(args, ref i);
                        break;
                    case "--apply-update":
                        string pidText = NextValue(args, ref i);
                        string targetPath = NextValue(args, ref i);
                        int pid;
                        if (int.TryParse(pidText, out pid) && pid > 0 && !string.IsNullOrEmpty(targetPath))
                        {
                            options.ApplyUpdate = true;
                            options.ApplyUpdatePid = pid;
                            options.ApplyUpdateTarget = targetPath;
                        }
                        break;
                    case "--cleanup-update":
                        options.CleanupUpdate = true;
                        break;
                    case "--updated-from":
                        options.UpdatedFromVersion = NextValue(args, ref i);
                        break;
                }
            }

            try { options.DataDir = Path.GetFullPath(options.DataDir); }
            catch (Exception) { /* keep the raw value */ }

            options.StartupDataDir =
                StartupPolicy.ResolveStartupDataDir(explicitDataDir, defaultDataDir);
            return options;
        }

        private static string NextValue(string[] args, ref int index)
        {
            if (index + 1 >= args.Length) return null;
            return args[++index];
        }
    }

    internal static class CrashLog
    {
        private const long MaxBytes = 200000;

        public static void Write(string dataDir, Exception ex)
        {
            if (ex == null) return;
            try
            {
                string dir = dataDir;
                if (string.IsNullOrEmpty(dir))
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "screendict");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "crash.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxBytes) return;
                File.AppendAllText(path, DateTime.UtcNow.ToString("o") + " " + ex + Environment.NewLine);
            }
            catch (Exception)
            {
                // logging must never take the app down
            }
        }
    }
}