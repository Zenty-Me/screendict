using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;

namespace ScreenDict.Bench
{
    public sealed class CorpusSample
    {
        public string Id = "";
        public string Source = "";
        public string Scene = "UI";
        public string Image = "";
        public Rectangle? Rect;
        public string Truth = "";
    }

    public sealed class Corpus
    {
        public string Path = "";
        public string SpotChecked = "";
        public bool Synthetic;
        public readonly List<CorpusSample> Items = new List<CorpusSample>();

        public static Corpus Empty()
        {
            return new Corpus();
        }

        /// <summary>Loads a manifest that may be a bare array or an object with items/samples.</summary>
        public static Corpus Load(string path)
        {
            var corpus = new Corpus { Path = System.IO.Path.GetFullPath(path) };
            if (!File.Exists(corpus.Path)) return corpus;

            object root = BenchJson.Parse(File.ReadAllText(corpus.Path));
            var rootDict = root as IDictionary<string, object>;
            object[] items = root as object[];

            if (rootDict != null)
            {
                corpus.SpotChecked = TextOf(Get(rootDict, "spotChecked"));
                corpus.Synthetic = BoolOf(Get(rootDict, "synthetic"));

                object node = Get(rootDict, "items") ?? Get(rootDict, "samples");
                items = node as object[];
                if (items == null && node != null) items = new[] { node };
                // Case-scene manifests keep the list under "scenes" with nested items.
                if (items == null) items = new object[0];
            }
            if (items == null) items = new object[0];

            var baseDir = System.IO.Path.GetDirectoryName(corpus.Path) ?? ".";
            for (var i = 0; i < items.Length; i++)
            {
                var dict = items[i] as IDictionary<string, object>;
                if (dict == null) continue;

                var sample = new CorpusSample
                {
                    Id = Fallback(TextOf(Get(dict, "id")), "s" + i),
                    Source = TextOf(Get(dict, "source")),
                    Scene = Fallback(TextOf(Get(dict, "scene")), "UI"),
                    Truth = TextOf(Get(dict, "truth"))
                };

                var image = TextOf(Get(dict, "image"));
                if (image.Length > 0)
                {
                    sample.Image = System.IO.Path.IsPathRooted(image)
                        ? image
                        : System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, image));
                }

                var rect = Get(dict, "rect") as object[];
                if (rect != null && rect.Length == 4)
                {
                    sample.Rect = new Rectangle(IntOf(rect[0]), IntOf(rect[1]), IntOf(rect[2]), IntOf(rect[3]));
                }
                corpus.Items.Add(sample);
            }
            return corpus;
        }

        public static object Value(IDictionary<string, object> dict, string key)
        {
            object value;
            return dict != null && dict.TryGetValue(key, out value) ? value : null;
        }

        private static object Get(object node, string key)
        {
            var dict = node as IDictionary<string, object>;
            return dict == null ? null : Value(dict, key);
        }

        public static string TextOf(object node)
        {
            if (node == null) return "";
            var text = node as string;
            if (text != null) return text.Trim();
            return Convert.ToString(node, CultureInfo.InvariantCulture) ?? "";
        }

        private static int IntOf(object node)
        {
            try { return Convert.ToInt32(node, CultureInfo.InvariantCulture); }
            catch (Exception) { return 0; }
        }

        private static bool BoolOf(object node)
        {
            if (node == null) return false;
            if (node is bool) return (bool)node;
            return string.Equals(TextOf(node), "true", StringComparison.OrdinalIgnoreCase);
        }

        private static string Fallback(string value, string fallback)
        {
            return string.IsNullOrEmpty(value) ? fallback : value;
        }
    }

    /// <summary>Built-in English word/sentence pool used when a corpus is missing or too small.</summary>
    public static class SyntheticSamples
    {
        public static readonly string[] Words =
        {
            "apple", "bridge", "candle", "dolphin", "engine", "forest", "garden", "harbor",
            "island", "jungle", "kettle", "lantern", "meadow", "needle", "orchard", "pebble",
            "quartz", "ribbon", "saddle", "thunder"
        };

        public static readonly string[] Sentences =
        {
            "The quick brown fox jumps over the lazy dog.",
            "A steady rain fell through the night and softened every road.",
            "She folded the letter carefully before placing it in the drawer.",
            "The old bridge carried travelers across the river for a century.",
            "Bright morning light reached the corners of the small kitchen.",
            "He counted the coins twice and still could not believe the total.",
            "Every window in the station glowed with a pale amber light.",
            "The cat watched the birds from the top of the garden wall.",
            "A narrow path wound upward through the pine trees and rocks.",
            "They agreed to meet again when the harvest season arrived.",
            "The engine started on the second try and settled into a rhythm.",
            "Her notebook was full of sketches, numbers, and unfinished ideas.",
            "Wind pushed the curtains aside and cooled the entire room.",
            "The market opened early and filled quickly with cheerful noise.",
            "He learned to repair the clock by watching his grandfather work.",
            "A single lamp burned in the hallway long after midnight.",
            "The train slowed as it approached the edge of the city.",
            "We packed the tools into the van and left before sunrise.",
            "The teacher asked a simple question and waited for an answer.",
            "Small waves broke against the stones and withdrew with a hiss."
        };

        public const string FontName = "Arial";
        public const float FontSize = 28f;

        /// <summary>White background, black text, 28 px Arial, generous padding for OCR.</summary>
        public static Bitmap Render(string text, int maxWidth = 1400)
        {
            using (var font = new Font(FontName, FontSize, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var probe = new Bitmap(1, 1))
            using (var measure = Graphics.FromImage(probe))
            {
                measure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                var size = measure.MeasureString(text ?? "", font, maxWidth);
                var width = Math.Max(40, (int)Math.Ceiling(size.Width) + 32);
                var height = Math.Max(40, (int)Math.Ceiling(size.Height) + 24);

                var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bitmap))
                {
                    g.Clear(Color.White);
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.DrawString(text ?? "", font, Brushes.Black, new PointF(16, 12));
                }
                return bitmap;
            }
        }
    }
}