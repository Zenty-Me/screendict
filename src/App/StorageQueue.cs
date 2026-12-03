using System;
using System.Collections.Concurrent;
using System.Threading;

namespace ScreenDict.App
{
    /// <summary>
    /// Single-writer serial queue for vocab/settings persistence: one background thread
    /// executes the posted work items in order, so the store is never written concurrently.
    /// Completing the queue drains everything already posted before the thread exits.
    /// </summary>
    internal sealed class StorageQueue : IDisposable
    {
        private readonly BlockingCollection<Action> _queue =
            new BlockingCollection<Action>(new ConcurrentQueue<Action>());

        private readonly Thread _thread;
        private bool _disposed;

        public StorageQueue()
        {
            _thread = new Thread(Loop);
            _thread.IsBackground = true;
            _thread.Name = "ScreenDict.Storage";
            _thread.Start();
        }

        public void Post(Action work)
        {
            if (work == null || _disposed) return;
            try { _queue.Add(work); }
            catch (InvalidOperationException) { /* queue already completed */ }
        }

        private void Loop()
        {
            foreach (Action work in _queue.GetConsumingEnumerable())
            {
                try { work(); }
                catch (Exception ex) { CrashLog.Write(null, ex); }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _queue.CompleteAdding(); }
            catch (ObjectDisposedException) { }
            if (_thread.IsAlive) _thread.Join(5000);
        }
    }
}