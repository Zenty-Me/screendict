using System;
using System.Drawing;

namespace ScreenDict.Core
{
    // Average luminance of the screen strips just above and below a captured region.
    // Null means the strip lies outside the captured frame or the monitor.
    public struct ToolbarLuminance
    {
        public ToolbarLuminance(double? above, double? below)
        {
            Above = above;
            Below = below;
        }

        public double? Above { get; }

        public double? Below { get; }
    }

    internal static class ToolbarSampling
    {
        internal const int ToolbarHeightLogical = 34;

        private const int MaxColumns = 16;
        private const int MaxRows = 8;

        // WCAG relative luminance of one sRGB colour, in [0, 1].
        internal static double RelativeLuminance(Color color)
        {
            double luminance = 0.2126 * Linear(color.R / 255.0)
                + 0.7152 * Linear(color.G / 255.0)
                + 0.0722 * Linear(color.B / 255.0);
            if (luminance < 0) return 0;
            return luminance > 1 ? 1 : luminance;
        }

        // Mean luminance over a 16 x 8 grid of cell centres, clipped to the image.
        internal static double? Sample(Bitmap image, Rectangle localPixels)
        {
            if (image == null) return null;

            Rectangle rect = Rectangle.Intersect(localPixels, new Rectangle(0, 0, image.Width, image.Height));
            if (rect.Width <= 0 || rect.Height <= 0) return null;

            int columns = Math.Min(MaxColumns, rect.Width);
            int rows = Math.Min(MaxRows, rect.Height);
            double sum = 0;
            int count = 0;
            for (int row = 0; row < rows; row++)
            {
                int y = rect.Y + (int)((row + 0.5) * rect.Height / rows);
                for (int column = 0; column < columns; column++)
                {
                    int x = rect.X + (int)((column + 0.5) * rect.Width / columns);
                    sum += RelativeLuminance(image.GetPixel(x, y));
                    count++;
                }
            }
            return count == 0 ? (double?)null : sum / count;
        }

        // Samples the strips directly above and below the crop. All rectangles are physical
        // pixels; virtualBounds carries the virtual-screen origin, which may be negative.
        internal static ToolbarLuminance SampleAdjacent(
            Bitmap frame,
            Rectangle virtualBounds,
            Rectangle monitorBounds,
            Rectangle cropScreenRect,
            int toolbarHeightPx)
        {
            if (frame == null || cropScreenRect.Width <= 0 || cropScreenRect.Height <= 0 || toolbarHeightPx <= 0)
                return default(ToolbarLuminance);

            Rectangle above = new Rectangle(
                cropScreenRect.X, cropScreenRect.Y - toolbarHeightPx, cropScreenRect.Width, toolbarHeightPx);
            Rectangle below = new Rectangle(
                cropScreenRect.X, cropScreenRect.Bottom, cropScreenRect.Width, toolbarHeightPx);

            return new ToolbarLuminance(
                SampleStrip(frame, virtualBounds, monitorBounds, above),
                SampleStrip(frame, virtualBounds, monitorBounds, below));
        }

        // Border that stays visible against the strip colour; unknown falls back to #E2E5EA.
        internal static Color BorderColor(double? luminance)
        {
            if (!luminance.HasValue) return Color.FromArgb(226, 229, 234);
            return luminance.Value <= 0.42
                ? Color.FromArgb(0xEE, 0xF2, 0xF5)
                : Color.FromArgb(0x34, 0x3A, 0x40);
        }

        private static double? SampleStrip(Bitmap frame, Rectangle virtualBounds, Rectangle monitorBounds, Rectangle screenStrip)
        {
            Rectangle rect = screenStrip;
            if (monitorBounds.Width > 0 && monitorBounds.Height > 0) rect = Rectangle.Intersect(rect, monitorBounds);
            rect = Rectangle.Intersect(rect, virtualBounds);
            if (rect.Width <= 0 || rect.Height <= 0) return null;

            rect.Offset(-virtualBounds.X, -virtualBounds.Y);
            return Sample(frame, rect);
        }

        private static double Linear(double channel)
        {
            return channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }
    }
}