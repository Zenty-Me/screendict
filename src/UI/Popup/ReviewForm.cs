using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using ScreenDict.Core;

namespace ScreenDict.UI.Popup
{
    public sealed class ReviewGradeEventArgs : EventArgs
    {
        public ReviewGradeEventArgs(string word, int quality, DateTime timestamp)
        {
            Word = word ?? "";
            Quality = quality;
            Timestamp = timestamp;
        }

        public string Word { get; private set; }

        public int Quality { get; private set; }

        public DateTime Timestamp { get; private set; }
    }

    /// <summary>
    /// Standalone review window. It is a normal activatable form, so keyboard input
    /// and the wheel work without any global hook.
    /// </summary>
    public sealed class ReviewForm : Form
    {
        private VocabItem[] _items = new VocabItem[0];
        private int _index;
        private bool _answered;
        private bool _submitting;
        private bool _finished;
        private int _pendingQuality;
        private string _error = "";
        private string _audioStatus = "";

        private int _dailyNewUsed;
        private int _dailyNewLimit;
        private int _dailyReviewUsed;
        private int _dailyReviewLimit;
        private int _countAgain;
        private int _countFuzzy;
        private int _countKnown;

        private int _dpi = 96;
        private float _scale = 1f;
        private PopupFonts _fonts;
        private Bitmap _measureBitmap;
        private Graphics _measureGraphics;

        private StringFormat _formatLeft;
        private StringFormat _formatCenter;
        private StringFormat _formatRight;
        private StringFormat _formatLeftMiddle;

        private Rectangle _titleRect;
        private Rectangle _quotaRect;
        private Rectangle _progressRect;
        private int _headerBottom;
        private Rectangle _bigWordRect;
        private Rectangle _phoneRect;
        private Rectangle _contextRect;
        private Rectangle _answerRect;
        private Rectangle _defsLabelRect;
        private Rectangle _defsRect;
        private Rectangle _errorRect;
        private Rectangle _grade1Rect;
        private Rectangle _grade2Rect;
        private Rectangle _grade3Rect;
        private Rectangle _submitRect;
        private Rectangle _closeRect;
        private Rectangle _audioRect;
        private Rectangle _hintRect;
        private Rectangle _audioStatusRect;

        private int _defsContentHeight;
        private int _defsScroll;
        private int _hover;
        private int _pad;

        public ReviewForm()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            ShowInTaskbar = true;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            KeyPreview = true;
            BackColor = PopupTheme.Background;
            ForeColor = PopupTheme.TextPrimary;
            Text = "ScreenDict 复习";

            _formatLeft = CreateFormat(StringAlignment.Near, StringAlignment.Near);
            _formatCenter = CreateFormat(StringAlignment.Center, StringAlignment.Center);
            _formatRight = CreateFormat(StringAlignment.Far, StringAlignment.Near);
            _formatLeftMiddle = CreateFormat(StringAlignment.Near, StringAlignment.Center);
        }

        public event EventHandler<ReviewGradeEventArgs> GradeSubmitted;

        public event EventHandler<string> AudioRequested;

        public void ShowSession(VocabItem[] dueItems, int dailyNewUsed, int dailyNewLimit, int dailyReviewUsed,
            int dailyReviewLimit)
        {
            _items = dueItems == null ? new VocabItem[0] : (VocabItem[])dueItems.Clone();
            _index = 0;
            _answered = false;
            _submitting = false;
            _finished = false;
            _pendingQuality = 0;
            _error = "";
            _audioStatus = "";
            _defsScroll = 0;
            _hover = 0;
            _countAgain = 0;
            _countFuzzy = 0;
            _countKnown = 0;
            _dailyNewUsed = Math.Max(0, dailyNewUsed);
            _dailyNewLimit = Math.Max(0, dailyNewLimit);
            _dailyReviewUsed = Math.Max(0, dailyReviewUsed);
            _dailyReviewLimit = Math.Max(0, dailyReviewLimit);

            if (!IsHandleCreated) CreateHandle();
            _dpi = PopupNative.GetDpiForWindowSafe(Handle);
            _scale = Math.Max(0.5f, _dpi / 96f);
            if (_fonts == null) _fonts = new PopupFonts(_scale);
            _fonts.Rebuild(_scale);

            ClientSize = new Size(S(640), S(480));
            if (!Visible) Show();
            Activate();
            RelayoutSafe();
            Invalidate();
        }

        public void OnGradePersisted(bool success, string errorMessage = "")
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool, string>(OnGradePersisted), success, errorMessage);
                return;
            }
            if (!_submitting) return;

            _submitting = false;
            if (!success)
            {
                _error = string.IsNullOrEmpty(errorMessage) ? "保存失败，请重试" : errorMessage;
                RelayoutSafe();
                Invalidate();
                return;
            }

            _error = "";
            if (_pendingQuality <= 1) _countAgain++;
            else if (_pendingQuality <= 3) _countFuzzy++;
            else _countKnown++;

            _pendingQuality = 0;
            _index++;
            _answered = false;
            _defsScroll = 0;
            _audioStatus = "";
            if (_index >= _items.Length)
            {
                _finished = true;
                _index = _items.Length;
            }
            RelayoutSafe();
            Invalidate();
        }

        public void SetAudioStatus(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(SetAudioStatus), message);
                return;
            }
            _audioStatus = message ?? "";
            Invalidate();
        }

        private static StringFormat CreateFormat(StringAlignment horizontal, StringAlignment vertical)
        {
            var format = new StringFormat(StringFormat.GenericTypographic);
            format.FormatFlags |= StringFormatFlags.NoWrap;
            format.Alignment = horizontal;
            format.LineAlignment = vertical;
            return format;
        }

        private void EnsureMeasure()
        {
            if (_measureGraphics != null) return;
            _measureBitmap = new Bitmap(1, 1);
            _measureGraphics = Graphics.FromImage(_measureBitmap);
            _measureGraphics.SmoothingMode = SmoothingMode.AntiAlias;
            _measureGraphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        }

        private void EnsureFonts()
        {
            if (_fonts == null) _fonts = new PopupFonts(_scale);
            _fonts.Rebuild(_scale);
        }

        private void RelayoutSafe()
        {
            if (!IsHandleCreated || ClientSize.Width <= 0) return;
            EnsureMeasure();
            EnsureFonts();
            Relayout(_measureGraphics);
        }

        private int S(int logical)
        {
            int value = (int)Math.Round(logical * _scale);
            return value < 1 ? 1 : value;
        }

        private static int LineHeight(Graphics g, Font font)
        {
            int height = (int)Math.Ceiling(g.MeasureString("国Ag", font, PointF.Empty, PopupTheme.LineFormat).Height);
            return Math.Max(height, font.Height);
        }

        private void Relayout(Graphics g)
        {
            EnsureFonts();
            int width = ClientSize.Width;
            int height = ClientSize.Height;
            int pad = S(26);
            _pad = pad;
            int inner = Math.Max(0, width - pad * 2);
            int titleLine = LineHeight(g, _fonts.Title);
            int smallLine = LineHeight(g, _fonts.BodySmall);
            int hintLine = LineHeight(g, _fonts.Hint);

            _titleRect = new Rectangle(pad, pad, Math.Max(S(60), inner - S(200)), titleLine);
            _quotaRect = new Rectangle(pad + S(60), pad, Math.Max(0, inner - S(60)), titleLine);
            _progressRect = new Rectangle(pad, pad + titleLine + S(2), inner, smallLine);
            _headerBottom = _progressRect.Bottom + S(10);

            int hintTop = height - S(12) - hintLine;
            _hintRect = new Rectangle(pad, hintTop, Math.Max(0, inner / 2), hintLine);
            _audioStatusRect = new Rectangle(pad + inner / 2, hintTop, Math.Max(0, inner - inner / 2), hintLine);
            _closeRect = new Rectangle(width - pad - S(112), height - pad - S(38), S(112), S(38));
            _answerRect = Rectangle.Empty;
            _grade1Rect = Rectangle.Empty;
            _grade2Rect = Rectangle.Empty;
            _grade3Rect = Rectangle.Empty;
            _submitRect = Rectangle.Empty;
            _defsLabelRect = Rectangle.Empty;
            _defsRect = Rectangle.Empty;
            _errorRect = Rectangle.Empty;
            _contextRect = Rectangle.Empty;
            _audioRect = Rectangle.Empty;
            _bigWordRect = Rectangle.Empty;
            _phoneRect = Rectangle.Empty;
            _defsContentHeight = 0;

            if (_items.Length == 0 || _finished || _index >= _items.Length || _index < 0) return;

            VocabItem item = _items[_index];
            int bigLine = LineHeight(g, _fonts.Big);
            int bodyLine = LineHeight(g, _fonts.Body);
            int y = _headerBottom + S(18);
            int audioSize = S(38);

            _bigWordRect = new Rectangle(pad, y, Math.Max(0, inner - audioSize - S(12)), bigLine);
            _audioRect = new Rectangle(width - pad - audioSize, y + (bigLine - audioSize) / 2, audioSize, audioSize);
            y += bigLine + S(2);

            _phoneRect = new Rectangle(pad, y, inner, smallLine);
            y += smallLine + S(8);

            if (item != null && !string.IsNullOrEmpty(item.Context))
            {
                List<string> lines = PopupTheme.Wrap(g, item.Context, _fonts.BodySmall, inner - S(12), 3);
                int contextHeight = lines.Count * smallLine + S(4);
                _contextRect = new Rectangle(pad, y, inner, contextHeight);
                y += contextHeight + S(12);
            }

            int gradeHeight = S(44);
            int gradeTop = hintTop - S(12) - gradeHeight;
            int gap = S(10);
            int gradeWidth = Math.Max(S(60), (inner - gap * 2) / 3);
            _grade1Rect = new Rectangle(pad, gradeTop, gradeWidth, gradeHeight);
            _grade2Rect = new Rectangle(pad + gradeWidth + gap, gradeTop, gradeWidth, gradeHeight);
            _grade3Rect = new Rectangle(pad + (gradeWidth + gap) * 2, gradeTop,
                Math.Max(S(60), inner - (gradeWidth + gap) * 2), gradeHeight);
            _submitRect = new Rectangle(pad, gradeTop, inner, gradeHeight);
            _errorRect = new Rectangle(pad, gradeTop - S(24), inner, S(20));

            if (!_answered)
            {
                int answerTop = Math.Min(y + S(4), gradeTop - S(56));
                _answerRect = new Rectangle((width - S(236)) / 2, answerTop, S(236), S(40));
                return;
            }

            _defsLabelRect = new Rectangle(pad, y, inner, LineHeight(g, _fonts.Section));
            y += _defsLabelRect.Height + S(4);
            int defsBottom = gradeTop - S(10) - (_error.Length > 0 ? S(24) : 0);
            _defsRect = new Rectangle(pad, y, inner, Math.Max(0, defsBottom - y));

            int contentY = 0;
            if (item != null && item.Definitions != null && item.Definitions.Length > 0)
            {
                int defWidth = Math.Max(S(60), _defsRect.Width - S(12));
                foreach (string definition in item.Definitions)
                {
                    if (string.IsNullOrEmpty(definition)) continue;
                    List<string> lines = PopupTheme.Wrap(g, "·  " + definition, _fonts.Body, defWidth, 0);
                    contentY += lines.Count * bodyLine + S(3) + S(4);
                }
            }
            _defsContentHeight = contentY;
            int maxScroll = Math.Max(0, _defsContentHeight - _defsRect.Height);
            if (_defsScroll > maxScroll) _defsScroll = maxScroll;
            if (_defsScroll < 0) _defsScroll = 0;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            EnsureFonts();
            Relayout(e.Graphics);

            Graphics g = e.Graphics;
            PopupTheme.Prepare(g);
            g.Clear(PopupTheme.Background);

            PaintHeader(g);
            if (_items.Length == 0)
            {
                PaintEmpty(g);
            }
            else if (_finished)
            {
                PaintFinished(g);
            }
            else
            {
                PaintCard(g);
            }
            PaintFooter(g);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Painted in OnPaint.
        }

        private void PaintHeader(Graphics g)
        {
            using (var brush = new SolidBrush(PopupTheme.TextPrimary))
            {
                g.DrawString("复习", _fonts.Title, brush, _titleRect, _formatLeft);
            }

            string quota = "今日新卡 " + _dailyNewUsed + "/" + _dailyNewLimit + "   ·   今日复习 " +
                           _dailyReviewUsed + "/" + _dailyReviewLimit;
            using (var brush = new SolidBrush(PopupTheme.Hint))
            {
                g.DrawString(PopupTheme.Ellipsize(g, quota, _fonts.BodySmall, _quotaRect.Width), _fonts.BodySmall,
                    brush, _quotaRect, _formatRight);
            }

            string progress;
            if (_items.Length == 0) progress = "0 / 0";
            else if (_finished) progress = "已完成 " + _items.Length + " 张";
            else progress = "第 " + (_index + 1) + " / " + _items.Length + " 张";

            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                g.DrawString(progress, _fonts.BodySmall, brush, _progressRect, _formatLeft);
            }
            using (var pen = new Pen(PopupTheme.Divider))
            {
                g.DrawLine(pen, _pad, _headerBottom, ClientSize.Width - _pad, _headerBottom);
            }
        }

        private void PaintCard(Graphics g)
        {
            VocabItem item = _items[_index];
            if (item == null) return;

            using (var brush = new SolidBrush(PopupTheme.TextPrimary))
            {
                g.DrawString(PopupTheme.Ellipsize(g, item.Word, _fonts.Big, _bigWordRect.Width), _fonts.Big,
                    brush, _bigWordRect, _formatLeft);
            }

            string phone = string.IsNullOrEmpty(item.Phone) ? "" : "/" + item.Phone.Trim('/') + "/";
            if (phone.Length > 0)
            {
                using (var brush = new SolidBrush(PopupTheme.TextSecondary))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, phone, _fonts.BodySmall, _phoneRect.Width),
                        _fonts.BodySmall, brush, _phoneRect, _formatLeft);
                }
            }

            DrawIconButton(g, _audioRect, 6, PopupTheme.TextSecondary);

            if (_contextRect.Height > 0)
            {
                using (var brush = new SolidBrush(Color.FromArgb(210, PopupTheme.Accent)))
                {
                    g.FillRectangle(brush, _contextRect.X, _contextRect.Y + S(2), S(3), _contextRect.Height - S(4));
                }
                List<string> lines = PopupTheme.Wrap(g, item.Context, _fonts.BodySmall,
                    _contextRect.Width - S(12), 3);
                int lineHeight = LineHeight(g, _fonts.BodySmall);
                using (var brush = new SolidBrush(PopupTheme.TextSecondary))
                {
                    int y = _contextRect.Y + S(3);
                    foreach (string line in lines)
                    {
                        g.DrawString(line, _fonts.BodySmall, brush,
                            new RectangleF(_contextRect.X + S(12), y, _contextRect.Width - S(12), lineHeight),
                            _formatLeft);
                        y += lineHeight;
                    }
                }
            }

            if (!_answered)
            {
                DrawButton(g, _answerRect, "显示答案  (Space / Enter)", PopupTheme.Accent, Color.White,
                    _hover == 1, true);
                return;
            }

            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                g.DrawString("释义", _fonts.Section, brush, _defsLabelRect, _formatLeft);
            }

            if (_defsRect.Height > 0)
            {
                g.SetClip(_defsRect, CombineMode.Intersect);
                int lineHeight = LineHeight(g, _fonts.Body);
                int y = _defsRect.Top - _defsScroll;
                int defWidth = Math.Max(S(60), _defsRect.Width - S(12));
                using (var brush = new SolidBrush(PopupTheme.TextPrimary))
                {
                    if (item.Definitions == null || item.Definitions.Length == 0)
                    {
                        using (var hintBrush = new SolidBrush(PopupTheme.Hint))
                        {
                            g.DrawString("暂无释义", _fonts.Body, hintBrush, new RectangleF(_defsRect.X, y, defWidth,
                                lineHeight), _formatLeft);
                        }
                    }
                    else
                    {
                        foreach (string definition in item.Definitions)
                        {
                            if (string.IsNullOrEmpty(definition)) continue;
                            List<string> lines = PopupTheme.Wrap(g, "·  " + definition, _fonts.Body, defWidth, 0);
                            foreach (string line in lines)
                            {
                                g.DrawString(line, _fonts.Body, brush,
                                    new RectangleF(_defsRect.X, y, defWidth, lineHeight), _formatLeft);
                                y += lineHeight;
                            }
                            y += S(3) + S(4);
                        }
                    }
                }
                g.ResetClip();
                PaintDefsScrollbar(g);
            }

            if (_error.Length > 0)
            {
                using (var brush = new SolidBrush(PopupTheme.Error))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, _error, _fonts.BodySmall, _errorRect.Width),
                        _fonts.BodySmall, brush, _errorRect, _formatLeft);
                }
            }

            if (_submitting)
            {
                DrawButton(g, _submitRect, "保存中...", PopupTheme.DisabledBackground, PopupTheme.Hint, false, false);
            }
            else
            {
                DrawButton(g, _grade1Rect, "1  重来", Color.FromArgb(252, 236, 236), PopupTheme.Error,
                    _hover == 2, true);
                DrawButton(g, _grade2Rect, "2  模糊", PopupTheme.ButtonBackground, PopupTheme.TextPrimary,
                    _hover == 3, true);
                DrawButton(g, _grade3Rect, "3  认识", PopupTheme.Accent, Color.White, _hover == 4, true);
            }
        }

        private void PaintEmpty(Graphics g)
        {
            int width = ClientSize.Width;
            int pad = _pad;
            int inner = width - pad * 2;
            int titleHeight = LineHeight(g, _fonts.Title);
            int bodyHeight = LineHeight(g, _fonts.Body);

            using (var brush = new SolidBrush(PopupTheme.TextPrimary))
            {
                g.DrawString("今日没有待复习单词", _fonts.Title, brush,
                    new RectangleF(pad, _headerBottom + S(60), inner, titleHeight * 2), _formatCenter);
            }
            string stats = "今日新卡 " + _dailyNewUsed + "/" + _dailyNewLimit +
                           "      今日复习 " + _dailyReviewUsed + "/" + _dailyReviewLimit;
            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                g.DrawString(stats, _fonts.Body, brush,
                    new RectangleF(pad, _headerBottom + S(60) + titleHeight * 2 + S(10), inner, bodyHeight),
                    _formatCenter);
            }
            DrawButton(g, _closeRect, "关闭", PopupTheme.ButtonBackground, PopupTheme.TextPrimary, _hover == 5, true);
        }

        private void PaintFinished(Graphics g)
        {
            int width = ClientSize.Width;
            int pad = _pad;
            int inner = width - pad * 2;
            int titleHeight = LineHeight(g, _fonts.Title);
            int bodyHeight = LineHeight(g, _fonts.Body);

            using (var brush = new SolidBrush(PopupTheme.TextPrimary))
            {
                g.DrawString("本轮复习完成", _fonts.Title, brush,
                    new RectangleF(pad, _headerBottom + S(70), inner, titleHeight * 2), _formatCenter);
            }
            string counts = "重来 " + _countAgain + "    模糊 " + _countFuzzy + "    认识 " + _countKnown;
            using (var brush = new SolidBrush(PopupTheme.TextSecondary))
            {
                g.DrawString(counts, _fonts.Body, brush,
                    new RectangleF(pad, _headerBottom + S(70) + titleHeight * 2 + S(12), inner, bodyHeight),
                    _formatCenter);
            }
            DrawButton(g, _closeRect, "关闭", PopupTheme.Accent, Color.White, _hover == 5, true);
        }

        private void PaintFooter(Graphics g)
        {
            string hint;
            if (_submitting) hint = "正在保存...";
            else if (_items.Length == 0 || _finished) hint = "Esc 关闭";
            else if (!_answered) hint = "Space / Enter 显示答案 · P 发音 · Esc 关闭";
            else hint = "1 重来 · 2 模糊 · 3 认识 · P 发音 · Esc 关闭";

            using (var brush = new SolidBrush(PopupTheme.Hint))
            {
                g.DrawString(PopupTheme.Ellipsize(g, hint, _fonts.Hint, _hintRect.Width), _fonts.Hint, brush,
                    _hintRect, _formatLeftMiddle);
            }

            if (!string.IsNullOrEmpty(_audioStatus))
            {
                using (var brush = new SolidBrush(PopupTheme.Accent))
                {
                    g.DrawString(PopupTheme.Ellipsize(g, _audioStatus, _fonts.Hint, _audioStatusRect.Width),
                        _fonts.Hint, brush, _audioStatusRect, _formatRight);
                }
            }
        }

        private void DrawButton(Graphics g, Rectangle rect, string text, Color fill, Color textColor, bool hover,
            bool enabled)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            Color actual = fill;
            if (hover && enabled) actual = Lighten(fill);
            if (!enabled) actual = PopupTheme.DisabledBackground;
            PopupTheme.FillRoundRect(g, rect, S(8), actual);
            using (var brush = new SolidBrush(!enabled ? PopupTheme.Hint : textColor))
            {
                g.DrawString(text, _fonts.Button, brush, rect, _formatCenter);
            }
        }

        private void DrawIconButton(Graphics g, Rectangle rect, int kind, Color color)
        {
            if (rect.Width <= 0 || rect.Height <= 0) return;
            Color fill = _hover == kind ? PopupTheme.ButtonHover : PopupTheme.ButtonBackground;
            PopupTheme.FillRoundRect(g, rect, S(8), fill);
            int icon = S(16);
            var box = new RectangleF(rect.X + (rect.Width - icon) / 2f, rect.Y + (rect.Height - icon) / 2f, icon, icon);
            PopupTheme.DrawSpeaker(g, box, color);
        }

        private static Color Lighten(Color color)
        {
            int r = Math.Min(255, color.R + 18);
            int g = Math.Min(255, color.G + 18);
            int b = Math.Min(255, color.B + 18);
            return Color.FromArgb(color.A, r, g, b);
        }

        private void PaintDefsScrollbar(Graphics g)
        {
            int max = _defsContentHeight - _defsRect.Height;
            if (max <= 0 || _defsRect.Height <= S(10)) return;

            int trackHeight = _defsRect.Height;
            int thumbHeight = Math.Max(S(20), (int)(trackHeight * (_defsRect.Height / (float)_defsContentHeight)));
            if (thumbHeight > trackHeight) thumbHeight = trackHeight;
            int thumbTop = _defsRect.Top + (int)((trackHeight - thumbHeight) * (_defsScroll / (float)max));
            var thumb = new Rectangle(_defsRect.Right - S(4), thumbTop, S(3), thumbHeight);
            PopupTheme.FillRoundRect(g, thumb, S(2), Color.FromArgb(210, PopupTheme.Hint));
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!IsHandleCreated) return;
            RelayoutSafe();
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (e.KeyCode == Keys.Escape)
            {
                Hide();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (_items.Length == 0 || _finished) return;

            if (e.KeyCode == Keys.P && !e.Control && !e.Alt)
            {
                RaiseAudioRequested();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (!_answered)
            {
                if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
                {
                    RevealAnswer();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                return;
            }

            if (_submitting) return;

            int quality = 0;
            if (e.KeyCode == Keys.D1 || e.KeyCode == Keys.NumPad1) quality = 1;
            else if (e.KeyCode == Keys.D2 || e.KeyCode == Keys.NumPad2) quality = 3;
            else if (e.KeyCode == Keys.D3 || e.KeyCode == Keys.NumPad3) quality = 5;

            if (quality != 0)
            {
                SubmitGrade(quality);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if ((e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) && _defsContentHeight > _defsRect.Height)
            {
                ScrollDefinitions(e.KeyCode == Keys.Up ? -S(40) : S(40));
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            EnsureMeasure();
            Relayout(_measureGraphics);

            if (_items.Length == 0 || _finished)
            {
                if (_closeRect.Contains(e.Location)) Hide();
                return;
            }

            if (_audioRect.Contains(e.Location))
            {
                RaiseAudioRequested();
                return;
            }

            if (!_answered)
            {
                if (_answerRect.Contains(e.Location)) RevealAnswer();
                return;
            }

            if (_submitting) return;

            if (_grade1Rect.Contains(e.Location)) SubmitGrade(1);
            else if (_grade2Rect.Contains(e.Location)) SubmitGrade(3);
            else if (_grade3Rect.Contains(e.Location)) SubmitGrade(5);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hover = 0;
            if (_items.Length == 0 || _finished)
            {
                if (_closeRect.Contains(e.Location)) hover = 5;
            }
            else
            {
                if (_audioRect.Contains(e.Location)) hover = 6;
                else if (!_answered && _answerRect.Contains(e.Location)) hover = 1;
                else if (_answered && !_submitting && _grade1Rect.Contains(e.Location)) hover = 2;
                else if (_answered && !_submitting && _grade2Rect.Contains(e.Location)) hover = 3;
                else if (_answered && !_submitting && _grade3Rect.Contains(e.Location)) hover = 4;
            }

            if (hover != _hover)
            {
                _hover = hover;
                Cursor = hover != 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover != 0)
            {
                _hover = 0;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!_answered || _defsContentHeight <= _defsRect.Height || e.Delta == 0) return;
            ScrollDefinitions(e.Delta > 0 ? -S(40) : S(40));
        }

        private void ScrollDefinitions(int delta)
        {
            int max = Math.Max(0, _defsContentHeight - _defsRect.Height);
            int next = _defsScroll + delta;
            if (next < 0) next = 0;
            if (next > max) next = max;
            if (next == _defsScroll) return;
            _defsScroll = next;
            Invalidate();
        }

        private void RevealAnswer()
        {
            if (_answered || _items.Length == 0 || _finished) return;
            _answered = true;
            _error = "";
            RelayoutSafe();
            Invalidate();
        }

        private void SubmitGrade(int quality)
        {
            if (!_answered || _submitting || _finished || _items.Length == 0) return;
            if (quality != 1 && quality != 3 && quality != 5) return;

            VocabItem item = _items[_index];
            _submitting = true;
            _pendingQuality = quality;
            _error = "";
            RelayoutSafe();
            Invalidate();

            EventHandler<ReviewGradeEventArgs> handler = GradeSubmitted;
            if (handler != null)
            {
                handler(this, new ReviewGradeEventArgs(item == null ? "" : item.Word, quality, DateTime.Now));
            }
        }

        private void RaiseAudioRequested()
        {
            if (_items.Length == 0 || _finished || _index < 0 || _index >= _items.Length) return;
            VocabItem item = _items[_index];
            if (item == null || string.IsNullOrEmpty(item.Word)) return;
            EventHandler<string> handler = AudioRequested;
            if (handler != null) handler(this, item.Word);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != PopupNative.WM_DPICHANGED || !IsHandleCreated) return;

            int dpi = PopupNative.GetDpiForWindowSafe(Handle);
            if (dpi == _dpi) return;
            _dpi = dpi;
            _scale = Math.Max(0.5f, _dpi / 96f);
            EnsureFonts();
            ClientSize = new Size(S(640), S(480));
            RelayoutSafe();
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_fonts != null)
                {
                    _fonts.Dispose();
                    _fonts = null;
                }
                if (_measureGraphics != null)
                {
                    _measureGraphics.Dispose();
                    _measureGraphics = null;
                }
                if (_measureBitmap != null)
                {
                    _measureBitmap.Dispose();
                    _measureBitmap = null;
                }
                if (_formatLeft != null)
                {
                    _formatLeft.Dispose();
                    _formatLeft = null;
                }
                if (_formatCenter != null)
                {
                    _formatCenter.Dispose();
                    _formatCenter = null;
                }
                if (_formatRight != null)
                {
                    _formatRight.Dispose();
                    _formatRight = null;
                }
                if (_formatLeftMiddle != null)
                {
                    _formatLeftMiddle.Dispose();
                    _formatLeftMiddle = null;
                }
            }
            base.Dispose(disposing);
        }
    }
}