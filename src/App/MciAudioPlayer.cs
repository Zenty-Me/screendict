using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenDict.App
{
    /// <summary>
    /// Plays MP3 pronunciation through MCI. Never throws: every failure path returns false.
    /// One alias at a time; a new word closes the previous alias so file handles are released.
    /// </summary>
    internal sealed class MciAudioPlayer : IDisposable
    {
        private readonly object _gate = new object();
        private readonly IntPtr _notifyWindow;
        private string _alias;
        private int _sequence;
        private bool _disposed;

        public MciAudioPlayer(IntPtr notifyWindow)
        {
            _notifyWindow = notifyWindow;
        }

        public bool Play(string path)
        {
            lock (_gate)
            {
                CloseCore();
                if (_disposed || string.IsNullOrEmpty(path) || _notifyWindow == IntPtr.Zero) return false;

                string alias = "sda" + (++_sequence).ToString(CultureInfo.InvariantCulture);
                try
                {
                    if (Send("open \"" + path + "\" type mpegvideo alias " + alias, IntPtr.Zero) != 0) return false;
                    _alias = alias;
                    if (Send("play " + alias + " notify", _notifyWindow) != 0)
                    {
                        CloseCore();
                        return false;
                    }
                    return true;
                }
                catch (Exception)
                {
                    CloseCore();
                    return false;
                }
            }
        }

        /// <summary>Closes the current alias; safe to call when nothing is playing.</summary>
        public void Close()
        {
            lock (_gate) CloseCore();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                CloseCore();
                _disposed = true;
            }
        }

        private void CloseCore()
        {
            if (_alias == null) return;
            string alias = _alias;
            _alias = null;
            try { Send("close " + alias, IntPtr.Zero); }
            catch (Exception) { }
        }

        private static int Send(string command, IntPtr callbackWindow)
        {
            return NativeMethods.MciSendString(command, null, 0, callbackWindow);
        }

        private static class NativeMethods
        {
            [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
            public static extern int MciSendString(string command, StringBuilder returnValue, int returnLength, IntPtr callbackWindow);
        }
    }
}