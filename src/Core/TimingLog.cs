using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ScreenDict.Core
{
    public sealed class TimingLog : IDisposable
    {
        private const long MaxBytes = 1000000;
        private const string TimeFormat = "o";
        private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(5);

        private readonly object _gate = new object();
        private readonly object _jsonGate = new object();
        private readonly object _writeGate = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly UTF8Encoding _utf8 = new UTF8Encoding(false);
        private readonly Queue<byte[]> _queue = new Queue<byte[]>();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly Thread _writer;

        private long _fileBytes;
        private long _queuedBytes;
        private bool _writing;
        private bool _stopping;
        private bool _disposed;

        public TimingLog()
            : this(DefaultPath())
        {
        }

        public TimingLog(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) throw new ArgumentException("filePath is required.", "filePath");
            FilePath = Path.GetFullPath(filePath);
            try
            {
                _fileBytes = File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0;
            }
            catch (Exception)
            {
                _fileBytes = 0;
            }

            _writer = new Thread(WriteLoop)
            {
                IsBackground = true,
                Name = "ScreenDict.TimingLog"
            };
            _writer.Start();
        }

        public string FilePath { get; private set; }

        private static string DefaultPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "screendict",
                "timing.jsonl");
        }

        /// <summary>
        /// Serializes the record and enqueues it for the background writer. Returns false when
        /// the record cannot be serialized or the log has been disposed.
        /// </summary>
        public bool Append(TimingRecord record)
        {
            if (record == null) return false;

            byte[] bytes;
            try
            {
                string line;
                lock (_jsonGate)
                {
                    line = _json.Serialize(ToLine(record)) + "\n";
                }
                bytes = _utf8.GetBytes(line);
            }
            catch (Exception)
            {
                return false;
            }

            bool crossRotation;
            lock (_gate)
            {
                if (_disposed) return false;
                _queue.Enqueue(bytes);
                _queuedBytes += bytes.Length;
                crossRotation = _fileBytes + _queuedBytes > MaxBytes;
                Monitor.PulseAll(_gate);
            }
            _signal.Set();

            // The rotation boundary stays observable on the calling thread: once the log is
            // over its size limit, the writer has already rotated it.
            if (crossRotation) Flush();
            return true;
        }

        /// <summary>
        /// Blocks until every queued record has been written and rotated as needed.
        /// </summary>
        public void Flush()
        {
            lock (_gate)
            {
                while (!_disposed && (_queue.Count > 0 || _writing))
                {
                    Monitor.Wait(_gate);
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _stopping = true;
                Monitor.PulseAll(_gate);
            }
            _signal.Set();

            if (Thread.CurrentThread != _writer)
            {
                try { _writer.Join(DisposeTimeout); }
                catch (ThreadStateException) { }
            }

            try { _signal.Dispose(); }
            catch (Exception) { }
        }

        public static double ElapsedMs(long startTimestamp, long endTimestamp)
        {
            if (endTimestamp <= startTimestamp) return 0;
            return (endTimestamp - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        }

        private void WriteLoop()
        {
            var batch = new List<byte[]>();
            while (true)
            {
                bool hasWork;
                lock (_gate)
                {
                    hasWork = _queue.Count > 0;
                    if (hasWork)
                    {
                        batch.Clear();
                        while (_queue.Count > 0) batch.Add(_queue.Dequeue());
                        _queuedBytes = 0;
                        _writing = true;
                    }
                    else
                    {
                        Monitor.PulseAll(_gate);
                        if (_stopping) return;
                    }
                }

                if (!hasWork)
                {
                    try { _signal.WaitOne(); }
                    catch (ObjectDisposedException) { return; }
                    continue;
                }

                WriteBatch(batch);

                lock (_gate)
                {
                    _writing = false;
                    Monitor.PulseAll(_gate);
                }
            }
        }

        private void WriteBatch(List<byte[]> batch)
        {
            lock (_writeGate)
            {
                try
                {
                    var directory = Path.GetDirectoryName(FilePath);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                    foreach (var bytes in batch)
                    {
                        try
                        {
                            if (File.Exists(FilePath) && new FileInfo(FilePath).Length + bytes.Length > MaxBytes)
                            {
                                Rotate();
                            }

                            using (var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read))
                            {
                                stream.Write(bytes, 0, bytes.Length);
                                stream.Flush(true);
                            }
                        }
                        catch (Exception)
                        {
                            // Telemetry must never take the app down; drop the line.
                        }
                    }
                }
                finally
                {
                    long length = 0;
                    try { length = File.Exists(FilePath) ? new FileInfo(FilePath).Length : 0; }
                    catch (Exception) { }
                    lock (_gate) { _fileBytes = length; }
                }
            }
        }

        private void Rotate()
        {
            var backup = FilePath + ".1";
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(FilePath, backup);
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
                { "error", record.Error.ToString() },
                { "stale", record.IsStale },
                { "retries", record.RetryCount }
            };
        }
    }
}