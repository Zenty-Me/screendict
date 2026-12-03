using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScreenDict.Capture
{
    /// <summary>
    /// One frozen virtual-desktop frame in physical pixels plus capture timing.
    /// </summary>
    public sealed class ScreenFrame : IDisposable
    {
        private Bitmap _bitmap;

        internal ScreenFrame(Bitmap bitmap, Rectangle virtualBounds, double captureMs)
        {
            _bitmap = bitmap;
            VirtualBounds = virtualBounds;
            CaptureMs = captureMs;
        }

        public Bitmap Bitmap { get { return _bitmap; } }

        /// <summary>Physical-pixel virtual desktop rectangle; X/Y may be negative.</summary>
        public Rectangle VirtualBounds { get; private set; }

        /// <summary>Wall-clock time spent inside CaptureVirtualScreen, in milliseconds.</summary>
        public double CaptureMs { get; private set; }

        public void Dispose()
        {
            Bitmap bmp = _bitmap;
            _bitmap = null;
            if (bmp != null) bmp.Dispose();
        }
    }

    public static class VirtualScreenCapture
    {
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;
        private const int SM_CMONITORS = 80;

        private const int MONITOR_DEFAULTTONEAREST = 2;

        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int DWMWA_CLOAKED = 14;

        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public int dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, int dwFlags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
        private static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;

            public POINT(int x, int y)
            {
                X = x;
                Y = y;
            }
        }

        /// <summary>Physical-pixel virtual desktop bounds (PerMonitorV2 aware, negative origins supported).</summary>
        public static Rectangle GetVirtualScreenBounds()
        {
            return new Rectangle(
                GetSystemMetrics(SM_XVIRTUALSCREEN),
                GetSystemMetrics(SM_YVIRTUALSCREEN),
                GetSystemMetrics(SM_CXVIRTUALSCREEN),
                GetSystemMetrics(SM_CYVIRTUALSCREEN));
        }

        public static int GetMonitorCount()
        {
            return GetSystemMetrics(SM_CMONITORS);
        }

        /// <summary>Single CopyFromScreen of the whole virtual desktop, frozen into one 32bpp bitmap.</summary>
        public static ScreenFrame CaptureVirtualScreen()
        {
            Rectangle bounds = GetVirtualScreenBounds();
            Stopwatch sw = Stopwatch.StartNew();

            Bitmap bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                }
            }
            catch
            {
                bmp.Dispose();
                throw;
            }

            sw.Stop();
            return new ScreenFrame(bmp, bounds, sw.Elapsed.TotalMilliseconds);
        }

        /// <summary>
        /// Crops a physical-pixel rectangle out of the frame. Returns null when it does not
        /// intersect the virtual desktop. Never mutates <paramref name="frame"/>.
        /// </summary>
        public static Bitmap CropPhysical(ScreenFrame frame, Rectangle physicalRect)
        {
            if (frame == null) return null;

            Rectangle bmpBounds = new Rectangle(Point.Empty, frame.Bitmap.Size);
            Rectangle visible = Rectangle.Intersect(frame.VirtualBounds, physicalRect);
            if (visible.Width <= 0 || visible.Height <= 0) return null;

            Rectangle local = new Rectangle(
                visible.X - frame.VirtualBounds.X,
                visible.Y - frame.VirtualBounds.Y,
                visible.Width,
                visible.Height);
            local = Rectangle.Intersect(local, bmpBounds); // Guard a frame whose bitmap is smaller than its bounds.
            if (local.Width <= 0 || local.Height <= 0) return null;

            return frame.Bitmap.Clone(local, PixelFormat.Format32bppPArgb);
        }

        public static Rectangle NormalizeRect(Point a, Point b)
        {
            return Rectangle.FromLTRB(
                Math.Min(a.X, b.X),
                Math.Min(a.Y, b.Y),
                Math.Max(a.X, b.X),
                Math.Max(a.Y, b.Y));
        }

        /// <summary>
        /// Visible bounds of the topmost source window under a physical point, clipped to the
        /// virtual desktop. Rectangle.Empty when nothing matches.
        /// </summary>
        public static Rectangle GetWindowRectAtPoint(Point physicalPoint, IntPtr excludeWindowHandle)
        {
            Rectangle virtualBounds = GetVirtualScreenBounds();
            uint ownPid = (uint)Process.GetCurrentProcess().Id;
            List<IntPtr> handles = new List<IntPtr>();

            EnumWindowsProc callback = delegate(IntPtr hWnd, IntPtr lParam)
            {
                handles.Add(hWnd);
                return true;
            };
            EnumWindows(callback, IntPtr.Zero);

            foreach (IntPtr hWnd in handles)
            {
                if (hWnd == excludeWindowHandle) continue;
                if (!IsWindowVisible(hWnd)) continue;
                if (IsIconic(hWnd)) continue;

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == ownPid) continue;

                int exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0) continue;

                int cloaked;
                if (DwmGetWindowAttributeInt(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                {
                    continue;
                }

                Rectangle rect;
                if (!TryGetVisibleWindowRect(hWnd, out rect)) continue;
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                if (!rect.Contains(physicalPoint)) continue;

                Rectangle clipped = Rectangle.Intersect(rect, virtualBounds);
                if (clipped.Width <= 0 || clipped.Height <= 0) continue;
                return clipped;
            }

            return Rectangle.Empty;
        }

        private static bool TryGetVisibleWindowRect(IntPtr hWnd, out Rectangle rect)
        {
            rect = Rectangle.Empty;

            RECT frame;
            if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out frame, Marshal.SizeOf(typeof(RECT))) == 0)
            {
                rect = Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
                return true;
            }

            RECT raw;
            if (!GetWindowRect(hWnd, out raw)) return false;
            rect = Rectangle.FromLTRB(raw.Left, raw.Top, raw.Right, raw.Bottom);
            return true;
        }

        /// <summary>Physical work area of the monitor containing the point (negative origins supported).</summary>
        public static Rectangle GetMonitorWorkAreaAtPoint(Point physicalPoint)
        {
            IntPtr monitor = MonitorFromPoint(new POINT(physicalPoint.X, physicalPoint.Y), MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero) return Rectangle.Empty;

            MONITORINFO info = new MONITORINFO();
            info.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (!GetMonitorInfo(monitor, ref info)) return Rectangle.Empty;

            RECT work = info.rcWork;
            return Rectangle.FromLTRB(work.Left, work.Top, work.Right, work.Bottom);
        }

        /// <summary>GetDpiForWindow when available (Win10 1607+); 96 otherwise.</summary>
        public static uint GetDpiForWindowSafe(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return 96;
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                return dpi == 0 ? 96u : dpi;
            }
            catch (EntryPointNotFoundException)
            {
                return 96;
            }
            catch (DllNotFoundException)
            {
                return 96;
            }
        }

        /// <summary>Marks the window as excluded from screen capture. Never throws.</summary>
        public static bool TryExcludeFromCapture(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            try
            {
                return SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
        }
    }
}