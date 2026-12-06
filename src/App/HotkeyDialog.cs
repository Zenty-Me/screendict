using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ScreenDict.App
{
    /// <summary>Tone of the reserved feedback banner below the hotkey card.</summary>
    internal enum HotkeyDialogTone
    {
        Info,
        Error,
        Warning
    }

    /// <summary>
    /// Plain surface of the hotkey editor. It deliberately carries no WPF type, so the dialog
    /// can be constructed and compiled without loading PresentationCore/PresentationFramework.
    /// </summary>
    internal interface IHotkeyDialogView : IDisposable
    {
        Control Host { get; }
        bool HasKeyboardFocus { get; }

        /// <summary>Window client size in physical pixels for the given monitor DPI.</summary>
        Size MeasurePixels(int dpi);

        void SetChords(string captureChord, string captureHint, string quickChord, string quickHint, bool legacy);
        void SetRecording(int slot);
        void FocusSlot(int slot);
        void SetStatus(string text, HotkeyDialogTone tone);
        void SetBusy(bool busy);
        void ApplyCorners(IntPtr hwnd);

        event Action<int> SlotActivated;
        event Action<int> SlotFocusLost;
        event Action RestoreRequested;
        event Action SaveRequested;
        event Action CancelRequested;
        event Action EscapeRequested;
        event Action<HotkeyChord> ChordEntered;
    }

    /// <summary>
    /// Dual-hotkey editor (capture + quick lookup). The WinForms form keeps the modal lifecycle,
    /// recording, validation and the async apply transaction; the visual tree lives in
    /// HotkeyDialogView and is created lazily so startup never touches WPF.
    /// </summary>
    internal sealed class HotkeyDialog : Form
    {
        private const int WmDpiChanged = 0x02E0;
        private const int SlotNone = -1;
        private const int SlotCapture = 0;
        private const int SlotQuick = 1;
        private const string IdleHint = "快捷键修改后点击“保存”生效。";

        private readonly Func<HotkeyChord, HotkeyChord, Task<HotkeyApplyResult>> _applyAsync;
        private readonly HotkeyWindow _hotkeyWindow;
        private readonly bool _legacy;
        private readonly HotkeyChord[] _chords = new HotkeyChord[2];

        private IHotkeyDialogView _view;
        private int _dpi = 96;
        private int _recordingSlot = SlotNone;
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
            // Same porcelain surface as the WPF tree, so the first paint never flashes gray.
            BackColor = ScreenDict.UI.Popup.PopupTheme.FooterBackground;
        }

        public int Modifiers { get { return _chords[SlotCapture].Modifiers; } }
        public int VirtualKey { get { return _chords[SlotCapture].VirtualKey; } }

        // ------------------------------------------------------------------ presentation

        /// <summary>
        /// Built once per handle. The nested factory is never inlined, which keeps the WPF
        /// implementation types out of this class's JIT for the normal startup path.
        /// </summary>
        private static class ViewFactory
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static IHotkeyDialogView Create()
            {
                return new HotkeyDialogView();
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _dpi = HotkeyDialogNative.GetDpiForWindowSafe(Handle);
            CreateView();
        }

        private void CreateView()
        {
            _view = ViewFactory.Create();
            _view.SlotActivated += OnSlotActivated;
            _view.SlotFocusLost += OnSlotFocusLost;
            _view.RestoreRequested += OnRestoreDefaults;
            _view.SaveRequested += OnSaveRequested;
            _view.CancelRequested += OnCancelClicked;
            _view.EscapeRequested += OnEscapeRequested;
            _view.ChordEntered += OnChordEntered;
            _view.ApplyCorners(Handle);

            Control host = _view.Host;
            host.Dock = DockStyle.Fill;
            Controls.Add(host);

            UpdateSlotText();
            _view.SetStatus(IdleHint, HotkeyDialogTone.Info);
            _view.SetBusy(false);
            ApplySize();
        }

        private void ApplySize()
        {
            if (_view == null) return;
            Control host = _view.Host;
            // Touching Handle makes the island's rendering source exist, so MeasurePixels sees the
            // scale it will really render with.
            if (host != null && !host.IsHandleCreated && host.Handle == IntPtr.Zero) return;
            Size pixels = _view.MeasurePixels(_dpi);
            if (pixels.Width <= 0 || pixels.Height <= 0 || ClientSize == pixels) return;
            ClientSize = pixels;
            PerformLayout();
        }

        protected override void WndProc(ref Message m)
        {
            // Let WinForms update DeviceDpi first: ElementHost only relearns the scale through
            // WinForms' DPI notifications, so swallowing this message leaves the WPF island stale.
            base.WndProc(ref m);
            if (m.Msg != WmDpiChanged) return;

            int dpi = (int)(m.WParam.ToInt64() & 0xFFFF);
            if (dpi <= 0) dpi = HotkeyDialogNative.GetDpiForWindowSafe(Handle);
            if (dpi <= 0) return;

            _dpi = dpi;
            ApplySize();

            var suggested = (NativeRect)Marshal.PtrToStructure(m.LParam, typeof(NativeRect));
            if (suggested.Right > suggested.Left && suggested.Bottom > suggested.Top)
            {
                Location = new Point(suggested.Left, suggested.Top);
            }
            Invalidate(true);

            // WinForms recalculates the non-client metrics of the new monitor after this message, which
            // would leave a blank strip at the bottom. Re-apply once that has happened.
            if (IsHandleCreated) BeginInvoke((Action)ApplySize);
        }

        // ------------------------------------------------------------------ lifecycle

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            AttachRecording();
            if (_view != null) _view.FocusSlot(SlotCapture);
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
                if (_view != null)
                {
                    _view.Dispose();
                    _view = null;
                }
            }
            base.Dispose(disposing);
        }

        private void AttachRecording()
        {
            if (_hotkeyWindow == null || _recordingAttached) return;
            _hotkeyWindow.ChordRecorded += OnChordRecorded;
            // Hotkeys stay paused for the whole modal dialog; otherwise Alt+Z would fire a
            // capture behind it. Recorded presses still reach ChordRecorded while paused.
            _hotkeyWindow.SetRecordingMode(true);
            _recordingAttached = true;
        }

        private void DetachRecording()
        {
            if (_hotkeyWindow == null) return;
            _recordingSlot = SlotNone;
            if (_recordingAttached)
            {
                _hotkeyWindow.ChordRecorded -= OnChordRecorded;
                _recordingAttached = false;
            }
            _hotkeyWindow.SetRecordingMode(false);
        }

        // ------------------------------------------------------------------ keyboard

        /// <summary>
        /// Fallback path for the rare case the WPF tree lost keyboard focus; the view normally
        /// forwards the same semantic requests.
        /// </summary>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled || _view == null || _view.HasKeyboardFocus) return;

            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                OnEscapeRequested();
                return;
            }

            if (e.KeyCode == Keys.Enter && (e.Modifiers & (Keys.Control | Keys.Alt | Keys.Shift)) == 0)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                OnSaveRequested();
                return;
            }

            if (e.KeyCode == Keys.None || HotkeyChord.IsModifierKey((int)e.KeyCode)) return;
            if (_recordingSlot == SlotNone) return;

            int modifiers = 0;
            if (e.Control) modifiers |= HotkeyWindow.ModControl;
            if (e.Alt) modifiers |= HotkeyWindow.ModAlt;
            if (e.Shift) modifiers |= HotkeyWindow.ModShift;

            e.Handled = true;
            e.SuppressKeyPress = true;
            OnChordEntered(new HotkeyChord(modifiers, (int)e.KeyCode));
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            if (_view != null)
            {
                if (key == Keys.Tab)
                {
                    if (!_view.HasKeyboardFocus)
                    {
                        _view.FocusSlot(_recordingSlot == SlotNone ? SlotCapture : _recordingSlot);
                        return true;
                    }
                    return false;
                }
                if (key == Keys.Enter && (keyData & (Keys.Control | Keys.Alt)) == 0)
                {
                    OnSaveRequested();
                    return true;
                }
                if (key == Keys.Escape)
                {
                    OnEscapeRequested();
                    return true;
                }
            }
            return base.ProcessDialogKey(keyData);
        }

        // ------------------------------------------------------------------ view events

        private void OnSlotActivated(int slot)
        {
            if (_applying || _view == null) return;
            if (_legacy) slot = SlotCapture;
            if (slot != SlotCapture && slot != SlotQuick) return;

            if (_recordingSlot == slot)
            {
                SetRecording(SlotNone);
                _view.SetStatus(IdleHint, HotkeyDialogTone.Info);
                return;
            }

            SetRecording(slot);
            _view.FocusSlot(slot);
            _view.SetStatus("请按下新的组合键，需包含 Ctrl、Alt 或 Shift。", HotkeyDialogTone.Info);
        }

        private void OnSlotFocusLost(int slot)
        {
            if (_applying || _recordingSlot != slot || _view == null) return;
            SetRecording(SlotNone);
            _view.SetStatus(IdleHint, HotkeyDialogTone.Info);
        }

        private void OnEscapeRequested()
        {
            if (_applying || _view == null) return;

            if (_recordingSlot != SlotNone)
            {
                SetRecording(SlotNone);
                _view.SetStatus("已取消录制。", HotkeyDialogTone.Info);
                return;
            }

            DialogResult = DialogResult.Cancel;
            Close();
        }

        private void OnCancelClicked()
        {
            if (_applying) return;
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private void OnChordEntered(HotkeyChord chord)
        {
            if (_applying || _recordingSlot == SlotNone) return;

            if (!chord.IsValid)
            {
                if (_view != null)
                {
                    _view.SetStatus("组合键必须包含 Ctrl、Alt 或 Shift，请按住修饰键再按其他键。", HotkeyDialogTone.Error);
                }
                return;
            }

            RecordChord(chord);
        }

        private void OnChordRecorded(HotkeyChord chord)
        {
            if (_applying || _recordingSlot == SlotNone || !chord.IsValid) return;
            RecordChord(chord);
        }

        private void RecordChord(HotkeyChord chord)
        {
            int slot = _recordingSlot;
            if (slot == SlotNone) return;

            _chords[slot] = chord;
            UpdateSlotText();
            SetRecording(SlotNone);
            if (_view != null)
            {
                _view.SetStatus("已记录 " + chord.Format() + "，点击“保存”应用。", HotkeyDialogTone.Info);
                _view.FocusSlot(slot);
            }
        }

        private void SetRecording(int slot)
        {
            _recordingSlot = slot;
            if (_view != null) _view.SetRecording(slot);
        }

        // ------------------------------------------------------------------ commands

        private void OnRestoreDefaults()
        {
            if (_applying || _view == null) return;

            _chords[SlotCapture] = new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Z);
            _chords[SlotQuick] = new HotkeyChord(HotkeyWindow.ModAlt, (int)Keys.Q);
            UpdateSlotText();
            SetRecording(SlotNone);
            _view.FocusSlot(SlotCapture);
            _view.SetStatus(_legacy
                ? "已恢复默认快捷键（Alt+Z），点击“保存”应用。"
                : "已恢复默认快捷键（Alt+Z / Alt+Q），点击“保存”应用。", HotkeyDialogTone.Info);
        }

        private async void OnSaveRequested()
        {
            if (_applying || _view == null) return;

            HotkeyChord capture = _chords[SlotCapture];
            HotkeyChord quick = _chords[SlotQuick];

            string error;
            if (!ValidateChords(capture, quick, out error))
            {
                SetRecording(SlotNone);
                _view.SetStatus(error, HotkeyDialogTone.Error);
                return;
            }

            if (_applyAsync == null)
            {
                DialogResult = DialogResult.OK;
                Close();
                return;
            }

            _applying = true;
            SetRecording(SlotNone);
            _view.SetBusy(true);
            _view.SetStatus("正在应用快捷键…", HotkeyDialogTone.Info);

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
            if (_view == null || IsDisposed) return;
            _view.SetBusy(false);

            if (result == null) result = HotkeyApplyResult.Fail("应用快捷键失败，请重试。");

            if (!result.Applied)
            {
                _view.SetStatus(string.IsNullOrEmpty(result.Error) ? "应用快捷键失败，请重试。" : result.Error, HotkeyDialogTone.Error);
                return;
            }

            if (!string.IsNullOrEmpty(result.Warning))
            {
                _view.SetStatus(result.Warning, HotkeyDialogTone.Warning);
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

        private void UpdateSlotText()
        {
            if (_view == null) return;
            _view.SetChords(
                _chords[SlotCapture].Format(),
                DerivedHint(),
                _chords[SlotQuick].Format(),
                "按下后直接弹出查词输入框",
                _legacy);
        }

        private string DerivedHint()
        {
            HotkeyChord capture = _chords[SlotCapture];
            if (!capture.IsValid) return "自动派生强制整句快捷键";
            if ((capture.Modifiers & HotkeyWindow.ModShift) != 0) return "已包含 Shift，不派生强制整句";
            return "自动派生强制整句：" + capture.WithShift().Format();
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