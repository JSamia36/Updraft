using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace FreefallWindows
{
    /// <summary>
    /// Exact Freefall Light &amp; Dark design tokens ported from app/Sources/FreefallClient/UI/Theme.swift.
    /// Mutable static palette supporting live theme switching without app restart.
    /// </summary>
    public static class FreefallTheme
    {
        public static bool IsLight { get; private set; }
        public static string ActiveMode { get; private set; }
        public static bool AcrylicEnabled = true;
        public static bool VisibleToCapture = true;
        public static int ThemeRevision { get; private set; }

        public static event Action ThemeChanged;

        public static Color Canopy = Color.FromArgb(255, 0xFF, 0x72, 0x46);
        public static Color CanopyDark = Color.FromArgb(255, 0xFF, 0x72, 0x46);
        public static Color CanopyHi = Color.FromArgb(255, 0xFF, 0x9C, 0x73);
        public static Color CanopyDeep = Color.FromArgb(255, 0xF0, 0x58, 0x2B);
        public static Color CanopyDeepDark = Color.FromArgb(255, 0xF0, 0x58, 0x2B);
        public static Color Sky = Color.FromArgb(255, 0x7E, 0xAF, 0xFF);
        public static Color SkyDark = Color.FromArgb(255, 0x7E, 0xAF, 0xFF);
        public static Color Hold = Color.FromArgb(255, 0xFF, 0xCA, 0x52);
        public static Color HoldDeep = Color.FromArgb(255, 0xE8, 0xA0, 0x10);
        public static Color Cutaway = Color.FromArgb(255, 0xFF, 0x6B, 0x88);
        public static Color Landed = Color.FromArgb(255, 0x49, 0xD6, 0x9B);
        public static Color Yellow = Color.FromArgb(255, 0xFF, 0xD4, 0x3B);

        public static Color Surface = Color.FromArgb(255, 0x1D, 0x1F, 0x26);
        public static Color SurfaceSunken = Color.FromArgb(255, 0x15, 0x17, 0x1C);
        public static Color SurfaceElevated = Color.FromArgb(255, 0x26, 0x29, 0x33);
        public static Color Hairline = Color.FromArgb(255, 0x30, 0x34, 0x42);
        public static Color Ink = Color.FromArgb(255, 0xF2, 0xF4, 0xF8);
        public static Color Ink2 = Color.FromArgb(255, 0x9A, 0xA0, 0xAE);
        public static Color Ink3 = Color.FromArgb(255, 0x6D, 0x73, 0x82);

        public static Color CanopySoft = Color.FromArgb(255, 0x3A, 0x24, 0x22);
        public static Color SkySoft = Color.FromArgb(255, 0x21, 0x2E, 0x44);
        public static Color HoldSoft = Color.FromArgb(255, 0x3A, 0x32, 0x1E);
        public static Color LandedSoft = Color.FromArgb(255, 0x18, 0x34, 0x2A);
        public static Color CutawaySoft = Color.FromArgb(255, 0x3E, 0x22, 0x2A);

        static FreefallTheme()
        {
            ApplyTheme("dark");
        }

        public static void ApplyTheme(string themeMode)
        {
            string norm = (themeMode ?? "dark").Trim().ToLowerInvariant();
            if (norm != "light" && norm != "system") norm = "dark";
            ActiveMode = norm;

            bool light = (norm == "light") || (norm == "system" && Win32.IsWindowsLightTheme());
            IsLight = light;

            if (light)
            {
                Surface = Color.FromArgb(255, 0xF6, 0xF7, 0xFA);
                SurfaceSunken = Color.FromArgb(255, 0xEB, 0xEE, 0xF4);
                SurfaceElevated = Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
                Ink = Color.FromArgb(255, 0x16, 0x18, 0x1F);
                Ink2 = Color.FromArgb(255, 0x53, 0x5A, 0x6A);
                Ink3 = Color.FromArgb(255, 0x82, 0x8A, 0x9B);
                Hairline = Color.FromArgb(255, 0xD5, 0xDA, 0xE4);

                Canopy = Color.FromArgb(255, 0xFF, 0x62, 0x33);
                CanopyDark = Color.FromArgb(255, 0xFF, 0x62, 0x33);
                CanopyHi = Color.FromArgb(255, 0xFF, 0x8F, 0x61);
                CanopyDeep = Color.FromArgb(255, 0xD9, 0x46, 0x1A);
                CanopyDeepDark = Color.FromArgb(255, 0xD9, 0x46, 0x1A);
                Sky = Color.FromArgb(255, 0x3B, 0x82, 0xF6);
                SkyDark = Color.FromArgb(255, 0x3B, 0x82, 0xF6);
                Hold = Color.FromArgb(255, 0xD9, 0x92, 0x00);
                HoldDeep = Color.FromArgb(255, 0xB8, 0x7A, 0x00);
                Cutaway = Color.FromArgb(255, 0xE1, 0x3A, 0x5B);
                Landed = Color.FromArgb(255, 0x1F, 0x9D, 0x68);
                Yellow = Color.FromArgb(255, 0xFF, 0xD4, 0x3B);

                CanopySoft = Color.FromArgb(255, 0xFF, 0xE8, 0xDF);
                SkySoft = Color.FromArgb(255, 0xE5, 0xF0, 0xFF);
                HoldSoft = Color.FromArgb(255, 0xFF, 0xF4, 0xD6);
                LandedSoft = Color.FromArgb(255, 0xE1, 0xF7, 0xEE);
                CutawaySoft = Color.FromArgb(255, 0xFF, 0xE5, 0xEC);
            }
            else
            {
                Surface = Color.FromArgb(255, 0x1D, 0x1F, 0x26);
                SurfaceSunken = Color.FromArgb(255, 0x15, 0x17, 0x1C);
                SurfaceElevated = Color.FromArgb(255, 0x26, 0x29, 0x33);
                Ink = Color.FromArgb(255, 0xF2, 0xF4, 0xF8);
                Ink2 = Color.FromArgb(255, 0x9A, 0xA0, 0xAE);
                Ink3 = Color.FromArgb(255, 0x6D, 0x73, 0x82);
                Hairline = Color.FromArgb(255, 0x30, 0x34, 0x42);

                Canopy = Color.FromArgb(255, 0xFF, 0x72, 0x46);
                CanopyDark = Color.FromArgb(255, 0xFF, 0x72, 0x46);
                CanopyHi = Color.FromArgb(255, 0xFF, 0x9C, 0x73);
                CanopyDeep = Color.FromArgb(255, 0xF0, 0x58, 0x2B);
                CanopyDeepDark = Color.FromArgb(255, 0xF0, 0x58, 0x2B);
                Sky = Color.FromArgb(255, 0x7E, 0xAF, 0xFF);
                SkyDark = Color.FromArgb(255, 0x7E, 0xAF, 0xFF);
                Hold = Color.FromArgb(255, 0xFF, 0xCA, 0x52);
                HoldDeep = Color.FromArgb(255, 0xE8, 0xA0, 0x10);
                Cutaway = Color.FromArgb(255, 0xFF, 0x6B, 0x88);
                Landed = Color.FromArgb(255, 0x49, 0xD6, 0x9B);
                Yellow = Color.FromArgb(255, 0xFF, 0xD4, 0x3B);

                CanopySoft = Color.FromArgb(255, 0x3A, 0x24, 0x22);
                SkySoft = Color.FromArgb(255, 0x21, 0x2E, 0x44);
                HoldSoft = Color.FromArgb(255, 0x3A, 0x32, 0x1E);
                LandedSoft = Color.FromArgb(255, 0x18, 0x34, 0x2A);
                CutawaySoft = Color.FromArgb(255, 0x3E, 0x22, 0x2A);
            }

            ThemeRevision++;
            var ev = ThemeChanged;
            if (ev != null) ev();
        }
    }

    /// <summary>
    /// Queries Windows OS Reduced Motion preference (SPI_GETCLIENTAREAANIMATION) with lightweight caching.
    /// </summary>
    public static class BuddyMotion
    {
        private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
        private static readonly Stopwatch _cacheClock = Stopwatch.StartNew();
        private static double _lastQuerySec = -10.0;
        private static bool _cachedReducedMotion = false;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SystemParametersInfo(
            uint uiAction,
            uint uiParam,
            [MarshalAs(UnmanagedType.Bool)] out bool pvParam,
            uint fWinIni);

        public static bool IsReducedMotionEnabled()
        {
            double now = _cacheClock.Elapsed.TotalSeconds;
            if (now - _lastQuerySec >= 4.0)
            {
                _lastQuerySec = now;
                try
                {
                    bool animationsEnabled;
                    if (SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out animationsEnabled, 0))
                    {
                        _cachedReducedMotion = !animationsEnabled;
                    }
                    else
                    {
                        _cachedReducedMotion = false;
                    }
                }
                catch
                {
                    _cachedReducedMotion = false;
                }
            }
            return _cachedReducedMotion;
        }
    }

    public enum BuddyState
    {
        Idle,
        Listening,
        Thinking,
        Working,
        Waiting,
        Paused,
        Error,
        Done
    }

    public enum PenTool
    {
        Cursor,       // Click-through normal mode
        Highlighter,  // Epic Pen wide translucent marker
        Pen,          // Smooth freehand ink
        Box,          // Translucent highlight box
        Circle,       // Glowing ring
        Arrow         // Directional arrow
    }

    public enum MarkKind
    {
        Highlight,
        Circle,
        Arrow,
        Point,
        DryRun,
        FreehandPen,
        FreehandHighlighter,
        Inspect,
        Text,
        ClickRipple,
        DragTrail,
        TargetRing
    }

    public sealed class ScreenMark
    {
        public MarkKind Kind;
        public Rectangle Rect;
        public Point P1;
        public Point P2;
        public int Radius;
        public List<Point> Points;   // Freehand Epic Pen / Highlighter strokes (global screen pixels)
        public float StrokeWidth = 4f;
        public string Label = "";
        public Color Color = FreefallTheme.Canopy;
        public bool FromUser = false; // User-drawn Epic Pen marks can be composited into AI screenshots!
        public DateTime? ExpiresAt;
        public double FadeSeconds = 0.8;
        public List<Rectangle> ClipRects;
        public DateTime CreatedAtUtc = DateTime.UtcNow;
        public string StepBadge = "";

        public const double EntranceDurationSeconds = 0.22;

        public float ComputeEntranceProgress(DateTime nowUtc)
        {
            double elapsed = (nowUtc - CreatedAtUtc).TotalSeconds;
            if (elapsed <= 0.0) return 0f;
            if (elapsed >= EntranceDurationSeconds) return 1f;
            double u = elapsed / EntranceDurationSeconds;
            double inv = 1.0 - u;
            return (float)(1.0 - inv * inv * inv);
        }

        public bool IsEntering(DateTime nowUtc)
        {
            double elapsed = (nowUtc - CreatedAtUtc).TotalSeconds;
            return elapsed >= -0.05 && elapsed < 0.25;
        }

        public float ComputeAlpha(DateTime nowUtc)
        {
            if (!ExpiresAt.HasValue) return 1f;
            double remaining = (ExpiresAt.Value - nowUtc).TotalSeconds;
            if (remaining <= 0.0) return 0f;
            if (FadeSeconds <= 0.0 || remaining >= FadeSeconds) return 1f;
            return (float)Math.Max(0.0, Math.Min(1.0, remaining / FadeSeconds));
        }

        public bool IsFading(DateTime nowUtc)
        {
            if (!ExpiresAt.HasValue || FadeSeconds <= 0.0) return false;
            double remaining = (ExpiresAt.Value - nowUtc).TotalSeconds;
            return remaining > 0.0 && remaining < FadeSeconds;
        }
    }

    /// <summary>
    /// Exact C# port of Freefall's quadratic Bezier upward-arc Drop flight (Flight.swift).
    /// </summary>
    public sealed class DropFlight
    {
        public PointF Start;
        public PointF Control;
        public PointF End;
        public double Duration;
        public double StartTime;

        public static DropFlight Plan(PointF s, PointF t, double now)
        {
            double dx = t.X - s.X;
            double dy = t.Y - s.Y;
            double d = Math.Max(0.001, Math.Sqrt(dx * dx + dy * dy));
            PointF mid = new PointF((s.X + t.X) / 2f, (s.Y + t.Y) / 2f);
            double nx = -dy / d;
            double ny = dx / d;
            if (ny > 0 || (ny == 0 && nx > 0)) { nx = -nx; ny = -ny; }
            double lift = Math.Min(d * 0.22, 110.0);
            PointF ctrl = new PointF((float)(mid.X + nx * lift), (float)(mid.Y + ny * lift));
            double dur = Math.Min(Math.Max(d / 950.0, 0.45), 1.05);
            return new DropFlight { Start = s, Control = ctrl, End = t, Duration = dur, StartTime = now };
        }

        public static double EaseInOutCubic(double u)
        {
            return u < 0.5 ? 4 * u * u * u : 1 - Math.Pow(-2 * u + 2, 3) / 2;
        }

        public double Progress(double t) { return Math.Min(Math.Max((t - StartTime) / Duration, 0.0), 1.0); }
        public bool Finished(double t) { return t >= StartTime + Duration; }

        public PointF Eval(double e)
        {
            double a = (1 - e) * (1 - e);
            double b = 2 * (1 - e) * e;
            double c = e * e;
            return new PointF(
                (float)(a * Start.X + b * Control.X + c * End.X),
                (float)(a * Start.Y + b * Control.Y + c * End.Y)
            );
        }

        public PointF Tangent(double e)
        {
            return new PointF(
                (float)(2 * (1 - e) * (Control.X - Start.X) + 2 * e * (End.X - Control.X)),
                (float)(2 * (1 - e) * (Control.Y - Start.Y) + 2 * e * (End.Y - Control.Y))
            );
        }

        public void Pose(double now, out PointF pt, out float tilt, out float scale)
        {
            double u = Progress(now);
            double e = EaseInOutCubic(u);
            PointF tan = Tangent(e);
            double angle = Math.Atan2(tan.Y, tan.X) * 180.0 / Math.PI + 135.0;
            while (angle > 180) angle -= 360;
            while (angle < -180) angle += 360;
            double w = Math.Sin(Math.PI * u);
            tilt = (float)Math.Max(-40.0, Math.Min(40.0, angle * w));
            scale = (float)(1.0 + 0.12 * w);
            pt = Eval(e);
        }
    }

    public sealed class BuddyBubble
    {
        public const double TranscriptHoldSeconds = 1.8;
        public const double TranscriptFadeSeconds = 0.35;
        public const double SayFadeSeconds = 0.4;

        public string Text = "";
        public bool IsTranscript;
        public double StartTime;

        public string VisibleText(double now)
        {
            string txt = Text ?? "";
            if (IsTranscript) return txt;
            double per = Math.Min(0.018, 0.8 / Math.Max(1, txt.Length));
            int n = Math.Min(txt.Length, Math.Max(0, (int)((now - StartTime) / per)));
            return txt.Substring(0, n);
        }

        public double FadeStartTime
        {
            get
            {
                if (IsTranscript)
                {
                    return StartTime + TranscriptHoldSeconds;
                }
                int len = Text != null ? Text.Length : 0;
                double hold = Math.Max(2.2, Math.Min(5.0, 1.4 + len * 0.032));
                return StartTime + hold;
            }
        }

        public double Opacity(double now)
        {
            double fadeStart = FadeStartTime;
            if (now < fadeStart) return 1.0;
            double fadeDur = IsTranscript ? TranscriptFadeSeconds : SayFadeSeconds;
            return Math.Max(0.0, 1.0 - (now - fadeStart) / fadeDur);
        }

        public bool IsAnimating(double now)
        {
            if (Expired(now)) return false;
            double fadeStart = FadeStartTime;
            if (now >= fadeStart - 0.15) return true;
            if (!IsTranscript)
            {
                int len = Text != null ? Text.Length : 0;
                double typed = Math.Min(0.8, 0.018 * len);
                if (now < StartTime + typed + 0.05) return true;
            }
            return false;
        }

        public bool Expired(double now)
        {
            return Opacity(now) <= 0.001;
        }
    }

    /// <summary>
    /// Live state & physics of the Freefall Drop companion (BuddyModel.swift).
    /// </summary>
    public sealed class BuddyAnimator
    {
        private sealed class LandingEntry
        {
            public double DueTime;
            public Action Callback;
        }

        public const double StateCrossfadeDuration = 0.18;
        public const double LandingSquishDuration = 0.12;
        public const double CalmPillHoldSeconds = 0.9;
        public const double DefaultActionCaptionSeconds = 1.0;

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<LandingEntry> _landings = new List<LandingEntry>();
        private double _lastAdvance;
        private double _lastStateChange;
        private double _stateCrossfadeStart = -10.0;
        private double? _landSquishStart;
        private double? _errorStart;
        private double? _stateReset;
        private double? _holdUntil;
        private double? _actionCaptionUntil;
        private double? _calmPillUntil;
        private bool _actionCaptionRestoreIdle;
        private PointF _vel;

        public BuddyState State = BuddyState.Idle;
        public BuddyState PreviousState = BuddyState.Idle;
        public string LabelText = "";
        public PointF Tip;
        public float Tilt;
        public float Scale = 1f;
        public float SquishScaleX = 1f;
        public float SquishScaleY = 1f;
        public float Breath;
        public float Shake;
        public double MicLevel;
        public double RawMicLevel;
        public bool ShowBuddy = true;
        public bool FollowPointer = true;

        public DropFlight Flight;
        public BuddyBubble Bubble;
        public PointF? RipplePoint;
        public double RippleStart;
        public double? BurstStart;

        public event Action ActivityStarted;

        public double Now { get { return _clock.Elapsed.TotalSeconds; } }

        public float StateBlend
        {
            get
            {
                double elapsed = Now - _stateCrossfadeStart;
                if (elapsed >= StateCrossfadeDuration) return 1f;
                if (elapsed <= 0.0) return 0f;
                double u = elapsed / StateCrossfadeDuration;
                return (float)(u * u * (3.0 - 2.0 * u));
            }
        }

        public bool IsStateTransitioning
        {
            get { return (Now - _stateCrossfadeStart) < StateCrossfadeDuration; }
        }

        public bool IsLandingSquishing
        {
            get { return _landSquishStart.HasValue; }
        }

        public bool HasActiveBubble()
        {
            BuddyBubble b = Bubble;
            return b != null && !b.Expired(Now);
        }

        public bool IsBubbleAnimating()
        {
            BuddyBubble b = Bubble;
            return b != null && b.IsAnimating(Now);
        }

        public bool IsCalmPillExpired(double now)
        {
            return _calmPillUntil.HasValue && now >= _calmPillUntil.Value;
        }

        public double RippleProgress
        {
            get
            {
                if (!RipplePoint.HasValue) return 0.0;
                double elapsed = Now - RippleStart;
                if (elapsed < 0.0 || elapsed >= 0.65) return 0.0;
                return Math.Max(0.001, Math.Min(1.0, elapsed / 0.65));
            }
        }

        public bool IsChasingCursor(Point cursor)
        {
            if (!ShowBuddy || !FollowPointer) return false;
            if (State == BuddyState.Working || State == BuddyState.Waiting) return false;
            if (_holdUntil.HasValue && Now < _holdUntil.Value) return false;
            float dx = (cursor.X + 24f) - Tip.X;
            float dy = (cursor.Y + 20f) - Tip.Y;
            float distSq = dx * dx + dy * dy;
            float velSq = _vel.X * _vel.X + _vel.Y * _vel.Y;
            return distSq > 2.25f || velSq > 16f;
        }

        private void NotifyActivity()
        {
            var ev = ActivityStarted;
            if (ev != null) ev();
        }

        public BuddyAnimator()
        {
            Point p = Win32.CursorPosition();
            Tip = new PointF(p.X + 24, p.Y + 20);
        }

        public void SetBrainLabel(string label)
        {
            BuddyState s = BuddyState.Idle;
            switch (label)
            {
                case "Listening": s = BuddyState.Idle; break;
                case "Listening (mic)": s = BuddyState.Listening; break;
                case "Thinking": s = BuddyState.Thinking; break;
                case "Transcribing...": s = BuddyState.Thinking; break;
                case "Working": s = BuddyState.Working; break;
                case "Paused": s = BuddyState.Paused; break;
                case "Waiting for you": s = BuddyState.Waiting; break;
                case "Error": s = BuddyState.Error; break;
                case "Done": s = BuddyState.Done; break;
                default: s = BuddyState.Idle; break;
            }
            SetState(s, s == BuddyState.Idle ? "" : label);
        }

        public void SetState(BuddyState s, string label = null)
        {
            double t = Now;
            bool changed = s != State;
            if (changed)
            {
                PreviousState = State;
                _lastStateChange = t;
                _stateCrossfadeStart = t;
            }
            State = s;
            LabelText = label != null ? label : (s == BuddyState.Idle ? "" : s.ToString());
            _actionCaptionUntil = null;
            _actionCaptionRestoreIdle = false;
            _errorStart = s == BuddyState.Error ? (double?)t : null;
            if (s == BuddyState.Done)
            {
                BurstStart = t;
                DismissTranscriptBubble();
            }
            bool isCalmPill = (s == BuddyState.Done) ||
                string.Equals(LabelText, "Done", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(LabelText, "Ready", StringComparison.OrdinalIgnoreCase);
            _calmPillUntil = (isCalmPill && !string.IsNullOrEmpty(LabelText)) ? (double?)(t + CalmPillHoldSeconds) : null;
            if (s == BuddyState.Done)
            {
                _stateReset = t + 1.2;
            }
            else if (s == BuddyState.Error)
            {
                _stateReset = t + 3.5;
            }
            else
            {
                _stateReset = null;
            }
            if (changed || s != BuddyState.Idle) NotifyActivity();
        }

        public void ShowActionCaption(string label, double durationSec = DefaultActionCaptionSeconds)
        {
            string clean = (label ?? "").Trim();
            if (string.IsNullOrEmpty(clean)) return;
            DismissTranscriptBubble();
            double dur = Math.Max(0.4, Math.Min(4.0, durationSec));
            double t = Now;
            if (State == BuddyState.Working)
            {
                LabelText = clean;
                _calmPillUntil = null;
                _actionCaptionUntil = t + dur;
                NotifyActivity();
            }
            else if (State == BuddyState.Idle || State == BuddyState.Done)
            {
                SetState(BuddyState.Working, clean);
                _actionCaptionUntil = t + dur;
                _actionCaptionRestoreIdle = true;
            }
        }

        public void FlyTo(Point target, bool hold = false, Action onLanded = null)
        {
            double t = Now;
            bool reduceMotion = BuddyMotion.IsReducedMotionEnabled();
            PointF endPt = new PointF(target.X, target.Y);
            if (reduceMotion)
            {
                Tip = endPt;
                Tilt = 0f;
                Scale = 1f;
                _vel = PointF.Empty;
                // Zero-displacement settle flight so Reduced Motion skips arc/tilt/trail while preserving Flight contracts
                Flight = new DropFlight { Start = endPt, Control = endPt, End = endPt, Duration = 0.05, StartTime = t };
                _holdUntil = hold ? (double?)(t + 8.05) : null;
                if (onLanded != null)
                {
                    lock (_landings)
                    {
                        _landings.Add(new LandingEntry
                        {
                            DueTime = t + 0.15,
                            Callback = onLanded
                        });
                    }
                }
            }
            else
            {
                Flight = DropFlight.Plan(Tip, endPt, t);
                _holdUntil = hold ? (double?)(t + Flight.Duration + 8.0) : null;
                if (onLanded != null)
                {
                    lock (_landings)
                    {
                        _landings.Add(new LandingEntry
                        {
                            DueTime = Flight.StartTime + Flight.Duration + 0.05,
                            Callback = onLanded
                        });
                    }
                }
            }
            NotifyActivity();
        }

        public void CancelPendingLandings()
        {
            lock (_landings)
            {
                _landings.Clear();
            }
        }

        public void ReleaseHold()
        {
            _holdUntil = null;
            _vel = PointF.Empty;
        }

        public void ShowSay(string text)
        {
            Bubble = new BuddyBubble { Text = text ?? "", IsTranscript = false, StartTime = Now };
            NotifyActivity();
        }

        public void ShowTranscript(string text)
        {
            Bubble = new BuddyBubble { Text = text ?? "", IsTranscript = true, StartTime = Now };
            NotifyActivity();
        }

        public void DismissTranscriptBubble()
        {
            BuddyBubble b = Bubble;
            if (b != null && b.IsTranscript)
            {
                Bubble = null;
                NotifyActivity();
            }
        }

        public void ClearBubble()
        {
            if (Bubble != null)
            {
                Bubble = null;
                NotifyActivity();
            }
        }

        public void Advance(Point cursor)
        {
            double t = Now;
            double dt = _lastAdvance == 0 ? 1.0 / 60.0 : Math.Min(0.05, t - _lastAdvance);
            _lastAdvance = t;
            bool reduceMotion = BuddyMotion.IsReducedMotionEnabled();

            double tau = RawMicLevel > MicLevel ? 0.04 : 0.18;
            MicLevel += (RawMicLevel - MicLevel) * (1.0 - Math.Exp(-dt / tau));

            if (Flight != null)
            {
                if (reduceMotion)
                {
                    Tip = Flight.End;
                    Tilt = 0f;
                    Scale = 1f;
                }
                else
                {
                    Flight.Pose(t, out Tip, out Tilt, out Scale);
                }
                if (Flight.Finished(t))
                {
                    RipplePoint = Flight.End;
                    RippleStart = t;
                    Flight = null;
                    Tilt = 0f;
                    Scale = 1f;
                    _vel = PointF.Empty;
                    if (!reduceMotion)
                    {
                        _landSquishStart = t;
                    }
                }
            }
            else if (FollowPointer && State != BuddyState.Working && State != BuddyState.Waiting && !(_holdUntil.HasValue && t < _holdUntil.Value))
            {
                float tx = cursor.X + 24f;
                float ty = cursor.Y + 20f;
                if (reduceMotion)
                {
                    Tip = new PointF(tx, ty);
                    _vel = PointF.Empty;
                }
                else
                {
                    double k = 120.0;
                    double damp = 2.0 * Math.Sqrt(k) * 0.72;
                    double ax = k * (tx - Tip.X) - damp * _vel.X;
                    double ay = k * (ty - Tip.Y) - damp * _vel.Y;
                    _vel = new PointF((float)(_vel.X + ax * dt), (float)(_vel.Y + ay * dt));
                    Tip = new PointF((float)(Tip.X + _vel.X * dt), (float)(Tip.Y + _vel.Y * dt));
                }
            }

            // Subtle 120ms volume-preserving landing squish-settle spring
            if (!reduceMotion && _landSquishStart.HasValue)
            {
                double elapsed = t - _landSquishStart.Value;
                if (elapsed >= LandingSquishDuration || elapsed < 0.0)
                {
                    _landSquishStart = null;
                    SquishScaleX = 1f;
                    SquishScaleY = 1f;
                }
                else
                {
                    double u = elapsed / LandingSquishDuration;
                    double spring = Math.Sin(u * Math.PI * 1.5) * (1.0 - u);
                    SquishScaleX = (float)(1.0 + 0.11 * spring);
                    SquishScaleY = (float)(1.0 - 0.10 * spring);
                }
            }
            else
            {
                _landSquishStart = null;
                SquishScaleX = 1f;
                SquishScaleY = 1f;
            }

            if (!reduceMotion && Flight == null && t - _lastStateChange > 2.0)
            {
                Breath = (float)((1.0 - Math.Cos(2.0 * Math.PI * (t - _lastStateChange - 2.0) / 3.6)) / 2.0);
            }
            else Breath = 0f;

            if (!reduceMotion && _errorStart.HasValue && t - _errorStart.Value < 0.4)
            {
                double u = (t - _errorStart.Value) / 0.4;
                Shake = (float)(6.0 * Math.Sin(u * 3.0 * 2.0 * Math.PI) * (1.0 - u));
            }
            else Shake = 0f;

            if (_calmPillUntil.HasValue && t >= _calmPillUntil.Value)
            {
                _calmPillUntil = null;
                if (State == BuddyState.Done ||
                    string.Equals(LabelText, "Done", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(LabelText, "Ready", StringComparison.OrdinalIgnoreCase))
                {
                    LabelText = "";
                }
            }
            if (_stateReset.HasValue && t > _stateReset.Value)
            {
                _stateReset = null;
                SetState(BuddyState.Idle, "");
            }
            if (_actionCaptionUntil.HasValue && t >= _actionCaptionUntil.Value)
            {
                _actionCaptionUntil = null;
                bool restoreIdle = _actionCaptionRestoreIdle;
                _actionCaptionRestoreIdle = false;
                if (State == BuddyState.Working)
                {
                    if (restoreIdle)
                    {
                        SetState(BuddyState.Idle, "");
                    }
                    else
                    {
                        LabelText = "Working";
                    }
                }
            }
            BuddyBubble curBubble = Bubble;
            if (curBubble != null && curBubble.Expired(t)) Bubble = null;
            if (_holdUntil.HasValue && t >= _holdUntil.Value) { _holdUntil = null; _vel = PointF.Empty; }
            if (RipplePoint.HasValue && t - RippleStart > 0.65) RipplePoint = null;
            if (BurstStart.HasValue && t - BurstStart.Value > 0.65) BurstStart = null;

            List<Action> dueCallbacks = null;
            lock (_landings)
            {
                if (_landings.Count > 0)
                {
                    for (int i = _landings.Count - 1; i >= 0; i--)
                    {
                        if (_landings[i].DueTime <= t)
                        {
                            if (dueCallbacks == null) dueCallbacks = new List<Action>();
                            dueCallbacks.Add(_landings[i].Callback);
                            _landings.RemoveAt(i);
                        }
                    }
                }
            }
            if (dueCallbacks != null)
            {
                for (int i = dueCallbacks.Count - 1; i >= 0; i--)
                {
                    try { dueCallbacks[i](); } catch { }
                }
            }
        }
    }
}
