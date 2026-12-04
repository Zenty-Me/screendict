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
        private uint _deviceId;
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
                    _deviceId = NativeMethods.MciGetDeviceId(alias);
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

        /// <summary>
        /// Handles MM_MCINOTIFY. A late notification of a superseded alias must never close the
        /// alias that plays now. The device ID cannot tell them apart: every alias of the shared
        /// MPEGVideo device reports the same ID. The status narrows it down: replacing an alias
        /// posts ABORTED for it at the moment the next one starts, while only a real end reports
        /// SUCCESSFUL. A SUCCESSFUL of the old alias can still sit in the queue and arrive after
        /// the next Play(), so the alias that plays now is asked for its mode first.
        /// </summary>
        public void HandleNotify(int status, int deviceId)
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (_alias == null || _deviceId == 0) return;
                if (unchecked((uint)deviceId) != _deviceId) return;
                if (status != NotifySuccessful) return;
                string mode = Query("status " + _alias + " mode");
                if (string.Equals(mode, "playing", StringComparison.OrdinalIgnoreCase)) return;
                if (string.Equals(mode, "seeking", StringComparison.OrdinalIgnoreCase)) return;
                CloseCore();
            }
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
            _deviceId = 0;
            if (_alias == null) return;
            string alias = _alias;
            _alias = null;
            try { Send("close " + alias, IntPtr.Zero); }
            catch (Exception) { }
        }

        private const int NotifySuccessful = 1;

        private static int Send(string command, IntPtr callbackWindow)
        {
            return NativeMethods.MciSendString(command, null, 0, callbackWindow);
        }

        private static string Query(string command)
        {
            StringBuilder sb = new StringBuilder(64);
            if (NativeMethods.MciSendString(command, sb, sb.Capacity, IntPtr.Zero) != 0) return null;
            return sb.ToString().Trim();
        }

        private static class NativeMethods
        {
            // winmm exports the ANSI/Unicode names explicitly: only mciSendStringW exists.
            [DllImport("winmm.dll", EntryPoint = "mciSendStringW", CharSet = CharSet.Unicode)]
            public static extern int MciSendString(string command, StringBuilder returnValue, int returnLength, IntPtr callbackWindow);

            [DllImport("winmm.dll", EntryPoint = "mciGetDeviceIDW", CharSet = CharSet.Unicode)]
            public static extern uint MciGetDeviceId(string device);
        }
    }
}