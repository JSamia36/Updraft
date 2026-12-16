using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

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
            get { return _tolerance == PointerTolerance.Sensitive ? 2 : 3; }
        }

        public double MoveWindowSec
        {
            get { return _tolerance == PointerTolerance.Assistive ? 0.5 : 0.25; }
        }

        public double MinTravelPx
        {
            get
            {
                if (_tolerance == PointerTolerance.Assistive) return 48.0;
                if (_tolerance == PointerTolerance.Standard) return 2.0;
                return 1.0;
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

    /// <summary>
    /// Global listen-only Win32 low-level keyboard and mouse hooks.
    /// - Hold Ctrl+Space anywhere on Windows -> Push-to-Talk start/stop
    /// - Ctrl+Shift+Space anywhere on Windows -> Toggle Freefall popover
    /// - Ctrl+Shift+M anywhere on Windows -> Toggle Hands-Free continuous voice mode
    /// - Double-tap Esc within 1 second anywhere -> Emergency Stop
    /// - Ctrl+Shift+D -> Toggle Epic Pen draw mode
    /// - Real user mouse/keyboard input (ignoring OUR_TAG, filtered by InputArbiter) -> User takeover signal
    /// </summary>
    public sealed class SafetyHooks : IDisposable
    {
        private const int VK_M = 0x4D;

        private readonly Win32.LowLevelProc _kbProc;
        private readonly Win32.LowLevelProc _mouseProc;
        private IntPtr _kbHook = IntPtr.Zero;
        private IntPtr _mouseHook = IntPtr.Zero;

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly InputArbiter _arbiter = new InputArbiter();
        private bool _pttActive = false;
        private bool _togglePopoverHeld = false;
        private bool _toggleHandsFreeHeld = false;

        /// <summary>
        /// Pointer takeover sensitivity: "sensitive" | "standard" | "assistive".
        /// </summary>
        public string Tolerance = "standard";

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

        public SafetyHooks()
        {
            _kbProc = KeyboardCallback;
            _mouseProc = MouseCallback;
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
            return InputExecutor.IsMouseInjectingOrGrace(80);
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
                                 (vk == VK_M || vk == Win32.VK_LCONTROL || vk == Win32.VK_RCONTROL || vk == Win32.VK_CONTROL ||
                                  vk == Win32.VK_LSHIFT || vk == Win32.VK_RSHIFT || vk == Win32.VK_SHIFT))
                        {
                            _toggleHandsFreeHeld = false;
                        }
                        else if (down && vk == Win32.VK_SPACE && ctrlDown && shiftDown)
                        {
                            if (!_togglePopoverHeld)
                            {
                                _togglePopoverHeld = true;
                                var tev = TogglePopover;
                                if (tev != null) tev();
                            }
                        }
                        else if (up && _togglePopoverHeld &&
                                 (vk == Win32.VK_SPACE || vk == Win32.VK_LCONTROL || vk == Win32.VK_RCONTROL || vk == Win32.VK_CONTROL ||
                                  vk == Win32.VK_LSHIFT || vk == Win32.VK_RSHIFT || vk == Win32.VK_SHIFT))
                        {
                            _togglePopoverHeld = false;
                        }
                        else if (down && vk == Win32.VK_SPACE && ctrlDown && !shiftDown)
                        {
                            if (!_pttActive)
                            {
                                _pttActive = true;
                                var ev = PushToTalkPressed;
                                if (ev != null) ev();
                            }
                        }
                        else if (up && _pttActive && (vk == Win32.VK_SPACE || vk == Win32.VK_LCONTROL || vk == Win32.VK_RCONTROL || vk == Win32.VK_CONTROL))
                        {
                            _pttActive = false;
                            var ev = PushToTalkReleased;
                            if (ev != null) ev();
                        }
                        else if (down)
                        {
                            if (_arbiter.ObserveImmediateInput(now, IsBusyForTakeover()) == ArbiterDecision.Interrupt)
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

                            if (msg == Win32.WM_MOUSEMOVE)
                            {
                                if (_arbiter.ObserveMouseMove(now, info.pt.X, info.pt.Y, busy) == ArbiterDecision.Interrupt)
                                {
                                    var ev = RealUserInput;
                                    if (ev != null) ev("mouse_move");
                                }
                            }
                            else
                            {
                                if (_arbiter.ObserveImmediateInput(now, busy) == ArbiterDecision.Interrupt)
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
