using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using ScreenDict.Capture;
using ScreenDict.Ocr;

namespace ScreenDict.Bench
{
    /// <summary>One measured check. Status is PASS, FAIL or SKIP.</summary>
    public sealed class Check
    {
        public string Id = "";
        public string Status = "PASS";
        public string Detail = "";
        public double Ms;
    }

    /// <summary>Accumulated results of one subcommand plus its JSON/Markdown report.</summary>
    public sealed class BenchResult
    {
        public readonly string Command;
        public readonly DateTime StartedUtc = DateTime.UtcNow;
        public readonly List<Check> Checks = new List<Check>();
        public readonly Dictionary<string, object> Data =
            new Dictionary<string, object>(StringComparer.Ordinal);
        public readonly List<string[][]> Tables = new List<string[][]>();

        public BenchResult(string command)
        {
            Command = command;
        }

        public int PassCount { get { return CountOf("PASS"); } }
        public int FailCount { get { return CountOf("FAIL"); } }
        public int SkipCount { get { return CountOf("SKIP"); } }
        public int ExitCode { get { return FailCount > 0 ? 1 : 0; } }

        public Check Add(string id, string status, string detail, double ms = 0)
        {
            var check = new Check { Id = id, Status = status, Detail = detail ?? "", Ms = ms };
            Checks.Add(check);
            return check;
        }

        public void Pass(string id, string detail, double ms = 0) { Add(id, "PASS", detail, ms); }
        public void Fail(string id, string detail, double ms = 0) { Add(id, "FAIL", detail, ms); }
        public void Skip(string id, string detail) { Add(id, "SKIP", detail, 0); }

        public void Check(bool ok, string id, string passDetail, string failDetail, double ms = 0)
        {
            Add(id, ok ? "PASS" : "FAIL", ok ? passDetail : failDetail, ms);
        }

        /// <summary>Merges one result document into the JSON "data" object.</summary>
        public void AddData(IDictionary<string, object> values)
        {
            foreach (var pair in values) Data[pair.Key] = pair.Value;
        }

        /// <summary>Adds a markdown table under the summary; first row is the header.</summary>
        public void AddTable(params string[][] rows)
        {
            Tables.Add(rows);
        }

        private int CountOf(string status)
        {
            var count = 0;
            foreach (var check in Checks)
            {
                if (string.Equals(check.Status, status, StringComparison.Ordinal)) count++;
            }
            return count;
        }
    }

    public static class BenchJson
    {
        public static readonly JavaScriptSerializer Serializer =
            new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 200 };

        public static string Serialize(object value)
        {
            return Serializer.Serialize(value);
        }

        public static object Parse(string text)
        {
            return Serializer.DeserializeObject(text);
        }

        public static string Iso(DateTime value)
        {
            return value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        }
    }

    public static class ReportWriter
    {
        public static void Write(BenchResult result, string outDir, string name)
        {
            Directory.CreateDirectory(outDir);
            var jsonPath = Path.Combine(outDir, name + ".json");
            var mdPath = Path.Combine(outDir, name + ".md");

            File.WriteAllText(jsonPath, BuildJson(result), new UTF8Encoding(false));
            File.WriteAllText(mdPath, BuildMarkdown(result), new UTF8Encoding(false));

            Console.WriteLine("report: " + jsonPath + ", " + mdPath);
        }

        private static string BuildJson(BenchResult result)
        {
            var checks = new List<object>(result.Checks.Count);
            foreach (var check in result.Checks)
            {
                checks.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", check.Id },
                    { "status", check.Status },
                    { "detail", check.Detail },
                    { "ms", Math.Round(check.Ms, 3) }
                });
            }

            var root = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "command", result.Command },
                { "startedUtc", BenchJson.Iso(result.StartedUtc) },
                { "finishedUtc", BenchJson.Iso(DateTime.UtcNow) },
                { "host", MachineInfo.Collect() },
                { "checks", checks },
                { "summary", new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "pass", result.PassCount },
                        { "fail", result.FailCount },
                        { "skip", result.SkipCount },
                        { "exitCode", result.ExitCode }
                    }
                },
                { "data", result.Data },
                { "tables", result.Tables }
            };
            return BenchJson.Serialize(root);
        }

        private static string BuildMarkdown(BenchResult result)
        {
            var sb = new StringBuilder();
            sb.Append("# Bench: ").Append(result.Command).Append('\n').Append('\n');
            sb.Append("- started (UTC): ").Append(BenchJson.Iso(result.StartedUtc)).Append('\n');

            var host = MachineInfo.Collect();
            sb.Append("- host: ").Append(Str(host, "osVersion")).Append(" / build ")
              .Append(Str(host, "build")).Append(" / ")
              .Append(Str(host, "monitors")).Append(" monitor(s) / dpi ")
              .Append(Str(host, "processDpi")).Append('\n');
            sb.Append("- ocr languages: ").Append(Str(host, "ocrLanguages")).Append('\n');
            sb.Append("- result: ").Append(result.PassCount).Append(" PASS, ")
              .Append(result.FailCount).Append(" FAIL, ")
              .Append(result.SkipCount).Append(" SKIP\n\n");

            sb.Append("| check | status | detail | ms |\n");
            sb.Append("| --- | --- | --- | --- |\n");
            foreach (var check in result.Checks)
            {
                sb.Append("| ").Append(Escape(check.Id))
                  .Append(" | ").Append(check.Status)
                  .Append(" | ").Append(Escape(check.Detail))
                  .Append(" | ").Append(check.Ms > 0 ? check.Ms.ToString("F1", CultureInfo.InvariantCulture) : "")
                  .Append(" |\n");
            }

            foreach (var table in result.Tables)
            {
                if (table.Length == 0) continue;
                var columns = table[0].Length;
                sb.Append('\n');
                for (var r = 0; r < table.Length; r++)
                {
                    if (r == 1)
                    {
                        sb.Append('|');
                        for (var c = 0; c < columns; c++) sb.Append(" --- |");
                        sb.Append('\n');
                    }
                    sb.Append("| ").Append(string.Join(" | ", table[r])).Append(" |\n");
                }
            }
            return sb.ToString();
        }

        private static string Str(Dictionary<string, object> node, string key)
        {
            object value;
            if (!node.TryGetValue(key, out value) || value == null) return "";
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }

        private static string Escape(string text)
        {
            return (text ?? "").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
        }
    }

    public static class MachineInfo
    {
        public static Dictionary<string, object> Collect()
        {
            var info = new Dictionary<string, object>(StringComparer.Ordinal);
            info["osVersion"] = Environment.OSVersion.VersionString;
            info["build"] = ReadRegistry("CurrentBuild") + " / " + ReadRegistry("DisplayVersion");
            info["machine"] = Environment.MachineName;
            info["runtime"] = Environment.Version.ToString();
            info["processorCount"] = Environment.ProcessorCount;
            info["process64"] = Environment.Is64BitProcess;

            Rectangle virtualBounds = VirtualScreenCapture.GetVirtualScreenBounds();
            info["monitors"] = Screen.AllScreens.Length;
            info["virtualBounds"] = RectArray(virtualBounds);
            info["virtualWidth"] = virtualBounds.Width;
            info["virtualHeight"] = virtualBounds.Height;

            var screens = new List<object>();
            foreach (var screen in Screen.AllScreens)
            {
                screens.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "device", screen.DeviceName },
                    { "primary", screen.Primary },
                    { "bounds", RectArray(screen.Bounds) },
                    { "workingArea", RectArray(screen.WorkingArea) }
                });
            }
            info["screens"] = screens;

            var dpi = Native.GetDpiForSystem();
            info["processDpi"] = dpi;
            info["dpiScale"] = Math.Round(dpi / 96.0, 3);
            info["ocrLanguages"] = string.Join(",", ProbeOcrLanguages());
            return info;
        }

        public static string[] ProbeOcrLanguages()
        {
            try
            {
                var service = new WindowsOcrService();
                return service.AvailableLanguages;
            }
            catch (Exception)
            {
                return new string[0];
            }
        }

        public static int[] RectArray(Rectangle rect)
        {
            return new[] { rect.X, rect.Y, rect.Width, rect.Height };
        }

        private static string ReadRegistry(string name)
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (key == null) return "";
                    var value = key.GetValue(name);
                    return value == null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                }
            }
            catch (Exception)
            {
                return "";
            }
        }
    }

    public static class Stats
    {
        /// <summary>nearest-rank percentile: sorted[ceil(p * n) - 1]. Input must be ascending.</summary>
        public static double NearestRank(IList<double> sortedAscending, double p)
        {
            if (sortedAscending == null || sortedAscending.Count == 0) return 0;
            var index = (int)Math.Ceiling(p * sortedAscending.Count) - 1;
            if (index < 0) index = 0;
            if (index >= sortedAscending.Count) index = sortedAscending.Count - 1;
            return sortedAscending[index];
        }

        public static double[] Sorted(IEnumerable<double> values)
        {
            var list = new List<double>(values);
            list.Sort();
            return list.ToArray();
        }

        /// <summary>Returns p50/p95/max over the successful values.</summary>
        public static Dictionary<string, object> Percentiles(IEnumerable<double> values)
        {
            var sorted = Sorted(values);
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "n", sorted.Length },
                { "p50", Math.Round(NearestRank(sorted, 0.50), 3) },
                { "p95", Math.Round(NearestRank(sorted, 0.95), 3) },
                { "max", Math.Round(sorted.Length == 0 ? 0 : sorted[sorted.Length - 1], 3) }
            };
        }

        public static int Levenshtein(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b == null ? 0 : b.Length;
            if (string.IsNullOrEmpty(b)) return a.Length;

            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) previous[j] = j;

            for (var i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    var deletion = previous[j] + 1;
                    var insertion = current[j - 1] + 1;
                    var substitution = previous[j - 1] + cost;
                    current[j] = Math.Min(Math.Min(deletion, insertion), substitution);
                }
                var swap = previous;
                previous = current;
                current = swap;
            }
            return previous[b.Length];
        }
    }

    /// <summary>Normalized OCR-vs-truth matching used to separate real recognition from a lucky popup.</summary>
    public static class TextMatch
    {
        public static string Normalize(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            var pendingSpace = false;
            foreach (var ch in text)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    if (pendingSpace && sb.Length > 0) sb.Append(' ');
                    pendingSpace = false;
                    sb.Append(char.ToLowerInvariant(ch));
                }
                else
                {
                    pendingSpace = true;
                }
            }
            return sb.ToString();
        }

        /// <summary>Character error rate against max(len) so short words are not punished twice.</summary>
        public static double Cer(string truth, string ocr)
        {
            var a = Normalize(truth);
            var b = Normalize(ocr);
            if (a.Length == 0) return b.Length == 0 ? 0 : 1;
            return (double)Stats.Levenshtein(a, b) / Math.Max(a.Length, b.Length);
        }

        public static bool WordOk(string truth, string ocr)
        {
            var a = Normalize(truth);
            var b = Normalize(ocr);
            if (a.Length == 0 || b.Length == 0) return false;
            if (Cer(truth, ocr) <= 0.35) return true;
            return b == a || b.Contains(a) || a.Contains(b);
        }

        public static bool SentenceOk(string truth, string ocr)
        {
            return Normalize(truth).Length > 0 && Normalize(ocr).Length > 0 && Cer(truth, ocr) <= 0.35;
        }
    }

    /// <summary>Scratch directory under %TEMP%; never touches %APPDATA%\screendict.</summary>
    public sealed class TempWorkspace : IDisposable
    {
        private readonly List<string> _dirs = new List<string>();

        public string Create(string tag)
        {
            var path = Path.Combine(Path.GetTempPath(),
                "sd-bench-" + tag + "-" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(path);
            _dirs.Add(path);
            return path;
        }

        public void Dispose()
        {
            for (var i = _dirs.Count - 1; i >= 0; i--) DeleteQuietly(_dirs[i]);
            _dirs.Clear();
        }

        public static void DeleteQuietly(string path)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                    return;
                }
                catch (IOException)
                {
                    System.Threading.Thread.Sleep(120);
                }
                catch (UnauthorizedAccessException)
                {
                    System.Threading.Thread.Sleep(120);
                }
            }
        }
    }

    public static class Native
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern uint GetDpiForSystem();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>Lets the target process take the foreground despite the foreground lock.</summary>
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int dwProcessId);

        /// <summary>Raises a window above everything; SetWindowPos is not blocked by the foreground lock.</summary>
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    }

    public static class Log
    {
        public static void Line(string text)
        {
            Console.WriteLine(text);
        }

        public static void Summary(BenchResult result)
        {
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "summary: pass={0} fail={1} skip={2} exit={3}",
                result.PassCount, result.FailCount, result.SkipCount, result.ExitCode));
        }

        public static void CheckLine(Check check)
        {
            var ms = check.Ms > 0
                ? " (" + check.Ms.ToString("F1", CultureInfo.InvariantCulture) + " ms)"
                : "";
            Console.WriteLine(string.Format("{0,-4} {1}{2}{3}", check.Status, check.Id, ms,
                check.Detail.Length > 0 ? ": " + check.Detail : ""));
        }

        public static void Print(BenchResult result)
        {
            foreach (var check in result.Checks) CheckLine(check);
            Summary(result);
        }
    }

    public static class TimeIt
    {
        public static double Ms(Action action)
        {
            var sw = Stopwatch.StartNew();
            action();
            return sw.Elapsed.TotalMilliseconds;
        }
    }
}