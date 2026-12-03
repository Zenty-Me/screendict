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
    public sealed class WindowsOcrService : IOcrService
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
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                return Fail(ErrorCode.OcrEmpty);
            if (_engine == null)
                return Fail(ErrorCode.OcrUnavailable);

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
                    return Fail(ErrorCode.OcrUnavailable);
                }

                return BuildResult(ocrResult);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return Fail(ErrorCode.OcrUnavailable);
            }
            finally
            {
                if (software != null) software.Dispose();
                if (scaled != null) scaled.Dispose();
            }
        }

        private LookupResult<string> BuildResult(OcrResult ocrResult)
        {
            string text = NormalizeText(ExtractText(ocrResult));
            if (text.Length == 0)
                return Fail(ErrorCode.OcrEmpty);

            LookupResult<string> result = new LookupResult<string>();
            result.Error = ErrorCode.None;
            result.Value = text;
            result.Source = CurrentLanguage;
            return result;
        }

        private LookupResult<string> Fail(ErrorCode code)
        {
            LookupResult<string> result = new LookupResult<string>();
            result.Error = code;
            result.Value = "";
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
                int absStride = stride < 0 ? -stride : stride;
                for (int y = 0; y < height; y++)
                {
                    // Negative stride means bottom-up: image row 0 sits at the far end.
                    IntPtr row = stride >= 0
                        ? IntPtr.Add(data.Scan0, y * absStride)
                        : IntPtr.Add(data.Scan0, (height - 1 - y) * absStride);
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