using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using System.Windows.Interop;

namespace ScreenDict.UI.Popup
{
    /// <summary>Win32 chrome shared by the passive popup hosts.</summary>
    internal static class WpfChrome
    {
        private const int WM_SETFOCUS = 0x0007;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        /// <summary>
        /// ElementHost owned by the Form. With <paramref name="noActivate"/> the host window
        /// and the child WPF window both answer WM_MOUSEACTIVATE with MA_NOACTIVATE and never
        /// take keyboard focus, so the source window stays foreground.
        /// </summary>
        internal static System.Windows.Forms.Control CreateHost(FrameworkElement root, bool noActivate)
        {
            if (root == null) throw new ArgumentNullException("root");

            var host = new WpfHost(root, noActivate);
            host.Dock = DockStyle.Fill;
            host.Child = root;
            return host;
        }

        /// <summary>Requests DWM rounded corners (Win11 22000+); false on Win10 or any failure.</summary>
        internal static bool TryApplyCorners(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                int preference = DWMWCP_ROUND;
                return DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int)) == 0;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        [DllImport("dwmapi.dll", ExactSpelling = true, PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private sealed class WpfHost : ElementHost
        {
            private readonly bool _noActivate;
            private readonly FrameworkElement _root;
            private readonly HwndSourceHook _hook;
            private HwndSource _source;

            internal WpfHost(FrameworkElement root, bool noActivate)
            {
                _root = root;
                _noActivate = noActivate;
                _hook = OnChildMessage;
                _root.Loaded += OnRootLoaded;
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                SyncSourceHook();
            }

            protected override void WndProc(ref Message m)
            {
                if (_noActivate && m.Msg == WM_MOUSEACTIVATE)
                {
                    m.Result = (IntPtr)MA_NOACTIVATE;
                    return;
                }
                base.WndProc(ref m);
            }

            private void OnRootLoaded(object sender, RoutedEventArgs e)
            {
                SyncSourceHook();
            }

            /// <summary>ElementHost puts the WPF tree in its own child HWND; hook that one too.</summary>
            private void SyncSourceHook()
            {
                if (!_noActivate) return;

                var source = HwndSource.FromVisual(_root) as HwndSource;
                if (source == null || ReferenceEquals(source, _source)) return;

                if (_source != null) _source.RemoveHook(_hook);
                _source = source;
                _source.AddHook(_hook);
            }

            private IntPtr OnChildMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
            {
                if (!_noActivate) return IntPtr.Zero;

                switch (msg)
                {
                    case WM_MOUSEACTIVATE:
                        handled = true;
                        return (IntPtr)MA_NOACTIVATE;
                    case WM_SETFOCUS:
                        // The passive window never owns the keyboard; the source window keeps it.
                        handled = true;
                        return IntPtr.Zero;
                    default:
                        return IntPtr.Zero;
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    if (_source != null)
                    {
                        _source.RemoveHook(_hook);
                        _source = null;
                    }
                    _root.Loaded -= OnRootLoaded;
                    Child = null;
                }
                base.Dispose(disposing);
            }
        }
    }
}