using System;
using System.Drawing;
using ScreenDict.Core;

namespace ScreenDict.Bench
{
    /// <summary>
    /// Offline checks for toolbar contrast sampling: WCAG luminance, strip sampling around a
    /// crop, clipping to the monitor and virtual screen, and the border colour ladder.
    /// </summary>
    internal static class ToolbarSamplingChecks
    {
        internal static void Run(BenchResult result)
        {
            Luminance(result);
            Sampling(result);
            Strips(result);
            Edges(result);
            VirtualClip(result);
            NegativeOrigin(result);
            Border(result);
        }

        private static void Luminance(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/toolbar_sampling/luminance", delegate
            {
                if (!Near(ToolbarSampling.RelativeLuminance(Color.Black), 0))
                    return "black luminance";
                if (!Near(ToolbarSampling.RelativeLuminance(Color.White), 1))
                    return "white luminance=" + ToolbarSampling.RelativeLuminance(Color.White);
                if (!Near(ToolbarSampling.RelativeLuminance(Color.FromArgb(255, 0, 0)), 0.2126))
                    return "red weight";
                if (!Near(ToolbarSampling.RelativeLuminance(Color.FromArgb(0, 255, 0)), 0.7152))
                    return "green weight";
                if (!Near(ToolbarSampling.RelativeLuminance(Color.FromArgb(0, 0, 255)), 0.0722))
                    return "blue weight";

                // 10/255 sits at or below the 0.03928 knee, 11/255 just above it.
                var dark = ToolbarSampling.RelativeLuminance(Color.FromArgb(10, 10, 10));
                var bright = ToolbarSampling.RelativeLuminance(Color.FromArgb(11, 11, 11));
                if (!Near(dark, 10.0 / 255.0 / 12.92))
                    return "low knee=" + dark;
                var expected = Math.Pow((11.0 / 255.0 + 0.055) / 1.055, 2.4);
                if (!Near(bright, expected))
                    return "high knee=" + bright;
                if (!(dark < bright))
                    return "knee is not monotonic";
                return null;
            });
        }

        private static void Sampling(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/toolbar_sampling/sampling", delegate
            {
                var darkColor = Color.FromArgb(16, 16, 16);
                using (var dark = Board(64, 32, darkColor))
                using (var bright = Board(64, 32, Color.FromArgb(240, 240, 240)))
                {
                    var value = ToolbarSampling.Sample(dark, new Rectangle(0, 0, 64, 32));
                    if (!value.HasValue || !Near(value.Value, ToolbarSampling.RelativeLuminance(darkColor)))
                        return "uniform dark sample=" + value;

                    var light = ToolbarSampling.Sample(bright, new Rectangle(0, 0, 64, 32));
                    if (!light.HasValue || !(light.Value > 0.42))
                        return "uniform bright sample=" + light;

                    if (ToolbarSampling.Sample(null, new Rectangle(0, 0, 4, 4)).HasValue)
                        return "null image was sampled";
                    if (ToolbarSampling.Sample(dark, new Rectangle(0, 0, 0, 10)).HasValue)
                        return "empty rect was sampled";
                    if (ToolbarSampling.Sample(dark, new Rectangle(1000, 1000, 10, 10)).HasValue)
                        return "rect outside the image was sampled";

                    var clipped = ToolbarSampling.Sample(dark, new Rectangle(-10, -10, 30, 30));
                    if (!clipped.HasValue)
                        return "partly outside rect was not clipped";
                    if (!ToolbarSampling.Sample(dark, new Rectangle(5, 5, 1, 1)).HasValue)
                        return "1x1 rect was not sampled";
                    return null;
                }
            });
        }

        private static void Strips(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/toolbar_sampling/strips", delegate
            {
                var virtualBounds = new Rectangle(0, 0, 400, 300);
                var monitor = new Rectangle(0, 0, 400, 300);
                var crop = new Rectangle(50, 150, 100, 20);

                using (var frame = Board(400, 300, Color.FromArgb(128, 128, 128)))
                {
                    Paint(frame, new Rectangle(50, 130, 100, 20), Color.Black);
                    Paint(frame, new Rectangle(50, 170, 100, 20), Color.White);

                    var strips = ToolbarSampling.SampleAdjacent(frame, virtualBounds, monitor, crop, 20);
                    if (!strips.Above.HasValue || !Near(strips.Above.Value, 0))
                        return "above strip=" + strips.Above;
                    if (!strips.Below.HasValue || !Near(strips.Below.Value, 1))
                        return "below strip=" + strips.Below;

                    var noHeight = ToolbarSampling.SampleAdjacent(frame, virtualBounds, monitor, crop, 0);
                    if (noHeight.Above.HasValue || noHeight.Below.HasValue)
                        return "zero toolbar height produced a sample";
                    var noWidth = ToolbarSampling.SampleAdjacent(frame, virtualBounds, monitor, new Rectangle(50, 150, 0, 20), 20);
                    if (noWidth.Above.HasValue || noWidth.Below.HasValue)
                        return "empty crop produced a sample";
                    var noFrame = ToolbarSampling.SampleAdjacent(null, virtualBounds, monitor, crop, 20);
                    if (noFrame.Above.HasValue || noFrame.Below.HasValue)
                        return "null frame produced a sample";
                    return null;
                }
            });
        }

        private static void Edges(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/toolbar_sampling/edges", delegate
            {
                var virtualBounds = new Rectangle(0, 0, 400, 300);
                var monitor = new Rectangle(0, 0, 400, 300);
                using (var frame = Board(400, 300, Color.FromArgb(120, 120, 120)))
                {
                    var atTop = ToolbarSampling.SampleAdjacent(frame, virtualBounds, monitor, new Rectangle(50, 0, 100, 20), 20);
                    if (atTop.Above.HasValue)
                        return "strip above the monitor top was sampled";
                    if (!atTop.Below.HasValue)
                        return "strip below a top-edge crop was null";

                    var atBottom = ToolbarSampling.SampleAdjacent(frame, virtualBounds, monitor, new Rectangle(50, 280, 100, 20), 20);
                    if (atBottom.Below.HasValue)
                        return "strip below the monitor bottom was sampled";
                    if (!atBottom.Above.HasValue)
                        return "strip above a bottom-edge crop was null";
                    return null;
                }
            });
        }

        private static void VirtualClip(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/toolbar_sampling/virtual_clip", delegate
            {
                // The monitor is larger than the captured virtual screen; strips are clipped to
                // the frame, and a strip that only touches the frame edge is still a sample.
                var virtualBounds = new Rectangle(0, 0, 200, 200);
                var monitor = new Rectangle(-50, -50, 400, 400);
                using (var frame = Board(200, 200, Color.FromArgb(90, 90, 90)))
                {
                    var partial = ToolbarSampling.SampleAdjacent(frame, virtualBounds, monitor, new Rectangle(10, 5, 50, 20), 20);
                    if (!partial.Above.HasValue)
                        return "strip partly inside the virtual screen was null";
                    var outside = ToolbarSampling.SampleAdjacent(frame, virtualBounds, monitor, new Rectangle(10, 0, 50, 20), 20);
                    if (outside.Above.HasValue)
                        return "strip outside the virtual screen was sampled";
                    if (!outside.Below.HasValue)
                        return "strip below the virtual top was null";
                    return null;
                }
            });
        }

        private static void NegativeOrigin(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/toolbar_sampling/negative_origin", delegate
            {
                // A secondary monitor left of the primary one puts the virtual origin at -1920.
                var virtualBounds = new Rectangle(-1920, 0, 3840, 1080);
                var leftMonitor = new Rectangle(-1920, 0, 1920, 1080);
                var rightMonitor = new Rectangle(0, 0, 1920, 1080);

                using (var frame = Board(3840, 1080, Color.FromArgb(128, 128, 128)))
                {
                    Paint(frame, new Rectangle(100, 480, 100, 20), Color.Black);
                    Paint(frame, new Rectangle(100, 520, 100, 20), Color.White);
                    Paint(frame, new Rectangle(2020, 480, 100, 20), Color.Black);
                    Paint(frame, new Rectangle(2020, 520, 100, 20), Color.White);

                    var left = ToolbarSampling.SampleAdjacent(frame, virtualBounds, leftMonitor,
                        new Rectangle(-1820, 500, 100, 20), 20);
                    if (!left.Above.HasValue || !Near(left.Above.Value, 0))
                        return "left monitor above strip=" + left.Above;
                    if (!left.Below.HasValue || !Near(left.Below.Value, 1))
                        return "left monitor below strip=" + left.Below;

                    var right = ToolbarSampling.SampleAdjacent(frame, virtualBounds, rightMonitor,
                        new Rectangle(100, 500, 100, 20), 20);
                    if (!right.Above.HasValue || !Near(right.Above.Value, 0))
                        return "right monitor above strip=" + right.Above;
                    if (!right.Below.HasValue || !Near(right.Below.Value, 1))
                        return "right monitor below strip=" + right.Below;
                    return null;
                }
            });
        }

        private static void Border(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/toolbar_sampling/border", delegate
            {
                if (!SameColor(ToolbarSampling.BorderColor(null), 226, 229, 234))
                    return "unknown luminance border=" + ToolbarSampling.BorderColor(null);
                if (!SameColor(ToolbarSampling.BorderColor(0.0), 0xEE, 0xF2, 0xF5))
                    return "dark border=" + ToolbarSampling.BorderColor(0.0);
                if (!SameColor(ToolbarSampling.BorderColor(0.42), 0xEE, 0xF2, 0xF5))
                    return "threshold border=" + ToolbarSampling.BorderColor(0.42);
                if (!SameColor(ToolbarSampling.BorderColor(0.421), 0x34, 0x3A, 0x40))
                    return "bright border=" + ToolbarSampling.BorderColor(0.421);
                if (!SameColor(ToolbarSampling.BorderColor(1.0), 0x34, 0x3A, 0x40))
                    return "white border=" + ToolbarSampling.BorderColor(1.0);
                return null;
            });
        }

        private static Bitmap Board(int width, int height, Color background)
        {
            var bitmap = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(background);
            return bitmap;
        }

        private static void Paint(Bitmap bitmap, Rectangle rect, Color color)
        {
            using (var graphics = Graphics.FromImage(bitmap))
            using (var brush = new SolidBrush(color))
            {
                graphics.FillRectangle(brush, rect);
            }
        }

        private static bool Near(double actual, double expected)
        {
            return Math.Abs(actual - expected) <= 1e-9;
        }

        private static bool SameColor(Color color, int r, int g, int b)
        {
            return color.A == 255 && color.R == r && color.G == g && color.B == b;
        }
    }
}