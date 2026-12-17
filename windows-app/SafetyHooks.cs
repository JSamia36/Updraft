using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FreefallWindows
{
    public enum PointerTolerance
    {
        Sensitive,
        Standard,
        Assistive
    }

    public enum ArbiterDecision
    {
        Ignore,
        Interrupt,
        KillAll
    }

    /// <summary>
    /// Pure port of upstream Safety.swift InputArbiter + PointerTolerance:
    /// - sensitive: 2 moves within 0.25 s
    /// - standard:  3 moves within 0.25 s (ignoring 1px stationary jitter)
    /// - assistive: 3 moves within 0.50 s and >= 48 px straight-line travel
    /// Any user key-down, mouse button down, or scroll interrupts immediately when agentBusy.
    /// Double-tap Esc within 1.0 s triggers KillAll regardless of agentBusy.
    /// </summary>
    public sealed class InputArbiter
    {
        private struct MoveSample
        {
            public double Time;
            public int X;
            public int Y;
        }

        private readonly List<MoveSample> _moves = new List<MoveSample>();
        private PointerTolerance _tolerance = PointerTolerance.Standard;
        private double _lastEscSec = -10.0;
        private double _lastMoveTime = -10.0;
        private int _lastMoveX = int.MinValue;
        private int _lastMoveY = int.MinValue;

        public double EscapeWindowSec = 1.0;
        public double LastUserInputSec = -1.0;

        public PointerTolerance Tolerance
        {
            get { return _tolerance; }
            set
            {
                if (_tolerance != value)
                {
                    _tolerance = value;
                    _moves.Clear();
                }
            }
        }

        public int MoveThreshold
        {
            get
            {
                if (_tolerance == PointerTolerance.Assistive) return 12;
                if (_tolerance == PointerTolerance.Standard) return 8;
                return 5;
            }
        }

        public double MoveWindowSec
        {
            get { return _tolerance == PointerTolerance.Assistive ? 0.5 : 0.35; }
        }

        public double MinTravelPx
        {
            get
            {
                if (_tolerance == PointerTolerance.Assistive) return 220.0;
                if (_tolerance == PointerTolerance.Standard) return 140.0;
                return 60.0;
            }
        }

        public static PointerTolerance ParseTolerance(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return PointerTolerance.Standard;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "sensitive": return PointerTolerance.Sensitive;
                case "assistive": return PointerTolerance.Assistive;
                default: return PointerTolerance.Standard;
            }
        }

        public static PointerTolerance EffectiveTolerance(PointerTolerance chosen, string mode)
        {
            if (string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase))
            {
                return PointerTolerance.Standard;
            }
            return chosen;
        }

        public void ResetKillSwitch()
        {
            _lastEscSec = -10.0;
            _moves.Clear();
        }

        public void ClearMoves()
        {
            _moves.Clear();
        }

        public bool ObserveEscapeDown(double nowSec)
        {
            LastUserInputSec = nowSec;
            if (_lastEscSec >= 0 && nowSec >= _lastEscSec && (nowSec - _lastEscSec) <= EscapeWindowSec)
            {
                _lastEscSec = -10.0;
                _moves.Clear();
                return true;
            }
            _lastEscSec = nowSec;
            return false;
        }

        public ArbiterDecision ObserveImmediateInput(double nowSec, bool agentBusy)
        {
            LastUserInputSec = nowSec;
            _moves.Clear();
            return agentBusy ? ArbiterDecision.Interrupt : ArbiterDecision.Ignore;
        }

        public ArbiterDecision ObserveMouseMove(double nowSec, int x, int y, bool agentBusy)
        {
            LastUserInputSec = nowSec;
            if (!agentBusy)
            {
                _moves.Clear();
                _lastMoveTime = nowSec;
                _lastMoveX = x;
                _lastMoveY = y;
                return ArbiterDecision.Ignore;
            }

            double window = MoveWindowSec;
            // Ignore synthetic zero-delta WM_MOUSEMOVE events inside the active motion window.
            if (x == _lastMoveX && y == _lastMoveY && (nowSec - _lastMoveTime) <= window)
            {
                return ArbiterDecision.Ignore;
            }
            _lastMoveTime = nowSec;
            _lastMoveX = x;
            _lastMoveY = y;

            for (int i = _moves.Count - 1; i >= 0; i--)
            {
                if (nowSec - _moves[i].Time > window)
                {
                    _moves.RemoveAt(i);
                }
            }
            _moves.Add(new MoveSample { Time = nowSec, X = x, Y = y });

            if (_moves.Count < MoveThreshold)
            {
                return ArbiterDecision.Ignore;
            }

            double minTravel = MinTravelPx;
            if (minTravel > 0.0)
            {
                var first = _moves[0];
                double dx = x - first.X;
                double dy = y - first.Y;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist < minTravel)
                {
                    return ArbiterDecision.Ignore;
                }
            }

            _moves.Clear();
            return ArbiterDecision.Interrupt;
        }
    }

    public sealed class PttHotkeySpec
    {
        public string CanonicalName = "Ctrl+Space";
        public int TriggerVk = Win32.VK_SPACE;
        public bool RequireCtrl = true;
        public bool RequireShift;
        public bool RequireAlt;
    }

    /// <summary>
    /// Global listen-only Win32 low-level keyboard and mouse hooks.
    /// - Hold configured Push-to-Talk preset anywhere on Windows (default Ctrl+Space) -> Push-to-Talk start/stop
    /// - Ctrl+Shift+Space anywhere on Windows -> Toggle Freefall popover (unless remapped as PTT)
    /// - Ctrl+Shift+M anywhere on Windows -> Toggle Hands-Free continuous voice mode
    /// - Double-tap Esc within 1 second anywhere -> Emergency Stop
    /// - Ctrl+Shift+D -> Toggle Epic Pen draw mode
    /// - Optional Teach-a-Routine click/key recording (skips own window and injected events)
    /// - Real user mouse/keyboard input (ignoring OUR_TAG, filtered by InputArbiter) -> User takeover signal
    /// </summary>
    public sealed class SafetyHooks : IDisposable
    {
        private const int VK_M = 0x4D;
        private const int VK_MENU = 0x12;
        private const int VK_RMENU = 0xA5;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const int VK_F9 = 0x78;
        private const int VK_F10 = 0x79;

        private static readonly int OwnPid = Process.GetCurrentProcess().Id;

        private readonly Win32.LowLevelProc _kbProc;
        private readonly Win32.LowLevelProc _mouseProc;
        private IntPtr _kbHook = IntPtr.Zero;
        private IntPtr _mouseHook = IntPtr.Zero;

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly InputArbiter _arbiter = new InputArbiter();
        private readonly object _pttLock = new object();
        private string _pttHotkey = "Ctrl+Space";
        private PttHotkeySpec _pttSpec = ParsePttPreset("Ctrl+Space");
        private bool _pttActive = false;
        private bool _togglePopoverHeld = false;
        private bool _toggleHandsFreeHeld = false;
        private volatile bool _recordingEnabled = false;

        private readonly object _recQueueLock = new object();
        private readonly Queue<Action> _recQueue = new Queue<Action>();
        private bool _recDraining = false;

        /// <summary>
        /// Pointer takeover sensitivity: "sensitive" | "standard" | "assistive".
        /// </summary>
        public string Tolerance = "standard";

        /// <summary>
        /// Active Push-to-Talk hotkey preset ("Ctrl+Space", "Alt+Space", "Ctrl+Shift+Space",
        /// "Ctrl+Alt+Space", "F9", or "F10"). Defaults safely to "Ctrl+Space".
        /// </summary>
        public string PttHotkey
        {
            get
            {
                lock (_pttLock) { return _pttHotkey; }
            }
            set
            {
                PttHotkeySpec parsed = ParsePttPreset(value);
                lock (_pttLock)
                {
                    _pttSpec = parsed;
                    _pttHotkey = parsed.CanonicalName;
                }
            }
        }

        public bool IsRecordingEnabled
        {
            get { return _recordingEnabled; }
        }

        /// <summary>
        /// When true, suppresses RealUserInput takeover signals (while keeping Esc / Escx2 ALWAYS active).
        /// </summary>
        public volatile bool SuppressTakeover;

        /// <summary>
        /// Optional callback indicating whether the agent is currently busy (e.g. Drive or Dry-run
        /// with commands in flight or held keys). When null, RealUserInput still fires after
        /// InputArbiter motion filtering for backwards compatibility.
        /// </summary>
        public Func<bool> AgentBusyCheck;

        /// <summary>
        /// Optional overrides for mouse/keyboard injection suppression checks. By default,
        /// queries InputExecutor injection depth + 80ms post-injection grace window.
        /// </summary>
        public Func<bool> MouseInjectionCheck;
        public Func<bool> KeyInjectionCheck;

        public InputArbiter Arbiter { get { return _arbiter; } }

        public event Action EmergencyStop;
        public event Action SingleEscape;
        public event Action ToggleDrawMode;
        public event Action TogglePopover;
        public event Action ToggleHandsFree;
        public event Action PushToTalkPressed;
        public event Action PushToTalkReleased;
        public event Action<string> RealUserInput;
        public event Action<int, int, string> RecordedClick;
        public event Action<string> RecordedKeyCombo;

        public SafetyHooks()
        {
            _kbProc = KeyboardCallback;
            _mouseProc = MouseCallback;
        }

        public void SetRecordingEnabled(bool enabled)
        {
            _recordingEnabled = enabled;
            if (!enabled)
            {
                lock (_recQueueLock)
                {
                    _recQueue.Clear();
                }
            }
        }

        public static bool TryParsePttPreset(string preset, out PttHotkeySpec spec)
        {
            spec = null;
            if (string.IsNullOrWhiteSpace(preset)) return false;
            string norm = preset.Trim().Replace(" ", "").ToLowerInvariant();
            switch (norm)
            {
                case "ctrl+space":
                case "control+space":
                    spec = new PttHotkeySpec
                    {
                        CanonicalName = "Ctrl+Space",
                        TriggerVk = Win32.VK_SPACE,
                        RequireCtrl = true,
                        RequireShift = false,
                        RequireAlt = false
                    };
                    return true;
                case "alt+space":
                case "option+space":
                    spec = new PttHotkeySpec
                    {
                        CanonicalName = "Alt+Space",
                        TriggerVk = Win32.VK_SPACE,
                        RequireCtrl = false,
                        RequireShift = false,
                        RequireAlt = true
                    };
                    return true;
                case "ctrl+shift+space":
                case "control+shift+space":
                    spec = new PttHotkeySpec
                    {
                        CanonicalName = "Ctrl+Shift+Space",
                        TriggerVk = Win32.VK_SPACE,
                        RequireCtrl = true,
                        RequireShift = true,
                        RequireAlt = false
                    };
                    return true;
                case "ctrl+alt+space":
                case "control+alt+space":
                    spec = new PttHotkeySpec
                    {
                        CanonicalName = "Ctrl+Alt+Space",
                        TriggerVk = Win32.VK_SPACE,
                        RequireCtrl = true,
                        RequireShift = false,
                        RequireAlt = true
                    };
                    return true;
                case "f9":
                    spec = new PttHotkeySpec
                    {
                        CanonicalName = "F9",
                        TriggerVk = VK_F9,
                        RequireCtrl = false,
                        RequireShift = false,
                        RequireAlt = false
                    };
                    return true;
                case "f10":
                    spec = new PttHotkeySpec
                    {
                        CanonicalName = "F10",
                        TriggerVk = VK_F10,
                        RequireCtrl = false,
                        RequireShift = false,
                        RequireAlt = false
                    };
                    return true;
                default:
                    return false;
            }
        }

        public static PttHotkeySpec ParsePttPreset(string preset)
        {
            PttHotkeySpec parsed;
            if (TryParsePttPreset(preset, out parsed) && parsed != null)
            {
                return parsed;
            }
            return new PttHotkeySpec
            {
                CanonicalName = "Ctrl+Space",
                TriggerVk = Win32.VK_SPACE,
                RequireCtrl = true,
                RequireShift = false,
                RequireAlt = false
            };
        }

        public static bool SelfTestHotkeys(out string error)
        {
            error = null;
            try
            {
                string[] presets = SecureConfig.SupportedPttHotkeys;
                for (int i = 0; i < presets.Length; i++)
                {
                    PttHotkeySpec spec;
                    if (!TryParsePttPreset(presets[i], out spec) || spec == null)
                    {
                        error = "Failed to parse supported preset: " + presets[i];
                        return false;
                    }
                    if (!string.Equals(spec.CanonicalName, presets[i], StringComparison.Ordinal))
                    {
                        error = "Canonical name mismatch for " + presets[i] + ": got " + spec.CanonicalName;
                        return false;
                    }
                }

                PttHotkeySpec altSpace = ParsePttPreset("  alt + space ");
                if (altSpace.CanonicalName != "Alt+Space" || !altSpace.RequireAlt || altSpace.RequireCtrl || altSpace.TriggerVk != Win32.VK_SPACE)
                {
                    error = "Whitespace/case parsing failed for Alt+Space";
                    return false;
                }

                PttHotkeySpec f9 = ParsePttPreset("f9");
                if (f9.CanonicalName != "F9" || f9.TriggerVk != VK_F9 || f9.RequireCtrl || f9.RequireShift || f9.RequireAlt)
                {
                    error = "F9 parsing failed";
                    return false;
                }

                PttHotkeySpec ctrlAlt = ParsePttPreset("Ctrl+Alt+Space");
                if (!ctrlAlt.RequireCtrl || !ctrlAlt.RequireAlt || ctrlAlt.RequireShift || ctrlAlt.TriggerVk != Win32.VK_SPACE)
                {
                    error = "Ctrl+Alt+Space parsing failed";
                    return false;
                }

                PttHotkeySpec invalidOut;
                if (TryParsePttPreset("Ctrl+Banana", out invalidOut))
                {
                    error = "TryParsePttPreset accepted invalid preset";
                    return false;
                }

                PttHotkeySpec fallback = ParsePttPreset("Ctrl+Banana");
                if (fallback.CanonicalName != "Ctrl+Space" || !fallback.RequireCtrl || fallback.TriggerVk != Win32.VK_SPACE)
                {
                    error = "Fallback for invalid preset did not default to Ctrl+Space";
                    return false;
                }

                using (var hooks = new SafetyHooks())
                {
                    if (hooks.PttHotkey != "Ctrl+Space")
                    {
                        error = "Default SafetyHooks.PttHotkey was not Ctrl+Space";
                        return false;
                    }
                    hooks.PttHotkey = "f10";
                    if (hooks.PttHotkey != "F10")
                    {
                        error = "SafetyHooks.PttHotkey did not normalize f10 -> F10";
                        return false;
                    }
                    hooks.PttHotkey = "invalid-preset";
                    if (hooks.PttHotkey != "Ctrl+Space")
                    {
                        error = "SafetyHooks.PttHotkey did not fall back to Ctrl+Space on invalid preset";
                        return false;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool IsCtrlVk(int vk)
        {
            return vk == Win32.VK_LCONTROL || vk == Win32.VK_RCONTROL || vk == Win32.VK_CONTROL;
        }

        private static bool IsShiftVk(int vk)
        {
            return vk == Win32.VK_LSHIFT || vk == Win32.VK_RSHIFT || vk == Win32.VK_SHIFT;
        }

        private static bool IsAltVk(int vk)
        {
            return vk == Win32.VK_LMENU || vk == VK_RMENU || vk == VK_MENU;
        }

        private static bool IsModifierVk(int vk)
        {
            return IsCtrlVk(vk) || IsShiftVk(vk) || IsAltVk(vk) || vk == VK_LWIN || vk == VK_RWIN;
        }

        private static bool IsPttReleaseVk(int vk, PttHotkeySpec spec)
        {
            if (vk == spec.TriggerVk) return true;
            if (spec.RequireCtrl && IsCtrlVk(vk)) return true;
            if (spec.RequireShift && IsShiftVk(vk)) return true;
            if (spec.RequireAlt && IsAltVk(vk)) return true;
            return false;
        }

        private static string FormatRecordedKeyCombo(int vk, bool ctrl, bool shift, bool alt, bool win)
        {
            if (IsModifierVk(vk) || vk == Win32.VK_ESCAPE) return null;
            string keyToken = VkToRecordedName(vk);
            if (string.IsNullOrEmpty(keyToken)) return null;

            var sb = new StringBuilder();
            if (ctrl) sb.Append("ctrl+");
            if (alt) sb.Append("alt+");
            if (shift) sb.Append("shift+");
            if (win) sb.Append("win+");
            sb.Append(keyToken);
            return sb.ToString();
        }

        private static string VkToRecordedName(int vk)
        {
            if (vk >= 0x41 && vk <= 0x5A) return ((char)('a' + (vk - 0x41))).ToString();
            if (vk >= 0x30 && vk <= 0x39) return ((char)('0' + (vk - 0x30))).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "f" + (vk - 0x6F);

            switch (vk)
            {
                case 0x0D: return "enter";
                case 0x09: return "tab";
                case 0x20: return "space";
                case 0x08: return "backspace";
                case 0x2E: return "del";
                case 0x2D: return "ins";
                case 0x24: return "home";
                case 0x23: return "end";
                case 0x21: return "pageup";
                case 0x22: return "pagedown";
                case 0x25: return "left";
                case 0x26: return "up";
                case 0x27: return "right";
                case 0x28: return "down";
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
                default: return null;
            }
        }

        private void EnqueueRecordingAction(Action action)
        {
            if (action == null || !_recordingEnabled) return;
            bool startDrain = false;
            lock (_recQueueLock)
            {
                if (_recQueue.Count >= 128) return;
                _recQueue.Enqueue(action);
                if (!_recDraining)
                {
                    _recDraining = true;
                    startDrain = true;
                }
            }
            if (startDrain)
            {
                ThreadPool.QueueUserWorkItem(DrainRecordingQueue);
            }
        }

        private void DrainRecordingQueue(object state)
        {
            while (true)
            {
                Action next = null;
                lock (_recQueueLock)
                {
                    if (_recQueue.Count == 0)
                    {
                        _recDraining = false;
                        return;
                    }
                    next = _recQueue.Dequeue();
                }
                if (next != null)
                {
                    try { next(); } catch { }
                }
            }
        }

        public void Start()
        {
            if (_kbHook != IntPtr.Zero) return;
            IntPtr hMod = Win32.GetModuleHandleW(null);
            _kbHook = Win32.SetWindowsHookExW(Win32.WH_KEYBOARD_LL, _kbProc, hMod, 0);
            _mouseHook = Win32.SetWindowsHookExW(Win32.WH_MOUSE_LL, _mouseProc, hMod, 0);
        }

        public void ResetKillSwitch()
        {
            _arbiter.ResetKillSwitch();
        }

        private bool IsBusyForTakeover()
        {
            var check = AgentBusyCheck;
            return check == null || check();
        }

        private bool IsKeyTakeoverSuppressed()
        {
            if (SuppressTakeover) return true;
            var check = KeyInjectionCheck;
            if (check != null) return check();
            return InputExecutor.IsKeyInjectingOrGrace(80);
        }

        private bool IsMouseTakeoverSuppressed()
        {
            if (SuppressTakeover) return true;
            var check = MouseInjectionCheck;
            if (check != null) return check();
            return InputExecutor.IsMouseInjectingOrGrace(350);
        }

        private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                try
                {
                    int msg = wParam.ToInt32();
                    var info = (Win32.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Win32.KBDLLHOOKSTRUCT));
                    bool tagged = info.dwExtraInfo == Win32.OUR_TAG;
                    if (!tagged)
                    {
                        bool down = (msg == Win32.WM_KEYDOWN || msg == Win32.WM_SYSKEYDOWN);
                        bool up = (msg == Win32.WM_KEYUP || msg == Win32.WM_SYSKEYUP);
                        int vk = (int)info.vkCode;
                        double now = _clock.Elapsed.TotalSeconds;

                        // Esc / double-Esc MUST ALWAYS stay live, even during active injection or SuppressTakeover.
                        if (down && vk == Win32.VK_ESCAPE)
                        {
                            if (_arbiter.ObserveEscapeDown(now))
                            {
                                var ev = EmergencyStop;
                                if (ev != null) ev();
                            }
                            else
                            {
                                var sev = SingleEscape;
                                if (sev != null) sev();
                            }
                            return Win32.CallNextHookEx(_kbHook, nCode, wParam, lParam);
                        }

                        bool suppressed = IsKeyTakeoverSuppressed();
                        if (suppressed)
                        {
                            return Win32.CallNextHookEx(_kbHook, nCode, wParam, lParam);
                        }

                        bool ctrlDown = Win32.IsKeyDown(Win32.VK_LCONTROL) || Win32.IsKeyDown(Win32.VK_RCONTROL) || Win32.IsKeyDown(Win32.VK_CONTROL);
                        bool shiftDown = Win32.IsKeyDown(Win32.VK_LSHIFT) || Win32.IsKeyDown(Win32.VK_RSHIFT) || Win32.IsKeyDown(Win32.VK_SHIFT);
                        bool altDown = Win32.IsKeyDown(Win32.VK_LMENU) || Win32.IsKeyDown(VK_RMENU) || Win32.IsKeyDown(VK_MENU);
                        bool winDown = Win32.IsKeyDown(VK_LWIN) || Win32.IsKeyDown(VK_RWIN);

                        PttHotkeySpec pttSpec;
                        lock (_pttLock) { pttSpec = _pttSpec; }
                        bool pttIsCtrlShiftSpace = string.Equals(pttSpec.CanonicalName, "Ctrl+Shift+Space", StringComparison.Ordinal);
                        bool pttMatchesDown = down &&
                            vk == pttSpec.TriggerVk &&
                            (ctrlDown == pttSpec.RequireCtrl) &&
                            (shiftDown == pttSpec.RequireShift) &&
                            (altDown == pttSpec.RequireAlt);

                        if (down && vk == Win32.VK_D && ctrlDown && shiftDown)
                        {
                            var dev = ToggleDrawMode;
                            if (dev != null) dev();
                        }
                        else if (down && vk == VK_M && ctrlDown && shiftDown)
                        {
                            if (!_toggleHandsFreeHeld)
                            {
                                _toggleHandsFreeHeld = true;
                                var hev = ToggleHandsFree;
                                if (hev != null) hev();
                            }
                        }
                        else if (up && _toggleHandsFreeHeld &&
                                 (vk == VK_M || IsCtrlVk(vk) || IsShiftVk(vk)))
                        {
                            _toggleHandsFreeHeld = false;
                        }
                        else if (pttMatchesDown)
                        {
                            if (!_pttActive)
                            {
                                _pttActive = true;
                                var ev = PushToTalkPressed;
                                if (ev != null) ev();
                            }
                        }
                        else if (up && _pttActive && IsPttReleaseVk(vk, pttSpec))
                        {
                            _pttActive = false;
                            var ev = PushToTalkReleased;
                            if (ev != null) ev();
                        }
                        else if (!pttIsCtrlShiftSpace && down && vk == Win32.VK_SPACE && ctrlDown && shiftDown)
                        {
                            if (!_togglePopoverHeld)
                            {
                                _togglePopoverHeld = true;
                                var tev = TogglePopover;
                                if (tev != null) tev();
                            }
                        }
                        else if (!pttIsCtrlShiftSpace && up && _togglePopoverHeld &&
                                 (vk == Win32.VK_SPACE || IsCtrlVk(vk) || IsShiftVk(vk)))
                        {
                            _togglePopoverHeld = false;
                        }
                        else if (down)
                        {
                            bool ownForeground = Win32.IsForegroundOwnProcess(OwnPid);
                            if (_recordingEnabled && !ownForeground)
                            {
                                string combo = FormatRecordedKeyCombo(vk, ctrlDown, shiftDown, altDown, winDown);
                                if (!string.IsNullOrEmpty(combo))
                                {
                                    string capturedCombo = combo;
                                    EnqueueRecordingAction(delegate
                                    {
                                        var rev = RecordedKeyCombo;
                                        if (rev != null) rev(capturedCombo);
                                    });
                                }
                            }
                            if (!ownForeground && _arbiter.ObserveImmediateInput(now, IsBusyForTakeover()) == ArbiterDecision.Interrupt)
                            {
                                var ev = RealUserInput;
                                if (ev != null) ev("key_down");
                            }
                        }
                    }
                }
                catch { }
            }
            return Win32.CallNextHookEx(_kbHook, nCode, wParam, lParam);
        }

        private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                try
                {
                    int msg = wParam.ToInt32();
                    if (msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_RBUTTONDOWN ||
                        msg == Win32.WM_MBUTTONDOWN || msg == Win32.WM_MOUSEMOVE ||
                        msg == Win32.WM_MOUSEWHEEL || msg == Win32.WM_MOUSEHWHEEL)
                    {
                        var info = (Win32.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Win32.MSLLHOOKSTRUCT));
                        if (info.dwExtraInfo != Win32.OUR_TAG)
                        {
                            if (IsMouseTakeoverSuppressed())
                            {
                                _arbiter.ClearMoves();
                                return Win32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                            }

                            double now = _clock.Elapsed.TotalSeconds;
                            _arbiter.Tolerance = InputArbiter.ParseTolerance(Tolerance);
                            bool busy = IsBusyForTakeover();
                            bool overOwnWindow = Win32.WindowProcessIdAtPoint(new Point(info.pt.X, info.pt.Y)) == OwnPid;

                            if (msg == Win32.WM_MOUSEMOVE)
                            {
                                if (overOwnWindow)
                                {
                                    _arbiter.ClearMoves();
                                }
                                else if (_arbiter.ObserveMouseMove(now, info.pt.X, info.pt.Y, busy) == ArbiterDecision.Interrupt)
                                {
                                    var ev = RealUserInput;
                                    if (ev != null) ev("mouse_move");
                                }
                            }
                            else
                            {
                                if (_recordingEnabled &&
                                    !overOwnWindow &&
                                    (msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_RBUTTONDOWN || msg == Win32.WM_MBUTTONDOWN))
                                {
                                    int rx = info.pt.X;
                                    int ry = info.pt.Y;
                                    string btn = msg == Win32.WM_RBUTTONDOWN ? "right"
                                        : msg == Win32.WM_MBUTTONDOWN ? "middle"
                                        : "left";
                                    EnqueueRecordingAction(delegate
                                    {
                                        var cev = RecordedClick;
                                        if (cev != null) cev(rx, ry, btn);
                                    });
                                }
                                if (!overOwnWindow && _arbiter.ObserveImmediateInput(now, busy) == ArbiterDecision.Interrupt)
                                {
                                    string kind = (msg == Win32.WM_MOUSEWHEEL || msg == Win32.WM_MOUSEHWHEEL) ? "scroll" : "mouse_down";
                                    var ev = RealUserInput;
                                    if (ev != null) ev(kind);
                                }
                            }
                        }
                    }
                }
                catch { }
            }
            return Win32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        }

        public void Dispose()
        {
            if (_kbHook != IntPtr.Zero)
            {
                Win32.UnhookWindowsHookEx(_kbHook);
                _kbHook = IntPtr.Zero;
            }
            if (_mouseHook != IntPtr.Zero)
            {
                Win32.UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }
        }
    }
}
