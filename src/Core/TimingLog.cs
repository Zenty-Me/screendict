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

        private readonly object _gate = new object();
        private readonly object _jsonGate = new object();
        private readonly object _writeGate = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly UTF8Encoding _utf8 = new UTF8Encoding(false);
        private readonly Queue<byte[]> _queue = new Queue<byte[]>();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly Thread _writer;
        private readonly Func<Action, bool> _tryPost;

        private bool _writing;
        private bool _stopping;
        private bool _disposed;

        [ThreadStatic]
        private static bool _inPostedWrite;

        public TimingLog()
            : this(DefaultPath())
        {
        }

        public TimingLog(string filePath)
            : this(filePath, null)
        {
        }

        /// <summary>
        /// When tryPost is supplied every write is serialized on that single-writer queue and
        /// no private writer thread is started; the standalone constructor keeps its thread.
        /// </summary>
        public TimingLog(string filePath, Func<Action, bool> tryPost)
        {
            if (string.IsNullOrEmpty(filePath)) throw new ArgumentException("filePath is required.", "filePath");
            FilePath = Path.GetFullPath(filePath);
            _tryPost = tryPost;

            if (tryPost == null)
            {
                _writer = new Thread(WriteLoop)
                {
                    IsBackground = true,
                    Name = "ScreenDict.TimingLog"
                };
                _writer.Start();
            }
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
        /// Serializes the record and queues it for the writer. Returns false when the record
        /// cannot be serialized, the log has been disposed, or the queue rejected the write.
        /// </summary>
        public bool Append(TimingRecord record)
        {
            if (record == null) return false;
            if (_disposed) return false;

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

            var post = _tryPost;
            if (post != null)
            {
                try
                {
                    return post(delegate { WritePosted(bytes); });
                }
                catch (Exception)
                {
                    return false;
                }
            }

            lock (_gate)
            {
                if (_disposed) return false;
                _queue.Enqueue(bytes);
                Monitor.PulseAll(_gate);
            }
            try { _signal.Set(); }
            catch (ObjectDisposedException) { }
            return true;
        }

        /// <summary>
        /// Blocks until every record queued before this call has reached the file.
        /// </summary>
        public void Flush()
        {
            if (_tryPost != null)
            {
                FlushPosted();
                return;
            }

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
            try { _signal.Set(); }
            catch (ObjectDisposedException) { }

            if (_tryPost != null)
            {
                // Posted work belongs to the shared queue, which drains itself on dispose.
                try { _signal.Dispose(); }
                catch (Exception) { }
                return;
            }

            var writer = _writer;
            if (writer != null && !ReferenceEquals(Thread.CurrentThread, writer))
            {
                try { writer.Join(); }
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

        private void FlushPosted()
        {
            if (_inPostedWrite) return;

            var done = new ManualResetEventSlim(false);
            bool posted;
            try { posted = _tryPost(delegate { done.Set(); }); }
            catch (Exception) { posted = false; }

            if (posted)
            {
                try { done.Wait(); }
                catch (Exception) { }
            }
            done.Dispose();
        }

        private void WritePosted(byte[] bytes)
        {
            _inPostedWrite = true;
            try
            {
                WriteLines(new[] { bytes });
            }
            catch (Exception)
            {
                // Telemetry must never take the app down; drop the line.
            }
            finally
            {
                _inPostedWrite = false;
            }
        }

        private void WriteLoop()
        {
            var batch = new List<byte[]>();
            while (true)
            {
                try
                {
                    bool hasWork;
                    lock (_gate)
                    {
                        hasWork = _queue.Count > 0;
                        if (hasWork)
                        {
                            batch.Clear();
                            while (_queue.Count > 0) batch.Add(_queue.Dequeue());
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
                        catch (Exception) { return; }
                        continue;
                    }

                    WriteLines(batch);

                    lock (_gate)
                    {
                        _writing = false;
                        Monitor.PulseAll(_gate);
                    }
                }
                catch (Exception)
                {
                    try
                    {
                        lock (_gate)
                        {
                            _writing = false;
                            Monitor.PulseAll(_gate);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        private void WriteLines(IList<byte[]> lines)
        {
            lock (_writeGate)
            {
                try
                {
                    var directory = Path.GetDirectoryName(FilePath);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                }
                catch (Exception)
                {
                    // A missing directory is retried on the next line; never throw.
                }

                foreach (var bytes in lines)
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
        }

        private void Rotate()
        {
            try
            {
                var backup = FilePath + ".1";
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(FilePath, backup);
            }
            catch (Exception)
            {
                // Rotation failure only means the active file keeps growing.
            }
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