using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace ScreenDict.App
{
    /// <summary>
    /// One global hotkey chord (modifiers + virtual key). MOD_NOREPEAT is stripped so it is
    /// never persisted, compared or rendered.
    /// </summary>
    internal struct HotkeyChord : IEquatable<HotkeyChord>
    {
        private const int VkShift = 0x10;
        private const int VkControl = 0x11;
        private const int VkMenu = 0x12;
        private const int VkLWin = 0x5B;
        private const int VkRWin = 0x5C;
        private const int VkLShift = 0xA0;
        private const int VkRShift = 0xA1;
        private const int VkLControl = 0xA2;
        private const int VkRControl = 0xA3;
        private const int VkLMenu = 0xA4;
        private const int VkRMenu = 0xA5;

        private readonly int _modifiers;
        private readonly int _virtualKey;

        public HotkeyChord(int modifiers, int virtualKey)
        {
            _modifiers = modifiers & ~HotkeyWindow.ModNoRepeat;
            _virtualKey = virtualKey;
        }

        public int Modifiers { get { return _modifiers; } }
        public int VirtualKey { get { return _virtualKey; } }

        /// <summary>Win/Win-key chords are rejected on purpose: the OS owns most of them.</summary>
        public bool IsValid
        {
            get
            {
                return (_modifiers & (HotkeyWindow.ModAlt | HotkeyWindow.ModControl | HotkeyWindow.ModShift)) != 0
                    && _virtualKey != 0
                    && !IsModifierKey(_virtualKey);
            }
        }

        public HotkeyChord WithShift()
        {
            return new HotkeyChord(_modifiers | HotkeyWindow.ModShift, _virtualKey);
        }

        public static bool IsModifierKey(int virtualKey)
        {
            return virtualKey == VkShift || virtualKey == VkControl || virtualKey == VkMenu
                || virtualKey == VkLShift || virtualKey == VkRShift
                || virtualKey == VkLControl || virtualKey == VkRControl
                || virtualKey == VkLMenu || virtualKey == VkRMenu
                || virtualKey == VkLWin || virtualKey == VkRWin;
        }

        public bool Equals(HotkeyChord other)
        {
            return _modifiers == other._modifiers && _virtualKey == other._virtualKey;
        }

        public override bool Equals(object obj)
        {
            return obj is HotkeyChord && Equals((HotkeyChord)obj);
        }

        public override int GetHashCode()
        {
            return (_modifiers * 397) ^ _virtualKey;
        }

        public static bool operator ==(HotkeyChord left, HotkeyChord right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(HotkeyChord left, HotkeyChord right)
        {
            return !left.Equals(right);
        }

        /// <summary>e.g. "Alt+Z", "Ctrl+Shift+Q".</summary>
        public string Format()
        {
            var text = new StringBuilder();
            if ((_modifiers & HotkeyWindow.ModControl) != 0) text.Append("Ctrl+");
            if ((_modifiers & HotkeyWindow.ModAlt) != 0) text.Append("Alt+");
            if ((_modifiers & HotkeyWindow.ModShift) != 0) text.Append("Shift+");
            if ((_modifiers & HotkeyWindow.ModWin) != 0) text.Append("Win+");
            text.Append(DescribeKey(_virtualKey));
            return text.ToString();
        }

        public override string ToString()
        {
            return Format();
        }

        private static string DescribeKey(int virtualKey)
        {
            if (virtualKey == 0) return "无";
            if (virtualKey >= 'A' && virtualKey <= 'Z') return ((char)virtualKey).ToString();
            if (virtualKey >= '0' && virtualKey <= '9') return ((char)virtualKey).ToString();
            if (virtualKey >= 0x70 && virtualKey <= 0x87) return "F" + (virtualKey - 0x6F).ToString(CultureInfo.InvariantCulture);
            if (virtualKey >= 0x60 && virtualKey <= 0x69) return "Num" + (virtualKey - 0x60).ToString(CultureInfo.InvariantCulture);

            switch (virtualKey)
            {
                case 0x08: return "Backspace";
                case 0x09: return "Tab";
                case 0x0D: return "Enter";
                case 0x13: return "Pause";
                case 0x14: return "CapsLock";
                case 0x1B: return "Esc";
                case 0x20: return "Space";
                case 0x21: return "PgUp";
                case 0x22: return "PgDn";
                case 0x23: return "End";
                case 0x24: return "Home";
                case 0x25: return "Left";
                case 0x26: return "Up";
                case 0x27: return "Right";
                case 0x28: return "Down";
                case 0x2C: return "PrintScreen";
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
                case 0x6A: return "Num*";
                case 0x6B: return "Num+";
                case 0x6D: return "Num-";
                case 0x6E: return "Num.";
                case 0x6F: return "Num/";
                case 0x90: return "NumLock";
                case 0x91: return "ScrollLock";
                case 0xBA: return ";";
                case 0xBB: return "=";
                case 0xBC: return ",";
                case 0xBD: return "-";
                case 0xBE: return ".";
                case 0xBF: return "/";
                case 0xC0: return "`";
                case 0xDB: return "[";
                case 0xDC: return "\\";
                case 0xDD: return "]";
                case 0xDE: return "'";
            }

            Keys key = (Keys)virtualKey;
            string name = key.ToString();
            if (!string.IsNullOrEmpty(name) && name != virtualKey.ToString(CultureInfo.InvariantCulture)) return name;
            return "0x" + virtualKey.ToString("X2", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Outcome of staging a hotkey pair, including a warning when only part of it applied.</summary>
    internal sealed class HotkeyApplyResult
    {
        private HotkeyApplyResult(bool applied, string error, string warning)
        {
            Applied = applied;
            Error = error ?? string.Empty;
            Warning = warning ?? string.Empty;
        }

        public bool Applied { get; private set; }
        public string Error { get; private set; }
        public string Warning { get; private set; }

        public static HotkeyApplyResult Ok(string warning = "")
        {
            return new HotkeyApplyResult(true, string.Empty, warning);
        }

        public static HotkeyApplyResult Fail(string error)
        {
            return new HotkeyApplyResult(false, error, string.Empty);
        }
    }

    /// <summary>
    /// Hidden message window: owns the global hotkeys, the temporary Esc-cancel hook
    /// used while a lookup is in flight, the MCI notify sink and the UI post queue.
    /// </summary>
    internal sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        public const int ModAlt = 0x0001;
        public const int ModControl = 0x0002;
        public const int ModShift = 0x0004;
        public const int ModWin = 0x0008;
        public const int ModNoRepeat = 0x4000;

        public const int ErrorHotkeyTaken = 1409;

        public const int LogicalCapture = 1;
        public const int LogicalForceSentence = 2;
        public const int LogicalQuick = 3;

        private const int FirstPhysicalId = 100;
        private const int MaxPhysicalIdExclusive = 0xBFFF;

        private const int WmHotkey = 0x0312;
        private const int WmCancelRequest = 0x8000 + 0x21;
        private const int WmRunUi = 0x8000 + 0x22;
        private const int WmEndEscSwallow = 0x8000 + 0x23;
        private const int WmGenerationCancelRequest = 0x8000 + 0x24;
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

        private sealed class HotkeyBinding
        {
            public HotkeyChord Chord;
            public int LogicalId;
        }

        private readonly Dictionary<int, HotkeyBinding> _active = new Dictionary<int, HotkeyBinding>();
        private readonly Queue<Action> _uiQueue = new Queue<Action>();
        private readonly Timer _escTimer;
        private Dictionary<int, HotkeyBinding> _staged;
        private readonly List<int> _stagedNew = new List<int>();
        private int _nextPhysicalId = FirstPhysicalId;
        private bool _recording;
        private bool _cancelArmed;
        private bool _swallowingEsc;
        private bool _generationArmed;
        private IntPtr _cancelSource;
        private int _cancelGeneration;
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
        public event Action<HotkeyChord> ChordRecorded;
        public event Action<int> GenerationCancelRequested;

        public int LastError { get; private set; }

        /// <summary>Registers a chord under a caller-owned id (logical == physical for legacy callers).</summary>
        public bool TryRegister(int id, int modifiers, int virtualKey)
        {
            LastError = 0;
            if (Handle == IntPtr.Zero) { LastError = -1; return false; }

            if (_active.ContainsKey(id)) NativeMethods.UnregisterHotKey(Handle, id);
            _active.Remove(id);

            if (!NativeMethods.RegisterHotKey(Handle, id, modifiers | ModNoRepeat, virtualKey))
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }

            _active[id] = new HotkeyBinding
            {
                Chord = new HotkeyChord(modifiers, virtualKey),
                LogicalId = id
            };
            return true;
        }

        public void UnregisterAll()
        {
            DiscardStaged();
            if (Handle != IntPtr.Zero)
            {
                foreach (int id in _active.Keys) NativeMethods.UnregisterHotKey(Handle, id);
            }
            _active.Clear();
        }

        /// <summary>
        /// Registers one logical hotkey immediately (startup path): each chord can succeed or fail
        /// on its own, and the physical id table is shared with the staged/committed pairs.
        /// </summary>
        public bool TryRegisterLogical(int logicalId, HotkeyChord chord, out int errorCode)
        {
            errorCode = 0;
            LastError = 0;
            if (Handle == IntPtr.Zero || !chord.IsValid) { errorCode = -1; LastError = -1; return false; }

            foreach (KeyValuePair<int, HotkeyBinding> pair in _active)
            {
                if (pair.Value.LogicalId == logicalId && pair.Value.Chord.Equals(chord)) return true;
            }

            // A different logical role already owns this chord: fail instead of stealing its physical id.
            foreach (KeyValuePair<int, HotkeyBinding> pair in _active)
            {
                if (pair.Value.LogicalId != logicalId && pair.Value.Chord.Equals(chord))
                {
                    errorCode = ErrorHotkeyTaken;
                    LastError = ErrorHotkeyTaken;
                    return false;
                }
            }

            int physicalId = FindReusablePhysical(chord);
            if (physicalId == 0)
            {
                physicalId = AllocatePhysicalId(_active);
                if (physicalId == 0)
                {
                    errorCode = -1;
                    LastError = -1;
                    return false;
                }
                if (!NativeMethods.RegisterHotKey(Handle, physicalId, chord.Modifiers | ModNoRepeat, chord.VirtualKey))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    LastError = errorCode;
                    return false;
                }
            }

            int previous = FindLogicalPhysical(logicalId);
            if (previous != 0 && previous != physicalId)
            {
                NativeMethods.UnregisterHotKey(Handle, previous);
                _active.Remove(previous);
            }

            _active[physicalId] = new HotkeyBinding { Chord = chord, LogicalId = logicalId };
            return true;
        }

        /// <summary>
        /// Stages capture + quick (plus the derived Shift+capture) without touching the active
        /// registrations. The caller must CommitStaged or DiscardStaged afterwards.
        /// </summary>
        public HotkeyApplyResult TryStage(HotkeyChord capture, HotkeyChord quick)
        {
            DiscardStaged();

            if (!capture.IsValid)
                return HotkeyApplyResult.Fail("截屏翻译快捷键必须包含 Ctrl、Alt 或 Shift，并且不能只是修饰键。");
            if (!quick.IsValid)
                return HotkeyApplyResult.Fail("快捷查词框快捷键必须包含 Ctrl、Alt 或 Shift，并且不能只是修饰键。");
            if (capture.Equals(quick))
                return HotkeyApplyResult.Fail("截屏翻译快捷键与快捷查词框快捷键不能相同。");

            bool derive = (capture.Modifiers & ModShift) == 0;
            HotkeyChord derived = capture.WithShift();
            if (derive && quick.Equals(derived))
                return HotkeyApplyResult.Fail("快捷查词框快捷键与自动派生的强制整句快捷键 " + derived.Format() + " 冲突，请更换。");

            var next = new Dictionary<int, HotkeyBinding>(_active);
            foreach (KeyValuePair<int, HotkeyBinding> pair in _active)
            {
                if (IsManagedLogical(pair.Value.LogicalId)) next.Remove(pair.Key);
            }

            var fresh = new List<int>();
            int error;

            if (!StageOne(next, fresh, capture, LogicalCapture, out error))
            {
                RollbackFresh(fresh);
                return HotkeyApplyResult.Fail(DescribeFailure("截屏翻译快捷键", capture, error));
            }

            if (!StageOne(next, fresh, quick, LogicalQuick, out error))
            {
                RollbackFresh(fresh);
                return HotkeyApplyResult.Fail(DescribeFailure("快捷查词框快捷键", quick, error));
            }

            string warning = string.Empty;
            if (derive && !StageOne(next, fresh, derived, LogicalForceSentence, out error))
            {
                warning = "强制整句快捷键 " + derived.Format() + " 已被占用（错误码 "
                    + error.ToString(CultureInfo.InvariantCulture) + "），该快捷方式暂不可用。";
            }

            _staged = next;
            _stagedNew.AddRange(fresh);
            return HotkeyApplyResult.Ok(warning);
        }

        /// <summary>Promotes the staged mapping and unregisters physical ids the new map no longer uses.</summary>
        public void CommitStaged()
        {
            Dictionary<int, HotkeyBinding> staged = _staged;
            if (staged == null) return;

            _staged = null;
            _stagedNew.Clear();

            if (Handle != IntPtr.Zero)
            {
                foreach (int id in _active.Keys)
                {
                    if (!staged.ContainsKey(id)) NativeMethods.UnregisterHotKey(Handle, id);
                }
            }

            _active.Clear();
            foreach (KeyValuePair<int, HotkeyBinding> pair in staged) _active[pair.Key] = pair.Value;
        }

        /// <summary>Drops the staged mapping and unregisters only the physical ids it added.</summary>
        public void DiscardStaged()
        {
            if (_stagedNew.Count > 0 && Handle != IntPtr.Zero)
            {
                foreach (int id in _stagedNew)
                {
                    if (!_active.ContainsKey(id)) NativeMethods.UnregisterHotKey(Handle, id);
                }
            }
            _stagedNew.Clear();
            _staged = null;
        }

        /// <summary>
        /// While recording, WM_HOTKEY is routed to <see cref="ChordRecorded"/> instead of firing the
        /// action, so an already registered chord can be re-recorded inside the dialog.
        /// </summary>
        public void SetRecordingMode(bool recording)
        {
            _recording = recording;
        }

        public bool RecordingMode { get { return _recording; } }

        /// <summary>Swallows Escape while a lookup is in flight so Esc cancels before the popup paints.</summary>
        public void ArmCancel()
        {
            _generationArmed = false;
            _cancelSource = IntPtr.Zero;
            _cancelGeneration = 0;
            ArmCancelCore();
        }

        /// <summary>
        /// Esc-cancel scoped to the window that owns the lookup and its generation: Esc pressed while
        /// another window is in front is left to that window.
        /// </summary>
        public void ArmCancel(IntPtr sourceWindow, int generation)
        {
            _generationArmed = true;
            _cancelSource = sourceWindow;
            _cancelGeneration = generation;
            ArmCancelCore();
        }

        private void ArmCancelCore()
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
            _generationArmed = false;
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
                    DispatchHotkey(m.WParam.ToInt32());
                    return;
                case WmCancelRequest:
                    Action cancel = CancelRequested;
                    if (cancel != null) cancel();
                    return;
                case WmGenerationCancelRequest:
                    Action<int> generationCancel = GenerationCancelRequested;
                    if (generationCancel != null) generationCancel(m.WParam.ToInt32());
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

        private void DispatchHotkey(int physicalId)
        {
            HotkeyBinding binding;
            if (!_active.TryGetValue(physicalId, out binding) && (_staged == null || !_staged.TryGetValue(physicalId, out binding)))
            {
                // Unknown id: keep the pre-dialog behaviour for callers that registered externally.
                if (_recording) return;
                Action<int> legacy = HotkeyPressed;
                if (legacy != null) legacy(physicalId);
                return;
            }

            if (_recording)
            {
                Action<HotkeyChord> recorded = ChordRecorded;
                if (recorded != null) recorded(binding.Chord);
                return;
            }

            Action<int> pressed = HotkeyPressed;
            if (pressed != null) pressed(binding.LogicalId);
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

        private static bool IsManagedLogical(int logicalId)
        {
            return logicalId == LogicalCapture || logicalId == LogicalForceSentence || logicalId == LogicalQuick;
        }

        private int FindReusablePhysical(HotkeyChord chord)
        {
            foreach (KeyValuePair<int, HotkeyBinding> pair in _active)
            {
                if (pair.Value.Chord.Equals(chord)) return pair.Key;
            }
            return 0;
        }

        private int FindLogicalPhysical(int logicalId)
        {
            foreach (KeyValuePair<int, HotkeyBinding> pair in _active)
            {
                if (pair.Value.LogicalId == logicalId) return pair.Key;
            }
            return 0;
        }

        private bool StageOne(Dictionary<int, HotkeyBinding> next, List<int> fresh, HotkeyChord chord, int logicalId, out int error)
        {
            error = 0;

            int reusable = FindReusablePhysical(chord);
            if (reusable != 0)
            {
                next[reusable] = new HotkeyBinding { Chord = chord, LogicalId = logicalId };
                return true;
            }

            int physicalId = AllocatePhysicalId(next);
            if (physicalId == 0) { error = -1; return false; }
            if (!NativeMethods.RegisterHotKey(Handle, physicalId, chord.Modifiers | ModNoRepeat, chord.VirtualKey))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            next[physicalId] = new HotkeyBinding { Chord = chord, LogicalId = logicalId };
            fresh.Add(physicalId);
            return true;
        }

        private int AllocatePhysicalId(Dictionary<int, HotkeyBinding> next)
        {
            while (_nextPhysicalId < MaxPhysicalIdExclusive)
            {
                int id = _nextPhysicalId;
                _nextPhysicalId++;
                if (!_active.ContainsKey(id) && !next.ContainsKey(id)) return id;
            }
            return 0;
        }

        private void RollbackFresh(List<int> fresh)
        {
            if (Handle != IntPtr.Zero)
            {
                foreach (int id in fresh) NativeMethods.UnregisterHotKey(Handle, id);
            }
            fresh.Clear();
        }

        private static string DescribeFailure(string role, HotkeyChord chord, int error)
        {
            if (error == ErrorHotkeyTaken)
                return role + " " + chord.Format() + " 已被其他程序占用（错误码 " + ErrorHotkeyTaken.ToString(CultureInfo.InvariantCulture) + "）。";
            if (error < 0)
                return role + " " + chord.Format() + " 无法注册，请稍后重试。";
            return role + " " + chord.Format() + " 注册失败（错误码 " + error.ToString(CultureInfo.InvariantCulture) + "）。";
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
                // Generation-scoped: another window in front keeps its own Escape.
                if (owner._generationArmed
                    && (owner._cancelSource == IntPtr.Zero
                        || NativeMethods.GetForegroundWindow() != owner._cancelSource))
                    return NativeMethods.CallNextHookEx(_hookHandle, code, wParam, lParam);

                owner._swallowingEsc = true;
                owner._cancelArmed = false;
                owner._escTimer.Stop();
                owner._escTimer.Start();
                if (owner._generationArmed)
                {
                    NativeMethods.PostMessage(owner.Handle, WmGenerationCancelRequest, (IntPtr)owner._cancelGeneration, IntPtr.Zero);
                }
                else
                {
                    NativeMethods.PostMessage(owner.Handle, WmCancelRequest, IntPtr.Zero, IntPtr.Zero);
                }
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
            _generationArmed = false;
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

            [DllImport("user32.dll")]
            public static extern IntPtr GetForegroundWindow();

            [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            public static extern IntPtr GetModuleHandle(string moduleName);
        }
    }
}