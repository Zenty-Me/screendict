using System;
using System.Collections.Generic;
using System.ComponentModel;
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
        private IntPtr _hBitmap;
        private IntPtr _bits;
        private int _stride;
        private int _width;
        private int _height;

        internal ScreenFrame(Bitmap bitmap, Rectangle virtualBounds, double captureMs)
            : this(bitmap, IntPtr.Zero, IntPtr.Zero, 0, 0, 0, virtualBounds, captureMs)
        {
        }

        internal ScreenFrame(Bitmap bitmap, IntPtr hBitmap, IntPtr bits, int stride, int width, int height,
            Rectangle virtualBounds, double captureMs)
        {
            _bitmap = bitmap;
            _hBitmap = hBitmap;
            _bits = bits;
            _stride = stride;
            _width = width;
            _height = height;
            VirtualBounds = virtualBounds;
            CaptureMs = captureMs;
        }

        public Bitmap Bitmap { get { return _bitmap; } }

        internal IntPtr DibBits { get { return _bits; } }

        internal int DibStride { get { return _stride; } }

        internal int DibWidth { get { return _width; } }

        internal int DibHeight { get { return _height; } }

        /// <summary>Physical-pixel virtual desktop rectangle; X/Y may be negative.</summary>
        public Rectangle VirtualBounds { get; private set; }

        /// <summary>Wall-clock time spent inside CaptureVirtualScreen, in milliseconds.</summary>
        public double CaptureMs { get; private set; }

        public void Dispose()
        {
            Bitmap bmp = _bitmap;
            _bitmap = null;
            if (bmp != null) bmp.Dispose();

            IntPtr hBitmap = _hBitmap;
            _hBitmap = IntPtr.Zero;
            _bits = IntPtr.Zero;
            if (hBitmap != IntPtr.Zero) VirtualScreenCapture.DeleteObject(hBitmap);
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

        private const uint BI_RGB = 0;
        private const uint DIB_RGB_COLORS = 0;
        private const uint SRCCOPY = 0x00CC0020;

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

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public uint biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors; // One dummy entry; BI_RGB needs no palette.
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

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage,
            out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height,
            IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

        [DllImport("gdi32.dll", SetLastError = true)]
        internal static extern bool DeleteObject(IntPtr hObject);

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

        /// <summary>Physical bounds of the monitor containing the given physical point.</summary>
        public static Rectangle GetMonitorBoundsAtPoint(Point physicalPoint)
        {
            IntPtr monitor = MonitorFromPoint(new POINT(physicalPoint.X, physicalPoint.Y), MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero) return GetVirtualScreenBounds();

            MONITORINFO info = new MONITORINFO();
            info.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (!GetMonitorInfo(monitor, ref info)) return GetVirtualScreenBounds();

            RECT r = info.rcMonitor;
            Rectangle bounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            return bounds.Width > 0 && bounds.Height > 0 ? bounds : GetVirtualScreenBounds();
        }

        /// <summary>Single BitBlt of the monitor containing <paramref name="physicalPoint"/>.</summary>
        public static ScreenFrame CaptureScreenAtPoint(Point physicalPoint)
        {
            return CaptureRegion(GetMonitorBoundsAtPoint(physicalPoint));
        }

        /// <summary>Single BitBlt of the whole virtual desktop into a top-down 32bpp DIB, frozen into one bitmap.</summary>
        public static ScreenFrame CaptureVirtualScreen()
        {
            return CaptureRegion(GetVirtualScreenBounds());
        }

        private static ScreenFrame CaptureRegion(Rectangle bounds)
        {
            Stopwatch sw = Stopwatch.StartNew();

            IntPtr screenDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldObject = IntPtr.Zero;
            bool selected = false;
            bool owned = false;
            try
            {
                screenDc = GetDC(IntPtr.Zero);
                if (screenDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

                memDc = CreateCompatibleDC(screenDc);
                if (memDc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

                BITMAPINFO bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER));
                bmi.bmiHeader.biWidth = bounds.Width;
                bmi.bmiHeader.biHeight = -bounds.Height; // Negative height: top-down DIB.
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = BI_RGB;

                IntPtr bits;
                hBitmap = CreateDIBSection(screenDc, ref bmi, DIB_RGB_COLORS, out bits, IntPtr.Zero, 0);
                if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

                oldObject = SelectObject(memDc, hBitmap);
                if (oldObject == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                selected = true;

                if (!BitBlt(memDc, 0, 0, bounds.Width, bounds.Height, screenDc, bounds.X, bounds.Y, SRCCOPY))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                SelectObject(memDc, oldObject);
                selected = false;

                int stride = bounds.Width * 4;
                Bitmap bmp = new Bitmap(bounds.Width, bounds.Height, stride, PixelFormat.Format32bppRgb, bits);
                owned = true; // hBitmap now belongs to the frame.

                sw.Stop();
                return new ScreenFrame(bmp, hBitmap, bits, stride, bounds.Width, bounds.Height, bounds,
                    sw.Elapsed.TotalMilliseconds);
            }
            finally
            {
                if (selected && oldObject != IntPtr.Zero) SelectObject(memDc, oldObject);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
                if (!owned && hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            }
        }

        /// <summary>
        /// Crops a physical-pixel rectangle out of the frame. Returns null when it does not
        /// intersect the virtual desktop. Never mutates <paramref name="frame"/>.
        /// </summary>
        public static Bitmap CropPhysical(ScreenFrame frame, Rectangle physicalRect)
        {
            if (frame == null) return null;

            int bmpWidth = frame.DibWidth > 0 ? frame.DibWidth : frame.Bitmap.Width;
            int bmpHeight = frame.DibHeight > 0 ? frame.DibHeight : frame.Bitmap.Height;
            Rectangle bmpBounds = new Rectangle(0, 0, bmpWidth, bmpHeight);
            Rectangle visible = Rectangle.Intersect(frame.VirtualBounds, physicalRect);
            if (visible.Width <= 0 || visible.Height <= 0) return null;

            Rectangle local = new Rectangle(
                visible.X - frame.VirtualBounds.X,
                visible.Y - frame.VirtualBounds.Y,
                visible.Width,
                visible.Height);
            local = Rectangle.Intersect(local, bmpBounds); // Guard a frame whose bitmap is smaller than its bounds.
            if (local.Width <= 0 || local.Height <= 0) return null;

            int rowBytes = local.Width * 4;
            Bitmap result = new Bitmap(local.Width, local.Height, PixelFormat.Format32bppPArgb);
            try
            {
                BitmapData dst = result.LockBits(new Rectangle(0, 0, local.Width, local.Height),
                    ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    if (frame.DibBits != IntPtr.Zero && frame.DibStride >= rowBytes)
                    {
                        IntPtr src = IntPtr.Add(frame.DibBits, local.Y * frame.DibStride + local.X * 4);
                        if (frame.DibStride == rowBytes && dst.Stride == rowBytes)
                        {
                            int total = local.Width * local.Height;
                            int[] pixels = new int[total];
                            Marshal.Copy(src, pixels, 0, total);
                            for (int i = 0; i < pixels.Length; i++) pixels[i] |= unchecked((int)0xFF000000);
                            Marshal.Copy(pixels, 0, dst.Scan0, total);
                        }
                        else
                        {
                            int[] row = new int[local.Width];
                            for (int y = 0; y < local.Height; y++)
                            {
                                Marshal.Copy(IntPtr.Add(src, y * frame.DibStride), row, 0, local.Width);
                                for (int i = 0; i < row.Length; i++) row[i] |= unchecked((int)0xFF000000);
                                Marshal.Copy(row, 0, IntPtr.Add(dst.Scan0, y * dst.Stride), local.Width);
                            }
                        }
                    }
                    else
                    {
                        byte[] row = new byte[rowBytes];
                        // Compat fallback for frames without DIB bits: GDI+ copy, then force alpha opaque.
                        using (Bitmap copy = frame.Bitmap.Clone(local, PixelFormat.Format32bppArgb))
                        {
                            BitmapData src = copy.LockBits(new Rectangle(0, 0, local.Width, local.Height),
                                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                            try
                            {
                                for (int y = 0; y < local.Height; y++)
                                {
                                    Marshal.Copy(IntPtr.Add(src.Scan0, y * src.Stride), row, 0, rowBytes);
                                    for (int i = 3; i < rowBytes; i += 4) row[i] = 0xFF;
                                    Marshal.Copy(row, 0, IntPtr.Add(dst.Scan0, y * dst.Stride), rowBytes);
                                }
                            }
                            finally
                            {
                                copy.UnlockBits(src);
                            }
                        }
                    }
                }
                finally
                {
                    result.UnlockBits(dst);
                }
            }
            catch
            {
                result.Dispose();
                throw;
            }

            return result;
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
            Rectangle matched = Rectangle.Empty;

            EnumWindowsProc callback = delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == excludeWindowHandle) return true;
                if (!IsWindowVisible(hWnd)) return true;
                if (IsIconic(hWnd)) return true;

                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == ownPid) return true;

                int exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

                int cloaked;
                if (DwmGetWindowAttributeInt(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                {
                    return true;
                }

                Rectangle rect;
                if (!TryGetVisibleWindowRect(hWnd, out rect)) return true;
                if (rect.Width <= 0 || rect.Height <= 0) return true;
                if (!rect.Contains(physicalPoint)) return true;

                Rectangle clipped = Rectangle.Intersect(rect, virtualBounds);
                if (clipped.Width <= 0 || clipped.Height <= 0) return true;
                matched = clipped;
                return false;
            };
            EnumWindows(callback, IntPtr.Zero);
            return matched;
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