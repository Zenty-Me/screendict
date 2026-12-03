using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace ScreenDict.Core
{
    public sealed class TimingLog
    {
        private const long MaxBytes = 1000000;
        private const string TimeFormat = "o";

        private readonly object _gate = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly UTF8Encoding _utf8 = new UTF8Encoding(false);

        public TimingLog()
            : this(DefaultPath())
        {
        }

        public TimingLog(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) throw new ArgumentException("filePath is required.", "filePath");
            FilePath = Path.GetFullPath(filePath);
        }

        public string FilePath { get; private set; }

        private static string DefaultPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "screendict",
                "timing.jsonl");
        }

        public bool Append(TimingRecord record)
        {
            if (record == null) return false;

            lock (_gate)
            {
                try
                {
                    var line = _json.Serialize(ToLine(record)) + "\n";
                    var bytes = _utf8.GetBytes(line);

                    var directory = Path.GetDirectoryName(FilePath);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length + bytes.Length > MaxBytes)
                    {
                        var backup = FilePath + ".1";
                        if (File.Exists(backup)) File.Delete(backup);
                        File.Move(FilePath, backup);
                    }

                    using (var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public static double ElapsedMs(long startTimestamp, long endTimestamp)
        {
            if (endTimestamp <= startTimestamp) return 0;
            return (endTimestamp - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        }

        private static Dictionary<string, object> ToLine(TimingRecord record)
        {
            var ts = record.Ts == default(DateTime) ? DateTime.UtcNow : record.Ts;
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "ts", ts.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture) },
                { "kind", record.Kind ?? "" },
                { "text", record.Text ?? "" },
                { "capture", record.Capture },
                { "ocr", record.Ocr },
                { "net", record.Net },
                { "decode", record.Decode },
                { "render", record.Render },
                { "total", record.Total },
                { "chars", record.Chars },
                { "ok", record.Ok },
                { "source", record.Source ?? "" },
                { "error", record.Error.ToString() }
            };
        }
    }
}