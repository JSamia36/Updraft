using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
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
        }

        private sealed class UserChalkStroke
        {
            public string ColorName = "yellow";
            public List<PointF> VirtualPoints = new List<PointF>();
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
                using (var br = new SolidBrush(text))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                {
                    g.DrawString(Text ?? "", Font, br, new RectangleF(0f, 0f, Width, Height), sf);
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
        private readonly ToolTip _toolTip = new ToolTip();

        private readonly List<BoardStep> _steps = new List<BoardStep>();
        private readonly List<UserChalkStroke> _userStrokes = new List<UserChalkStroke>();
        private UserChalkStroke _activeUserStroke;
        private int _currentStepIndex = 0;
        private int _strokeSeedCounter = 1;
        private bool _sessionActive = false;
        private bool _showAllMode = false;

        // Board preferences
        private bool _darkBoard = true;
        private bool _pinnedTopMost = true;
        private bool _visibleToAi = true;
        private bool _chalkPenEnabled = true;
        private string _userChalkColor = "yellow";
        private string _lessonTitle = "Updraft Board";
        private string _handFontFamily;

        // UI controls
        private readonly Panel _headerPanel;
        private readonly Label _badgeLabel;
        private readonly Label _titleLabel;
        private readonly BoardPillButton _aiSeeBtn;
        private readonly BoardPillButton _themeBtn;
        private readonly BoardPillButton _pinBtn;
        private readonly BoardPillButton _closeBtn;

        private readonly BoardCanvasPanel _canvasPanel;
        private readonly Panel _narrationPanel;
        private readonly Label _narrationStepTag;
        private readonly Label _narrationLabel;

        private readonly Panel _toolbarPanel;
        private readonly BoardPillButton _backBtn;
        private readonly Label _stepCountLabel;
        private readonly BoardPillButton _replayBtn;
        private readonly BoardPillButton _nextBtn;
        private readonly BoardPillButton _allBtn;
        private readonly BoardPillButton _chalkBtn;
        private readonly List<SwatchButton> _swatches = new List<SwatchButton>();
        private readonly BoardPillButton _undoBtn;
        private readonly BoardPillButton _clearMineBtn;
        private readonly BoardPillButton _copyPngBtn;

        public event Action<string> StepNarrationRequested;
        public event Action<int, string> StepActivated;
        public event Action LessonDismissed;
        public event Action VisibilityChanged;

        public bool IsDarkBoard { get { return _darkBoard; } }
        public bool IsSessionActive { get { return _sessionActive && Visible; } }
        public bool HasSteps { get { return _steps.Count > 0; } }
        public int StepCount { get { return _steps.Count; } }
        public int CurrentStepIndex { get { return _currentStepIndex; } }
        public int CurrentPageStartStepIndex { get { return ComputePageStart(_currentStepIndex); } }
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
            if (_steps.Count == 0) return 0;
            int clamped = Math.Max(0, Math.Min(stepIdx, _steps.Count - 1));
            int start = ComputePageStart(clamped);
            int total = 0;
            for (int s = start; s <= clamped; s++)
            {
                total += _steps[s].Strokes.Count;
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
            _sessionActive = false;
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
            Size = new Size(820, 560);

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
            _narrationStepTag = new Label
            {
                Text = "UPDRAFT TUTOR",
                Font = new Font("Segoe UI Semibold", 7.3f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(14, 7)
            };
            _narrationLabel = new Label
            {
                Text = "Ask Updraft to break down any problem step by step, or sketch on the board with chalk.",
                Font = new Font("Segoe UI", 9.0f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(14, 21),
                Size = new Size(780, 32)
            };
            _narrationPanel.Controls.Add(_narrationStepTag);
            _narrationPanel.Controls.Add(_narrationLabel);

            // =================================================================
            // 4. Compact Bottom Toolbar
            // =================================================================
            _toolbarPanel = new Panel { Height = ToolbarHeight };

            _backBtn = MakeToolbarPill("\u25C0 Back", 62, 26);
            _backBtn.Click += delegate { StepBack(speakNarration: true); };

            _stepCountLabel = new Label
            {
                Text = "Step 1 / 1",
                Font = new Font("Segoe UI Semibold", 8.0f),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                UseMnemonic = false,
                Size = new Size(64, 26)
            };

            _replayBtn = MakeToolbarPill("\u21BB Replay", 64, 26);
            _replayBtn.Click += delegate { ReplayCurrentStep(speakNarration: true); };

            _nextBtn = MakeToolbarPill("Next \u25B6", 66, 26);
            _nextBtn.Click += delegate
            {
                if (_currentStepIndex + 1 < _steps.Count)
                {
                    StepNext(speakNarration: true);
                }
                else if (HasLessonContent())
                {
                    var ev = LessonDismissed;
                    if (ev != null)
                    {
                        try { ev(); } catch { }
                    }
                    Hide();
                }
            };

            _allBtn = MakeToolbarPill("All", 36, 26);
            _allBtn.Click += delegate { ShowAllStepsInstant(); };
            _toolTip.SetToolTip(_allBtn, "Jump to final step with all strokes drawn");

            _chalkBtn = MakeToolbarPill("Chalk", 52, 26);
            _chalkBtn.Click += delegate
            {
                _chalkPenEnabled = !_chalkPenEnabled;
                _canvasPanel.Cursor = _chalkPenEnabled ? Cursors.Cross : Cursors.Default;
                ApplyBoardChromeColors();
            };
            _toolTip.SetToolTip(_chalkBtn, "Toggle interactive user chalk pen");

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
                    _canvasPanel.Cursor = Cursors.Cross;
                    RefreshSwatchSelection();
                    ApplyBoardChromeColors();
                };
                _toolTip.SetToolTip(sw, "Chalk color: " + cname);
                _swatches.Add(sw);
                _toolbarPanel.Controls.Add(sw);
            }

            _undoBtn = MakeToolbarPill("Undo", 46, 26);
            _undoBtn.Click += delegate { UndoUserStroke(); };
            _toolTip.SetToolTip(_undoBtn, "Undo last user chalk stroke (Ctrl+Z)");

            _clearMineBtn = MakeToolbarPill("Clear Mine", 68, 26);
            _clearMineBtn.Click += delegate { ClearUserStrokes(); };
            _toolTip.SetToolTip(_clearMineBtn, "Clear your own chalk drawings (keeps AI lesson)");

            _copyPngBtn = MakeToolbarPill("Copy PNG", 72, 26);
            _copyPngBtn.Click += delegate { CopyCanvasToClipboard(); };
            _toolTip.SetToolTip(_copyPngBtn, "Copy high-res blackboard PNG to clipboard");

            _toolbarPanel.Controls.Add(_backBtn);
            _toolbarPanel.Controls.Add(_stepCountLabel);
            _toolbarPanel.Controls.Add(_replayBtn);
            _toolbarPanel.Controls.Add(_nextBtn);
            _toolbarPanel.Controls.Add(_allBtn);
            _toolbarPanel.Controls.Add(_chalkBtn);
            _toolbarPanel.Controls.Add(_undoBtn);
            _toolbarPanel.Controls.Add(_clearMineBtn);
            _toolbarPanel.Controls.Add(_copyPngBtn);

            Controls.Add(_headerPanel);
            Controls.Add(_canvasPanel);
            Controls.Add(_narrationPanel);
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

            if (verb == "wb_clear")
            {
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

            int targetStepIdx = _steps.Count - 1;
            BoardStep activeStep = _steps[targetStepIdx];
            bool drawingOnVisibleStep = (targetStepIdx == _currentStepIndex);
            double now = _animClock.Elapsed.TotalSeconds;
            double startAt = drawingOnVisibleStep ? now : 0.0;
            if (drawingOnVisibleStep && activeStep.Strokes.Count > 0)
            {
                ChalkStroke prev = activeStep.Strokes[activeStep.Strokes.Count - 1];
                double prevMid = prev.StartTimeSec + Math.Min(0.32, prev.DurationSec * 0.62);
                if (prevMid > startAt) startAt = prevMid;
            }

            ChalkStroke stroke = BuildStroke(cmd, _strokeSeedCounter++, startAt);
            activeStep.Strokes.Add(stroke);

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

        private int ComputePageStart(int stepIdx)
        {
            if (_steps.Count == 0) return 0;
            int clamped = Math.Max(0, Math.Min(stepIdx, _steps.Count - 1));
            for (int i = clamped; i >= 0; i--)
            {
                if (_steps[i].StartsFreshPage)
                {
                    return i;
                }
            }
            return 0;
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
            if (_userStrokes.Count == 0) return;
            _userStrokes.RemoveAt(_userStrokes.Count - 1);
            UpdateStepControls();
            _canvasPanel.Invalidate();
        }

        public void ClearUserStrokes()
        {
            if (_userStrokes.Count == 0) return;
            _userStrokes.Clear();
            UpdateStepControls();
            _canvasPanel.Invalidate();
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
            double past = _animClock.Elapsed.TotalSeconds - 10.0;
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

        private void AnimateStep(int stepIdx)
        {
            if (stepIdx < 0 || stepIdx >= _steps.Count) return;
            double cursor = _animClock.Elapsed.TotalSeconds;
            List<ChalkStroke> list = _steps[stepIdx].Strokes;
            for (int i = 0; i < list.Count; i++)
            {
                list[i].StartTimeSec = cursor;
                cursor += Math.Min(0.32, list[i].DurationSec * 0.62);
            }
            if (list.Count > 0) EnsureAnimationRunning();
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
                s.DurationSec = 0.56;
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
                s.DurationSec = 0.54;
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
                s.DurationSec = (verb == "wb_arrow") ? 0.50 : 0.42;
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
                s.DurationSec = 0.62;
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
                s.DurationSec = Math.Max(0.36, Math.Min(0.65, 0.30 + len * 0.012));
            }
            else
            {
                s.DurationSec = 0.38;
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

            // Render cumulative steps for the active page: pageStart .. _currentStepIndex
            int maxStep = Math.Min(_currentStepIndex, _steps.Count - 1);
            int pageStart = ComputePageStart(maxStep);
            for (int s = pageStart; s <= maxStep; s++)
            {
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

        private void RenderCenteredLabel(Graphics g, RectangleF vp, float scale, float vx, float vy, string text, Color color, string sizeName, double prog, float maxW)
        {
            float fontPt = FontPtForSize(sizeName, scale);
            FontStyle style = (sizeName == "xl" || sizeName == "lg") ? FontStyle.Bold : FontStyle.Regular;
            string shown = RevealText(text, prog);
            if (string.IsNullOrEmpty(shown)) return;

            PointF center = VirtualToCanvas(new PointF(vx, vy), vp);
            using (var font = new Font(_handFontFamily, fontPt, style, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
            {
                SizeF measured = g.MeasureString(text, font, (int)Math.Max(40f, maxW), sf);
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
            string shown = RevealText(text, prog);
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
            // Allow drawing whenever Chalk Pen is ON (default ON!)
            if (!_chalkPenEnabled) return;

            RectangleF vp = ComputeVirtualViewport(_canvasPanel.ClientRectangle);
            PointF vpt = CanvasToVirtual(e.Location, vp);
            _activeUserStroke = new UserChalkStroke { ColorName = _userChalkColor };
            _activeUserStroke.VirtualPoints.Add(vpt);
            _canvasPanel.Capture = true;
            _canvasPanel.Invalidate();
        }

        private void OnCanvasMouseMove(object sender, MouseEventArgs e)
        {
            if (_activeUserStroke == null) return;
            RectangleF vp = ComputeVirtualViewport(_canvasPanel.ClientRectangle);
            PointF vpt = CanvasToVirtual(e.Location, vp);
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
            if (_activeUserStroke == null) return;
            _canvasPanel.Capture = false;
            if (_activeUserStroke.VirtualPoints.Count == 1)
            {
                // Dot tap -> tiny 3px stroke so single dots render cleanly
                PointF p = _activeUserStroke.VirtualPoints[0];
                _activeUserStroke.VirtualPoints.Add(new PointF(Math.Min(VirtualWidth, p.X + 3f), p.Y + 1f));
            }
            _userStrokes.Add(_activeUserStroke);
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
            _narrationLabel.BackColor = narr;
            _narrationLabel.ForeColor = ink;

            _toolbarPanel.BackColor = chrome;
            StylePill(_backBtn, pillFill, ink, border);
            _stepCountLabel.BackColor = chrome;
            _stepCountLabel.ForeColor = ink2;
            StylePill(_replayBtn, pillFill, ink, border);
            UpdateNextButtonStyle();
            StylePill(_allBtn, pillFill, ink2, border);

            Color activeChalk = ResolveChalkColor(_userChalkColor, _darkBoard);
            StylePill(_chalkBtn, _chalkPenEnabled ? Color.FromArgb(_darkBoard ? 42 : 26, activeChalk) : pillFill, _chalkPenEnabled ? activeChalk : ink2, _chalkPenEnabled ? activeChalk : border);
            StylePill(_undoBtn, pillFill, ink2, border);
            StylePill(_clearMineBtn, pillFill, ink2, border);
            StylePill(_copyPngBtn, Color.FromArgb(_darkBoard ? 34 : 22, orange), orange, Color.FromArgb(120, orange));

            RefreshSwatchSelection();

            if (IsHandleCreated)
            {
                // Clean DWM rounded corners without Acrylic or GDI Region (prevents Win11 solid white artifacts)
                Win32.ApplyBackdropAndTheme(Handle, !_darkBoard, false, border);
                Win32.SetCaptureVisibility(Handle, _visibleToAi);
            }
            Invalidate(true);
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
            int titleLeft = Math.Max(116, _badgeLabel.Right + 10);
            _titleLabel.Location = new Point(titleLeft, 9);
            _titleLabel.Size = new Size(Math.Max(80, _aiSeeBtn.Left - titleLeft - 10), 20);

            int canvasTop = HeaderHeight + 1;
            int canvasH = Math.Max(120, h - HeaderHeight - NarrationHeight - ToolbarHeight - 2);
            _canvasPanel.Bounds = new Rectangle(1, canvasTop, w - 2, canvasH);

            _narrationPanel.Bounds = new Rectangle(1, _canvasPanel.Bottom, w - 2, NarrationHeight);
            _narrationLabel.Size = new Size(Math.Max(100, _narrationPanel.Width - 28), 32);

            _toolbarPanel.Bounds = new Rectangle(1, _narrationPanel.Bottom, w - 2, ToolbarHeight);

            int ty = 9;
            int lx = 10;
            _backBtn.Location = new Point(lx, ty); lx = _backBtn.Right + 4;
            _stepCountLabel.Location = new Point(lx, ty); lx = _stepCountLabel.Right + 4;
            _replayBtn.Location = new Point(lx, ty); lx = _replayBtn.Right + 4;
            _nextBtn.Location = new Point(lx, ty); lx = _nextBtn.Right + 4;
            _allBtn.Location = new Point(lx, ty); lx = _allBtn.Right + 10;

            int rx = _toolbarPanel.Width - 10;
            _copyPngBtn.Location = new Point(rx - _copyPngBtn.Width, ty); rx = _copyPngBtn.Left - 6;
            _clearMineBtn.Location = new Point(rx - _clearMineBtn.Width, ty); rx = _clearMineBtn.Left - 4;
            _undoBtn.Location = new Point(rx - _undoBtn.Width, ty); rx = _undoBtn.Left - 8;

            // Place chalk pen toggle + swatches cleanly in remaining middle band
            int middleAvail = rx - lx;
            bool showSwatches = middleAvail >= (_chalkBtn.Width + 5 * 22 + 8);
            bool showChalk = middleAvail >= (_chalkBtn.Width + 4);
            _chalkBtn.Visible = showChalk;
            if (showChalk)
            {
                _chalkBtn.Location = new Point(lx, ty);
                lx = _chalkBtn.Right + 6;
            }
            for (int i = 0; i < _swatches.Count; i++)
            {
                _swatches[i].Visible = showSwatches;
                if (showSwatches)
                {
                    _swatches[i].Location = new Point(lx + i * 22, ty + 3);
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

            if (hasMore)
            {
                // Prominent Canopy Orange (#FF6233) CTA when more teaching steps are queued!
                Color canopy = Color.FromArgb(255, 0xFF, 0x62, 0x33);
                Color canopyBorder = Color.FromArgb(255, 0xFF, 0x85, 0x5E);
                _nextBtn.Text = "Next \u25B6";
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
                _nextBtn.Enabled = true;
                StylePill(_nextBtn, fill, txt, green);
            }
            else
            {
                Color cyan = ResolveChalkColor("cyan", _darkBoard);
                _nextBtn.Text = "Next \u25B6";
                _nextBtn.Enabled = false;
                StylePill(_nextBtn, Color.FromArgb(_darkBoard ? 36 : 24, cyan), _darkBoard ? cyan : Color.FromArgb(255, 0x03, 0x69, 0xA1), cyan);
            }
        }

        private void UpdateStepControls()
        {
            int total = Math.Max(1, _steps.Count);
            int cur = Math.Max(0, Math.Min(_currentStepIndex, total - 1));
            _stepCountLabel.Text = "Step " + (cur + 1).ToString(CultureInfo.InvariantCulture) + " / " + total.ToString(CultureInfo.InvariantCulture);

            _backBtn.Enabled = (cur > 0);
            UpdateNextButtonStyle();
            _undoBtn.Enabled = (_userStrokes.Count > 0);
            _clearMineBtn.Enabled = (_userStrokes.Count > 0);

            string narr = (_steps.Count > 0 && cur < _steps.Count) ? (_steps[cur].Narration ?? "").Trim() : "";
            bool hasLesson = HasLessonContent();
            if (!string.IsNullOrEmpty(narr))
            {
                _narrationStepTag.Text = "UPDRAFT TUTOR \u00B7 STEP " + (cur + 1).ToString(CultureInfo.InvariantCulture) + " OF " + total.ToString(CultureInfo.InvariantCulture);
                _narrationLabel.Text = narr;
            }
            else if (hasLesson)
            {
                _narrationStepTag.Text = "UPDRAFT TUTOR \u00B7 STEP " + (cur + 1).ToString(CultureInfo.InvariantCulture) + " OF " + total.ToString(CultureInfo.InvariantCulture);
                _narrationLabel.Text = _lessonTitle;
            }
            else
            {
                _narrationStepTag.Text = "UPDRAFT TUTOR";
                _narrationLabel.Text = "Ask Updraft to break down any problem step by step, or sketch on the board with chalk.";
            }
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
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                Hide();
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
            }
            else
            {
                _animTimer.Stop();
            }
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
                try { _toolTip.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
