using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ScreenDict.App
{
    /// <summary>
    /// Hidden message window: owns the global hotkeys, the temporary Esc-cancel hook
    /// used while a lookup is in flight, the MCI notify sink and the UI post queue.
    /// </summary>
    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        public const int ModAlt = 0x0001;
        public const int ModControl = 0x0002;
        public const int ModShift = 0x0004;
        public const int ModNoRepeat = 0x4000;

        public const int ErrorHotkeyTaken = 1409;

        private const int WmHotkey = 0x0312;
        private const int WmCancelRequest = 0x8000 + 0x21;
        private const int WmRunUi = 0x8000 + 0x22;
        private const int WmEndEscSwallow = 0x8000 + 0x23;
        private const int WmMciNotify = 0x03B9;

        private const int WhKeyboardLl = 13;
        private const int HcAction = 0;
        private const int VkEscape = 0x1B;
        private const int WmKeyDown = 0x0100;
        private const int WmKeyUp = 0x0101;
        private const int WmSysKeyDown = 0x0104;
        private const int WmSysKeyUp = 0x0105;
        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;
        private const int VkLWin = 0x5B;
        private const int VkRWin = 0x5C;
        private const int EscSwallowTimeoutMs = 800;

        private static IntPtr _hookHandle;
        private static HookProc _hookProc;
        private static HotkeyWindow _hookOwner;

        private readonly List<int> _registered = new List<int>();
        private readonly Queue<Action> _uiQueue = new Queue<Action>();
        private readonly Timer _escTimer;
        private bool _cancelArmed;
        private bool _swallowingEsc;
        private bool _disposed;

        public HotkeyWindow()
        {
            _escTimer = new Timer();
            _escTimer.Interval = EscSwallowTimeoutMs;
            _escTimer.Tick += OnEscSwallowTimeout;

            var cp = new CreateParams();
            cp.Caption = "ScreenDict.Message";
            cp.X = 0;
            cp.Y = 0;
            cp.Width = 0;
            cp.Height = 0;
            cp.Style = 0;
            CreateHandle(cp);
        }

        public event Action<int> HotkeyPressed;
        public event Action CancelRequested;
        public event Action<int, int> MciNotified;

        public int LastError { get; private set; }

        public bool TryRegister(int id, int modifiers, int virtualKey)
        {
            LastError = 0;
            if (Handle == IntPtr.Zero) { LastError = -1; return false; }
            if (!NativeMethods.RegisterHotKey(Handle, id, modifiers | ModNoRepeat, virtualKey))
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }
            _registered.Add(id);
            return true;
        }

        public void UnregisterAll()
        {
            if (Handle == IntPtr.Zero) { _registered.Clear(); return; }
            foreach (int id in _registered) NativeMethods.UnregisterHotKey(Handle, id);
            _registered.Clear();
        }

        /// <summary>Swallows Escape while a lookup is in flight so Esc cancels before the popup paints.</summary>
        public void ArmCancel()
        {
            if (_disposed) return;
            _escTimer.Stop();
            _swallowingEsc = false;
            _cancelArmed = true;
            if (_hookHandle != IntPtr.Zero) return;
            _hookOwner = this;
            if (_hookProc == null) _hookProc = HookCallback;
            _hookHandle = NativeMethods.SetWindowsHookEx(WhKeyboardLl, _hookProc, NativeMethods.GetModuleHandle(null), 0);
        }

        /// <summary>
        /// Stops intercepting Esc. While a pressed Esc is still being swallowed (the KEYUP has not
        /// arrived yet) the hook stays installed so the release is not leaked into the app below.
        /// </summary>
        public void DisarmCancel()
        {
            _cancelArmed = false;
            if (!_swallowingEsc) Unhook();
        }

        /// <summary>Marshals a callback onto the UI thread (this window lives there).</summary>
        public void Post(Action action)
        {
            if (action == null) return;
            if (_disposed || Handle == IntPtr.Zero)
            {
                if (_disposed) return;
                action();
                return;
            }
            lock (_uiQueue) _uiQueue.Enqueue(action);
            NativeMethods.PostMessage(Handle, WmRunUi, IntPtr.Zero, IntPtr.Zero);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WmHotkey:
                    Action<int> hotkey = HotkeyPressed;
                    if (hotkey != null) hotkey(m.WParam.ToInt32());
                    return;
                case WmCancelRequest:
                    Action cancel = CancelRequested;
                    if (cancel != null) cancel();
                    return;
                case WmEndEscSwallow:
                    _escTimer.Stop();
                    _swallowingEsc = false;
                    Unhook();
                    return;
                case WmMciNotify:
                    Action<int, int> notified = MciNotified;
                    if (notified != null) notified(m.WParam.ToInt32(), m.LParam.ToInt32());
                    return;
                case WmRunUi:
                    DrainUiQueue();
                    return;
            }
            base.WndProc(ref m);
        }

        private void DrainUiQueue()
        {
            while (true)
            {
                Action next;
                lock (_uiQueue)
                {
                    if (_uiQueue.Count == 0) return;
                    next = _uiQueue.Dequeue();
                }
                try { next(); }
                catch (Exception ex) { CrashLog.Write(null, ex); }
            }
        }

        private static IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code != HcAction) return NativeMethods.CallNextHookEx(_hookHandle, code, wParam, lParam);

            HotkeyWindow owner = _hookOwner;
            if (owner == null || owner.Handle == IntPtr.Zero) return NativeMethods.CallNextHookEx(_hookHandle, code, wParam, lParam);

            // Every non-Esc key goes straight through.
            if (Marshal.ReadInt32(lParam) != VkEscape) return NativeMethods.CallNextHookEx(_hookHandle, code, wParam, lParam);

            int message = wParam.ToInt32();
            bool down = message == WmKeyDown || message == WmSysKeyDown;
            bool up = message == WmKeyUp || message == WmSysKeyUp;
            if (!down && !up) return NativeMethods.CallNextHookEx(_hookHandle, code, wParam, lParam);

            if (down)
            {
                // Already swallowing the first press: eat the auto-repeats too.
                if (owner._swallowingEsc) return (IntPtr)1;
                if (!owner._cancelArmed) return NativeMethods.CallNextHookEx(_hookHandle, code, wParam, lParam);
                // Ctrl+Shift+Esc (Task Manager) and similar chords belong to the system.
                if (ModifierDown()) return NativeMethods.CallNextHookEx(_hookHandle, code, wParam, lParam);

                owner._swallowingEsc = true;
                owner._cancelArmed = false;
                owner._escTimer.Stop();
                owner._escTimer.Start();
                NativeMethods.PostMessage(owner.Handle, WmCancelRequest, IntPtr.Zero, IntPtr.Zero);
                return (IntPtr)1;
            }

            // KEYUP: swallow the release that belongs to an Esc we already ate.
            if (owner._swallowingEsc)
            {
                NativeMethods.PostMessage(owner.Handle, WmEndEscSwallow, IntPtr.Zero, IntPtr.Zero);
                return (IntPtr)1;
            }
            return NativeMethods.CallNextHookEx(_hookHandle, code, wParam, lParam);
        }

        private static bool ModifierDown()
        {
            return IsDown(VkControl) || IsDown(VkMenu) || IsDown(VkShift) || IsDown(VkLWin) || IsDown(VkRWin);
        }

        private static bool IsDown(int virtualKey)
        {
            return (NativeMethods.GetAsyncKeyState(virtualKey) & 0x8000) != 0;
        }

        /// <summary>Safety net for the rare lost KEYUP that would otherwise leave the hook armed.</summary>
        private void OnEscSwallowTimeout(object sender, EventArgs e)
        {
            _escTimer.Stop();
            _swallowingEsc = false;
            Unhook();
        }

        private static void Unhook()
        {
            if (_hookHandle == IntPtr.Zero) return;
            NativeMethods.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
            _hookOwner = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _escTimer.Stop();
            _escTimer.Dispose();
            _cancelArmed = false;
            _swallowingEsc = false;
            Unhook();
            UnregisterAll();

            if (Handle != IntPtr.Zero) DestroyHandle();
            lock (_uiQueue) _uiQueue.Clear();
        }

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        private static class NativeMethods
        {
            [DllImport("user32.dll", SetLastError = true)]
            public static extern bool RegisterHotKey(IntPtr window, int id, int modifiers, int virtualKey);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern bool UnregisterHotKey(IntPtr window, int id);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern IntPtr SetWindowsHookEx(int hookId, HookProc proc, IntPtr module, uint threadId);

            [DllImport("user32.dll", SetLastError = true)]
            public static extern bool UnhookWindowsHookEx(IntPtr hook);

            [DllImport("user32.dll")]
            public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

            [DllImport("user32.dll")]
            public static extern short GetAsyncKeyState(int virtualKey);

            [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr GetModuleHandle(string moduleName);
        }
    }

    /// <summary>Small "change hotkey" dialog: press the wanted chord, then Save.</summary>
    internal sealed class HotkeyDialog : Form
    {
        private readonly Label _combo;
        private readonly Label _hint;
        private readonly Font _baseFont;
        private readonly Font _comboFont;
        private int _modifiers;
        private int _virtualKey;

        public HotkeyDialog(int modifiers, int virtualKey)
        {
            _modifiers = modifiers;
            _virtualKey = virtualKey;

            Text = "修改快捷键";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(360, 148);
            KeyPreview = true;
            _baseFont = new Font("Segoe UI", 9f);
            Font = _baseFont;

            var instruction = new Label
            {
                Text = "按下新的快捷键组合（需包含 Ctrl、Alt 或 Shift）",
                Bounds = new Rectangle(16, 14, 328, 20)
            };
            _comboFont = new Font("Segoe UI", 14f, FontStyle.Bold);
            _combo = new Label
            {
                Bounds = new Rectangle(16, 40, 328, 44),
                BorderStyle = BorderStyle.FixedSingle,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = _comboFont
            };
            _hint = new Label
            {
                Bounds = new Rectangle(16, 90, 328, 18),
                ForeColor = Color.DimGray,
                Text = "建议使用字母、数字或功能键"
            };
            var save = new Button { Text = "保存", Bounds = new Rectangle(186, 114, 76, 26), DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "取消", Bounds = new Rectangle(268, 114, 76, 26), DialogResult = DialogResult.Cancel };

            Controls.Add(instruction);
            Controls.Add(_combo);
            Controls.Add(_hint);
            Controls.Add(save);
            Controls.Add(cancel);
            AcceptButton = save;
            CancelButton = cancel;
            UpdateComboText();
        }

        public int Modifiers { get { return _modifiers; } }
        public int VirtualKey { get { return _virtualKey; } }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                try { _baseFont.Dispose(); } catch (Exception) { }
                try { _comboFont.Dispose(); } catch (Exception) { }
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            if (e.KeyCode == Keys.Escape) return;
            if (e.KeyCode == Keys.Enter)
            {
                if (_virtualKey != 0) DialogResult = DialogResult.OK;
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.ControlKey || e.KeyCode == Keys.Menu || e.KeyCode == Keys.ShiftKey) return;

            int mods = 0;
            if (e.Alt) mods |= HotkeyWindow.ModAlt;
            if (e.Control) mods |= HotkeyWindow.ModControl;
            if (e.Shift) mods |= HotkeyWindow.ModShift;

            e.Handled = true;
            e.SuppressKeyPress = true;

            if (mods == 0)
            {
                _hint.Text = "组合键必须包含 Ctrl、Alt 或 Shift";
                return;
            }

            _modifiers = mods;
            _virtualKey = (int)e.KeyCode;
            _hint.Text = "点击“保存”应用新快捷键";
            UpdateComboText();
        }

        private void UpdateComboText()
        {
            var parts = new List<string>(4);
            if ((_modifiers & HotkeyWindow.ModControl) != 0) parts.Add("Ctrl");
            if ((_modifiers & HotkeyWindow.ModAlt) != 0) parts.Add("Alt");
            if ((_modifiers & HotkeyWindow.ModShift) != 0) parts.Add("Shift");
            if ((_modifiers & 8) != 0) parts.Add("Win");
            parts.Add(DescribeKey(_virtualKey));
            _combo.Text = string.Join(" + ", parts.ToArray());
        }

        private static string DescribeKey(int vk)
        {
            if (vk == 0) return "未设置";
            Keys key = (Keys)vk;
            if (key >= Keys.D0 && key <= Keys.D9) return ((char)('0' + (vk - (int)Keys.D0))).ToString();
            if (key >= Keys.NumPad0 && key <= Keys.NumPad9) return "Num " + (vk - (int)Keys.NumPad0);
            return key.ToString();
        }
    }
}