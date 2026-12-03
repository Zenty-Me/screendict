using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace ScreenDict.Bench
{
    public static class Images
    {
        public static Bitmap Load(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                return new Bitmap(stream);
            }
        }

        /// <summary>Clips the rect into the bitmap; returns a copy (caller disposes).</summary>
        public static Bitmap CropClamped(Bitmap source, Rectangle? rect)
        {
            if (rect.HasValue)
            {
                var clipped = Rectangle.Intersect(rect.Value, new Rectangle(0, 0, source.Width, source.Height));
                if (clipped.Width > 0 && clipped.Height > 0)
                {
                    return source.Clone(clipped, PixelFormat.Format32bppArgb);
                }
            }
            return source.Clone(new Rectangle(0, 0, source.Width, source.Height), PixelFormat.Format32bppArgb);
        }

        public static void SavePng(Bitmap bitmap, string path)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            bitmap.Save(path, ImageFormat.Png);
        }
    }
}