using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.Bench
{
    /// <summary>One rendered sample shown on screen and then captured back by the probes.</summary>
    public sealed class SampleItem
    {
        public string Id;
        public string Text;
        public Bitmap Image;
        public bool IsSentence;
        public string Origin;
    }

    public sealed class SampleSourceInfo
    {
        public string CorpusSource;
        public bool CorpusExists;
        public string CorpusMode;
        public const string SyntheticNote = "synthetic smoke only; real 50-item corpus acceptance pending user URLs/PDFs";
        public int CorpusWords;
        public int CorpusSentences;
        public int SyntheticWords;
        public int SyntheticSentences;

        public IDictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                { "corpusSource", CorpusSource },
                { "corpusExists", CorpusExists },
                { "corpusMode", CorpusMode },
                { "corpusWords", CorpusWords },
                { "corpusSentences", CorpusSentences },
                { "syntheticWords", SyntheticWords },
                { "syntheticSentences", SyntheticSentences }
            };
        }
    }

    public static class SampleBuilder
    {
        /// <summary>Corpus first, synthetic 28px Arial renders to top up to the requested counts.</summary>
        public static void Build(string corpusPath, int wordTarget, int sentenceTarget,
            out List<SampleItem> words, out List<SampleItem> sentences, out SampleSourceInfo info)
        {
            words = new List<SampleItem>();
            sentences = new List<SampleItem>();
            info = new SampleSourceInfo();

            var exists = corpusPath.Length > 0 && File.Exists(corpusPath);
            var corpus = exists ? Corpus.Load(corpusPath) : Corpus.Empty();
            info.CorpusExists = exists;
            info.CorpusMode = (exists && !corpus.Synthetic) ? "real" : "synthetic_smoke";
            info.CorpusSource = exists
                ? corpusPath + (corpus.Synthetic ? " (synthetic manifest)" : "")
                : (corpusPath.Length > 0 ? corpusPath + " (missing, synthetic used)" : "synthetic");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var sample in corpus.Items)
            {
                var text = TextRules.CleanOcrText(sample.Truth ?? "");
                if (text.Length == 0) continue;
                var isSentence = TextRules.CountEffectiveWords(text) > 3;
                var key = isSentence ? TextRules.NormalizeSentenceKey(text) : TextRules.NormalizeWordKey(text);
                if (key.Length == 0 || !seen.Add(key)) continue;
                if (isSentence ? sentences.Count >= sentenceTarget : words.Count >= wordTarget) continue;

                Bitmap image = null;
                if (!string.IsNullOrEmpty(sample.Image) && File.Exists(sample.Image))
                {
                    var source = Images.Load(sample.Image);
                    image = Images.CropClamped(source, sample.Rect);
                    source.Dispose();
                }
                if (image == null) continue;

                var item = new SampleItem
                {
                    Id = "corpus-" + (index++),
                    Text = text,
                    Image = image,
                    IsSentence = isSentence,
                    Origin = "corpus"
                };
                (isSentence ? sentences : words).Add(item);
            }
            info.CorpusWords = words.Count;
            info.CorpusSentences = sentences.Count;

            foreach (var word in SyntheticSamples.Words)
            {
                if (words.Count >= wordTarget) break;
                if (!seen.Add(TextRules.NormalizeWordKey(word))) continue;
                words.Add(new SampleItem
                {
                    Id = "synthetic-word-" + words.Count,
                    Text = word,
                    Image = SyntheticSamples.Render(word),
                    IsSentence = false,
                    Origin = "synthetic"
                });
            }
            foreach (var sentence in SyntheticSamples.Sentences)
            {
                if (sentences.Count >= sentenceTarget) break;
                if (!seen.Add(TextRules.NormalizeSentenceKey(sentence))) continue;
                sentences.Add(new SampleItem
                {
                    Id = "synthetic-sentence-" + sentences.Count,
                    Text = sentence,
                    Image = SyntheticSamples.Render(sentence),
                    IsSentence = true,
                    Origin = "synthetic"
                });
            }
            info.SyntheticWords = words.Count - info.CorpusWords;
            info.SyntheticSentences = sentences.Count - info.CorpusSentences;
        }

        public static void DisposeAll(IEnumerable<SampleItem> items)
        {
            foreach (var item in items)
                if (item.Image != null) item.Image.Dispose();
        }
    }

    /// <summary>Borderless, non-activating window that paints a sample image for capture/drag probes.</summary>
    public sealed class SampleWindow : Form
    {
        private readonly Bitmap _image;

        public bool Painted { get; private set; }

        public SampleWindow(Bitmap image)
        {
            _image = image;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(60, 60);
            ClientSize = image.Size;
            BackColor = Color.White;
            DoubleBuffered = true;
            TopMost = true;
        }

        public void ShowAndWaitPainted(int timeoutMs = 2000)
        {
            Show();
            Update(); // synchronous WM_PAINT: the sample must be on screen before the capture
            var deadline = Environment.TickCount + timeoutMs;
            while (!Painted && Environment.TickCount < deadline)
            {
                Application.DoEvents();
                System.Threading.Thread.Sleep(1);
            }

            // WM_PAINT only fills the redirection surface; the DWM entry transition and the next
            // VSync composition still lag, so a BitBlt right now can grab the window underneath.
            // Two flushes: the first ends the current composition, the second confirms our frame.
            for (var i = 0; i < 2; i++)
            {
                try
                {
                    if (DwmFlush() != 0) System.Threading.Thread.Sleep(20);
                }
                catch (Exception)
                {
                    break; // no dwmapi / composition disabled: nothing to wait for
                }
            }
        }

        public Rectangle ScreenRect
        {
            get
            {
                var topLeft = PointToScreen(Point.Empty);
                var bottomRight = PointToScreen(new Point(ClientSize.Width, ClientSize.Height));
                return Rectangle.FromLTRB(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
            }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var disable = 1; // DWMWA_TRANSITIONS_FORCEDISABLED
            try
            {
                DwmSetWindowAttribute(Handle, 3, ref disable, sizeof(int));
            }
            catch (Exception)
            {
                // Windows 10/11 only; on older systems the flush wait in ShowAndWaitPainted covers it.
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // DrawImageUnscaled scales by Graphics.DpiX / image DPI and clips the sample on high-DPI screens.
            e.Graphics.DrawImage(_image,
                new Rectangle(0, 0, _image.Width, _image.Height),
                new Rectangle(0, 0, _image.Width, _image.Height), GraphicsUnit.Pixel);
            Painted = true;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    }
}