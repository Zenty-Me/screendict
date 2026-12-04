using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ScreenDict.Bench
{
    /// <summary>Minimal "--key value" parser. Every known key is declared per subcommand.</summary>
    public sealed class Args
    {
        private readonly Dictionary<string, string> _values =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _switches =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public string Error = "";

        public static Args Parse(string[] argv, int start, string[] valueKeys, string[] switchKeys)
        {
            var args = new Args();
            for (var i = start; i < argv.Length; i++)
            {
                var token = argv[i];
                if (!token.StartsWith("--", StringComparison.Ordinal))
                {
                    args.Error = "unexpected argument: " + token;
                    return args;
                }

                var key = token.Substring(2);
                string inlineValue = null;
                var eq = key.IndexOf('=');
                if (eq >= 0)
                {
                    inlineValue = key.Substring(eq + 1);
                    key = key.Substring(0, eq);
                }

                if (Array.IndexOf(switchKeys, key) >= 0)
                {
                    if (inlineValue != null && inlineValue.Length > 0)
                    {
                        args.Error = "switch --" + key + " does not take a value";
                        return args;
                    }
                    args._switches.Add(key);
                    continue;
                }

                if (Array.IndexOf(valueKeys, key) < 0)
                {
                    args.Error = "unknown option: --" + key;
                    return args;
                }

                var value = inlineValue;
                if (value == null)
                {
                    if (i + 1 >= argv.Length)
                    {
                        args.Error = "missing value for --" + key;
                        return args;
                    }
                    value = argv[++i];
                }
                args._values[key] = value;
            }
            return args;
        }

        public string Get(string key, string fallback)
        {
            string value;
            return _values.TryGetValue(key, out value) ? value : fallback;
        }

        public bool Has(string key)
        {
            return _values.ContainsKey(key);
        }

        public bool Switch(string key)
        {
            return _switches.Contains(key);
        }

        public int GetInt(string key, int fallback)
        {
            string value;
            if (!_values.TryGetValue(key, out value)) return fallback;
            int parsed;
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                ? parsed
                : fallback;
        }

        /// <summary>Comma list, trimmed and de-duplicated case-insensitively, order kept.</summary>
        public string[] GetList(string key, string[] fallback)
        {
            string value;
            if (!_values.TryGetValue(key, out value) || value.Trim().Length == 0) return fallback;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            foreach (var part in value.Split(','))
            {
                var item = part.Trim();
                if (item.Length == 0 || !seen.Add(item)) continue;
                result.Add(item);
            }
            return result.Count > 0 ? result.ToArray() : fallback;
        }

        public string[] GetIntList(string key, int[] fallback)
        {
            string value;
            if (!_values.TryGetValue(key, out value) || value.Trim().Length == 0)
            {
                var defaults = new string[fallback.Length];
                for (var i = 0; i < fallback.Length; i++)
                    defaults[i] = fallback[i].ToString(CultureInfo.InvariantCulture);
                return defaults;
            }
            return value.Split(',');
        }

        public bool GetBool(string key, bool fallback)
        {
            string value;
            if (!_values.TryGetValue(key, out value)) return fallback;
            if (string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        public string GetNetwork()
        {
            var value = Get("network", "auto").Trim().ToLowerInvariant();
            if (value != "auto" && value != "off" && value != "on")
            {
                Error = "--network must be auto, off or on";
                return "auto";
            }
            return value;
        }
    }

    public static class Program
    {
        private const string UsageText =
@"Bench - ScreenDict measurement tool

  Bench baseline --corpus <manifest.json> [--languages en-US,zh-Hans-CN] [--scales 1,2] --out <dir>
  Bench providers [--network auto|off|on] [--endpoints jsonapi,suggest,dictvoice,webtranslate] --out <dir>
  Bench pipeline [--corpus <manifest.json>] [--words 20] [--sentences 20] [--cache off|on]
                 [--scale 2.0] [--network auto|off|on] --out <dir>
  Bench startup (--probe | --app <exe>) [--runs 10] --out <dir>
  Bench offline [--corpus <manifest.json>] --out <dir>
  Bench fallback [--network off|on] [--corpus <manifest.json>] [--words 20] [--sentences 20]
                 [--faults network,timeout,rate_limited,server_error] [--fault-rate 0.3]
                 [--repeat 2] --out <dir>
  Bench e2e --app <exe> [--corpus <manifest.json>] [--words 20] [--sentences 20]
            [--cache off] [--network auto|off|on] --out <dir>
  Bench workflow --app <exe> [--network auto|off|on] --out <dir>

Exit codes: 0 = no FAIL, 1 = at least one FAIL, 2 = usage error.
";

        [STAThread]
        public static int Main(string[] argv)
        {
            try
            {
                try { Console.OutputEncoding = System.Text.Encoding.UTF8; }
                catch (Exception) { }
                Application_EnableVisualStyles();
                return Run(argv);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FATAL: " + ex);
                return 1;
            }
        }

        private static void Application_EnableVisualStyles()
        {
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
        }

        private static int Run(string[] argv)
        {
            if (argv.Length == 0 || argv[0] == "--help" || argv[0] == "-h" || argv[0] == "help")
            {
                Console.Write(UsageText);
                return argv.Length == 0 ? 2 : 0;
            }

            if (argv[0] == "--probe-child")
                return StartupCommand.RunProbeChild(argv.Length > 1 ? argv[1] : "");

            var command = argv[0];
            switch (command)
            {
                case "baseline": return BaselineCommand.Run(argv);
                case "providers": return ProvidersCommand.Run(argv);
                case "pipeline": return PipelineCommand.Run(argv);
                case "startup": return StartupCommand.Run(argv);
                case "offline": return OfflineCommand.Run(argv);
                case "fallback": return FallbackCommand.Run(argv);
                case "e2e": return AppCommand.RunE2E(argv);
                case "workflow": return AppCommand.RunWorkflow(argv);
                default:
                    Console.Error.WriteLine("unknown command: " + command);
                    Console.Write(UsageText);
                    return 2;
            }
        }

        public static string OutDir(Args args)
        {
            var outDir = args.Get("out", "");
            if (outDir.Length == 0)
            {
                outDir = Path.Combine(Path.GetTempPath(), "screendict-bench-out",
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            }
            Directory.CreateDirectory(outDir);
            return Path.GetFullPath(outDir);
        }

        public static int Fail(string command, string message)
        {
            Console.Error.WriteLine("ERROR: " + message);
            Console.Error.WriteLine("run 'Bench --help' for usage");
            return 2;
        }

        public static int Finish(BenchResult result, string outDir, string name)
        {
            Log.Print(result);
            ReportWriter.Write(result, outDir, name);
            return result.ExitCode;
        }
    }
}