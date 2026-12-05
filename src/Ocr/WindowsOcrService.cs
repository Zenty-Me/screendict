using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ScreenDict.Core;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace ScreenDict.Ocr
{
    public sealed class WindowsOcrService : ILayoutOcrService
    {
        private static readonly string[] DefaultPreferredLanguages = { "en-US", "zh-Hans-CN" };

        // Line-break hyphen inside a word: "multi-\nline" -> "multiline".
        private static readonly Regex HyphenLineBreak = new Regex(
            @"([A-Za-z])-\s*\n\s*([A-Za-z])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly OcrEngine _engine;
        private readonly string[] _installedTags;
        private readonly double _scaleFactor;
        private readonly int _maxDimension;

        public WindowsOcrService(string[] preferredLanguages = null, double scaleFactor = 2.0)
        {
            _scaleFactor = NormalizeScale(scaleFactor);
            _installedTags = ProbeInstalledTags();
            _maxDimension = ProbeMaxDimension();
            _engine = CreateEngine(preferredLanguages ?? DefaultPreferredLanguages, false);
            CurrentLanguage = _engine == null ? "" : _engine.RecognizerLanguage.LanguageTag;
        }

        /// <summary>Bench overload: strictLanguage keeps the requested tag only (no fallback).</summary>
        public WindowsOcrService(string exactLanguageTag, double scaleFactor, bool strictLanguage)
        {
            _scaleFactor = NormalizeScale(scaleFactor);
            _installedTags = ProbeInstalledTags();
            _maxDimension = ProbeMaxDimension();
            string[] preferred = string.IsNullOrEmpty(exactLanguageTag) ? new string[0] : new[] { exactLanguageTag };
            _engine = CreateEngine(preferred, strictLanguage);
            CurrentLanguage = _engine == null ? "" : _engine.RecognizerLanguage.LanguageTag;
        }

        public string CurrentLanguage { get; private set; }

        public string[] AvailableLanguages
        {
            get { return (string[])_installedTags.Clone(); }
        }

        public double ScaleFactor
        {
            get { return _scaleFactor; }
        }

        public int MaxDimension
        {
            get { return _maxDimension; }
        }

        public async Task<LookupResult<string>> RecognizeAsync(Bitmap bitmap, CancellationToken ct)
        {
            LookupResult<OcrLayout> layout = await RecognizeLayoutAsync(bitmap, ct).ConfigureAwait(false);

            LookupResult<string> result = new LookupResult<string>();
            result.Error = layout.Error;
            result.Source = layout.Source;
            result.NetMs = layout.NetMs;
            result.DecodeMs = layout.DecodeMs;
            result.Value = layout.Error == ErrorCode.None && layout.Value != null ? layout.Value.Text : "";
            return result;
        }

        public async Task<LookupResult<OcrLayout>> RecognizeLayoutAsync(Bitmap bitmap, CancellationToken ct)
        {
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return FailLayout(ErrorCode.OcrEmpty);
            if (_engine == null)
                return FailLayout(ErrorCode.OcrUnavailable);

            ct.ThrowIfCancellationRequested();

            Bitmap scaled = null;
            SoftwareBitmap software = null;
            try
            {
                int w, h;
                ComputeTargetSize(bitmap.Width, bitmap.Height, out w, out h);

                Bitmap source = bitmap;
                if (w != bitmap.Width || h != bitmap.Height || bitmap.PixelFormat != PixelFormat.Format32bppPArgb)
                {
                    scaled = RenderScaled(bitmap, w, h);
                    source = scaled;
                }

                Size scaledSize = new Size(source.Width, source.Height);
                Size cropSize = new Size(bitmap.Width, bitmap.Height);
                software = ToSoftwareBitmap(source);

                OcrResult ocrResult;
                try
                {
                    ocrResult = await _engine.RecognizeAsync(software).AsTask(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    return FailLayout(ErrorCode.OcrUnavailable);
                }

                return BuildLayoutResult(ocrResult, scaledSize, cropSize);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return FailLayout(ErrorCode.OcrUnavailable);
            }
            finally
            {
                if (software != null) software.Dispose();
                if (scaled != null) scaled.Dispose();
            }
        }

        /// <summary>
        /// Maps OCR bounds measured on the scaled bitmap back to crop physical pixels,
        /// using an exact per-axis ratio and outward rounding so glyph edges are kept.
        /// </summary>
        internal static Rectangle MapToCrop(RectangleF scaledBounds, Size scaledSize, Size cropSize)
        {
            if (scaledSize.Width <= 0 || scaledSize.Height <= 0 || cropSize.Width <= 0 || cropSize.Height <= 0)
                return Rectangle.Empty;
            if (scaledBounds.IsEmpty || scaledBounds.Width <= 0 || scaledBounds.Height <= 0)
                return Rectangle.Empty;
            if (!IsFinite(scaledBounds.X) || !IsFinite(scaledBounds.Y) ||
                !IsFinite(scaledBounds.Width) || !IsFinite(scaledBounds.Height))
                return Rectangle.Empty;

            double scaleX = (double)cropSize.Width / scaledSize.Width;
            double scaleY = (double)cropSize.Height / scaledSize.Height;

            int left = ClampToPixels(Math.Floor(scaledBounds.X * scaleX), cropSize.Width);
            int top = ClampToPixels(Math.Floor(scaledBounds.Y * scaleY), cropSize.Height);
            int right = ClampToPixels(Math.Ceiling((scaledBounds.X + scaledBounds.Width) * scaleX), cropSize.Width);
            int bottom = ClampToPixels(Math.Ceiling((scaledBounds.Y + scaledBounds.Height) * scaleY), cropSize.Height);

            if (right <= left || bottom <= top)
                return Rectangle.Empty;
            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static int ClampToPixels(double value, int max)
        {
            if (value <= 0) return 0;
            if (value >= max) return max;
            return (int)value;
        }

        private LookupResult<OcrLayout> BuildLayoutResult(OcrResult ocrResult, Size scaledSize, Size cropSize)
        {
            string text = NormalizeText(ExtractText(ocrResult));
            if (text.Length == 0)
                return FailLayout(ErrorCode.OcrEmpty);

            LookupResult<OcrLayout> result = new LookupResult<OcrLayout>();
            result.Error = ErrorCode.None;
            result.Value = new OcrLayout(text, BuildLineRegions(ocrResult, scaledSize, cropSize, text));
            result.Source = CurrentLanguage;
            return result;
        }

        /// <summary>
        /// Keeps WinRT line text with its mapped box. Any non-empty text that cannot be
        /// fully boxed collapses to one full-crop region so text is never lost.
        /// </summary>
        private static OcrTextRegion[] BuildLineRegions(OcrResult ocrResult, Size scaledSize, Size cropSize, string normalizedFullText)
        {
            IReadOnlyList<OcrLine> lines = ocrResult == null ? null : ocrResult.Lines;
            if (lines == null || lines.Count == 0)
                return FallbackRegions(normalizedFullText, cropSize);

            List<OcrTextRegion> regions = new List<OcrTextRegion>(lines.Count);
            for (int i = 0; i < lines.Count; i++)
            {
                OcrLine line = lines[i];
                if (line == null || string.IsNullOrWhiteSpace(line.Text)) continue;

                Rectangle bounds;
                if (!TryMapLine(line, scaledSize, cropSize, out bounds))
                    return FallbackRegions(normalizedFullText, cropSize);
                regions.Add(new OcrTextRegion(line.Text, bounds));
            }

            if (regions.Count == 0)
                return FallbackRegions(normalizedFullText, cropSize);
            return regions.ToArray();
        }

        private static bool TryMapLine(OcrLine line, Size scaledSize, Size cropSize, out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            IReadOnlyList<OcrWord> words = line.Words;
            if (words == null || words.Count == 0) return false;

            bool hasBox = false;
            Rectangle union = Rectangle.Empty;
            for (int i = 0; i < words.Count; i++)
            {
                OcrWord word = words[i];
                if (word == null) continue;

                Windows.Foundation.Rect rect = word.BoundingRect;
                Rectangle mapped = MapToCrop(
                    new RectangleF((float)rect.X, (float)rect.Y, (float)rect.Width, (float)rect.Height),
                    scaledSize, cropSize);
                if (mapped.Width <= 0 || mapped.Height <= 0) continue;

                union = hasBox ? Rectangle.Union(union, mapped) : mapped;
                hasBox = true;
            }

            if (!hasBox) return false;
            bounds = union;
            return true;
        }

        private static OcrTextRegion[] FallbackRegions(string text, Size cropSize)
        {
            return new[] { new OcrTextRegion(text, new Rectangle(0, 0, cropSize.Width, cropSize.Height)) };
        }

        private LookupResult<OcrLayout> FailLayout(ErrorCode code)
        {
            LookupResult<OcrLayout> result = new LookupResult<OcrLayout>();
            result.Error = code;
            result.Value = null;
            result.Source = CurrentLanguage;
            return result;
        }

        private static string ExtractText(OcrResult ocrResult)
        {
            if (ocrResult == null) return "";

            IReadOnlyList<OcrLine> lines = ocrResult.Lines;
            if (lines != null && lines.Count > 0)
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < lines.Count; i++)
                {
                    OcrLine line = lines[i];
                    if (line == null) continue;
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(line.Text);
                }
                return sb.ToString();
            }

            return ocrResult.Text ?? "";
        }

        private static string NormalizeText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";

            string text = raw.Normalize(NormalizationForm.FormC);
            text = HyphenLineBreak.Replace(text, "$1$2");

            string[] lines = text.Split('\n');
            StringBuilder sb = new StringBuilder(text.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(line);
            }
            return sb.ToString();
        }

        private void ComputeTargetSize(int srcWidth, int srcHeight, out int width, out int height)
        {
            double dw = srcWidth * _scaleFactor;
            double dh = srcHeight * _scaleFactor;
            double max = _maxDimension > 0 ? _maxDimension : 10000;

            if (dw > max || dh > max)
            {
                double factor = Math.Min(max / dw, max / dh);
                dw *= factor;
                dh *= factor;
            }

            width = (int)Math.Round(dw, MidpointRounding.AwayFromZero);
            height = (int)Math.Round(dh, MidpointRounding.AwayFromZero);

            if (width < 1) width = 1;
            if (height < 1) height = 1;
            if (width > max) width = (int)max;
            if (height > max) height = (int)max;
        }

        private static Bitmap RenderScaled(Bitmap source, int width, int height)
        {
            Bitmap target = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(target))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.DrawImage(source, new Rectangle(0, 0, width, height),
                        0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
                }
                return target;
            }
            catch
            {
                target.Dispose();
                throw;
            }
        }

        private static SoftwareBitmap ToSoftwareBitmap(Bitmap source)
        {
            int width = source.Width;
            int height = source.Height;
            int rowBytes = width * 4;
            byte[] bytes = new byte[rowBytes * height];

            BitmapData data = source.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int stride = data.Stride;
                for (int y = 0; y < height; y++)
                {
                    // Scan0 already points at logical row 0, so y*stride stays in the buffer for either stride sign.
                    IntPtr row = IntPtr.Add(data.Scan0, y * stride);
                    Marshal.Copy(row, bytes, y * rowBytes, rowBytes);
                }
            }
            finally
            {
                source.UnlockBits(data);
            }

            IBuffer buffer = bytes.AsBuffer();
            return SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Premultiplied);
        }

        private OcrEngine CreateEngine(string[] preferred, bool strict)
        {
            if (_installedTags.Length == 0) return null;

            for (int i = 0; i < preferred.Length; i++)
            {
                string want = preferred[i];
                if (string.IsNullOrWhiteSpace(want)) continue;

                string tag = MatchInstalled(want.Trim());
                if (tag == null) continue;

                OcrEngine engine = TryCreateEngine(tag);
                if (engine != null) return engine;
            }

            if (strict) return null;

            for (int i = 0; i < _installedTags.Length; i++)
            {
                OcrEngine engine = TryCreateEngine(_installedTags[i]);
                if (engine != null) return engine;
            }
            return null;
        }

        private string MatchInstalled(string wanted)
        {
            for (int i = 0; i < _installedTags.Length; i++)
            {
                if (string.Equals(_installedTags[i], wanted, StringComparison.OrdinalIgnoreCase))
                    return _installedTags[i];
            }

            for (int i = 0; i < _installedTags.Length; i++)
            {
                string tag = _installedTags[i];
                if (tag.Length > wanted.Length &&
                    tag.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) &&
                    tag[wanted.Length] == '-')
                {
                    return tag;
                }
            }

            return null;
        }

        private static OcrEngine TryCreateEngine(string languageTag)
        {
            try
            {
                return OcrEngine.TryCreateFromLanguage(new Language(languageTag));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string[] ProbeInstalledTags()
        {
            try
            {
                IReadOnlyList<Language> languages = OcrEngine.AvailableRecognizerLanguages;
                if (languages == null) return new string[0];

                List<string> tags = new List<string>(languages.Count);
                for (int i = 0; i < languages.Count; i++)
                {
                    Language language = languages[i];
                    if (language != null && !string.IsNullOrEmpty(language.LanguageTag))
                        tags.Add(language.LanguageTag);
                }
                return tags.ToArray();
            }
            catch (Exception)
            {
                return new string[0];
            }
        }

        private static int ProbeMaxDimension()
        {
            try
            {
                uint max = OcrEngine.MaxImageDimension;
                if (max > 0 && max <= int.MaxValue) return (int)max;
            }
            catch (Exception)
            {
            }
            return 10000;
        }

        private static double NormalizeScale(double scaleFactor)
        {
            if (double.IsNaN(scaleFactor) || double.IsInfinity(scaleFactor) || scaleFactor <= 0)
                return 1.0;
            return scaleFactor;
        }
    }
}