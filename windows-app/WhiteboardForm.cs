using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace FreefallWindows
{
    public sealed class WhiteboardCommand
    {
        public string Verb = "";
        public double X;
        public double Y;
        public double W;
        public double H;
        public double Rx;
        public double Ry;
        public double X1;
        public double Y1;
        public double X2;
        public double Y2;
        public string Text = "";
        public string ColorName = "cyan";
        public string SizeName = "md";
        public bool Curved;
        public List<PointF> Points = new List<PointF>();
    }

    public sealed class BoardStepContext
    {
        public bool Active;
        public string Kind = "board";
        public string Title = "";
        public int StepIndex = 1;
        public int StepTotal = 1;
        public string StepNarration = "";
        public List<string> StepDrawings = new List<string>();
        public bool Clarifying;

        public Dictionary<string, object> ToWireDict()
        {
            return new Dictionary<string, object>
            {
                { "active", Active },
                { "kind", string.IsNullOrWhiteSpace(Kind) ? "board" : Kind.Trim().ToLowerInvariant() },
                { "title", Title ?? "" },
                { "step_index", Math.Max(1, StepIndex) },
                { "step_total", Math.Max(1, StepTotal) },
                { "step_narration", StepNarration ?? "" },
                { "step_drawings", StepDrawings != null ? StepDrawings.ToArray() : new string[0] },
                { "clarifying", Clarifying }
            };
        }
    }

    /// <summary>
    /// Updraft interactive dark chalkboard / light whiteboard visual tutor with
    /// progressive 60 FPS hand-drawn chalk animation, step-by-step narration sync,
    /// multi-page wb_clear history, deterministic organic sketch wobble, and interactive user co-drawing.
    /// </summary>
    public sealed class WhiteboardForm : Form
    {
        public const float VirtualWidth = 1000f;
        public const float VirtualHeight = 600f;

        private const int HeaderHeight = 38;
        private const int NarrationHeight = 56;
        private const int ClarifyBarHeight = 44;
        private const int ToolbarHeight = 44;
        private const int ResizeGripMargin = 7;

        private const int WM_NCHITTEST = 0x0084;
        private const int WM_EXITSIZEMOVE = 0x0232;
        private const int HTLEFT = 10;
        private const int HTRIGHT = 11;
        private const int HTTOP = 12;
        private const int HTTOPLEFT = 13;
        private const int HTTOPRIGHT = 14;
        private const int HTBOTTOM = 15;
        private const int HTBOTTOMLEFT = 16;
        private const int HTBOTTOMRIGHT = 17;

        private sealed class ChalkStroke
        {
            public WhiteboardCommand Cmd;
            public int Seed;
            public double StartTimeSec;
            public double DurationSec;
            public List<PointF> PathPoints = new List<PointF>();
            public List<float> CumulativeLengths = new List<float>();
            public float TotalLength;
            public List<PointF> ArrowWing1 = new List<PointF>();
            public List<PointF> ArrowWing2 = new List<PointF>();

            public double ProgressAt(double nowSec)
            {
                if (DurationSec <= 0.001) return 1.0;
                double t = (nowSec - StartTimeSec) / DurationSec;
                if (t <= 0.0) return 0.0;
                if (t >= 1.0) return 1.0;
                // Smooth cubic ease-out for natural chalk glide
                double inv = 1.0 - t;
                return 1.0 - (inv * inv * inv);
            }
        }

        private sealed class BoardStep
        {
            public string Narration = "";
            public List<ChalkStroke> Strokes = new List<ChalkStroke>();
            public bool StartsFreshPage;
            public bool IsClarification;
            public string StepBadgeLabel = "";
            public string ClarificationTitle = "";
            public int ParentLessonStepNumber;
        }

        private sealed class UserChalkStroke
        {
            public string ColorName = "yellow";
            public List<PointF> VirtualPoints = new List<PointF>();
        }

        private sealed class UserBoardEdit
        {
            public bool IsErase;
            public int Index;
            public UserChalkStroke Stroke;
        }

        private sealed class SwatchButton : Control
        {
            public string ColorName = "cyan";
            public Color SwatchColor = Color.Cyan;
            public bool Selected;
            private bool _hover;

            public SwatchButton()
            {
                DoubleBuffered = true;
                Cursor = Cursors.Hand;
                Size = new Size(20, 20);
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                base.OnMouseEnter(e);
                _hover = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _hover = false;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Parent != null ? Parent.BackColor : Color.Black);

                if (Selected || _hover)
                {
                    Color ringColor = Selected ? Color.FromArgb(230, SwatchColor) : Color.FromArgb(120, SwatchColor);
                    using (var pen = new Pen(ringColor, Selected ? 1.8f : 1.1f))
                    {
                        g.DrawEllipse(pen, 1.5f, 1.5f, Width - 3.5f, Height - 3.5f);
                    }
                }
                using (var br = new SolidBrush(SwatchColor))
                {
                    g.FillEllipse(br, 4.5f, 4.5f, Width - 9f, Height - 9f);
                }
            }
        }

        private sealed class BoardPillButton : Control
        {
            public Color FillColor = Color.FromArgb(255, 0x1A, 0x20, 0x2E);
            public Color TextColor = Color.FromArgb(255, 0xF8, 0xFA, 0xFC);
            public Color BorderColor = Color.FromArgb(255, 0x24, 0x2C, 0x3D);
            public Color DisabledFillColor = Color.FromArgb(255, 0x16, 0x1B, 0x26);
            public Color DisabledTextColor = Color.FromArgb(255, 0x5A, 0x65, 0x7A);
            public Color DisabledBorderColor = Color.FromArgb(255, 0x20, 0x26, 0x34);
            public int CornerRadius = 7;
            public bool ShowMicIcon;
            private bool _hover;
            private bool _pressed;

            public BoardPillButton()
            {
                DoubleBuffered = true;
                Cursor = Cursors.Hand;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                base.OnMouseEnter(e);
                _hover = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _hover = false;
                _pressed = false;
                Invalidate();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left && Enabled)
                {
                    _pressed = true;
                    Invalidate();
                }
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (_pressed)
                {
                    _pressed = false;
                    Invalidate();
                }
            }

            protected override void OnEnabledChanged(EventArgs e)
            {
                base.OnEnabledChanged(e);
                Cursor = Enabled ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Parent != null ? Parent.BackColor : Color.Black);

                Color fill = Enabled ? FillColor : DisabledFillColor;
                Color text = Enabled ? TextColor : DisabledTextColor;
                Color border = Enabled ? BorderColor : DisabledBorderColor;
                if (Enabled && _pressed)
                {
                    fill = Color.FromArgb(fill.A, Math.Max(0, fill.R - 14), Math.Max(0, fill.G - 14), Math.Max(0, fill.B - 14));
                }
                else if (Enabled && _hover)
                {
                    int delta = (fill.R + fill.G + fill.B) > 380 ? -10 : 14;
                    fill = Color.FromArgb(fill.A,
                        Math.Max(0, Math.Min(255, fill.R + delta)),
                        Math.Max(0, Math.Min(255, fill.G + delta)),
                        Math.Max(0, Math.Min(255, fill.B + delta)));
                }

                RectangleF rect = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
                using (GraphicsPath path = RoundedRectPath(rect, CornerRadius))
                {
                    using (var br = new SolidBrush(fill))
                    {
                        g.FillPath(br, path);
                    }
                    if (border.A > 0)
                    {
                        using (var pen = new Pen(border, 1f))
                        {
                            g.DrawPath(pen, path);
                        }
                    }
                }
                if (ShowMicIcon)
                {
                    DrawMicGlyph(g, new RectangleF((Width - 12f) * 0.5f, (Height - 14f) * 0.5f, 12f, 14f), text);
                }
                else
                {
                    using (var br = new SolidBrush(text))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                    {
                        g.DrawString(Text ?? "", Font, br, new RectangleF(0f, 0f, Width, Height), sf);
                    }
                }
            }

            private static void DrawMicGlyph(Graphics g, RectangleF r, Color color)
            {
                using (var pen = new Pen(color, 1.55f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    float cx = r.X + r.Width * 0.5f;
                    float capW = r.Width * 0.44f;
                    float capH = r.Height * 0.50f;
                    using (var capPath = RoundedRectPath(new RectangleF(cx - capW * 0.5f, r.Y + 0.5f, capW, capH), capW * 0.5f))
                    {
                        g.DrawPath(pen, capPath);
                    }
                    float arcW = r.Width * 0.80f;
                    float arcH = r.Height * 0.48f;
                    g.DrawArc(pen, cx - arcW * 0.5f, r.Y + r.Height * 0.24f, arcW, arcH, 0f, 180f);
                    float stemTop = r.Y + r.Height * 0.72f;
                    float stemBot = r.Y + r.Height * 0.94f;
                    g.DrawLine(pen, cx, stemTop, cx, stemBot);
                    g.DrawLine(pen, cx - r.Width * 0.26f, stemBot, cx + r.Width * 0.26f, stemBot);
                }
            }

            private static GraphicsPath RoundedRectPath(RectangleF r, float radius)
            {
                float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
                var p = new GraphicsPath();
                p.AddArc(r.Left, r.Top, d, d, 180f, 90f);
                p.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
                p.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
                p.CloseFigure();
                return p;
            }
        }

        private sealed class BoardCanvasPanel : Panel
        {
            public BoardCanvasPanel()
            {
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }
        }

        private static readonly string[] UserSwatchNames = new[] { "cyan", "green", "yellow", "orange", "white" };

        private readonly Stopwatch _animClock = Stopwatch.StartNew();
        private readonly Timer _animTimer;
        private readonly Timer _copiedTimer;
        private readonly Timer _copiedNotesTimer;
        private readonly Timer _micPulseTimer;
        private readonly Timer _speakPulseTimer;
        private readonly ToolTip _toolTip = new ToolTip();

        private readonly List<BoardStep> _steps = new List<BoardStep>();
        private readonly List<UserChalkStroke> _userStrokes = new List<UserChalkStroke>();
        private readonly Stack<UserBoardEdit> _userUndoStack = new Stack<UserBoardEdit>();
        private UserChalkStroke _activeUserStroke;
        private PointF _activeStrokeAnchor;
        private bool _isErasingDrag = false;
        private int _currentStepIndex = 0;
        private int _strokeSeedCounter = 1;
        private bool _sessionActive = false;
        private bool _showAllMode = false;

        // Non-destructive mid-lesson clarification state
        private bool _awaitingClarification = false;
        private bool _clarificationInserted = false;
        private int _clarificationInsertIndex = -1;
        private int _clarificationParentStepNum = 1;
        private bool _clarifyBarVisible = false;
        private bool _clarifyBusy = false;
        private bool _clarifyMicRecording = false;
        private double _micPulsePhase = 0.0;
        private bool _isSpeaking = false;
        private double _speakPulsePhase = 0.0;
        private readonly object _contextLock = new object();
        private BoardStepContext _cachedContext;

        // Board preferences
        private bool _darkBoard = true;
        private bool _pinnedTopMost = true;
        private bool _visibleToAi = true;
        private double _drawSpeed = 1.0; // 0.7 = Slow, 1.0 = Normal, 1.45 = Fast
        private bool _chalkPenEnabled = true;
        private bool _eraserEnabled = false;
        private string _userChalkColor = "yellow";
        private string _lessonTitle = "Updraft Board";
        private string _sessionId = Guid.NewGuid().ToString("N");
        private bool _autoSaveEnabled = true;
        private string _handFontFamily;

        // UI controls
        private readonly Panel _headerPanel;
        private readonly Label _badgeLabel;
        private readonly Label _titleLabel;
        private readonly BoardPillButton _savedBtn;
        private ContextMenuStrip _savedMenu;
        private readonly BoardPillButton _speedBtn;
        private readonly BoardPillButton _aiSeeBtn;
        private readonly BoardPillButton _themeBtn;
        private readonly BoardPillButton _pinBtn;
        private readonly BoardPillButton _closeBtn;

        private readonly BoardCanvasPanel _canvasPanel;
        private readonly Panel _narrationPanel;
        private readonly Label _narrationStepTag;
        private readonly Label _clarifyStatusLabel;
        private readonly Label _narrationLabel;

        // Inline Follow-Up / Clarify Bar
        private readonly Panel _clarifyPanel;
        private readonly Panel _clarifyInputWrap;
        private readonly TextBox _clarifyInput;
        private readonly Label _clarifyPlaceholder;
        private readonly BoardPillButton _clarifyAskBtn;
        private readonly BoardPillButton _clarifyMicBtn;
        private readonly BoardPillButton _chipWhyBtn;
        private readonly BoardPillButton _chipSimplerBtn;
        private readonly BoardPillButton _chipExampleBtn;

        private readonly Panel _toolbarPanel;
        private readonly BoardPillButton _backBtn;
        private readonly Label _stepCountLabel;
        private readonly BoardPillButton _replayBtn;
        private readonly BoardPillButton _nextBtn;
        private readonly BoardPillButton _allBtn;
        private readonly BoardPillButton _clarifyBtn;
        private readonly BoardPillButton _chalkBtn;
        private readonly BoardPillButton _eraserBtn;
        private readonly List<SwatchButton> _swatches = new List<SwatchButton>();
        private readonly BoardPillButton _undoBtn;
        private readonly BoardPillButton _clearMineBtn;
        private readonly BoardPillButton _copyNotesBtn;
        private readonly BoardPillButton _copyPngBtn;
        private readonly BoardPillButton _exportSheetBtn;
        private readonly Timer _exportedTimer;

        public event Action<string> StepNarrationRequested;
        public event Action<int, string> StepActivated;
        public event Action LessonDismissed;
        public event Action VisibilityChanged;
        public event Action<string> ClarifySubmitted;
        public event Action ClarifyMicDown;
        public event Action ClarifyMicUp;
        public event Action<double> DrawSpeedChanged;

        public bool IsDarkBoard { get { return _darkBoard; } }
        public double DrawSpeed { get { return _drawSpeed; } }
        public string SpeedButtonText { get { return _speedBtn != null ? (_speedBtn.Text ?? "") : ""; } }
        public string SavedButtonText { get { return _savedBtn != null ? (_savedBtn.Text ?? "") : ""; } }
        public string SessionId { get { return _sessionId; } }
        public bool AutoSaveEnabled { get { return _autoSaveEnabled; } set { _autoSaveEnabled = value; } }
        public bool IsSpeaking { get { return _isSpeaking; } }
        public bool IsEraserEnabled { get { return _eraserEnabled; } }
        public int UserStrokeCount { get { return _userStrokes.Count; } }
        public bool IsSessionActive { get { return _sessionActive && Visible; } }
        public bool HasSteps { get { return _steps.Count > 0; } }
        public int StepCount { get { return _steps.Count; } }
        public int CurrentStepIndex { get { return _currentStepIndex; } }
        public int CurrentPageStartStepIndex { get { return ComputePageStart(_currentStepIndex); } }
        public bool IsClarifyBarVisible { get { return _clarifyBarVisible; } }
        public bool IsClarifyBusy { get { return _clarifyBusy; } }
        public bool IsAwaitingClarification { get { return _awaitingClarification; } }
        public bool IsCurrentStepClarification
        {
            get
            {
                return _steps.Count > 0 && _currentStepIndex >= 0 && _currentStepIndex < _steps.Count && _steps[_currentStepIndex].IsClarification;
            }
        }
        public string CurrentStepBadgeLabel
        {
            get
            {
                if (_steps.Count == 0 || _currentStepIndex < 0 || _currentStepIndex >= _steps.Count) return "";
                return _steps[_currentStepIndex].StepBadgeLabel ?? "";
            }
        }
        public string CurrentNarration
        {
            get
            {
                if (_steps.Count == 0 || _currentStepIndex < 0 || _currentStepIndex >= _steps.Count) return "";
                return (_steps[_currentStepIndex].Narration ?? "").Trim();
            }
        }
        public string NarrationHeaderText { get { return _narrationStepTag != null ? (_narrationStepTag.Text ?? "") : ""; } }
        public string NarrationBodyText { get { return _narrationLabel != null ? (_narrationLabel.Text ?? "") : ""; } }
        public string NextButtonText { get { return _nextBtn != null ? (_nextBtn.Text ?? "") : ""; } }
        public bool VisibleToAi { get { return _visibleToAi; } }
        public string LessonTitle { get { return _lessonTitle; } }

        public int GetVisibleStrokeCount(int stepIdx)
        {
            List<int> vis = GetVisibleStepIndices(stepIdx);
            int total = 0;
            for (int i = 0; i < vis.Count; i++)
            {
                total += _steps[vis[i]].Strokes.Count;
            }
            return total;
        }

        public void EndSession()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(EndSession)); } catch { }
                return;
            }
            AutoSaveCurrentSession();
            _sessionActive = false;
        }

        public void AutoSaveCurrentSession()
        {
            if (!_autoSaveEnabled || !HasLessonContent()) return;
            try
            {
                SavedBoardSession snap = ExportSession();
                if (snap != null && snap.Steps != null && snap.Steps.Count > 0)
                {
                    BoardHistoryStore.SaveSession(snap);
                }
            }
            catch { }
        }

        public SavedBoardSession ExportSession()
        {
            if (string.IsNullOrWhiteSpace(_sessionId))
            {
                _sessionId = Guid.NewGuid().ToString("N");
            }
            var exportedSteps = new List<SavedBoardStep>();
            for (int i = 0; i < _steps.Count; i++)
            {
                BoardStep st = _steps[i];
                if (st == null) continue;
                var cmds = new List<SavedBoardCmd>();
                if (st.Strokes != null)
                {
                    for (int k = 0; k < st.Strokes.Count; k++)
                    {
                        ChalkStroke stroke = st.Strokes[k];
                        if (stroke != null && stroke.Cmd != null)
                        {
                            SavedBoardCmd sc = SavedBoardCmd.FromWhiteboardCommand(stroke.Cmd);
                            if (sc != null) cmds.Add(sc);
                        }
                    }
                }
                if (cmds.Count == 0 && string.IsNullOrWhiteSpace(st.Narration) && string.IsNullOrWhiteSpace(st.StepBadgeLabel))
                {
                    continue;
                }
                exportedSteps.Add(new SavedBoardStep
                {
                    Narration = st.Narration ?? "",
                    StartsFreshPage = st.StartsFreshPage,
                    IsClarification = st.IsClarification,
                    StepBadgeLabel = st.StepBadgeLabel ?? "",
                    Commands = cmds
                });
            }
            return new SavedBoardSession
            {
                Id = _sessionId,
                Title = string.IsNullOrWhiteSpace(_lessonTitle) ? "Updraft Board" : _lessonTitle.Trim(),
                SavedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                Steps = exportedSteps,
                StepCount = exportedSteps.Count
            };
        }

        public void LoadSavedSession(SavedBoardSession session)
        {
            if (session == null) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<SavedBoardSession>(LoadSavedSession), session); } catch { }
                return;
            }

            _animTimer.Stop();
            _awaitingClarification = false;
            _clarificationInserted = false;
            _clarificationInsertIndex = -1;
            if (_clarifyBusy) SetClarifyBusy(false);

            _sessionId = string.IsNullOrWhiteSpace(session.Id) ? Guid.NewGuid().ToString("N") : session.Id.Trim();
            _lessonTitle = string.IsNullOrWhiteSpace(session.Title) ? "Updraft Board" : session.Title.Trim();
            _titleLabel.Text = _lessonTitle;
            Text = "Updraft Board \u2014 " + _lessonTitle;

            _steps.Clear();
            _userStrokes.Clear();
            _userUndoStack.Clear();
            _activeUserStroke = null;
            _showAllMode = false;
            _strokeSeedCounter = 1;

            int mainStepCount = 0;
            if (session.Steps != null)
            {
                for (int i = 0; i < session.Steps.Count; i++)
                {
                    SavedBoardStep savedStep = session.Steps[i];
                    if (savedStep == null) continue;
                    if (!savedStep.IsClarification) mainStepCount++;

                    var step = new BoardStep
                    {
                        Narration = savedStep.Narration ?? "",
                        StartsFreshPage = savedStep.StartsFreshPage,
                        IsClarification = savedStep.IsClarification,
                        StepBadgeLabel = savedStep.StepBadgeLabel ?? "",
                        ParentLessonStepNumber = Math.Max(1, mainStepCount)
                    };

                    if (savedStep.Commands != null)
                    {
                        for (int k = 0; k < savedStep.Commands.Count; k++)
                        {
                            SavedBoardCmd sc = savedStep.Commands[k];
                            if (sc == null) continue;
                            WhiteboardCommand cmd = sc.ToWhiteboardCommand();
                            ChalkStroke stroke = BuildStroke(cmd, _strokeSeedCounter++, 0.0);
                            if (_drawSpeed > 0.01 && Math.Abs(_drawSpeed - 1.0) > 0.001)
                            {
                                stroke.DurationSec = Math.Max(0.15, stroke.DurationSec / _drawSpeed);
                            }
                            step.Strokes.Add(stroke);
                        }
                    }

                    _steps.Add(step);
                }
            }

            if (_steps.Count == 0)
            {
                _steps.Add(new BoardStep());
            }

            _currentStepIndex = 0;
            _sessionActive = true;
            AnimateStep(0);
            UpdateStepControls();
            ClampToWorkingArea();
            if (!Visible)
            {
                Show();
            }
            BringToFront();
            _canvasPanel.Invalidate();
        }

        public static string FormatSavedBoardLabel(SavedBoardSession session)
        {
            if (session == null) return "Saved Board Lesson";
            string title = string.IsNullOrWhiteSpace(session.Title) ? "Updraft Board" : session.Title.Trim();
            if (title.Length > 40) title = title.Substring(0, 39).TrimEnd() + "\u2026";
            int stepCnt = (session.Steps != null && session.Steps.Count > 0) ? session.Steps.Count : Math.Max(1, session.StepCount);
            string when = "";
            DateTime utc;
            if (!string.IsNullOrWhiteSpace(session.SavedUtc) &&
                DateTime.TryParse(session.SavedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc))
            {
                DateTime local = utc.ToLocalTime();
                if (local.Date == DateTime.Today) when = "Today " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
                else if (local.Date == DateTime.Today.AddDays(-1)) when = "Yesterday " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
                else when = local.ToString("MMM d HH:mm", CultureInfo.InvariantCulture);
            }
            string stepsText = stepCnt.ToString(CultureInfo.InvariantCulture) + (stepCnt == 1 ? " step" : " steps");
            return string.IsNullOrEmpty(when)
                ? string.Format(CultureInfo.InvariantCulture, "{0} ({1})", title, stepsText)
                : string.Format(CultureInfo.InvariantCulture, "{0} ({1} \u00B7 {2})", title, stepsText, when);
        }

        private void OpenSavedSessionsMenu()
        {
            if (_savedMenu != null)
            {
                try { _savedMenu.Dispose(); } catch { }
                _savedMenu = null;
            }

            _savedMenu = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink,
                ShowImageMargin = false,
                ShowCheckMargin = false,
                Font = new Font("Segoe UI", 8.4f)
            };

            List<SavedBoardSession> sessions = BoardHistoryStore.Load();
            if (sessions == null || sessions.Count == 0)
            {
                var emptyItem = new ToolStripMenuItem("No saved board lessons yet")
                {
                    Enabled = false,
                    BackColor = FreefallTheme.SurfaceElevated,
                    ForeColor = FreefallTheme.Ink3
                };
                _savedMenu.Items.Add(emptyItem);
            }
            else
            {
                int limit = Math.Min(15, sessions.Count);
                for (int i = 0; i < limit; i++)
                {
                    SavedBoardSession sess = sessions[i];
                    if (sess == null) continue;
                    string label = FormatSavedBoardLabel(sess).Replace("&", "&&");
                    var item = new ToolStripMenuItem(label)
                    {
                        BackColor = FreefallTheme.SurfaceElevated,
                        ForeColor = FreefallTheme.Ink
                    };
                    item.Click += delegate
                    {
                        LoadSavedSession(sess);
                        EmitStepActivated();
                    };
                    _savedMenu.Items.Add(item);
                }
            }

            _savedMenu.Show(_savedBtn, new Point(0, _savedBtn.Height + 3));
        }

        internal bool VerifyHeaderLayout(out string detail)
        {
            LayoutSubControls();
            if (_savedBtn == null || _speedBtn == null || _titleLabel == null)
            {
                detail = "Board header Saved or Speed pill missing";
                return false;
            }
            if (_savedBtn.Text != "Saved")
            {
                detail = "Saved pill text mismatch: '" + _savedBtn.Text + "'";
                return false;
            }
            if (_savedBtn.Right >= _speedBtn.Left || _titleLabel.Right > _savedBtn.Left)
            {
                detail = "Board header overlap: title=" + _titleLabel.Bounds + ", saved=" + _savedBtn.Bounds + ", speed=" + _speedBtn.Bounds;
                return false;
            }
            detail = "Board header OK (Saved=" + _savedBtn.Bounds + ", Speed=" + _speedBtn.Bounds + ")";
            return true;
        }

        public WhiteboardForm()
        {
            _handFontFamily = ResolveHandwritingFont();

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = _pinnedTopMost;
            ShowInTaskbar = true;
            KeyPreview = true;
            DoubleBuffered = true;
            Text = "Updraft Board";
            MinimumSize = new Size(560, 400);
            Size = new Size(880, 560);

            _animTimer = new Timer { Interval = 16 };
            _animTimer.Tick += OnAnimTick;

            _copiedTimer = new Timer { Interval = 1400 };
            _copiedTimer.Tick += delegate
            {
                _copiedTimer.Stop();
                if (_copyPngBtn != null && !_copyPngBtn.IsDisposed)
                {
                    _copyPngBtn.Text = "Copy PNG";
                    ApplyBoardChromeColors();
                }
            };

            _copiedNotesTimer = new Timer { Interval = 1400 };
            _copiedNotesTimer.Tick += delegate
            {
                _copiedNotesTimer.Stop();
                if (_copyNotesBtn != null && !_copyNotesBtn.IsDisposed)
                {
                    _copyNotesBtn.Text = "Copy Notes";
                    ApplyBoardChromeColors();
                }
            };

            _exportedTimer = new Timer { Interval = 1800 };
            _exportedTimer.Tick += delegate
            {
                _exportedTimer.Stop();
                if (_exportSheetBtn != null && !_exportSheetBtn.IsDisposed)
                {
                    _exportSheetBtn.Text = "Export";
                    ApplyBoardChromeColors();
                }
            };

            _micPulseTimer = new Timer { Interval = 55 };
            _micPulseTimer.Tick += delegate
            {
                if (IsDisposed || !_clarifyMicRecording)
                {
                    _micPulseTimer.Stop();
                    return;
                }
                _micPulsePhase += 0.34;
                if (_micPulsePhase > Math.PI * 2.0) _micPulsePhase -= Math.PI * 2.0;
                ApplyClarifyMicStyle();
            };

            _speakPulseTimer = new Timer { Interval = 60 };
            _speakPulseTimer.Tick += delegate
            {
                if (IsDisposed || !_isSpeaking || !Visible)
                {
                    _speakPulseTimer.Stop();
                    return;
                }
                _speakPulsePhase += 0.28;
                if (_speakPulsePhase > Math.PI * 2.0) _speakPulsePhase -= Math.PI * 2.0;
                if (_narrationPanel != null && !_narrationPanel.IsDisposed)
                {
                    _narrationPanel.Invalidate(new Rectangle(0, 0, _narrationPanel.Width, 24));
                }
            };

            // =================================================================
            // 1. Draggable Header Bar
            // =================================================================
            _headerPanel = new Panel { Height = HeaderHeight };
            _headerPanel.MouseDown += DragHeaderMouseDown;

            _badgeLabel = new Label
            {
                Text = "UPDRAFT BOARD",
                Font = new Font("Segoe UI Semibold", 7.4f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(14, 12)
            };
            _badgeLabel.MouseDown += DragHeaderMouseDown;

            _titleLabel = new Label
            {
                Text = _lessonTitle,
                Font = new Font("Segoe UI Semibold", 9.6f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(116, 9),
                Size = new Size(322, 20)
            };
            _titleLabel.MouseDown += DragHeaderMouseDown;

            _savedBtn = MakeToolbarPill("Saved", 52, 24);
            _savedBtn.Click += delegate { OpenSavedSessionsMenu(); };
            _toolTip.SetToolTip(_savedBtn, "Load a saved Updraft Board lesson");

            _speedBtn = MakeToolbarPill("1\u00D7", 48, 24);
            _speedBtn.Click += delegate { CycleDrawSpeed(); };
            _toolTip.SetToolTip(_speedBtn, "Chalk drawing speed (Slow 0.7\u00D7 \u2192 1\u00D7 \u2192 Fast 1.45\u00D7)");

            _aiSeeBtn = MakeToolbarPill("AI Sees", 66, 24);
            _aiSeeBtn.Click += delegate { SetVisibleToAi(!_visibleToAi); };
            _toolTip.SetToolTip(_aiSeeBtn, "Toggle whether Updraft can see what you draw on this board");

            _themeBtn = MakeToolbarPill("Light", 54, 24);
            _themeBtn.Click += delegate { SetDarkBoard(!_darkBoard); };
            _toolTip.SetToolTip(_themeBtn, "Toggle Matte Dark Chalkboard / Clean Light Whiteboard");

            _pinBtn = MakeToolbarPill("Pin", 44, 24);
            _pinBtn.Click += delegate { SetPinnedTopMost(!_pinnedTopMost); };
            _toolTip.SetToolTip(_pinBtn, "Keep Updraft Board always on top");

            _closeBtn = MakeToolbarPill("\u2715", 28, 24);
            _closeBtn.Click += delegate { Hide(); };
            _toolTip.SetToolTip(_closeBtn, "Close Updraft Board (Ctrl+Shift+B to reopen)");

            _headerPanel.Controls.Add(_badgeLabel);
            _headerPanel.Controls.Add(_titleLabel);
            _headerPanel.Controls.Add(_savedBtn);
            _headerPanel.Controls.Add(_speedBtn);
            _headerPanel.Controls.Add(_aiSeeBtn);
            _headerPanel.Controls.Add(_themeBtn);
            _headerPanel.Controls.Add(_pinBtn);
            _headerPanel.Controls.Add(_closeBtn);

            // =================================================================
            // 2. Interactive Blackboard Canvas (1000x600 virtual space)
            // =================================================================
            _canvasPanel = new BoardCanvasPanel();
            _canvasPanel.Cursor = Cursors.Cross;
            _canvasPanel.Paint += OnCanvasPaint;
            _canvasPanel.MouseDown += OnCanvasMouseDown;
            _canvasPanel.MouseMove += OnCanvasMouseMove;
            _canvasPanel.MouseUp += OnCanvasMouseUp;

            // =================================================================
            // 3. Bottom Narration Strip (BELOW canvas — never covers drawings!)
            // =================================================================
            _narrationPanel = new Panel { Height = NarrationHeight };
            _narrationPanel.Paint += OnNarrationPanelPaint;
            _narrationStepTag = new Label
            {
                Text = "UPDRAFT TUTOR",
                Font = new Font("Segoe UI Semibold", 7.3f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(14, 7)
            };
            _clarifyStatusLabel = new Label
            {
                Text = "",
                Font = new Font("Segoe UI Semibold", 7.5f, FontStyle.Italic),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                Visible = false,
                Size = new Size(165, 16)
            };
            _narrationLabel = new Label
            {
                Text = "Ask Updraft to break down any problem step by step, or sketch on the board with chalk.",
                Font = new Font("Segoe UI", 9.0f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Cursor = Cursors.Hand,
                Location = new Point(14, 21),
                Size = new Size(780, 32)
            };
            _narrationLabel.Click += delegate
            {
                if (HasLessonContent())
                {
                    ReplayCurrentStep(speakNarration: true);
                }
            };
            _toolTip.SetToolTip(_narrationLabel, "Click to replay this step's voice & chalk animation (R)");
            _narrationPanel.Controls.Add(_narrationStepTag);
            _narrationPanel.Controls.Add(_clarifyStatusLabel);
            _narrationPanel.Controls.Add(_narrationLabel);

            // =================================================================
            // 3b. Inline Follow-Up / Clarify Bar (between narration & toolbar)
            // =================================================================
            _clarifyPanel = new Panel { Height = ClarifyBarHeight, Visible = false };
            _clarifyPanel.Paint += OnClarifyPanelPaint;

            _clarifyInputWrap = new Panel { Height = 28 };
            _clarifyInputWrap.Paint += OnClarifyInputWrapPaint;
            _clarifyInputWrap.Click += delegate { if (_clarifyInput != null) _clarifyInput.Focus(); };

            _clarifyInput = new TextBox
            {
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 8.8f),
                Location = new Point(10, 6),
                Size = new Size(340, 17),
                Visible = false
            };
            _clarifyInput.HandleCreated += delegate
            {
                Win32.SetCueBanner(_clarifyInput.Handle, _clarifyPlaceholder != null ? _clarifyPlaceholder.Text : "");
            };
            _clarifyInput.TextChanged += delegate { UpdateClarifyPlaceholderVisibility(); };
            _clarifyInput.GotFocus += delegate
            {
                UpdateClarifyPlaceholderVisibility();
                _clarifyInputWrap.Invalidate();
            };
            _clarifyInput.LostFocus += delegate
            {
                UpdateClarifyPlaceholderVisibility();
                _clarifyInputWrap.Invalidate();
            };
            _clarifyInput.KeyDown += OnClarifyInputKeyDown;

            _clarifyPlaceholder = new Label
            {
                Text = "Ask about Step 1 (e.g. 'why 256?', 'where did 248 come from?')...",
                Font = new Font("Segoe UI", 8.6f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Cursor = Cursors.IBeam,
                Location = new Point(10, 6),
                Size = new Size(340, 17)
            };
            _clarifyPlaceholder.Click += delegate { FocusClarifyInput(); };
            _clarifyInputWrap.Click += delegate { FocusClarifyInput(); };

            _clarifyInputWrap.Controls.Add(_clarifyInput);
            _clarifyInputWrap.Controls.Add(_clarifyPlaceholder);
            _clarifyPlaceholder.BringToFront();

            _clarifyAskBtn = MakeToolbarPill("Ask", 44, 28);
            _clarifyAskBtn.Click += delegate { SubmitClarifyInput(); };
            _toolTip.SetToolTip(_clarifyAskBtn, "Ask Updraft to clarify the current step (Enter)");

            _clarifyMicBtn = MakeToolbarPill("", 30, 28);
            _clarifyMicBtn.ShowMicIcon = true;
            _clarifyMicBtn.MouseDown += delegate(object s, MouseEventArgs me)
            {
                if (me.Button != MouseButtons.Left || _clarifyBusy) return;
                SetClarifyMicRecording(true);
                var ev = ClarifyMicDown;
                if (ev != null) { try { ev(); } catch { } }
            };
            _clarifyMicBtn.MouseUp += delegate(object s, MouseEventArgs me)
            {
                if (me.Button != MouseButtons.Left) return;
                if (_clarifyMicRecording)
                {
                    SetClarifyMicRecording(false);
                    var ev = ClarifyMicUp;
                    if (ev != null) { try { ev(); } catch { } }
                }
            };
            _toolTip.SetToolTip(_clarifyMicBtn, "Hold to talk and ask a follow-up question about this step");

            _chipWhyBtn = MakeToolbarPill("Why?", 46, 26);
            _chipWhyBtn.Click += delegate { SubmitClarifyQuestion("Explain why we do this step in more detail."); };
            _toolTip.SetToolTip(_chipWhyBtn, "Ask why we do this step in more detail");

            _chipSimplerBtn = MakeToolbarPill("Simpler", 56, 26);
            _chipSimplerBtn.Click += delegate { SubmitClarifyQuestion("Break down this step slower and simpler."); };
            _toolTip.SetToolTip(_chipSimplerBtn, "Break down this step slower and simpler");

            _chipExampleBtn = MakeToolbarPill("Example", 60, 26);
            _chipExampleBtn.Click += delegate { SubmitClarifyQuestion("Show a quick concrete example of this step."); };
            _toolTip.SetToolTip(_chipExampleBtn, "Show a quick concrete example of this step");

            _clarifyPanel.Controls.Add(_clarifyInputWrap);
            _clarifyPanel.Controls.Add(_clarifyAskBtn);
            _clarifyPanel.Controls.Add(_clarifyMicBtn);
            _clarifyPanel.Controls.Add(_chipWhyBtn);
            _clarifyPanel.Controls.Add(_chipSimplerBtn);
            _clarifyPanel.Controls.Add(_chipExampleBtn);

            // =================================================================
            // 4. Compact Bottom Toolbar
            // =================================================================
            _toolbarPanel = new Panel { Height = ToolbarHeight };
            _toolbarPanel.Paint += OnToolbarPanelPaint;

            _backBtn = MakeToolbarPill("\u25C0 Back", 58, 26);
            _backBtn.Click += delegate { StepBack(speakNarration: true); };

            _stepCountLabel = new Label
            {
                Text = "Step 1 / 1",
                Font = new Font("Segoe UI Semibold", 8.0f),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                UseMnemonic = false,
                Size = new Size(60, 26)
            };

            _replayBtn = MakeToolbarPill("\u21BB Replay", 60, 26);
            _replayBtn.Click += delegate { ReplayCurrentStep(speakNarration: true); };

            _nextBtn = MakeToolbarPill("Next \u25B6", 64, 26);
            _nextBtn.Click += delegate
            {
                if (_currentStepIndex + 1 < _steps.Count)
                {
                    StepNext(speakNarration: true);
                }
                else if (HasLessonContent())
                {
                    AutoSaveCurrentSession();
                    var ev = LessonDismissed;
                    if (ev != null)
                    {
                        try { ev(); } catch { }
                    }
                    Hide();
                }
            };

            _allBtn = MakeToolbarPill("All", 32, 26);
            _allBtn.Click += delegate { ShowAllStepsInstant(); };
            _toolTip.SetToolTip(_allBtn, "Jump to final step with all strokes drawn");

            _clarifyBtn = MakeToolbarPill("Clarify", 52, 26);
            _clarifyBtn.Click += delegate { ToggleClarifyBar(true); };
            _toolTip.SetToolTip(_clarifyBtn, "Ask a follow-up question about this step without losing upcoming steps (C or /)");

            _chalkBtn = MakeToolbarPill("Chalk", 46, 26);
            _chalkBtn.Click += delegate
            {
                _chalkPenEnabled = !_chalkPenEnabled;
                if (_chalkPenEnabled) _eraserEnabled = false;
                UpdateCanvasCursor();
                ApplyBoardChromeColors();
            };
            _toolTip.SetToolTip(_chalkBtn, "Toggle interactive user chalk pen (hold Shift while dragging for straight lines)");

            _eraserBtn = MakeToolbarPill("Eraser", 48, 26);
            _eraserBtn.Click += delegate
            {
                _eraserEnabled = !_eraserEnabled;
                if (_eraserEnabled) _chalkPenEnabled = false;
                UpdateCanvasCursor();
                ApplyBoardChromeColors();
            };
            _toolTip.SetToolTip(_eraserBtn, "Erase your own chalk strokes by clicking or dragging over them (Undo restores)");

            for (int i = 0; i < UserSwatchNames.Length; i++)
            {
                string cname = UserSwatchNames[i];
                var sw = new SwatchButton
                {
                    ColorName = cname,
                    SwatchColor = ResolveChalkColor(cname, _darkBoard),
                    Selected = string.Equals(cname, _userChalkColor, StringComparison.OrdinalIgnoreCase)
                };
                sw.Click += delegate
                {
                    _userChalkColor = cname;
                    _chalkPenEnabled = true;
                    _eraserEnabled = false;
                    UpdateCanvasCursor();
                    RefreshSwatchSelection();
                    ApplyBoardChromeColors();
                };
                _toolTip.SetToolTip(sw, "Chalk color: " + cname);
                _swatches.Add(sw);
                _toolbarPanel.Controls.Add(sw);
            }

            _undoBtn = MakeToolbarPill("Undo", 42, 26);
            _undoBtn.Click += delegate { UndoUserStroke(); };
            _toolTip.SetToolTip(_undoBtn, "Undo last user chalk draw or erase (Ctrl+Z)");

            _clearMineBtn = MakeToolbarPill("Clear Mine", 62, 26);
            _clearMineBtn.Click += delegate { ClearUserStrokes(); };
            _toolTip.SetToolTip(_clearMineBtn, "Clear your own chalk drawings (keeps AI lesson)");

            _copyNotesBtn = MakeToolbarPill("Copy Notes", 74, 26);
            _copyNotesBtn.Click += delegate { CopyNotesToClipboard(); };
            _toolTip.SetToolTip(_copyNotesBtn, "Copy full lesson (steps, narrations, chalk text & clarifications) as Markdown study notes");

            _copyPngBtn = MakeToolbarPill("Copy PNG", 66, 26);
            _copyPngBtn.Click += delegate { CopyCanvasToClipboard(); };
            _toolTip.SetToolTip(_copyPngBtn, "Copy high-res blackboard PNG to clipboard");

            _exportSheetBtn = MakeToolbarPill("Export", 56, 26);
            _exportSheetBtn.Click += delegate { ExportStudySheetHtml(); };
            _toolTip.SetToolTip(_exportSheetBtn, "Export printable step-by-step HTML/PDF study sheet");

            _toolbarPanel.Controls.Add(_backBtn);
            _toolbarPanel.Controls.Add(_stepCountLabel);
            _toolbarPanel.Controls.Add(_replayBtn);
            _toolbarPanel.Controls.Add(_nextBtn);
            _toolbarPanel.Controls.Add(_allBtn);
            _toolbarPanel.Controls.Add(_clarifyBtn);
            _toolbarPanel.Controls.Add(_chalkBtn);
            _toolbarPanel.Controls.Add(_eraserBtn);
            _toolbarPanel.Controls.Add(_undoBtn);
            _toolbarPanel.Controls.Add(_clearMineBtn);
            _toolbarPanel.Controls.Add(_copyNotesBtn);
            _toolbarPanel.Controls.Add(_copyPngBtn);
            _toolbarPanel.Controls.Add(_exportSheetBtn);

            Controls.Add(_headerPanel);
            Controls.Add(_canvasPanel);
            Controls.Add(_narrationPanel);
            Controls.Add(_clarifyPanel);
            Controls.Add(_toolbarPanel);

            // Seed empty Step 0 so UI controls always have valid state
            _steps.Add(new BoardStep());

            KeyDown += OnFormKeyDown;
            Resize += delegate { LayoutSubControls(); };

            ApplyBoardChromeColors();
            LayoutSubControls();
            UpdateStepControls();
            PositionDefaultOnWorkingArea();
        }

        private static BoardPillButton MakeToolbarPill(string text, int w, int h)
        {
            return new BoardPillButton
            {
                Text = text,
                Size = new Size(w, h),
                CornerRadius = 7,
                Font = new Font("Segoe UI Semibold", 7.8f)
            };
        }

        private static string ResolveHandwritingFont()
        {
            string[] candidates = new[] { "Segoe Print", "Comic Sans MS", "Segoe UI Semibold", "Segoe UI" };
            try
            {
                using (var installed = new InstalledFontCollection())
                {
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < installed.Families.Length; i++)
                    {
                        names.Add(installed.Families[i].Name);
                    }
                    for (int i = 0; i < candidates.Length; i++)
                    {
                        if (names.Contains(candidates[i])) return candidates[i];
                    }
                }
            }
            catch { }
            return "Segoe UI";
        }

        public static Color ResolveChalkColor(string name, bool darkBoard)
        {
            string key = (name ?? "cyan").Trim().ToLowerInvariant();
            if (darkBoard)
            {
                switch (key)
                {
                    case "green": return Color.FromArgb(255, 0x4A, 0xDE, 0x80);
                    case "yellow": return Color.FromArgb(255, 0xFA, 0xCC, 0x15);
                    case "orange": return Color.FromArgb(255, 0xFF, 0x62, 0x33);
                    case "pink": return Color.FromArgb(255, 0xF4, 0x72, 0xB6);
                    case "red": return Color.FromArgb(255, 0xF8, 0x71, 0x71);
                    case "blue": return Color.FromArgb(255, 0x60, 0xA5, 0xFA);
                    case "white": return Color.FromArgb(255, 0xF8, 0xFA, 0xFC);
                    case "cyan":
                    default: return Color.FromArgb(255, 0x38, 0xBD, 0xF8);
                }
            }
            else
            {
                switch (key)
                {
                    case "green": return Color.FromArgb(255, 0x16, 0xA3, 0x4A);
                    case "yellow": return Color.FromArgb(255, 0xCA, 0x8A, 0x04);
                    case "orange": return Color.FromArgb(255, 0xEA, 0x58, 0x0C);
                    case "pink": return Color.FromArgb(255, 0xDB, 0x27, 0x77);
                    case "red": return Color.FromArgb(255, 0xDC, 0x26, 0x26);
                    case "blue": return Color.FromArgb(255, 0x25, 0x63, 0xEB);
                    case "white": return Color.FromArgb(255, 0x18, 0x18, 0x1B);
                    case "cyan":
                    default: return Color.FromArgb(255, 0x02, 0x84, 0xC7);
                }
            }
        }

        private Color CanvasBgColor { get { return _darkBoard ? Color.FromArgb(255, 0x0B, 0x0D, 0x12) : Color.FromArgb(255, 0xFA, 0xFA, 0xFB); } }
        private Color ChromeBgColor { get { return _darkBoard ? Color.FromArgb(255, 0x11, 0x15, 0x1E) : Color.FromArgb(255, 0xF1, 0xF3, 0xF7); } }
        private Color NarrationBgColor { get { return _darkBoard ? Color.FromArgb(255, 0x14, 0x19, 0x24) : Color.FromArgb(255, 0xF4, 0xF6, 0xFA); } }
        private Color ChromeBorderColor { get { return _darkBoard ? Color.FromArgb(255, 0x24, 0x2C, 0x3D) : Color.FromArgb(255, 0xD8, 0xDE, 0xE8); } }
        private Color PrimaryInkColor { get { return _darkBoard ? Color.FromArgb(255, 0xF8, 0xFA, 0xFC) : Color.FromArgb(255, 0x18, 0x18, 0x1B); } }
        private Color SecondaryInkColor { get { return _darkBoard ? Color.FromArgb(255, 0xA8, 0xB3, 0xC7) : Color.FromArgb(255, 0x52, 0x58, 0x66); } }
        private Color PillFillColor { get { return _darkBoard ? Color.FromArgb(255, 0x1A, 0x20, 0x2E) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF); } }

        public void SetDarkBoard(bool dark)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetDarkBoard), dark); } catch { }
                return;
            }
            _darkBoard = dark;
            ApplyBoardChromeColors();
            _canvasPanel.Invalidate();
            Invalidate(true);
        }

        public void SetPinnedTopMost(bool pinned)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetPinnedTopMost), pinned); } catch { }
                return;
            }
            _pinnedTopMost = pinned;
            TopMost = _pinnedTopMost;
            ApplyBoardChromeColors();
        }

        public void SetVisibleToAi(bool visibleToAi)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetVisibleToAi), visibleToAi); } catch { }
                return;
            }
            _visibleToAi = visibleToAi;
            if (IsHandleCreated)
            {
                Win32.SetCaptureVisibility(Handle, _visibleToAi);
            }
            ApplyBoardChromeColors();
        }

        public static string FormatDrawSpeedLabel(double speed)
        {
            double norm = SecureConfig.NormalizeBoardDrawSpeed(speed);
            if (norm <= 0.85) return "Slow";
            if (norm >= 1.25) return "Fast";
            return "1\u00D7";
        }

        public void SetDrawSpeed(double speed, bool notify = false)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<double, bool>(SetDrawSpeed), speed, notify); } catch { }
                return;
            }
            double norm = SecureConfig.NormalizeBoardDrawSpeed(speed);
            bool changed = Math.Abs(_drawSpeed - norm) > 0.001;
            _drawSpeed = norm;
            ApplyBoardChromeColors();
            if (notify && changed)
            {
                var ev = DrawSpeedChanged;
                if (ev != null)
                {
                    try { ev(_drawSpeed); } catch { }
                }
            }
        }

        public double CycleDrawSpeed()
        {
            double next;
            if (_drawSpeed <= 0.85) next = 1.0;
            else if (_drawSpeed < 1.25) next = 1.45;
            else next = 0.7;
            SetDrawSpeed(next, notify: true);
            return _drawSpeed;
        }

        public void SetSpeaking(bool speaking)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetSpeaking), speaking); } catch { }
                return;
            }
            if (_isSpeaking == speaking) return;
            _isSpeaking = speaking;
            if (speaking && Visible)
            {
                _speakPulsePhase = 0.0;
                if (!_speakPulseTimer.Enabled) _speakPulseTimer.Start();
            }
            else
            {
                _speakPulseTimer.Stop();
            }
            if (_narrationPanel != null && !_narrationPanel.IsDisposed)
            {
                _narrationPanel.Invalidate(new Rectangle(0, 0, _narrationPanel.Width, 24));
            }
        }

        private void UpdateCanvasCursor()
        {
            if (_canvasPanel == null || _canvasPanel.IsDisposed) return;
            _canvasPanel.Cursor = _eraserEnabled ? Cursors.Hand : (_chalkPenEnabled ? Cursors.Cross : Cursors.Default);
        }

        public void ShowOrFocus()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(ShowOrFocus)); } catch { }
                return;
            }
            ClampToWorkingArea();
            if (!Visible)
            {
                Show();
            }
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            BringToFront();
            _canvasPanel.Invalidate();
        }

        public void ToggleVisibility()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(ToggleVisibility)); } catch { }
                return;
            }
            if (Visible)
            {
                Hide();
            }
            else
            {
                ShowOrFocus();
            }
        }

        // =====================================================================
        // Inline Clarify Bar & Non-Destructive Step Clarification API
        // =====================================================================

        public void SetClarifyBarVisible(bool visible, bool focusInput = true)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool, bool>(SetClarifyBarVisible), visible, focusInput); } catch { }
                return;
            }
            if (_clarifyBarVisible == visible)
            {
                if (visible && focusInput && _clarifyInput != null && !_clarifyInput.IsDisposed)
                {
                    FocusClarifyInput();
                }
                return;
            }
            _clarifyBarVisible = visible;
            _clarifyPanel.Visible = visible;
            UpdateClarifyPlaceholderText();
            ApplyBoardChromeColors();
            LayoutSubControls();
            _canvasPanel.Invalidate();
            if (visible && focusInput && _clarifyInput != null && !_clarifyInput.IsDisposed)
            {
                FocusClarifyInput();
            }
            else if (!visible)
            {
                UpdateClarifyPlaceholderVisibility();
                try { Focus(); } catch { }
            }
            else
            {
                UpdateClarifyPlaceholderVisibility();
            }
        }

        public void ToggleClarifyBar(bool focusInput = true)
        {
            SetClarifyBarVisible(!_clarifyBarVisible, focusInput);
        }

        public void SetClarifyBusy(bool busy)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetClarifyBusy), busy); } catch { }
                return;
            }
            _clarifyBusy = busy;
            if (_clarifyStatusLabel != null && !_clarifyStatusLabel.IsDisposed)
            {
                if (busy)
                {
                    int stepNum = GetCurrentLessonStepNumber();
                    _clarifyStatusLabel.Text = "Explaining Step " + stepNum.ToString(CultureInfo.InvariantCulture) + "...";
                    _clarifyStatusLabel.Visible = true;
                }
                else
                {
                    _clarifyStatusLabel.Text = "";
                    _clarifyStatusLabel.Visible = false;
                }
            }
            if (_clarifyAskBtn != null && !_clarifyAskBtn.IsDisposed)
            {
                _clarifyAskBtn.Enabled = !busy;
                _clarifyAskBtn.Text = busy ? "..." : "Ask";
            }
            if (_chipWhyBtn != null && !_chipWhyBtn.IsDisposed) _chipWhyBtn.Enabled = !busy;
            if (_chipSimplerBtn != null && !_chipSimplerBtn.IsDisposed) _chipSimplerBtn.Enabled = !busy;
            if (_chipExampleBtn != null && !_chipExampleBtn.IsDisposed) _chipExampleBtn.Enabled = !busy;
            if (_clarifyMicBtn != null && !_clarifyMicBtn.IsDisposed) _clarifyMicBtn.Enabled = !busy;
            if (_clarifyInput != null && !_clarifyInput.IsDisposed) _clarifyInput.Enabled = !busy;
            LayoutSubControls();
            _narrationPanel.Invalidate(true);
        }

        public void SetClarifyMicRecording(bool recording)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetClarifyMicRecording), recording); } catch { }
                return;
            }
            _clarifyMicRecording = recording;
            if (recording)
            {
                _micPulsePhase = 0.0;
                if (!_micPulseTimer.Enabled) _micPulseTimer.Start();
            }
            else
            {
                _micPulseTimer.Stop();
            }
            ApplyClarifyMicStyle();
        }

        public void ArmClarificationInsert()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(ArmClarificationInsert)); } catch { }
                return;
            }
            _awaitingClarification = true;
            _clarificationInserted = false;
            _clarificationParentStepNum = GetCurrentLessonStepNumber();
            _clarificationInsertIndex = Math.Max(0, Math.Min(_steps.Count, _currentStepIndex + 1));
            _sessionActive = true;
            RefreshCachedStepContext();
        }

        public void DisarmClarificationInsert()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(DisarmClarificationInsert)); } catch { }
                return;
            }
            _awaitingClarification = false;
            _clarificationInserted = false;
            _clarificationInsertIndex = -1;
            if (_clarifyBusy) SetClarifyBusy(false);
            RefreshCachedStepContext();
        }

        public void InsertClarification(string title, string narration, bool startsFreshPage)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string, string, bool>(InsertClarification), title, narration, startsFreshPage); } catch { }
                return;
            }
            int parentNum = _awaitingClarification ? _clarificationParentStepNum : GetCurrentLessonStepNumber();
            int insertAt = (_awaitingClarification && !_clarificationInserted)
                ? Math.Max(0, Math.Min(_steps.Count, _clarificationInsertIndex))
                : (_clarificationInserted && _clarificationInsertIndex >= 0
                    ? Math.Max(0, Math.Min(_steps.Count, _clarificationInsertIndex + 1))
                    : Math.Max(0, Math.Min(_steps.Count, _currentStepIndex + 1)));

            var step = new BoardStep
            {
                IsClarification = true,
                StartsFreshPage = startsFreshPage,
                ParentLessonStepNumber = parentNum,
                ClarificationTitle = (title ?? "").Trim(),
                StepBadgeLabel = "CLARIFICATION \u00B7 STEP " + parentNum.ToString(CultureInfo.InvariantCulture),
                Narration = (narration ?? "").Trim()
            };
            bool wasFirst = !_clarificationInserted;
            _steps.Insert(insertAt, step);
            _clarificationParentStepNum = parentNum;
            _clarificationInsertIndex = insertAt;
            _clarificationInserted = true;
            _awaitingClarification = true;
            _showAllMode = false;
            _sessionActive = true;
            if (wasFirst)
            {
                _currentStepIndex = insertAt;
            }
            if (_clarifyBusy) SetClarifyBusy(false);
            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        public void AddClarificationNarration(string text, out bool isCurrentStep)
        {
            isCurrentStep = false;
            if (string.IsNullOrWhiteSpace(text)) return;
            string trimmed = text.Trim();

            if (!_clarificationInserted)
            {
                int parentNum = _clarificationParentStepNum > 0 ? _clarificationParentStepNum : GetCurrentLessonStepNumber();
                int insertAt = (_clarificationInsertIndex >= 0 && _clarificationInsertIndex <= _steps.Count)
                    ? _clarificationInsertIndex
                    : Math.Max(0, Math.Min(_steps.Count, _currentStepIndex + 1));

                var step = new BoardStep
                {
                    IsClarification = true,
                    StartsFreshPage = false, // Say-only clarification keeps Step k's diagram visible!
                    ParentLessonStepNumber = parentNum,
                    StepBadgeLabel = "CLARIFICATION \u00B7 STEP " + parentNum.ToString(CultureInfo.InvariantCulture),
                    Narration = trimmed
                };
                _steps.Insert(insertAt, step);
                _clarificationParentStepNum = parentNum;
                _clarificationInsertIndex = insertAt;
                _clarificationInserted = true;
                _showAllMode = false;
                _currentStepIndex = insertAt;
                isCurrentStep = true;
            }
            else
            {
                int idx = Math.Max(0, Math.Min(_steps.Count - 1, _clarificationInsertIndex));
                BoardStep curClar = _steps[idx];
                if (string.IsNullOrWhiteSpace(curClar.Narration))
                {
                    curClar.Narration = trimmed;
                    isCurrentStep = (_currentStepIndex == idx);
                }
                else
                {
                    int nextAt = Math.Min(_steps.Count, idx + 1);
                    int parentNum = curClar.ParentLessonStepNumber > 0 ? curClar.ParentLessonStepNumber : _clarificationParentStepNum;
                    var nextStep = new BoardStep
                    {
                        IsClarification = true,
                        StartsFreshPage = false,
                        ParentLessonStepNumber = parentNum,
                        ClarificationTitle = curClar.ClarificationTitle ?? "",
                        StepBadgeLabel = "CLARIFICATION \u00B7 STEP " + parentNum.ToString(CultureInfo.InvariantCulture),
                        Narration = trimmed
                    };
                    _steps.Insert(nextAt, nextStep);
                    _clarificationInsertIndex = nextAt;
                    isCurrentStep = false;
                }
            }

            if (_clarifyBusy) SetClarifyBusy(false);
            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        public BoardStepContext GetActiveStepContext(bool clarifying)
        {
            lock (_contextLock)
            {
                if (_cachedContext == null)
                {
                    return new BoardStepContext
                    {
                        Active = false,
                        Kind = "board",
                        Title = _lessonTitle ?? "Updraft Board",
                        StepIndex = 1,
                        StepTotal = 1,
                        StepNarration = "",
                        StepDrawings = new List<string>(),
                        Clarifying = clarifying
                    };
                }
                return new BoardStepContext
                {
                    Active = _cachedContext.Active,
                    Kind = "board",
                    Title = _cachedContext.Title,
                    StepIndex = _cachedContext.StepIndex,
                    StepTotal = _cachedContext.StepTotal,
                    StepNarration = _cachedContext.StepNarration,
                    StepDrawings = new List<string>(_cachedContext.StepDrawings),
                    Clarifying = clarifying
                };
            }
        }

        private void RefreshCachedStepContext()
        {
            var drawings = new List<string>();
            List<int> vis = GetVisibleStepIndices(_currentStepIndex);
            for (int v = 0; v < vis.Count && drawings.Count < 24; v++)
            {
                List<ChalkStroke> strokes = _steps[vis[v]].Strokes;
                for (int i = 0; i < strokes.Count && drawings.Count < 24; i++)
                {
                    string desc = DescribeCommandForContext(strokes[i].Cmd);
                    if (!string.IsNullOrEmpty(desc)) drawings.Add(desc);
                }
            }
            var snap = new BoardStepContext
            {
                Active = Visible && HasLessonContent(),
                Kind = "board",
                Title = _lessonTitle ?? "Updraft Board",
                StepIndex = GetCurrentLessonStepNumber(),
                StepTotal = GetLessonStepTotal(),
                StepNarration = CurrentNarration,
                StepDrawings = drawings,
                Clarifying = _awaitingClarification
            };
            lock (_contextLock)
            {
                _cachedContext = snap;
            }
        }

        private static string DescribeCommandForContext(WhiteboardCommand cmd)
        {
            if (cmd == null) return "";
            string verb = (cmd.Verb ?? "").Trim().ToLowerInvariant();
            string txt = (cmd.Text ?? "").Replace("\r", " ").Replace("\n", " / ").Trim();
            if (!string.IsNullOrEmpty(txt))
            {
                if (txt.Length > 96) txt = txt.Substring(0, 95) + "\u2026";
                return verb + ": " + txt;
            }
            return verb;
        }

        private int GetLessonStepTotal()
        {
            int count = 0;
            for (int i = 0; i < _steps.Count; i++)
            {
                if (!_steps[i].IsClarification) count++;
            }
            return Math.Max(1, count);
        }

        private int GetLessonStepNumber(int idx)
        {
            if (_steps.Count == 0) return 1;
            int clamped = Math.Max(0, Math.Min(idx, _steps.Count - 1));
            if (_steps[clamped].IsClarification)
            {
                if (_steps[clamped].ParentLessonStepNumber > 0) return _steps[clamped].ParentLessonStepNumber;
            }
            int count = 0;
            for (int i = 0; i <= clamped; i++)
            {
                if (!_steps[i].IsClarification) count++;
            }
            return Math.Max(1, count);
        }

        private int GetCurrentLessonStepNumber()
        {
            return GetLessonStepNumber(_currentStepIndex);
        }

        private void FocusClarifyInput()
        {
            if (_clarifyInput == null || _clarifyInput.IsDisposed) return;
            _clarifyInput.Visible = true;
            if (_clarifyPlaceholder != null) _clarifyPlaceholder.Visible = false;
            try { _clarifyInput.Focus(); } catch { }
            _clarifyInputWrap.Invalidate();
        }

        private void UpdateClarifyPlaceholderVisibility()
        {
            if (_clarifyPlaceholder == null || _clarifyInput == null) return;
            bool showPlaceholder = string.IsNullOrEmpty(_clarifyInput.Text) && !_clarifyInput.Focused;
            _clarifyPlaceholder.Visible = showPlaceholder;
            _clarifyInput.Visible = !showPlaceholder;
        }

        private void UpdateClarifyPlaceholderText()
        {
            if (_clarifyPlaceholder == null) return;
            int stepNum = GetCurrentLessonStepNumber();
            string ph = "Ask about Step " + stepNum.ToString(CultureInfo.InvariantCulture) + " (e.g. 'why 256?', 'where did 248 come from?')...";
            _clarifyPlaceholder.Text = ph;
            if (_clarifyInput != null && _clarifyInput.IsHandleCreated)
            {
                Win32.SetCueBanner(_clarifyInput.Handle, ph);
            }
        }

        private void SubmitClarifyInput()
        {
            if (_clarifyInput == null || _clarifyBusy) return;
            string q = (_clarifyInput.Text ?? "").Trim();
            if (string.IsNullOrEmpty(q)) return;
            _clarifyInput.Clear();
            UpdateClarifyPlaceholderVisibility();
            SubmitClarifyQuestion(q);
        }

        private void SubmitClarifyQuestion(string question)
        {
            if (_clarifyBusy || string.IsNullOrWhiteSpace(question)) return;
            string trimmed = question.Trim();
            SetClarifyBusy(true);
            var ev = ClarifySubmitted;
            if (ev != null)
            {
                try { ev(trimmed); } catch { }
            }
        }

        private void OnClarifyInputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                SubmitClarifyInput();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                SetClarifyBarVisible(false, false);
            }
        }

        // =====================================================================
        // Protocol / AI Lesson Execution API
        // =====================================================================

        public void ExecuteCommand(WhiteboardCommand cmd)
        {
            if (cmd == null || string.IsNullOrWhiteSpace(cmd.Verb)) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<WhiteboardCommand>(ExecuteCommand), cmd); } catch { }
                return;
            }

            string verb = cmd.Verb.Trim().ToLowerInvariant();
            if (verb == "wb_open")
            {
                AutoSaveCurrentSession();
                _sessionId = Guid.NewGuid().ToString("N");
                _awaitingClarification = false;
                _clarificationInserted = false;
                _clarificationInsertIndex = -1;
                if (_clarifyBusy) SetClarifyBusy(false);
                _lessonTitle = string.IsNullOrWhiteSpace(cmd.Text) ? "Updraft Board" : cmd.Text.Trim();
                _titleLabel.Text = _lessonTitle;
                Text = "Updraft Board \u2014 " + _lessonTitle;
                _steps.Clear();
                _steps.Add(new BoardStep());
                _currentStepIndex = 0;
                _showAllMode = false;
                _strokeSeedCounter = 1;
                _sessionActive = true;
                _animTimer.Stop();
                UpdateStepControls();
                ClampToWorkingArea();
                if (!Visible) Show();
                BringToFront();
                _canvasPanel.Invalidate();
                return;
            }

            if (verb == "wb_clarify")
            {
                if (!_awaitingClarification && !_clarificationInserted)
                {
                    ArmClarificationInsert();
                }
                InsertClarification(cmd.Text, "", startsFreshPage: true);
                if (!Visible)
                {
                    ClampToWorkingArea();
                    Show();
                    BringToFront();
                }
                return;
            }

            if (verb == "wb_clear")
            {
                if (_awaitingClarification || _clarificationInserted)
                {
                    if (!_clarificationInserted)
                    {
                        InsertClarification("", "", startsFreshPage: true);
                    }
                    else
                    {
                        int cIdx = Math.Max(0, Math.Min(_steps.Count - 1, _clarificationInsertIndex));
                        if (_steps[cIdx].Strokes.Count == 0)
                        {
                            _steps[cIdx].StartsFreshPage = true;
                        }
                        else
                        {
                            InsertClarification(_steps[cIdx].ClarificationTitle, "", startsFreshPage: true);
                        }
                    }
                    UpdateStepControls();
                    _canvasPanel.Invalidate();
                    return;
                }

                if (_steps.Count == 0 ||
                    (_steps.Count == 1 && _steps[0].Strokes.Count == 0 && string.IsNullOrWhiteSpace(_steps[0].Narration)))
                {
                    _steps.Clear();
                    _steps.Add(new BoardStep());
                    _currentStepIndex = 0;
                    _showAllMode = false;
                    _strokeSeedCounter = 1;
                    _animTimer.Stop();
                }
                else
                {
                    // Mid-lesson wb_clear: preserve all earlier steps and open a fresh page!
                    BoardStep latest = _steps[_steps.Count - 1];
                    if (latest.Strokes.Count == 0)
                    {
                        // e.g. `say "Finally..."` immediately followed by `wb_clear`:
                        // mark this step as starting a fresh page without wiping its narration.
                        latest.StartsFreshPage = true;
                    }
                    else
                    {
                        _steps.Add(new BoardStep { StartsFreshPage = true });
                    }
                    if (_showAllMode)
                    {
                        _currentStepIndex = _steps.Count - 1;
                    }
                }
                UpdateStepControls();
                _canvasPanel.Invalidate();
                return;
            }

            // Ensure board is open when any drawing verb arrives
            if (!_sessionActive)
            {
                _sessionActive = true;
            }
            if (_steps.Count == 0)
            {
                _steps.Add(new BoardStep());
                _currentStepIndex = 0;
            }

            int targetStepIdx;
            if (_awaitingClarification || _clarificationInserted)
            {
                if (!_clarificationInserted)
                {
                    InsertClarification("", "", startsFreshPage: true);
                }
                targetStepIdx = Math.Max(0, Math.Min(_steps.Count - 1, _clarificationInsertIndex));
                // First wb_* stroke arriving on a clarification sub-step starts a clean mini-diagram page
                if (_steps[targetStepIdx].Strokes.Count == 0 &&
                    (targetStepIdx == 0 || !_steps[targetStepIdx - 1].IsClarification))
                {
                    _steps[targetStepIdx].StartsFreshPage = true;
                }
            }
            else
            {
                targetStepIdx = _steps.Count - 1;
            }

            BoardStep activeStep = _steps[targetStepIdx];
            bool drawingOnVisibleStep = (targetStepIdx == _currentStepIndex);
            double now = _animClock.Elapsed.TotalSeconds;
            double startAt = drawingOnVisibleStep ? now : 0.0;
            if (drawingOnVisibleStep && activeStep.Strokes.Count > 0)
            {
                ChalkStroke prev = activeStep.Strokes[activeStep.Strokes.Count - 1];
                double prevEnd = prev.StartTimeSec + prev.DurationSec + 0.14;
                if (prevEnd > startAt) startAt = prevEnd;
            }

            ChalkStroke stroke = BuildStroke(cmd, _strokeSeedCounter++, startAt);
            if (_drawSpeed > 0.01 && Math.Abs(_drawSpeed - 1.0) > 0.001)
            {
                stroke.DurationSec = Math.Max(0.15, stroke.DurationSec / _drawSpeed);
            }
            activeStep.Strokes.Add(stroke);
            if (drawingOnVisibleStep && !_showAllMode && !string.IsNullOrWhiteSpace(activeStep.Narration))
            {
                PacePendingStrokesToSpeech(activeStep, now, _drawSpeed);
            }

            if (_showAllMode)
            {
                _currentStepIndex = targetStepIdx;
                CompleteStrokesUpTo(_currentStepIndex);
            }

            if (!Visible)
            {
                ClampToWorkingArea();
                Show();
                BringToFront();
            }

            UpdateStepControls();
            if (drawingOnVisibleStep && !_showAllMode)
            {
                EnsureAnimationRunning();
                _canvasPanel.Invalidate();
            }
            else if (_showAllMode)
            {
                _canvasPanel.Invalidate();
            }
        }

        public void AddNarration(string text)
        {
            bool ignored;
            AddNarration(text, out ignored);
        }

        public void OnNarration(string text)
        {
            AddNarration(text);
        }

        public void AddNarration(string text, out bool isCurrentStep)
        {
            isCurrentStep = false;
            if (string.IsNullOrWhiteSpace(text)) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(AddNarration), text); } catch { }
                return;
            }
            if (!_sessionActive && !Visible) return;

            if (_awaitingClarification || _clarificationInserted)
            {
                AddClarificationNarration(text, out isCurrentStep);
                return;
            }

            string trimmed = text.Trim();
            if (_steps.Count == 0)
            {
                _steps.Add(new BoardStep { Narration = trimmed });
                _currentStepIndex = 0;
                isCurrentStep = true;
            }
            else
            {
                BoardStep last = _steps[_steps.Count - 1];
                if (string.IsNullOrWhiteSpace(last.Narration))
                {
                    // Attach narration directly to the latest step (e.g., wb_open + title wb_text before first say,
                    // or wb_clear that created a fresh-page step before its say).
                    last.Narration = trimmed;
                    isCurrentStep = (_currentStepIndex == _steps.Count - 1);
                    if (isCurrentStep && !_showAllMode)
                    {
                        PacePendingStrokesToSpeech(last, _animClock.Elapsed.TotalSeconds, _drawSpeed);
                    }
                }
                else
                {
                    _steps.Add(new BoardStep { Narration = trimmed });
                    if (_showAllMode)
                    {
                        _currentStepIndex = _steps.Count - 1;
                        isCurrentStep = true;
                    }
                    else
                    {
                        // CRITICAL PACING RULE: Stay on current step (e.g. Step 1) while Steps 2..N queue behind it!
                        isCurrentStep = false;
                    }
                }
            }

            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        private bool HasLessonContent()
        {
            if (_steps.Count > 1) return true;
            if (_steps.Count == 1)
            {
                return _steps[0].Strokes.Count > 0 || !string.IsNullOrWhiteSpace(_steps[0].Narration);
            }
            return false;
        }

        private List<int> GetVisibleStepIndices(int stepIdx)
        {
            var result = new List<int>();
            if (_steps.Count == 0) return result;
            int clamped = Math.Max(0, Math.Min(stepIdx, _steps.Count - 1));
            BoardStep target = _steps[clamped];

            if (target.IsClarification)
            {
                int firstClar = clamped;
                while (firstClar > 0 && !_steps[firstClar].StartsFreshPage && _steps[firstClar - 1].IsClarification)
                {
                    firstClar--;
                }
                if (_steps[firstClar].StartsFreshPage)
                {
                    for (int i = firstClar; i <= clamped; i++) result.Add(i);
                    return result;
                }
                int parentIdx = firstClar - 1;
                while (parentIdx >= 0 && _steps[parentIdx].IsClarification) parentIdx--;
                if (parentIdx >= 0)
                {
                    result.AddRange(GetVisibleStepIndices(parentIdx));
                }
                for (int i = firstClar; i <= clamped; i++) result.Add(i);
                return result;
            }

            int start = 0;
            for (int i = clamped; i >= 0; i--)
            {
                if (_steps[i].IsClarification) continue;
                if (_steps[i].StartsFreshPage)
                {
                    start = i;
                    break;
                }
            }
            for (int i = start; i <= clamped; i++)
            {
                if (!_steps[i].IsClarification) result.Add(i);
            }
            return result;
        }

        private int ComputePageStart(int stepIdx)
        {
            List<int> vis = GetVisibleStepIndices(stepIdx);
            return vis.Count > 0 ? vis[0] : 0;
        }

        public void StepBack(bool speakNarration = false)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(StepBack), speakNarration); } catch { }
                return;
            }
            if (_currentStepIndex <= 0) return;
            _showAllMode = false;
            _currentStepIndex--;
            CompleteStrokesUpTo(_currentStepIndex);
            UpdateStepControls();
            _canvasPanel.Invalidate();
            if (speakNarration) EmitStepActivated();
        }

        public void StepNext(bool speakNarration = false)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(StepNext), speakNarration); } catch { }
                return;
            }
            if (_currentStepIndex + 1 >= _steps.Count) return;
            _showAllMode = false;
            CompleteStrokesUpTo(_currentStepIndex);
            _currentStepIndex++;
            AnimateStep(_currentStepIndex);
            UpdateStepControls();
            _canvasPanel.Invalidate();
            if (speakNarration) EmitStepActivated();
        }

        public void ReplayCurrentStep(bool speakNarration = false)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(ReplayCurrentStep), speakNarration); } catch { }
                return;
            }
            if (_steps.Count == 0) return;
            _showAllMode = false;
            if (_currentStepIndex > 0) CompleteStrokesUpTo(_currentStepIndex - 1);
            AnimateStep(_currentStepIndex);
            UpdateStepControls();
            _canvasPanel.Invalidate();
            if (speakNarration) EmitStepActivated();
        }

        public void ShowAllStepsInstant()
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(ShowAllStepsInstant)); } catch { }
                return;
            }
            if (_steps.Count == 0) return;
            _showAllMode = true;
            _currentStepIndex = _steps.Count - 1;
            CompleteStrokesUpTo(_currentStepIndex);
            _animTimer.Stop();
            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        public void UndoUserStroke()
        {
            if (_userUndoStack.Count > 0)
            {
                UserBoardEdit edit = _userUndoStack.Pop();
                if (edit.IsErase && edit.Stroke != null)
                {
                    int insertIdx = Math.Max(0, Math.Min(_userStrokes.Count, edit.Index));
                    _userStrokes.Insert(insertIdx, edit.Stroke);
                }
                else if (edit.Stroke != null)
                {
                    int idx = _userStrokes.LastIndexOf(edit.Stroke);
                    if (idx >= 0) _userStrokes.RemoveAt(idx);
                    else if (_userStrokes.Count > 0) _userStrokes.RemoveAt(_userStrokes.Count - 1);
                }
                UpdateStepControls();
                _canvasPanel.Invalidate();
                return;
            }
            if (_userStrokes.Count == 0) return;
            _userStrokes.RemoveAt(_userStrokes.Count - 1);
            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        public void ClearUserStrokes()
        {
            if (_userStrokes.Count == 0 && _userUndoStack.Count == 0) return;
            _userStrokes.Clear();
            _userUndoStack.Clear();
            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        public void AddUserStrokeForTest(IList<PointF> virtualPoints, string colorName = "yellow")
        {
            if (virtualPoints == null || virtualPoints.Count < 2) return;
            var stroke = new UserChalkStroke
            {
                ColorName = string.IsNullOrWhiteSpace(colorName) ? _userChalkColor : colorName.Trim()
            };
            for (int i = 0; i < virtualPoints.Count; i++)
            {
                stroke.VirtualPoints.Add(virtualPoints[i]);
            }
            _userStrokes.Add(stroke);
            _userUndoStack.Push(new UserBoardEdit
            {
                IsErase = false,
                Index = _userStrokes.Count - 1,
                Stroke = stroke
            });
            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        public int EraseUserStrokesNear(PointF virtualPt, float radiusVirtual = 20f)
        {
            if (_userStrokes.Count == 0) return 0;
            float rSq = radiusVirtual * radiusVirtual;
            int erased = 0;
            for (int i = _userStrokes.Count - 1; i >= 0; i--)
            {
                UserChalkStroke s = _userStrokes[i];
                if (s == null || s.VirtualPoints == null || s.VirtualPoints.Count == 0) continue;
                bool hit = false;
                if (s.VirtualPoints.Count == 1)
                {
                    float dx = virtualPt.X - s.VirtualPoints[0].X;
                    float dy = virtualPt.Y - s.VirtualPoints[0].Y;
                    hit = (dx * dx + dy * dy) <= rSq;
                }
                else
                {
                    for (int j = 0; j < s.VirtualPoints.Count - 1; j++)
                    {
                        if (DistancePointToSegmentSquared(virtualPt, s.VirtualPoints[j], s.VirtualPoints[j + 1]) <= rSq)
                        {
                            hit = true;
                            break;
                        }
                    }
                }
                if (hit)
                {
                    _userStrokes.RemoveAt(i);
                    _userUndoStack.Push(new UserBoardEdit
                    {
                        IsErase = true,
                        Index = i,
                        Stroke = s
                    });
                    erased++;
                }
            }
            if (erased > 0)
            {
                UpdateStepControls();
                _canvasPanel.Invalidate();
            }
            return erased;
        }

        private static float DistancePointToSegmentSquared(PointF p, PointF a, PointF b)
        {
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            float lenSq = dx * dx + dy * dy;
            if (lenSq <= 0.0001f)
            {
                float ex = p.X - a.X;
                float ey = p.Y - a.Y;
                return ex * ex + ey * ey;
            }
            float t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq;
            if (t < 0f) t = 0f;
            else if (t > 1f) t = 1f;
            float projX = a.X + t * dx;
            float projY = a.Y + t * dy;
            float rx = p.X - projX;
            float ry = p.Y - projY;
            return rx * rx + ry * ry;
        }

        private void EmitStepActivated()
        {
            if (_currentStepIndex < 0 || _currentStepIndex >= _steps.Count) return;
            string narr = (_steps[_currentStepIndex].Narration ?? "").Trim();
            var stepEv = StepActivated;
            if (stepEv != null)
            {
                try { stepEv(_currentStepIndex, narr); } catch { }
            }
            if (!string.IsNullOrWhiteSpace(narr))
            {
                var ev = StepNarrationRequested;
                if (ev != null)
                {
                    try { ev(narr); } catch { }
                }
            }
        }

        private void CompleteStrokesUpTo(int stepIdx)
        {
            double past = _animClock.Elapsed.TotalSeconds - 120.0;
            int max = Math.Min(stepIdx, _steps.Count - 1);
            for (int s = 0; s <= max; s++)
            {
                List<ChalkStroke> list = _steps[s].Strokes;
                for (int i = 0; i < list.Count; i++)
                {
                    list[i].StartTimeSec = past;
                }
            }
        }

        private static double EstimateSpeechDurationSec(string narration)
        {
            if (string.IsNullOrWhiteSpace(narration)) return 2.8;
            string t = narration.Trim();
            int pauses = 0;
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (c == '.' || c == '!' || c == '?' || c == ';' || c == ':') pauses++;
            }
            // Natural ElevenLabs / conversational pace: ~15.5 chars/sec plus brief clause pauses
            double sec = (t.Length / 15.5) + (pauses * 0.22);
            return Math.Max(1.8, Math.Min(12.5, sec));
        }

        private static double BaseStrokeDurationSec(ChalkStroke s)
        {
            if (s == null || s.Cmd == null) return 0.70;
            string verb = (s.Cmd.Verb ?? "").Trim().ToLowerInvariant();
            if (verb == "wb_ellipse") return 0.95;
            if (verb == "wb_box") return 0.95;
            if (verb == "wb_arrow") return 0.85;
            if (verb == "wb_line") return 0.68;
            if (verb == "wb_plot") return 1.15;
            if (verb == "wb_text")
            {
                int len = (s.Cmd.Text ?? "").Length;
                return Math.Max(0.75, Math.Min(1.55, 0.55 + len * 0.028));
            }
            return 0.72;
        }

        private static void PacePendingStrokesToSpeech(BoardStep step, double now, double drawSpeed)
        {
            if (step == null || step.Strokes.Count == 0) return;
            double speedFactor = Math.Max(0.5, Math.Min(2.0, drawSpeed > 0.01 ? drawSpeed : 1.0));
            List<ChalkStroke> list = step.Strokes;
            double speechTarget = (EstimateSpeechDurationSec(step.Narration) * 0.88) / speedFactor;
            double baseGap = 0.16 / speedFactor;
            double naturalTotal = 0.0;
            for (int i = 0; i < list.Count; i++)
            {
                naturalTotal += BaseStrokeDurationSec(list[i]) / speedFactor;
                if (i > 0) naturalTotal += baseGap;
            }
            if (naturalTotal <= 0.01) return;

            double scale = speechTarget / naturalTotal;
            if (scale < 0.72) scale = 0.72;
            if (scale > 1.85) scale = 1.85;

            double gap = baseGap * Math.Min(1.5, scale);
            double cursor = list[0].StartTimeSec;
            for (int i = 0; i < list.Count; i++)
            {
                ChalkStroke st = list[i];
                double pacedDur = (BaseStrokeDurationSec(st) / speedFactor) * scale;
                // Preserve already-started strokes smoothly; reschedule upcoming strokes cleanly
                if (st.StartTimeSec > now)
                {
                    st.StartTimeSec = Math.Max(now, cursor);
                    st.DurationSec = pacedDur;
                }
                else if (i == 0 && st.ProgressAt(now) < 0.25)
                {
                    st.DurationSec = pacedDur;
                }
                cursor = st.StartTimeSec + st.DurationSec + gap;
            }
        }

        private void AnimateStep(int stepIdx)
        {
            if (stepIdx < 0 || stepIdx >= _steps.Count) return;
            BoardStep step = _steps[stepIdx];
            List<ChalkStroke> list = step.Strokes;
            if (list.Count == 0) return;

            double speedFactor = Math.Max(0.5, Math.Min(2.0, _drawSpeed > 0.01 ? _drawSpeed : 1.0));
            double speechTarget = (EstimateSpeechDurationSec(step.Narration) * 0.88) / speedFactor;
            double baseGap = 0.16 / speedFactor;
            double naturalTotal = 0.0;
            for (int i = 0; i < list.Count; i++)
            {
                naturalTotal += BaseStrokeDurationSec(list[i]) / speedFactor;
                if (i > 0) naturalTotal += baseGap;
            }
            double scale = naturalTotal > 0.01 ? (speechTarget / naturalTotal) : 1.0;
            if (scale < 0.72) scale = 0.72;
            if (scale > 1.85) scale = 1.85;

            double gap = baseGap * Math.Min(1.5, scale);
            double cursor = _animClock.Elapsed.TotalSeconds + 0.08;
            for (int i = 0; i < list.Count; i++)
            {
                list[i].DurationSec = (BaseStrokeDurationSec(list[i]) / speedFactor) * scale;
                list[i].StartTimeSec = cursor;
                cursor += list[i].DurationSec + gap;
            }
            EnsureAnimationRunning();
        }

        private void EnsureAnimationRunning()
        {
            if (!_animTimer.Enabled) _animTimer.Start();
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            if (IsDisposed || !Visible)
            {
                _animTimer.Stop();
                return;
            }
            double now = _animClock.Elapsed.TotalSeconds;
            bool anyRunning = false;
            if (_currentStepIndex >= 0 && _currentStepIndex < _steps.Count)
            {
                List<ChalkStroke> list = _steps[_currentStepIndex].Strokes;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].ProgressAt(now) < 1.0)
                    {
                        anyRunning = true;
                        break;
                    }
                }
            }
            _canvasPanel.Invalidate();
            if (!anyRunning)
            {
                _animTimer.Stop();
            }
        }

        // =====================================================================
        // Deterministic Hand-Drawn Chalk Geometry Generation
        // =====================================================================

        private static double DeterministicNoise(int seed, int idx)
        {
            unchecked
            {
                uint h = (uint)(seed * 73856093) ^ (uint)(idx * 19349663) ^ 0x9E3779B9u;
                h ^= h >> 16;
                h *= 0x85EBCA6Bu;
                h ^= h >> 13;
                h *= 0xC2B2AE35u;
                h ^= h >> 16;
                return ((h & 0xFFFFu) / 32767.5) - 1.0; // -1.0 .. +1.0
            }
        }

        private static ChalkStroke BuildStroke(WhiteboardCommand cmd, int seed, double startSec)
        {
            var s = new ChalkStroke
            {
                Cmd = cmd,
                Seed = seed,
                StartTimeSec = startSec
            };

            string verb = (cmd.Verb ?? "").Trim().ToLowerInvariant();
            double phase1 = DeterministicNoise(seed, 1) * Math.PI * 2.0;
            double phase2 = DeterministicNoise(seed, 2) * Math.PI * 2.0;
            double amp = 1.6 + Math.Abs(DeterministicNoise(seed, 3)) * 0.9; // 1.6..2.5 virtual px

            if (verb == "wb_ellipse")
            {
                s.DurationSec = 0.95;
                float cx = (float)cmd.X;
                float cy = (float)cmd.Y;
                float rx = (float)Math.Max(8.0, Math.Abs(cmd.Rx));
                float ry = (float)Math.Max(8.0, Math.Abs(cmd.Ry));
                int steps = 76;
                // Start near upper-left like a natural hand-drawn loop with slight closure overlap
                double startAngle = -Math.PI * 0.65;
                double sweep = Math.PI * 2.0 + 0.14;
                for (int i = 0; i <= steps; i++)
                {
                    double u = (double)i / steps;
                    double ang = startAngle + u * sweep;
                    double wobX = Math.Sin(ang * 2.0 + phase1) * amp + Math.Cos(ang * 5.0 + phase2) * (amp * 0.42);
                    double wobY = Math.Cos(ang * 3.0 + phase2) * amp + Math.Sin(ang * 4.0 + phase1) * (amp * 0.42);
                    float px = (float)(cx + Math.Cos(ang) * rx + wobX);
                    float py = (float)(cy + Math.Sin(ang) * ry + wobY);
                    s.PathPoints.Add(new PointF(px, py));
                }
            }
            else if (verb == "wb_box")
            {
                s.DurationSec = 0.95;
                float x = (float)cmd.X;
                float y = (float)cmd.Y;
                float w = (float)Math.Max(10.0, Math.Abs(cmd.W));
                float h = (float)Math.Max(10.0, Math.Abs(cmd.H));
                PointF[] corners = new[]
                {
                    new PointF(x, y),
                    new PointF(x + w, y),
                    new PointF(x + w, y + h),
                    new PointF(x, y + h),
                    new PointF(x + 2f, y + 1f)
                };
                for (int side = 0; side < 4; side++)
                {
                    PointF a = corners[side];
                    PointF b = corners[side + 1];
                    int segs = 16;
                    float dx = b.X - a.X;
                    float dy = b.Y - a.Y;
                    float len = (float)Math.Sqrt(dx * dx + dy * dy);
                    float nx = len > 0.001f ? (-dy / len) : 0f;
                    float ny = len > 0.001f ? (dx / len) : 0f;
                    double sidePhase = DeterministicNoise(seed, 10 + side) * Math.PI * 2.0;
                    for (int j = (side == 0 ? 0 : 1); j <= segs; j++)
                    {
                        double u = (double)j / segs;
                        double bow = Math.Sin(u * Math.PI) * amp * 0.85 * Math.Sin(sidePhase);
                        double jitter = Math.Sin(u * Math.PI * 3.0 + sidePhase) * (amp * 0.35);
                        float px = (float)(a.X + dx * u + nx * (bow + jitter));
                        float py = (float)(a.Y + dy * u + ny * (bow + jitter));
                        s.PathPoints.Add(new PointF(px, py));
                    }
                }
            }
            else if (verb == "wb_line" || verb == "wb_arrow")
            {
                s.DurationSec = (verb == "wb_arrow") ? 0.85 : 0.68;
                float x1 = (float)cmd.X1;
                float y1 = (float)cmd.Y1;
                float x2 = (float)cmd.X2;
                float y2 = (float)cmd.Y2;
                float dx = x2 - x1;
                float dy = y2 - y1;
                float len = (float)Math.Sqrt(dx * dx + dy * dy);
                float nx = len > 0.001f ? (-dy / len) : 0f;
                float ny = len > 0.001f ? (dx / len) : 0f;

                if (verb == "wb_arrow" && cmd.Curved && len > 10f)
                {
                    // Choose graceful arc normal (prefer arching upward on screen, i.e. negative Y)
                    float curveSign = (ny <= 0f) ? 1f : -1f;
                    float bend = Math.Max(26f, Math.Min(95f, len * 0.24f)) * curveSign;
                    float cx = (x1 + x2) * 0.5f + nx * bend;
                    float cy = (y1 + y2) * 0.5f + ny * bend;
                    int segs = 36;
                    for (int i = 0; i <= segs; i++)
                    {
                        float t = (float)i / segs;
                        float mt = 1f - t;
                        float bx = mt * mt * x1 + 2f * mt * t * cx + t * t * x2;
                        float by = mt * mt * y1 + 2f * mt * t * cy + t * t * y2;
                        double w = Math.Sin(t * Math.PI * 3.0 + phase1) * (amp * 0.45);
                        s.PathPoints.Add(new PointF((float)(bx + nx * w), (float)(by + ny * w)));
                    }
                }
                else
                {
                    int segs = 24;
                    double bowSign = DeterministicNoise(seed, 5) >= 0 ? 1.0 : -1.0;
                    for (int i = 0; i <= segs; i++)
                    {
                        double u = (double)i / segs;
                        double w = Math.Sin(u * Math.PI) * (amp * 0.65 * bowSign) + Math.Sin(u * Math.PI * 4.0 + phase1) * (amp * 0.35);
                        s.PathPoints.Add(new PointF((float)(x1 + dx * u + nx * w), (float)(y1 + dy * u + ny * w)));
                    }
                }

                if (verb == "wb_arrow" && s.PathPoints.Count >= 2)
                {
                    PointF tip = s.PathPoints[s.PathPoints.Count - 1];
                    PointF prev = s.PathPoints[Math.Max(0, s.PathPoints.Count - 4)];
                    double angle = Math.Atan2(tip.Y - prev.Y, tip.X - prev.X);
                    float headLen = Math.Max(13f, Math.Min(20f, len * 0.14f));
                    double spread = 0.50; // ~28.6 deg
                    PointF w1 = new PointF(
                        (float)(tip.X - Math.Cos(angle - spread) * headLen),
                        (float)(tip.Y - Math.Sin(angle - spread) * headLen));
                    PointF w2 = new PointF(
                        (float)(tip.X - Math.Cos(angle + spread) * headLen),
                        (float)(tip.Y - Math.Sin(angle + spread) * headLen));
                    s.ArrowWing1.Add(tip);
                    s.ArrowWing1.Add(w1);
                    s.ArrowWing2.Add(tip);
                    s.ArrowWing2.Add(w2);
                }
            }
            else if (verb == "wb_plot")
            {
                s.DurationSec = 1.15;
                List<PointF> pts = cmd.Points;
                if (pts != null && pts.Count >= 2)
                {
                    for (int i = 0; i < pts.Count - 1; i++)
                    {
                        PointF p0 = pts[Math.Max(0, i - 1)];
                        PointF p1 = pts[i];
                        PointF p2 = pts[i + 1];
                        PointF p3 = pts[Math.Min(pts.Count - 1, i + 2)];
                        int sub = 10;
                        for (int j = (i == 0 ? 0 : 1); j <= sub; j++)
                        {
                            float t = (float)j / sub;
                            PointF pt = CatmullRom(p0, p1, p2, p3, t);
                            double jx = Math.Sin((i * sub + j) * 0.7 + phase1) * (amp * 0.35);
                            double jy = Math.Cos((i * sub + j) * 0.7 + phase2) * (amp * 0.35);
                            s.PathPoints.Add(new PointF((float)(pt.X + jx), (float)(pt.Y + jy)));
                        }
                    }
                }
            }
            else if (verb == "wb_text")
            {
                int len = (cmd.Text ?? "").Length;
                s.DurationSec = Math.Max(0.75, Math.Min(1.55, 0.55 + len * 0.028));
            }
            else
            {
                s.DurationSec = 0.72;
            }

            // Compute cumulative arc length for smooth head interpolation
            float total = 0f;
            s.CumulativeLengths.Clear();
            for (int i = 0; i < s.PathPoints.Count; i++)
            {
                if (i > 0)
                {
                    float ddx = s.PathPoints[i].X - s.PathPoints[i - 1].X;
                    float ddy = s.PathPoints[i].Y - s.PathPoints[i - 1].Y;
                    total += (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                }
                s.CumulativeLengths.Add(total);
            }
            s.TotalLength = total;
            return s;
        }

        private static PointF CatmullRom(PointF p0, PointF p1, PointF p2, PointF p3, float t)
        {
            float t2 = t * t;
            float t3 = t2 * t;
            float x = 0.5f * ((2f * p1.X) + (-p0.X + p2.X) * t +
                              (2f * p0.X - 5f * p1.X + 4f * p2.X - p3.X) * t2 +
                              (-p0.X + 3f * p1.X - 3f * p2.X + p3.X) * t3);
            float y = 0.5f * ((2f * p1.Y) + (-p0.Y + p2.Y) * t +
                              (2f * p0.Y - 5f * p1.Y + 4f * p2.Y - p3.Y) * t2 +
                              (-p0.Y + 3f * p1.Y - 3f * p2.Y + p3.Y) * t3);
            return new PointF(x, y);
        }

        // =====================================================================
        // Canvas Coordinate Mapping & High-Craft Chalk Rendering
        // =====================================================================

        private RectangleF ComputeVirtualViewport(Rectangle bounds)
        {
            float pad = 10f;
            float availW = Math.Max(40f, bounds.Width - pad * 2f);
            float availH = Math.Max(40f, bounds.Height - pad * 2f);
            float scale = Math.Min(availW / VirtualWidth, availH / VirtualHeight);
            float drawW = VirtualWidth * scale;
            float drawH = VirtualHeight * scale;
            float left = bounds.Left + (bounds.Width - drawW) * 0.5f;
            float top = bounds.Top + (bounds.Height - drawH) * 0.5f;
            return new RectangleF(left, top, drawW, drawH);
        }

        private static PointF VirtualToCanvas(PointF vpt, RectangleF vp)
        {
            return new PointF(
                vp.Left + (vpt.X / VirtualWidth) * vp.Width,
                vp.Top + (vpt.Y / VirtualHeight) * vp.Height);
        }

        private static PointF CanvasToVirtual(Point cpt, RectangleF vp)
        {
            float vx = ((cpt.X - vp.Left) / Math.Max(1f, vp.Width)) * VirtualWidth;
            float vy = ((cpt.Y - vp.Top) / Math.Max(1f, vp.Height)) * VirtualHeight;
            vx = Math.Max(0f, Math.Min(VirtualWidth, vx));
            vy = Math.Max(0f, Math.Min(VirtualHeight, vy));
            return new PointF(vx, vy);
        }

        private void OnCanvasPaint(object sender, PaintEventArgs e)
        {
            RenderBoardCanvas(e.Graphics, _canvasPanel.ClientRectangle, _animClock.Elapsed.TotalSeconds);
        }

        private void RenderBoardCanvas(Graphics g, Rectangle bounds, double nowSec)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // Background matte blackboard or crisp whiteboard
            using (var bgBrush = new SolidBrush(CanvasBgColor))
            {
                g.FillRectangle(bgBrush, bounds);
            }

            RectangleF vp = ComputeVirtualViewport(bounds);
            float scale = vp.Width / VirtualWidth;

            // Subtle slate chalk-dust ambient gradient on dark blackboard
            if (_darkBoard)
            {
                using (var gp = new GraphicsPath())
                {
                    gp.AddEllipse(bounds.Left - bounds.Width * 0.15f, bounds.Top - bounds.Height * 0.2f, bounds.Width * 1.3f, bounds.Height * 1.3f);
                    using (var pgb = new PathGradientBrush(gp))
                    {
                        pgb.CenterColor = Color.FromArgb(20, 48, 62, 86);
                        pgb.SurroundColors = new[] { Color.FromArgb(0, 11, 13, 18) };
                        g.FillRectangle(pgb, bounds);
                    }
                }
            }
            else
            {
                // Very subtle dot grid on light whiteboard for crisp clean feel
                using (var dotBrush = new SolidBrush(Color.FromArgb(24, 100, 116, 139)))
                {
                    float step = Math.Max(18f, 40f * scale);
                    for (float gx = vp.Left + step; gx < vp.Right - 4f; gx += step)
                    {
                        for (float gy = vp.Top + step; gy < vp.Bottom - 4f; gy += step)
                        {
                            g.FillRectangle(dotBrush, gx, gy, 1.5f, 1.5f);
                        }
                    }
                }
            }

            // Subtle canvas frame
            using (var framePen = new Pen(Color.FromArgb(_darkBoard ? 45 : 70, ChromeBorderColor), 1f))
            {
                g.DrawRectangle(framePen, vp.Left, vp.Top, vp.Width, vp.Height);
            }

            // Render cumulative steps for the active page (skipping unrelated clarification sub-pages)
            int maxStep = Math.Min(_currentStepIndex, _steps.Count - 1);
            List<int> visSteps = GetVisibleStepIndices(maxStep);
            for (int vi = 0; vi < visSteps.Count; vi++)
            {
                int s = visSteps[vi];
                List<ChalkStroke> list = _steps[s].Strokes;
                bool isCurrent = (s == maxStep);
                for (int i = 0; i < list.Count; i++)
                {
                    double prog = isCurrent ? list[i].ProgressAt(nowSec) : 1.0;
                    if (prog <= 0.001) continue;
                    RenderAiStroke(g, vp, scale, list[i], prog);
                }
            }

            // Render user co-drawing chalk strokes
            for (int u = 0; u < _userStrokes.Count; u++)
            {
                RenderUserStroke(g, vp, scale, _userStrokes[u]);
            }
            if (_activeUserStroke != null)
            {
                RenderUserStroke(g, vp, scale, _activeUserStroke);
            }
        }

        private void RenderAiStroke(Graphics g, RectangleF vp, float scale, ChalkStroke stroke, double prog)
        {
            WhiteboardCommand cmd = stroke.Cmd;
            Color color = ResolveChalkColor(cmd.ColorName, _darkBoard);
            string verb = (cmd.Verb ?? "").Trim().ToLowerInvariant();

            if (verb == "wb_text")
            {
                RenderChalkText(g, vp, scale, (float)cmd.X, (float)cmd.Y, cmd.Text, color, cmd.SizeName, prog, vp.Width - ((float)cmd.X * scale) - 14f, StringAlignment.Near);
                return;
            }

            float coreWidth = Math.Max(2.1f, 3.1f * scale);
            if (verb == "wb_arrow" || verb == "wb_plot") coreWidth = Math.Max(2.3f, 3.4f * scale);

            if (stroke.PathPoints.Count >= 2)
            {
                double shaftProg = (verb == "wb_arrow") ? Math.Min(1.0, prog / 0.82) : prog;
                PointF headPt;
                List<PointF> drawn = SlicePolyline(stroke, shaftProg, vp, out headPt);
                if (drawn.Count >= 2)
                {
                    DrawChalkPolyline(g, drawn.ToArray(), color, coreWidth);
                }

                // Hand-drawn arrowhead wings during final 18% of arrow animation
                if (verb == "wb_arrow" && prog > 0.82 && stroke.ArrowWing1.Count == 2 && stroke.ArrowWing2.Count == 2)
                {
                    float wingProg = (float)Math.Min(1.0, (prog - 0.82) / 0.18);
                    PointF tipC = VirtualToCanvas(stroke.ArrowWing1[0], vp);
                    PointF w1C = Lerp(tipC, VirtualToCanvas(stroke.ArrowWing1[1], vp), wingProg);
                    PointF w2C = Lerp(tipC, VirtualToCanvas(stroke.ArrowWing2[1], vp), wingProg);
                    DrawChalkPolyline(g, new[] { tipC, w1C }, color, coreWidth * 0.95f);
                    DrawChalkPolyline(g, new[] { tipC, w2C }, color, coreWidth * 0.95f);
                    headPt = w2C;
                }

                // Glowing chalk-tip dot while animating
                if (prog > 0.01 && prog < 0.995 && drawn.Count >= 1)
                {
                    DrawChalkTipSpark(g, headPt, color, scale);
                }
            }

            // Optional shape label (appears smoothly during final 35% of shape draw)
            if (!string.IsNullOrWhiteSpace(cmd.Text) && prog >= 0.60)
            {
                double lblProg = Math.Min(1.0, (prog - 0.60) / 0.40);
                RenderShapeLabel(g, vp, scale, cmd, color, lblProg);
            }
        }

        private void RenderShapeLabel(Graphics g, RectangleF vp, float scale, WhiteboardCommand cmd, Color color, double prog)
        {
            string verb = (cmd.Verb ?? "").Trim().ToLowerInvariant();
            string label = (cmd.Text ?? "").Trim();
            if (string.IsNullOrEmpty(label)) return;

            if (verb == "wb_ellipse")
            {
                // Place cleanly inside upper-center of large ovals (like "150m Men")
                // or dead-center of compact sample circles!
                float rx = (float)Math.Abs(cmd.Rx);
                float ry = (float)Math.Abs(cmd.Ry);
                float vx = (float)cmd.X;
                float vy = (ry >= 95f) ? ((float)cmd.Y - ry * 0.50f) : (float)cmd.Y;
                string sz = (rx >= 140f) ? "md" : "sm";
                float maxW = Math.Max(80f * scale, rx * 1.65f * scale);
                RenderCenteredLabel(g, vp, scale, vx, vy, label, color, sz, prog, maxW);
            }
            else if (verb == "wb_box")
            {
                float vx = (float)(cmd.X + cmd.W * 0.5);
                float vy = (float)(cmd.Y + cmd.H * 0.5);
                float maxW = Math.Max(60f * scale, ((float)cmd.W - 18f) * scale);
                RenderCenteredLabel(g, vp, scale, vx, vy, label, color, "md", prog, maxW);
            }
            else if (verb == "wb_arrow")
            {
                float mx = (float)((cmd.X1 + cmd.X2) * 0.5);
                float my = (float)((cmd.Y1 + cmd.Y2) * 0.5);
                float dx = (float)(cmd.X2 - cmd.X1);
                float dy = (float)(cmd.Y2 - cmd.Y1);
                float len = (float)Math.Sqrt(dx * dx + dy * dy);
                float nx = len > 1f ? (-dy / len) : 0f;
                float ny = len > 1f ? (dx / len) : -1f;
                float sign = (ny <= 0f) ? 1f : -1f;
                float offset = cmd.Curved ? Math.Max(42f, Math.Min(82f, len * 0.28f)) : 24f;
                float vx = Math.Max(60f, Math.Min(VirtualWidth - 60f, mx + nx * offset * sign));
                float vy = Math.Max(24f, Math.Min(VirtualHeight - 28f, my + ny * offset * sign));
                RenderCenteredLabel(g, vp, scale, vx, vy, label, color, "sm", prog, 220f * scale);
            }
            else if (verb == "wb_plot" && cmd.Points != null && cmd.Points.Count > 0)
            {
                PointF last = cmd.Points[cmd.Points.Count - 1];
                float vx = Math.Max(40f, Math.Min(VirtualWidth - 130f, last.X - 30f));
                float vy = Math.Max(20f, Math.Min(VirtualHeight - 30f, last.Y - 28f));
                RenderChalkText(g, vp, scale, vx, vy, label, color, "sm", prog, 180f * scale, StringAlignment.Near);
            }
        }

        private static readonly Regex MathSqrtRegex = new Regex(@"\bsqrt\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex MathExpRegex = new Regex(@"(?<=[\w\)])\^(-?\d+|n)\b", RegexOptions.Compiled);
        private static readonly Regex MathMulRegex = new Regex(@"(?<=\d)\s*\*\s*(?=\d)", RegexOptions.Compiled);
        private static readonly Regex MathPiRegex = new Regex(@"\bpi\b", RegexOptions.Compiled);
        private static readonly Regex MathThetaRegex = new Regex(@"\btheta\b", RegexOptions.Compiled);
        private static readonly Regex MathSigmaRegex = new Regex(@"\bsigma\b", RegexOptions.Compiled);
        private static readonly Regex MathMuRegex = new Regex(@"\bmu\b", RegexOptions.Compiled);
        private static readonly Regex MathInfRegex = new Regex(@"\binfinity\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string ToSuperscript(string exp)
        {
            if (string.IsNullOrEmpty(exp)) return exp;
            var sb = new StringBuilder(exp.Length);
            for (int i = 0; i < exp.Length; i++)
            {
                switch (exp[i])
                {
                    case '-': sb.Append('\u207B'); break;
                    case '0': sb.Append('\u2070'); break;
                    case '1': sb.Append('\u00B9'); break;
                    case '2': sb.Append('\u00B2'); break;
                    case '3': sb.Append('\u00B3'); break;
                    case '4': sb.Append('\u2074'); break;
                    case '5': sb.Append('\u2075'); break;
                    case '6': sb.Append('\u2076'); break;
                    case '7': sb.Append('\u2077'); break;
                    case '8': sb.Append('\u2078'); break;
                    case '9': sb.Append('\u2079'); break;
                    case 'n': sb.Append('\u207F'); break;
                    default: sb.Append(exp[i]); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Converts plain ASCII math notation (x^2, sqrt(x), <=, >=, !=, +-, ->, pi, theta, sigma, mu, infinity)
        /// into crisp Unicode chalkboard typography without touching IP addresses, URLs, or normal prose.
        /// </summary>
        public static string BeautifyMathTypography(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw;
            s = s.Replace("<=>", "\u21D4")
                 .Replace("<=", "\u2264")
                 .Replace(">=", "\u2265")
                 .Replace("!=", "\u2260")
                 .Replace("+-", "\u00B1")
                 .Replace("->", "\u2192")
                 .Replace("<-", "\u2190");
            s = MathSqrtRegex.Replace(s, "\u221A(");
            s = MathExpRegex.Replace(s, m => ToSuperscript(m.Groups[1].Value));
            s = MathMulRegex.Replace(s, " \u00D7 ");
            s = MathPiRegex.Replace(s, "\u03C0");
            s = MathThetaRegex.Replace(s, "\u03B8");
            s = MathSigmaRegex.Replace(s, "\u03C3");
            s = MathMuRegex.Replace(s, "\u03BC");
            s = MathInfRegex.Replace(s, "\u221E");
            return s;
        }

        private void RenderCenteredLabel(Graphics g, RectangleF vp, float scale, float vx, float vy, string text, Color color, string sizeName, double prog, float maxW)
        {
            float fontPt = FontPtForSize(sizeName, scale);
            FontStyle style = (sizeName == "xl" || sizeName == "lg") ? FontStyle.Bold : FontStyle.Regular;
            string pretty = BeautifyMathTypography(text);
            string shown = RevealText(pretty, prog);
            if (string.IsNullOrEmpty(shown)) return;

            PointF center = VirtualToCanvas(new PointF(vx, vy), vp);
            using (var font = new Font(_handFontFamily, fontPt, style, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
            {
                SizeF measured = g.MeasureString(pretty, font, (int)Math.Max(40f, maxW), sf);
                float boxW = Math.Min(maxW, Math.Max(measured.Width + 8f, 40f));
                float boxH = measured.Height + 6f;
                float left = Math.Max(vp.Left + 8f, Math.Min(vp.Right - boxW - 8f, center.X - boxW * 0.5f));
                float top = Math.Max(vp.Top + 6f, Math.Min(vp.Bottom - boxH - 6f, center.Y - boxH * 0.5f));
                var rect = new RectangleF(left, top, boxW, boxH);
                DrawChalkString(g, shown, font, color, rect, sf);
            }
        }

        private void RenderChalkText(Graphics g, RectangleF vp, float scale, float vx, float vy, string text, Color color, string sizeName, double prog, float maxWidthPx, StringAlignment align)
        {
            if (string.IsNullOrEmpty(text)) return;
            string pretty = BeautifyMathTypography(text);
            string shown = RevealText(pretty, prog);
            if (string.IsNullOrEmpty(shown)) return;

            float fontPt = FontPtForSize(sizeName, scale);
            FontStyle style = (sizeName == "xl" || sizeName == "lg") ? FontStyle.Bold : FontStyle.Regular;
            PointF origin = VirtualToCanvas(new PointF(vx, vy), vp);
            float clampedX = Math.Max(vp.Left + 10f, Math.Min(vp.Right - 40f, origin.X));
            float clampedY = Math.Max(vp.Top + 6f, Math.Min(vp.Bottom - 26f, origin.Y));
            float availW = Math.Max(60f, Math.Min(maxWidthPx, vp.Right - clampedX - 10f));
            float availH = Math.Max(24f, vp.Bottom - clampedY - 6f);
            var rect = new RectangleF(clampedX, clampedY, availW, availH);

            using (var font = new Font(_handFontFamily, fontPt, style, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = align, LineAlignment = StringAlignment.Near, HotkeyPrefix = HotkeyPrefix.None, Trimming = StringTrimming.EllipsisWord })
            {
                DrawChalkString(g, shown, font, color, rect, sf);

                if (prog > 0.01 && prog < 0.995)
                {
                    SizeF partSz = g.MeasureString(shown, font, (int)availW, sf);
                    float dotX = Math.Min(vp.Right - 10f, clampedX + Math.Min(availW, partSz.Width));
                    float dotY = Math.Min(vp.Bottom - 10f, clampedY + Math.Max(10f, partSz.Height * 0.65f));
                    DrawChalkTipSpark(g, new PointF(dotX, dotY), color, scale);
                }
            }
        }

        private void DrawChalkString(Graphics g, string text, Font font, Color color, RectangleF rect, StringFormat sf)
        {
            if (_darkBoard)
            {
                // Soft luminous chalk halo behind lettering
                using (var glowBrush = new SolidBrush(Color.FromArgb(42, color)))
                {
                    g.DrawString(text, font, glowBrush, new RectangleF(rect.X - 1f, rect.Y, rect.Width, rect.Height), sf);
                    g.DrawString(text, font, glowBrush, new RectangleF(rect.X + 1f, rect.Y, rect.Width, rect.Height), sf);
                    g.DrawString(text, font, glowBrush, new RectangleF(rect.X, rect.Y + 1f, rect.Width, rect.Height), sf);
                }
                using (var coreBrush = new SolidBrush(BlendTowardWhite(color, 0.14f)))
                {
                    g.DrawString(text, font, coreBrush, rect, sf);
                }
            }
            else
            {
                using (var coreBrush = new SolidBrush(color))
                {
                    g.DrawString(text, font, coreBrush, rect, sf);
                }
            }
        }

        private static string RevealText(string full, double prog)
        {
            if (string.IsNullOrEmpty(full)) return "";
            if (prog >= 0.995) return full;
            int count = Math.Max(1, (int)Math.Ceiling(full.Length * prog));
            if (count >= full.Length) return full;
            return full.Substring(0, count);
        }

        private static float FontPtForSize(string sizeName, float scale)
        {
            string s = (sizeName ?? "md").Trim().ToLowerInvariant();
            float basePx;
            switch (s)
            {
                case "sm": basePx = 17f; break;
                case "lg": basePx = 28f; break;
                case "xl": basePx = 36f; break;
                case "md":
                default: basePx = 22f; break;
            }
            return Math.Max(10f, basePx * scale);
        }

        private void RenderUserStroke(Graphics g, RectangleF vp, float scale, UserChalkStroke userStroke)
        {
            if (userStroke == null || userStroke.VirtualPoints.Count < 2) return;
            Color c = ResolveChalkColor(userStroke.ColorName, _darkBoard);
            var pts = new PointF[userStroke.VirtualPoints.Count];
            for (int i = 0; i < pts.Length; i++)
            {
                pts[i] = VirtualToCanvas(userStroke.VirtualPoints[i], vp);
            }
            DrawChalkPolyline(g, pts, c, Math.Max(2.2f, 3.2f * scale));
        }

        private void DrawChalkPolyline(Graphics g, PointF[] pts, Color color, float coreWidth)
        {
            if (pts == null || pts.Length < 2) return;
            if (_darkBoard)
            {
                // Pass 1: wide low-alpha chalk glow halo
                using (var haloPen = new Pen(Color.FromArgb(44, color), coreWidth * 2.8f))
                {
                    haloPen.StartCap = LineCap.Round;
                    haloPen.EndCap = LineCap.Round;
                    haloPen.LineJoin = LineJoin.Round;
                    g.DrawLines(haloPen, pts);
                }
                // Pass 2: soft mid chalk body
                using (var midPen = new Pen(Color.FromArgb(92, color), coreWidth * 1.55f))
                {
                    midPen.StartCap = LineCap.Round;
                    midPen.EndCap = LineCap.Round;
                    midPen.LineJoin = LineJoin.Round;
                    g.DrawLines(midPen, pts);
                }
                // Pass 3: crisp bright chalk core
                using (var corePen = new Pen(Color.FromArgb(245, BlendTowardWhite(color, 0.16f)), coreWidth))
                {
                    corePen.StartCap = LineCap.Round;
                    corePen.EndCap = LineCap.Round;
                    corePen.LineJoin = LineJoin.Round;
                    g.DrawLines(corePen, pts);
                }
            }
            else
            {
                // Light whiteboard dry-erase marker feel
                using (var softPen = new Pen(Color.FromArgb(38, color), coreWidth * 1.75f))
                {
                    softPen.StartCap = LineCap.Round;
                    softPen.EndCap = LineCap.Round;
                    softPen.LineJoin = LineJoin.Round;
                    g.DrawLines(softPen, pts);
                }
                using (var corePen = new Pen(Color.FromArgb(242, color), coreWidth * 1.05f))
                {
                    corePen.StartCap = LineCap.Round;
                    corePen.EndCap = LineCap.Round;
                    corePen.LineJoin = LineJoin.Round;
                    g.DrawLines(corePen, pts);
                }
            }
        }

        private void DrawChalkTipSpark(Graphics g, PointF pt, Color color, float scale)
        {
            float rOuter = Math.Max(4.5f, 6.5f * scale);
            float rInner = Math.Max(2.2f, 3.0f * scale);
            using (var haloBr = new SolidBrush(Color.FromArgb(_darkBoard ? 115 : 80, color)))
            {
                g.FillEllipse(haloBr, pt.X - rOuter, pt.Y - rOuter, rOuter * 2f, rOuter * 2f);
            }
            Color coreCol = _darkBoard ? BlendTowardWhite(color, 0.72f) : color;
            using (var coreBr = new SolidBrush(coreCol))
            {
                g.FillEllipse(coreBr, pt.X - rInner, pt.Y - rInner, rInner * 2f, rInner * 2f);
            }
        }

        private static List<PointF> SlicePolyline(ChalkStroke stroke, double prog, RectangleF vp, out PointF headPt)
        {
            var outPts = new List<PointF>();
            headPt = PointF.Empty;
            if (stroke.PathPoints.Count == 0) return outPts;

            if (prog >= 0.999 || stroke.TotalLength <= 0.001f)
            {
                for (int i = 0; i < stroke.PathPoints.Count; i++)
                {
                    outPts.Add(VirtualToCanvas(stroke.PathPoints[i], vp));
                }
                headPt = outPts[outPts.Count - 1];
                return outPts;
            }

            float targetLen = (float)(stroke.TotalLength * prog);
            outPts.Add(VirtualToCanvas(stroke.PathPoints[0], vp));
            headPt = outPts[0];

            for (int i = 1; i < stroke.PathPoints.Count; i++)
            {
                float prevCum = stroke.CumulativeLengths[i - 1];
                float curCum = stroke.CumulativeLengths[i];
                if (curCum <= targetLen)
                {
                    PointF c = VirtualToCanvas(stroke.PathPoints[i], vp);
                    outPts.Add(c);
                    headPt = c;
                }
                else
                {
                    float segLen = Math.Max(0.0001f, curCum - prevCum);
                    float frac = Math.Max(0f, Math.Min(1f, (targetLen - prevCum) / segLen));
                    PointF a = VirtualToCanvas(stroke.PathPoints[i - 1], vp);
                    PointF b = VirtualToCanvas(stroke.PathPoints[i], vp);
                    PointF mid = Lerp(a, b, frac);
                    outPts.Add(mid);
                    headPt = mid;
                    break;
                }
            }
            return outPts;
        }

        private static PointF Lerp(PointF a, PointF b, float t)
        {
            return new PointF(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        }

        private static Color BlendTowardWhite(Color c, float amount)
        {
            int r = Math.Min(255, (int)Math.Round(c.R + (255 - c.R) * amount));
            int gr = Math.Min(255, (int)Math.Round(c.G + (255 - c.G) * amount));
            int b = Math.Min(255, (int)Math.Round(c.B + (255 - c.B) * amount));
            return Color.FromArgb(c.A, r, gr, b);
        }

        // =====================================================================
        // Interactive User Co-Drawing Mouse Handlers
        // =====================================================================

        private void OnCanvasMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;

            RectangleF vp = ComputeVirtualViewport(_canvasPanel.ClientRectangle);
            PointF vpt = CanvasToVirtual(e.Location, vp);

            if (_eraserEnabled)
            {
                _isErasingDrag = true;
                _canvasPanel.Capture = true;
                EraseUserStrokesNear(vpt);
                return;
            }

            // Allow drawing whenever Chalk Pen is ON (default ON!)
            if (!_chalkPenEnabled) return;

            _activeStrokeAnchor = vpt;
            _activeUserStroke = new UserChalkStroke { ColorName = _userChalkColor };
            _activeUserStroke.VirtualPoints.Add(vpt);
            _canvasPanel.Capture = true;
            _canvasPanel.Invalidate();
        }

        private void OnCanvasMouseMove(object sender, MouseEventArgs e)
        {
            RectangleF vp = ComputeVirtualViewport(_canvasPanel.ClientRectangle);
            PointF vpt = CanvasToVirtual(e.Location, vp);

            if (_isErasingDrag && _eraserEnabled)
            {
                EraseUserStrokesNear(vpt);
                return;
            }

            if (_activeUserStroke == null) return;
            bool shiftHeld = (Control.ModifierKeys & Keys.Shift) == Keys.Shift;
            if (shiftHeld)
            {
                // Snap cleanly to a straight line from stroke anchor to current pointer!
                _activeUserStroke.VirtualPoints.Clear();
                _activeUserStroke.VirtualPoints.Add(_activeStrokeAnchor);
                _activeUserStroke.VirtualPoints.Add(vpt);
                _canvasPanel.Invalidate();
                return;
            }

            PointF last = _activeUserStroke.VirtualPoints[_activeUserStroke.VirtualPoints.Count - 1];
            float dx = vpt.X - last.X;
            float dy = vpt.Y - last.Y;
            if ((dx * dx + dy * dy) >= 9.0f) // ~3 virtual px minimum spacing for smooth strokes
            {
                _activeUserStroke.VirtualPoints.Add(vpt);
                _canvasPanel.Invalidate();
            }
        }

        private void OnCanvasMouseUp(object sender, MouseEventArgs e)
        {
            if (_isErasingDrag)
            {
                _isErasingDrag = false;
                _canvasPanel.Capture = false;
                return;
            }
            if (_activeUserStroke == null) return;
            _canvasPanel.Capture = false;
            if (_activeUserStroke.VirtualPoints.Count == 1)
            {
                // Dot tap -> tiny 3px stroke so single dots render cleanly
                PointF p = _activeUserStroke.VirtualPoints[0];
                _activeUserStroke.VirtualPoints.Add(new PointF(Math.Min(VirtualWidth, p.X + 3f), p.Y + 1f));
            }
            _userStrokes.Add(_activeUserStroke);
            _userUndoStack.Push(new UserBoardEdit
            {
                IsErase = false,
                Index = _userStrokes.Count - 1,
                Stroke = _activeUserStroke
            });
            _activeUserStroke = null;
            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        // =====================================================================
        // Export PNG, Sample Lesson & Offscreen Self-Test Rendering
        // =====================================================================

        public Bitmap RenderCanvasToBitmap(int width, int height)
        {
            int w = Math.Max(200, width);
            int h = Math.Max(120, height);
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                RenderBoardCanvas(g, new Rectangle(0, 0, w, h), _animClock.Elapsed.TotalSeconds + 10.0);
            }
            return bmp;
        }

        public Bitmap RenderFullFormToBitmap()
        {
            LayoutSubControls();
            var bmp = new Bitmap(Math.Max(1, Width), Math.Max(1, Height), PixelFormat.Format32bppArgb);
            DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
            return bmp;
        }

        public string BuildMarkdownNotes()
        {
            var sb = new StringBuilder();
            string title = string.IsNullOrWhiteSpace(_lessonTitle) ? "Updraft Board Notes" : _lessonTitle.Trim();
            sb.AppendLine("# " + title);
            sb.AppendLine();

            int stepNum = 0;
            for (int i = 0; i < _steps.Count; i++)
            {
                BoardStep st = _steps[i];
                if (st == null) continue;
                string narr = (st.Narration ?? "").Trim();
                bool hasStrokes = st.Strokes != null && st.Strokes.Count > 0;
                if (string.IsNullOrEmpty(narr) && !hasStrokes && string.IsNullOrWhiteSpace(st.ClarificationTitle))
                {
                    continue;
                }

                if (st.IsClarification)
                {
                    int parentNum = st.ParentLessonStepNumber > 0 ? st.ParentLessonStepNumber : Math.Max(1, stepNum);
                    string clarTitle = (st.ClarificationTitle ?? "").Trim();
                    sb.Append("### Clarification (Step " + parentNum.ToString(CultureInfo.InvariantCulture) + ")");
                    if (!string.IsNullOrEmpty(clarTitle))
                    {
                        sb.Append(": " + clarTitle);
                    }
                    sb.AppendLine();
                }
                else
                {
                    stepNum++;
                    sb.AppendLine("## Step " + stepNum.ToString(CultureInfo.InvariantCulture));
                }

                if (!string.IsNullOrEmpty(narr))
                {
                    sb.AppendLine(narr);
                }

                if (hasStrokes)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    bool wroteBoardItems = false;
                    for (int k = 0; k < st.Strokes.Count; k++)
                    {
                        WhiteboardCommand cmd = st.Strokes[k] != null ? st.Strokes[k].Cmd : null;
                        if (cmd == null) continue;
                        string rawText = (cmd.Text ?? "").Trim();
                        if (string.IsNullOrEmpty(rawText)) continue;
                        string cleanLine = rawText.Replace("\r\n", " / ").Replace("\n", " / ").Replace("\r", " / ").Trim();
                        if (string.IsNullOrEmpty(cleanLine) || !seen.Add(cleanLine)) continue;
                        if (!wroteBoardItems && !string.IsNullOrEmpty(narr))
                        {
                            sb.AppendLine();
                        }
                        sb.AppendLine("- " + cleanLine);
                        wroteBoardItems = true;
                    }
                }
                sb.AppendLine();
            }

            return sb.ToString().TrimEnd() + Environment.NewLine;
        }

        private void CopyNotesToClipboard()
        {
            try
            {
                string md = BuildMarkdownNotes();
                if (!string.IsNullOrWhiteSpace(md))
                {
                    Clipboard.SetText(md);
                    _copyNotesBtn.Text = "Copied!";
                    _copyNotesBtn.TextColor = ResolveChalkColor("green", _darkBoard);
                    _copyNotesBtn.Invalidate();
                    _copiedNotesTimer.Stop();
                    _copiedNotesTimer.Start();
                }
            }
            catch { }
        }

        private void CopyCanvasToClipboard()
        {
            try
            {
                using (var bmp = RenderCanvasToBitmap(1200, 720))
                {
                    Clipboard.SetImage(bmp);
                }
                _copyPngBtn.Text = "Copied!";
                _copyPngBtn.TextColor = ResolveChalkColor("green", _darkBoard);
                _copyPngBtn.Invalidate();
                _copiedTimer.Stop();
                _copiedTimer.Start();
            }
            catch { }
        }

        private static string HtmlEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;")
                    .Replace("<", "&lt;")
                    .Replace(">", "&gt;")
                    .Replace("\"", "&quot;");
        }

        private string RenderCurrentCanvasBase64Png(int width, int height)
        {
            using (var bmp = RenderCanvasToBitmap(width, height))
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        public string BuildStudySheetHtml()
        {
            string title = string.IsNullOrWhiteSpace(_lessonTitle) ? "Updraft Study Sheet" : _lessonTitle.Trim();
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\"/>");
            sb.AppendLine("<title>" + HtmlEscape(title) + " \u2014 Updraft Study Sheet</title>");
            sb.AppendLine("<style>");
            sb.AppendLine("body{margin:0;padding:28px;background:#0d1117;color:#e6edf3;font-family:'Segoe UI',system-ui,sans-serif;}");
            sb.AppendLine(".wrap{max-width:960px;margin:0 auto;}");
            sb.AppendLine(".hdr{display:flex;justify-content:space-between;align-items:center;border-bottom:1px solid #30363d;padding-bottom:14px;margin-bottom:24px;}");
            sb.AppendLine("h1{margin:0;font-size:24px;color:#58c4ff;} .sub{color:#8b949e;font-size:13px;margin-top:4px;}");
            sb.AppendLine(".btn{background:#238636;color:#fff;border:none;border-radius:8px;padding:8px 16px;font-weight:600;cursor:pointer;}");
            sb.AppendLine(".card{background:#161b22;border:1px solid #30363d;border-radius:12px;padding:18px;margin-bottom:20px;page-break-inside:avoid;}");
            sb.AppendLine(".card h2{margin:0 0 10px 0;font-size:16px;color:#f0c674;}");
            sb.AppendLine(".card img{width:100%;border-radius:8px;border:1px solid #30363d;display:block;margin-bottom:12px;}");
            sb.AppendLine(".narr{font-size:14.5px;line-height:1.55;color:#dbe4ee;white-space:pre-wrap;}");
            sb.AppendLine("@media print{body{background:#fff;color:#111;padding:12px;}.btn{display:none;}.card{background:#fff;border:1px solid #ccc;}.card h2{color:#1b365d;}.narr{color:#222;}h1{color:#1b365d;}}");
            sb.AppendLine("</style></head><body><div class=\"wrap\">");
            sb.AppendLine("<div class=\"hdr\"><div><h1>" + HtmlEscape(title) + "</h1><div class=\"sub\">Exported from Updraft Board &middot; " + HtmlEscape(DateTime.Now.ToString("MMM d, yyyy h:mm tt")) + "</div></div>");
            sb.AppendLine("<button class=\"btn\" onclick=\"window.print()\">Print / Save PDF</button></div>");

            int savedStep = _currentStepIndex;
            int totalSteps = _steps.Count;
            if (totalSteps == 0)
            {
                string imgB64 = RenderCurrentCanvasBase64Png(1000, 600);
                sb.AppendLine("<div class=\"card\"><h2>Board Snapshot</h2><img src=\"data:image/png;base64," + imgB64 + "\" alt=\"Board\"/></div>");
            }
            else
            {
                for (int i = 0; i < totalSteps; i++)
                {
                    _currentStepIndex = i;
                    CompleteStrokesUpTo(i);
                    var step = _steps[i];
                    string imgB64 = RenderCurrentCanvasBase64Png(1000, 600);
                    string narr = (step != null && !string.IsNullOrWhiteSpace(step.Narration)) ? step.Narration.Trim() : "";
                    sb.AppendLine("<div class=\"card\"><h2>Step " + (i + 1) + " of " + totalSteps + "</h2>");
                    sb.AppendLine("<img src=\"data:image/png;base64," + imgB64 + "\" alt=\"Step " + (i + 1) + "\"/>");
                    if (!string.IsNullOrEmpty(narr))
                    {
                        sb.AppendLine("<div class=\"narr\">" + HtmlEscape(narr) + "</div>");
                    }
                    sb.AppendLine("</div>");
                }
                _currentStepIndex = savedStep;
            }

            sb.AppendLine("</div></body></html>");
            return sb.ToString();
        }

        private void ExportStudySheetHtml()
        {
            try
            {
                string html = BuildStudySheetHtml();
                string docsDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Updraft Boards");
                Directory.CreateDirectory(docsDir);
                string rawTitle = string.IsNullOrWhiteSpace(_lessonTitle) ? "Updraft-Board" : _lessonTitle.Trim();
                var safeSb = new StringBuilder();
                for (int i = 0; i < rawTitle.Length && safeSb.Length < 48; i++)
                {
                    char ch = rawTitle[i];
                    if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_') safeSb.Append(ch);
                    else if (char.IsWhiteSpace(ch)) safeSb.Append('-');
                }
                string stem = safeSb.Length > 0 ? safeSb.ToString().Trim('-') : "Updraft-Board";
                string fileName = stem + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html";
                string fullPath = Path.Combine(docsDir, fileName);
                File.WriteAllText(fullPath, html, Encoding.UTF8);

                _exportSheetBtn.Text = "Saved!";
                _exportSheetBtn.TextColor = ResolveChalkColor("green", _darkBoard);
                _exportSheetBtn.Invalidate();
                _exportedTimer.Stop();
                _exportedTimer.Start();

                try
                {
                    Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
                }
                catch { }
            }
            catch { }
        }

        public void LoadSampleVisualLesson(bool completeAnimations)
        {
            ExecuteCommand(new WhiteboardCommand { Verb = "wb_open", Text = "Sample Population" });
            AddNarration("Start with the entire population of 150 million men, then draw a smaller random sample to estimate the population mean.");
            ExecuteCommand(new WhiteboardCommand { Verb = "wb_text", X = 56, Y = 28, Text = "Sample Population", ColorName = "cyan", SizeName = "xl" });
            ExecuteCommand(new WhiteboardCommand { Verb = "wb_ellipse", X = 390, Y = 335, Rx = 250, Ry = 175, ColorName = "cyan", Text = "150m Men" });
            ExecuteCommand(new WhiteboardCommand { Verb = "wb_ellipse", X = 290, Y = 375, Rx = 78, Ry = 62, ColorName = "green", Text = "n = 1,000" });
            ExecuteCommand(new WhiteboardCommand { Verb = "wb_arrow", X1 = 365, Y1 = 350, X2 = 660, Y2 = 245, ColorName = "green", Curved = true, Text = "Random Sample" });
            ExecuteCommand(new WhiteboardCommand { Verb = "wb_box", X = 665, Y = 175, W = 280, H = 128, ColorName = "yellow", Text = "Sample Mean\nx\u0304 = (1/n) \u03A3 x\u1D62" });

            // Second worked step: Subnetting quick breakdown
            AddNarration("Step 2: For a /26 subnet mask, borrow 2 host bits -> 2\u00B2 = 4 subnets with 62 usable hosts each (block size 64).");
            ExecuteCommand(new WhiteboardCommand { Verb = "wb_box", X = 665, Y = 352, W = 280, H = 166, ColorName = "orange", Text = "/26 Subnetting\n4 subnets \u00B7 62 hosts\n.0  .64  .128  .192" });
            ExecuteCommand(new WhiteboardCommand { Verb = "wb_line", X1 = 695, Y1 = 502, X2 = 915, Y2 = 502, ColorName = "pink" });

            if (completeAnimations)
            {
                ShowAllStepsInstant();
            }
        }

        // =====================================================================
        // Chrome Styling, Layout, Resizing & WorkingArea Taskbar Clamping
        // =====================================================================

        private void RefreshSwatchSelection()
        {
            for (int i = 0; i < _swatches.Count; i++)
            {
                _swatches[i].SwatchColor = ResolveChalkColor(_swatches[i].ColorName, _darkBoard);
                _swatches[i].Selected = string.Equals(_swatches[i].ColorName, _userChalkColor, StringComparison.OrdinalIgnoreCase);
                _swatches[i].Invalidate();
            }
        }

        private void ApplyBoardChromeColors()
        {
            Color bg = CanvasBgColor;
            Color chrome = ChromeBgColor;
            Color narr = NarrationBgColor;
            Color border = ChromeBorderColor;
            Color ink = PrimaryInkColor;
            Color ink2 = SecondaryInkColor;
            Color pillFill = PillFillColor;
            Color cyan = ResolveChalkColor("cyan", _darkBoard);
            Color green = ResolveChalkColor("green", _darkBoard);
            Color orange = ResolveChalkColor("orange", _darkBoard);
            Color red = ResolveChalkColor("red", _darkBoard);

            BackColor = chrome;
            ForeColor = ink;

            _headerPanel.BackColor = chrome;
            _badgeLabel.BackColor = chrome;
            _badgeLabel.ForeColor = cyan;
            _titleLabel.BackColor = chrome;
            _titleLabel.ForeColor = ink;

            StylePill(_savedBtn, pillFill, ink, border);

            Color speedTint = Math.Abs(_drawSpeed - 1.0) > 0.05 ? Color.FromArgb(_darkBoard ? 36 : 24, cyan) : pillFill;
            Color speedTxt = Math.Abs(_drawSpeed - 1.0) > 0.05 ? cyan : ink;
            Color speedBorder = Math.Abs(_drawSpeed - 1.0) > 0.05 ? cyan : border;
            StylePill(_speedBtn, speedTint, speedTxt, speedBorder);
            _speedBtn.Text = FormatDrawSpeedLabel(_drawSpeed);

            StylePill(_aiSeeBtn, _visibleToAi ? Color.FromArgb(_darkBoard ? 36 : 26, green) : pillFill, _visibleToAi ? green : ink2, _visibleToAi ? green : border);
            _aiSeeBtn.Text = _visibleToAi ? "AI Sees" : "AI Off";

            StylePill(_themeBtn, pillFill, ink, border);
            _themeBtn.Text = _darkBoard ? "Light" : "Dark";

            StylePill(_pinBtn, _pinnedTopMost ? Color.FromArgb(_darkBoard ? 36 : 26, cyan) : pillFill, _pinnedTopMost ? cyan : ink2, _pinnedTopMost ? cyan : border);

            StylePill(_closeBtn, Color.FromArgb(_darkBoard ? 42 : 24, red), red, Color.FromArgb(95, red));

            _canvasPanel.BackColor = bg;

            _narrationPanel.BackColor = narr;
            _narrationStepTag.BackColor = narr;
            _narrationStepTag.ForeColor = cyan;
            _clarifyStatusLabel.BackColor = narr;
            _clarifyStatusLabel.ForeColor = cyan;
            _narrationLabel.BackColor = narr;
            _narrationLabel.ForeColor = ink;

            Color clarifyBg = _darkBoard ? Color.FromArgb(255, 0x10, 0x16, 0x22) : Color.FromArgb(255, 0xEC, 0xF2, 0xFA);
            Color inputBg = _darkBoard ? Color.FromArgb(255, 0x18, 0x1F, 0x2E) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
            _clarifyPanel.BackColor = clarifyBg;
            _clarifyInputWrap.BackColor = inputBg;
            _clarifyInput.BackColor = inputBg;
            _clarifyInput.ForeColor = ink;
            _clarifyPlaceholder.BackColor = inputBg;
            _clarifyPlaceholder.ForeColor = ink2;

            Color skyFill = Color.FromArgb(_darkBoard ? 44 : 26, cyan);
            Color skyTxt = _darkBoard ? cyan : Color.FromArgb(255, 0x03, 0x69, 0xA1);
            StylePill(_clarifyAskBtn, _darkBoard ? Color.FromArgb(255, 0x02, 0x84, 0xC7) : Color.FromArgb(255, 0x02, 0x84, 0xC7), Color.White, cyan);
            ApplyClarifyMicStyle();
            StylePill(_chipWhyBtn, skyFill, skyTxt, Color.FromArgb(130, cyan));
            StylePill(_chipSimplerBtn, skyFill, skyTxt, Color.FromArgb(130, cyan));
            StylePill(_chipExampleBtn, skyFill, skyTxt, Color.FromArgb(130, cyan));

            _toolbarPanel.BackColor = chrome;
            StylePill(_backBtn, pillFill, ink, border);
            _stepCountLabel.BackColor = chrome;
            _stepCountLabel.ForeColor = IsCurrentStepClarification ? cyan : ink2;
            StylePill(_replayBtn, pillFill, ink, border);
            UpdateNextButtonStyle();
            StylePill(_allBtn, pillFill, ink2, border);
            StylePill(_clarifyBtn, _clarifyBarVisible ? Color.FromArgb(_darkBoard ? 68 : 42, cyan) : skyFill, skyTxt, _clarifyBarVisible ? cyan : Color.FromArgb(135, cyan));

            Color activeChalk = ResolveChalkColor(_userChalkColor, _darkBoard);
            StylePill(_chalkBtn, _chalkPenEnabled ? Color.FromArgb(_darkBoard ? 42 : 26, activeChalk) : pillFill, _chalkPenEnabled ? activeChalk : ink2, _chalkPenEnabled ? activeChalk : border);
            Color pink = ResolveChalkColor("pink", _darkBoard);
            StylePill(_eraserBtn, _eraserEnabled ? Color.FromArgb(_darkBoard ? 44 : 26, pink) : pillFill, _eraserEnabled ? pink : ink2, _eraserEnabled ? pink : border);
            StylePill(_undoBtn, pillFill, ink2, border);
            StylePill(_clearMineBtn, pillFill, ink2, border);
            StylePill(_copyNotesBtn, Color.FromArgb(_darkBoard ? 34 : 22, cyan), _darkBoard ? cyan : Color.FromArgb(255, 0x03, 0x69, 0xA1), Color.FromArgb(120, cyan));
            StylePill(_copyPngBtn, Color.FromArgb(_darkBoard ? 34 : 22, orange), orange, Color.FromArgb(120, orange));
            Color greenAccent = ResolveChalkColor("green", _darkBoard);
            StylePill(_exportSheetBtn, Color.FromArgb(_darkBoard ? 34 : 22, greenAccent), greenAccent, Color.FromArgb(120, greenAccent));

            RefreshSwatchSelection();

            if (IsHandleCreated)
            {
                // Clean DWM rounded corners without Acrylic or GDI Region (prevents Win11 solid white artifacts)
                Win32.ApplyBackdropAndTheme(Handle, !_darkBoard, false, border);
                Win32.SetCaptureVisibility(Handle, _visibleToAi);
            }
            Invalidate(true);
        }

        private void ApplyClarifyMicStyle()
        {
            if (_clarifyMicBtn == null || _clarifyMicBtn.IsDisposed) return;
            Color canopy = Color.FromArgb(255, 0xFF, 0x62, 0x33);
            if (_clarifyMicRecording)
            {
                double pulse = 0.5 + 0.5 * Math.Sin(_micPulsePhase);
                int r = 255;
                int g = (int)Math.Round(78 + pulse * 44);
                int b = (int)Math.Round(36 + pulse * 40);
                Color pulseFill = Color.FromArgb(255, r, g, b);
                Color pulseBorder = Color.FromArgb(255, 255, (int)Math.Round(135 + pulse * 60), (int)Math.Round(94 + pulse * 60));
                StylePill(_clarifyMicBtn, pulseFill, Color.White, pulseBorder);
            }
            else
            {
                StylePill(_clarifyMicBtn, Color.FromArgb(_darkBoard ? 36 : 22, canopy), canopy, Color.FromArgb(135, canopy));
            }
        }

        private void OnNarrationPanelPaint(object sender, PaintEventArgs e)
        {
            using (var pen = new Pen(ChromeBorderColor, 1f))
            {
                e.Graphics.DrawLine(pen, 0, 0, _narrationPanel.Width, 0);
            }
            if (IsCurrentStepClarification)
            {
                Color cyan = ResolveChalkColor("cyan", _darkBoard);
                using (var br = new SolidBrush(cyan))
                {
                    e.Graphics.FillRectangle(br, 0, 1, 3, _narrationPanel.Height - 1);
                }
            }
            if (_isSpeaking && _narrationStepTag != null)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                double pulse = 0.5 + 0.5 * Math.Sin(_speakPulsePhase);
                Color sky = ResolveChalkColor("cyan", _darkBoard);
                Color canopy = ResolveChalkColor("orange", _darkBoard);
                int r = (int)Math.Round(sky.R + (canopy.R - sky.R) * (pulse * 0.45));
                int g = (int)Math.Round(sky.G + (canopy.G - sky.G) * (pulse * 0.45));
                int b = (int)Math.Round(sky.B + (canopy.B - sky.B) * (pulse * 0.45));
                Color dotCol = Color.FromArgb(255, r, g, b);
                float cx = _narrationStepTag.Right + 10f;
                float cy = _narrationStepTag.Top + (_narrationStepTag.Height * 0.5f);
                float haloR = (float)(4.6 + pulse * 2.2);
                int haloA = (int)Math.Round(55 + pulse * 55);
                using (var haloBr = new SolidBrush(Color.FromArgb(haloA, dotCol)))
                {
                    e.Graphics.FillEllipse(haloBr, cx - haloR, cy - haloR, haloR * 2f, haloR * 2f);
                }
                using (var coreBr = new SolidBrush(dotCol))
                {
                    e.Graphics.FillEllipse(coreBr, cx - 3.0f, cy - 3.0f, 6.0f, 6.0f);
                }
            }
        }

        private void OnClarifyPanelPaint(object sender, PaintEventArgs e)
        {
            Color cyan = ResolveChalkColor("cyan", _darkBoard);
            using (var pen = new Pen(Color.FromArgb(_darkBoard ? 85 : 95, cyan), 1f))
            {
                e.Graphics.DrawLine(pen, 0, 0, _clarifyPanel.Width, 0);
            }
        }

        private void OnClarifyInputWrapPaint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            Color parentBg = _clarifyPanel != null ? _clarifyPanel.BackColor : ChromeBgColor;
            g.Clear(parentBg);
            bool focused = (_clarifyInput != null && _clarifyInput.Focused);
            Color cyan = ResolveChalkColor("cyan", _darkBoard);
            Color borderCol = focused ? cyan : ChromeBorderColor;
            RectangleF r = new RectangleF(0.5f, 0.5f, _clarifyInputWrap.Width - 1.5f, _clarifyInputWrap.Height - 1.5f);
            using (var path = new GraphicsPath())
            {
                float d = 14f;
                path.AddArc(r.Left, r.Top, d, d, 180f, 90f);
                path.AddArc(r.Right - d, r.Top, d, d, 270f, 90f);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
                path.AddArc(r.Left, r.Bottom - d, d, d, 90f, 90f);
                path.CloseFigure();
                using (var br = new SolidBrush(_clarifyInputWrap.BackColor))
                {
                    g.FillPath(br, path);
                }
                using (var pen = new Pen(borderCol, focused ? 1.3f : 1.0f))
                {
                    g.DrawPath(pen, path);
                }
            }
        }

        private void OnToolbarPanelPaint(object sender, PaintEventArgs e)
        {
            using (var pen = new Pen(ChromeBorderColor, 1f))
            {
                e.Graphics.DrawLine(pen, 0, 0, _toolbarPanel.Width, 0);
            }
        }

        private void StylePill(BoardPillButton btn, Color fill, Color text, Color border)
        {
            if (btn == null) return;
            btn.FillColor = fill;
            btn.TextColor = text;
            btn.BorderColor = border;
            btn.DisabledFillColor = _darkBoard ? Color.FromArgb(255, 0x15, 0x1A, 0x24) : Color.FromArgb(255, 0xE9, 0xEC, 0xF2);
            btn.DisabledTextColor = _darkBoard ? Color.FromArgb(255, 0x52, 0x5E, 0x73) : Color.FromArgb(255, 0x9C, 0xA3, 0xAF);
            btn.DisabledBorderColor = _darkBoard ? Color.FromArgb(255, 0x20, 0x27, 0x36) : Color.FromArgb(255, 0xDC, 0xE1, 0xEA);
            btn.Invalidate();
        }

        private void LayoutSubControls()
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w < 200 || h < 160) return;

            _headerPanel.Bounds = new Rectangle(1, 1, w - 2, HeaderHeight);
            int rightX = _headerPanel.Width - 10;
            _closeBtn.Location = new Point(rightX - _closeBtn.Width, 7);
            rightX = _closeBtn.Left - 6;
            _pinBtn.Location = new Point(rightX - _pinBtn.Width, 7);
            rightX = _pinBtn.Left - 6;
            _themeBtn.Location = new Point(rightX - _themeBtn.Width, 7);
            rightX = _themeBtn.Left - 6;
            _aiSeeBtn.Location = new Point(rightX - _aiSeeBtn.Width, 7);
            rightX = _aiSeeBtn.Left - 6;
            _speedBtn.Location = new Point(rightX - _speedBtn.Width, 7);
            rightX = _speedBtn.Left - 6;
            _savedBtn.Location = new Point(rightX - _savedBtn.Width, 7);
            int titleLeft = Math.Max(116, _badgeLabel.Right + 10);
            _titleLabel.Location = new Point(titleLeft, 9);
            _titleLabel.Size = new Size(Math.Max(80, _savedBtn.Left - titleLeft - 10), 20);

            int clarifyH = _clarifyBarVisible ? ClarifyBarHeight : 0;
            int canvasTop = HeaderHeight + 1;
            int canvasH = Math.Max(110, h - HeaderHeight - NarrationHeight - clarifyH - ToolbarHeight - 2);
            _canvasPanel.Bounds = new Rectangle(1, canvasTop, w - 2, canvasH);

            _narrationPanel.Bounds = new Rectangle(1, _canvasPanel.Bottom, w - 2, NarrationHeight);
            _narrationLabel.Size = new Size(Math.Max(100, _narrationPanel.Width - 28), 32);
            _clarifyStatusLabel.Location = new Point(Math.Max(160, _narrationPanel.Width - _clarifyStatusLabel.Width - 14), 6);

            int toolbarTop = _narrationPanel.Bottom;
            if (_clarifyBarVisible)
            {
                _clarifyPanel.Bounds = new Rectangle(1, _narrationPanel.Bottom, w - 2, ClarifyBarHeight);
                int cy = 8;
                int crx = _clarifyPanel.Width - 10;
                _chipExampleBtn.Location = new Point(crx - _chipExampleBtn.Width, cy + 1); crx = _chipExampleBtn.Left - 4;
                _chipSimplerBtn.Location = new Point(crx - _chipSimplerBtn.Width, cy + 1); crx = _chipSimplerBtn.Left - 4;
                _chipWhyBtn.Location = new Point(crx - _chipWhyBtn.Width, cy + 1); crx = _chipWhyBtn.Left - 8;
                _clarifyMicBtn.Location = new Point(crx - _clarifyMicBtn.Width, cy); crx = _clarifyMicBtn.Left - 5;
                _clarifyAskBtn.Location = new Point(crx - _clarifyAskBtn.Width, cy); crx = _clarifyAskBtn.Left - 6;

                int inputW = Math.Max(140, crx - 12);
                _clarifyInputWrap.Bounds = new Rectangle(12, cy, inputW, 28);
                int innerW = Math.Max(80, inputW - 18);
                _clarifyInput.Bounds = new Rectangle(9, 6, innerW, 17);
                _clarifyPlaceholder.Bounds = new Rectangle(9, 6, innerW, 17);
                toolbarTop = _clarifyPanel.Bottom;
            }

            _toolbarPanel.Bounds = new Rectangle(1, toolbarTop, w - 2, ToolbarHeight);

            int ty = 9;
            int lx = 10;
            _backBtn.Location = new Point(lx, ty); lx = _backBtn.Right + 4;
            _stepCountLabel.Location = new Point(lx, ty); lx = _stepCountLabel.Right + 4;
            _replayBtn.Location = new Point(lx, ty); lx = _replayBtn.Right + 4;
            _nextBtn.Location = new Point(lx, ty); lx = _nextBtn.Right + 4;
            _allBtn.Location = new Point(lx, ty); lx = _allBtn.Right + 4;
            _clarifyBtn.Location = new Point(lx, ty); lx = _clarifyBtn.Right + 6;

            int rx = _toolbarPanel.Width - 10;
            _exportSheetBtn.Location = new Point(rx - _exportSheetBtn.Width, ty); rx = _exportSheetBtn.Left - 4;
            _copyPngBtn.Location = new Point(rx - _copyPngBtn.Width, ty); rx = _copyPngBtn.Left - 4;
            _copyNotesBtn.Location = new Point(rx - _copyNotesBtn.Width, ty); rx = _copyNotesBtn.Left - 4;
            _clearMineBtn.Location = new Point(rx - _clearMineBtn.Width, ty); rx = _clearMineBtn.Left - 4;
            _undoBtn.Location = new Point(rx - _undoBtn.Width, ty); rx = _undoBtn.Left - 6;

            // Place chalk pen + eraser + swatches cleanly in remaining middle band (never overlapping)
            int middleAvail = rx - lx;
            bool showChalk = middleAvail >= (_chalkBtn.Width + 4);
            bool showEraser = middleAvail >= (_chalkBtn.Width + 4 + _eraserBtn.Width + 4);
            bool showSwatches = middleAvail >= (_chalkBtn.Width + 4 + _eraserBtn.Width + 6 + 5 * 20);
            _chalkBtn.Visible = showChalk;
            if (showChalk)
            {
                _chalkBtn.Location = new Point(lx, ty);
                lx = _chalkBtn.Right + 4;
            }
            _eraserBtn.Visible = showEraser;
            if (showEraser)
            {
                _eraserBtn.Location = new Point(lx, ty);
                lx = _eraserBtn.Right + 5;
            }
            for (int i = 0; i < _swatches.Count; i++)
            {
                _swatches[i].Visible = showSwatches;
                if (showSwatches)
                {
                    _swatches[i].Location = new Point(lx + i * 20, ty + 3);
                }
            }
        }

        private void UpdateNextButtonStyle()
        {
            if (_nextBtn == null) return;
            int total = Math.Max(1, _steps.Count);
            int cur = Math.Max(0, Math.Min(_currentStepIndex, total - 1));
            bool hasMore = (cur + 1 < total);
            bool hasLesson = HasLessonContent();
            int prevW = _nextBtn.Width;

            if (hasMore)
            {
                // Prominent Canopy Orange (#FF6233) CTA when more teaching steps are queued!
                Color canopy = Color.FromArgb(255, 0xFF, 0x62, 0x33);
                Color canopyBorder = Color.FromArgb(255, 0xFF, 0x85, 0x5E);
                bool curIsClar = _steps.Count > 0 && _steps[cur].IsClarification;
                bool nextIsMain = _steps.Count > cur + 1 && !_steps[cur + 1].IsClarification;
                if (curIsClar && nextIsMain)
                {
                    int resumeNum = GetLessonStepNumber(cur + 1);
                    _nextBtn.Text = "Resume Step " + resumeNum.ToString(CultureInfo.InvariantCulture) + " \u25B6";
                    _nextBtn.Width = 108;
                }
                else
                {
                    _nextBtn.Text = "Next \u25B6";
                    _nextBtn.Width = 66;
                }
                _nextBtn.Enabled = true;
                StylePill(_nextBtn, canopy, Color.White, canopyBorder);
            }
            else if (hasLesson)
            {
                // Interactive "Done ✓" finish button on the final step
                Color green = ResolveChalkColor("green", _darkBoard);
                Color fill = _darkBoard ? Color.FromArgb(46, green) : Color.FromArgb(28, green);
                Color txt = _darkBoard ? green : Color.FromArgb(255, 0x15, 0x80, 0x3D);
                _nextBtn.Text = "Done \u2713";
                _nextBtn.Width = 66;
                _nextBtn.Enabled = true;
                StylePill(_nextBtn, fill, txt, green);
            }
            else
            {
                Color cyan = ResolveChalkColor("cyan", _darkBoard);
                _nextBtn.Text = "Next \u25B6";
                _nextBtn.Width = 66;
                _nextBtn.Enabled = false;
                StylePill(_nextBtn, Color.FromArgb(_darkBoard ? 36 : 24, cyan), _darkBoard ? cyan : Color.FromArgb(255, 0x03, 0x69, 0xA1), cyan);
            }

            if (_nextBtn.Width != prevW)
            {
                LayoutSubControls();
            }
        }

        private void UpdateStepControls()
        {
            int total = Math.Max(1, _steps.Count);
            int cur = Math.Max(0, Math.Min(_currentStepIndex, total - 1));
            BoardStep curStep = (_steps.Count > 0 && cur < _steps.Count) ? _steps[cur] : null;
            bool isClar = curStep != null && curStep.IsClarification;
            int lessonTotal = GetLessonStepTotal();
            int lessonNum = GetLessonStepNumber(cur);
            Color cyan = ResolveChalkColor("cyan", _darkBoard);

            if (isClar)
            {
                _stepCountLabel.Text = "Clarify " + lessonNum.ToString(CultureInfo.InvariantCulture);
                _stepCountLabel.ForeColor = cyan;
            }
            else
            {
                _stepCountLabel.Text = "Step " + lessonNum.ToString(CultureInfo.InvariantCulture) + " / " + lessonTotal.ToString(CultureInfo.InvariantCulture);
                _stepCountLabel.ForeColor = SecondaryInkColor;
            }

            _backBtn.Enabled = (cur > 0);
            UpdateNextButtonStyle();
            _undoBtn.Enabled = (_userUndoStack.Count > 0 || _userStrokes.Count > 0);
            _clearMineBtn.Enabled = (_userStrokes.Count > 0);

            string narr = curStep != null ? (curStep.Narration ?? "").Trim() : "";
            bool hasLesson = HasLessonContent();
            if (isClar)
            {
                string badge = !string.IsNullOrWhiteSpace(curStep.StepBadgeLabel)
                    ? curStep.StepBadgeLabel
                    : ("CLARIFICATION \u00B7 STEP " + lessonNum.ToString(CultureInfo.InvariantCulture));
                string title = (curStep.ClarificationTitle ?? "").Trim();
                _narrationStepTag.Text = string.IsNullOrEmpty(title) ? badge : (badge + " \u2014 " + title);
                _narrationStepTag.ForeColor = cyan;
                _narrationLabel.Text = !string.IsNullOrEmpty(narr) ? narr : (!string.IsNullOrEmpty(title) ? title : _lessonTitle);
            }
            else if (!string.IsNullOrEmpty(narr))
            {
                _narrationStepTag.Text = "UPDRAFT TUTOR \u00B7 STEP " + lessonNum.ToString(CultureInfo.InvariantCulture) + " OF " + lessonTotal.ToString(CultureInfo.InvariantCulture);
                _narrationStepTag.ForeColor = cyan;
                _narrationLabel.Text = narr;
            }
            else if (hasLesson)
            {
                _narrationStepTag.Text = "UPDRAFT TUTOR \u00B7 STEP " + lessonNum.ToString(CultureInfo.InvariantCulture) + " OF " + lessonTotal.ToString(CultureInfo.InvariantCulture);
                _narrationStepTag.ForeColor = cyan;
                _narrationLabel.Text = _lessonTitle;
            }
            else
            {
                _narrationStepTag.Text = "UPDRAFT TUTOR";
                _narrationStepTag.ForeColor = cyan;
                _narrationLabel.Text = "Ask Updraft to break down any problem step by step, or sketch on the board with chalk.";
            }

            UpdateClarifyPlaceholderText();
            RefreshCachedStepContext();
            _narrationPanel.Invalidate();
        }

        private void PositionDefaultOnWorkingArea()
        {
            try
            {
                Screen scr = Screen.FromPoint(Cursor.Position);
                Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
                int w = Math.Min(Width, Math.Max(MinimumSize.Width, work.Width - 32));
                int h = Math.Min(Height, Math.Max(MinimumSize.Height, work.Height - 32));
                if (w != Width || h != Height) Size = new Size(w, h);
                int x = work.Left + Math.Max(12, (work.Width - Width) / 2);
                int y = work.Top + Math.Max(12, (work.Height - Height) / 2);
                Location = new Point(x, y);
                ClampToWorkingArea();
            }
            catch { }
        }

        public void ClampToWorkingArea()
        {
            if (IsDisposed) return;
            try
            {
                Screen scr = Screen.FromRectangle(Bounds);
                Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
                int margin = 8;
                int maxW = Math.Max(MinimumSize.Width, work.Width - margin * 2);
                int maxH = Math.Max(MinimumSize.Height, work.Height - margin * 2);
                if (Width > maxW || Height > maxH)
                {
                    Size = new Size(Math.Min(Width, maxW), Math.Min(Height, maxH));
                }
                int maxX = Math.Max(work.Left + margin, work.Right - Width - margin);
                int maxY = Math.Max(work.Top + margin, work.Bottom - Height - margin);
                int cx = Math.Max(work.Left + margin, Math.Min(maxX, Left));
                int cy = Math.Max(work.Top + margin, Math.Min(maxY, Top));
                if (cx != Left || cy != Top)
                {
                    Location = new Point(cx, cy);
                }
            }
            catch { }
        }

        private void DragHeaderMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Win32.ReleaseCapture();
                Win32.SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
            }
        }

        private void OnFormKeyDown(object sender, KeyEventArgs e)
        {
            bool typingInClarify = (_clarifyInput != null && _clarifyInput.Focused);
            if (typingInClarify)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    SetClarifyBarVisible(false, false);
                }
                else if (e.KeyCode == Keys.Enter)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    SubmitClarifyInput();
                }
                return;
            }

            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                if (_clarifyBarVisible)
                {
                    SetClarifyBarVisible(false, false);
                }
                else
                {
                    Hide();
                }
            }
            else if ((e.KeyCode == Keys.OemQuestion || e.KeyCode == Keys.Divide || e.KeyCode == Keys.C) && !e.Control && !e.Alt && !e.Shift)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ToggleClarifyBar(true);
            }
            else if (e.KeyCode == Keys.Left)
            {
                e.Handled = true;
                StepBack(speakNarration: true);
            }
            else if (e.KeyCode == Keys.Right || (e.KeyCode == Keys.Space && !e.Control && !e.Alt && !e.Shift))
            {
                e.Handled = true;
                StepNext(speakNarration: true);
            }
            else if (e.KeyCode == Keys.R && !e.Control && !e.Alt && !e.Shift)
            {
                e.Handled = true;
                ReplayCurrentStep(speakNarration: true);
            }
            else if (e.Control && e.KeyCode == Keys.Z)
            {
                e.Handled = true;
                UndoUserStroke();
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Explicitly NEVER set a GDI Region; use clean DWM rounded corners with Acrylic OFF
            Win32.ApplyBackdropAndTheme(Handle, !_darkBoard, false, ChromeBorderColor);
            Win32.SetCaptureVisibility(Handle, _visibleToAi);
            ClampToWorkingArea();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible)
            {
                ClampToWorkingArea();
                if (_isSpeaking && !_speakPulseTimer.Enabled)
                {
                    _speakPulseTimer.Start();
                }
            }
            else
            {
                AutoSaveCurrentSession();
                _animTimer.Stop();
                _micPulseTimer.Stop();
                _speakPulseTimer.Stop();
                _clarifyMicRecording = false;
            }
            RefreshCachedStepContext();
            var ev = VisibilityChanged;
            if (ev != null)
            {
                try { ev(); } catch { }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(ChromeBorderColor, 1f))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST)
            {
                Point screenPt = new Point(unchecked((short)(m.LParam.ToInt64() & 0xFFFF)), unchecked((short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
                Point pt = PointToClient(screenPt);
                bool left = pt.X <= ResizeGripMargin;
                bool right = pt.X >= ClientSize.Width - ResizeGripMargin;
                bool top = pt.Y <= ResizeGripMargin;
                bool bottom = pt.Y >= ClientSize.Height - ResizeGripMargin;
                if (top && left) { m.Result = (IntPtr)HTTOPLEFT; return; }
                if (top && right) { m.Result = (IntPtr)HTTOPRIGHT; return; }
                if (bottom && left) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
                if (bottom && right) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
                if (left) { m.Result = (IntPtr)HTLEFT; return; }
                if (right) { m.Result = (IntPtr)HTRIGHT; return; }
                if (top) { m.Result = (IntPtr)HTTOP; return; }
                if (bottom) { m.Result = (IntPtr)HTBOTTOM; return; }
            }
            base.WndProc(ref m);
            if (m.Msg == WM_EXITSIZEMOVE)
            {
                ClampToWorkingArea();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _animTimer.Stop(); _animTimer.Dispose(); } catch { }
                try { _copiedTimer.Stop(); _copiedTimer.Dispose(); } catch { }
                try { _copiedNotesTimer.Stop(); _copiedNotesTimer.Dispose(); } catch { }
                try { _micPulseTimer.Stop(); _micPulseTimer.Dispose(); } catch { }
                try { _speakPulseTimer.Stop(); _speakPulseTimer.Dispose(); } catch { }
                try { _toolTip.Dispose(); } catch { }
                try { if (_savedMenu != null) { _savedMenu.Dispose(); _savedMenu = null; } } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
