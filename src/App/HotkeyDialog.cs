using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenDict.App
{
    /// <summary>
    /// Dual-hotkey editor (capture + quick lookup). Per-monitor V2 DPI aware: every metric is a
    /// logical pixel value scaled by the current DPI and all fonts use GraphicsUnit.Pixel, so the
    /// layout is identical at 100/125/150/200%.
    /// </summary>
    internal sealed class HotkeyDialog : Form
    {
        private const int WmDpiChanged = 0x02E0;
        private const int SlotCapture = 0;
        private const int SlotQuick = 1;

        private readonly Func<HotkeyChord, HotkeyChord, Task<HotkeyApplyResult>> _applyAsync;
        private readonly HotkeyWindow _hotkeyWindow;
        private readonly bool _legacy;
        private readonly HotkeyChord[] _chords = new HotkeyChord[2];
        private readonly HotkeySlot _captureSlot;
        private readonly HotkeySlot _quickSlot;
        private readonly Label _instruction;
        private readonly Label _status;
        private readonly Button _restore;
        private readonly Button _save;
        private readonly Button _cancel;

        private Font _fontBody;
        private Font _fontCaption;
        private Font _fontSmall;
        private Font _fontChord;
        private Font _fontButton;

        private int _dpi = 96;
        private float _scale = 1f;
        private int _activeSlot;
        private bool _applying;
        private bool _recordingAttached;

        public HotkeyDialog(HotkeyChord capture, HotkeyChord quick,
            Func<HotkeyChord, HotkeyChord, Task<HotkeyApplyResult>> applyAsync,
            HotkeyWindow hotkeyWindow = null)
            : this(capture, quick, applyAsync, hotkeyWindow, false)
        {
        }

        /// <summary>Temporary single-hotkey overload kept so TrayContext compiles until Wave 3.</summary>
        public HotkeyDialog(int modifiers, int virtualKey)
            : this(new HotkeyChord(modifiers, virtualKey), new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Q), null, null, true)
        {
        }

        private HotkeyDialog(HotkeyChord capture, HotkeyChord quick,
            Func<HotkeyChord, HotkeyChord, Task<HotkeyApplyResult>> applyAsync,
            HotkeyWindow hotkeyWindow, bool legacy)
        {
            _applyAsync = applyAsync;
            _hotkeyWindow = hotkeyWindow;
            _legacy = legacy;
            _chords[SlotCapture] = capture.IsValid ? capture : new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Z);
            _chords[SlotQuick] = quick.IsValid ? quick : new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Q);

            Text = "快捷键设置";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ShowIcon = false;
            HelpButton = false;
            KeyPreview = true;

            _instruction = new Label();
            _instruction.AutoSize = false;
            _instruction.UseMnemonic = false;
            _instruction.Text = "点击一个输入框，然后按下新的组合键（需包含 Ctrl、Alt 或 Shift）。Tab 切换输入框。";

            _captureSlot = new HotkeySlot();
            _captureSlot.Caption = "截屏翻译快捷键";
            _captureSlot.Activated += delegate { SetActiveSlot(SlotCapture); };

            _quickSlot = new HotkeySlot();
            _quickSlot.Caption = "快捷查词框快捷键";
            _quickSlot.SubText = "按下后直接弹出查词输入框";
            _quickSlot.Activated += delegate { SetActiveSlot(SlotQuick); };
            _quickSlot.Visible = !_legacy;

            _status = new Label();
            _status.AutoSize = false;
            _status.UseMnemonic = false;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _status.ForeColor = StatusColor.Info;

            _restore = new Button();
            _restore.Text = "恢复默认";
            _restore.Click += OnRestoreDefaults;

            _save = new Button();
            _save.Text = "保存";
            _save.Click += OnSaveClick;

            _cancel = new Button();
            _cancel.Text = "取消";
            _cancel.DialogResult = DialogResult.Cancel;

            AcceptButton = _save;
            CancelButton = _cancel;

            Controls.Add(_instruction);
            Controls.Add(_captureSlot);
            Controls.Add(_quickSlot);
            Controls.Add(_status);
            Controls.Add(_restore);
            Controls.Add(_save);
            Controls.Add(_cancel);

            UpdateSlotText();
            SetStatus(_legacy
                ? "按下新的快捷键组合，然后点击“保存”。"
                : "两个快捷键不能相同，快速查词框不能占用自动派生的强制整句组合。", StatusColor.Info);
        }

        public int Modifiers { get { return _chords[SlotCapture].Modifiers; } }
        public int VirtualKey { get { return _chords[SlotCapture].VirtualKey; } }

        // ------------------------------------------------------------------ DPI + layout

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _dpi = HotkeyDialogNative.GetDpiForWindowSafe(Handle);
            _scale = Math.Max(0.5f, _dpi / 96f);
            RebuildFonts();
            Relayout();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmDpiChanged)
            {
                int dpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                if (dpi <= 0) dpi = HotkeyDialogNative.GetDpiForWindowSafe(Handle);
                if (dpi > 0)
                {
                    _dpi = dpi;
                    _scale = Math.Max(0.5f, _dpi / 96f);
                    RebuildFonts();
                    Relayout();

                    var suggested = (NativeRect)Marshal.PtrToStructure(m.LParam, typeof(NativeRect));
                    if (suggested.Right > suggested.Left && suggested.Bottom > suggested.Top)
                    {
                        Location = new Point(suggested.Left, suggested.Top);
                    }
                    Invalidate(true);
                }
                return;
            }
            base.WndProc(ref m);
        }

        private void RebuildFonts()
        {
            DisposeFonts();
            _fontBody = CreateFont("Microsoft YaHei UI", 12f, FontStyle.Regular);
            _fontCaption = CreateFont("Microsoft YaHei UI", 12.5f, FontStyle.Bold);
            _fontSmall = CreateFont("Microsoft YaHei UI", 11f, FontStyle.Regular);
            _fontChord = CreateFont("Segoe UI", 17f, FontStyle.Bold);
            _fontButton = CreateFont("Microsoft YaHei UI", 12f, FontStyle.Regular);

            Font = _fontBody;
            _instruction.Font = _fontBody;
            _status.Font = _fontBody;
            _restore.Font = _fontButton;
            _save.Font = _fontButton;
            _cancel.Font = _fontButton;

            _captureSlot.CaptionFont = _fontCaption;
            _captureSlot.ChordFont = _fontChord;
            _captureSlot.SubFont = _fontSmall;
            _quickSlot.CaptionFont = _fontCaption;
            _quickSlot.ChordFont = _fontChord;
            _quickSlot.SubFont = _fontSmall;
        }

        private Font CreateFont(string family, float pixels, FontStyle style)
        {
            return new Font(family, Math.Max(1f, pixels * _scale), style, GraphicsUnit.Pixel);
        }

        private void Relayout()
        {
            if (_fontBody == null) return;

            SuspendLayout();

            int pad = S(18);
            int width = S(520);
            int inner = width - pad * 2;
            int inset = S(10);
            int gap = inset / 2;
            int slotHeight = inset * 2 + _fontCaption.Height + _fontChord.Height + _fontSmall.Height + gap;

            _instruction.SetBounds(pad, pad, inner, _fontBody.Height + S(2));

            int y = _instruction.Bottom + S(10);
            _captureSlot.Inset = inset;
            _captureSlot.SetBounds(pad, y, inner, slotHeight);
            y = _captureSlot.Bottom + S(8);

            if (!_legacy)
            {
                _quickSlot.Inset = inset;
                _quickSlot.SetBounds(pad, y, inner, slotHeight);
                y = _quickSlot.Bottom + S(8);
            }
            else
            {
                _quickSlot.SetBounds(0, 0, 0, 0);
            }

            int statusHeight = MeasureStatusHeight(inner);
            _status.SetBounds(pad, y, inner, statusHeight);
            y = _status.Bottom + S(12);

            int buttonWidth = S(96);
            int buttonHeight = S(32);
            _restore.SetBounds(pad, y, buttonWidth, buttonHeight);
            _cancel.SetBounds(width - pad - buttonWidth, y, buttonWidth, buttonHeight);
            _save.SetBounds(_cancel.Left - S(8) - buttonWidth, y, buttonWidth, buttonHeight);
            y += buttonHeight + pad;

            ClientSize = new Size(width, y);
            ResumeLayout(true);
            PerformLayout();
        }

        private int MeasureStatusHeight(int width)
        {
            int minimum = _fontBody.Height * 2 + S(4);
            string text = _status.Text;
            if (string.IsNullOrEmpty(text)) return minimum;

            Size measured = TextRenderer.MeasureText(text, _status.Font,
                new Size(Math.Max(1, width), int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
            return Math.Max(minimum, measured.Height + S(4));
        }

        /// <summary>Scaled logical pixel value.</summary>
        private int S(int logical)
        {
            int value = (int)Math.Round(logical * _scale);
            return value < 1 ? 1 : value;
        }

        // ------------------------------------------------------------------ lifecycle

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            AttachRecording();
            SetActiveSlot(SlotCapture);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_applying)
            {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            DetachRecording();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DetachRecording();
                DisposeFonts();
            }
            base.Dispose(disposing);
        }

        private void AttachRecording()
        {
            if (_hotkeyWindow == null || _recordingAttached) return;
            _hotkeyWindow.ChordRecorded += OnChordRecorded;
            _hotkeyWindow.SetRecordingMode(true);
            _recordingAttached = true;
        }

        private void DetachRecording()
        {
            if (_hotkeyWindow == null) return;
            if (_recordingAttached)
            {
                _hotkeyWindow.ChordRecorded -= OnChordRecorded;
                _recordingAttached = false;
            }
            _hotkeyWindow.SetRecordingMode(false);
        }

        private void DisposeFonts()
        {
            DisposeFont(_fontBody);
            DisposeFont(_fontCaption);
            DisposeFont(_fontSmall);
            DisposeFont(_fontChord);
            DisposeFont(_fontButton);
            _fontBody = null;
            _fontCaption = null;
            _fontSmall = null;
            _fontChord = null;
            _fontButton = null;
        }

        private static void DisposeFont(Font font)
        {
            if (font == null) return;
            try { font.Dispose(); }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------ keyboard

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled) return;

            if (_applying)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }

            // Lone modifiers are not a chord; swallow them so they never reach another control.
            if (e.KeyCode == Keys.None || HotkeyChord.IsModifierKey((int)e.KeyCode)) return;

            int modifiers = 0;
            if (e.Control) modifiers |= HotkeyWindow.ModControl;
            if (e.Alt) modifiers |= HotkeyWindow.ModAlt;
            if (e.Shift) modifiers |= HotkeyWindow.ModShift;

            e.Handled = true;
            e.SuppressKeyPress = true;

            if (modifiers == 0)
            {
                SetStatus("组合键必须包含 Ctrl、Alt 或 Shift，请按住修饰键再按其他键。", StatusColor.Error);
                return;
            }

            RecordChord(new HotkeyChord(modifiers, (int)e.KeyCode));
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;

            if (key == Keys.Tab)
            {
                if (!_legacy && (keyData & (Keys.Control | Keys.Alt)) == 0)
                    SetActiveSlot(_activeSlot == SlotCapture ? SlotQuick : SlotCapture);
                return true;
            }

            // Modifier+Enter is a recordable chord, not the default button.
            if ((key == Keys.Enter || key == Keys.Return) && (keyData & (Keys.Control | Keys.Alt)) != 0)
                return false;

            return base.ProcessDialogKey(keyData);
        }

        private void SetActiveSlot(int slot)
        {
            if (_legacy) slot = SlotCapture;
            if (slot != SlotCapture && slot != SlotQuick) slot = SlotCapture;
            if (slot == SlotQuick && _legacy) slot = SlotCapture;

            _activeSlot = slot;
            _captureSlot.Active = slot == SlotCapture;
            _quickSlot.Active = slot == SlotQuick;
            _captureSlot.Invalidate();
            _quickSlot.Invalidate();

            HotkeySlot target = slot == SlotCapture ? _captureSlot : _quickSlot;
            if (target.CanFocus && !target.Focused) target.Focus();
        }

        private void OnChordRecorded(HotkeyChord chord)
        {
            if (_applying || !chord.IsValid) return;
            RecordChord(chord);
        }

        private void RecordChord(HotkeyChord chord)
        {
            _chords[_activeSlot] = chord;
            UpdateSlotText();
            SetStatus("已记录 " + chord.Format() + "，点击“保存”应用。", StatusColor.Info);
        }

        // ------------------------------------------------------------------ commands

        private void OnRestoreDefaults(object sender, EventArgs e)
        {
            _chords[SlotCapture] = new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Z);
            _chords[SlotQuick] = new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Q);
            UpdateSlotText();
            SetActiveSlot(SlotCapture);
            SetStatus("已恢复默认快捷键（Alt+Z / Alt+Q），点击“保存”应用。", StatusColor.Info);
        }

        private async void OnSaveClick(object sender, EventArgs e)
        {
            if (_applying) return;

            HotkeyChord capture = _chords[SlotCapture];
            HotkeyChord quick = _chords[SlotQuick];

            string error;
            if (!ValidateChords(capture, quick, out error))
            {
                SetStatus(error, StatusColor.Error);
                return;
            }

            if (_applyAsync == null)
            {
                DialogResult = DialogResult.OK;
                Close();
                return;
            }

            int slotBeforeApply = _activeSlot;
            _applying = true;
            SetBusy(true);
            SetStatus("正在应用快捷键…", StatusColor.Info);

            HotkeyApplyResult result;
            try
            {
                result = await _applyAsync(capture, quick);
            }
            catch (Exception ex)
            {
                result = HotkeyApplyResult.Fail("应用快捷键时出现异常：" + ex.Message);
            }

            _applying = false;
            SetBusy(false);
            // Disabling the buttons moves the focus, which must not silently switch the recorder slot.
            SetActiveSlot(slotBeforeApply);

            if (result == null) result = HotkeyApplyResult.Fail("应用快捷键失败，请重试。");

            if (!result.Applied)
            {
                SetStatus(string.IsNullOrEmpty(result.Error) ? "应用快捷键失败，请重试。" : result.Error, StatusColor.Error);
                return;
            }

            if (!string.IsNullOrEmpty(result.Warning))
            {
                SetStatus(result.Warning, StatusColor.Warning);
                MessageBox.Show(this, result.Warning, "快捷键已更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            DialogResult = DialogResult.OK;
            Close();
        }

        private bool ValidateChords(HotkeyChord capture, HotkeyChord quick, out string error)
        {
            error = string.Empty;

            if (!capture.IsValid)
            {
                error = "截屏翻译快捷键必须包含 Ctrl、Alt 或 Shift，并且不能只是修饰键。";
                return false;
            }

            if (_legacy) return true;

            if (!quick.IsValid)
            {
                error = "快捷查词框快捷键必须包含 Ctrl、Alt 或 Shift，并且不能只是修饰键。";
                return false;
            }

            if (capture.Equals(quick))
            {
                error = "截屏翻译快捷键与快捷查词框快捷键不能相同。";
                return false;
            }

            if ((capture.Modifiers & HotkeyWindow.ModShift) == 0 && quick.Equals(capture.WithShift()))
            {
                error = "快捷查词框快捷键 " + quick.Format() + " 与自动派生的强制整句快捷键冲突，请更换。";
                return false;
            }

            return true;
        }

        private void SetBusy(bool busy)
        {
            _restore.Enabled = !busy;
            _save.Enabled = !busy;
            _cancel.Enabled = !busy;
            _captureSlot.Enabled = !busy;
            _quickSlot.Enabled = !busy;
        }

        private void SetStatus(string text, Color color)
        {
            _status.Text = text ?? string.Empty;
            _status.ForeColor = color;
            Relayout();
        }

        private void UpdateSlotText()
        {
            _captureSlot.ChordText = _chords[SlotCapture].Format();
            _captureSlot.SubText = DerivedHint();
            _quickSlot.ChordText = _chords[SlotQuick].Format();
            _captureSlot.Invalidate();
            _quickSlot.Invalidate();
        }

        private string DerivedHint()
        {
            HotkeyChord capture = _chords[SlotCapture];
            if (!capture.IsValid) return "自动派生强制整句快捷键";
            if ((capture.Modifiers & HotkeyWindow.ModShift) != 0) return "已包含 Shift，不派生强制整句";
            return "自动派生强制整句：" + capture.WithShift().Format();
        }

        private static class StatusColor
        {
            public static readonly Color Info = Color.FromArgb(88, 88, 88);
            public static readonly Color Error = Color.FromArgb(190, 24, 24);
            public static readonly Color Warning = Color.FromArgb(168, 104, 0);
        }

        // ------------------------------------------------------------------ slot control

        /// <summary>Focusable hotkey slot: caption, chord and hint, highlighted while active.</summary>
        private sealed class HotkeySlot : Control
        {
            private static readonly Color BorderIdle = Color.FromArgb(202, 202, 202);
            private static readonly Color BorderActive = Color.FromArgb(0, 120, 215);
            private static readonly Color BackIdle = Color.FromArgb(250, 250, 250);
            private static readonly Color BackActive = Color.FromArgb(236, 246, 255);
            private static readonly Color TextStrong = Color.FromArgb(28, 28, 28);
            private static readonly Color TextWeak = Color.FromArgb(118, 118, 118);
            private static readonly Color Placeholder = Color.FromArgb(150, 150, 150);

            public string Caption = string.Empty;
            public string SubText = string.Empty;
            public string ChordText = string.Empty;
            public bool Active;
            public int Inset = 10;

            public Font CaptionFont;
            public Font ChordFont;
            public Font SubFont;

            public event EventHandler Activated;

            public HotkeySlot()
            {
                SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                TabStop = true;
                Cursor = Cursors.Hand;
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (!Focused) Focus();
                RaiseActivated();
            }

            protected override void OnEnter(EventArgs e)
            {
                base.OnEnter(e);
                RaiseActivated();
                Invalidate();
            }

            protected override void OnLeave(EventArgs e)
            {
                base.OnLeave(e);
                Invalidate();
            }

            private void RaiseActivated()
            {
                EventHandler handler = Activated;
                if (handler != null) handler(this, EventArgs.Empty);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                bool active = Active || Focused;

                using (var back = new SolidBrush(active ? BackActive : BackIdle))
                {
                    g.FillRectangle(back, ClientRectangle);
                }

                using (var pen = new Pen(active ? BorderActive : BorderIdle, active ? 2f : 1f))
                {
                    Rectangle border = ClientRectangle;
                    border.Width -= 1;
                    border.Height -= 1;
                    g.DrawRectangle(pen, border);
                }

                if (CaptionFont == null || ChordFont == null || SubFont == null) return;

                int inset = Math.Max(1, Inset);
                int gap = inset / 2;
                int width = Math.Max(1, Width - inset * 2);
                int y = inset;

                DrawText(g, Caption, CaptionFont, new Rectangle(inset, y, width, CaptionFont.Height), TextWeak);
                y += CaptionFont.Height + gap;

                bool hasChord = !string.IsNullOrEmpty(ChordText);
                DrawText(g, hasChord ? ChordText : "按下组合键…", ChordFont,
                    new Rectangle(inset, y, width, ChordFont.Height), hasChord ? TextStrong : Placeholder);

                int subY = Height - inset - SubFont.Height;
                DrawText(g, SubText, SubFont, new Rectangle(inset, subY, width, SubFont.Height), TextWeak);
            }

            private static void DrawText(Graphics g, string text, Font font, Rectangle bounds, Color color)
            {
                if (string.IsNullOrEmpty(text) || bounds.Width <= 0 || bounds.Height <= 0) return;
                TextRenderer.DrawText(g, text, font, bounds, color,
                    TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine
                    | TextFormatFlags.VerticalCenter);
            }
        }

        // ------------------------------------------------------------------ native

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private static class HotkeyDialogNative
        {
            [DllImport("user32.dll")]
            public static extern uint GetDpiForWindow(IntPtr hwnd);

            /// <summary>GetDpiForWindow when available (Win10 1607+); 96 otherwise.</summary>
            public static int GetDpiForWindowSafe(IntPtr hwnd)
            {
                if (hwnd == IntPtr.Zero) return 96;
                try
                {
                    uint dpi = GetDpiForWindow(hwnd);
                    return dpi == 0 ? 96 : (int)dpi;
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
        }
    }
}