using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace FreefallWindows
{
    internal static class DialogChromeHelper
    {
        public static readonly bool IsWin11OrNewer = Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;

        public static void BeginWindowDrag(Form form, MouseEventArgs e)
        {
            if (form != null && e != null && e.Button == MouseButtons.Left)
            {
                Win32.ReleaseCapture();
                Win32.SendMessage(form.Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
            }
        }

        public static Panel BuildFramelessTitleBar(Form form, string title, int width, Action onClose)
        {
            var bar = new Panel
            {
                Location = new Point(0, 0),
                Size = new Size(width, 36),
                BackColor = FreefallTheme.SurfaceSunken
            };
            bar.MouseDown += (s, e) => BeginWindowDrag(form, e);

            var drop = new Panel
            {
                Location = new Point(12, 10),
                Size = new Size(16, 16),
                BackColor = FreefallTheme.SurfaceSunken
            };
            drop.Paint += (s, e) => FreefallGfx.PaintDropMark(e.Graphics, new RectangleF(0f, 0f, 16f, 16f));
            drop.MouseDown += (s, e) => BeginWindowDrag(form, e);

            var lbl = new Label
            {
                Text = title ?? "Updraft",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI Semibold", 8.6f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(34, 10)
            };
            lbl.MouseDown += (s, e) => BeginWindowDrag(form, e);

            var closeBtn = new FreefallButton
            {
                Icon = FreefallIconGlyph.Close,
                IconSize = 10,
                Location = new Point(width - 32, 6),
                Size = new Size(24, 24),
                CornerRadius = 6,
                FillColor = Color.Transparent,
                TextColor = FreefallTheme.Ink2
            };
            closeBtn.Click += delegate
            {
                if (onClose != null) onClose();
                else form.Close();
            };

            var sep = new Panel
            {
                Location = new Point(0, 35),
                Size = new Size(width, 1),
                BackColor = FreefallTheme.Hairline
            };

            bar.Controls.Add(drop);
            bar.Controls.Add(lbl);
            bar.Controls.Add(closeBtn);
            bar.Controls.Add(sep);
            return bar;
        }
    }

    // =========================================================================
    // 1. ConfirmDialog — true 38px rounded capsule anchored near Drop (BuddyViews.swift:196-260)
    // =========================================================================
    public sealed class ConfirmDialog : Form
    {
        private readonly string _summary;
        private readonly double _totalSec;
        private readonly Timer _tick;
        private readonly Stopwatch _waitWatch = Stopwatch.StartNew();
        private readonly FreefallButton _cancelBtn;
        private readonly FreefallButton _okBtn;
        private double _remaining;
        private bool _hovering;
        private bool _decided;

        public event Action<bool> Decided;

        public double ElapsedWaitSeconds
        {
            get { return _waitWatch.Elapsed.TotalSeconds; }
        }

        public ConfirmDialog(ConfirmPromptEvent req)
            : this(req, 5, null, true)
        {
        }

        public ConfirmDialog(ConfirmPromptEvent req, int maxCountdownSec, Point? anchorTip, bool visibleToCapture = true)
        {
            int cap = Math.Max(1, Math.Min(10, maxCountdownSec));
            double reqSec = (req != null && req.CountdownSec > 0.1) ? req.CountdownSec : cap;
            _totalSec = Math.Max(1.0, Math.Min(cap, reqSec));
            _remaining = _totalSec;
            _summary = (req != null && !string.IsNullOrWhiteSpace(req.Summary)) ? req.Summary.Trim() : "Approve risky action?";

            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = FreefallTheme.SurfaceElevated;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 8.6f);

            int textW;
            using (var f = new Font("Segoe UI Semibold", 8.6f))
            {
                Size measured = TextRenderer.MeasureText(_summary, f);
                textW = Math.Max(108, Math.Min(240, measured.Width + 6));
            }

            int formH = 38;
            int cancelW = 58;
            int nowW = 48;
            int statusW = 50;
            int formW = 38 + textW + 6 + statusW + 12 + cancelW + 5 + nowW + 8;
            Size = new Size(formW, formH);
            ApplyCapsuleRegion();
            PositionNearAnchor(anchorTip);

            _cancelBtn = new FreefallButton
            {
                Text = "Cancel",
                Location = new Point(formW - nowW - cancelW - 13, 7),
                Size = new Size(cancelW, 24),
                CornerRadius = 12,
                FillColor = FreefallTheme.IsLight ? Color.FromArgb(20, 22, 24, 31) : Color.FromArgb(26, 255, 255, 255),
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.IsLight ? FreefallTheme.Hairline : Color.FromArgb(32, 255, 255, 255),
                BorderWidth = 0.8f,
                Font = new Font("Segoe UI Semibold", 8.1f)
            };
            _cancelBtn.Click += delegate { Finish(false); };

            _okBtn = new FreefallButton
            {
                Text = "Now",
                Location = new Point(formW - nowW - 8, 7),
                Size = new Size(nowW, 24),
                CornerRadius = 12,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.1f)
            };
            _okBtn.Click += delegate { Finish(true); };

            Controls.Add(_cancelBtn);
            Controls.Add(_okBtn);

            AcceptButton = _okBtn;
            CancelButton = _cancelBtn;

            _tick = new Timer { Interval = 50 };
            _tick.Tick += delegate { OnTick(); };
            _tick.Start();
        }

        private void ApplyCapsuleRegion()
        {
            if (Width <= 2 || Height <= 2) return;
            using (var path = FreefallGfx.RoundedRect(new RectangleF(0f, 0f, Width, Height), Height * 0.5f))
            {
                var old = Region;
                Region = new Region(path);
                if (old != null) old.Dispose();
            }
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            ApplyCapsuleRegion();
        }

        private void PositionNearAnchor(Point? anchorTip)
        {
            Point anchor = anchorTip.HasValue ? anchorTip.Value : Win32.CursorPosition();
            Screen scr = Screen.FromPoint(anchor);
            Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;

            int x = anchor.X - Width / 2;
            int y = anchor.Y + 32;
            if (y + Height > work.Bottom - 12)
            {
                y = anchor.Y - Height - 18;
            }
            x = Math.Max(work.Left + 12, Math.Min(work.Right - Width - 12, x));
            y = Math.Max(work.Top + 12, Math.Min(work.Bottom - Height - 12, y));
            Location = new Point(x, y);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, FreefallTheme.Hold, 0.96);
            ApplyCapsuleRegion();
        }

        private void OnTick()
        {
            if (_decided) return;
            bool nowHover = Bounds.Contains(Cursor.Position);
            if (nowHover != _hovering)
            {
                _hovering = nowHover;
                Invalidate();
            }
            if (!_hovering)
            {
                _remaining -= 0.05;
                if (_remaining <= 0.0)
                {
                    Finish(false);
                    return;
                }
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // True anti-aliased capsule body & subtle Hold border (zero square corners)
            RectangleF pillRect = new RectangleF(0.7f, 0.7f, Width - 1.5f, Height - 1.5f);
            float rad = pillRect.Height * 0.5f;
            using (var pillPath = FreefallGfx.RoundedRect(pillRect, rad))
            {
                using (var bg = new SolidBrush(FreefallTheme.SurfaceElevated))
                {
                    g.FillPath(bg, pillPath);
                }
                using (var border = new Pen(Color.FromArgb(_hovering ? 225 : 155, FreefallTheme.Hold), 1.3f))
                {
                    g.DrawPath(border, pillPath);
                }
            }

            // 22px Hold countdown ring (BuddyViews.swift:218-225)
            RectangleF ringRect = new RectangleF(8f, (Height - 22f) * 0.5f, 22f, 22f);
            Color trackColor = _hovering ? Color.FromArgb(60, FreefallTheme.Hold) : Color.FromArgb(36, FreefallTheme.Ink);
            using (var trackPen = new Pen(trackColor, 2.2f))
            {
                g.DrawEllipse(trackPen, ringRect);
            }

            float frac = _totalSec > 0.0 ? (float)Math.Max(0.0, Math.Min(1.0, _remaining / _totalSec)) : 0f;
            if (frac > 0.01f)
            {
                using (var arcPen = new Pen(FreefallTheme.Hold, 2.2f))
                {
                    arcPen.StartCap = LineCap.Round;
                    arcPen.EndCap = LineCap.Round;
                    g.DrawArc(arcPen, ringRect, -90f, 360f * frac);
                }
            }

            int secs = Math.Max(0, (int)Math.Ceiling(_remaining));
            using (var numFont = new Font("Consolas", 8.0f, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
            using (var br = new SolidBrush(FreefallTheme.Ink))
            {
                g.DrawString(secs.ToString(CultureInfo.InvariantCulture), numFont, br, ringRect, sf);
            }

            // Summary + countdown/paused status
            int dividerX = _cancelBtn.Left - 7;
            float textLeft = 37f;
            float statusW = 50f;
            float summaryW = Math.Max(60f, dividerX - textLeft - statusW - 6f);

            using (var sumFont = new Font("Segoe UI Semibold", 8.5f))
            using (var sumBr = new SolidBrush(FreefallTheme.Ink))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.HotkeyPrefix = HotkeyPrefix.None;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                sf.Alignment = StringAlignment.Near;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(_summary, sumFont, sumBr, new RectangleF(textLeft, 0f, summaryW, Height), sf);
            }

            string sub = _hovering ? "paused" : ("in " + secs + " s");
            using (var subFont = new Font("Consolas", 7.8f))
            using (var subBr = new SolidBrush(_hovering ? FreefallTheme.Hold : FreefallTheme.Ink2))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap))
            {
                sf.HotkeyPrefix = HotkeyPrefix.None;
                sf.Alignment = StringAlignment.Far;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(sub, subFont, subBr, new RectangleF(dividerX - statusW - 5f, 0f, statusW, Height), sf);
            }

            using (var div = new Pen(FreefallTheme.Hairline, 1f))
            {
                g.DrawLine(div, dividerX, 10, dividerX, Height - 10);
            }
        }

        private void Finish(bool approved)
        {
            if (_decided) return;
            _decided = true;
            _waitWatch.Stop();
            _tick.Stop();
            var ev = Decided;
            if (ev != null) ev(approved);
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_decided)
            {
                _decided = true;
                _waitWatch.Stop();
                _tick.Stop();
                var ev = Decided;
                if (ev != null) ev(false);
            }
            _tick.Dispose();
            base.OnFormClosing(e);
        }
    }

    // =========================================================================
    // 2. SettingsDialog — Frameless dark 7-tab sidebar matching SettingsView.swift
    // =========================================================================
    public sealed class SettingsDialog : Form
    {
        private static readonly string[][] ProviderPresets = new[]
        {
            new[] { "Codex App (ChatGPT Plan)", "chatgpt:" },
            new[] { "Claude CLI (No Key)", "claude-cli:haiku" },
            new[] { "Claude CLI Sonnet", "claude-cli:sonnet" },
            new[] { "Ollama Gemma 4 Vision", "ollama:gemma4:e4b" },
            new[] { "Ollama Qwen 3.5", "ollama:qwen3.5:9b" },
            new[] { "Anthropic API", "anthropic:claude-haiku-4-5" },
            new[] { "OpenAI API", "openai:gpt-4o-mini" },
            new[] { "Gemini API", "gemini:gemini-2.5-flash" },
            new[] { "OpenRouter", "openrouter:anthropic/claude-haiku-4-5" },
            new[] { "Demo (Offline)", "fake:demo" }
        };

        private static readonly string[][] SttPresets = new[]
        {
            new[] { "whisper:base.en (Recommended \u00B7 ~280ms)", "whisper:base.en" },
            new[] { "whisper:distil-small.en (High Accuracy \u00B7 ~400ms)", "whisper:distil-small.en" },
            new[] { "whisper:tiny.en (Fastest \u00B7 ~150ms)", "whisper:tiny.en" },
            new[] { "whisper:small.en (Studio Local \u00B7 ~600ms)", "whisper:small.en" },
            new[] { "openai:gpt-4o-mini-transcribe (Cloud \u00B7 OpenAI Key)", "openai:gpt-4o-mini-transcribe" },
            new[] { "windows:sapi (Offline Legacy)", "windows:sapi" }
        };

        private readonly AppSettings _settings;
        private readonly Dictionary<string, string> _keys;
        private readonly BrainHost _brainHost;
        private readonly string _brainStatusText;
        private readonly Icon _windowIcon;
        private readonly ToolTip _toolTip = new ToolTip();

        private readonly List<FreefallButton> _tabButtons = new List<FreefallButton>();
        private readonly List<Panel> _tabPages = new List<Panel>();
        private readonly Label _pageTitleLabel;

        // Tab 0: General
        private DarkComboBox _themeCombo;
        private FreefallToggleSwitch _acrylicToggle;
        private DarkComboBox _captureModeCombo;
        private Label _captureDisplayLabel;
        private DarkComboBox _captureDisplayCombo;
        private readonly List<int> _displayIds = new List<int>();
        private FreefallToggleSwitch _askMonitorToggle;
        private DarkComboBox _privateAppCombo;
        private Label _privateAppLabel;
        private FreefallButton _refreshAppsBtn;
        private FreefallToggleSwitch _followCursorToggle;
        private FreefallToggleSwitch _showBuddyToggle;
        private FreefallToggleSwitch _showMiniHudToggle;
        private FreefallToggleSwitch _shareInkToggle;
        private FreefallToggleSwitch _letModelSeeToggle;
        private FreefallToggleSwitch _autoStartWindowsToggle;
        private bool _initialAutoStartWindows;
        private Label _shortcutStatusLabel;

        // Tab 1: Models & Links
        private DarkComboBox _providerPresetCombo;
        private DarkTextField _providerBox;
        private FreefallButton _pingBtn;
        private Label _pingStatusLabel;
        private DarkComboBox _pointerLaneCombo;
        private DarkTextField _liveProviderBox;
        private FreefallToggleSwitch _autoStartBrainToggle;
        private DarkTextField _brainUrlBox;
        private readonly Dictionary<string, DarkTextField> _keyBoxes = new Dictionary<string, DarkTextField>();
        private readonly Dictionary<string, Label> _keyBadges = new Dictionary<string, Label>();
        private readonly Dictionary<string, FreefallButton> _keyClearBtns = new Dictionary<string, FreefallButton>();
        private readonly HashSet<string> _clearedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private DarkTextField _linkOutput;

        // Tab 2: Voice
        private DarkComboBox _sttModeCombo;
        private Label _sttHintLabel;
        private DarkComboBox _brainSttCombo;
        private readonly List<string> _brainSttSpecs = new List<string>();
        private DarkComboBox _micCombo;
        private FreefallButton _testMicBtn;
        private Label _micTestStatusLabel;
        private FreefallToggleSwitch _handsFreeToggle;
        private FreefallToggleSwitch _wakeWordOnlyToggle;
        private FreefallToggleSwitch _followUpToggle;
        private Label _followUpSubLabel;
        private FreefallSlider _vadSensSlider;
        private Label _vadSensLabel;
        private List<VoiceMacro> _editingMacros = new List<VoiceMacro>();
        private bool _macrosDirty;
        private int _selectedMacroIdx = -1;
        private Panel _macroListHost;
        private DarkTextField _macroTriggerBox;
        private DarkTextField _macroAppBox;
        private DarkComboBox _macroModeCombo;
        private DarkTextField _macroPromptBox;
        private FreefallButton _macroAddBtn;
        private FreefallButton _macroRemoveBtn;
        private FreefallToggleSwitch _ttsToggle;
        private DarkComboBox _ttsEngineCombo;
        private DarkComboBox _voiceNameCombo;
        private DarkComboBox _elVoiceCombo;
        private FreefallButton _elFetchVoicesBtn;
        private DarkTextField _elApiKeyBox;
        private FreefallButton _elShowKeyBtn;
        private FreefallButton _elClearKeyBtn;
        private FreefallButton _elGetKeyLink;
        private Label _elKeyStatusLabel;
        private Label _elApiKeyLabel;
        private Label _elModelLabel;
        private DarkComboBox _elModelCombo;
        private Label _elVoiceIdLabel;
        private DarkTextField _elVoiceIdBox;
        private Label _elFetchStatusLabel;
        private RoundedPanel _voiceOutCard;
        private readonly List<ElevenLabsVoice> _elVoices = new List<ElevenLabsVoice>();
        private bool _syncingElVoice;
        private bool _elKeyRevealed;
        private bool _hasCustomTestResult;
        private FreefallSlider _voiceRateSlider;
        private Label _voiceRateLabel;
        private FreefallButton _testVoiceBtn;
        private Label _voiceEngineNoteLabel;
        private Label _voicePackBadgeLabel;
        private FreefallButton _kokoroInstallBtn;
        private Label _kokoroStatusLabel;
        private bool _kokoroInstalled;
        private bool _kokoroInstalling;
        private FreefallToggleSwitch _soundCuesToggle;
        private VoiceEngine _testVoiceEngine;
        private ElevenLabsTts _testElevenLabs;
        private NeuralTts _testNeuralTts;
        private string _selectedNeuralVoiceId = NeuralTts.DefaultVoiceId;

        // Tab 3: Safety
        private readonly Dictionary<string, FreefallButton> _speedBtns = new Dictionary<string, FreefallButton>();
        private string _selectedSpeed;
        private FreefallToggleSwitch _confirmToggle;
        private DarkComboBox _countdownCombo;
        private readonly Dictionary<string, FreefallButton> _tolBtns = new Dictionary<string, FreefallButton>();
        private string _selectedTolerance;
        private Label _tolNoteLabel;
        private FreefallToggleSwitch _driveToggle;

        // Tab 4: Shortcuts
        private RoundedPanel _shortcutsCard;
        private DarkComboBox _pttHotkeyCombo;

        // Tab 5: Privacy
        private Label _privacySummaryLabel;
        private Label _privacyRecipientsLabel;

        // Tab 6: About & Updates
        private RoundedPanel _aboutUpdateCard;
        private FreefallToggleSwitch _autoCheckUpdatesToggle;
        private Label _updateStatusLabel;
        private Label _updateDetailLabel;
        private FreefallButton _checkUpdatesBtn;
        private FreefallButton _runDoctorBtn;
        private FreefallButton _installUpdateBtn;
        private UpdateCheckResult _latestUpdateResult;
        private bool _installUpdateShown;
        private bool _checkingUpdates;

        public bool RestartBrainNeeded { get; private set; }
        public event Action RunOnboardingRequested;
        public event Action RunDoctorRequested;
        public event Action RetryConnectionRequested;
        public event Action<UpdateCheckResult> InstallUpdateRequested;
        public event Action<UpdateCheckResult> UpdateChecked;

        public SettingsDialog(AppSettings settings, Dictionary<string, string> keys, BrainHost brainHost)
            : this(settings, keys, brainHost, 0, null)
        {
        }

        public SettingsDialog(AppSettings settings, Dictionary<string, string> keys, BrainHost brainHost, int initialTab, string brainStatusLabel = null)
        {
            _settings = settings ?? new AppSettings();
            _keys = keys != null
                ? new Dictionary<string, string>(keys, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _brainHost = brainHost;
            _brainStatusText = brainStatusLabel;
            _selectedSpeed = _settings.Speed ?? "normal";
            _selectedTolerance = _settings.PointerTolerance ?? "standard";

            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Updraft Settings";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);
            ClientSize = new Size(736, 704);

            _windowIcon = DropIconFactory.CreateIcon(false);
            Icon = _windowIcon;

            const int titleBarH = 36;
            const int footerH = 52;
            int bodyTop = titleBarH;
            int bodyH = ClientSize.Height - titleBarH - footerH;

            var titleBar = DialogChromeHelper.BuildFramelessTitleBar(this, "Updraft Settings", ClientSize.Width, delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            });

            // Left sidebar with macOS colored 20x20 icon badges (SettingsView.swift:10-38)
            var sidebar = new Panel
            {
                Location = new Point(0, bodyTop),
                Size = new Size(180, bodyH),
                BackColor = FreefallTheme.SurfaceSunken
            };
            var sideSep = new Panel
            {
                Location = new Point(180, bodyTop),
                Size = new Size(1, bodyH),
                BackColor = FreefallTheme.Hairline
            };

            string[] tabNames = new[] { "General", "Models & Links", "Voice", "Safety", "Shortcuts", "Privacy", "About" };
            FreefallIconGlyph[] tabIcons = new[]
            {
                FreefallIconGlyph.Settings,
                FreefallIconGlyph.Cpu,
                FreefallIconGlyph.Mic,
                FreefallIconGlyph.Shield,
                FreefallIconGlyph.Keyboard,
                FreefallIconGlyph.Lock,
                FreefallIconGlyph.Info
            };
            Color grayBadge = Color.FromArgb(128, 134, 146);
            Color[] tabBadgeColors = new[]
            {
                grayBadge,
                FreefallTheme.Sky,
                FreefallTheme.Canopy,
                FreefallTheme.Hold,
                grayBadge,
                FreefallTheme.Landed,
                grayBadge
            };

            int sy = 14;
            for (int i = 0; i < tabNames.Length; i++)
            {
                int tabIdx = i;
                var tb = new FreefallButton
                {
                    Text = tabNames[i],
                    Icon = tabIcons[i],
                    BadgeColor = tabBadgeColors[i],
                    TextAlignment = ContentAlignment.MiddleLeft,
                    Location = new Point(10, sy),
                    Size = new Size(160, 34),
                    CornerRadius = 8,
                    FillColor = FreefallTheme.SurfaceSunken,
                    TextColor = FreefallTheme.Ink2,
                    Font = new Font("Segoe UI Semibold", 8.6f)
                };
                tb.Click += delegate { SelectTab(tabIdx); };
                _tabButtons.Add(tb);
                sidebar.Controls.Add(tb);
                sy += 38;
            }

            // Right page header
            _pageTitleLabel = new Label
            {
                Text = "General",
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI Semibold", 13.0f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(200, bodyTop + 12)
            };

            // Content container
            var contentHost = new Panel
            {
                Location = new Point(200, bodyTop + 44),
                Size = new Size(ClientSize.Width - 216, bodyH - 52),
                BackColor = FreefallTheme.Surface
            };

            _tabPages.Add(BuildGeneralTab(contentHost.Size));
            _tabPages.Add(BuildModelsTab(contentHost.Size));
            _tabPages.Add(BuildVoiceTab(contentHost.Size));
            _tabPages.Add(BuildSafetyTab(contentHost.Size));
            _tabPages.Add(BuildShortcutsTab(contentHost.Size));
            _tabPages.Add(BuildPrivacyTab(contentHost.Size));
            _tabPages.Add(BuildAboutTab(contentHost.Size));

            foreach (var p in _tabPages)
            {
                p.Visible = false;
                contentHost.Controls.Add(p);
            }

            // Bottom footer bar
            var footSep = new Panel
            {
                Location = new Point(0, ClientSize.Height - footerH),
                Size = new Size(ClientSize.Width, 1),
                BackColor = FreefallTheme.Hairline
            };
            var footBar = new Panel
            {
                Location = new Point(0, ClientSize.Height - footerH + 1),
                Size = new Size(ClientSize.Width, footerH - 1),
                BackColor = FreefallTheme.SurfaceSunken
            };

            var saveBtn = new FreefallButton
            {
                Text = "Save & Apply",
                Location = new Point(ClientSize.Width - 224, 10),
                Size = new Size(116, 31),
                CornerRadius = 8,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.6f)
            };
            saveBtn.Click += delegate { SaveAndClose(); };

            var closeBtn = new FreefallButton
            {
                Text = "Close",
                Location = new Point(ClientSize.Width - 100, 10),
                Size = new Size(84, 31),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.6f),
                DialogResult = DialogResult.Cancel
            };
            closeBtn.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };

            footBar.Controls.Add(saveBtn);
            footBar.Controls.Add(closeBtn);

            Controls.Add(titleBar);
            Controls.Add(sidebar);
            Controls.Add(sideSep);
            Controls.Add(_pageTitleLabel);
            Controls.Add(contentHost);
            Controls.Add(footSep);
            Controls.Add(footBar);

            AcceptButton = saveBtn;
            CancelButton = closeBtn;

            SelectTab(Math.Max(0, Math.Min(_tabPages.Count - 1, initialTab)));
            Shown += delegate
            {
                if (_brainHost != null)
                {
                    RunLink("status");
                    RefreshKokoroStatusAsync();
                }
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, _settings.AcrylicBackdrop, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        private void SelectTab(int idx)
        {
            if (idx < 0 || idx >= _tabPages.Count) return;
            for (int i = 0; i < _tabPages.Count; i++)
            {
                bool active = (i == idx);
                _tabPages[i].Visible = active;
                _tabButtons[i].FillColor = active ? FreefallTheme.SurfaceElevated : FreefallTheme.SurfaceSunken;
                _tabButtons[i].TextColor = active ? FreefallTheme.Ink : FreefallTheme.Ink2;
                _tabButtons[i].BorderColor = active ? FreefallTheme.Hairline : Color.Transparent;
            }
            _pageTitleLabel.Text = _tabButtons[idx].Text;
            if (idx == 2) UpdateVoiceControlsState();
            if (idx == 5) RefreshPrivacyTab();
        }

        // --- Tab 0: General ---
        private Panel BuildGeneralTab(Size sz)
        {
            var p = MakeTabPanel(sz);
            p.AutoScroll = true;
            p.HorizontalScroll.Enabled = false;
            p.HorizontalScroll.Visible = false;
            p.HandleCreated += delegate { FreefallGfx.ApplyScrollbarTheme(p.Handle); };
            int cardW = sz.Width - SystemInformation.VerticalScrollBarWidth - 8;
            int y = 0;

            AddSectionLabel(p, "APPEARANCE", ref y);
            var appCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 76), CornerRadius = 10 };
            p.Controls.Add(appCard);

            AddFieldLabel(appCard, "Theme:", 14, 12);
            _themeCombo = new DarkComboBox { Location = new Point(132, 8), Size = new Size(220, 26) };
            _themeCombo.AddItem("Dark");
            _themeCombo.AddItem("Light");
            _themeCombo.AddItem("Follow Windows");
            string curTheme = (_settings.ThemeMode ?? "dark").Trim().ToLowerInvariant();
            _themeCombo.SetSelectedIndexSilent(curTheme == "light" ? 1 : (curTheme == "system" ? 2 : 0));
            appCard.Controls.Add(_themeCombo);

            int ay = 39;
            _acrylicToggle = AddToggleRow(
                appCard,
                "Frosted glass (Acrylic)",
                "Subtle Windows 11 translucent backdrop with crisp high-contrast text.",
                _settings.AcrylicBackdrop,
                ref ay,
                null,
                34);
            y += 82;

            AddSectionLabel(p, "SCREEN SHARING SCOPE", ref y);
            var scopeCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 172), CornerRadius = 10 };
            p.Controls.Add(scopeCard);

            AddFieldLabel(scopeCard, "Share mode:", 14, 12);
            _captureModeCombo = new DarkComboBox { Location = new Point(132, 8), Size = new Size(220, 25) };
            _captureModeCombo.AddItem("Whole screen");
            _captureModeCombo.AddItem("Private mode: one app");
            _captureModeCombo.SetSelectedIndexSilent(_settings.CaptureMode == "app" ? 1 : 0);
            _captureModeCombo.SelectedIndexChanged += delegate { UpdatePrivateAppVisibility(); };
            scopeCard.Controls.Add(_captureModeCombo);

            _captureDisplayLabel = AddFieldLabel(scopeCard, "Capture display:", 14, 41);
            int fieldRightW = Math.Max(240, cardW - 146);
            _captureDisplayCombo = new DarkComboBox { Location = new Point(132, 37), Size = new Size(fieldRightW, 25) };
            PopulateCaptureDisplays(_captureDisplayCombo, _displayIds, _settings.CaptureDisplayId);
            scopeCard.Controls.Add(_captureDisplayCombo);

            int askY = 68;
            _askMonitorToggle = AddToggleRow(
                scopeCard,
                "Ask which monitor before each request",
                "Show a quick screen picker before sending when multiple monitors are connected.",
                _settings.AskMonitorBeforeCapture,
                ref askY,
                null,
                36);

            _privateAppLabel = AddFieldLabel(scopeCard, "App to share:", 14, 110);
            int appComboW = Math.Max(200, fieldRightW - 36);
            _privateAppCombo = new DarkComboBox { Location = new Point(132, 106), Size = new Size(appComboW, 25), PlaceholderText = "Pick an app..." };
            PopulateRunningApps(_privateAppCombo, _settings.PrivateApp);
            scopeCard.Controls.Add(_privateAppCombo);

            _refreshAppsBtn = new FreefallButton
            {
                Icon = FreefallIconGlyph.Refresh,
                IconSize = 13,
                Location = new Point(132 + appComboW + 6, 106),
                Size = new Size(30, 25),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink2,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f
            };
            _refreshAppsBtn.Click += delegate
            {
                string cur = _privateAppCombo.SelectedItem ?? _settings.PrivateApp;
                PopulateRunningApps(_privateAppCombo, cur);
            };
            scopeCard.Controls.Add(_refreshAppsBtn);

            var scopeNote = new Label
            {
                Text = "Private mode crops to that app's windows, blacks out everything else, and blocks off-target clicks.",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                UseMnemonic = false,
                Location = new Point(14, 137),
                Size = new Size(scopeCard.Width - 28, 30)
            };
            scopeCard.Controls.Add(scopeNote);
            UpdatePrivateAppVisibility();
            y += 178;

            AddSectionLabel(p, "DROP COMPANION & OVERLAY", ref y);
            var card2 = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 192), CornerRadius = 10 };
            p.Controls.Add(card2);

            int cy = 6;
            _showBuddyToggle = AddToggleRow(card2, "Show flying Updraft Drop companion on screen", "Renders the animated Canopy Drop cursor buddy across monitors.", _settings.ShowBuddy, ref cy, null, 33);
            _followCursorToggle = AddToggleRow(card2, "Follow my cursor when idle", "Drop smoothly glides beside your pointer when Updraft is idle.", _settings.FollowCursor, ref cy, null, 33);
            _showMiniHudToggle = AddToggleRow(card2, "Show floating Mini-HUD pill when minimized", "Compact always-on-top status & mic pill while Updraft is hidden in the tray.", _settings.ShowMiniHud, ref cy, null, 33);
            _shareInkToggle = AddToggleRow(card2, "Let AI see my Epic Pen drawings & highlights", "Composites your screen highlighter marks into frames sent when you ask.", _settings.ShareUserInk, ref cy, null, 33);
            Label visSubLabel;
            _letModelSeeToggle = AddToggleRow(
                card2,
                "Keep Updraft visible in screen sharing & remote desktop",
                "Recommended ON (prevents black taskbar previews & invisible windows on Splashtop/RDP/Zoom/Teams). Off hides from local capture.",
                _settings.LetModelSeeFreefall,
                ref cy,
                null,
                46,
                out visSubLabel);
            if (visSubLabel != null) visSubLabel.Height = 30;
            y += 198;

            AddSectionLabel(p, "WINDOWS INTEGRATION", ref y);
            var card3 = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 78), CornerRadius = 10 };
            p.Controls.Add(card3);

            int wy = 7;
            _initialAutoStartWindows = SecureConfig.IsAutoStartEnabled();
            _autoStartWindowsToggle = AddToggleRow(card3, "Start Updraft with Windows", "Launch Updraft automatically when you sign in to Windows.", _initialAutoStartWindows, ref wy, null, 35);

            var shortcutBtn = new FreefallButton
            {
                Text = "Create Desktop Shortcut",
                Location = new Point(14, wy + 2),
                Size = new Size(176, 27),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.3f)
            };
            shortcutBtn.Click += delegate { CreateDesktopShortcutNow(); };
            card3.Controls.Add(shortcutBtn);

            _shortcutStatusLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.1f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(200, wy + 8),
                Size = new Size(card3.Width - 214, 18)
            };
            card3.Controls.Add(_shortcutStatusLabel);

            return p;
        }

        private static void PopulateCaptureDisplays(DarkComboBox combo, List<int> idMap, int savedDisplayId)
        {
            combo.ClearItems();
            idMap.Clear();

            combo.AddItem("Auto (Smart \u2014 detects code & apps)");
            idMap.Add(0);

            combo.AddItem("All Monitors (Combined)");
            idMap.Add(-1);

            try
            {
                var displays = Win32.ListDisplaysWithApps();
                for (int i = 0; i < displays.Count; i++)
                {
                    var d = displays[i];
                    var parts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(d.PositionTag))
                    {
                        parts.Add(d.PositionTag.Trim());
                    }
                    if (d.IsMain)
                    {
                        parts.Add("Primary");
                    }
                    parts.Add(string.Format(CultureInfo.InvariantCulture, "{0}\u00D7{1}", d.Width, d.Height));
                    string label = string.Format(
                        CultureInfo.InvariantCulture,
                        "Monitor {0} ({1})",
                        d.Id,
                        string.Join(", ", parts.ToArray())
                    );
                    combo.AddItem(label);
                    idMap.Add(d.Id);
                }
            }
            catch { }

            int selected = 0;
            int found = idMap.IndexOf(savedDisplayId);
            if (found >= 0) selected = found;
            combo.SetSelectedIndexSilent(selected);
        }

        internal bool VerifyGeneralMultiMonTab(out string detail)
        {
            if (_captureDisplayCombo == null || _displayIds.Count < 2)
            {
                detail = "capture display combo missing Auto / All Monitors options";
                return false;
            }
            if (_displayIds[0] != 0 || _displayIds[1] != -1)
            {
                detail = "expected display IDs [0, -1] at top of Capture display combo";
                return false;
            }
            if (_askMonitorToggle == null)
            {
                detail = "AskMonitorBeforeCapture toggle missing";
                return false;
            }
            detail = "General multi-mon tab OK (" + _displayIds.Count + " display options)";
            return true;
        }

        private void CreateDesktopShortcutNow()
        {
            try
            {
                string iconPath = Path.Combine(SecureConfig.DataDir, "freefall.ico");
                bool icoSaved = DropIconFactory.SaveIcoFile(iconPath);
                bool ok = SecureConfig.CreateDesktopShortcut(Application.ExecutablePath, icoSaved ? iconPath : null);
                if (ok)
                {
                    _shortcutStatusLabel.ForeColor = FreefallTheme.Landed;
                    _shortcutStatusLabel.Text = "Desktop shortcut created.";
                }
                else
                {
                    _shortcutStatusLabel.ForeColor = FreefallTheme.Cutaway;
                    _shortcutStatusLabel.Text = "Could not create shortcut.";
                }
            }
            catch (Exception ex)
            {
                _shortcutStatusLabel.ForeColor = FreefallTheme.Cutaway;
                _shortcutStatusLabel.Text = "Error: " + ex.Message;
            }
        }

        private void UpdatePrivateAppVisibility()
        {
            bool isApp = _captureModeCombo != null && _captureModeCombo.SelectedIndex == 1;
            if (_captureDisplayLabel != null) _captureDisplayLabel.ForeColor = !isApp ? FreefallTheme.Ink2 : FreefallTheme.Ink3;
            if (_captureDisplayCombo != null) _captureDisplayCombo.Enabled = !isApp;
            if (_askMonitorToggle != null) _askMonitorToggle.Enabled = !isApp;
            if (_privateAppLabel != null) _privateAppLabel.ForeColor = isApp ? FreefallTheme.Ink2 : FreefallTheme.Ink3;
            if (_privateAppCombo != null) _privateAppCombo.Enabled = isApp;
            if (_refreshAppsBtn != null) _refreshAppsBtn.Enabled = isApp;
        }

        // --- Tab 1: Models & Links ---
        private Panel BuildModelsTab(Size sz)
        {
            var p = MakeTabPanel(sz);
            int y = 0;

            AddSectionLabel(p, "MODEL & BRAIN CONNECTION", ref y);
            var mCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(sz.Width - 6, 224), CornerRadius = 10 };
            p.Controls.Add(mCard);

            // Live brain status dot + Retry button (SettingsView.swift:148-165)
            string bText;
            Color bColor;
            ResolveBrainStatus(out bText, out bColor);

            var statusDot = new Panel { Location = new Point(12, 13), Size = new Size(8, 8), BackColor = FreefallTheme.SurfaceSunken };
            statusDot.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new SolidBrush(bColor)) e.Graphics.FillEllipse(br, 1f, 1f, 6f, 6f);
            };
            mCard.Controls.Add(statusDot);
            mCard.Controls.Add(new Label
            {
                Text = "Brain: " + bText,
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI Semibold", 8.0f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(24, 9)
            });

            var retryBtn = new FreefallButton
            {
                Text = "Retry",
                Icon = FreefallIconGlyph.Refresh,
                IconSize = 11,
                Location = new Point(mCard.Width - 80, 6),
                Size = new Size(68, 22),
                CornerRadius = 6,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 7.8f)
            };
            retryBtn.Click += delegate
            {
                var ev = RetryConnectionRequested;
                if (ev != null) ev();
            };
            mCard.Controls.Add(retryBtn);

            // CLI availability badges (Codex / Claude / Ollama) via BrainHost.DetectCliStatuses()
            CliStatusInfo cli = BrainHost.DetectCliStatuses();
            AddCliBadge(mCard, "Codex", cli.CodexSignedIn ? "Signed in" : "Not signed in", cli.CodexSignedIn, 152, 6, 108, _toolTip);
            AddCliBadge(mCard, "Claude", cli.ClaudeInstalled ? "CLI ready" : "Not found", cli.ClaudeInstalled, 265, 6, 86, _toolTip);
            AddCliBadge(mCard, "Ollama", cli.OllamaInstalled ? "Ready" : "Not found", cli.OllamaInstalled, 356, 6, 72, _toolTip);

            AddFieldLabel(mCard, "Preset:", 12, 39);
            _providerPresetCombo = new DarkComboBox { Location = new Point(122, 35), Size = new Size(216, 25) };
            for (int i = 0; i < ProviderPresets.Length; i++) _providerPresetCombo.AddItem(ProviderPresets[i][0]);
            SyncPresetFromSpec(_settings.Provider);
            _providerPresetCombo.SelectedIndexChanged += delegate
            {
                int idx = _providerPresetCombo.SelectedIndex;
                if (idx >= 0 && idx < ProviderPresets.Length) _providerBox.Text = ProviderPresets[idx][1];
            };
            mCard.Controls.Add(_providerPresetCombo);

            var autoLbl = new Label
            {
                Text = "Auto-start",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.0f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(358, 40)
            };
            _autoStartBrainToggle = new FreefallToggleSwitch { Location = new Point(458, 38), Checked = _settings.AutoStartBrain };
            mCard.Controls.Add(autoLbl);
            mCard.Controls.Add(_autoStartBrainToggle);

            AddFieldLabel(mCard, "Provider spec:", 12, 69);
            _providerBox = AddDarkField(mCard, 122, 65, 284, _settings.Provider, "e.g. chatgpt:, openai:gpt-4o-mini");

            _pingBtn = new FreefallButton
            {
                Text = "Test / Ping",
                Location = new Point(412, 65),
                Size = new Size(86, 25),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 7.9f)
            };
            _pingBtn.Click += delegate { RunProviderPingAsync(); };
            _toolTip.SetToolTip(_pingBtn, "Test provider connectivity and API key (never reveals secrets)");
            mCard.Controls.Add(_pingBtn);

            _pingStatusLabel = new Label
            {
                Text = "Click Test / Ping to verify provider connectivity.",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(122, 92),
                Size = new Size(376, 15)
            };
            mCard.Controls.Add(_pingStatusLabel);

            AddFieldLabel(mCard, "Pointer lane:", 12, 114);
            _pointerLaneCombo = new DarkComboBox { Location = new Point(122, 110), Size = new Size(236, 25) };
            _pointerLaneCombo.AddItem("Off (Default)");
            _pointerLaneCombo.AddItem("Dexter (Fast Private Pointer)");
            _pointerLaneCombo.SetSelectedIndexSilent(
                string.Equals(_settings.PointerLane, "dexter", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            mCard.Controls.Add(_pointerLaneCombo);

            mCard.Controls.Add(new Label
            {
                Text = "Optional fast grounding",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(366, 116)
            });

            AddFieldLabel(mCard, "Live provider:", 12, 144);
            _liveProviderBox = AddDarkField(mCard, 122, 140, 376, _settings.LiveProvider, "Default: " + DisclosureHelper.DefaultLiveProvider);

            AddFieldLabel(mCard, "Brain URL:", 12, 173);
            _brainUrlBox = AddDarkField(mCard, 122, 169, 376, _settings.BrainUrl, "Auto (ws://127.0.0.1:8765/v1/session)");

            mCard.Controls.Add(new Label
            {
                Text = "Turn Auto-start off or supply a remote wss:// URL to connect to an external brain.",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.6f),
                UseMnemonic = false,
                Location = new Point(12, 200),
                Size = new Size(mCard.Width - 24, 16)
            });
            y += 230;

            AddSectionLabel(p, "API KEYS (WINDOWS DPAPI ENCRYPTED)", ref y);
            var kCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(sz.Width - 6, 124), CornerRadius = 10 };
            p.Controls.Add(kCard);
            int ky = 8;
            foreach (string envName in SecureConfig.KnownKeyVars)
            {
                string keyName = envName;
                bool has = _keys.ContainsKey(keyName) && !string.IsNullOrWhiteSpace(_keys[keyName]);
                kCard.Controls.Add(new Label
                {
                    Text = keyName,
                    ForeColor = FreefallTheme.Ink2,
                    BackColor = FreefallTheme.SurfaceSunken,
                    Font = new Font("Consolas", 7.9f),
                    AutoSize = true,
                    UseMnemonic = false,
                    Location = new Point(12, ky + 5)
                });

                var tf = AddDarkField(kCard, 158, ky, 224, "", has ? "Saved — paste to replace" : "Paste key...");
                tf.UseSystemPasswordChar = true;
                tf.TextChanged += delegate
                {
                    if (!string.IsNullOrWhiteSpace(tf.Text))
                    {
                        _clearedKeys.Remove(keyName);
                    }
                };
                _keyBoxes[keyName] = tf;

                var badge = new Label
                {
                    Text = has ? "Saved" : "Not set",
                    ForeColor = has ? FreefallTheme.Landed : FreefallTheme.Ink3,
                    BackColor = FreefallTheme.SurfaceSunken,
                    Font = new Font("Segoe UI Semibold", 7.8f),
                    AutoSize = true,
                    UseMnemonic = false,
                    Location = new Point(390, ky + 5)
                };
                _keyBadges[keyName] = badge;
                kCard.Controls.Add(badge);

                var clearBtn = new FreefallButton
                {
                    Text = "Clear",
                    IsLinkStyle = true,
                    TextColor = FreefallTheme.Cutaway,
                    Location = new Point(450, ky + 2),
                    Size = new Size(44, 21),
                    Font = new Font("Segoe UI Semibold", 7.8f),
                    Visible = has
                };
                clearBtn.Click += delegate
                {
                    _clearedKeys.Add(keyName);
                    tf.Clear();
                    tf.PlaceholderText = "Cleared (will remove on Save)";
                    badge.Text = "Cleared";
                    badge.ForeColor = FreefallTheme.Hold;
                    clearBtn.Visible = false;
                };
                _keyClearBtns[keyName] = clearBtn;
                kCard.Controls.Add(clearBtn);
                ky += 28;
            }
            y += 130;

            AddSectionLabel(p, "LINK WITH CLAUDE CODE, CHATGPT (CODEX) & ANTIGRAVITY (MCP)", ref y);
            int bx = 0;
            AddMiniActionBtn(p, "Link All", bx, y, 74, FreefallTheme.Canopy, Color.White, delegate { RunLink("all"); });
            AddMiniActionBtn(p, "Claude", bx + 80, y, 70, FreefallTheme.SurfaceElevated, FreefallTheme.Ink, delegate { RunLink("claude"); });
            AddMiniActionBtn(p, "ChatGPT", bx + 156, y, 76, FreefallTheme.SurfaceElevated, FreefallTheme.Ink, delegate { RunLink("chatgpt"); });
            AddMiniActionBtn(p, "Antigravity", bx + 238, y, 88, FreefallTheme.SurfaceElevated, FreefallTheme.Ink, delegate { RunLink("antigravity"); });
            AddMiniActionBtn(p, "Status", bx + 332, y, 64, FreefallTheme.SurfaceElevated, FreefallTheme.Ink, delegate { RunLink("status"); });
            AddMiniActionBtn(p, "Unlink All", bx + 402, y, 84, FreefallTheme.CutawaySoft, FreefallTheme.Cutaway, delegate { RunLink("all --unlink"); });
            y += 30;

            _linkOutput = new DarkTextField
            {
                Location = new Point(0, y),
                Size = new Size(sz.Width - 6, Math.Max(68, sz.Height - y - 4)),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 7.9f),
                ForeColor = FreefallTheme.Ink2
            };
            _linkOutput.SetFieldFillColor(FreefallTheme.SurfaceSunken);
            p.Controls.Add(_linkOutput);

            return p;
        }

        private async void RunProviderPingAsync()
        {
            if (_pingBtn == null || !_pingBtn.Enabled || _providerBox == null) return;
            string spec = (_providerBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(spec))
            {
                _pingStatusLabel.ForeColor = FreefallTheme.Cutaway;
                _pingStatusLabel.Text = "Enter a provider spec first (e.g. chatgpt:, openai:gpt-4o-mini).";
                return;
            }

            var effectiveKeys = BuildEffectiveKeysSnapshot();
            _pingBtn.Enabled = false;
            _pingBtn.Text = "Testing...";
            _pingStatusLabel.ForeColor = FreefallTheme.Hold;
            _pingStatusLabel.Text = "Testing " + spec + "...";

            PingResult res = null;
            try
            {
                if (_brainHost != null)
                {
                    res = await _brainHost.PingProviderAsync(spec, effectiveKeys);
                }
                else
                {
                    using (var tempHost = new BrainHost())
                    {
                        res = await tempHost.PingProviderAsync(spec, effectiveKeys);
                    }
                }
            }
            catch (Exception ex)
            {
                res = new PingResult
                {
                    Ok = false,
                    Summary = BrainHost.RedactSecrets(ex.Message, effectiveKeys.Values),
                    ElapsedMs = 0
                };
            }

            if (IsDisposed) return;

            _pingBtn.Enabled = true;
            _pingBtn.Text = "Test / Ping";

            if (res != null && res.Ok)
            {
                string okText = "OK \u00B7 " + res.ElapsedMs + " ms";
                _pingStatusLabel.ForeColor = FreefallTheme.Landed;
                _pingStatusLabel.Text = okText;
                string tip = !string.IsNullOrWhiteSpace(res.Summary)
                    ? BrainHost.RedactSecrets(res.Summary, effectiveKeys.Values)
                    : okText;
                _toolTip.SetToolTip(_pingStatusLabel, tip);
            }
            else
            {
                string rawErr = (res != null && !string.IsNullOrWhiteSpace(res.Summary))
                    ? res.Summary.Trim()
                    : "Provider ping failed";
                string safeErr = BrainHost.RedactSecrets(rawErr, effectiveKeys.Values);
                _pingStatusLabel.ForeColor = FreefallTheme.Cutaway;
                _pingStatusLabel.Text = safeErr;
                _toolTip.SetToolTip(_pingStatusLabel, safeErr);
            }
        }

        private Dictionary<string, string> BuildEffectiveKeysSnapshot()
        {
            var eff = new Dictionary<string, string>(_keys, StringComparer.OrdinalIgnoreCase);
            foreach (string k in _clearedKeys)
            {
                eff.Remove(k);
            }
            foreach (var kv in _keyBoxes)
            {
                string val = (kv.Value.Text ?? "").Trim();
                if (!string.IsNullOrEmpty(val))
                {
                    if (val == "-") eff.Remove(kv.Key);
                    else eff[kv.Key] = val;
                }
            }
            return eff;
        }

        private void ResolveBrainStatus(out string text, out Color color)
        {
            string raw = (_brainStatusText ?? "").Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                string low = raw.ToLowerInvariant();
                if (low == "ready" || low == "listening" || low == "connected")
                {
                    text = "Connected";
                    color = FreefallTheme.Landed;
                    return;
                }
                if (low.Contains("start") || low.Contains("connect") || low.Contains("think") || low.Contains("work"))
                {
                    text = raw;
                    color = FreefallTheme.Hold;
                    return;
                }
                if (low.Contains("offline") || low.Contains("error") || low.Contains("unreachable"))
                {
                    text = "Not reachable";
                    color = FreefallTheme.Cutaway;
                    return;
                }
            }
            if (_brainHost != null && _brainHost.IsRunning)
            {
                text = "Running";
                color = FreefallTheme.Landed;
                return;
            }
            text = "Not connected";
            color = FreefallTheme.Ink3;
        }

        private static void AddCliBadge(Control parent, string name, string stateText, bool available, int x, int y, int w, ToolTip tip)
        {
            var pill = new RoundedPanel
            {
                Location = new Point(x, y),
                Size = new Size(w, 22),
                CornerRadius = 11,
                FillColor = available ? FreefallTheme.LandedSoft : FreefallTheme.SurfaceElevated,
                BorderColor = available ? Color.FromArgb(FreefallTheme.IsLight ? 140 : 115, FreefallTheme.Landed) : FreefallTheme.Hairline
            };
            var dot = new Panel
            {
                Location = new Point(7, 8),
                Size = new Size(6, 6),
                BackColor = pill.FillColor
            };
            dot.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new SolidBrush(available ? FreefallTheme.Landed : FreefallTheme.Ink3))
                    e.Graphics.FillEllipse(br, 0.5f, 0.5f, 5f, 5f);
            };
            var lbl = new Label
            {
                Text = name,
                ForeColor = available ? FreefallTheme.Landed : FreefallTheme.Ink3,
                BackColor = pill.FillColor,
                Font = new Font("Segoe UI Semibold", 7.4f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(16, 4),
                Size = new Size(w - 20, 15)
            };
            pill.Controls.Add(dot);
            pill.Controls.Add(lbl);
            parent.Controls.Add(pill);
            if (tip != null)
            {
                tip.SetToolTip(pill, name + ": " + stateText);
                tip.SetToolTip(lbl, name + ": " + stateText);
            }
        }

        private void SyncPresetFromSpec(string spec)
        {
            int found = -1;
            for (int i = 0; i < ProviderPresets.Length; i++)
            {
                if (string.Equals(ProviderPresets[i][1], spec, StringComparison.OrdinalIgnoreCase))
                {
                    found = i;
                    break;
                }
            }
            if (found >= 0) _providerPresetCombo.SetSelectedIndexSilent(found);
        }

        // --- Tab 2: Voice ---
        private Panel BuildVoiceTab(Size sz)
        {
            var p = MakeTabPanel(sz);
            p.AutoScroll = true;
            p.HorizontalScroll.Enabled = false;
            p.HorizontalScroll.Visible = false;
            p.HandleCreated += delegate { FreefallGfx.ApplyScrollbarTheme(p.Handle); };
            int cardW = sz.Width - 22;
            int y = 4;

            AddSectionLabel(p, "MICROPHONE & SPEECH RECOGNITION", ref y);
            var inCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 178), CornerRadius = 10 };
            p.Controls.Add(inCard);

            AddFieldLabel(inCard, "Voice input:", 14, 15);
            _sttModeCombo = new DarkComboBox { Location = new Point(108, 11), Size = new Size(182, 26) };
            _sttModeCombo.AddItem("Whisper / Cloud (Best)");
            _sttModeCombo.AddItem("Windows SAPI (Legacy)");
            _sttModeCombo.SetSelectedIndexSilent(_settings.SttMode == "local" ? 1 : 0);
            inCard.Controls.Add(_sttModeCombo);

            _sttHintLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(298, 16),
                Size = new Size(cardW - 312, 17)
            };
            inCard.Controls.Add(_sttHintLabel);

            AddFieldLabel(inCard, "STT model:", 14, 46);
            _brainSttCombo = new DarkComboBox { Location = new Point(108, 42), Size = new Size(cardW - 122, 26) };
            _brainSttSpecs.Clear();
            string curSpec = (_settings.BrainSttSpec ?? "").Trim();
            if (string.IsNullOrEmpty(curSpec)) curSpec = (_settings.SttMode == "local") ? "windows:sapi" : "whisper:base.en";
            int matchedStt = -1;
            for (int i = 0; i < SttPresets.Length; i++)
            {
                _brainSttCombo.AddItem(SttPresets[i][0]);
                _brainSttSpecs.Add(SttPresets[i][1]);
                if (string.Equals(SttPresets[i][1], curSpec, StringComparison.OrdinalIgnoreCase))
                {
                    matchedStt = i;
                }
            }
            if (matchedStt < 0)
            {
                _brainSttCombo.AddItem(curSpec);
                _brainSttSpecs.Add(curSpec);
                matchedStt = _brainSttSpecs.Count - 1;
            }
            int sapiIdx = FindSttSpecIndex("windows:sapi");
            if (_settings.SttMode == "local" && sapiIdx >= 0 && !string.Equals(curSpec, "windows:sapi", StringComparison.OrdinalIgnoreCase))
            {
                matchedStt = sapiIdx;
            }
            _brainSttCombo.SetSelectedIndexSilent(matchedStt);
            _brainSttCombo.SelectedIndexChanged += delegate
            {
                int idx = _brainSttCombo.SelectedIndex;
                if (idx >= 0 && idx < _brainSttSpecs.Count)
                {
                    bool isSapi = string.Equals(_brainSttSpecs[idx], "windows:sapi", StringComparison.OrdinalIgnoreCase);
                    _sttModeCombo.SetSelectedIndexSilent(isSapi ? 1 : 0);
                }
                UpdateSttHintLabel();
            };
            _sttModeCombo.SelectedIndexChanged += delegate
            {
                int legacyIdx = FindSttSpecIndex("windows:sapi");
                if (_sttModeCombo.SelectedIndex == 1 && legacyIdx >= 0)
                {
                    _brainSttCombo.SetSelectedIndexSilent(legacyIdx);
                }
                else if (_sttModeCombo.SelectedIndex == 0 && legacyIdx >= 0 && _brainSttCombo.SelectedIndex == legacyIdx)
                {
                    _brainSttCombo.SetSelectedIndexSilent(0);
                }
                UpdateSttHintLabel();
            };
            inCard.Controls.Add(_brainSttCombo);
            UpdateSttHintLabel();

            AddFieldLabel(inCard, "Microphone:", 14, 78);
            _micCombo = new DarkComboBox { Location = new Point(108, 74), Size = new Size(cardW - 266, 26) };
            _micCombo.AddItem("(System Default Microphone)");
            foreach (string m in VoiceEngine.ListMicrophones()) _micCombo.AddItem(m);
            int micIdx = string.IsNullOrEmpty(_settings.MicDevice) ? 0 : _micCombo.Items.IndexOf(_settings.MicDevice);
            _micCombo.SetSelectedIndexSilent(micIdx >= 0 ? micIdx : 0);
            inCard.Controls.Add(_micCombo);

            _testMicBtn = new FreefallButton
            {
                Text = "Test Mic & Voice",
                Icon = FreefallIconGlyph.Mic,
                IconSize = 12,
                Location = new Point(cardW - 150, 74),
                Size = new Size(136, 26),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.0f)
            };
            _testMicBtn.Click += delegate { RunMicTestAsync(); };
            _toolTip.SetToolTip(_testMicBtn, "Record a 2.5 s sample to test microphone level and live speech transcription");
            inCard.Controls.Add(_testMicBtn);

            _micTestStatusLabel = new Label
            {
                Text = "Click Test Mic & Voice to check your mic level and live transcription (2.5 s sample).",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(14, 106),
                Size = new Size(cardW - 28, 30)
            };
            inCard.Controls.Add(_micTestStatusLabel);

            inCard.Controls.Add(new Label
            {
                Text = "24 kHz mono PCM16, 40 ms continuous ring buffer with 240 ms pre-roll. Use headphones in Live mode to prevent echo.",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                UseMnemonic = false,
                Location = new Point(14, 140),
                Size = new Size(cardW - 28, 30)
            });
            y += 188;

            AddSectionLabel(p, "HANDS-FREE VOICE (VAD)", ref y);
            var vadCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 176), CornerRadius = 10 };
            p.Controls.Add(vadCard);

            int vy = 10;
            _handsFreeToggle = AddToggleRow(
                vadCard,
                "Hands-Free Voice (VAD)",
                "Speak without holding Ctrl+Space (toggle via Ctrl+Shift+M).",
                _settings.HandsFreeEnabled,
                ref vy,
                null,
                40);

            _wakeWordOnlyToggle = AddToggleRow(
                vadCard,
                "Require wake word ('Hey Updraft' / 'Hey Freefall') in Hands-Free",
                "Ignore speech until you say 'Hey Updraft' or 'Hey Freefall' (PTT always listens).",
                _settings.WakeWordOnly,
                ref vy,
                null,
                42);

            _followUpToggle = AddToggleRow(
                vadCard,
                "Follow-up listening (4s after answer)",
                "Stay open 4s after each reply so you can ask a follow-up hands-free.",
                _settings.FollowUpListenSec > 0,
                ref vy,
                null,
                42,
                out _followUpSubLabel);

            AddFieldLabel(vadCard, "VAD Sensitivity:", 14, vy + 5);
            vadCard.Controls.Add(new Label
            {
                Text = "Quiet",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(118, vy + 6)
            });

            _vadSensSlider = new FreefallSlider
            {
                Location = new Point(156, vy + 2),
                Size = new Size(192, 24),
                Minimum = 1,
                Maximum = 10,
                Step = 1,
                Value = Math.Max(1, Math.Min(10, _settings.VadSensitivity))
            };
            vadCard.Controls.Add(_vadSensSlider);

            vadCard.Controls.Add(new Label
            {
                Text = "Sensitive",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(352, vy + 6)
            });

            _vadSensLabel = new Label
            {
                Text = _vadSensSlider.Value.ToString(CultureInfo.InvariantCulture) + " / 10",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Consolas", 8.1f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(416, vy + 6)
            };
            _vadSensSlider.ValueChanged += delegate
            {
                _vadSensLabel.Text = _vadSensSlider.Value.ToString(CultureInfo.InvariantCulture) + " / 10";
            };
            vadCard.Controls.Add(_vadSensLabel);
            y += 186;

            AddSectionLabel(p, "VOICE MACROS", ref y);
            var macroCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 196), CornerRadius = 10 };
            p.Controls.Add(macroCard);

            _editingMacros = MacroStore.Load();
            _macrosDirty = false;
            _selectedMacroIdx = _editingMacros.Count > 0 ? 0 : -1;

            var listBorder = new RoundedPanel
            {
                Location = new Point(12, 10),
                Size = new Size(cardW - 24, 96),
                CornerRadius = 7,
                FillColor = FreefallTheme.Surface,
                BorderColor = FreefallTheme.Hairline
            };
            _macroListHost = new Panel
            {
                Location = new Point(2, 2),
                Size = new Size(listBorder.Width - 4, listBorder.Height - 4),
                BackColor = FreefallTheme.Surface,
                AutoScroll = true
            };
            _macroListHost.HandleCreated += delegate { FreefallGfx.ApplyScrollbarTheme(_macroListHost.Handle); };
            listBorder.Controls.Add(_macroListHost);
            macroCard.Controls.Add(listBorder);

            _macroTriggerBox = AddDarkField(macroCard, 12, 114, 156, "", "Trigger phrase...");
            _macroAppBox = AddDarkField(macroCard, 174, 114, 164, "", "App (optional)");

            _macroModeCombo = new DarkComboBox { Location = new Point(344, 114), Size = new Size(cardW - 356, 25) };
            _macroModeCombo.AddItem("(Keep mode)");
            _macroModeCombo.AddItem("auto");
            _macroModeCombo.AddItem("guide");
            _macroModeCombo.AddItem("drive");
            _macroModeCombo.AddItem("background");
            _macroModeCombo.AddItem("dry-run");
            _macroModeCombo.SetSelectedIndexSilent(0);
            macroCard.Controls.Add(_macroModeCombo);

            _macroPromptBox = AddDarkField(macroCard, 12, 145, cardW - 174, "", "Expanded prompt to send when triggered...");

            _macroAddBtn = new FreefallButton
            {
                Text = "Add",
                Location = new Point(cardW - 156, 145),
                Size = new Size(68, 25),
                CornerRadius = 7,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.0f)
            };
            _macroAddBtn.Click += delegate { AddMacroFromInputs(); };
            macroCard.Controls.Add(_macroAddBtn);

            _macroRemoveBtn = new FreefallButton
            {
                Text = "Remove",
                Location = new Point(cardW - 82, 145),
                Size = new Size(70, 25),
                CornerRadius = 7,
                FillColor = FreefallTheme.CutawaySoft,
                TextColor = FreefallTheme.Cutaway,
                BorderColor = Color.FromArgb(110, FreefallTheme.Cutaway),
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.0f)
            };
            _macroRemoveBtn.Click += delegate { RemoveSelectedMacro(); };
            macroCard.Controls.Add(_macroRemoveBtn);

            macroCard.Controls.Add(new Label
            {
                Text = "Say or type a trigger (or launch from \u26A1 Ctrl+K) to expand its prompt and switch mode.",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.6f),
                UseMnemonic = false,
                Location = new Point(12, 174),
                Size = new Size(cardW - 24, 16)
            });

            RebuildMacroListUi();
            y += 206;

            AddSectionLabel(p, "SPOKEN REPLIES (TTS) & SOUND CUES", ref y);
            int outRightEdge = cardW - 14;
            var outCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 376), CornerRadius = 10 };
            _voiceOutCard = outCard;
            p.Controls.Add(outCard);

            int oy = 12;
            _ttsToggle = AddToggleRow(outCard, "Speak Updraft replies aloud", "Press Esc or Ctrl+Space at any time to interrupt speech immediately.", _settings.TtsEnabled, ref oy);
            _ttsToggle.CheckedChanged += delegate
            {
                _hasCustomTestResult = false;
                UpdateVoiceControlsState();
            };

            AddFieldLabel(outCard, "Voice engine:", 14, oy + 5);
            _selectedNeuralVoiceId = NeuralTts.NormalizeVoiceId(_settings.NeuralVoiceId);
            _ttsEngineCombo = new DarkComboBox { Location = new Point(114, oy + 1), Size = new Size(outRightEdge - 114, 26) };
            _ttsEngineCombo.AddItem("Updraft Neural (Free \u00B7 No Key)");
            _ttsEngineCombo.AddItem("ElevenLabs (API Key)");
            _ttsEngineCombo.AddItem("Windows (Offline SAPI)");
            _ttsEngineCombo.AddItem("OpenAI (gpt-4o-mini-tts)");
            _ttsEngineCombo.SetSelectedIndexSilent(TtsEngineKeyToIndex(_settings.VoiceEngine));
            _ttsEngineCombo.SelectedIndexChanged += delegate
            {
                _hasCustomTestResult = false;
                string eng = GetSelectedTtsEngineKey();
                if (eng == "neural")
                {
                    PopulateVoicesForSelectedEngine(_selectedNeuralVoiceId);
                }
                else if (eng != "elevenlabs")
                {
                    PopulateVoicesForSelectedEngine(_settings.VoiceName);
                }
                UpdateVoiceControlsState();
            };
            outCard.Controls.Add(_ttsEngineCombo);
            oy += 34;

            AddFieldLabel(outCard, "Voice:", 14, oy + 5);
            _voiceNameCombo = new DarkComboBox { Location = new Point(114, oy + 1), Size = new Size(outRightEdge - 114, 26) };
            _voiceNameCombo.SelectedIndexChanged += delegate
            {
                if (GetSelectedTtsEngineKey() == "neural")
                {
                    int idx = _voiceNameCombo.SelectedIndex;
                    if (idx >= 0 && idx < NeuralTts.BuiltInVoices.Length)
                    {
                        _selectedNeuralVoiceId = NeuralTts.BuiltInVoices[idx].VoiceId;
                    }
                }
            };
            PopulateVoicesForSelectedEngine(GetSelectedTtsEngineKey() == "neural" ? _selectedNeuralVoiceId : _settings.VoiceName);
            outCard.Controls.Add(_voiceNameCombo);

            const int fetchBtnW = 96;
            _elVoiceCombo = new DarkComboBox { Location = new Point(114, oy + 1), Size = new Size(outRightEdge - 114 - fetchBtnW - 6, 26) };
            _elVoiceCombo.SelectedIndexChanged += delegate
            {
                if (_syncingElVoice) return;
                int idx = _elVoiceCombo.SelectedIndex;
                if (idx >= 0 && idx < _elVoices.Count && _elVoiceIdBox != null)
                {
                    _syncingElVoice = true;
                    try { _elVoiceIdBox.Text = _elVoices[idx].VoiceId; }
                    finally { _syncingElVoice = false; }
                }
            };
            outCard.Controls.Add(_elVoiceCombo);

            _elFetchVoicesBtn = new FreefallButton
            {
                Text = "Fetch Voices",
                Location = new Point(outRightEdge - fetchBtnW, oy + 1),
                Size = new Size(fetchBtnW, 26),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 7.9f)
            };
            _elFetchVoicesBtn.Click += delegate { FetchElevenLabsVoicesAsync(); };
            _toolTip.SetToolTip(_elFetchVoicesBtn, "Load custom, cloned, and premade voices from your ElevenLabs account");
            outCard.Controls.Add(_elFetchVoicesBtn);
            oy += 34;

            // Owner-drawn FreefallSlider with Slow / Fast labels (SettingsView.swift:296-303)
            AddFieldLabel(outCard, "Speech rate:", 14, oy + 5);
            outCard.Controls.Add(new Label
            {
                Text = "Slow",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(114, oy + 6)
            });

            _voiceRateSlider = new FreefallSlider
            {
                Location = new Point(146, oy + 2),
                Size = new Size(144, 24),
                Minimum = -10,
                Maximum = 10,
                Step = 1,
                Value = Math.Max(-10, Math.Min(10, _settings.VoiceRate))
            };
            outCard.Controls.Add(_voiceRateSlider);

            outCard.Controls.Add(new Label
            {
                Text = "Fast",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(294, oy + 6)
            });

            _voiceRateLabel = new Label
            {
                Text = FormatRateLabel(_voiceRateSlider.Value),
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Consolas", 8.2f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(326, oy + 6)
            };
            _voiceRateSlider.ValueChanged += delegate { _voiceRateLabel.Text = FormatRateLabel(_voiceRateSlider.Value); };
            outCard.Controls.Add(_voiceRateLabel);

            const int testVoiceW = 100;
            _testVoiceBtn = new FreefallButton
            {
                Text = "Test Voice",
                Icon = FreefallIconGlyph.Speaker,
                IconSize = 12,
                Location = new Point(outRightEdge - testVoiceW, oy + 1),
                Size = new Size(testVoiceW, 26),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.0f)
            };
            _testVoiceBtn.Click += delegate { TestVoiceNowAsync(); };
            _toolTip.SetToolTip(_testVoiceBtn, "Play a live spoken sample using your current voice settings");
            outCard.Controls.Add(_testVoiceBtn);
            oy += 34;

            _voiceEngineNoteLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(14, oy),
                Size = new Size(cardW - 28, 30)
            };
            outCard.Controls.Add(_voiceEngineNoteLabel);
            oy += 34;

            int voicePackCount = VoiceEngine.BuiltInVoicePackCount;
            if (voicePackCount > 0)
            {
                _voicePackBadgeLabel = new Label
                {
                    Text = "\u2713 Built-in natural voice pack ready (" + voicePackCount.ToString(CultureInfo.InvariantCulture) + " offline phrases \u00B7 no API key needed)",
                    ForeColor = FreefallTheme.Landed,
                    BackColor = FreefallTheme.SurfaceSunken,
                    Font = new Font("Segoe UI Semibold", 7.6f),
                    AutoSize = false,
                    AutoEllipsis = true,
                    UseMnemonic = false,
                    Location = new Point(14, oy),
                    Size = new Size(cardW - 28, 17)
                };
                outCard.Controls.Add(_voicePackBadgeLabel);
                oy += 22;
            }

            _kokoroInstallBtn = new FreefallButton
            {
                Text = "Install Offline Neural Voice (~88 MB)",
                Location = new Point(14, oy),
                Size = new Size(252, 26),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 7.8f)
            };
            _kokoroInstallBtn.Click += delegate { InstallKokoroFromSettingsAsync(); };
            _toolTip.SetToolTip(_kokoroInstallBtn, "Download local Kokoro ONNX neural voice (~88 MB) for 100% offline human-quality speech");
            outCard.Controls.Add(_kokoroInstallBtn);

            _kokoroStatusLabel = new Label
            {
                Text = "Optional 100% offline neural TTS",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(272, oy + 5),
                Size = new Size(Math.Max(80, outRightEdge - 272), 16)
            };
            outCard.Controls.Add(_kokoroStatusLabel);
            oy += 34;

            outCard.Controls.Add(new Panel
            {
                Location = new Point(14, oy),
                Size = new Size(cardW - 28, 1),
                BackColor = FreefallTheme.Hairline
            });
            oy += 9;

            var elHeaderLbl = new Label
            {
                Text = "ELEVENLABS NATURAL AI",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI Semibold", 7.4f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(14, oy)
            };
            outCard.Controls.Add(elHeaderLbl);

            _elGetKeyLink = new FreefallButton
            {
                Text = "Get API key \u2197",
                IsLinkStyle = true,
                TextColor = FreefallTheme.Sky,
                Location = new Point(156, oy - 3),
                Size = new Size(92, 20),
                Font = new Font("Segoe UI Semibold", 7.6f)
            };
            _elGetKeyLink.Click += delegate
            {
                try
                {
                    Process.Start(new ProcessStartInfo("https://elevenlabs.io/app/settings/api-keys") { UseShellExecute = true });
                }
                catch { }
            };
            _toolTip.SetToolTip(_elGetKeyLink, "Open ElevenLabs API keys page in your browser");
            outCard.Controls.Add(_elGetKeyLink);

            _elKeyStatusLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI Semibold", 7.6f),
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                Location = new Point(252, oy - 1),
                Size = new Size(outRightEdge - 252, 16)
            };
            outCard.Controls.Add(_elKeyStatusLabel);
            oy += 20;

            _elApiKeyLabel = AddFieldLabel(outCard, "API key:", 14, oy + 4);
            const int clearKeyW = 44;
            const int showKeyW = 50;
            _elClearKeyBtn = new FreefallButton
            {
                Text = "Clear",
                IsLinkStyle = true,
                TextColor = FreefallTheme.Cutaway,
                Location = new Point(outRightEdge - clearKeyW, oy + 2),
                Size = new Size(clearKeyW, 21),
                Font = new Font("Segoe UI Semibold", 7.8f),
                Visible = false
            };
            _elClearKeyBtn.Click += delegate
            {
                _clearedKeys.Add("ELEVENLABS_API_KEY");
                _elApiKeyBox.Clear();
                _hasCustomTestResult = false;
                UpdateVoiceControlsState();
            };
            outCard.Controls.Add(_elClearKeyBtn);

            _elShowKeyBtn = new FreefallButton
            {
                Text = "Show",
                Location = new Point(outRightEdge - clearKeyW - 6 - showKeyW, oy),
                Size = new Size(showKeyW, 25),
                CornerRadius = 6,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink2,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 7.6f)
            };
            _elShowKeyBtn.Click += delegate
            {
                _elKeyRevealed = !_elKeyRevealed;
                _elApiKeyBox.UseSystemPasswordChar = !_elKeyRevealed;
                _elShowKeyBtn.Text = _elKeyRevealed ? "Hide" : "Show";
            };
            outCard.Controls.Add(_elShowKeyBtn);

            _elApiKeyBox = AddDarkField(outCard, 114, oy, _elShowKeyBtn.Left - 6 - 114, "", "Paste ElevenLabs API key...");
            _elApiKeyBox.UseSystemPasswordChar = true;
            _elApiKeyBox.TextChanged += delegate
            {
                string typed = (_elApiKeyBox.Text ?? "").Trim();
                if (!string.IsNullOrEmpty(typed) && typed != "-")
                {
                    _clearedKeys.Remove("ELEVENLABS_API_KEY");
                    if (_ttsEngineCombo != null && GetSelectedTtsEngineKey() != "elevenlabs")
                    {
                        _ttsEngineCombo.SetSelectedIndexSilent(TtsEngineKeyToIndex("elevenlabs"));
                    }
                }
                _hasCustomTestResult = false;
                UpdateVoiceControlsState();
            };
            oy += 32;

            _elModelLabel = AddFieldLabel(outCard, "Model:", 14, oy + 5);
            _elModelCombo = new DarkComboBox { Location = new Point(114, oy + 1), Size = new Size(outRightEdge - 114, 26) };
            string savedModelId = ElevenLabsTts.NormalizeModelId(_settings.ElevenLabsModelId);
            int matchedModel = 0;
            for (int i = 0; i < ElevenLabsTts.BuiltInModels.Length; i++)
            {
                _elModelCombo.AddItem(ElevenLabsTts.BuiltInModels[i].DisplayLabel);
                if (string.Equals(ElevenLabsTts.BuiltInModels[i].ModelId, savedModelId, StringComparison.OrdinalIgnoreCase))
                {
                    matchedModel = i;
                }
            }
            _elModelCombo.SetSelectedIndexSilent(matchedModel);
            outCard.Controls.Add(_elModelCombo);
            oy += 34;

            _elVoiceIdLabel = AddFieldLabel(outCard, "Voice ID:", 14, oy + 4);
            string savedElVoiceId = ElevenLabsTts.NormalizeVoiceId(_settings.ElevenLabsVoiceId);
            _elVoiceIdBox = AddDarkField(outCard, 114, oy, 206, savedElVoiceId, "Voice ID (or pick above)");
            _elVoiceIdBox.TextChanged += delegate
            {
                if (_syncingElVoice) return;
                SyncElevenLabsVoiceComboFromId(_elVoiceIdBox.Text);
            };

            _elFetchStatusLabel = new Label
            {
                Text = "Pick above or paste custom ID",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(326, oy + 5),
                Size = new Size(outRightEdge - 326, 16)
            };
            outCard.Controls.Add(_elFetchStatusLabel);
            oy += 34;

            PopulateElevenLabsVoices(ElevenLabsTts.BuiltInVoices, savedElVoiceId, _settings.ElevenLabsVoiceName);

            outCard.Controls.Add(new Panel
            {
                Location = new Point(14, oy),
                Size = new Size(cardW - 28, 1),
                BackColor = FreefallTheme.Hairline
            });
            oy += 10;

            _soundCuesToggle = AddToggleRow(outCard, "Subtle sound cues", "Gentle chimes for push-to-talk, Guide steps, completion, and errors.", _settings.SoundCuesEnabled, ref oy);
            outCard.Size = new Size(cardW, oy + 8);
            y += outCard.Height + 8;

            p.Controls.Add(new Panel { Location = new Point(0, y), Size = new Size(10, 10), BackColor = FreefallTheme.Surface });

            UpdateVoiceControlsState();
            return p;
        }

        private int FindSttSpecIndex(string spec)
        {
            for (int i = 0; i < _brainSttSpecs.Count; i++)
            {
                if (string.Equals(_brainSttSpecs[i], spec, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private string GetSelectedSttSpec()
        {
            int idx = _brainSttCombo != null ? _brainSttCombo.SelectedIndex : 0;
            if (idx >= 0 && idx < _brainSttSpecs.Count && !string.IsNullOrWhiteSpace(_brainSttSpecs[idx]))
            {
                return _brainSttSpecs[idx];
            }
            return "whisper:base.en";
        }

        private void UpdateSttHintLabel()
        {
            if (_sttHintLabel == null) return;
            string spec = GetSelectedSttSpec();
            if (string.Equals(spec, "windows:sapi", StringComparison.OrdinalIgnoreCase))
            {
                _sttHintLabel.ForeColor = FreefallTheme.Ink3;
                _sttHintLabel.Text = "Offline Windows SAPI (legacy)";
            }
            else if (spec.StartsWith("openai:", StringComparison.OrdinalIgnoreCase))
            {
                if (HasEffectiveOpenAiKey())
                {
                    _sttHintLabel.ForeColor = FreefallTheme.Landed;
                    _sttHintLabel.Text = "Cloud STT \u00B7 OpenAI key ready";
                }
                else
                {
                    _sttHintLabel.ForeColor = FreefallTheme.Hold;
                    _sttHintLabel.Text = "Needs OpenAI key in Models tab";
                }
            }
            else
            {
                _sttHintLabel.ForeColor = FreefallTheme.Ink3;
                _sttHintLabel.Text = "Local Whisper on CPU (private)";
            }
        }

        internal bool VerifyVoiceTab(out string detail)
        {
            if (_brainSttSpecs.Count < 6 || _brainSttCombo == null || _brainSttCombo.Items.Count < 6)
            {
                detail = "expected at least 6 STT options, found " + _brainSttSpecs.Count;
                return false;
            }
            string[] expectedSpecs = new[]
            {
                "whisper:base.en",
                "whisper:distil-small.en",
                "whisper:tiny.en",
                "whisper:small.en",
                "openai:gpt-4o-mini-transcribe",
                "windows:sapi"
            };
            for (int i = 0; i < expectedSpecs.Length; i++)
            {
                if (FindSttSpecIndex(expectedSpecs[i]) < 0)
                {
                    detail = "missing STT preset: " + expectedSpecs[i];
                    return false;
                }
            }
            if (_testMicBtn == null || _testMicBtn.Text != "Test Mic & Voice")
            {
                detail = "Test Mic & Voice button missing or mislabeled";
                return false;
            }
            if (_followUpToggle == null || _followUpSubLabel == null)
            {
                detail = "Follow-up listening toggle missing";
                return false;
            }
            Size subSize = TextRenderer.MeasureText(_followUpSubLabel.Text ?? "", _followUpSubLabel.Font);
            if (subSize.Width > _followUpSubLabel.Width)
            {
                detail = "Follow-up subtitle clipped (" + subSize.Width + "px > " + _followUpSubLabel.Width + "px)";
                return false;
            }
            if (_ttsEngineCombo == null || _ttsEngineCombo.Items.Count < 4 ||
                _ttsEngineCombo.Items[0].IndexOf("Neural", StringComparison.OrdinalIgnoreCase) < 0)
            {
                detail = "TTS Engine combo missing Updraft Neural (Free) first option";
                return false;
            }
            if (GetSelectedTtsEngineKey() == "neural" &&
                (_voiceNameCombo == null || _voiceNameCombo.Items.Count != NeuralTts.BuiltInVoices.Length ||
                 _voiceNameCombo.Items[0].IndexOf("Ava", StringComparison.OrdinalIgnoreCase) < 0))
            {
                detail = "Neural voice dropdown did not populate 5 curated Microsoft Neural voices";
                return false;
            }
            if (_elApiKeyBox == null || !_elApiKeyBox.UseSystemPasswordChar || _elVoiceCombo == null || _elVoiceCombo.Items.Count < 8 ||
                _elModelCombo == null || _elModelCombo.Items.Count < 3 || _elFetchVoicesBtn == null || _elVoiceIdBox == null ||
                _elGetKeyLink == null || _elKeyStatusLabel == null || _elGetKeyLink.Right >= _elKeyStatusLabel.Left)
            {
                detail = "ElevenLabs controls missing or misconfigured";
                return false;
            }
            if (_voiceOutCard != null)
            {
                foreach (Control child in _voiceOutCard.Controls)
                {
                    if (child.Right > _voiceOutCard.Width)
                    {
                        detail = "Voice output control overflows card width (" + child.Right + " > " + _voiceOutCard.Width + ")";
                        return false;
                    }
                }
            }
            if (VoiceEngine.BuiltInVoicePackCount > 0 && (_voicePackBadgeLabel == null || string.IsNullOrWhiteSpace(_voicePackBadgeLabel.Text)))
            {
                detail = "Built-in voice pack badge missing in Voice Output card";
                return false;
            }
            if (_kokoroInstallBtn == null || _kokoroStatusLabel == null ||
                _kokoroInstallBtn.Right >= _kokoroStatusLabel.Left ||
                _kokoroStatusLabel.Right > _voiceOutCard.Width)
            {
                detail = "Offline Kokoro Neural Voice installer controls missing or overflowing card width";
                return false;
            }
            if (_tabPages.Count > 2 && _tabPages[2].HorizontalScroll.Visible)
            {
                detail = "Voice tab unexpectedly shows a horizontal scrollbar";
                return false;
            }
            string elDetail;
            if (!ElevenLabsTts.SelfTest(out elDetail))
            {
                detail = "ElevenLabsTts self-test failed: " + elDetail;
                return false;
            }
            detail = "Voice tab OK (6 STT presets, Offline Kokoro installer, ElevenLabs TTS, Test Mic & Voice, Follow-up toggle)";
            return true;
        }

        private async void RefreshKokoroStatusAsync()
        {
            if (_kokoroInstallBtn == null || _kokoroInstalling || IsDisposed) return;
            try
            {
                KokoroStatusResult res;
                if (_brainHost != null)
                {
                    res = await _brainHost.CheckKokoroStatusAsync();
                }
                else
                {
                    using (var tempHost = new BrainHost())
                    {
                        res = await tempHost.CheckKokoroStatusAsync();
                    }
                }
                if (IsDisposed || _kokoroInstalling) return;
                ApplyKokoroStatusUi(res != null && res.Installed, res != null ? res.Error : null);
            }
            catch { }
        }

        private void ApplyKokoroStatusUi(bool installed, string note)
        {
            _kokoroInstalled = installed;
            if (_kokoroInstallBtn == null || _kokoroInstallBtn.IsDisposed) return;
            if (installed)
            {
                _kokoroInstallBtn.Text = "\u2713 Offline Kokoro Neural Ready";
                _kokoroInstallBtn.FillColor = FreefallTheme.LandedSoft;
                _kokoroInstallBtn.TextColor = FreefallTheme.Landed;
                _kokoroInstallBtn.BorderColor = Color.FromArgb(FreefallTheme.IsLight ? 140 : 120, FreefallTheme.Landed);
                _kokoroInstallBtn.Enabled = true;
                if (_kokoroStatusLabel != null)
                {
                    _kokoroStatusLabel.ForeColor = FreefallTheme.Landed;
                    _kokoroStatusLabel.Text = "100% offline neural voice ready";
                }
            }
            else
            {
                _kokoroInstallBtn.Text = "Install Offline Neural Voice (~88 MB)";
                _kokoroInstallBtn.FillColor = FreefallTheme.SurfaceElevated;
                _kokoroInstallBtn.TextColor = FreefallTheme.Ink;
                _kokoroInstallBtn.BorderColor = FreefallTheme.Hairline;
                _kokoroInstallBtn.Enabled = true;
                if (_kokoroStatusLabel != null)
                {
                    _kokoroStatusLabel.ForeColor = string.IsNullOrWhiteSpace(note) ? FreefallTheme.Ink3 : FreefallTheme.Hold;
                    _kokoroStatusLabel.Text = string.IsNullOrWhiteSpace(note) ? "Optional 100% offline neural TTS" : note;
                }
            }
        }

        private async void InstallKokoroFromSettingsAsync()
        {
            if (_kokoroInstalling || _kokoroInstallBtn == null || IsDisposed) return;
            if (_kokoroInstalled)
            {
                if (_kokoroStatusLabel != null)
                {
                    _kokoroStatusLabel.ForeColor = FreefallTheme.Landed;
                    _kokoroStatusLabel.Text = "Offline Kokoro Neural is already installed";
                }
                return;
            }

            _kokoroInstalling = true;
            _kokoroInstallBtn.Enabled = false;
            _kokoroInstallBtn.Text = "Installing Offline Voice...";
            if (_kokoroStatusLabel != null)
            {
                _kokoroStatusLabel.ForeColor = FreefallTheme.Hold;
                _kokoroStatusLabel.Text = "Downloading Kokoro (~88 MB)...";
            }

            Action<string> progressCb = delegate(string line)
            {
                if (string.IsNullOrWhiteSpace(line) || IsDisposed) return;
                string clean = line.Trim();
                if (clean.Length > 48) clean = clean.Substring(0, 47) + "\u2026";
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (!IsDisposed && _kokoroStatusLabel != null)
                        {
                            _kokoroStatusLabel.ForeColor = FreefallTheme.Hold;
                            _kokoroStatusLabel.Text = clean;
                            _toolTip.SetToolTip(_kokoroStatusLabel, line.Trim());
                        }
                    }));
                }
                catch { }
            };

            KokoroInstallResult res = null;
            try
            {
                if (_brainHost != null)
                {
                    res = await _brainHost.InstallKokoroAsync(progressCb);
                }
                else
                {
                    using (var tempHost = new BrainHost())
                    {
                        res = await tempHost.InstallKokoroAsync(progressCb);
                    }
                }
            }
            catch (Exception ex)
            {
                res = new KokoroInstallResult { Ok = false, Installed = false, Error = ex.Message };
            }
            finally
            {
                _kokoroInstalling = false;
            }

            if (IsDisposed) return;
            if (res != null && res.Ok && res.Installed)
            {
                ApplyKokoroStatusUi(true, null);
                _toolTip.SetToolTip(_kokoroStatusLabel, string.IsNullOrWhiteSpace(res.Summary) ? "Offline Kokoro Neural Ready" : res.Summary);
            }
            else
            {
                string err = (res != null && !string.IsNullOrWhiteSpace(res.Error)) ? res.Error.Trim() : "Install failed — click to retry";
                ApplyKokoroStatusUi(false, err);
                if (_kokoroStatusLabel != null)
                {
                    _kokoroStatusLabel.ForeColor = FreefallTheme.Cutaway;
                    _toolTip.SetToolTip(_kokoroStatusLabel, err);
                }
            }
        }

        private async void RunMicTestAsync()
        {
            if (_testMicBtn == null || !_testMicBtn.Enabled) return;
            string micDev = (_micCombo != null && _micCombo.SelectedIndex > 0) ? (_micCombo.SelectedItem ?? "") : "";
            string selectedSttSpec = GetSelectedSttSpec();
            var effectiveKeys = BuildEffectiveKeysSnapshot();

            _testMicBtn.Enabled = false;
            _testMicBtn.Text = "Listening...";
            _micTestStatusLabel.ForeColor = FreefallTheme.Hold;
            _micTestStatusLabel.Text = "Speak for 2.5 s\u2026 testing microphone & " + selectedSttSpec + ".";

            byte[] pcm = null;
            int peak = 0;
            int chunks = 0;
            string recErr = null;

            try
            {
                await Task.Run(delegate
                {
                    string[] devices = MicRecorder.ListDevices();
                    if (devices == null || devices.Length == 0)
                    {
                        recErr = "No microphone detected on this PC.";
                        return;
                    }
                    try
                    {
                        using (var mic = new MicRecorder(micDev, true))
                        {
                            mic.OnChunk += delegate(byte[] chunk)
                            {
                                if (chunk != null && chunk.Length > 0)
                                {
                                    System.Threading.Interlocked.Increment(ref chunks);
                                }
                            };
                            var sw = Stopwatch.StartNew();
                            while (sw.ElapsedMilliseconds < 2500)
                            {
                                int remaining = 2500 - (int)sw.ElapsedMilliseconds;
                                if (remaining <= 0) break;
                                System.Threading.Thread.Sleep(Math.Min(40, remaining));
                            }
                            pcm = mic.StopAndGetPcm();
                            peak = mic.MaxPeak;
                        }
                    }
                    catch (Exception ex)
                    {
                        recErr = "Could not open microphone: " + ex.Message;
                    }
                });
            }
            catch (Exception ex)
            {
                recErr = "Mic test error: " + ex.Message;
            }

            if (IsDisposed) return;

            if (!string.IsNullOrEmpty(recErr))
            {
                _testMicBtn.Enabled = true;
                _testMicBtn.Text = "Test Mic & Voice";
                _micTestStatusLabel.ForeColor = FreefallTheme.Cutaway;
                _micTestStatusLabel.Text = recErr;
                _toolTip.SetToolTip(_micTestStatusLabel, recErr);
                return;
            }

            int seenChunks = System.Threading.Volatile.Read(ref chunks);
            if (seenChunks == 0 || pcm == null || pcm.Length < MicRecorder.SampleRate / 4)
            {
                _testMicBtn.Enabled = true;
                _testMicBtn.Text = "Test Mic & Voice";
                string msg = "No audio frames arrived \u2014 check Windows microphone privacy permissions.";
                _micTestStatusLabel.ForeColor = FreefallTheme.Hold;
                _micTestStatusLabel.Text = msg;
                _toolTip.SetToolTip(_micTestStatusLabel, msg);
                return;
            }

            if (peak < 120)
            {
                _testMicBtn.Enabled = true;
                _testMicBtn.Text = "Test Mic & Voice";
                string msg = "Quiet / no signal \u00B7 peak " + peak.ToString(CultureInfo.InvariantCulture) + " \u2014 check if mic is muted or pick another device.";
                _micTestStatusLabel.ForeColor = FreefallTheme.Hold;
                _micTestStatusLabel.Text = msg;
                _toolTip.SetToolTip(_micTestStatusLabel, msg);
                return;
            }

            _testMicBtn.Text = "Transcribing...";
            _micTestStatusLabel.ForeColor = FreefallTheme.Hold;
            _micTestStatusLabel.Text = "Mic peak " + peak.ToString(CultureInfo.InvariantCulture) + " \u00B7 transcribing with " + selectedSttSpec + "\u2026";

            SttTestResult sttRes = null;
            if (string.Equals(selectedSttSpec, "windows:sapi", StringComparison.OrdinalIgnoreCase))
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    string heard = await VoiceEngine.TranscribeOfflineAsync(pcm, MicRecorder.SampleRate);
                    sw.Stop();
                    sttRes = new SttTestResult
                    {
                        Ok = true,
                        Text = heard ?? "",
                        ElapsedMs = (int)sw.ElapsedMilliseconds,
                        Model = "windows:sapi",
                        Error = ""
                    };
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    sttRes = new SttTestResult
                    {
                        Ok = false,
                        Text = "",
                        ElapsedMs = (int)sw.ElapsedMilliseconds,
                        Model = "windows:sapi",
                        Error = ex.Message
                    };
                }
            }
            else
            {
                string tempWav = Path.Combine(Path.GetTempPath(), "freefall-stttest-" + Guid.NewGuid().ToString("N") + ".wav");
                try
                {
                    using (var wavStream = VoiceEngine.BuildWavStream(pcm, MicRecorder.SampleRate))
                    {
                        File.WriteAllBytes(tempWav, wavStream.ToArray());
                    }
                    if (_brainHost != null)
                    {
                        sttRes = await _brainHost.RunSttTestAsync(tempWav, selectedSttSpec, effectiveKeys);
                    }
                    else
                    {
                        using (var tempHost = new BrainHost())
                        {
                            sttRes = await tempHost.RunSttTestAsync(tempWav, selectedSttSpec, effectiveKeys);
                        }
                    }
                }
                catch (Exception ex)
                {
                    sttRes = new SttTestResult
                    {
                        Ok = false,
                        Text = "",
                        ElapsedMs = 0,
                        Model = selectedSttSpec,
                        Error = BrainHost.RedactSecrets(ex.Message, effectiveKeys.Values)
                    };
                }
                finally
                {
                    try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
                }
            }

            if (IsDisposed) return;

            _testMicBtn.Enabled = true;
            _testMicBtn.Text = "Test Mic & Voice";

            if (sttRes != null && sttRes.Ok)
            {
                string heard = (sttRes.Text ?? "").Trim();
                if (!string.IsNullOrEmpty(heard))
                {
                    string msg = "OK \u00B7 peak " + peak.ToString(CultureInfo.InvariantCulture) + " \u00B7 " +
                                 sttRes.ElapsedMs.ToString(CultureInfo.InvariantCulture) + "ms: \"" + heard + "\"";
                    _micTestStatusLabel.ForeColor = FreefallTheme.Landed;
                    _micTestStatusLabel.Text = msg;
                    _toolTip.SetToolTip(_micTestStatusLabel, msg);
                }
                else
                {
                    string msg = "Mic OK \u00B7 peak " + peak.ToString(CultureInfo.InvariantCulture) + " \u00B7 " +
                                 sttRes.ElapsedMs.ToString(CultureInfo.InvariantCulture) + "ms \u2014 no words heard (speak clearly).";
                    _micTestStatusLabel.ForeColor = FreefallTheme.Hold;
                    _micTestStatusLabel.Text = msg;
                    _toolTip.SetToolTip(_micTestStatusLabel, msg);
                }
            }
            else
            {
                string err = (sttRes != null && !string.IsNullOrWhiteSpace(sttRes.Error))
                    ? sttRes.Error.Trim()
                    : "Speech transcription test failed.";
                string safeErr = BrainHost.RedactSecrets(err, effectiveKeys.Values);
                string msg = "Peak " + peak.ToString(CultureInfo.InvariantCulture) + " \u00B7 STT error: " + safeErr;
                _micTestStatusLabel.ForeColor = FreefallTheme.Cutaway;
                _micTestStatusLabel.Text = msg;
                _toolTip.SetToolTip(_micTestStatusLabel, safeErr);
            }
        }

        private void RebuildMacroListUi()
        {
            if (_macroListHost == null) return;
            _macroListHost.SuspendLayout();
            _macroListHost.Controls.Clear();

            if (_editingMacros == null) _editingMacros = new List<VoiceMacro>();
            if (_selectedMacroIdx >= _editingMacros.Count) _selectedMacroIdx = _editingMacros.Count - 1;

            int rowW = Math.Max(120, _macroListHost.ClientSize.Width - 18);
            if (_editingMacros.Count == 0)
            {
                _macroListHost.Controls.Add(new Label
                {
                    Text = "No voice macros yet. Add a trigger phrase and prompt below.",
                    ForeColor = FreefallTheme.Ink3,
                    BackColor = FreefallTheme.Surface,
                    Font = new Font("Segoe UI", 8.0f),
                    AutoSize = false,
                    UseMnemonic = false,
                    Location = new Point(8, 10),
                    Size = new Size(rowW - 8, 22)
                });
            }
            else
            {
                int ry = 2;
                for (int i = 0; i < _editingMacros.Count; i++)
                {
                    int idx = i;
                    VoiceMacro m = _editingMacros[i];
                    if (m == null) continue;
                    bool sel = (idx == _selectedMacroIdx);
                    Color rowBg = sel ? FreefallTheme.CanopySoft : FreefallTheme.Surface;

                    var row = new Panel
                    {
                        Location = new Point(2, ry),
                        Size = new Size(rowW, 24),
                        BackColor = rowBg,
                        Cursor = Cursors.Hand
                    };

                    string trigText = string.IsNullOrWhiteSpace(m.Trigger) ? "(unnamed)" : m.Trigger;
                    string meta = "";
                    if (!string.IsNullOrWhiteSpace(m.AppFilter)) meta += "[" + m.AppFilter + "] ";
                    if (!string.IsNullOrWhiteSpace(m.Mode)) meta += "(" + m.Mode + ") ";
                    string rightText = meta + (m.Prompt ?? "");

                    var lblTrig = new Label
                    {
                        Text = trigText,
                        ForeColor = sel ? (FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi) : FreefallTheme.Ink,
                        BackColor = rowBg,
                        Font = new Font("Segoe UI Semibold", 8.0f),
                        AutoSize = false,
                        AutoEllipsis = true,
                        UseMnemonic = false,
                        Location = new Point(8, 4),
                        Size = new Size(138, 16),
                        Cursor = Cursors.Hand
                    };

                    var lblPrompt = new Label
                    {
                        Text = "\u2192 " + rightText,
                        ForeColor = FreefallTheme.Ink2,
                        BackColor = rowBg,
                        Font = new Font("Segoe UI", 7.8f),
                        AutoSize = false,
                        AutoEllipsis = true,
                        UseMnemonic = false,
                        Location = new Point(150, 4),
                        Size = new Size(Math.Max(60, rowW - 156), 16),
                        Cursor = Cursors.Hand
                    };

                    EventHandler selectRow = delegate
                    {
                        _selectedMacroIdx = idx;
                        RebuildMacroListUi();
                    };
                    row.Click += selectRow;
                    lblTrig.Click += selectRow;
                    lblPrompt.Click += selectRow;

                    string tip = trigText + " \u2192 " + rightText;
                    _toolTip.SetToolTip(row, tip);
                    _toolTip.SetToolTip(lblTrig, tip);
                    _toolTip.SetToolTip(lblPrompt, tip);

                    row.Controls.Add(lblTrig);
                    row.Controls.Add(lblPrompt);
                    _macroListHost.Controls.Add(row);
                    ry += 25;
                }
            }

            if (_macroRemoveBtn != null)
            {
                _macroRemoveBtn.Enabled = (_selectedMacroIdx >= 0 && _selectedMacroIdx < _editingMacros.Count);
            }
            _macroListHost.ResumeLayout();
        }

        private void AddMacroFromInputs()
        {
            string trigger = (_macroTriggerBox != null ? _macroTriggerBox.Text : "").Trim();
            string prompt = (_macroPromptBox != null ? _macroPromptBox.Text : "").Trim();
            string appFilter = (_macroAppBox != null ? _macroAppBox.Text : "").Trim();
            string mode = (_macroModeCombo != null && _macroModeCombo.SelectedIndex > 0) ? (_macroModeCombo.SelectedItem ?? "").Trim() : "";

            if (string.IsNullOrEmpty(trigger) || string.IsNullOrEmpty(prompt))
            {
                return;
            }

            _editingMacros.Add(new VoiceMacro
            {
                Trigger = trigger,
                Prompt = prompt,
                AppFilter = appFilter,
                Mode = mode
            });
            _selectedMacroIdx = _editingMacros.Count - 1;
            _macrosDirty = true;

            _macroTriggerBox.Clear();
            _macroAppBox.Clear();
            _macroPromptBox.Clear();
            _macroModeCombo.SetSelectedIndexSilent(0);
            RebuildMacroListUi();
        }

        private void RemoveSelectedMacro()
        {
            if (_selectedMacroIdx < 0 || _selectedMacroIdx >= _editingMacros.Count) return;
            _editingMacros.RemoveAt(_selectedMacroIdx);
            if (_selectedMacroIdx >= _editingMacros.Count) _selectedMacroIdx = _editingMacros.Count - 1;
            _macrosDirty = true;
            RebuildMacroListUi();
        }

        private bool HasEffectiveOpenAiKey()
        {
            if (_keyBoxes.ContainsKey("OPENAI_API_KEY"))
            {
                string typed = _keyBoxes["OPENAI_API_KEY"].Text.Trim();
                if (!string.IsNullOrWhiteSpace(typed) && typed != "-") return true;
            }
            if (_clearedKeys.Contains("OPENAI_API_KEY")) return false;
            return _keys.ContainsKey("OPENAI_API_KEY") && !string.IsNullOrWhiteSpace(_keys["OPENAI_API_KEY"]);
        }

        private static int TtsEngineKeyToIndex(string engine)
        {
            string e = (engine ?? "").Trim().ToLowerInvariant();
            if (e == "elevenlabs") return 1;
            if (e == "windows") return 2;
            if (e == "openai") return 3;
            return 0;
        }

        private string GetSelectedTtsEngineKey()
        {
            if (_ttsEngineCombo == null) return "neural";
            if (_ttsEngineCombo.SelectedIndex == 1) return "elevenlabs";
            if (_ttsEngineCombo.SelectedIndex == 2) return "windows";
            if (_ttsEngineCombo.SelectedIndex == 3) return "openai";
            return "neural";
        }

        private string GetSelectedElevenLabsModelId()
        {
            if (_elModelCombo != null && _elModelCombo.SelectedIndex >= 0 && _elModelCombo.SelectedIndex < ElevenLabsTts.BuiltInModels.Length)
            {
                return ElevenLabsTts.BuiltInModels[_elModelCombo.SelectedIndex].ModelId;
            }
            return ElevenLabsTts.DefaultModelId;
        }

        private string ResolveEffectiveElevenLabsKey(out bool fromSaved, out bool fromEnv, out bool fromTyped)
        {
            fromSaved = false;
            fromEnv = false;
            fromTyped = false;

            if (_elApiKeyBox != null)
            {
                string typed = (_elApiKeyBox.Text ?? "").Trim();
                if (!string.IsNullOrEmpty(typed))
                {
                    if (typed == "-") return "";
                    fromTyped = true;
                    return typed;
                }
            }

            if (!_clearedKeys.Contains("ELEVENLABS_API_KEY"))
            {
                string saved;
                if (_keys.TryGetValue("ELEVENLABS_API_KEY", out saved) && !string.IsNullOrWhiteSpace(saved))
                {
                    fromSaved = true;
                    return saved.Trim();
                }
                if (!string.IsNullOrWhiteSpace(_settings.ElevenLabsApiKey))
                {
                    fromSaved = true;
                    return _settings.ElevenLabsApiKey.Trim();
                }
            }

            string envKey = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
            if (!string.IsNullOrWhiteSpace(envKey))
            {
                fromEnv = true;
                return envKey.Trim();
            }
            return "";
        }

        private void PopulateElevenLabsVoices(IEnumerable<ElevenLabsVoice> voices, string selectedVoiceId, string fallbackName)
        {
            if (_elVoiceCombo == null) return;
            _syncingElVoice = true;
            try
            {
                string targetId = ElevenLabsTts.NormalizeVoiceId(selectedVoiceId);
                _elVoices.Clear();
                _elVoiceCombo.ClearItems();

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (voices != null)
                {
                    foreach (var v in voices)
                    {
                        if (v == null || string.IsNullOrWhiteSpace(v.VoiceId)) continue;
                        if (seen.Add(v.VoiceId))
                        {
                            _elVoices.Add(v);
                        }
                    }
                }
                if (_elVoices.Count == 0)
                {
                    for (int i = 0; i < ElevenLabsTts.BuiltInVoices.Length; i++)
                    {
                        _elVoices.Add(ElevenLabsTts.BuiltInVoices[i]);
                    }
                }

                int matchIdx = -1;
                for (int i = 0; i < _elVoices.Count; i++)
                {
                    if (string.Equals(_elVoices[i].VoiceId, targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        matchIdx = i;
                        break;
                    }
                }
                if (matchIdx < 0 && !string.IsNullOrWhiteSpace(targetId))
                {
                    string customName = string.IsNullOrWhiteSpace(fallbackName) ? "Custom Voice" : fallbackName.Trim();
                    _elVoices.Insert(0, new ElevenLabsVoice { VoiceId = targetId, Name = customName, Category = "custom" });
                    matchIdx = 0;
                }

                for (int i = 0; i < _elVoices.Count; i++)
                {
                    _elVoiceCombo.AddItem(_elVoices[i].DisplayLabel);
                }
                _elVoiceCombo.SetSelectedIndexSilent(matchIdx >= 0 ? matchIdx : 0);
                if (_elVoiceIdBox != null)
                {
                    _elVoiceIdBox.Text = targetId;
                }
            }
            finally
            {
                _syncingElVoice = false;
            }
        }

        private void SyncElevenLabsVoiceComboFromId(string voiceId)
        {
            if (_elVoiceCombo == null) return;
            string clean = (voiceId ?? "").Trim();
            for (int i = 0; i < _elVoices.Count; i++)
            {
                if (string.Equals(_elVoices[i].VoiceId, clean, StringComparison.OrdinalIgnoreCase))
                {
                    _elVoiceCombo.SetSelectedIndexSilent(i);
                    return;
                }
            }
        }

        private void UpdateVoiceControlsState()
        {
            if (_ttsToggle == null) return;
            bool on = _ttsToggle.Checked;
            string engine = GetSelectedTtsEngineKey();
            bool isEleven = engine == "elevenlabs";
            bool isOpenAi = engine == "openai";

            if (_ttsEngineCombo != null) _ttsEngineCombo.Enabled = on;
            if (_voiceNameCombo != null)
            {
                _voiceNameCombo.Visible = !isEleven;
                _voiceNameCombo.Enabled = on && !isEleven;
            }
            if (_elVoiceCombo != null)
            {
                _elVoiceCombo.Visible = isEleven;
                _elVoiceCombo.Enabled = on && isEleven;
            }
            if (_elFetchVoicesBtn != null)
            {
                _elFetchVoicesBtn.Visible = isEleven;
                _elFetchVoicesBtn.Enabled = on && isEleven;
            }
            if (_voiceRateSlider != null) _voiceRateSlider.Enabled = on;
            if (_testVoiceBtn != null) _testVoiceBtn.Enabled = on;

            if (_elApiKeyBox != null) _elApiKeyBox.Enabled = on;
            if (_elShowKeyBtn != null) _elShowKeyBtn.Enabled = on;
            if (_elModelCombo != null) _elModelCombo.Enabled = on && isEleven;
            if (_elVoiceIdBox != null) _elVoiceIdBox.Enabled = on && isEleven;
            if (_elApiKeyLabel != null) _elApiKeyLabel.ForeColor = on ? FreefallTheme.Ink2 : FreefallTheme.Ink3;
            if (_elModelLabel != null) _elModelLabel.ForeColor = (on && isEleven) ? FreefallTheme.Ink2 : FreefallTheme.Ink3;
            if (_elVoiceIdLabel != null) _elVoiceIdLabel.ForeColor = (on && isEleven) ? FreefallTheme.Ink2 : FreefallTheme.Ink3;

            bool elFromSaved, elFromEnv, elFromTyped;
            string elKey = ResolveEffectiveElevenLabsKey(out elFromSaved, out elFromEnv, out elFromTyped);
            bool hasElKey = !string.IsNullOrWhiteSpace(elKey);
            bool elCleared = _clearedKeys.Contains("ELEVENLABS_API_KEY") && !elFromTyped;

            if (_elApiKeyBox != null)
            {
                if (elFromSaved) _elApiKeyBox.PlaceholderText = "Saved (encrypted) \u2014 paste to replace";
                else if (elCleared) _elApiKeyBox.PlaceholderText = "Cleared (will remove on Save)";
                else if (elFromEnv) _elApiKeyBox.PlaceholderText = "Using ELEVENLABS_API_KEY env \u2014 paste to override";
                else _elApiKeyBox.PlaceholderText = "Paste ElevenLabs API key...";
            }
            if (_elKeyStatusLabel != null)
            {
                if (elFromTyped)
                {
                    _elKeyStatusLabel.ForeColor = FreefallTheme.Landed;
                    _elKeyStatusLabel.Text = "Key entered (saves encrypted)";
                }
                else if (elFromSaved)
                {
                    _elKeyStatusLabel.ForeColor = FreefallTheme.Landed;
                    _elKeyStatusLabel.Text = "Saved (encrypted)";
                }
                else if (elCleared)
                {
                    _elKeyStatusLabel.ForeColor = FreefallTheme.Hold;
                    _elKeyStatusLabel.Text = "Cleared (will remove on Save)";
                }
                else if (elFromEnv)
                {
                    _elKeyStatusLabel.ForeColor = FreefallTheme.Sky;
                    _elKeyStatusLabel.Text = "Using ELEVENLABS_API_KEY env";
                }
                else
                {
                    _elKeyStatusLabel.ForeColor = FreefallTheme.Ink3;
                    _elKeyStatusLabel.Text = "Not set";
                }
            }
            if (_elClearKeyBtn != null)
            {
                _elClearKeyBtn.Visible = elFromSaved && !elFromTyped;
            }

            if (_voiceEngineNoteLabel != null && !_hasCustomTestResult)
            {
                if (engine == "neural")
                {
                    _voiceEngineNoteLabel.ForeColor = FreefallTheme.Ink2;
                    _voiceEngineNoteLabel.Text = "Free human-quality Microsoft Neural voices (no API key). Auto-falls back to Windows SAPI if offline.";
                }
                else if (isEleven)
                {
                    if (hasElKey)
                    {
                        _voiceEngineNoteLabel.ForeColor = FreefallTheme.Ink2;
                        _voiceEngineNoteLabel.Text = "Streams natural AI speech via ElevenLabs (~200 ms start). Falls back to Windows voice if offline.";
                    }
                    else
                    {
                        _voiceEngineNoteLabel.ForeColor = FreefallTheme.Hold;
                        _voiceEngineNoteLabel.Text = "Paste your ElevenLabs API key below (or set ELEVENLABS_API_KEY). Until then replies use local Windows voice.";
                    }
                }
                else if (isOpenAi)
                {
                    if (HasEffectiveOpenAiKey())
                    {
                        _voiceEngineNoteLabel.ForeColor = FreefallTheme.Ink2;
                        _voiceEngineNoteLabel.Text = "Each reply's text goes to OpenAI with your saved key and plays as it streams.";
                    }
                    else
                    {
                        _voiceEngineNoteLabel.ForeColor = FreefallTheme.Hold;
                        _voiceEngineNoteLabel.Text = "Needs an OpenAI key (Settings > Models & Links). Until then replies are spoken locally on this PC.";
                    }
                }
                else
                {
                    _voiceEngineNoteLabel.ForeColor = FreefallTheme.Ink2;
                    _voiceEngineNoteLabel.Text = "Spoken offline on this PC via Windows SAPI: no key, nothing leaves your computer.";
                }
            }
        }

        private static string FormatRateLabel(int rate)
        {
            return (rate >= 0 ? "+" : "") + rate.ToString(CultureInfo.InvariantCulture);
        }

        private void PopulateVoicesForSelectedEngine(string selected)
        {
            _voiceNameCombo.ClearItems();
            string eng = GetSelectedTtsEngineKey();
            if (eng == "neural")
            {
                string targetId = NeuralTts.NormalizeVoiceId(string.IsNullOrWhiteSpace(selected) ? _selectedNeuralVoiceId : selected);
                int matchIdx = 0;
                for (int i = 0; i < NeuralTts.BuiltInVoices.Length; i++)
                {
                    _voiceNameCombo.AddItem(NeuralTts.BuiltInVoices[i].DisplayLabel);
                    if (string.Equals(NeuralTts.BuiltInVoices[i].VoiceId, targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        matchIdx = i;
                    }
                }
                _selectedNeuralVoiceId = NeuralTts.BuiltInVoices[matchIdx].VoiceId;
                _voiceNameCombo.SetSelectedIndexSilent(matchIdx);
                return;
            }
            _voiceNameCombo.AddItem("(Default Voice)");
            bool isOpenAi = eng == "openai";
            string[] voices = isOpenAi ? VoiceEngine.OpenAiVoices : VoiceEngine.ListVoices();
            foreach (string v in voices) _voiceNameCombo.AddItem(v);
            int idx = string.IsNullOrWhiteSpace(selected) ? 0 : _voiceNameCombo.Items.IndexOf(selected);
            _voiceNameCombo.SetSelectedIndexSilent(idx >= 0 ? idx : 0);
        }

        private async void FetchElevenLabsVoicesAsync()
        {
            if (_elFetchVoicesBtn == null || !_elFetchVoicesBtn.Enabled) return;
            bool fromSaved, fromEnv, fromTyped;
            string key = ResolveEffectiveElevenLabsKey(out fromSaved, out fromEnv, out fromTyped);
            if (string.IsNullOrWhiteSpace(key))
            {
                _hasCustomTestResult = true;
                _voiceEngineNoteLabel.ForeColor = FreefallTheme.Hold;
                _voiceEngineNoteLabel.Text = "Enter or save an ElevenLabs API key below before fetching your voices.";
                return;
            }

            _elFetchVoicesBtn.Enabled = false;
            _elFetchVoicesBtn.Text = "Fetching...";
            if (_elFetchStatusLabel != null)
            {
                _elFetchStatusLabel.ForeColor = FreefallTheme.Hold;
                _elFetchStatusLabel.Text = "Loading account voices\u2026";
            }

            try
            {
                var fetched = await ElevenLabsTts.FetchVoicesAsync(key);
                if (IsDisposed) return;

                string currentId = _elVoiceIdBox != null ? _elVoiceIdBox.Text.Trim() : _settings.ElevenLabsVoiceId;
                PopulateElevenLabsVoices(fetched, currentId, _settings.ElevenLabsVoiceName);
                int count = fetched != null ? fetched.Count : 0;
                if (_elFetchStatusLabel != null)
                {
                    _elFetchStatusLabel.ForeColor = FreefallTheme.Landed;
                    _elFetchStatusLabel.Text = "Loaded " + count.ToString(CultureInfo.InvariantCulture) + " voices";
                }
                _hasCustomTestResult = true;
                _voiceEngineNoteLabel.ForeColor = FreefallTheme.Landed;
                _voiceEngineNoteLabel.Text = "Fetched " + count.ToString(CultureInfo.InvariantCulture) + " ElevenLabs voices from your account.";
                _toolTip.SetToolTip(_voiceEngineNoteLabel, _voiceEngineNoteLabel.Text);
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                string safeErr = BrainHost.RedactSecrets(ex.Message, new[] { key });
                if (_elFetchStatusLabel != null)
                {
                    _elFetchStatusLabel.ForeColor = FreefallTheme.Cutaway;
                    _elFetchStatusLabel.Text = "Fetch failed";
                }
                _hasCustomTestResult = true;
                _voiceEngineNoteLabel.ForeColor = FreefallTheme.Cutaway;
                _voiceEngineNoteLabel.Text = "Could not fetch voices: " + safeErr;
                _toolTip.SetToolTip(_voiceEngineNoteLabel, safeErr);
            }
            finally
            {
                if (!IsDisposed && _elFetchVoicesBtn != null)
                {
                    _elFetchVoicesBtn.Text = "Fetch Voices";
                    _elFetchVoicesBtn.Enabled = _ttsToggle != null && _ttsToggle.Checked && GetSelectedTtsEngineKey() == "elevenlabs";
                }
            }
        }

        private async void TestVoiceNowAsync()
        {
            if (_testVoiceBtn == null || !_testVoiceBtn.Enabled) return;
            string engine = GetSelectedTtsEngineKey();
            int rate = _voiceRateSlider != null ? _voiceRateSlider.Value : 0;

            if (engine == "neural")
            {
                string voiceId = NeuralTts.NormalizeVoiceId(_selectedNeuralVoiceId);
                int brainPort = (_brainHost != null && _brainHost.Port > 0)
                    ? _brainHost.Port
                    : (_settings != null && _settings.PreferredPort > 0 ? _settings.PreferredPort : NeuralTts.DefaultPort);

                if (_testVoiceEngine != null) _testVoiceEngine.StopSpeaking();
                if (_testElevenLabs != null) _testElevenLabs.Stop();
                if (_testNeuralTts == null) _testNeuralTts = new NeuralTts();

                _testVoiceBtn.Enabled = false;
                _testVoiceBtn.Text = "Testing...";
                _hasCustomTestResult = true;
                _voiceEngineNoteLabel.ForeColor = FreefallTheme.Hold;
                _voiceEngineNoteLabel.Text = "Testing " + NeuralTts.GetShortVoiceName(voiceId) + " neural voice\u2026";

                NeuralTestResult res = null;
                try
                {
                    res = await _testNeuralTts.TestVoiceAsync(brainPort, voiceId, rate);
                }
                catch (Exception ex)
                {
                    res = new NeuralTestResult
                    {
                        Ok = false,
                        ElapsedMs = 0,
                        ErrorMessage = ex.Message
                    };
                }

                if (IsDisposed) return;

                _testVoiceBtn.Text = "Test Voice";
                _testVoiceBtn.Enabled = _ttsToggle == null || _ttsToggle.Checked;

                if (res != null && res.Ok)
                {
                    string okMsg = "Played via Updraft Neural (" + NeuralTts.GetShortVoiceName(voiceId) + ") \u00B7 " + res.ElapsedMs.ToString(CultureInfo.InvariantCulture) + " ms";
                    _voiceEngineNoteLabel.ForeColor = FreefallTheme.Landed;
                    _voiceEngineNoteLabel.Text = okMsg;
                    _toolTip.SetToolTip(_voiceEngineNoteLabel, okMsg);
                }
                else
                {
                    string err = (res != null && !string.IsNullOrWhiteSpace(res.ErrorMessage))
                        ? res.ErrorMessage.Trim()
                        : "Updraft Neural voice test failed.";
                    _voiceEngineNoteLabel.ForeColor = FreefallTheme.Cutaway;
                    _voiceEngineNoteLabel.Text = "Neural voice error: " + err;
                    _toolTip.SetToolTip(_voiceEngineNoteLabel, err);
                }
                return;
            }

            if (engine == "elevenlabs")
            {
                bool fromSaved, fromEnv, fromTyped;
                string key = ResolveEffectiveElevenLabsKey(out fromSaved, out fromEnv, out fromTyped);
                if (string.IsNullOrWhiteSpace(key))
                {
                    _hasCustomTestResult = true;
                    _voiceEngineNoteLabel.ForeColor = FreefallTheme.Hold;
                    _voiceEngineNoteLabel.Text = "Paste an ElevenLabs API key below to test your ElevenLabs voice.";
                    return;
                }

                string voiceId = ElevenLabsTts.NormalizeVoiceId(_elVoiceIdBox != null ? _elVoiceIdBox.Text : _settings.ElevenLabsVoiceId);
                string modelId = GetSelectedElevenLabsModelId();

                if (_testVoiceEngine != null) _testVoiceEngine.StopSpeaking();
                if (_testElevenLabs == null) _testElevenLabs = new ElevenLabsTts();

                _testVoiceBtn.Enabled = false;
                _testVoiceBtn.Text = "Testing...";
                _hasCustomTestResult = true;
                _voiceEngineNoteLabel.ForeColor = FreefallTheme.Hold;
                _voiceEngineNoteLabel.Text = "Connecting to ElevenLabs\u2026";

                ElevenLabsTestResult res = null;
                try
                {
                    res = await _testElevenLabs.TestVoiceAsync(key, voiceId, modelId, rate);
                }
                catch (Exception ex)
                {
                    res = new ElevenLabsTestResult
                    {
                        Ok = false,
                        ElapsedMs = 0,
                        FormatUsed = "",
                        ErrorMessage = BrainHost.RedactSecrets(ex.Message, new[] { key })
                    };
                }

                if (IsDisposed) return;

                _testVoiceBtn.Text = "Test Voice";
                _testVoiceBtn.Enabled = _ttsToggle == null || _ttsToggle.Checked;

                if (res != null && res.Ok)
                {
                    string fmtNote = string.IsNullOrWhiteSpace(res.FormatUsed) ? "" : (" (" + res.FormatUsed + ")");
                    string okMsg = "Played via ElevenLabs" + fmtNote + " \u00B7 " + res.ElapsedMs.ToString(CultureInfo.InvariantCulture) + " ms";
                    _voiceEngineNoteLabel.ForeColor = FreefallTheme.Landed;
                    _voiceEngineNoteLabel.Text = okMsg;
                    _toolTip.SetToolTip(_voiceEngineNoteLabel, okMsg);
                }
                else
                {
                    string err = (res != null && !string.IsNullOrWhiteSpace(res.ErrorMessage))
                        ? res.ErrorMessage.Trim()
                        : "ElevenLabs voice test failed.";
                    string safeErr = BrainHost.RedactSecrets(err, new[] { key });
                    _voiceEngineNoteLabel.ForeColor = FreefallTheme.Cutaway;
                    _voiceEngineNoteLabel.Text = "ElevenLabs error: " + safeErr;
                    _toolTip.SetToolTip(_voiceEngineNoteLabel, safeErr);
                }
                return;
            }

            try
            {
                if (_testElevenLabs != null) _testElevenLabs.Stop();
                if (_testNeuralTts != null) _testNeuralTts.Stop();
                if (_testVoiceEngine == null) _testVoiceEngine = new VoiceEngine();
                _testVoiceEngine.StopSpeaking();
                _testVoiceEngine.TtsEnabled = true;
                _testVoiceEngine.EngineMode = engine;
                string openAiKey = "";
                if (_keyBoxes.ContainsKey("OPENAI_API_KEY") && !string.IsNullOrWhiteSpace(_keyBoxes["OPENAI_API_KEY"].Text) && _keyBoxes["OPENAI_API_KEY"].Text.Trim() != "-")
                {
                    openAiKey = _keyBoxes["OPENAI_API_KEY"].Text.Trim();
                }
                else if (!_clearedKeys.Contains("OPENAI_API_KEY") && _keys.ContainsKey("OPENAI_API_KEY"))
                {
                    openAiKey = _keys["OPENAI_API_KEY"];
                }
                _testVoiceEngine.OpenAiApiKey = openAiKey;
                _testVoiceEngine.VoiceName = _voiceNameCombo.SelectedIndex <= 0 ? "" : (_voiceNameCombo.SelectedItem ?? "");
                _testVoiceEngine.VoiceRate = rate;
                _testVoiceEngine.Speak("Hi, I'm Updraft. Ready when you are.", true);

                _hasCustomTestResult = true;
                _voiceEngineNoteLabel.ForeColor = FreefallTheme.Landed;
                if (engine == "openai" && !string.IsNullOrWhiteSpace(openAiKey))
                {
                    _voiceEngineNoteLabel.Text = "Streaming test clip via OpenAI TTS\u2026";
                }
                else if (VoiceEngine.BuiltInVoicePackCount > 0)
                {
                    _voiceEngineNoteLabel.Text = "Played studio clip from built-in natural voice pack (offline, 0 ms).";
                }
                else
                {
                    _voiceEngineNoteLabel.Text = "Played via Windows SAPI (local).";
                }
            }
            catch (Exception ex)
            {
                _hasCustomTestResult = true;
                _voiceEngineNoteLabel.ForeColor = FreefallTheme.Cutaway;
                _voiceEngineNoteLabel.Text = "Voice test error: " + ex.Message;
            }
        }

        // --- Tab 3: Safety ---
        private Panel BuildSafetyTab(Size sz)
        {
            var p = MakeTabPanel(sz);
            int y = 4;

            AddSectionLabel(p, "EXECUTION PACING", ref y);
            var paceCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(sz.Width - 6, 80), CornerRadius = 10 };
            p.Controls.Add(paceCard);

            AddFieldLabel(paceCard, "Action speed:", 14, 17);
            string[][] speeds = new[]
            {
                new[] { "careful", "Careful" },
                new[] { "normal", "Normal" },
                new[] { "fast", "Fast" }
            };
            for (int i = 0; i < speeds.Length; i++)
            {
                string key = speeds[i][0];
                var b = new FreefallButton
                {
                    Text = speeds[i][1],
                    Location = new Point(126 + i * 94, 12),
                    Size = new Size(88, 28),
                    CornerRadius = 7,
                    Font = new Font("Segoe UI Semibold", 8.5f)
                };
                b.Click += delegate { _selectedSpeed = key; RefreshSafetySegments(); };
                _speedBtns[key] = b;
                paceCard.Controls.Add(b);
            }
            paceCard.Controls.Add(new Label
            {
                Text = "Careful pauses longer between actions so apps can settle; Fast minimizes typing & click delays.",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.0f),
                UseMnemonic = false,
                Location = new Point(14, 48),
                Size = new Size(paceCard.Width - 28, 24)
            });
            y += 92;

            AddSectionLabel(p, "HUMAN-IN-THE-LOOP GUARDRAILS", ref y);
            var safeCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(sz.Width - 6, 260), CornerRadius = 10 };
            p.Controls.Add(safeCard);

            int sy = 12;
            _confirmToggle = AddToggleRow(safeCard, "Ask before risky actions (send, delete, pay, passwords)", "Shows a hover-pausable countdown pill before high-impact actions execute.", _settings.Confirmations, ref sy);

            AddFieldLabel(safeCard, "Countdown:", 14, sy + 6);
            _countdownCombo = new DarkComboBox { Location = new Point(126, sy + 2), Size = new Size(120, 28) };
            for (int s = 1; s <= 10; s++) _countdownCombo.AddItem(s + " seconds");
            _countdownCombo.SetSelectedIndexSilent(Math.Max(1, Math.Min(10, _settings.CountdownSec)) - 1);
            safeCard.Controls.Add(_countdownCombo);
            sy += 40;

            AddFieldLabel(safeCard, "Pointer tolerance:", 14, sy + 6);
            string[][] tols = new[]
            {
                new[] { "sensitive", "Sensitive" },
                new[] { "standard", "Standard" },
                new[] { "assistive", "Assistive" }
            };
            for (int i = 0; i < tols.Length; i++)
            {
                string key = tols[i][0];
                var b = new FreefallButton
                {
                    Text = tols[i][1],
                    Location = new Point(126 + i * 102, sy + 2),
                    Size = new Size(96, 28),
                    CornerRadius = 7,
                    Font = new Font("Segoe UI Semibold", 8.4f)
                };
                b.Click += delegate { _selectedTolerance = key; RefreshSafetySegments(); };
                _tolBtns[key] = b;
                safeCard.Controls.Add(b);
            }
            sy += 34;

            _tolNoteLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.0f),
                UseMnemonic = false,
                Location = new Point(14, sy),
                Size = new Size(safeCard.Width - 28, 28)
            };
            safeCard.Controls.Add(_tolNoteLabel);
            sy += 34;

            _driveToggle = AddToggleRow(safeCard, "Allow Drive mode (real mouse & keyboard control)", "Moving your mouse, typing, or pressing Esc twice stops Drive immediately.", _settings.DriveConsent, ref sy, FreefallTheme.Hold);

            safeCard.Controls.Add(new Label
            {
                Text = "Emergency kill-switch: Esc twice is always active and cannot be disabled.",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.0f),
                UseMnemonic = false,
                Location = new Point(14, sy + 4),
                Size = new Size(safeCard.Width - 28, 20)
            });

            RefreshSafetySegments();
            return p;
        }

        private void RefreshSafetySegments()
        {
            foreach (var kv in _speedBtns)
            {
                bool on = string.Equals(kv.Key, _selectedSpeed, StringComparison.OrdinalIgnoreCase);
                kv.Value.FillColor = on ? FreefallTheme.SurfaceElevated : FreefallTheme.Surface;
                kv.Value.TextColor = on ? FreefallTheme.Ink : FreefallTheme.Ink2;
                kv.Value.BorderColor = on ? FreefallTheme.Canopy : FreefallTheme.Hairline;
                kv.Value.AccentBarColor = on ? (Color?)FreefallTheme.Canopy : null;
            }
            foreach (var kv in _tolBtns)
            {
                bool on = string.Equals(kv.Key, _selectedTolerance, StringComparison.OrdinalIgnoreCase);
                kv.Value.FillColor = on ? FreefallTheme.SurfaceElevated : FreefallTheme.Surface;
                kv.Value.TextColor = on ? FreefallTheme.Ink : FreefallTheme.Ink2;
                kv.Value.BorderColor = on ? FreefallTheme.Hold : FreefallTheme.Hairline;
                kv.Value.AccentBarColor = on ? (Color?)FreefallTheme.Hold : null;
            }
            if (_tolNoteLabel != null)
            {
                if (_selectedTolerance == "sensitive")
                    _tolNoteLabel.Text = "Sensitive: 2 intentional moves in 0.25s take control immediately (Drive & Dry-run).";
                else if (_selectedTolerance == "assistive")
                    _tolNoteLabel.Text = "Assistive: requires 3 moves in 0.5s and >=48px travel to filter tremor (Drive & Dry-run).";
                else
                    _tolNoteLabel.Text = "Standard: 3 moves in 0.25s ignoring 1px sensor jitter (Drive & Dry-run).";
            }
        }

        // --- Tab 4: Shortcuts ---
        private Panel BuildShortcutsTab(Size sz)
        {
            var p = MakeTabPanel(sz);
            int y = 4;
            AddSectionLabel(p, "GLOBAL KEYBOARD SHORTCUTS", ref y);

            string[][] rows = new[]
            {
                new[] { "Push to talk (anywhere)", "__PTT_COMBO__" },
                new[] { "Snip Region to Ask (1:1 crisp)", "Ctrl + Shift + S" },
                new[] { "Open / toggle Updraft Board", "Ctrl + Shift + B" },
                new[] { "Toggle Hands-Free Voice (anywhere)", "Ctrl + Shift + M" },
                new[] { "Quick Workflow Actions (in popover)", "Ctrl + K" },
                new[] { "Show / hide Updraft window", "Ctrl + Shift + Space" },
                new[] { "Emergency stop everything", "Esc  Esc" },
                new[] { "Dismiss Guide / Stop speech / Exit Draw", "Esc" },
                new[] { "Toggle Epic Pen Draw overlay", "Ctrl + Shift + D" },
                new[] { "Undo last Epic Pen stroke", "Ctrl + Z" },
                new[] { "Approve / Cancel risky confirmation", "Enter / Esc" }
            };

            const int rowStep = 36;
            var card = new RoundedPanel { Location = new Point(0, y), Size = new Size(sz.Width - 6, rows.Length * rowStep + 18), CornerRadius = 10 };
            _shortcutsCard = card;
            p.Controls.Add(card);

            int ry = 12;
            for (int i = 0; i < rows.Length; i++)
            {
                card.Controls.Add(new Label
                {
                    Text = rows[i][0],
                    ForeColor = FreefallTheme.Ink,
                    BackColor = FreefallTheme.SurfaceSunken,
                    Font = new Font("Segoe UI", 8.8f),
                    AutoSize = true,
                    UseMnemonic = false,
                    Location = new Point(16, ry + 3)
                });

                if (rows[i][1] == "__PTT_COMBO__")
                {
                    _pttHotkeyCombo = new DarkComboBox
                    {
                        Location = new Point(card.Width - 182, ry - 1),
                        Size = new Size(166, 25)
                    };
                    string curPtt = SecureConfig.NormalizePttHotkey(_settings.PttHotkey);
                    int selIdx = 0;
                    for (int h = 0; h < SecureConfig.SupportedPttHotkeys.Length; h++)
                    {
                        string preset = SecureConfig.SupportedPttHotkeys[h];
                        _pttHotkeyCombo.AddItem(preset);
                        if (string.Equals(preset, curPtt, StringComparison.OrdinalIgnoreCase))
                        {
                            selIdx = h;
                        }
                    }
                    _pttHotkeyCombo.SetSelectedIndexSilent(selIdx);
                    _toolTip.SetToolTip(_pttHotkeyCombo, "Choose your global Push-to-Talk hotkey (applies immediately on Save)");
                    card.Controls.Add(_pttHotkeyCombo);
                }
                else
                {
                    var cap = new KeycapBadge(rows[i][1]);
                    cap.Location = new Point(card.Width - cap.Width - 18, ry + 1);
                    card.Controls.Add(cap);
                }

                if (i < rows.Length - 1)
                {
                    card.Controls.Add(new Panel
                    {
                        Location = new Point(14, ry + 29),
                        Size = new Size(card.Width - 28, 1),
                        BackColor = FreefallTheme.Hairline
                    });
                }
                ry += rowStep;
            }
            return p;
        }

        internal bool VerifyShortcutsTab(out string detail)
        {
            if (_shortcutsCard == null || _pttHotkeyCombo == null)
            {
                detail = "Shortcuts tab or Push-to-Talk hotkey dropdown missing";
                return false;
            }
            if (_pttHotkeyCombo.Items.Count != SecureConfig.SupportedPttHotkeys.Length)
            {
                detail = "Push-to-Talk dropdown item count mismatch (" + _pttHotkeyCombo.Items.Count + ")";
                return false;
            }
            if (_pttHotkeyCombo.Right > _shortcutsCard.Width || _shortcutsCard.Bottom > _tabPages[4].Height)
            {
                detail = "Shortcuts tab controls overflow card or tab bounds";
                return false;
            }
            detail = "Shortcuts tab OK (" + _pttHotkeyCombo.Items.Count + " PTT presets, selected=" + (_pttHotkeyCombo.SelectedItem ?? "") + ")";
            return true;
        }

        // --- Tab 5: Privacy ---
        private Panel BuildPrivacyTab(Size sz)
        {
            var p = MakeTabPanel(sz);
            int y = 4;

            AddSectionLabel(p, "DISCLOSURE & DATA DESTINATIONS", ref y);
            var card = new RoundedPanel { Location = new Point(0, y), Size = new Size(sz.Width - 6, 152), CornerRadius = 10 };
            p.Controls.Add(card);

            _privacySummaryLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 9.0f),
                UseMnemonic = false,
                Location = new Point(14, 14),
                Size = new Size(card.Width - 28, 60)
            };
            card.Controls.Add(_privacySummaryLabel);

            _privacyRecipientsLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.3f),
                UseMnemonic = false,
                Location = new Point(14, 78),
                Size = new Size(card.Width - 28, 56)
            };
            card.Controls.Add(_privacyRecipientsLabel);
            y += 164;

            AddSectionLabel(p, "CONSENT CONTROLS", ref y);
            var resetBtn = new FreefallButton
            {
                Text = "Reset Consent",
                Location = new Point(0, y),
                Size = new Size(132, 32),
                CornerRadius = 8,
                FillColor = FreefallTheme.CutawaySoft,
                TextColor = FreefallTheme.Cutaway,
                BorderColor = FreefallTheme.Cutaway,
                BorderWidth = 1f
            };
            resetBtn.Click += delegate
            {
                _settings.DisclosureAccepted = false;
                _settings.DisclosureRecipients = new List<string>();
                SecureConfig.SaveSettings(_settings);
                RefreshPrivacyTab();
            };
            p.Controls.Add(resetBtn);

            p.Controls.Add(new Label
            {
                Text = "Clears accepted cloud recipients so Updraft asks again before sending frames.",
                ForeColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI", 8.1f),
                UseMnemonic = false,
                Location = new Point(144, y + 7),
                Size = new Size(sz.Width - 154, 24)
            });

            RefreshPrivacyTab();
            return p;
        }

        private void RefreshPrivacyTab()
        {
            if (_privacySummaryLabel == null) return;
            string capMode = _captureModeCombo != null && _captureModeCombo.SelectedIndex == 1 ? "app" : "screen";
            string privApp = _privateAppCombo != null ? (_privateAppCombo.SelectedItem ?? "") : _settings.PrivateApp;
            string prov = _providerBox != null ? _providerBox.Text.Trim() : _settings.Provider;
            string liveProv = _liveProviderBox != null ? _liveProviderBox.Text.Trim() : _settings.LiveProvider;
            bool hasOpenAi = HasEffectiveOpenAiKey();
            var recs = DisclosureHelper.ResolveRecipients(prov, liveProv, false, hasOpenAi);

            _privacySummaryLabel.Text =
                DisclosureHelper.IndicatorText(capMode, privApp, recs, false) + ".\n\n" +
                DisclosureHelper.FirstRunText(recs);

            string accepted = (_settings.DisclosureAccepted && _settings.DisclosureRecipients != null && _settings.DisclosureRecipients.Count > 0)
                ? string.Join(", ", _settings.DisclosureRecipients.ToArray())
                : (_settings.DisclosureAccepted ? "Local only (accepted)" : "Not yet accepted");
            _privacyRecipientsLabel.Text = "Accepted recipients: " + accepted;
        }

        // --- Tab 6: About ---
        private Panel BuildAboutTab(Size sz)
        {
            var p = MakeTabPanel(sz);
            int cardW = sz.Width - 6;
            var card = new RoundedPanel { Location = new Point(0, 8), Size = new Size(cardW, 198), CornerRadius = 12 };
            p.Controls.Add(card);

            var emblem = new Panel { Location = new Point(22, 22), Size = new Size(56, 56), BackColor = FreefallTheme.SurfaceSunken };
            emblem.Paint += (s, e) => FreefallGfx.PaintDropMark(e.Graphics, new RectangleF(2, 2, 52, 52), true);
            card.Controls.Add(emblem);

            card.Controls.Add(new Label
            {
                Text = "Updraft for Windows v" + AppUpdater.CurrentVersion,
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI Semibold", 13.5f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(92, 22)
            });
            card.Controls.Add(new Label
            {
                Text = "Open source, model-agnostic voice + vision companion.\nLive screen streaming, Canopy Drop overlay, Guide walkthroughs, Updraft Board, Private single-app capture, and 6-clock telemetry.\nBuilt on open-source Freefall (MIT).",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.5f),
                UseMnemonic = false,
                Location = new Point(92, 50),
                Size = new Size(card.Width - 110, 64)
            });

            var repoLink = new FreefallButton
            {
                Text = "https://github.com/JSamia36/Updraft",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleLeft,
                Location = new Point(90, 118),
                Size = new Size(270, 22),
                TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi,
                Font = new Font("Segoe UI Semibold", 8.5f)
            };
            repoLink.Click += delegate
            {
                try { Process.Start("https://github.com/JSamia36/Updraft"); } catch { }
            };
            card.Controls.Add(repoLink);

            var onboardBtn = new FreefallButton
            {
                Text = "Run Setup Walkthrough",
                Icon = FreefallIconGlyph.Play,
                IconSize = 11,
                Location = new Point(92, 148),
                Size = new Size(184, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White
            };
            onboardBtn.Click += delegate
            {
                var ev = RunOnboardingRequested;
                if (ev != null) ev();
            };
            card.Controls.Add(onboardBtn);

            int y = card.Bottom + 16;
            AddSectionLabel(p, "UPDATES", ref y);

            _aboutUpdateCard = new RoundedPanel { Location = new Point(0, y), Size = new Size(cardW, 158), CornerRadius = 10 };
            p.Controls.Add(_aboutUpdateCard);

            int uy = 10;
            _autoCheckUpdatesToggle = AddToggleRow(
                _aboutUpdateCard,
                "Automatically check GitHub for updates on startup",
                "Checks GitHub Releases silently shortly after Updraft starts.",
                _settings.AutoCheckUpdates,
                ref uy,
                null,
                40
            );

            _aboutUpdateCard.Controls.Add(new Panel
            {
                Location = new Point(14, uy + 2),
                Size = new Size(cardW - 28, 1),
                BackColor = FreefallTheme.Hairline
            });

            int statusY = uy + 10;
            _updateStatusLabel = new Label
            {
                Text = "Ready to check",
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI Semibold", 8.6f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(14, statusY),
                Size = new Size(cardW - 28, 20)
            };
            _aboutUpdateCard.Controls.Add(_updateStatusLabel);

            int rowY = statusY + 26;
            _checkUpdatesBtn = new FreefallButton
            {
                Text = "Check for Updates",
                Icon = FreefallIconGlyph.Refresh,
                IconSize = 11,
                Location = new Point(14, rowY),
                Size = new Size(138, 28),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.2f)
            };
            _checkUpdatesBtn.Click += delegate { CheckForUpdatesInDialogAsync(); };
            _aboutUpdateCard.Controls.Add(_checkUpdatesBtn);

            _runDoctorBtn = new FreefallButton
            {
                Text = "Run Doctor (Health Check)",
                Icon = FreefallIconGlyph.Shield,
                IconSize = 11,
                Location = new Point(160, rowY),
                Size = new Size(182, 28),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.2f)
            };
            _runDoctorBtn.Click += delegate
            {
                var ev = RunDoctorRequested;
                if (ev != null) ev();
            };
            _aboutUpdateCard.Controls.Add(_runDoctorBtn);

            _installUpdateBtn = new FreefallButton
            {
                Text = "Update Now",
                Location = new Point(cardW - 14 - 102, rowY),
                Size = new Size(102, 28),
                CornerRadius = 7,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.2f),
                Visible = false,
                Enabled = false
            };
            _installUpdateBtn.Click += delegate
            {
                if (_latestUpdateResult != null && _latestUpdateResult.UpdateAvailable)
                {
                    var ev = InstallUpdateRequested;
                    if (ev != null) ev(_latestUpdateResult);
                }
            };
            _aboutUpdateCard.Controls.Add(_installUpdateBtn);

            int detailY = rowY + 37;
            _updateDetailLabel = new Label
            {
                Text = "Your settings, API keys, and .venv stay untouched during updates.",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.8f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(14, detailY),
                Size = new Size(cardW - 122, 18)
            };
            _aboutUpdateCard.Controls.Add(_updateDetailLabel);

            var releasesLink = new FreefallButton
            {
                Text = "GitHub Releases",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleRight,
                Location = new Point(cardW - 108, detailY - 2),
                Size = new Size(94, 22),
                TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi,
                Font = new Font("Segoe UI Semibold", 7.8f)
            };
            releasesLink.Click += delegate
            {
                try { Process.Start(AppUpdater.ReleasesPageUrl); } catch { }
            };
            _aboutUpdateCard.Controls.Add(releasesLink);

            LayoutAboutUpdateRow(false);
            return p;
        }

        public void SetKnownUpdate(UpdateCheckResult result)
        {
            if (result == null) return;
            _latestUpdateResult = result;
            ApplyUpdateResultToAboutUi(result);
        }

        private void LayoutAboutUpdateRow(bool showInstallButton)
        {
            if (_aboutUpdateCard == null || _updateStatusLabel == null || _checkUpdatesBtn == null || _installUpdateBtn == null)
            {
                return;
            }
            int cardW = _aboutUpdateCard.Width;
            int rowY = _checkUpdatesBtn.Top;
            _installUpdateShown = showInstallButton;
            _installUpdateBtn.Visible = showInstallButton;
            _installUpdateBtn.Enabled = showInstallButton;

            _updateStatusLabel.Size = new Size(Math.Max(120, cardW - 28), 20);
            _checkUpdatesBtn.Location = new Point(14, rowY);
            if (_runDoctorBtn != null)
            {
                _runDoctorBtn.Location = new Point(_checkUpdatesBtn.Right + 8, rowY);
            }
            if (showInstallButton)
            {
                _installUpdateBtn.Location = new Point(cardW - 14 - _installUpdateBtn.Width, rowY);
            }
        }

        private void ApplyUpdateResultToAboutUi(UpdateCheckResult res)
        {
            if (IsDisposed || _updateStatusLabel == null) return;
            if (res == null)
            {
                _updateStatusLabel.Text = "Ready to check";
                _updateStatusLabel.ForeColor = FreefallTheme.Ink;
                if (_updateDetailLabel != null)
                {
                    _updateDetailLabel.Text = "Your settings, API keys, and .venv stay untouched during updates.";
                }
                LayoutAboutUpdateRow(false);
                return;
            }

            if (!res.Ok)
            {
                _updateStatusLabel.Text = "Could not check for updates";
                _updateStatusLabel.ForeColor = FreefallTheme.Cutaway;
                if (_updateDetailLabel != null)
                {
                    _updateDetailLabel.Text = string.IsNullOrWhiteSpace(res.Error)
                        ? "Check your internet connection and try again."
                        : res.Error;
                }
                LayoutAboutUpdateRow(false);
                return;
            }

            if (res.UpdateAvailable)
            {
                _updateStatusLabel.Text = "Update available: v" + res.LatestVersion;
                _updateStatusLabel.ForeColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi;
                if (_updateDetailLabel != null)
                {
                    string summary = AppUpdater.SummarizeReleaseNotes(res.ReleaseNotes, 90);
                    string szStr = AppUpdater.FormatSizeMb(res.AssetSizeBytes);
                    if (!string.IsNullOrEmpty(summary) && !string.IsNullOrEmpty(szStr))
                    {
                        _updateDetailLabel.Text = summary + " (" + szStr + ")";
                    }
                    else if (!string.IsNullOrEmpty(summary))
                    {
                        _updateDetailLabel.Text = summary;
                    }
                    else if (!string.IsNullOrEmpty(szStr))
                    {
                        _updateDetailLabel.Text = "Ready to download (" + szStr + ") \u2014 settings and API keys stay untouched.";
                    }
                    else
                    {
                        _updateDetailLabel.Text = "Ready to download and relaunch \u2014 settings stay untouched.";
                    }
                }
                LayoutAboutUpdateRow(true);
            }
            else
            {
                _updateStatusLabel.Text = "Up to date (v" + AppUpdater.CurrentVersion + ")";
                _updateStatusLabel.ForeColor = FreefallTheme.Landed;
                if (_updateDetailLabel != null)
                {
                    string latestNote = !string.IsNullOrEmpty(res.LatestVersion)
                        ? ("Latest GitHub release: v" + res.LatestVersion + ".")
                        : "You are running the latest version of Updraft.";
                    _updateDetailLabel.Text = latestNote;
                }
                LayoutAboutUpdateRow(false);
            }
        }

        private async void CheckForUpdatesInDialogAsync()
        {
            if (_checkingUpdates || IsDisposed) return;
            _checkingUpdates = true;
            if (_checkUpdatesBtn != null) _checkUpdatesBtn.Enabled = false;
            if (_updateStatusLabel != null)
            {
                _updateStatusLabel.Text = "Checking GitHub...";
                _updateStatusLabel.ForeColor = FreefallTheme.Ink2;
            }
            if (_updateDetailLabel != null)
            {
                _updateDetailLabel.Text = "Contacting " + AppUpdater.GitHubRepo + " Releases...";
            }

            try
            {
                UpdateCheckResult res = await AppUpdater.CheckForUpdatesAsync();
                if (IsDisposed) return;
                _latestUpdateResult = res;
                ApplyUpdateResultToAboutUi(res);
                var ev = UpdateChecked;
                if (ev != null) ev(res);
            }
            finally
            {
                _checkingUpdates = false;
                if (!IsDisposed && _checkUpdatesBtn != null)
                {
                    _checkUpdatesBtn.Enabled = true;
                }
            }
        }

        internal bool VerifyAboutTab(out string detail)
        {
            if (_tabPages.Count < 7 || _aboutUpdateCard == null || _autoCheckUpdatesToggle == null ||
                _updateStatusLabel == null || _checkUpdatesBtn == null || _runDoctorBtn == null || _installUpdateBtn == null)
            {
                detail = "About tab update or doctor controls missing";
                return false;
            }
            Panel aboutPage = _tabPages[6];
            if (aboutPage.AutoScroll)
            {
                detail = "About tab unexpectedly enables AutoScroll";
                return false;
            }
            if (_aboutUpdateCard.Right > aboutPage.Width || _aboutUpdateCard.Bottom > aboutPage.Height)
            {
                detail = "About update card overflows tab bounds";
                return false;
            }
            // Verify both default state and update-available state have zero overlap or clipping
            var fakeUpd = new UpdateCheckResult
            {
                Ok = true,
                UpdateAvailable = true,
                CurrentVersion = AppUpdater.CurrentVersion,
                LatestVersion = "0.6.0",
                ReleaseTitle = "v0.6.0",
                ReleaseNotes = "1-click GitHub auto-updater",
                DownloadUrl = "https://github.com/JSamia36/Updraft/releases/download/v0.6.0/Updraft-Windows-Setup.zip",
                AssetName = "Updraft-Windows-Setup.zip",
                AssetSizeBytes = 1500000
            };
            ApplyUpdateResultToAboutUi(fakeUpd);
            if (!_installUpdateShown || !_installUpdateBtn.Enabled ||
                _installUpdateBtn.Right > _aboutUpdateCard.Width - 6 ||
                _checkUpdatesBtn.Right >= _runDoctorBtn.Left ||
                _runDoctorBtn.Right >= _installUpdateBtn.Left ||
                _updateStatusLabel.Bottom > _checkUpdatesBtn.Top)
            {
                detail = "About update/doctor row overlap or clipping when Update Now is shown";
                return false;
            }
            ApplyUpdateResultToAboutUi(null);
            detail = "About tab OK (v" + AppUpdater.CurrentVersion + ", zero clipping)";
            return true;
        }

        private void RunLink(string args)
        {
            if (_brainHost == null || _linkOutput == null) return;
            try
            {
                _linkOutput.Text = _brainHost.RunLinkCommand(args);
            }
            catch (Exception ex)
            {
                _linkOutput.Text = "Error: " + ex.Message;
            }
        }

        private void SaveAndClose()
        {
            string newProvider = _providerBox.Text.Trim();
            string newPointerLane = (_pointerLaneCombo != null && _pointerLaneCombo.SelectedIndex == 1) ? "dexter" : "";
            string newBrainStt = GetSelectedSttSpec();
            string newBrainUrl = _brainUrlBox.Text.Trim();
            bool newAutoStart = _autoStartBrainToggle.Checked;
            string newCaptureMode = _captureModeCombo.SelectedIndex == 1 ? "app" : "screen";
            string newPrivateApp = (_privateAppCombo.SelectedItem ?? "").Trim();
            if (newPrivateApp == "(None)") newPrivateApp = "";

            string newThemeMode = "dark";
            if (_themeCombo != null)
            {
                if (_themeCombo.SelectedIndex == 1) newThemeMode = "light";
                else if (_themeCombo.SelectedIndex == 2) newThemeMode = "system";
            }
            bool newAcrylic = _acrylicToggle == null || _acrylicToggle.Checked;

            bool keysChanged = false;
            foreach (var kv in _keyBoxes)
            {
                string val = kv.Value.Text.Trim();
                if (!string.IsNullOrEmpty(val))
                {
                    if (val == "-") _keys.Remove(kv.Key);
                    else _keys[kv.Key] = val;
                    keysChanged = true;
                }
                else if (_clearedKeys.Contains(kv.Key))
                {
                    if (_keys.Remove(kv.Key)) keysChanged = true;
                }
            }

            if (newProvider != _settings.Provider ||
                !string.Equals(newPointerLane, _settings.PointerLane ?? "", StringComparison.OrdinalIgnoreCase) ||
                newBrainStt != _settings.BrainSttSpec ||
                newBrainUrl != _settings.BrainUrl ||
                newAutoStart != _settings.AutoStartBrain ||
                newCaptureMode != _settings.CaptureMode ||
                newPrivateApp != _settings.PrivateApp ||
                keysChanged)
            {
                RestartBrainNeeded = true;
            }

            _settings.ThemeMode = newThemeMode;
            _settings.AcrylicBackdrop = newAcrylic;
            _settings.PointerLane = newPointerLane;
            _settings.CaptureMode = newCaptureMode;
            _settings.PrivateApp = newPrivateApp;
            int dispIdx = _captureDisplayCombo != null ? _captureDisplayCombo.SelectedIndex : 0;
            _settings.CaptureDisplayId = (dispIdx >= 0 && dispIdx < _displayIds.Count) ? _displayIds[dispIdx] : 0;
            if (_askMonitorToggle != null) _settings.AskMonitorBeforeCapture = _askMonitorToggle.Checked;
            _settings.ShowBuddy = _showBuddyToggle.Checked;
            _settings.FollowCursor = _followCursorToggle.Checked;
            if (_showMiniHudToggle != null) _settings.ShowMiniHud = _showMiniHudToggle.Checked;
            _settings.ShareUserInk = _shareInkToggle.Checked;
            _settings.LetModelSeeFreefall = _letModelSeeToggle.Checked;

            if (_autoStartWindowsToggle != null && _autoStartWindowsToggle.Checked != _initialAutoStartWindows)
            {
                SecureConfig.SetAutoStart(_autoStartWindowsToggle.Checked, Application.ExecutablePath);
            }

            _settings.Provider = string.IsNullOrEmpty(newProvider) ? "chatgpt:" : newProvider;
            _settings.LiveProvider = _liveProviderBox.Text.Trim();
            _settings.AutoStartBrain = newAutoStart;
            _settings.BrainUrl = newBrainUrl;

            bool isSapiSpec = string.Equals(newBrainStt, "windows:sapi", StringComparison.OrdinalIgnoreCase);
            _settings.SttMode = (_sttModeCombo.SelectedIndex == 1 || isSapiSpec) ? "local" : "brain";
            _settings.BrainSttSpec = string.IsNullOrEmpty(newBrainStt) ? "whisper:base.en" : newBrainStt;
            _settings.MicDevice = _micCombo.SelectedIndex <= 0 ? "" : (_micCombo.SelectedItem ?? "");
            if (_handsFreeToggle != null) _settings.HandsFreeEnabled = _handsFreeToggle.Checked;
            if (_wakeWordOnlyToggle != null) _settings.WakeWordOnly = _wakeWordOnlyToggle.Checked;
            if (_followUpToggle != null) _settings.FollowUpListenSec = _followUpToggle.Checked ? 4 : 0;
            if (_vadSensSlider != null) _settings.VadSensitivity = Math.Max(1, Math.Min(10, _vadSensSlider.Value));
            if (_macrosDirty && _editingMacros != null)
            {
                MacroStore.Save(_editingMacros);
            }
            bool elKeyChanged = false;
            if (_elApiKeyBox != null)
            {
                string elVal = _elApiKeyBox.Text.Trim();
                if (!string.IsNullOrEmpty(elVal))
                {
                    if (elVal == "-")
                    {
                        _keys.Remove("ELEVENLABS_API_KEY");
                        _settings.ElevenLabsApiKey = "";
                        _settings.ElevenLabsApiKeyEnc = "";
                    }
                    else
                    {
                        _keys["ELEVENLABS_API_KEY"] = elVal;
                        _settings.ElevenLabsApiKey = "";
                        _settings.ElevenLabsApiKeyEnc = "";
                    }
                    elKeyChanged = true;
                }
                else if (_clearedKeys.Contains("ELEVENLABS_API_KEY"))
                {
                    if (_keys.Remove("ELEVENLABS_API_KEY")) elKeyChanged = true;
                    _settings.ElevenLabsApiKey = "";
                    _settings.ElevenLabsApiKeyEnc = "";
                }
            }

            _settings.TtsEnabled = _ttsToggle.Checked;
            _settings.SoundCuesEnabled = _soundCuesToggle.Checked;
            string chosenVoiceEngine = GetSelectedTtsEngineKey();
            if (elKeyChanged && _keys.ContainsKey("ELEVENLABS_API_KEY") && !string.IsNullOrWhiteSpace(_keys["ELEVENLABS_API_KEY"]) && chosenVoiceEngine == "windows")
            {
                chosenVoiceEngine = "elevenlabs";
            }
            _settings.VoiceEngine = chosenVoiceEngine;
            _settings.NeuralVoiceId = NeuralTts.NormalizeVoiceId(_selectedNeuralVoiceId);
            if (chosenVoiceEngine == "windows" || chosenVoiceEngine == "openai")
            {
                _settings.VoiceName = _voiceNameCombo.SelectedIndex <= 0 ? "" : (_voiceNameCombo.SelectedItem ?? "");
            }
            _settings.VoiceRate = _voiceRateSlider.Value;
            string elVoiceId = ElevenLabsTts.NormalizeVoiceId(_elVoiceIdBox != null ? _elVoiceIdBox.Text : _settings.ElevenLabsVoiceId);
            string elVoiceName = "Custom";
            for (int i = 0; i < _elVoices.Count; i++)
            {
                if (string.Equals(_elVoices[i].VoiceId, elVoiceId, StringComparison.OrdinalIgnoreCase))
                {
                    elVoiceName = _elVoices[i].Name;
                    break;
                }
            }
            _settings.ElevenLabsVoiceId = elVoiceId;
            _settings.ElevenLabsVoiceName = elVoiceName;
            _settings.ElevenLabsModelId = GetSelectedElevenLabsModelId();

            _settings.Speed = _selectedSpeed;
            _settings.Confirmations = _confirmToggle.Checked;
            _settings.CountdownSec = Math.Max(1, Math.Min(10, _countdownCombo.SelectedIndex + 1));
            _settings.PointerTolerance = _selectedTolerance;
            _settings.DriveConsent = _driveToggle.Checked;
            if (_pttHotkeyCombo != null && !string.IsNullOrWhiteSpace(_pttHotkeyCombo.SelectedItem))
            {
                _settings.PttHotkey = SecureConfig.NormalizePttHotkey(_pttHotkeyCombo.SelectedItem);
            }
            if (_autoCheckUpdatesToggle != null) _settings.AutoCheckUpdates = _autoCheckUpdatesToggle.Checked;

            SecureConfig.SaveSettings(_settings);
            if (keysChanged || elKeyChanged) SecureConfig.SaveKeys(_keys);

            DialogResult = DialogResult.OK;
            Close();
        }

        public static void PopulateRunningApps(DarkComboBox combo, string savedApp)
        {
            combo.ClearItems();
            var names = new List<string>();
            if (!string.IsNullOrWhiteSpace(savedApp)) names.Add(savedApp.Trim());
            try
            {
                var wins = Win32.ListVisibleAppWindows();
                for (int i = 0; i < wins.Count; i++)
                {
                    string pn = (wins[i].ProcessName ?? "").Trim();
                    if (!string.IsNullOrEmpty(pn) && !names.Contains(pn))
                    {
                        names.Add(pn);
                    }
                }
            }
            catch { }

            if (names.Count == 0)
            {
                combo.AddItem("(None)");
                combo.SetSelectedIndexSilent(0);
                return;
            }
            foreach (string n in names) combo.AddItem(n);
            int idx = string.IsNullOrWhiteSpace(savedApp) ? 0 : names.IndexOf(savedApp.Trim());
            combo.SetSelectedIndexSilent(idx >= 0 ? idx : 0);
        }

        private static Panel MakeTabPanel(Size sz)
        {
            return new Panel
            {
                Location = new Point(0, 0),
                Size = sz,
                BackColor = FreefallTheme.Surface,
                AutoScroll = false
            };
        }

        private static void AddSectionLabel(Control parent, string text, ref int y)
        {
            parent.Controls.Add(new Label
            {
                Text = text,
                ForeColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI Semibold", 7.6f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(2, y)
            });
            y += 19;
        }

        private static Label AddFieldLabel(Control parent, string text, int x, int y)
        {
            var lbl = new Label
            {
                Text = text,
                ForeColor = FreefallTheme.Ink2,
                BackColor = (parent is RoundedPanel) ? ((RoundedPanel)parent).FillColor : FreefallTheme.Surface,
                Font = new Font("Segoe UI", 8.5f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(x, y)
            };
            parent.Controls.Add(lbl);
            return lbl;
        }

        private static DarkTextField AddDarkField(Control parent, int x, int y, int w, string value, string placeholder)
        {
            var tf = new DarkTextField
            {
                Location = new Point(x, y),
                Size = new Size(w, 25),
                Text = value ?? "",
                PlaceholderText = placeholder ?? "",
                Font = new Font("Consolas", 8.2f)
            };
            parent.Controls.Add(tf);
            return tf;
        }

        private static FreefallToggleSwitch AddToggleRow(Control parent, string title, string subtitle, bool initial, ref int y, Color? titleColor = null, int rowStep = 40)
        {
            Label ignored;
            return AddToggleRow(parent, title, subtitle, initial, ref y, titleColor, rowStep, out ignored);
        }

        private static FreefallToggleSwitch AddToggleRow(Control parent, string title, string subtitle, bool initial, ref int y, Color? titleColor, int rowStep, out Label subtitleLabel)
        {
            Color bg = (parent is RoundedPanel) ? ((RoundedPanel)parent).FillColor : FreefallTheme.Surface;
            parent.Controls.Add(new Label
            {
                Text = title,
                ForeColor = titleColor.HasValue ? titleColor.Value : FreefallTheme.Ink,
                BackColor = bg,
                Font = new Font("Segoe UI Semibold", 8.6f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(14, y)
            });
            subtitleLabel = new Label
            {
                Text = subtitle,
                ForeColor = FreefallTheme.Ink2,
                BackColor = bg,
                Font = new Font("Segoe UI", 7.8f),
                UseMnemonic = false,
                Location = new Point(14, y + 16),
                Size = new Size(parent.Width - 80, 17)
            };
            parent.Controls.Add(subtitleLabel);
            var sw = new FreefallToggleSwitch
            {
                Location = new Point(parent.Width - 52, y + 6),
                Checked = initial
            };
            parent.Controls.Add(sw);
            y += rowStep;
            return sw;
        }

        private static void AddMiniActionBtn(Control parent, string text, int x, int y, int w, Color bg, Color fg, EventHandler click)
        {
            var b = new FreefallButton
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(w, 25),
                CornerRadius = 7,
                FillColor = bg,
                TextColor = fg,
                Font = new Font("Segoe UI Semibold", 8.0f)
            };
            b.Click += click;
            parent.Controls.Add(b);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_testVoiceEngine != null)
            {
                _testVoiceEngine.Dispose();
                _testVoiceEngine = null;
            }
            if (_testElevenLabs != null)
            {
                _testElevenLabs.Dispose();
                _testElevenLabs = null;
            }
            if (_testNeuralTts != null)
            {
                _testNeuralTts.Dispose();
                _testNeuralTts = null;
            }
            _toolTip.Dispose();
            if (_windowIcon != null) _windowIcon.Dispose();
            base.OnFormClosing(e);
        }
    }

    // =========================================================================
    // 3. ShareConsentDialog — ShareView.swift parity with tight dynamic height
    // =========================================================================
    public sealed class ShareConsentDialog : Form
    {
        private static readonly string[][] SttPresets = new[]
        {
            new[] { "whisper:base.en (Recommended \u00B7 ~280ms)", "whisper:base.en" },
            new[] { "whisper:distil-small.en (High Accuracy \u00B7 ~400ms)", "whisper:distil-small.en" },
            new[] { "whisper:tiny.en (Fastest \u00B7 ~150ms)", "whisper:tiny.en" },
            new[] { "whisper:small.en (Studio Local \u00B7 ~600ms)", "whisper:small.en" },
            new[] { "openai:gpt-4o-mini-transcribe (Cloud \u00B7 OpenAI Key)", "openai:gpt-4o-mini-transcribe" },
            new[] { "windows:sapi (Offline Legacy)", "windows:sapi" }
        };

        private readonly AppSettings _settings;
        private readonly List<string> _recipients;
        private readonly Label _sendingPreview;
        private readonly Panel _privateRow;
        private readonly DarkComboBox _appCombo;
        private readonly FreefallButton _acceptBtn;
        private readonly FreefallButton _switchModeBtn;
        private readonly FreefallButton _cancelBtn;
        private readonly Icon _windowIcon;
        private bool _usePrivate;

        public ShareConsentDialog(AppSettings settings, IList<string> recipients, IList<string> newRecipients)
        {
            _settings = settings ?? new AppSettings();
            _recipients = recipients != null ? new List<string>(recipients) : new List<string>();
            _usePrivate = string.Equals(_settings.CaptureMode, "app", StringComparison.OrdinalIgnoreCase);

            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Before Updraft starts";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);
            ClientSize = new Size(480, 240);

            _windowIcon = DropIconFactory.CreateIcon(false);
            Icon = _windowIcon;

            MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);

            var logo = new Panel { Location = new Point(24, 22), Size = new Size(26, 26), BackColor = FreefallTheme.Surface };
            logo.Paint += (s, e) => FreefallGfx.PaintDropMark(e.Graphics, new RectangleF(1, 1, 24, 24));
            logo.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            Controls.Add(logo);

            var heading = new Label
            {
                Text = "Before Updraft starts",
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI Semibold", 12.6f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(58, 22)
            };
            heading.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            Controls.Add(heading);

            int y = 58;
            string bodyText = DisclosureHelper.FirstRunText(_recipients);
            Size bodySz = TextRenderer.MeasureText(bodyText, new Font("Segoe UI", 9.1f), new Size(432, 100), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            int bodyH = Math.Max(22, bodySz.Height + 4);
            Controls.Add(new Label
            {
                Text = bodyText,
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI", 9.1f),
                UseMnemonic = false,
                Location = new Point(24, y),
                Size = new Size(432, bodyH)
            });
            y += bodyH + 6;

            string newLine = DisclosureHelper.NewRecipientsLine(newRecipients);
            if (!string.IsNullOrEmpty(newLine))
            {
                Controls.Add(new Label
                {
                    Text = newLine,
                    ForeColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi,
                    Font = new Font("Segoe UI Semibold", 8.6f),
                    UseMnemonic = false,
                    Location = new Point(24, y),
                    Size = new Size(432, 20)
                });
                y += 24;
            }

            _privateRow = new Panel
            {
                Location = new Point(24, y),
                Size = new Size(432, 32),
                BackColor = FreefallTheme.Surface,
                Visible = _usePrivate
            };
            _privateRow.Controls.Add(new Label
            {
                Text = "App to share:",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.5f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(0, 6)
            });
            _appCombo = new DarkComboBox { Location = new Point(92, 2), Size = new Size(230, 26) };
            SettingsDialog.PopulateRunningApps(_appCombo, _settings.PrivateApp);
            _appCombo.SelectedIndexChanged += delegate { UpdatePreview(); };
            _privateRow.Controls.Add(_appCombo);
            Controls.Add(_privateRow);

            _sendingPreview = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.3f),
                UseMnemonic = false,
                Location = new Point(24, y),
                Size = new Size(432, 32)
            };
            Controls.Add(_sendingPreview);

            _acceptBtn = new FreefallButton
            {
                Text = "I understand",
                Size = new Size(116, 30),
                CornerRadius = 7,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.7f)
            };
            _acceptBtn.Click += delegate { AcceptConsent(); };

            _switchModeBtn = new FreefallButton
            {
                Text = _usePrivate ? "Share whole screen" : "Use Private mode instead",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleLeft,
                Size = new Size(178, 30),
                TextColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.5f)
            };
            _switchModeBtn.Click += delegate
            {
                _usePrivate = !_usePrivate;
                UpdatePreview();
            };

            _cancelBtn = new FreefallButton
            {
                Text = "Cancel",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleRight,
                Size = new Size(58, 30),
                TextColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI", 8.5f),
                DialogResult = DialogResult.Cancel
            };
            _cancelBtn.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(_acceptBtn);
            Controls.Add(_switchModeBtn);
            Controls.Add(_cancelBtn);

            AcceptButton = _acceptBtn;
            CancelButton = _cancelBtn;

            UpdatePreview();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, _settings.AcrylicBackdrop, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        private void UpdatePreview()
        {
            _privateRow.Visible = _usePrivate;
            string app = (_appCombo.SelectedItem ?? "").Trim();
            if (app == "(None)") app = "";

            if (_usePrivate)
            {
                _sendingPreview.Text = DisclosureHelper.IndicatorText("app", app, _recipients, false) + ".";
                _switchModeBtn.Text = "Share whole screen";
                _acceptBtn.Enabled = !string.IsNullOrEmpty(app);
            }
            else
            {
                _sendingPreview.Text = DisclosureHelper.PrivateModeHint;
                _switchModeBtn.Text = "Use Private mode instead";
                _acceptBtn.Enabled = true;
            }

            Size prevSz = TextRenderer.MeasureText(_sendingPreview.Text, _sendingPreview.Font, new Size(432, 80), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            int prevH = Math.Max(18, prevSz.Height + 4);
            _sendingPreview.Location = new Point(24, _usePrivate ? (_privateRow.Bottom + 6) : _privateRow.Top);
            _sendingPreview.Size = new Size(432, prevH);

            int btnY = _sendingPreview.Bottom + 14;
            _acceptBtn.Location = new Point(24, btnY);
            _switchModeBtn.Location = new Point(150, btnY);
            _cancelBtn.Location = new Point(ClientSize.Width - 82, btnY);

            ClientSize = new Size(480, btnY + 52);
            Invalidate();
        }

        private void AcceptConsent()
        {
            _settings.CaptureMode = _usePrivate ? "app" : "screen";
            if (_usePrivate)
            {
                string app = (_appCombo.SelectedItem ?? "").Trim();
                if (app != "(None)") _settings.PrivateApp = app;
            }
            DisclosureHelper.RecordConsent(_settings, _recipients);
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_windowIcon != null) _windowIcon.Dispose();
            base.OnFormClosing(e);
        }
    }

    // =========================================================================
    // 4. HistoryDialog — Frameless dark HistoryView.swift parity + 6-clock bars
    // =========================================================================
    public sealed class HistoryDialog : Form
    {
        private static readonly string[] ClockNames = new[] { "See", "Send", "Think", "Act", "App", "Check" };
        private static Color[] GetClockColors()
        {
            return new[]
            {
                FreefallTheme.Ink3,
                Color.FromArgb(145, FreefallTheme.Ink3),
                FreefallTheme.Canopy,
                Color.FromArgb(165, FreefallTheme.CanopyHi),
                FreefallTheme.Sky,
                Color.FromArgb(125, FreefallTheme.Sky)
            };
        }

        private readonly List<HistoryEntry> _entries;
        private readonly Icon _windowIcon;
        private readonly DarkTextField _searchBox;
        private readonly FreefallButton _savedBoardsBtn;
        private ContextMenuStrip _savedBoardsMenu;
        private readonly HistorySidebarList _listControl;
        private readonly Label _titleLabel;
        private readonly Label _metaLabel;
        private readonly RoundedPanel _notesCard;
        private readonly Label _notesLabel;
        private readonly Panel _legendPanel;
        private readonly Panel _topInfo;
        private readonly StepTimelineCanvas _stepsCanvas;
        private readonly FreefallButton _replayBtn;
        private readonly FreefallButton _copyBtn;
        private readonly FreefallButton _clearBtn;
        private readonly ToolTip _toolTip = new ToolTip();
        private HistoryEntry _selected;

        public event Action<string> ReplayRequested;
        public event Action HistoryCleared;
        public event Action<SavedBoardSession> OpenBoardSessionRequested;

        public HistoryDialog(IList<HistoryEntry> entries, string initialEntryId = null, bool visibleToCapture = true)
        {
            _entries = entries != null ? new List<HistoryEntry>(entries) : new List<HistoryEntry>();

            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Updraft History";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);
            ClientSize = new Size(820, 566);

            _windowIcon = DropIconFactory.CreateIcon(false);
            Icon = _windowIcon;

            const int titleBarH = 36;
            int bodyH = ClientSize.Height - titleBarH;

            var titleBar = DialogChromeHelper.BuildFramelessTitleBar(this, "Updraft History", ClientSize.Width, delegate { Close(); });

            // Left sidebar
            var sidebar = new Panel
            {
                Location = new Point(0, titleBarH),
                Size = new Size(248, bodyH),
                BackColor = FreefallTheme.SurfaceSunken,
                Padding = new Padding(10)
            };

            _searchBox = new DarkTextField
            {
                Location = new Point(10, 10),
                Size = new Size(228, 30),
                CornerRadius = 8,
                PlaceholderText = "Search tasks...",
                Font = new Font("Segoe UI", 8.6f)
            };
            _searchBox.SetFieldFillColor(FreefallTheme.Surface);
            _searchBox.TextChanged += delegate { ApplyFilter(); };

            int savedBoardCount = 0;
            try
            {
                var boards = BoardHistoryStore.Load();
                savedBoardCount = boards != null ? boards.Count : 0;
            }
            catch { }

            _savedBoardsBtn = new FreefallButton
            {
                Text = savedBoardCount > 0
                    ? ("Saved Boards (" + savedBoardCount.ToString(CultureInfo.InvariantCulture) + ") \u25BE")
                    : "Saved Boards \u25BE",
                Location = new Point(10, 46),
                Size = new Size(228, 26),
                CornerRadius = 8,
                FillColor = savedBoardCount > 0 ? FreefallTheme.SkySoft : FreefallTheme.SurfaceElevated,
                TextColor = savedBoardCount > 0 ? (FreefallTheme.IsLight ? FreefallTheme.SkyDark : FreefallTheme.Sky) : FreefallTheme.Ink2,
                BorderColor = savedBoardCount > 0 ? Color.FromArgb(120, FreefallTheme.Sky) : FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.0f)
            };
            _savedBoardsBtn.Click += delegate { OpenSavedBoardsMenu(); };
            _toolTip.SetToolTip(_savedBoardsBtn, "Browse and reopen saved Updraft Board visual lessons");

            _listControl = new HistorySidebarList
            {
                Location = new Point(10, 78),
                Size = new Size(228, bodyH - 88)
            };
            _listControl.EntrySelected += entry => SelectEntry(entry);

            sidebar.Controls.Add(_searchBox);
            sidebar.Controls.Add(_savedBoardsBtn);
            sidebar.Controls.Add(_listControl);

            var divider = new Panel
            {
                Location = new Point(248, titleBarH),
                Size = new Size(1, bodyH),
                BackColor = FreefallTheme.Hairline
            };

            // Right detail panel
            int detailW = ClientSize.Width - 249;
            var detail = new Panel
            {
                Location = new Point(249, titleBarH),
                Size = new Size(detailW, bodyH),
                BackColor = FreefallTheme.Surface,
                Padding = new Padding(20, 14, 20, 12)
            };

            int innerW = detailW - 40;
            _topInfo = new Panel
            {
                Location = new Point(20, 14),
                Size = new Size(innerW, 114),
                BackColor = FreefallTheme.Surface
            };

            _titleLabel = new Label
            {
                Text = "No tasks yet",
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI Semibold", 13.0f),
                Location = new Point(0, 0),
                Size = new Size(innerW, 24),
                AutoEllipsis = true,
                UseMnemonic = false
            };

            _metaLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.3f),
                Location = new Point(0, 26),
                Size = new Size(innerW, 18),
                UseMnemonic = false
            };

            // Rounded SurfaceSunken notes card (HistoryView.swift:81-85)
            _notesCard = new RoundedPanel
            {
                Location = new Point(0, 50),
                Size = new Size(innerW, 34),
                CornerRadius = 10,
                FillColor = FreefallTheme.SurfaceSunken,
                BorderColor = FreefallTheme.Hairline,
                Visible = false
            };
            _notesLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.2f),
                Location = new Point(10, 8),
                Size = new Size(innerW - 20, 18),
                UseMnemonic = false
            };
            _notesCard.Controls.Add(_notesLabel);

            _legendPanel = new Panel
            {
                Location = new Point(0, 52),
                Size = new Size(innerW, 22),
                BackColor = FreefallTheme.Surface
            };
            _legendPanel.Paint += PaintLegend;

            _topInfo.Controls.Add(_titleLabel);
            _topInfo.Controls.Add(_metaLabel);
            _topInfo.Controls.Add(_notesCard);
            _topInfo.Controls.Add(_legendPanel);

            int footerH = 44;
            var footer = new Panel
            {
                Location = new Point(20, bodyH - footerH - 8),
                Size = new Size(innerW, footerH),
                BackColor = FreefallTheme.Surface
            };

            // SecondaryButton styling for Replay & Copy log (HistoryView.swift:94-102)
            _replayBtn = new FreefallButton
            {
                Text = "Replay in Dry-run",
                Icon = FreefallIconGlyph.Play,
                IconSize = 11,
                Location = new Point(0, 8),
                Size = new Size(144, 28),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.3f),
                Enabled = false
            };
            _replayBtn.Click += delegate
            {
                if (_selected != null && !string.IsNullOrWhiteSpace(_selected.Title))
                {
                    var ev = ReplayRequested;
                    if (ev != null) ev(_selected.Title);
                }
            };

            _copyBtn = new FreefallButton
            {
                Text = "Copy Log",
                Icon = FreefallIconGlyph.Copy,
                IconSize = 11,
                Location = new Point(152, 8),
                Size = new Size(98, 28),
                CornerRadius = 7,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.3f),
                Enabled = false
            };
            _copyBtn.Click += delegate { CopySelectedLog(); };

            _clearBtn = new FreefallButton
            {
                Text = "Clear History",
                Icon = FreefallIconGlyph.Trash,
                IconSize = 11,
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleRight,
                Location = new Point(innerW - 110, 8),
                Size = new Size(110, 28),
                TextColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI", 8.2f),
                Enabled = _entries.Count > 0
            };
            _clearBtn.Click += delegate
            {
                if (_entries.Count == 0) return;
                _entries.Clear();
                HistoryStore.Save(_entries);
                var ev = HistoryCleared;
                if (ev != null) ev();
                ApplyFilter(null);
            };

            footer.Controls.Add(_replayBtn);
            footer.Controls.Add(_copyBtn);
            footer.Controls.Add(_clearBtn);

            _stepsCanvas = new StepTimelineCanvas(_toolTip)
            {
                Location = new Point(20, _topInfo.Bottom + 4),
                Size = new Size(innerW, Math.Max(100, footer.Top - _topInfo.Bottom - 8))
            };

            detail.Controls.Add(_topInfo);
            detail.Controls.Add(_stepsCanvas);
            detail.Controls.Add(footer);

            Controls.Add(titleBar);
            Controls.Add(sidebar);
            Controls.Add(divider);
            Controls.Add(detail);

            ApplyFilter(initialEntryId);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        private void ApplyFilter(string preferId = null)
        {
            string q = (_searchBox.Text ?? "").Trim();
            var filtered = new List<HistoryEntry>();
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (e == null) continue;
                if (string.IsNullOrEmpty(q) || (e.Title ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    filtered.Add(e);
                }
            }

            HistoryEntry pick = null;
            string targetId = preferId ?? (_selected != null ? _selected.Id : null);
            if (!string.IsNullOrEmpty(targetId))
            {
                for (int i = 0; i < filtered.Count; i++)
                {
                    if (filtered[i].Id == targetId) { pick = filtered[i]; break; }
                }
            }
            if (pick == null && filtered.Count > 0) pick = filtered[0];

            _clearBtn.Enabled = _entries.Count > 0;
            _listControl.SetEntries(filtered, pick != null ? pick.Id : null);
            SelectEntry(pick);
        }

        private void SelectEntry(HistoryEntry entry)
        {
            _selected = entry;
            if (entry == null)
            {
                _titleLabel.Text = string.IsNullOrWhiteSpace(_searchBox.Text) ? "No tasks yet" : "No tasks match your search";
                _metaLabel.Text = "Ask Updraft to do something and your runs + 6-clock timings will appear here.";
                _notesCard.Visible = false;
                LayoutTopDetail(false);
                _stepsCanvas.SetEntry(null);
                _replayBtn.Enabled = false;
                _copyBtn.Enabled = false;
                return;
            }

            _titleLabel.Text = string.IsNullOrWhiteSpace(entry.Title) ? "(Untitled task)" : entry.Title;
            DateTime local = entry.StartedUtc.ToLocalTime();
            string day = local.Date == DateTime.Today ? "Today"
                : local.Date == DateTime.Today.AddDays(-1) ? "Yesterday"
                : local.ToString("MMM d", CultureInfo.InvariantCulture);

            double waitedMs = 0.0;
            if (entry.Steps != null)
            {
                for (int i = 0; i < entry.Steps.Count; i++)
                {
                    if (entry.Steps[i].WaitedMs.HasValue) waitedMs += entry.Steps[i].WaitedMs.Value;
                }
            }

            string modeName = string.IsNullOrEmpty(entry.Mode) ? "Guide" : (char.ToUpperInvariant(entry.Mode[0]) + entry.Mode.Substring(1));
            int count = entry.Steps != null ? entry.Steps.Count : 0;
            string meta = string.Format(
                CultureInfo.InvariantCulture,
                "{0} {1} \u00B7 {2} \u00B7 {3} action{4} \u00B7 {5:0.0} s",
                day,
                local.ToString("HH:mm", CultureInfo.InvariantCulture),
                modeName,
                count,
                count == 1 ? "" : "s",
                entry.DurationSec
            );
            if (waitedMs > 0.0)
            {
                meta += string.Format(CultureInfo.InvariantCulture, ", {0:0.0} s waiting for you", waitedMs / 1000.0);
            }
            _metaLabel.Text = meta;

            bool hasNotes = entry.Notes != null && entry.Notes.Count > 0;
            if (hasNotes)
            {
                string notesText = string.Join("  ", entry.Notes.ToArray());
                _notesLabel.Text = notesText;
                Size nSz = TextRenderer.MeasureText(notesText, _notesLabel.Font, new Size(_notesCard.Width - 20, 80), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
                int nh = Math.Max(18, Math.Min(52, nSz.Height + 2));
                _notesLabel.Size = new Size(_notesCard.Width - 20, nh);
                _notesCard.Size = new Size(_topInfo.Width, nh + 16);
                _notesCard.Visible = true;
            }
            else
            {
                _notesCard.Visible = false;
            }
            LayoutTopDetail(hasNotes);

            _stepsCanvas.SetEntry(entry);
            _replayBtn.Enabled = !string.IsNullOrWhiteSpace(entry.Title);
            _copyBtn.Enabled = true;
        }

        private void LayoutTopDetail(bool hasNotes)
        {
            int legendY = hasNotes ? (_notesCard.Bottom + 10) : 52;
            _legendPanel.Location = new Point(0, legendY);
            _topInfo.Height = _legendPanel.Bottom + 4;
            int footerTop = _stepsCanvas.Parent != null ? (_stepsCanvas.Parent.Height - 52) : 460;
            _stepsCanvas.Location = new Point(20, _topInfo.Bottom + 4);
            _stepsCanvas.Size = new Size(_topInfo.Width, Math.Max(80, footerTop - _topInfo.Bottom - 8));
        }

        private void CopySelectedLog()
        {
            if (_selected == null) return;
            var sb = new StringBuilder();
            sb.AppendLine("# " + (_selected.Title ?? ""));
            if (_selected.Steps != null)
            {
                for (int i = 0; i < _selected.Steps.Count; i++)
                {
                    var s = _selected.Steps[i];
                    sb.AppendFormat(CultureInfo.InvariantCulture, "{0}\t{1:0.00} s\r\n", s.Line ?? s.Text ?? "", s.TotalMs / 1000.0);
                }
            }
            try
            {
                Clipboard.SetText(sb.ToString());
                _copyBtn.Text = "Copied!";
                var t = new Timer { Interval = 1400 };
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    if (!IsDisposed) _copyBtn.Text = "Copy Log";
                };
                t.Start();
            }
            catch { }
        }

        private static void PaintLegend(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            float x = 0f;
            Color[] clockColors = GetClockColors();
            using (var font = new Font("Segoe UI", 7.8f))
            using (var tbr = new SolidBrush(FreefallTheme.Ink2))
            {
                for (int i = 0; i < ClockNames.Length; i++)
                {
                    using (var p = FreefallGfx.RoundedRect(new RectangleF(x, 6f, 9f, 9f), 2f))
                    using (var br = new SolidBrush(clockColors[i]))
                    {
                        g.FillPath(br, p);
                    }
                    x += 13f;
                    g.DrawString(ClockNames[i], font, tbr, x, 3f);
                    x += g.MeasureString(ClockNames[i], font).Width + 10f;
                }
                DrawAmberHatch(g, new RectangleF(x, 6f, 9f, 9f));
                x += 13f;
                g.DrawString("Waited for you", font, tbr, x, 3f);
            }
        }

        internal static void DrawAmberHatch(Graphics g, RectangleF r)
        {
            var st = g.Save();
            try
            {
                using (var clip = FreefallGfx.RoundedRect(r, 2f))
                {
                    g.SetClip(clip);
                    using (var bg = new SolidBrush(Color.FromArgb(65, FreefallTheme.Hold)))
                    {
                        g.FillRectangle(bg, r);
                    }
                    using (var pen = new Pen(FreefallTheme.Hold, 1.4f))
                    {
                        for (float x = r.X - r.Height; x < r.Right + r.Height; x += 4f)
                        {
                            g.DrawLine(pen, x, r.Bottom, x + r.Height, r.Y);
                        }
                    }
                }
            }
            finally
            {
                g.Restore(st);
            }
        }

        private void OpenSavedBoardsMenu()
        {
            if (_savedBoardsMenu != null)
            {
                try { _savedBoardsMenu.Dispose(); } catch { }
                _savedBoardsMenu = null;
            }
            _savedBoardsMenu = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink,
                ShowImageMargin = false,
                ShowCheckMargin = false,
                Font = new Font("Segoe UI", 8.3f)
            };
            List<SavedBoardSession> sessions = BoardHistoryStore.Load();
            if (sessions == null || sessions.Count == 0)
            {
                _savedBoardsMenu.Items.Add(new ToolStripMenuItem("No saved board lessons yet")
                {
                    Enabled = false,
                    BackColor = FreefallTheme.SurfaceElevated,
                    ForeColor = FreefallTheme.Ink3
                });
            }
            else
            {
                int limit = Math.Min(15, sessions.Count);
                for (int i = 0; i < limit; i++)
                {
                    SavedBoardSession sess = sessions[i];
                    if (sess == null) continue;
                    string lbl = WhiteboardForm.FormatSavedBoardLabel(sess).Replace("&", "&&");
                    var mi = new ToolStripMenuItem(lbl)
                    {
                        BackColor = FreefallTheme.SurfaceElevated,
                        ForeColor = FreefallTheme.Ink
                    };
                    mi.Click += delegate
                    {
                        var ev = OpenBoardSessionRequested;
                        if (ev != null) ev(sess);
                        Close();
                    };
                    _savedBoardsMenu.Items.Add(mi);
                }
            }
            _savedBoardsMenu.Show(_savedBoardsBtn, new Point(0, _savedBoardsBtn.Height + 3));
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_savedBoardsMenu != null)
            {
                try { _savedBoardsMenu.Dispose(); } catch { }
                _savedBoardsMenu = null;
            }
            _toolTip.Dispose();
            if (_windowIcon != null) _windowIcon.Dispose();
            base.OnFormClosing(e);
        }

        private sealed class HistorySidebarList : Panel
        {
            private sealed class RowItem
            {
                public bool IsHeader;
                public string HeaderText;
                public HistoryEntry Entry;
                public Rectangle Bounds;
            }

            private readonly List<RowItem> _rows = new List<RowItem>();
            private string _selectedId;
            private int _hoverIdx = -1;

            public event Action<HistoryEntry> EntrySelected;

            public HistorySidebarList()
            {
                DoubleBuffered = true;
                AutoScroll = true;
                BackColor = FreefallTheme.SurfaceSunken;
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                FreefallGfx.ApplyScrollbarTheme(Handle);
            }

            public void SetEntries(List<HistoryEntry> entries, string selectedId)
            {
                _selectedId = selectedId;
                _rows.Clear();

                var today = new List<HistoryEntry>();
                var yesterday = new List<HistoryEntry>();
                var earlier = new List<HistoryEntry>();
                for (int i = 0; i < entries.Count; i++)
                {
                    DateTime d = entries[i].StartedUtc.ToLocalTime().Date;
                    if (d == DateTime.Today) today.Add(entries[i]);
                    else if (d == DateTime.Today.AddDays(-1)) yesterday.Add(entries[i]);
                    else earlier.Add(entries[i]);
                }

                int y = 2;
                AddGroup("TODAY", today, ref y);
                AddGroup("YESTERDAY", yesterday, ref y);
                AddGroup("EARLIER", earlier, ref y);
                AutoScrollMinSize = new Size(0, y + 10);
                Invalidate();
            }

            private void AddGroup(string label, List<HistoryEntry> list, ref int y)
            {
                if (list.Count == 0) return;
                _rows.Add(new RowItem { IsHeader = true, HeaderText = label, Bounds = new Rectangle(0, y, 220, 22) });
                y += 22;
                for (int i = 0; i < list.Count; i++)
                {
                    _rows.Add(new RowItem { Entry = list[i], Bounds = new Rectangle(0, y, 220, 42) });
                    y += 44;
                }
                y += 4;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int idx = HitTest(e.Location);
                if (idx != _hoverIdx)
                {
                    _hoverIdx = idx;
                    Cursor = (idx >= 0 && !_rows[idx].IsHeader) ? Cursors.Hand : Cursors.Default;
                    Invalidate();
                }
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _hoverIdx = -1;
                Invalidate();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                int idx = HitTest(e.Location);
                if (idx >= 0 && !_rows[idx].IsHeader && _rows[idx].Entry != null)
                {
                    _selectedId = _rows[idx].Entry.Id;
                    Invalidate();
                    var ev = EntrySelected;
                    if (ev != null) ev(_rows[idx].Entry);
                }
            }

            private int HitTest(Point pt)
            {
                int scrollY = AutoScrollPosition.Y;
                int y = pt.Y - scrollY;
                for (int i = 0; i < _rows.Count; i++)
                {
                    if (y >= _rows[i].Bounds.Top && y <= _rows[i].Bounds.Bottom) return i;
                }
                return -1;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(BackColor);

                int scrollY = AutoScrollPosition.Y;
                int w = ClientSize.Width - 4;

                using (var hdrFont = new Font("Segoe UI Semibold", 7.4f))
                using (var titleFont = new Font("Segoe UI Semibold", 8.5f))
                using (var subFont = new Font("Consolas", 7.7f))
                using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    sf.HotkeyPrefix = HotkeyPrefix.None;
                    sf.Trimming = StringTrimming.EllipsisCharacter;

                    for (int i = 0; i < _rows.Count; i++)
                    {
                        var r = _rows[i];
                        Rectangle rect = new Rectangle(2, r.Bounds.Y + scrollY, Math.Max(40, w - 4), r.Bounds.Height);
                        if (rect.Bottom < 0 || rect.Top > ClientSize.Height) continue;

                        if (r.IsHeader)
                        {
                            using (var br = new SolidBrush(FreefallTheme.Ink3))
                            {
                                g.DrawString(r.HeaderText, hdrFont, br, rect.X + 6, rect.Y + 4);
                            }
                            continue;
                        }

                        bool sel = r.Entry != null && r.Entry.Id == _selectedId;
                        bool hov = (i == _hoverIdx);
                        if (sel || hov)
                        {
                            using (var path = FreefallGfx.RoundedRect(rect, 7f))
                            using (var br = new SolidBrush(sel ? FreefallTheme.SurfaceElevated : Color.FromArgb(140, FreefallTheme.SurfaceElevated)))
                            {
                                g.FillPath(br, path);
                            }
                            if (sel)
                            {
                                using (var path = FreefallGfx.RoundedRect(rect, 7f))
                                using (var pen = new Pen(FreefallTheme.Canopy, 1f))
                                {
                                    g.DrawPath(pen, path);
                                }
                            }
                        }

                        string st = r.Entry.State == "active" ? "active" : (r.Entry.Landed ? "done" : "failed");
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(rect.X + 8, rect.Y + 13, 16, 16), st, 0.0);

                        string title = string.IsNullOrWhiteSpace(r.Entry.Title) ? "(Untitled)" : r.Entry.Title;
                        using (var br = new SolidBrush(FreefallTheme.Ink))
                        {
                            g.DrawString(title, titleFont, br, new RectangleF(rect.X + 30, rect.Y + 5, rect.Width - 78, 17), sf);
                        }

                        string timeStr = r.Entry.StartedUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
                        string durStr = FormatDuration(r.Entry.DurationSec);
                        using (var br = new SolidBrush(FreefallTheme.Ink3))
                        {
                            g.DrawString(timeStr, subFont, br, rect.X + 30, rect.Y + 23);
                            sf.Alignment = StringAlignment.Far;
                            g.DrawString(durStr, subFont, br, new RectangleF(rect.Right - 48, rect.Y + 13, 42, 16), sf);
                            sf.Alignment = StringAlignment.Near;
                        }
                    }
                }
            }

            private static string FormatDuration(double sec)
            {
                if (sec < 60.0) return string.Format(CultureInfo.InvariantCulture, "{0:0.0}s", sec);
                int m = (int)(sec / 60.0);
                int s = (int)(sec % 60.0);
                return m + ":" + s.ToString("00", CultureInfo.InvariantCulture);
            }
        }

        private sealed class StepTimelineCanvas : Panel
        {
            private readonly ToolTip _toolTip;
            private HistoryEntry _entry;
            private int _lastTipRow = -1;

            public StepTimelineCanvas(ToolTip toolTip)
            {
                _toolTip = toolTip;
                DoubleBuffered = true;
                AutoScroll = true;
                BackColor = FreefallTheme.Surface;
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                FreefallGfx.ApplyScrollbarTheme(Handle);
            }

            public void SetEntry(HistoryEntry entry)
            {
                _entry = entry;
                _lastTipRow = -1;
                int count = (_entry != null && _entry.Steps != null) ? _entry.Steps.Count : 0;
                AutoScrollMinSize = new Size(0, Math.Max(40, count * 46 + 12));
                Invalidate();
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (_entry == null || _entry.Steps == null || _entry.Steps.Count == 0) return;
                int row = (e.Y - AutoScrollPosition.Y) / 46;
                if (row == _lastTipRow) return;
                _lastTipRow = row;
                if (row >= 0 && row < _entry.Steps.Count)
                {
                    var s = _entry.Steps[row];
                    string tip = string.Format(
                        CultureInfo.InvariantCulture,
                        "See {0:0}ms  Send {1:0}ms  Think {2:0}ms  Act {3:0}ms  App {4:0}ms  Check {5:0}ms",
                        s.SeeMs ?? 0, s.SendMs ?? 0, s.ThinkMs ?? 0, s.ActMs ?? 0, s.AppMs ?? 0, s.CheckMs ?? 0
                    );
                    if (s.WaitedMs.HasValue && s.WaitedMs.Value > 0)
                    {
                        tip += string.Format(CultureInfo.InvariantCulture, "  (Waited {0:0}ms)", s.WaitedMs.Value);
                    }
                    _toolTip.SetToolTip(this, tip);
                }
                else
                {
                    _toolTip.SetToolTip(this, "");
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(BackColor);

                if (_entry == null || _entry.Steps == null || _entry.Steps.Count == 0)
                {
                    using (var f = new Font("Segoe UI", 8.8f))
                    using (var br = new SolidBrush(FreefallTheme.Ink3))
                    {
                        g.DrawString("No recorded step timings for this task.", f, br, 2, 10);
                    }
                    return;
                }

                double maxMs = 1.0;
                for (int i = 0; i < _entry.Steps.Count; i++)
                {
                    double t = _entry.Steps[i].TotalMs;
                    if (t > maxMs) maxMs = t;
                }

                int scrollY = AutoScrollPosition.Y;
                int w = ClientSize.Width - 6;
                float barX = 216f;
                float barW = Math.Max(120f, w - barX - 66f);

                using (var idxFont = new Font("Consolas", 8.0f))
                using (var lineFont = new Font("Consolas", 8.3f))
                using (var descFont = new Font("Segoe UI", 7.8f))
                using (var durFont = new Font("Consolas", 8.4f, FontStyle.Bold))
                using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    sf.HotkeyPrefix = HotkeyPrefix.None;
                    sf.Trimming = StringTrimming.EllipsisCharacter;

                    for (int i = 0; i < _entry.Steps.Count; i++)
                    {
                        int y = i * 46 + scrollY;
                        if (y + 46 < 0 || y > ClientSize.Height) continue;

                        var s = _entry.Steps[i];
                        using (var br = new SolidBrush(FreefallTheme.Ink3))
                        {
                            g.DrawString((i + 1).ToString(CultureInfo.InvariantCulture), idxFont, br, 0, y + 12);
                        }
                        using (var br = new SolidBrush(FreefallTheme.Ink))
                        {
                            g.DrawString(s.Line ?? "", lineFont, br, new RectangleF(20, y + 6, 166, 16), sf);
                        }
                        using (var br = new SolidBrush(FreefallTheme.Ink3))
                        {
                            g.DrawString(s.Text ?? "", descFont, br, new RectangleF(20, y + 23, 166, 15), sf);
                        }

                        RectangleF okR = new RectangleF(192, y + 14, 12, 12);
                        FreefallGfx.DrawGlyph(g, s.Ok ? FreefallIconGlyph.Check : FreefallIconGlyph.Close, okR, s.Ok ? FreefallTheme.Canopy : FreefallTheme.Cutaway, 1.8f);

                        double[] vals = new[]
                        {
                            s.SeeMs ?? 0.0,
                            s.SendMs ?? 0.0,
                            s.ThinkMs ?? 0.0,
                            s.ActMs ?? 0.0,
                            s.AppMs ?? 0.0,
                            s.CheckMs ?? 0.0
                        };

                        float cx = barX;
                        Color[] clockColors = GetClockColors();
                        for (int c = 0; c < 6; c++)
                        {
                            double v = vals[c];
                            if (v <= 0.0) continue;
                            float segW = (float)Math.Max(2.0, (v / maxMs) * barW);
                            if (cx + segW > barX + barW) segW = Math.Max(1.0f, barX + barW - cx);

                            if (c == 3 && s.WaitedMs.HasValue && s.WaitedMs.Value > 0.0)
                            {
                                float ww = (float)Math.Min(segW, (s.WaitedMs.Value / maxMs) * barW);
                                float aw = Math.Max(1f, segW - ww);
                                using (var p = FreefallGfx.RoundedRect(new RectangleF(cx, y + 12, aw, 11f), 2f))
                                using (var br = new SolidBrush(clockColors[3]))
                                {
                                    g.FillPath(br, p);
                                }
                                if (ww > 1f)
                                {
                                    DrawAmberHatch(g, new RectangleF(cx + aw, y + 12, ww, 11f));
                                }
                            }
                            else
                            {
                                using (var p = FreefallGfx.RoundedRect(new RectangleF(cx, y + 12, segW, 11f), 2f))
                                using (var br = new SolidBrush(clockColors[c]))
                                {
                                    g.FillPath(br, p);
                                }
                            }
                            cx += segW + 1.5f;
                        }

                        if (s.WaitedMs.HasValue && s.WaitedMs.Value > 0.0)
                        {
                            using (var wbr = new SolidBrush(FreefallTheme.Hold))
                            {
                                g.DrawString(string.Format(CultureInfo.InvariantCulture, "waited {0:0.0} s for you", s.WaitedMs.Value / 1000.0), descFont, wbr, barX, y + 25);
                            }
                        }

                        sf.Alignment = StringAlignment.Far;
                        using (var br = new SolidBrush(FreefallTheme.Ink))
                        {
                            g.DrawString(string.Format(CultureInfo.InvariantCulture, "{0:0.00} s", s.TotalMs / 1000.0), durFont, br, new RectangleF(w - 60, y + 11, 58, 18), sf);
                        }
                        sf.Alignment = StringAlignment.Near;

                        if (i < _entry.Steps.Count - 1)
                        {
                            using (var pen = new Pen(FreefallTheme.Hairline, 1f))
                            {
                                g.DrawLine(pen, 0, y + 45, w, y + 45);
                            }
                        }
                    }
                }
            }
        }
    }

    // =========================================================================
    // 5. OnboardingDialog — 3-step Altitude gradient wizard (OnboardingView.swift)
    // =========================================================================
    public sealed class OnboardingDialog : Form
    {
        private static readonly string[][] WizardProviders = new[]
        {
            new[] { "Codex App (ChatGPT Plan)", "chatgpt:", "OpenAI", "" },
            new[] { "Claude CLI (No Key)", "claude-cli:haiku", "Anthropic", "" },
            new[] { "Ollama Gemma 4 (Local)", "ollama:gemma4:e4b", "Local", "" },
            new[] { "OpenAI API", "openai:gpt-4o-mini", "OpenAI", "OPENAI_API_KEY" },
            new[] { "Anthropic API", "anthropic:claude-haiku-4-5", "Anthropic", "ANTHROPIC_API_KEY" },
            new[] { "Gemini API", "gemini:gemini-2.5-flash", "Gemini", "GEMINI_API_KEY" },
            new[] { "OpenRouter", "openrouter:anthropic/claude-haiku-4-5", "OpenRouter", "OPENROUTER_API_KEY" },
            new[] { "Demo (Offline)", "fake:demo", "Local", "" }
        };

        private static readonly string[][] SttPresets = new[]
        {
            new[] { "whisper:base.en (Recommended \u00B7 ~280ms)", "whisper:base.en" },
            new[] { "whisper:distil-small.en (High Accuracy \u00B7 ~400ms)", "whisper:distil-small.en" },
            new[] { "whisper:tiny.en (Fastest \u00B7 ~150ms)", "whisper:tiny.en" },
            new[] { "whisper:small.en (Studio Local \u00B7 ~600ms)", "whisper:small.en" },
            new[] { "openai:gpt-4o-mini-transcribe (Cloud \u00B7 OpenAI Key)", "openai:gpt-4o-mini-transcribe" },
            new[] { "windows:sapi (Offline Legacy)", "windows:sapi" }
        };

        private readonly AppSettings _settings;
        private readonly Dictionary<string, string> _keys;
        private List<string> _recipients;
        private readonly Icon _windowIcon;
        private readonly CliStatusInfo _cliStatus;

        private readonly Panel _artPanel;
        private readonly Panel _stepBarPanel;
        private readonly Panel[] _stepPages = new Panel[3];
        private int _step = 0;

        // Step 0 (Model)
        private DarkComboBox _providerCombo;
        private DarkTextField _specField;
        private DarkTextField _apiKeyField;
        private Label _apiKeyHint;

        // Step 1 (Share / Private Mode)
        private Label _shareBodyLabel;
        private Panel _privatePickerRow;
        private DarkComboBox _privateAppCombo;
        private Label _sharePreviewLabel;
        private FreefallButton _togglePrivateBtn;
        private FreefallButton _step1ContinueBtn;
        private bool _usePrivate;

        public event Action TryDryRunRequested;

        public OnboardingDialog(AppSettings settings, IList<string> recipients)
            : this(settings, recipients, null)
        {
        }

        public OnboardingDialog(AppSettings settings, IList<string> recipients, Dictionary<string, string> keys)
        {
            _settings = settings ?? new AppSettings();
            _keys = keys != null
                ? new Dictionary<string, string>(keys, StringComparer.OrdinalIgnoreCase)
                : SecureConfig.LoadKeys();
            _recipients = recipients != null ? new List<string>(recipients) : new List<string>();
            _usePrivate = string.Equals(_settings.CaptureMode, "app", StringComparison.OrdinalIgnoreCase);
            _cliStatus = BrainHost.DetectCliStatuses();

            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "Welcome to Updraft";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            DoubleBuffered = true;
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);
            ClientSize = new Size(540, 474);

            _windowIcon = DropIconFactory.CreateIcon(true);
            Icon = _windowIcon;

            // Top Altitude sky-to-horizon art banner (Theme.swift:48-50, OnboardingView.swift:310-397)
            _artPanel = new Panel { Location = new Point(0, 0), Size = new Size(ClientSize.Width, 166), BackColor = FreefallTheme.SurfaceSunken };
            _artPanel.Paint += PaintAltitudeArt;
            _artPanel.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);

            var closeBtn = new FreefallButton
            {
                Icon = FreefallIconGlyph.Close,
                IconSize = 10,
                Location = new Point(ClientSize.Width - 32, 8),
                Size = new Size(24, 24),
                CornerRadius = 12,
                FillColor = Color.FromArgb(46, 0, 0, 0),
                TextColor = Color.White
            };
            closeBtn.Click += delegate
            {
                MarkComplete();
                DialogResult = DialogResult.Cancel;
                Close();
            };
            _artPanel.Controls.Add(closeBtn);
            Controls.Add(_artPanel);

            // Step-bar pills (OnboardingView.swift:75-88)
            _stepBarPanel = new Panel { Location = new Point(32, 180), Size = new Size(ClientSize.Width - 64, 18), BackColor = FreefallTheme.Surface };
            _stepBarPanel.Paint += PaintStepBar;
            Controls.Add(_stepBarPanel);

            var pageHost = new Panel
            {
                Location = new Point(32, 206),
                Size = new Size(ClientSize.Width - 64, ClientSize.Height - 224),
                BackColor = FreefallTheme.Surface
            };
            Controls.Add(pageHost);

            _stepPages[0] = BuildStepModel(pageHost.Size);
            _stepPages[1] = BuildStepShare(pageHost.Size);
            _stepPages[2] = BuildStepTryAndSayHi(pageHost.Size);

            for (int i = 0; i < _stepPages.Length; i++)
            {
                _stepPages[i].Visible = (i == 0);
                pageHost.Controls.Add(_stepPages[i]);
            }

            ShowStep(0);
        }

        private Panel BuildStepModel(Size sz)
        {
            var p = new Panel { Location = Point.Empty, Size = sz, BackColor = FreefallTheme.Surface };

            p.Controls.Add(new Label
            {
                Text = "Pick a model",
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI Semibold", 16.0f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(0, 0)
            });

            p.Controls.Add(new Label
            {
                Text = "Updraft hears your voice, sees your screen, and works with any model. API keys are DPAPI-encrypted on this PC and handed only to your local brain.",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.8f),
                UseMnemonic = false,
                Location = new Point(0, 32),
                Size = new Size(sz.Width, 34)
            });

            _providerCombo = new DarkComboBox { Location = new Point(0, 74), Size = new Size(218, 28) };
            for (int i = 0; i < WizardProviders.Length; i++) _providerCombo.AddItem(WizardProviders[i][0]);
            int selIdx = FindWizardProviderIndex(_settings.Provider);
            _providerCombo.SetSelectedIndexSilent(selIdx >= 0 ? selIdx : 0);
            _providerCombo.SelectedIndexChanged += delegate
            {
                int idx = _providerCombo.SelectedIndex;
                if (idx >= 0 && idx < WizardProviders.Length)
                {
                    _specField.Text = WizardProviders[idx][1];
                    UpdateModelStepHints();
                    _artPanel.Invalidate();
                }
            };
            p.Controls.Add(_providerCombo);

            _specField = new DarkTextField
            {
                Location = new Point(226, 74),
                Size = new Size(sz.Width - 226, 28),
                Text = string.IsNullOrWhiteSpace(_settings.Provider) ? "chatgpt:" : _settings.Provider,
                PlaceholderText = "provider:model",
                Font = new Font("Consolas", 8.4f)
            };
            _specField.TextChanged += delegate
            {
                UpdateModelStepHints();
                _artPanel.Invalidate();
            };
            p.Controls.Add(_specField);

            _apiKeyField = new DarkTextField
            {
                Location = new Point(0, 110),
                Size = new Size(sz.Width, 28),
                PlaceholderText = "Optional API key (leave blank if using Codex, Claude CLI, or Ollama)",
                UseSystemPasswordChar = true,
                Font = new Font("Consolas", 8.3f)
            };
            p.Controls.Add(_apiKeyField);

            _apiKeyHint = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI", 8.0f),
                UseMnemonic = false,
                Location = new Point(0, 144),
                Size = new Size(sz.Width, 34)
            };
            p.Controls.Add(_apiKeyHint);

            var contBtn = new FreefallButton
            {
                Text = "Continue",
                Location = new Point(0, sz.Height - 36),
                Size = new Size(106, 32),
                CornerRadius = 8,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.8f)
            };
            contBtn.Click += delegate
            {
                CommitModelStep();
                ShowStep(1);
            };

            var demoLink = new FreefallButton
            {
                Text = "Use the Demo model",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleLeft,
                Location = new Point(118, sz.Height - 34),
                Size = new Size(150, 28),
                TextColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.5f)
            };
            demoLink.Click += delegate
            {
                _providerCombo.SetSelectedIndexSilent(WizardProviders.Length - 1);
                _specField.Text = "fake:demo";
                CommitModelStep();
                ShowStep(1);
            };

            p.Controls.Add(contBtn);
            p.Controls.Add(demoLink);
            UpdateModelStepHints();
            return p;
        }

        private Panel BuildStepShare(Size sz)
        {
            var p = new Panel { Location = Point.Empty, Size = sz, BackColor = FreefallTheme.Surface };

            p.Controls.Add(new Label
            {
                Text = "What Updraft sends",
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI Semibold", 16.0f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(0, 0)
            });

            _shareBodyLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.9f),
                UseMnemonic = false,
                Location = new Point(0, 34),
                Size = new Size(sz.Width, 44)
            };
            p.Controls.Add(_shareBodyLabel);

            _privatePickerRow = new Panel
            {
                Location = new Point(0, 84),
                Size = new Size(sz.Width, 32),
                BackColor = FreefallTheme.Surface,
                Visible = _usePrivate
            };
            _privatePickerRow.Controls.Add(new Label
            {
                Text = "App to share:",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.5f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(0, 6)
            });
            _privateAppCombo = new DarkComboBox { Location = new Point(92, 2), Size = new Size(240, 26) };
            SettingsDialog.PopulateRunningApps(_privateAppCombo, _settings.PrivateApp);
            _privateAppCombo.SelectedIndexChanged += delegate { UpdateShareStepUi(); };
            _privatePickerRow.Controls.Add(_privateAppCombo);
            p.Controls.Add(_privatePickerRow);

            _sharePreviewLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI", 8.2f),
                UseMnemonic = false,
                Location = new Point(0, 120),
                Size = new Size(sz.Width, 38)
            };
            p.Controls.Add(_sharePreviewLabel);

            _step1ContinueBtn = new FreefallButton
            {
                Text = "I understand",
                Location = new Point(0, sz.Height - 36),
                Size = new Size(116, 32),
                CornerRadius = 8,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.8f)
            };
            _step1ContinueBtn.Click += delegate
            {
                _settings.CaptureMode = _usePrivate ? "app" : "screen";
                if (_usePrivate)
                {
                    string app = (_privateAppCombo.SelectedItem ?? "").Trim();
                    if (app != "(None)") _settings.PrivateApp = app;
                }
                DisclosureHelper.RecordConsent(_settings, _recipients);
                ShowStep(2);
            };

            _togglePrivateBtn = new FreefallButton
            {
                Text = "Use Private mode instead",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleLeft,
                Location = new Point(128, sz.Height - 34),
                Size = new Size(184, 28),
                TextColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.5f)
            };
            _togglePrivateBtn.Click += delegate
            {
                _usePrivate = !_usePrivate;
                UpdateShareStepUi();
            };

            var backBtn = new FreefallButton
            {
                Text = "Back",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleRight,
                Location = new Point(sz.Width - 54, sz.Height - 34),
                Size = new Size(54, 28),
                TextColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI", 8.5f)
            };
            backBtn.Click += delegate { ShowStep(0); };

            p.Controls.Add(_step1ContinueBtn);
            p.Controls.Add(_togglePrivateBtn);
            p.Controls.Add(backBtn);
            return p;
        }

        private Panel BuildStepTryAndSayHi(Size sz)
        {
            var p = new Panel { Location = Point.Empty, Size = sz, BackColor = FreefallTheme.Surface };

            p.Controls.Add(new Label
            {
                Text = "Try a dry run & say hi",
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI Semibold", 16.0f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(0, 0)
            });

            p.Controls.Add(new Label
            {
                Text = "Dry-run plans every step and previews where Updraft would act without clicking anything. Hold your talk shortcut from any app.",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.8f),
                UseMnemonic = false,
                Location = new Point(0, 34),
                Size = new Size(sz.Width, 36)
            });

            var scCard = new RoundedPanel
            {
                Location = new Point(0, 82),
                Size = new Size(sz.Width, 58),
                CornerRadius = 10,
                FillColor = FreefallTheme.SurfaceSunken,
                BorderColor = FreefallTheme.Hairline
            };
            var cap = new KeycapBadge("Ctrl + Space") { Location = new Point(14, 19), Lit = true };
            scCard.Controls.Add(cap);
            scCard.Controls.Add(new Label
            {
                Text = "Hold anywhere to talk. Press Esc twice at any time to stop.",
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI Semibold", 8.5f),
                UseMnemonic = false,
                Location = new Point(cap.Right + 12, 10),
                Size = new Size(scCard.Width - cap.Right - 22, 18)
            });
            scCard.Controls.Add(new Label
            {
                Text = "Instant commands like \u201Cscroll down\u201D need no model and run locally.",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 8.0f),
                UseMnemonic = false,
                Location = new Point(cap.Right + 12, 30),
                Size = new Size(scCard.Width - cap.Right - 22, 18)
            });
            p.Controls.Add(scCard);

            var tryBtn = new FreefallButton
            {
                Text = "Try \u201Cscroll down\u201D (Dry-run)",
                Icon = FreefallIconGlyph.Play,
                IconSize = 11,
                Location = new Point(0, sz.Height - 36),
                Size = new Size(206, 32),
                CornerRadius = 8,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.6f)
            };
            tryBtn.Click += delegate
            {
                MarkComplete();
                var ev = TryDryRunRequested;
                if (ev != null) ev();
                DialogResult = DialogResult.OK;
                Close();
            };

            var startBtn = new FreefallButton
            {
                Text = "Start using Updraft",
                Location = new Point(214, sz.Height - 36),
                Size = new Size(146, 32),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.6f)
            };
            startBtn.Click += delegate
            {
                MarkComplete();
                DialogResult = DialogResult.OK;
                Close();
            };

            var skipBtn = new FreefallButton
            {
                Text = "Skip",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleRight,
                Location = new Point(sz.Width - 52, sz.Height - 34),
                Size = new Size(52, 28),
                TextColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI", 8.5f),
                DialogResult = DialogResult.Cancel
            };
            skipBtn.Click += delegate
            {
                MarkComplete();
                DialogResult = DialogResult.Cancel;
                Close();
            };

            p.Controls.Add(tryBtn);
            p.Controls.Add(startBtn);
            p.Controls.Add(skipBtn);
            return p;
        }

        private void ShowStep(int step)
        {
            _step = Math.Max(0, Math.Min(2, step));
            for (int i = 0; i < _stepPages.Length; i++)
            {
                _stepPages[i].Visible = (i == _step);
            }
            if (_step == 1) UpdateShareStepUi();
            _stepBarPanel.Invalidate();
            _artPanel.Invalidate();
        }

        private void UpdateModelStepHints()
        {
            if (_apiKeyHint == null || _specField == null) return;
            string spec = _specField.Text.Trim();
            string vendor, model;
            DisclosureHelper.SplitProviderSpec(spec, out vendor, out model);

            string envKey = KeyVarForVendor(vendor);
            bool needKey = !string.IsNullOrEmpty(envKey);
            _apiKeyField.Visible = needKey;

            var parts = new List<string>();
            if (_cliStatus.CodexSignedIn) parts.Add("Codex signed in");
            if (_cliStatus.ClaudeInstalled) parts.Add("Claude CLI ready");
            if (_cliStatus.OllamaInstalled) parts.Add("Ollama ready");
            string detected = parts.Count > 0 ? ("Detected on this PC: " + string.Join(" \u00B7 ", parts.ToArray())) : "No local CLI detected — API key or Demo mode works right away.";

            if (needKey)
            {
                bool saved = _keys.ContainsKey(envKey) && !string.IsNullOrWhiteSpace(_keys[envKey]);
                _apiKeyField.PlaceholderText = saved
                    ? (envKey + " already saved (leave blank to keep)")
                    : ("Paste your " + envKey + "...");
                _apiKeyHint.Text = (saved ? (envKey + " is saved in Windows DPAPI. ") : ("Requires " + envKey + ". ")) + detected;
            }
            else
            {
                _apiKeyHint.Text = "No API key needed for this provider. " + detected;
            }
        }

        private void CommitModelStep()
        {
            string spec = (_specField.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(spec)) _settings.Provider = spec;

            string vendor, model;
            DisclosureHelper.SplitProviderSpec(_settings.Provider, out vendor, out model);
            string envKey = KeyVarForVendor(vendor);
            string keyVal = (_apiKeyField.Text ?? "").Trim();
            if (!string.IsNullOrEmpty(envKey) && !string.IsNullOrEmpty(keyVal))
            {
                _keys[envKey] = keyVal;
                SecureConfig.SaveKeys(_keys);
            }
            SecureConfig.SaveSettings(_settings);
            _recipients = DisclosureHelper.ResolveRecipients(_settings, _keys, false);
        }

        private void UpdateShareStepUi()
        {
            _recipients = DisclosureHelper.ResolveRecipients(_settings, _keys, false);
            _shareBodyLabel.Text = DisclosureHelper.FirstRunText(_recipients);
            _privatePickerRow.Visible = _usePrivate;

            string app = (_privateAppCombo.SelectedItem ?? "").Trim();
            if (app == "(None)") app = "";

            if (_usePrivate)
            {
                _sharePreviewLabel.Location = new Point(0, _privatePickerRow.Bottom + 6);
                _sharePreviewLabel.Text = DisclosureHelper.IndicatorText("app", app, _recipients, false) + ".";
                _togglePrivateBtn.Text = "Share whole screen";
                _step1ContinueBtn.Enabled = !string.IsNullOrEmpty(app);
            }
            else
            {
                _sharePreviewLabel.Location = new Point(0, _privatePickerRow.Top + 2);
                _sharePreviewLabel.Text = DisclosureHelper.PrivateModeHint;
                _togglePrivateBtn.Text = "Use Private mode instead";
                _step1ContinueBtn.Enabled = true;
            }
        }

        private static string KeyVarForVendor(string vendor)
        {
            switch ((vendor ?? "").ToLowerInvariant())
            {
                case "openai": return "OPENAI_API_KEY";
                case "anthropic": return "ANTHROPIC_API_KEY";
                case "gemini": return "GEMINI_API_KEY";
                case "openrouter": return "OPENROUTER_API_KEY";
                default: return "";
            }
        }

        private static int FindWizardProviderIndex(string spec)
        {
            for (int i = 0; i < WizardProviders.Length; i++)
            {
                if (string.Equals(WizardProviders[i][1], spec, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return -1;
        }

        private string ActiveProviderChipName()
        {
            string spec = _specField != null ? _specField.Text.Trim() : (_settings.Provider ?? "");
            string vendor, model;
            DisclosureHelper.SplitProviderSpec(spec, out vendor, out model);
            switch (vendor)
            {
                case "openrouter": return "OpenRouter";
                case "openai":
                case "chatgpt":
                case "codex": return "OpenAI";
                case "anthropic":
                case "claude-cli": return "Anthropic";
                case "gemini": return "Gemini";
                default: return "Local";
            }
        }

        private void MarkComplete()
        {
            CommitModelStep();
            _settings.Onboarded = true;
            DisclosureHelper.RecordConsent(_settings, _recipients);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, _settings.AcrylicBackdrop, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        private void PaintStepBar(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            float x = 0f;
            for (int i = 0; i < 3; i++)
            {
                Color c = (i == _step) ? FreefallTheme.Canopy
                    : (i < _step) ? Color.FromArgb(135, FreefallTheme.Canopy)
                    : FreefallTheme.Hairline;
                using (var p = FreefallGfx.RoundedRect(new RectangleF(x, 7f, 22f, 3.5f), 1.8f))
                using (var br = new SolidBrush(c))
                {
                    g.FillPath(br, p);
                }
                x += 27f;
            }

            using (var f = new Font("Segoe UI Semibold", 7.8f))
            using (var br = new SolidBrush(FreefallTheme.Ink3))
            {
                g.DrawString("Step " + (_step + 1) + " of 3", f, br, x + 6f, 2f);
            }
        }

        private void PaintAltitudeArt(object sender, PaintEventArgs e)
        {
            Control c = (Control)sender;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // Exact macOS Altitude sky-to-horizon gradient (Theme.swift:48-50)
            using (var bg = new LinearGradientBrush(new Point(0, 0), new Point(0, c.Height), Color.White, Color.White))
            {
                bg.InterpolationColors = new ColorBlend
                {
                    Colors = new[]
                    {
                        Color.FromArgb(255, 0x8D, 0xB3, 0xEC),
                        Color.FromArgb(255, 0xC9, 0xD3, 0xEA),
                        Color.FromArgb(255, 0xF6, 0xC9, 0xA8),
                        Color.FromArgb(255, 0xF4, 0xA2, 0x7C)
                    },
                    Positions = new[] { 0.0f, 0.36f, 0.72f, 1.0f }
                };
                g.FillRectangle(bg, c.ClientRectangle);
            }

            float cx = c.Width * 0.5f;
            float cy = c.Height * 0.5f;

            if (_step == 0)
            {
                // Floating provider chips (OnboardingView.swift:310-322, 356-360)
                string activeChip = ActiveProviderChipName();
                string[] chipNames = new[] { "OpenRouter", "OpenAI", "Anthropic", "Gemini", "Local" };
                PointF[] offsets = new[]
                {
                    new PointF(-150f, -22f),
                    new PointF(-58f, 12f),
                    new PointF(58f, -22f),
                    new PointF(150f, 12f),
                    new PointF(0f, -52f)
                };
                using (var chipFont = new Font("Segoe UI Semibold", 8.4f))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    for (int i = 0; i < chipNames.Length; i++)
                    {
                        bool on = string.Equals(chipNames[i], activeChip, StringComparison.OrdinalIgnoreCase);
                        SizeF sz = g.MeasureString(chipNames[i], chipFont);
                        float cw = sz.Width + 22f;
                        float ch = 26f;
                        RectangleF r = new RectangleF(cx + offsets[i].X - cw * 0.5f, cy + offsets[i].Y - ch * 0.5f, cw, ch);
                        using (var p = FreefallGfx.RoundedRect(r, ch * 0.5f))
                        {
                            using (var br = new SolidBrush(Color.FromArgb(on ? 248 : 185, 255, 255, 255)))
                            {
                                g.FillPath(br, p);
                            }
                            if (on)
                            {
                                using (var pen = new Pen(FreefallTheme.Canopy, 2.0f))
                                {
                                    g.DrawPath(pen, p);
                                }
                            }
                        }
                        using (var tbr = new SolidBrush(Color.FromArgb(205, 21, 23, 28)))
                        {
                            g.DrawString(chipNames[i], chipFont, tbr, r, sf);
                        }
                    }
                }
                FreefallGfx.PaintDropMark(g, new RectangleF(cx - 22f, cy + 28f, 44f, 44f), false);
            }
            else if (_step == 1)
            {
                // Share / Private mode CornerBrackets (OnboardingView.swift:361-365)
                RectangleF cardR = new RectangleF(cx - 98f, cy - 36f, 196f, 72f);
                using (var cardPath = FreefallGfx.RoundedRect(cardR, 8f))
                using (var br = new SolidBrush(Color.FromArgb(215, 255, 255, 255)))
                {
                    g.FillPath(br, cardPath);
                }
                float[] barW = new[] { 112f, 140f, 88f };
                for (int i = 0; i < barW.Length; i++)
                {
                    using (var bp = FreefallGfx.RoundedRect(new RectangleF(cardR.X + 18f, cardR.Y + 16f + i * 16f, barW[i], 6f), 3f))
                    using (var bbr = new SolidBrush(Color.FromArgb(35, 21, 23, 28)))
                    {
                        g.FillPath(bbr, bp);
                    }
                }
                FreefallGfx.DrawCornerBrackets(g, new RectangleF(cx - 114f, cy - 48f, 228f, 96f), FreefallTheme.Canopy, 16f, 2.2f);
                FreefallGfx.PaintDropMark(g, new RectangleF(cx + 84f, cy + 20f, 38f, 38f), false);
            }
            else
            {
                // Try Dry-run & Say Hi (OnboardingView.swift:366-392)
                for (int i = 0; i < 3; i++)
                {
                    float rad = 36f + i * 20f;
                    using (var pen = new Pen(Color.FromArgb(95 - i * 28, FreefallTheme.Canopy), 1.8f))
                    {
                        g.DrawEllipse(pen, cx - rad, cy - rad, rad * 2f, rad * 2f);
                    }
                }
                RectangleF dryCard = new RectangleF(cx - 96f, cy - 42f, 192f, 84f);
                using (var p = FreefallGfx.RoundedRect(dryCard, 8f))
                using (var br = new SolidBrush(Color.FromArgb(225, 255, 255, 255)))
                {
                    g.FillPath(br, p);
                }
                using (var f = new Font("Segoe UI Semibold", 7.8f))
                using (var br = new SolidBrush(FreefallTheme.Canopy))
                {
                    g.DrawString("DRY RUN", f, br, dryCard.X + 12f, dryCard.Y + 10f);
                }
                using (var dash = new Pen(FreefallTheme.Canopy, 1.8f))
                {
                    dash.DashPattern = new[] { 3.5f, 2.5f };
                    g.DrawEllipse(dash, cx + 16f, cy - 8f, 34f, 34f);
                }
                FreefallGfx.PaintDropMark(g, new RectangleF(cx + 28f, cy + 4f, 42f, 42f), true);
            }

            using (var pen = new Pen(FreefallTheme.Hairline, 1f))
            {
                g.DrawLine(pen, 0, c.Height - 1, c.Width, c.Height - 1);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_windowIcon != null) _windowIcon.Dispose();
            base.OnFormClosing(e);
        }
    }

    // =========================================================================
    // 6. CommandPaletteDialog — Spotlight-style searchable 420x340 command palette
    // =========================================================================
    public sealed class PaletteCommandItem
    {
        public string Id = "";
        public string Title = "";
        public string Subtitle = "";
        public string Category = "App";
        public string Prompt = "";
        public string TargetMode = "";
        public string ActionKey = "";
        public string Keywords = "";
        public int Priority = 0;
    }

    public sealed class CommandPaletteDialog : Form
    {
        private const int PaletteWidth = 420;
        private const int PaletteHeight = 340;
        private const int RowHeight = 36;

        private readonly List<PaletteCommandItem> _allItems;
        private readonly List<PaletteCommandItem> _filtered = new List<PaletteCommandItem>();
        private readonly string _activeAppName;

        private readonly DarkTextField _searchField;
        private readonly PaletteListPanel _listPanel;
        private readonly Label _footerHintLabel;
        private readonly Label _footerAppLabel;

        public PaletteCommandItem SelectedCommand { get; private set; }
        public int FilteredCount { get { return _filtered.Count; } }

        public CommandPaletteDialog(
            string activeAppName,
            IList<string> openApps,
            IList<VoiceMacro> macros,
            AppSettings settings,
            Point? anchorScreenPoint = null,
            bool visibleToCapture = true)
            : this(BuildDefaultItems(activeAppName, openApps, macros, settings), activeAppName, anchorScreenPoint, visibleToCapture)
        {
        }

        public CommandPaletteDialog(
            IList<PaletteCommandItem> items,
            string activeAppName = "",
            Point? anchorScreenPoint = null,
            bool visibleToCapture = true)
        {
            _allItems = items != null ? new List<PaletteCommandItem>(items) : new List<PaletteCommandItem>();
            _activeAppName = (activeAppName ?? "").Trim();

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            Text = "Quick Actions \u2014 Updraft";
            ClientSize = new Size(PaletteWidth, PaletteHeight);
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);

            // Top search bar
            _searchField = new DarkTextField
            {
                Location = new Point(10, 10),
                Size = new Size(PaletteWidth - 20, 32),
                CornerRadius = 8,
                PlaceholderText = "Ask Updraft or run a command...",
                Font = new Font("Segoe UI", 9.2f)
            };
            _searchField.SetFieldFillColor(FreefallTheme.SurfaceSunken);
            _searchField.TextChanged += delegate { ApplyFilter(_searchField.Text); };
            _searchField.InnerKeyDown += OnSearchKeyDown;
            Controls.Add(_searchField);

            var topSep = new Panel
            {
                Location = new Point(0, 50),
                Size = new Size(PaletteWidth, 1),
                BackColor = FreefallTheme.Hairline
            };
            Controls.Add(topSep);

            // Custom owner-drawn scrollable command list
            _listPanel = new PaletteListPanel(RowHeight)
            {
                Location = new Point(4, 54),
                Size = new Size(PaletteWidth - 8, PaletteHeight - 54 - 30),
                BackColor = FreefallTheme.Surface
            };
            _listPanel.ItemActivated += OnItemActivated;
            Controls.Add(_listPanel);

            // Subtle footer hint strip
            var footSep = new Panel
            {
                Location = new Point(0, PaletteHeight - 28),
                Size = new Size(PaletteWidth, 1),
                BackColor = FreefallTheme.Hairline
            };
            var footBar = new Panel
            {
                Location = new Point(0, PaletteHeight - 27),
                Size = new Size(PaletteWidth, 27),
                BackColor = FreefallTheme.SurfaceSunken
            };
            footBar.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);

            _footerHintLabel = new Label
            {
                Text = "\u2191\u2193 Navigate  \u00B7  Enter Run  \u00B7  Esc Close",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(12, 6)
            };
            _footerHintLabel.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            footBar.Controls.Add(_footerHintLabel);

            _footerAppLabel = new Label
            {
                Text = string.IsNullOrEmpty(_activeAppName) ? "" : ("Active: " + _activeAppName),
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI Semibold", 7.6f),
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                Location = new Point(PaletteWidth - 154, 5),
                Size = new Size(142, 16)
            };
            _footerAppLabel.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            footBar.Controls.Add(_footerAppLabel);

            Controls.Add(footSep);
            Controls.Add(footBar);

            PositionDialog(anchorScreenPoint);
            ApplyFilter("");

            Shown += delegate
            {
                try
                {
                    Activate();
                    _searchField.FocusInput();
                }
                catch { }
            };
        }

        private void PositionDialog(Point? anchorScreenPoint)
        {
            Point anchor = anchorScreenPoint.HasValue ? anchorScreenPoint.Value : Cursor.Position;
            Screen scr = Screen.FromPoint(anchor);
            Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;

            int x;
            int y;
            if (anchorScreenPoint.HasValue)
            {
                x = anchorScreenPoint.Value.X - PaletteWidth + 28;
                y = anchorScreenPoint.Value.Y + 6;
            }
            else
            {
                x = work.Left + (work.Width - PaletteWidth) / 2;
                y = work.Top + Math.Max(40, (work.Height - PaletteHeight) / 3);
            }

            x = Math.Max(work.Left + 10, Math.Min(work.Right - PaletteWidth - 10, x));
            y = Math.Max(work.Top + 10, Math.Min(work.Bottom - PaletteHeight - 10, y));
            Location = new Point(x, y);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                SelectedCommand = null;
                DialogResult = DialogResult.Cancel;
                Close();
                return true;
            }
            if (keyData == Keys.Down)
            {
                _listPanel.MoveSelection(1);
                return true;
            }
            if (keyData == Keys.Up)
            {
                _listPanel.MoveSelection(-1);
                return true;
            }
            if (keyData == Keys.PageDown)
            {
                _listPanel.MoveSelection(5);
                return true;
            }
            if (keyData == Keys.PageUp)
            {
                _listPanel.MoveSelection(-5);
                return true;
            }
            if (keyData == Keys.Enter)
            {
                ActivateSelectedItem();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void OnSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up || e.KeyCode == Keys.Enter || e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
            }
        }

        public void SetFilterQuery(string query)
        {
            string q = query ?? "";
            if (_searchField != null && _searchField.Text != q)
            {
                _searchField.Text = q;
            }
            ApplyFilter(q);
        }

        public List<PaletteCommandItem> GetFilteredItems()
        {
            return new List<PaletteCommandItem>(_filtered);
        }

        private void ApplyFilter(string query)
        {
            string trimmed = (query ?? "").Trim();
            string[] tokens = string.IsNullOrEmpty(trimmed)
                ? new string[0]
                : trimmed.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            var scored = new List<Tuple<int, int, PaletteCommandItem>>();
            for (int i = 0; i < _allItems.Count; i++)
            {
                PaletteCommandItem item = _allItems[i];
                if (item == null) continue;

                if (tokens.Length == 0)
                {
                    scored.Add(Tuple.Create(item.Priority, i, item));
                    continue;
                }

                string titleLow = (item.Title ?? "").ToLowerInvariant();
                string subLow = (item.Subtitle ?? "").ToLowerInvariant();
                string catLow = (item.Category ?? "").ToLowerInvariant();
                string kwLow = (item.Keywords ?? "").ToLowerInvariant();

                bool allMatch = true;
                int bonus = 0;
                for (int t = 0; t < tokens.Length; t++)
                {
                    string tok = tokens[t];
                    bool inTitle = titleLow.IndexOf(tok, StringComparison.Ordinal) >= 0;
                    bool inCat = catLow.IndexOf(tok, StringComparison.Ordinal) >= 0;
                    bool inSub = subLow.IndexOf(tok, StringComparison.Ordinal) >= 0;
                    bool inKw = kwLow.IndexOf(tok, StringComparison.Ordinal) >= 0;
                    if (!inTitle && !inCat && !inSub && !inKw)
                    {
                        allMatch = false;
                        break;
                    }
                    if (titleLow.StartsWith(tok, StringComparison.Ordinal)) bonus += 40;
                    else if (inTitle) bonus += 24;
                    if (inCat) bonus += 20;
                    if (inSub) bonus += 8;
                }
                if (allMatch)
                {
                    scored.Add(Tuple.Create(item.Priority + bonus, i, item));
                }
            }

            scored.Sort((a, b) =>
            {
                int cmp = b.Item1.CompareTo(a.Item1);
                return cmp != 0 ? cmp : a.Item2.CompareTo(b.Item2);
            });

            _filtered.Clear();
            for (int i = 0; i < scored.Count; i++)
            {
                _filtered.Add(scored[i].Item3);
            }
            _listPanel.SetItems(_filtered);
        }

        private void ActivateSelectedItem()
        {
            PaletteCommandItem sel = _listPanel.SelectedItem;
            if (sel != null)
            {
                OnItemActivated(sel);
            }
        }

        private void OnItemActivated(PaletteCommandItem item)
        {
            if (item == null) return;
            SelectedCommand = item;
            DialogResult = DialogResult.OK;
            Close();
        }

        public static List<PaletteCommandItem> BuildDefaultItems(
            string activeAppName,
            IList<string> openApps,
            IList<VoiceMacro> macros,
            AppSettings settings)
        {
            var list = new List<PaletteCommandItem>();
            string appLow = (activeAppName ?? "").Trim().ToLowerInvariant();

            bool activeBrowser = appLow.IndexOf("chrome", StringComparison.Ordinal) >= 0 ||
                                 appLow.IndexOf("msedge", StringComparison.Ordinal) >= 0 ||
                                 appLow.IndexOf("edge", StringComparison.Ordinal) >= 0 ||
                                 appLow.IndexOf("firefox", StringComparison.Ordinal) >= 0 ||
                                 appLow.IndexOf("brave", StringComparison.Ordinal) >= 0 ||
                                 appLow.IndexOf("arc", StringComparison.Ordinal) >= 0;
            bool activeExcel = appLow.IndexOf("excel", StringComparison.Ordinal) >= 0;
            bool activeWord = appLow.IndexOf("winword", StringComparison.Ordinal) >= 0 ||
                              appLow == "word";
            bool activeResolve = appLow.IndexOf("resolve", StringComparison.Ordinal) >= 0 ||
                                 appLow.IndexOf("davinci", StringComparison.Ordinal) >= 0;
            bool activeCode = appLow.IndexOf("code", StringComparison.Ordinal) >= 0 ||
                              appLow.IndexOf("antigravity", StringComparison.Ordinal) >= 0 ||
                              appLow.IndexOf("cursor", StringComparison.Ordinal) >= 0 ||
                              appLow.IndexOf("devenv", StringComparison.Ordinal) >= 0;

            bool hasOpenBrowser = activeBrowser;
            bool hasOpenExcel = activeExcel;
            bool hasOpenWord = activeWord;
            bool hasOpenResolve = activeResolve;
            bool hasOpenCode = activeCode;
            if (openApps != null)
            {
                for (int i = 0; i < openApps.Count; i++)
                {
                    string oa = (openApps[i] ?? "").ToLowerInvariant();
                    if (oa.IndexOf("chrome", StringComparison.Ordinal) >= 0 || oa.IndexOf("msedge", StringComparison.Ordinal) >= 0 || oa.IndexOf("firefox", StringComparison.Ordinal) >= 0) hasOpenBrowser = true;
                    if (oa.IndexOf("excel", StringComparison.Ordinal) >= 0) hasOpenExcel = true;
                    if (oa.IndexOf("winword", StringComparison.Ordinal) >= 0) hasOpenWord = true;
                    if (oa.IndexOf("resolve", StringComparison.Ordinal) >= 0) hasOpenResolve = true;
                    if (oa.IndexOf("code", StringComparison.Ordinal) >= 0 || oa.IndexOf("antigravity", StringComparison.Ordinal) >= 0 || oa.IndexOf("cursor", StringComparison.Ordinal) >= 0) hasOpenCode = true;
                }
            }

            int browserPri = activeBrowser ? 100 : (hasOpenBrowser ? 65 : 35);
            int excelPri = activeExcel ? 100 : (hasOpenExcel ? 65 : 35);
            int wordPri = activeWord ? 100 : (hasOpenWord ? 65 : 35);
            int resolvePri = activeResolve ? 100 : (hasOpenResolve ? 65 : 35);
            int codePri = activeCode ? 100 : (hasOpenCode ? 65 : 35);

            // Browser (Chrome / Edge / Firefox) workflows
            list.Add(new PaletteCommandItem
            {
                Id = "browser.devtools",
                Title = "Inspect layout or CSS bug in DevTools",
                Subtitle = "Diagnose CSS overflow, flex/grid layout, or console errors on this page",
                Category = "Browser",
                Prompt = "Inspect this web page and find any layout, overflow, or CSS bug in DevTools",
                TargetMode = "guide",
                Keywords = "chrome edge firefox browser devtools css layout bug inspect overflow flex",
                Priority = browserPri + 4
            });
            list.Add(new PaletteCommandItem
            {
                Id = "browser.summarize",
                Title = "Summarize this page",
                Subtitle = "Give a concise bullet summary of the visible web page",
                Category = "Browser",
                Prompt = "Summarize the key points of this page concisely",
                TargetMode = "guide",
                Keywords = "chrome edge firefox browser summarize tldr article web page",
                Priority = browserPri + 3
            });

            // Excel workflows
            list.Add(new PaletteCommandItem
            {
                Id = "excel.redesign",
                Title = "Executive redesign of this spreadsheet",
                Subtitle = "Navy headers, zebra banding, borders, AutoFit, Wrap Text, filters & Freeze Panes in <1s",
                Category = "Excel",
                Prompt = "Redesign this Excel spreadsheet with the executive navy theme so it is clean and easy to read",
                TargetMode = "drive",
                Keywords = "redesign format style pretty executive table navy zebra autofit excel spreadsheet sheet",
                Priority = excelPri + 6
            });
            list.Add(new PaletteCommandItem
            {
                Id = "excel.totals",
                Title = "Add executive Totals row (=SUM)",
                Subtitle = "Appends a bold Total row with live =SUM(...) formulas for all numeric columns (<1s)",
                Category = "Excel",
                Prompt = "Add a totals row to this Excel spreadsheet",
                TargetMode = "drive",
                Keywords = "totals total sum formula row excel spreadsheet",
                Priority = excelPri + 5
            });
            list.Add(new PaletteCommandItem
            {
                Id = "excel.clean",
                Title = "Clean & deduplicate spreadsheet data",
                Subtitle = "Trims excess spaces, converts text currency/percents to numbers, removes duplicate rows",
                Category = "Excel",
                Prompt = "Clean up this Excel spreadsheet data",
                TargetMode = "drive",
                Keywords = "clean dedupe duplicates trim currency percent excel spreadsheet",
                Priority = excelPri + 5
            });
            list.Add(new PaletteCommandItem
            {
                Id = "excel.chart",
                Title = "Insert column chart from active table",
                Subtitle = "Adds a clean embedded column chart beside the spreadsheet data (<1s)",
                Category = "Excel",
                Prompt = "Add a column chart to this Excel spreadsheet",
                TargetMode = "drive",
                Keywords = "chart graph column bar line pie plot excel spreadsheet",
                Priority = excelPri + 4
            });
            list.Add(new PaletteCommandItem
            {
                Id = "excel.summary",
                Title = "Build a summary table with formulas",
                Subtitle = "Create a clean summary table using SUM / AVERAGE formulas",
                Category = "Excel",
                Prompt = "In Excel, build a clean summary table with SUM and AVERAGE formulas for the visible data",
                TargetMode = "drive",
                Keywords = "spreadsheet summary table formula sum average excel",
                Priority = excelPri + 4
            });
            list.Add(new PaletteCommandItem
            {
                Id = "excel.autofit",
                Title = "Format and auto-fit this sheet",
                Subtitle = "Style headers, format numbers, and auto-fit all column widths",
                Category = "Excel",
                Prompt = "In Excel, format the headers cleanly and auto-fit all column widths so no values are clipped",
                TargetMode = "drive",
                Keywords = "resize width columns format style spreadsheet excel",
                Priority = excelPri + 3
            });
            list.Add(new PaletteCommandItem
            {
                Id = "excel.budget",
                Title = "Create new Excel workbook & budget table",
                Subtitle = "Open Excel and build a clean budget spreadsheet with SUM formulas",
                Category = "Excel",
                Prompt = "Open Microsoft Excel, create a new blank workbook, and build a clean monthly budget table with Category, Planned, Actual, and Difference columns plus a Total row using SUM formulas",
                TargetMode = "drive",
                Keywords = "spreadsheet table formula sum workbook budget excel",
                Priority = excelPri + 2
            });
            list.Add(new PaletteCommandItem
            {
                Id = "excel.sum",
                Title = "Sum selected column",
                Subtitle = "Insert an AutoSum (=SUM) total below the active column",
                Category = "Excel",
                Prompt = "In Excel, move to the cell below the selected numeric column and insert a SUM formula totaling the column",
                TargetMode = "drive",
                Keywords = "total formula autosum spreadsheet excel",
                Priority = excelPri + 1
            });

            // Word workflows
            list.Add(new PaletteCommandItem
            {
                Id = "word.polish",
                Title = "Executive polish this Word document",
                Subtitle = "Upgrade typography, margins, Title/Heading hierarchy & tables (1-step Ctrl+Z undo)",
                Category = "Word",
                Prompt = "Polish the design, typography, headings, margins, and tables of this Word document",
                TargetMode = "drive",
                Keywords = "word document polish redesign format style headings typography margins tables",
                Priority = wordPri + 5
            });
            list.Add(new PaletteCommandItem
            {
                Id = "word.expand",
                Title = "Fill out & polish this Word document",
                Subtitle = "Add tailored missing sections matching your topic and apply executive styling",
                Category = "Word",
                Prompt = "Fill out the incomplete sections of this Word document faithfully and polish its overall design",
                TargetMode = "drive",
                Keywords = "word document fill out write expand sections polish redesign",
                Priority = wordPri + 4
            });
            list.Add(new PaletteCommandItem
            {
                Id = "word.toc",
                Title = "Insert automatic Table of Contents",
                Subtitle = "Adds a clickable Word Table of Contents for Headings 1–3 (1-step Ctrl+Z undo)",
                Category = "Word",
                Prompt = "Add a table of contents to this Word document",
                TargetMode = "drive",
                Keywords = "word toc table of contents headings outline",
                Priority = wordPri + 3
            });

            // PowerPoint workflows
            int pptPri = appLow.Contains("powerpnt") || appLow.Contains("powerpoint") ? 88 : 54;
            list.Add(new PaletteCommandItem
            {
                Id = "ppt.polish",
                Title = "Executive polish this PowerPoint deck",
                Subtitle = "Unifies Segoe UI fonts, title colors, slide numbers & tables across all slides (<1s)",
                Category = "PowerPoint",
                Prompt = "Polish this PowerPoint presentation",
                TargetMode = "drive",
                Keywords = "powerpoint ppt slides deck polish format theme executive",
                Priority = pptPri + 5
            });

            // DaVinci Resolve AI/API workflows
            int dvPri = appLow.Contains("resolve") || appLow.Contains("davinci") ? 90 : 52;
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.captions",
                Title = "DaVinci: Generate local auto-captions (.srt)",
                Subtitle = "Transcribes active clip locally with Whisper and imports .srt into Media Pool",
                Category = "DaVinci Resolve",
                Prompt = "Generate auto captions in DaVinci Resolve",
                TargetMode = "drive",
                Keywords = "davinci resolve captions subtitles srt whisper transcribe video",
                Priority = dvPri + 5
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.silences",
                Title = "DaVinci: Detect & mark silent pauses",
                Subtitle = "Scans clip audio locally for dead air and drops red jumpcut markers on the timeline",
                Category = "DaVinci Resolve",
                Prompt = "Detect silences in DaVinci Resolve",
                TargetMode = "drive",
                Keywords = "davinci resolve silence dead air jumpcut pauses markers video",
                Priority = dvPri + 4
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.punchin",
                Title = "DaVinci: Punch-in zoom +15% on current clip",
                Subtitle = "Applies a crisp 1.15x zoom punch-in directly via the Resolve API",
                Category = "DaVinci Resolve",
                Prompt = "Punch in 15% on this clip in DaVinci Resolve",
                TargetMode = "drive",
                Keywords = "davinci resolve zoom punch in scale crop video",
                Priority = dvPri + 3
            });

            // Live Browser CDP inspection
            int webPri = appLow.Contains("chrome") || appLow.Contains("edge") || appLow.Contains("msedge") ? 86 : 50;
            list.Add(new PaletteCommandItem
            {
                Id = "browser.cdp",
                Title = "Inspect live CSS layout & console errors",
                Subtitle = "Reads computed flexbox/grid rules directly via Chrome/Edge CDP or DevTools",
                Category = "Browser",
                Prompt = "Inspect the live page layout, computed CSS flexbox/grid rules, and any console errors",
                TargetMode = "guide",
                Keywords = "browser chrome edge devtools css flexbox grid dom console inspect cdp",
                Priority = webPri + 4
            });

            // DaVinci Resolve workflows
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.silence",
                Title = "Cut out silence / dead air",
                Subtitle = "Detect and trim silent pauses across the active DaVinci timeline",
                Category = "DaVinci",
                Prompt = "In DaVinci Resolve, detect and cut out silence and dead air from the active timeline clips cleanly",
                TargetMode = "drive",
                Keywords = "resolve davinci silence dead air trim jump cut audio timeline edit video",
                Priority = resolvePri + 10
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.captions",
                Title = "Add auto captions / subtitles",
                Subtitle = "Generate synchronized subtitles from audio on the DaVinci timeline",
                Category = "DaVinci",
                Prompt = "In DaVinci Resolve, open the timeline audio transcription and create auto captions / subtitles on a subtitle track",
                TargetMode = "drive",
                Keywords = "resolve davinci captions subtitles transcribe text video",
                Priority = resolvePri + 9
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.cinematic",
                Title = "Cinematic color grade (Color page + serial node)",
                Subtitle = "Switch to Color page, add a serial node, and apply a clean filmic contrast & color grade",
                Category = "DaVinci",
                Prompt = "Switch to the Color page in DaVinci Resolve (Shift+6), add a serial node (Alt+S), and apply a balanced cinematic color grade with clean contrast and warm highlights",
                TargetMode = "drive",
                Keywords = "resolve davinci color grade cinematic node lut contrast colorpage",
                Priority = resolvePri + 8
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.audio",
                Title = "Clean up audio & voice isolation",
                Subtitle = "Switch to Fairlight / Inspector and enable Voice Isolation & loudness normalization",
                Category = "DaVinci",
                Prompt = "In DaVinci Resolve, clean up the dialogue audio track by enabling Voice Isolation and normalizing voice loudness",
                TargetMode = "drive",
                Keywords = "resolve davinci audio voice isolation fairlight denoise clean sound",
                Priority = resolvePri + 7
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.youtube",
                Title = "Export for YouTube 1080p/4K (Deliver page)",
                Subtitle = "Switch to Deliver page and configure a YouTube 1080p/4K H.264/H.265 render preset",
                Category = "DaVinci",
                Prompt = "Switch to the Deliver page in DaVinci Resolve (Shift+8), select the YouTube 1080p or 4K preset, and prepare it for rendering",
                TargetMode = "drive",
                Keywords = "resolve davinci export youtube 1080p 4k deliver render mp4",
                Priority = resolvePri + 6
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.watchrender",
                Title = "Watch & Notify when DaVinci render finishes",
                Subtitle = "Select the DaVinci render progress bar and get a spoken alert when it finishes",
                Category = "DaVinci",
                ActionKey = "tool:watch:DaVinci render",
                Keywords = "resolve davinci watch notify render finish progress alert done",
                Priority = resolvePri + 5
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.splitripple",
                Title = "Split clip and ripple delete",
                Subtitle = "Cut at playhead and ripple delete the unwanted segment",
                Category = "DaVinci",
                Prompt = "Split the clip at the playhead in DaVinci Resolve and ripple delete the selected segment",
                TargetMode = "drive",
                Keywords = "resolve blade cut ripple delete timeline edit video",
                Priority = resolvePri + 4
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.split",
                Title = "Split clip at playhead",
                Subtitle = "Blade cut on timeline (Ctrl+B)",
                Category = "DaVinci",
                Prompt = "split clip",
                TargetMode = "drive",
                Keywords = "resolve blade cut timeline edit video",
                Priority = resolvePri + 3
            });
            list.Add(new PaletteCommandItem
            {
                Id = "davinci.dissolve",
                Title = "Add Cross Dissolve",
                Subtitle = "Add default video transition (Ctrl+T)",
                Category = "DaVinci",
                Prompt = "add cross dissolve",
                TargetMode = "drive",
                Keywords = "resolve transition fade timeline video",
                Priority = resolvePri + 2
            });

            // VS Code / Antigravity / Cursor workflows
            list.Add(new PaletteCommandItem
            {
                Id = "code.explain",
                Title = "Explain visible code step by step",
                Subtitle = "Guide walkthrough of the visible code on screen",
                Category = "Code",
                Prompt = "Explain the visible code on screen step by step",
                TargetMode = "guide",
                Keywords = "vscode antigravity cursor debug read explain code",
                Priority = codePri + 4
            });
            list.Add(new PaletteCommandItem
            {
                Id = "code.bugs",
                Title = "Find bugs in this file",
                Subtitle = "Inspect visible code and highlight bugs or edge cases",
                Category = "Code",
                Prompt = "Find bugs, logic issues, or edge cases in this file and explain how to fix them",
                TargetMode = "guide",
                Keywords = "vscode antigravity cursor review inspect error bug file",
                Priority = codePri + 3
            });
            list.Add(new PaletteCommandItem
            {
                Id = "code.refactor",
                Title = "Refactor selection",
                Subtitle = "Clean up selected code while preserving behavior",
                Category = "Code",
                Prompt = "Refactor and clean up the selected code while preserving behavior",
                TargetMode = "drive",
                Keywords = "vscode antigravity cursor cleanup rewrite edit",
                Priority = codePri + 1
            });

            // Always-available Updraft Tutor & Screen actions
            list.Add(new PaletteCommandItem
            {
                Id = "board.breakdown",
                Title = "Break down a math/concept problem on Updraft Board",
                Subtitle = "Visual step-by-step animated chalkboard lesson for what's on screen",
                Category = "Board",
                Prompt = "Break down the math or concept problem on my screen step by step on Updraft Board",
                TargetMode = "guide",
                Keywords = "math concept problem tutor whiteboard chalkboard updraft board explain visual",
                Priority = 68
            });
            list.Add(new PaletteCommandItem
            {
                Id = "board.quiz",
                Title = "Quiz me on what's on screen",
                Subtitle = "Interactive one-question-at-a-time study check on visible material",
                Category = "Board",
                Prompt = "Quiz me on what is currently on my screen, asking one question at a time",
                TargetMode = "guide",
                Keywords = "quiz study practice test flashcard learn screen",
                Priority = 64
            });
            list.Add(new PaletteCommandItem
            {
                Id = "app.explain",
                Title = "Explain what's on my screen",
                Subtitle = "Guide overview with visual highlights",
                Category = "App",
                Prompt = "Explain what is on my screen",
                TargetMode = "guide",
                Keywords = "screen help guide overview",
                Priority = 52
            });
            list.Add(new PaletteCommandItem
            {
                Id = "app.undo",
                Title = "Undo last action (Ctrl+Z)",
                Subtitle = "Send instant undo command to active app",
                Category = "App",
                ActionKey = "tool:undo",
                Keywords = "revert back ctrl+z undo",
                Priority = 50
            });

            // User Voice Macros
            if (macros != null)
            {
                for (int i = 0; i < macros.Count; i++)
                {
                    VoiceMacro m = macros[i];
                    if (m == null || string.IsNullOrWhiteSpace(m.Trigger) || string.IsNullOrWhiteSpace(m.Prompt)) continue;
                    bool appMatch = !string.IsNullOrWhiteSpace(m.AppFilter) &&
                                    !string.IsNullOrEmpty(appLow) &&
                                    appLow.IndexOf(m.AppFilter.Trim().ToLowerInvariant(), StringComparison.Ordinal) >= 0;
                    string sub = m.Prompt;
                    if (!string.IsNullOrWhiteSpace(m.AppFilter)) sub = "[" + m.AppFilter + "] " + sub;
                    list.Add(new PaletteCommandItem
                    {
                        Id = "macro." + i,
                        Title = m.Trigger,
                        Subtitle = sub,
                        Category = "Macro",
                        Prompt = m.Prompt,
                        TargetMode = m.Mode ?? "",
                        Keywords = (m.AppFilter ?? "") + " " + (m.Mode ?? "") + " voice macro",
                        Priority = appMatch ? 95 : 58
                    });
                }
            }

            // Modes
            string curMode = settings != null ? (settings.Mode ?? "auto").ToLowerInvariant() : "auto";
            list.Add(new PaletteCommandItem
            {
                Id = "mode.auto",
                Title = "Switch to Auto (Smart)",
                Subtitle = curMode == "auto" ? "Currently active — Guide for questions, Drive for actions" : "Guide for questions, Drive for actions",
                Category = "Mode",
                ActionKey = "mode:auto",
                Keywords = "smart auto mode",
                Priority = 44
            });
            list.Add(new PaletteCommandItem
            {
                Id = "mode.guide",
                Title = "Switch to Guide",
                Subtitle = curMode == "guide" ? "Currently active — explains and highlights without clicking" : "Explains and highlights without clicking",
                Category = "Mode",
                ActionKey = "mode:guide",
                Keywords = "guide safe readonly mode",
                Priority = 43
            });
            list.Add(new PaletteCommandItem
            {
                Id = "mode.drive",
                Title = "Switch to Drive",
                Subtitle = curMode == "drive" ? "Currently active — controls mouse and keyboard" : "Controls your real mouse and keyboard",
                Category = "Mode",
                ActionKey = "mode:drive",
                Keywords = "drive control click type mode",
                Priority = 42
            });
            list.Add(new PaletteCommandItem
            {
                Id = "mode.dryrun",
                Title = "Switch to Dry-run",
                Subtitle = curMode == "dry-run" ? "Currently active — previews actions safely" : "Previews what it would do without clicking",
                Category = "Mode",
                ActionKey = "mode:dry-run",
                Keywords = "dry-run preview test mode",
                Priority = 41
            });

            // Tools
            list.Add(new PaletteCommandItem
            {
                Id = "tool.snip",
                Title = "Snip Region to Ask (1:1 Crisp)",
                Subtitle = "Drag any screen area for lossless 1:1 vision capture (Ctrl+Shift+S)",
                Category = "App",
                ActionKey = "tool:snip",
                Keywords = "snip screenshot region crop zoom capture ask crisp 1:1",
                Priority = 78
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.watch",
                Title = "Watch & Notify (Render / Build / Download)",
                Subtitle = "Monitor a progress bar or terminal and alert you when it settles (0 LLM calls)",
                Category = "App",
                ActionKey = "tool:watch",
                Keywords = "watch notify monitor render build download progress finish alert",
                Priority = 72
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.teach_routine",
                Title = "Teach a Routine (Record Clicks & Keys)",
                Subtitle = "Record a repeatable workflow and replay it in < 1 s with zero AI calls",
                Category = "Macro",
                ActionKey = "tool:teach_routine",
                Keywords = "teach routine record macro workflow clicks keys automation",
                Priority = 70
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.routines",
                Title = "Manage / Run Routines...",
                Subtitle = "Browse, replay, record, or delete your saved desktop routines",
                Category = "Macro",
                ActionKey = "tool:routines",
                Keywords = "manage run routines saved macros replay workflows",
                Priority = 69
            });
            bool hfOn = settings != null && settings.HandsFreeEnabled;
            list.Add(new PaletteCommandItem
            {
                Id = "tool.handsfree",
                Title = "Toggle Hands-Free Voice",
                Subtitle = hfOn ? "Currently ON — Ctrl+Shift+M" : "Currently OFF — speak naturally (Ctrl+Shift+M)",
                Category = "App",
                ActionKey = "tool:handsfree",
                Keywords = "mic vad voice handsfree wake word",
                Priority = 46
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.draw",
                Title = "Toggle Epic Pen Draw",
                Subtitle = "Highlight or sketch directly on screen (Ctrl+Shift+D)",
                Category = "App",
                ActionKey = "tool:draw",
                Keywords = "pen highlighter annotate overlay draw",
                Priority = 45
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.settings",
                Title = "Open Settings",
                Subtitle = "Theme, models, voice, wake word, and Mini-HUD",
                Category = "App",
                ActionKey = "tool:settings",
                Keywords = "preferences config voice keys settings",
                Priority = 30
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.history",
                Title = "Open History",
                Subtitle = "Inspect recent tasks and 6-clock telemetry",
                Category = "App",
                ActionKey = "tool:history",
                Keywords = "tasks log replay history",
                Priority = 29
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.macros",
                Title = "Manage Voice Macros",
                Subtitle = "Add or edit custom trigger phrases in Settings > Voice",
                Category = "Macro",
                ActionKey = "tool:macros",
                Keywords = "voice macro edit add settings",
                Priority = 28
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.doctor",
                Title = "Run Updraft Doctor (Health Check)",
                Subtitle = "Check local brain, AI provider, mic, Whisper, TTS, monitors, and MCP links",
                Category = "App",
                ActionKey = "tool:doctor",
                Keywords = "doctor diagnostics health check troubleshoot status debug whisper tts",
                Priority = 28
            });
            list.Add(new PaletteCommandItem
            {
                Id = "tool.updates",
                Title = "Check for Updraft Updates",
                Subtitle = "Check GitHub Releases for a newer version of Updraft",
                Category = "App",
                ActionKey = "tool:updates",
                Keywords = "update upgrade version github release check new",
                Priority = 27
            });

            return list;
        }

        private sealed class PaletteListPanel : Control
        {
            private readonly int _rowHeight;
            private List<PaletteCommandItem> _items = new List<PaletteCommandItem>();
            private int _selectedIndex = 0;
            private int _hoverIndex = -1;
            private int _scrollOffset = 0;

            public event Action<PaletteCommandItem> ItemActivated;

            public PaletteCommandItem SelectedItem
            {
                get
                {
                    if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
                    {
                        return _items[_selectedIndex];
                    }
                    return null;
                }
            }

            public PaletteListPanel(int rowHeight)
            {
                _rowHeight = Math.Max(28, rowHeight);
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.ResizeRedraw,
                    true
                );
                Cursor = Cursors.Hand;
                TabStop = false;
            }

            public void SetItems(List<PaletteCommandItem> items)
            {
                _items = items != null ? new List<PaletteCommandItem>(items) : new List<PaletteCommandItem>();
                _selectedIndex = _items.Count > 0 ? 0 : -1;
                _hoverIndex = -1;
                _scrollOffset = 0;
                Invalidate();
            }

            public void MoveSelection(int delta)
            {
                if (_items.Count == 0) return;
                int next = _selectedIndex + delta;
                if (next < 0) next = _items.Count - 1;
                else if (next >= _items.Count) next = 0;
                _selectedIndex = next;
                EnsureSelectedVisible();
                Invalidate();
            }

            private void EnsureSelectedVisible()
            {
                if (_selectedIndex < 0) return;
                int rowTop = _selectedIndex * _rowHeight;
                int rowBottom = rowTop + _rowHeight;
                if (rowTop < _scrollOffset)
                {
                    _scrollOffset = rowTop;
                }
                else if (rowBottom > _scrollOffset + Height)
                {
                    _scrollOffset = Math.Max(0, rowBottom - Height);
                }
                ClampScroll();
            }

            private void ClampScroll()
            {
                int maxScroll = Math.Max(0, _items.Count * _rowHeight - Height);
                if (_scrollOffset < 0) _scrollOffset = 0;
                if (_scrollOffset > maxScroll) _scrollOffset = maxScroll;
            }

            protected override void OnMouseWheel(MouseEventArgs e)
            {
                base.OnMouseWheel(e);
                int step = _rowHeight * 2;
                _scrollOffset += (e.Delta > 0 ? -step : step);
                ClampScroll();
                Invalidate();
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int idx = (e.Y + _scrollOffset) / _rowHeight;
                if (idx < 0 || idx >= _items.Count) idx = -1;
                if (idx != _hoverIndex)
                {
                    _hoverIndex = idx;
                    if (idx >= 0) _selectedIndex = idx;
                    Invalidate();
                }
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                if (_hoverIndex != -1)
                {
                    _hoverIndex = -1;
                    Invalidate();
                }
            }

            protected override void OnMouseClick(MouseEventArgs e)
            {
                base.OnMouseClick(e);
                if (e.Button != MouseButtons.Left) return;
                int idx = (e.Y + _scrollOffset) / _rowHeight;
                if (idx >= 0 && idx < _items.Count)
                {
                    _selectedIndex = idx;
                    var ev = ItemActivated;
                    if (ev != null) ev(_items[idx]);
                }
            }

            private static void ResolveBadgeColors(string category, out Color fill, out Color fg)
            {
                string c = (category ?? "").Trim().ToLowerInvariant();
                if (c == "excel")
                {
                    fill = FreefallTheme.LandedSoft;
                    fg = FreefallTheme.Landed;
                }
                else if (c == "davinci")
                {
                    fill = FreefallTheme.CanopySoft;
                    fg = FreefallTheme.CanopyDark;
                }
                else if (c == "code")
                {
                    fill = FreefallTheme.SkySoft;
                    fg = FreefallTheme.SkyDark;
                }
                else if (c == "mode")
                {
                    fill = FreefallTheme.HoldSoft;
                    fg = FreefallTheme.Hold;
                }
                else if (c == "macro")
                {
                    fill = FreefallTheme.CanopySoft;
                    fg = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi;
                }
                else
                {
                    fill = FreefallTheme.SurfaceElevated;
                    fg = FreefallTheme.Ink2;
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.Clear(FreefallTheme.Surface);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                if (_items.Count == 0)
                {
                    using (var f = new Font("Segoe UI", 8.6f))
                    using (var br = new SolidBrush(FreefallTheme.Ink3))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                    {
                        g.DrawString("No matching commands", f, br, new RectangleF(0f, 0f, Width, Height), sf);
                    }
                    return;
                }

                bool hasScroll = (_items.Count * _rowHeight) > Height;
                int contentRight = hasScroll ? (Width - 10) : (Width - 4);

                using (var titleFont = new Font("Segoe UI Semibold", 8.5f))
                using (var subFont = new Font("Segoe UI", 7.4f))
                using (var badgeFont = new Font("Segoe UI Semibold", 7.1f))
                using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    sf.HotkeyPrefix = HotkeyPrefix.None;
                    sf.Trimming = StringTrimming.EllipsisCharacter;

                    int firstIdx = Math.Max(0, _scrollOffset / _rowHeight);
                    int lastIdx = Math.Min(_items.Count - 1, (_scrollOffset + Height) / _rowHeight + 1);

                    for (int i = firstIdx; i <= lastIdx; i++)
                    {
                        PaletteCommandItem item = _items[i];
                        int ry = i * _rowHeight - _scrollOffset;
                        bool sel = (i == _selectedIndex);
                        bool hov = (i == _hoverIndex);

                        RectangleF rowRect = new RectangleF(4f, ry + 1f, contentRight - 4f, _rowHeight - 2f);
                        if (sel || hov)
                        {
                            Color rowBg = sel
                                ? (FreefallTheme.IsLight ? FreefallTheme.CanopySoft : Color.FromArgb(255, 0x28, 0x2B, 0x36))
                                : FreefallTheme.SurfaceElevated;
                            using (var rp = FreefallGfx.RoundedRect(rowRect, 7f))
                            using (var br = new SolidBrush(rowBg))
                            {
                                g.FillPath(br, rp);
                            }
                            if (sel)
                            {
                                using (var acc = new SolidBrush(FreefallTheme.Canopy))
                                using (var ap = FreefallGfx.RoundedRect(new RectangleF(rowRect.X + 1f, rowRect.Y + 6f, 3f, rowRect.Height - 12f), 1.5f))
                                {
                                    g.FillPath(acc, ap);
                                }
                            }
                        }

                        // Category pill badge on the right
                        string cat = string.IsNullOrWhiteSpace(item.Category) ? "App" : item.Category;
                        SizeF badgeTextSz = g.MeasureString(cat, badgeFont, 100, sf);
                        float badgeW = Math.Max(42f, Math.Min(68f, badgeTextSz.Width + 12f));
                        float badgeH = 18f;
                        RectangleF badgeRect = new RectangleF(
                            rowRect.Right - badgeW - 8f,
                            rowRect.Y + (rowRect.Height - badgeH) * 0.5f,
                            badgeW,
                            badgeH);
                        Color badgeFill;
                        Color badgeFg;
                        ResolveBadgeColors(cat, out badgeFill, out badgeFg);
                        using (var bp = FreefallGfx.RoundedRect(badgeRect, 9f))
                        using (var bbr = new SolidBrush(badgeFill))
                        {
                            g.FillPath(bbr, bp);
                        }
                        using (var bf = new SolidBrush(badgeFg))
                        using (var bsf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                        {
                            g.DrawString(cat, badgeFont, bf, badgeRect, bsf);
                        }

                        // Title & subtitle
                        float textX = rowRect.X + 11f;
                        float textW = Math.Max(40f, badgeRect.Left - textX - 8f);
                        bool hasSub = !string.IsNullOrWhiteSpace(item.Subtitle);

                        using (var tbr = new SolidBrush(sel && FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.Ink))
                        {
                            sf.Alignment = StringAlignment.Near;
                            sf.LineAlignment = hasSub ? StringAlignment.Near : StringAlignment.Center;
                            RectangleF tr = hasSub
                                ? new RectangleF(textX, rowRect.Y + 4f, textW, 16f)
                                : new RectangleF(textX, rowRect.Y, textW, rowRect.Height);
                            g.DrawString(item.Title ?? "", titleFont, tbr, tr, sf);
                        }

                        if (hasSub)
                        {
                            using (var sbr = new SolidBrush(FreefallTheme.Ink2))
                            {
                                sf.LineAlignment = StringAlignment.Near;
                                g.DrawString(item.Subtitle, subFont, sbr, new RectangleF(textX, rowRect.Y + 19f, textW, 14f), sf);
                            }
                        }
                    }
                }

                // Minimalist overlay scrollbar thumb
                if (hasScroll)
                {
                    float totalH = _items.Count * _rowHeight;
                    float thumbH = Math.Max(24f, Height * (Height / totalH));
                    float maxScroll = Math.Max(1f, totalH - Height);
                    float thumbY = (_scrollOffset / maxScroll) * (Height - thumbH);
                    using (var sp = FreefallGfx.RoundedRect(new RectangleF(Width - 6f, thumbY + 2f, 4f, thumbH - 4f), 2f))
                    using (var sbr = new SolidBrush(Color.FromArgb(120, FreefallTheme.Ink3)))
                    {
                        g.FillPath(sbr, sp);
                    }
                }
            }
        }
    }

    // =========================================================================
    // 7. MonitorPickerDialog — ultra-fast frameless "Ask Which Monitor?" pill
    // =========================================================================
    public sealed class MonitorPickerDialog : Form
    {
        private const int PickerWidth = 348;

        private readonly List<DisplayAppSummary> _displays;
        private readonly List<MonitorOptionButton> _optionButtons = new List<MonitorOptionButton>();
        private readonly int _activeDisplayId;
        private int _focusedIdx;

        public int SelectedDisplayId { get; private set; }
        public bool Cancelled { get; private set; }
        public int OptionCount { get { return _optionButtons.Count; } }

        public MonitorPickerDialog(
            IList<DisplayAppSummary> displays = null,
            int activeDisplayId = 0,
            Point? anchorScreenPoint = null,
            bool visibleToCapture = true)
        {
            _displays = (displays != null && displays.Count > 0)
                ? new List<DisplayAppSummary>(displays)
                : Win32.ListDisplaysWithApps();
            _activeDisplayId = activeDisplayId;
            Cancelled = true;
            SelectedDisplayId = 0;

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            Text = "Quick Actions \u2014 Updraft";
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 8.8f);

            // Header bar (draggable)
            var headerPanel = new Panel
            {
                Location = new Point(0, 0),
                Size = new Size(PickerWidth, 38),
                BackColor = FreefallTheme.Surface
            };
            headerPanel.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);

            var iconPanel = new Panel
            {
                Location = new Point(12, 11),
                Size = new Size(16, 16),
                BackColor = FreefallTheme.Surface
            };
            iconPanel.Paint += (s, e) =>
            {
                FreefallGfx.DrawGlyph(e.Graphics, FreefallIconGlyph.Monitor, new RectangleF(0f, 0f, 15f, 15f), FreefallTheme.Canopy, 1.5f);
            };
            iconPanel.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            headerPanel.Controls.Add(iconPanel);

            var titleLbl = new Label
            {
                Text = "Choose Monitor \u2014 Updraft",
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI Semibold", 8.9f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(34, 11)
            };
            titleLbl.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            headerPanel.Controls.Add(titleLbl);

            var escBtn = new FreefallButton
            {
                Text = "Esc",
                Location = new Point(PickerWidth - 44, 9),
                Size = new Size(32, 20),
                CornerRadius = 6,
                FillColor = FreefallTheme.SurfaceSunken,
                TextColor = FreefallTheme.Ink3,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Consolas", 7.4f, FontStyle.Bold)
            };
            escBtn.Click += delegate { CancelSelection(); };
            headerPanel.Controls.Add(escBtn);

            var topSep = new Panel
            {
                Location = new Point(0, 38),
                Size = new Size(PickerWidth, 1),
                BackColor = FreefallTheme.Hairline
            };

            Controls.Add(headerPanel);
            Controls.Add(topSep);

            int y = 47;
            int maxShown = Math.Min(9, _displays.Count);
            int defaultFocus = 0;
            for (int i = 0; i < maxShown; i++)
            {
                DisplayAppSummary d = _displays[i];
                if (d == null) continue;
                int targetId = d.Id;
                bool isActive = (_activeDisplayId == d.Id);
                if (isActive) defaultFocus = _optionButtons.Count;

                string pos = string.IsNullOrWhiteSpace(d.PositionTag) ? "" : (" \u00B7 " + d.PositionTag.Trim());
                string mainTag = d.IsMain ? " \u00B7 Primary" : "";
                string title = "Mon " + d.Id + pos + mainTag;
                string sub = FormatAppsSubtitle(d.Apps);
                string keyLabel = (i + 1).ToString(CultureInfo.InvariantCulture);

                var opt = new MonitorOptionButton(keyLabel, title, sub, targetId, isActive)
                {
                    Location = new Point(12, y),
                    Size = new Size(PickerWidth - 24, 42)
                };
                int capturedIdx = _optionButtons.Count;
                opt.Click += delegate { AcceptSelection(targetId); };
                opt.MouseEnter += delegate { SetFocusedIndex(capturedIdx); };
                Controls.Add(opt);
                _optionButtons.Add(opt);
                y += 48;
            }

            // Both / All Monitors button
            bool bothActive = (_activeDisplayId == -1);
            if (bothActive) defaultFocus = _optionButtons.Count;
            string bothTitle = maxShown > 2
                ? ("All " + maxShown.ToString(CultureInfo.InvariantCulture) + " Monitors")
                : "Both Monitors";
            var bothOpt = new MonitorOptionButton("B", bothTitle, "See all screens at once", -1, bothActive)
            {
                Location = new Point(12, y),
                Size = new Size(PickerWidth - 24, 38)
            };
            int bothIdx = _optionButtons.Count;
            bothOpt.Click += delegate { AcceptSelection(-1); };
            bothOpt.MouseEnter += delegate { SetFocusedIndex(bothIdx); };
            Controls.Add(bothOpt);
            _optionButtons.Add(bothOpt);
            y += 46;

            // Compact footer hint bar
            var footSep = new Panel
            {
                Location = new Point(0, y),
                Size = new Size(PickerWidth, 1),
                BackColor = FreefallTheme.Hairline
            };
            var footBar = new Panel
            {
                Location = new Point(0, y + 1),
                Size = new Size(PickerWidth, 24),
                BackColor = FreefallTheme.SurfaceSunken
            };
            footBar.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            string rangeStr = maxShown > 1
                ? ("1-" + maxShown.ToString(CultureInfo.InvariantCulture))
                : "1";
            var hintLbl = new Label
            {
                Text = "Press " + rangeStr + " to pick  \u00B7  B for both  \u00B7  Esc to cancel",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.SurfaceSunken,
                Font = new Font("Segoe UI", 7.4f),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter,
                UseMnemonic = false,
                Location = new Point(8, 2),
                Size = new Size(PickerWidth - 16, 19)
            };
            hintLbl.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            footBar.Controls.Add(hintLbl);

            Controls.Add(footSep);
            Controls.Add(footBar);

            int totalH = y + 25;
            ClientSize = new Size(PickerWidth, totalH);
            SetFocusedIndex(defaultFocus);
            PositionDialog(anchorScreenPoint);

            Shown += delegate
            {
                try { Activate(); } catch { }
            };
        }

        private static string FormatAppsSubtitle(IList<string> apps)
        {
            if (apps == null || apps.Count == 0) return "Desktop";
            int take = Math.Min(4, apps.Count);
            var list = new List<string>(take);
            for (int i = 0; i < take; i++)
            {
                if (!string.IsNullOrWhiteSpace(apps[i])) list.Add(apps[i].Trim());
            }
            if (list.Count == 0) return "Desktop";
            string joined = string.Join(", ", list.ToArray());
            if (apps.Count > take) joined += ", \u2026";
            return joined;
        }

        private void SetFocusedIndex(int idx)
        {
            if (_optionButtons.Count == 0) return;
            _focusedIdx = Math.Max(0, Math.Min(_optionButtons.Count - 1, idx));
            for (int i = 0; i < _optionButtons.Count; i++)
            {
                _optionButtons[i].IsKeyboardFocused = (i == _focusedIdx);
            }
        }

        private void PositionDialog(Point? anchorScreenPoint)
        {
            Point anchor = anchorScreenPoint.HasValue ? anchorScreenPoint.Value : Win32.CursorPosition();
            Screen scr = Screen.FromPoint(anchor);
            Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;

            int x = anchor.X - Width / 2;
            int y = anchor.Y - Height / 2;
            x = Math.Max(work.Left + 12, Math.Min(work.Right - Width - 12, x));
            y = Math.Max(work.Top + 12, Math.Min(work.Bottom - Height - 12, y));
            Location = new Point(x, y);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Escape)
            {
                CancelSelection();
                return true;
            }
            if (key == Keys.B || key == Keys.D0 || key == Keys.NumPad0)
            {
                AcceptSelection(-1);
                return true;
            }
            if (key >= Keys.D1 && key <= Keys.D9)
            {
                int idx = (int)(key - Keys.D1);
                if (idx >= 0 && idx < _displays.Count)
                {
                    AcceptSelection(_displays[idx].Id);
                    return true;
                }
            }
            if (key >= Keys.NumPad1 && key <= Keys.NumPad9)
            {
                int idx = (int)(key - Keys.NumPad1);
                if (idx >= 0 && idx < _displays.Count)
                {
                    AcceptSelection(_displays[idx].Id);
                    return true;
                }
            }
            if (key == Keys.Down)
            {
                SetFocusedIndex((_focusedIdx + 1) % Math.Max(1, _optionButtons.Count));
                return true;
            }
            if (key == Keys.Up)
            {
                int count = Math.Max(1, _optionButtons.Count);
                SetFocusedIndex((_focusedIdx - 1 + count) % count);
                return true;
            }
            if (key == Keys.Enter && _focusedIdx >= 0 && _focusedIdx < _optionButtons.Count)
            {
                AcceptSelection(_optionButtons[_focusedIdx].DisplayId);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void AcceptSelection(int displayId)
        {
            SelectedDisplayId = displayId;
            Cancelled = false;
            DialogResult = DialogResult.OK;
            Close();
        }

        private void CancelSelection()
        {
            SelectedDisplayId = 0;
            Cancelled = true;
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private sealed class MonitorOptionButton : Control
        {
            private readonly string _keyBadge;
            private readonly string _title;
            private readonly string _subtitle;
            private readonly bool _isActive;
            private bool _hovering;
            private bool _pressing;
            private bool _kbFocused;

            public int DisplayId { get; private set; }

            public bool IsKeyboardFocused
            {
                get { return _kbFocused; }
                set
                {
                    if (_kbFocused != value)
                    {
                        _kbFocused = value;
                        Invalidate();
                    }
                }
            }

            public MonitorOptionButton(string keyBadge, string title, string subtitle, int displayId, bool isActive)
            {
                _keyBadge = keyBadge ?? "";
                _title = title ?? "";
                _subtitle = subtitle ?? "";
                DisplayId = displayId;
                _isActive = isActive;

                SetStyle(
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.ResizeRedraw,
                    true);
                Cursor = Cursors.Hand;
                BackColor = FreefallTheme.Surface;
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                base.OnMouseEnter(e);
                _hovering = true;
                Invalidate();
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _hovering = false;
                _pressing = false;
                Invalidate();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button == MouseButtons.Left)
                {
                    _pressing = true;
                    Invalidate();
                }
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (_pressing)
                {
                    _pressing = false;
                    Invalidate();
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                using (var parentBg = new SolidBrush(FreefallTheme.Surface))
                {
                    g.FillRectangle(parentBg, ClientRectangle);
                }

                bool lit = _hovering || _kbFocused;
                Color bg = FreefallTheme.SurfaceSunken;
                if (_pressing)
                {
                    bg = FreefallTheme.IsLight
                        ? FreefallGfx.AdjustBrightness(FreefallTheme.SurfaceElevated, -10)
                        : FreefallGfx.AdjustBrightness(FreefallTheme.SurfaceElevated, 14);
                }
                else if (lit)
                {
                    bg = FreefallTheme.SurfaceElevated;
                }

                Color border = lit
                    ? Color.FromArgb(165, FreefallTheme.Canopy)
                    : (_isActive ? Color.FromArgb(105, FreefallTheme.Canopy) : FreefallTheme.Hairline);

                RectangleF rect = new RectangleF(0.6f, 0.6f, Width - 1.4f, Height - 1.4f);
                using (var path = FreefallGfx.RoundedRect(rect, 8f))
                {
                    using (var fill = new SolidBrush(bg)) g.FillPath(fill, path);
                    using (var pen = new Pen(border, lit ? 1.25f : 1f)) g.DrawPath(pen, path);
                }

                // Shortcut keycap badge on left
                float badgeSize = 22f;
                RectangleF keyRect = new RectangleF(10f, (Height - badgeSize) * 0.5f, badgeSize, badgeSize);
                Color keyBg = lit ? FreefallTheme.Canopy : FreefallTheme.SurfaceElevated;
                Color keyFg = lit ? Color.White : FreefallTheme.Ink;
                Color keyBorder = lit ? FreefallTheme.Canopy : FreefallTheme.Hairline;
                using (var kp = FreefallGfx.RoundedRect(keyRect, 6f))
                {
                    using (var kbr = new SolidBrush(keyBg)) g.FillPath(kbr, kp);
                    using (var kpen = new Pen(keyBorder, 0.9f)) g.DrawPath(kpen, kp);
                }
                using (var keyFont = new Font("Consolas", 8.2f, FontStyle.Bold))
                using (var kfg = new SolidBrush(keyFg))
                using (var ksf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                {
                    g.DrawString(_keyBadge, keyFont, kfg, keyRect, ksf);
                }

                // Right-side Active pill when currently active
                float rightLimit = Width - 10f;
                if (_isActive)
                {
                    float pillW = 46f;
                    float pillH = 16f;
                    RectangleF pillR = new RectangleF(Width - pillW - 10f, (Height - pillH) * 0.5f, pillW, pillH);
                    using (var pp = FreefallGfx.RoundedRect(pillR, 8f))
                    using (var pbr = new SolidBrush(FreefallTheme.CanopySoft))
                    {
                        g.FillPath(pbr, pp);
                    }
                    using (var pFont = new Font("Segoe UI Semibold", 6.9f))
                    using (var pFg = new SolidBrush(FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi))
                    using (var psf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                    {
                        g.DrawString("Active", pFont, pFg, pillR, psf);
                    }
                    rightLimit = pillR.Left - 6f;
                }

                float textX = 40f;
                float textW = Math.Max(40f, rightLimit - textX);
                using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    sf.HotkeyPrefix = HotkeyPrefix.None;
                    sf.Trimming = StringTrimming.EllipsisCharacter;
                    sf.Alignment = StringAlignment.Near;
                    sf.LineAlignment = StringAlignment.Near;

                    using (var titleFont = new Font("Segoe UI Semibold", 8.5f))
                    using (var titleBr = new SolidBrush(FreefallTheme.Ink))
                    {
                        g.DrawString(_title, titleFont, titleBr, new RectangleF(textX, 5f, textW, 16f), sf);
                    }
                    using (var subFont = new Font("Segoe UI", 7.6f))
                    using (var subBr = new SolidBrush(FreefallTheme.Ink2))
                    {
                        g.DrawString(_subtitle, subFont, subBr, new RectangleF(textX, 21f, textW, 15f), sf);
                    }
                }
            }
        }
    }

    // =========================================================================
    // 8. DoctorDialog — In-App Updraft Doctor System Diagnostics (560x500)
    // =========================================================================
    public sealed class DoctorDialog : Form
    {
        private const int DialogWidth = 560;
        private const int DialogHeight = 500;

        private readonly AppSettings _settings;
        private readonly Dictionary<string, string> _keys;
        private readonly BrainHost _brainHost;
        private readonly bool _brainConnected;
        private readonly int _brainPort;
        private readonly Dictionary<string, bool> _fallbackLinks;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };

        private readonly Icon _windowIcon;
        private readonly Panel _bodyPanel;
        private readonly Label _summaryLabel;
        private readonly Label _versionLabel;
        private readonly DoctorCheckCard[] _cards = new DoctorCheckCard[6];
        private readonly FreefallButton _rerunBtn;
        private readonly FreefallButton _copyBtn;
        private readonly FreefallButton _closeBtn;
        private readonly Timer _copyFlashTimer;

        private bool _running;
        private string _lastDoctorJson = "";

        public event Action<int> OpenSettingsTabRequested;

        public DoctorDialog(
            AppSettings settings,
            Dictionary<string, string> keys,
            BrainHost brainHost,
            bool brainConnected,
            int brainPort,
            Dictionary<string, bool> linkState = null,
            bool autoRun = true)
        {
            _settings = settings ?? new AppSettings();
            _keys = keys != null
                ? new Dictionary<string, string>(keys, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _brainHost = brainHost;
            _brainConnected = brainConnected;
            _brainPort = brainPort > 0 ? brainPort : (_settings.PreferredPort > 0 ? _settings.PreferredPort : 8765);
            _fallbackLinks = linkState != null
                ? new Dictionary<string, bool>(linkState, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            Text = "Updraft Doctor \u00B7 System Diagnostics";
            ClientSize = new Size(DialogWidth, DialogHeight);
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);

            _windowIcon = DropIconFactory.CreateIcon(false);
            Icon = _windowIcon;

            const int titleBarH = 36;
            const int footerH = 52;
            int bodyH = DialogHeight - titleBarH - footerH;

            var titleBar = DialogChromeHelper.BuildFramelessTitleBar(
                this,
                "Updraft Doctor \u00B7 System Diagnostics",
                DialogWidth,
                delegate { Close(); }
            );
            Controls.Add(titleBar);

            _bodyPanel = new Panel
            {
                Location = new Point(0, titleBarH),
                Size = new Size(DialogWidth, bodyH),
                BackColor = FreefallTheme.Surface,
                AutoScroll = false
            };
            Controls.Add(_bodyPanel);

            _summaryLabel = new Label
            {
                Text = "Running live system diagnostics...",
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI Semibold", 9.1f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(16, 10),
                Size = new Size(DialogWidth - 150, 20)
            };
            _bodyPanel.Controls.Add(_summaryLabel);

            _versionLabel = new Label
            {
                Text = "Updraft v" + AppUpdater.CurrentVersion,
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI", 8.0f),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                Location = new Point(DialogWidth - 130, 10),
                Size = new Size(114, 20)
            };
            _bodyPanel.Controls.Add(_versionLabel);

            int cardW = DialogWidth - 28;
            int cardH = 54;
            int cardGap = 7;
            int cardY = 38;

            string[] titles = new[]
            {
                "Local Brain & Python Runtime",
                "AI Provider & Sign-In",
                "Microphone & Local Whisper STT",
                "Natural Voice Output (TTS)",
                "Multi-Monitor & Display Visibility",
                "MCP App Links"
            };
            string[] links = new[] { null, "Open Models", "Voice Settings", null, null, null };
            int[] linkTabs = new[] { -1, 1, 2, -1, -1, -1 };

            for (int i = 0; i < 6; i++)
            {
                int tabTarget = linkTabs[i];
                var card = new DoctorCheckCard(titles[i], links[i])
                {
                    Location = new Point(14, cardY),
                    Size = new Size(cardW, cardH)
                };
                if (tabTarget >= 0)
                {
                    card.ActionClicked += delegate
                    {
                        var ev = OpenSettingsTabRequested;
                        if (ev != null) ev(tabTarget);
                        Close();
                    };
                }
                _cards[i] = card;
                _bodyPanel.Controls.Add(card);
                cardY += cardH + cardGap;
            }

            // Footer bar
            var footSep = new Panel
            {
                Location = new Point(0, DialogHeight - footerH),
                Size = new Size(DialogWidth, 1),
                BackColor = FreefallTheme.Hairline
            };
            Controls.Add(footSep);

            var footBar = new Panel
            {
                Location = new Point(0, DialogHeight - footerH + 1),
                Size = new Size(DialogWidth, footerH - 1),
                BackColor = FreefallTheme.SurfaceSunken
            };
            footBar.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            Controls.Add(footBar);

            _rerunBtn = new FreefallButton
            {
                Text = "Re-run Checks",
                Icon = FreefallIconGlyph.Refresh,
                IconSize = 11,
                Location = new Point(14, 11),
                Size = new Size(128, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.2f)
            };
            _rerunBtn.Click += delegate { RunChecksAsync(); };
            footBar.Controls.Add(_rerunBtn);

            _copyBtn = new FreefallButton
            {
                Text = "Copy Diagnostic Report",
                Icon = FreefallIconGlyph.Copy,
                IconSize = 11,
                Location = new Point(150, 11),
                Size = new Size(176, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.2f)
            };
            _copyBtn.Click += delegate { CopyReportToClipboard(); };
            footBar.Controls.Add(_copyBtn);

            _closeBtn = new FreefallButton
            {
                Text = "Close",
                Location = new Point(DialogWidth - 14 - 84, 11),
                Size = new Size(84, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.4f)
            };
            _closeBtn.Click += delegate { Close(); };
            footBar.Controls.Add(_closeBtn);

            CancelButton = _closeBtn;

            _copyFlashTimer = new Timer { Interval = 1800 };
            _copyFlashTimer.Tick += delegate
            {
                _copyFlashTimer.Stop();
                if (!IsDisposed && _copyBtn != null)
                {
                    _copyBtn.Text = "Copy Diagnostic Report";
                    _copyBtn.TextColor = FreefallTheme.Ink;
                    _copyBtn.BorderColor = FreefallTheme.Hairline;
                }
            };

            PositionInWorkingArea();
            PopulateLocalImmediateChecks();

            if (autoRun)
            {
                Shown += delegate { RunChecksAsync(); };
            }
        }

        private void PositionInWorkingArea()
        {
            Screen scr = Screen.FromPoint(Cursor.Position);
            Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
            int x = work.Left + (work.Width - DialogWidth) / 2;
            int y = work.Top + (work.Height - DialogHeight) / 2;
            x = Math.Max(work.Left + 8, Math.Min(work.Right - DialogWidth - 8, x));
            y = Math.Max(work.Top + 8, Math.Min(work.Bottom - DialogHeight - 8, y));
            if (x < work.Left) x = work.Left;
            if (y < work.Top) y = work.Top;
            Location = new Point(x, y);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true); // WDA_NONE
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }
            if (keyData == Keys.F5)
            {
                RunChecksAsync();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_copyFlashTimer != null)
                {
                    try { _copyFlashTimer.Stop(); } catch { }
                    try { _copyFlashTimer.Dispose(); } catch { }
                }
                if (_windowIcon != null)
                {
                    try { _windowIcon.Dispose(); } catch { }
                }
            }
            base.Dispose(disposing);
        }

        private void PopulateLocalImmediateChecks()
        {
            for (int i = 0; i < _cards.Length; i++)
            {
                _cards[i].SetState("checking", "Checking...");
            }
            ApplyDiagnosticsData(null);
        }

        private async void RunChecksAsync()
        {
            if (_running || IsDisposed) return;
            _running = true;
            if (_rerunBtn != null) _rerunBtn.Enabled = false;
            _summaryLabel.Text = "Running live system diagnostics...";
            _summaryLabel.ForeColor = FreefallTheme.Ink2;
            for (int i = 0; i < _cards.Length; i++)
            {
                _cards[i].SetState("checking", "Checking...");
            }

            try
            {
                string rawJson = "{}";
                if (_brainHost != null)
                {
                    rawJson = await _brainHost.RunDoctorJsonAsync(_settings, _keys);
                }
                if (IsDisposed) return;
                _lastDoctorJson = rawJson ?? "";
                ApplyDoctorJsonForTest(_lastDoctorJson);
            }
            catch
            {
                if (!IsDisposed)
                {
                    ApplyDiagnosticsData(null);
                }
            }
            finally
            {
                _running = false;
                if (!IsDisposed && _rerunBtn != null)
                {
                    _rerunBtn.Enabled = true;
                }
            }
        }

        public void ApplyDoctorJsonForTest(string doctorJson)
        {
            _lastDoctorJson = doctorJson ?? "";
            Dictionary<string, object> parsed = null;
            if (!string.IsNullOrWhiteSpace(doctorJson))
            {
                try
                {
                    parsed = _json.Deserialize<Dictionary<string, object>>(doctorJson.Trim());
                }
                catch { }
            }
            ApplyDiagnosticsData(parsed);
        }

        private void ApplyDiagnosticsData(Dictionary<string, object> doc)
        {
            // 1. Local Brain & Python Runtime
            string pyVer = ReadString(doc, "python");
            bool? venvOk = ReadNullableBool(doc, "venv");
            bool hasLocalVenv = venvOk.HasValue
                ? venvOk.Value
                : File.Exists(Path.Combine(BrainHost.FindRepoRoot(), ".venv", "Scripts", "python.exe"));

            string brainState = _brainConnected ? ("Connected on :" + _brainPort) : ("Offline (port :" + _brainPort + ")");
            string pyLabel = !string.IsNullOrEmpty(pyVer) ? ("Python " + pyVer) : "Python runtime";
            string venvLabel = hasLocalVenv ? ".venv healthy" : ".venv missing (run Setup Updraft.cmd)";

            if (_brainConnected && hasLocalVenv)
            {
                _cards[0].SetState("ok", brainState + " \u00B7 " + pyLabel + " \u00B7 " + venvLabel);
            }
            else if (!hasLocalVenv)
            {
                _cards[0].SetState("issue", brainState + " \u00B7 " + venvLabel);
            }
            else
            {
                _cards[0].SetState("warn", brainState + " \u00B7 " + pyLabel + " \u00B7 " + venvLabel);
            }

            // 2. AI Provider & Sign-In
            CliStatusInfo cli = BrainHost.DetectCliStatuses();
            Dictionary<string, object> provMap = ReadDict(doc, "providers");
            bool codexReady = ReadNullableBool(provMap, "codex_signed_in") ?? cli.CodexSignedIn;
            bool claudeReady = ReadNullableBool(provMap, "claude_cli") ?? cli.ClaudeInstalled;
            bool ollamaReady = ReadNullableBool(provMap, "ollama") ?? cli.OllamaInstalled;

            string provSpec = string.IsNullOrWhiteSpace(_settings.Provider) ? "chatgpt:" : _settings.Provider.Trim();
            string provLow = provSpec.ToLowerInvariant();
            string provStatus;
            string provDetail;
            if (provLow.StartsWith("chatgpt:"))
            {
                provStatus = codexReady ? "ok" : "warn";
                provDetail = provSpec + " \u00B7 " + (codexReady ? "Codex / ChatGPT signed in" : "Codex sign-in needed");
            }
            else if (provLow.StartsWith("claude:"))
            {
                provStatus = claudeReady ? "ok" : "warn";
                provDetail = provSpec + " \u00B7 " + (claudeReady ? "Claude Code CLI ready" : "Claude CLI not detected");
            }
            else if (provLow.StartsWith("ollama:"))
            {
                provStatus = ollamaReady ? "ok" : "warn";
                provDetail = provSpec + " \u00B7 " + (ollamaReady ? "Local Ollama ready" : "Ollama not detected");
            }
            else if (provLow.StartsWith("fake:"))
            {
                provStatus = "warn";
                provDetail = provSpec + " \u00B7 Demo mode (connect Codex or add an API key in Models)";
            }
            else
            {
                string keyName = ResolveProviderKeyEnv(provLow);
                bool hasKey = HasNonEmptyKey(keyName);
                provStatus = hasKey ? "ok" : "issue";
                provDetail = provSpec + " \u00B7 " + (hasKey ? (keyName + " configured (DPAPI)") : (keyName + " missing"));
            }
            _cards[1].SetState(provStatus, provDetail);

            // 3. Microphone & Local Whisper STT
            string[] mics = VoiceEngine.ListMicrophones();
            int micCount = mics != null ? mics.Length : 0;
            string primaryMic = micCount > 0 ? mics[0] : "No microphone detected";
            if (primaryMic.Length > 32) primaryMic = primaryMic.Substring(0, 31) + "\u2026";

            Dictionary<string, object> whisperMap = ReadDict(doc, "whisper");
            bool? whisperInstalled = ReadNullableBool(whisperMap, "installed");
            string sttModel = ReadString(whisperMap, "model");
            if (string.IsNullOrWhiteSpace(sttModel))
            {
                sttModel = string.IsNullOrWhiteSpace(_settings.BrainSttSpec) ? "whisper:base.en" : _settings.BrainSttSpec.Trim();
            }
            bool wantsWhisper = sttModel.ToLowerInvariant().StartsWith("whisper:");

            string micStatus;
            string micDetail;
            if (micCount == 0)
            {
                micStatus = "issue";
                micDetail = "0 microphones detected \u00B7 STT: " + sttModel;
            }
            else if (wantsWhisper && whisperInstalled.HasValue && !whisperInstalled.Value)
            {
                micStatus = "warn";
                micDetail = micCount + " mic (" + primaryMic + ") \u00B7 " + sttModel + " not installed";
            }
            else
            {
                micStatus = "ok";
                string wNote = wantsWhisper
                    ? (whisperInstalled.HasValue && whisperInstalled.Value ? (sttModel + " installed") : sttModel)
                    : ("Cloud STT: " + sttModel);
                micDetail = micCount + (micCount == 1 ? " mic" : " mics") + " (" + primaryMic + ") \u00B7 " + wNote;
            }
            _cards[2].SetState(micStatus, micDetail);

            // 4. Natural Voice Output (TTS)
            Dictionary<string, object> ttsMap = ReadDict(doc, "neural_tts");
            bool? edgeOk = ReadNullableBool(ttsMap, "edge_tts");
            bool? kokoroOk = ReadNullableBool(ttsMap, "kokoro_offline");
            string eng = string.IsNullOrWhiteSpace(_settings.VoiceEngine) ? "neural" : _settings.VoiceEngine.Trim().ToLowerInvariant();
            int vpCount = VoiceEngine.BuiltInVoicePackCount;
            string kokoroTag = (kokoroOk.HasValue && kokoroOk.Value) ? "Kokoro offline ready" : "Kokoro offline optional";

            string ttsStatus = "ok";
            string ttsDetail;
            if (!_settings.TtsEnabled)
            {
                ttsStatus = "warn";
                ttsDetail = "Voice output muted \u00B7 Voice Pack (" + vpCount + " clips) \u00B7 " + kokoroTag;
            }
            else if (eng == "elevenlabs")
            {
                bool hasEl = HasNonEmptyKey("ELEVENLABS_API_KEY");
                ttsStatus = hasEl ? "ok" : "warn";
                ttsDetail = (hasEl ? "ElevenLabs Flash v2.5 ready" : "ElevenLabs API key missing") +
                    " \u00B7 Voice Pack (" + vpCount + " clips) \u00B7 " + kokoroTag;
            }
            else if (eng == "openai")
            {
                bool hasOa = HasNonEmptyKey("OPENAI_API_KEY");
                ttsStatus = hasOa ? "ok" : "warn";
                ttsDetail = (hasOa ? "OpenAI Neural TTS ready" : "OpenAI API key missing") +
                    " \u00B7 Voice Pack (" + vpCount + " clips)";
            }
            else if (eng == "windows")
            {
                ttsStatus = "ok";
                ttsDetail = "Windows Local SAPI \u00B7 Voice Pack (" + vpCount + " clips) \u00B7 " + kokoroTag;
            }
            else
            {
                bool neuralReady = !edgeOk.HasValue || edgeOk.Value || (kokoroOk.HasValue && kokoroOk.Value);
                ttsStatus = neuralReady ? "ok" : "warn";
                string engineNote = (edgeOk.HasValue && !edgeOk.Value)
                    ? ((kokoroOk.HasValue && kokoroOk.Value) ? "Updraft Neural (Kokoro offline)" : "Updraft Neural (edge-tts unavailable)")
                    : "Updraft Neural Free";
                ttsDetail = engineNote + " \u00B7 Voice Pack (" + vpCount + " clips) \u00B7 " + kokoroTag;
            }
            _cards[3].SetState(ttsStatus, ttsDetail);

            // 5. Multi-Monitor & Display Visibility
            var displays = Win32.ListDisplays();
            int monCount = displays != null ? displays.Count : 0;
            bool remoteActive = Win32.IsRemoteDesktopOrScreenCastActive();
            string visText = remoteActive
                ? "Remote desktop auto-visible"
                : (_settings.LetModelSeeFreefall ? "Visible to capture (WDA_NONE)" : "Auto-visible on remote desktop");
            string monStatus = monCount > 0 ? "ok" : "issue";
            string monDetail = monCount + (monCount == 1 ? " monitor" : " monitors") + " \u00B7 " + visText + " \u00B7 Taskbar-safe";
            _cards[4].SetState(monStatus, monDetail);

            // 6. MCP App Links
            Dictionary<string, object> mcpMap = ReadDict(doc, "mcp_links");
            bool codexLinked = ReadNullableBool(mcpMap, "codex") ?? ReadFallbackLink("codex");
            bool agyLinked = ReadNullableBool(mcpMap, "antigravity") ?? ReadFallbackLink("antigravity");
            bool claudeLinked = ReadNullableBool(mcpMap, "claude") ?? ReadFallbackLink("claude");

            var linkedNames = new List<string>();
            if (codexLinked) linkedNames.Add("Codex");
            if (agyLinked) linkedNames.Add("Antigravity");
            if (claudeLinked) linkedNames.Add("Claude");

            string mcpStatus = linkedNames.Count > 0 ? "ok" : "warn";
            string mcpDetail = linkedNames.Count > 0
                ? ("Linked: " + string.Join(", ", linkedNames.ToArray()) +
                   " (Codex: " + (codexLinked ? "Yes" : "No") +
                   ", Antigravity: " + (agyLinked ? "Yes" : "No") +
                   ", Claude: " + (claudeLinked ? "Yes" : "No") + ")")
                : "No MCP apps linked yet (Codex: No, Antigravity: No, Claude: No)";
            _cards[5].SetState(mcpStatus, mcpDetail);

            UpdateSummaryHeader();
        }

        private void UpdateSummaryHeader()
        {
            int ok = 0;
            int warn = 0;
            int issue = 0;
            for (int i = 0; i < _cards.Length; i++)
            {
                string st = _cards[i].Status;
                if (st == "ok") ok++;
                else if (st == "warn") warn++;
                else if (st == "issue") issue++;
            }

            if (issue == 0 && warn == 0 && ok == _cards.Length)
            {
                _summaryLabel.Text = "All " + ok + " checks healthy";
                _summaryLabel.ForeColor = FreefallTheme.Landed;
            }
            else if (issue > 0)
            {
                _summaryLabel.Text = ok + " OK \u00B7 " + warn + " Warn \u00B7 " + issue + (issue == 1 ? " Issue" : " Issues");
                _summaryLabel.ForeColor = FreefallTheme.Cutaway;
            }
            else
            {
                _summaryLabel.Text = ok + " OK \u00B7 " + warn + (warn == 1 ? " Warning" : " Warnings");
                _summaryLabel.ForeColor = FreefallTheme.IsLight ? FreefallTheme.HoldDeep : FreefallTheme.Hold;
            }
        }

        public string BuildDiagnosticReport()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Updraft for Windows Diagnostic Report (v" + AppUpdater.CurrentVersion + ")");
            sb.AppendLine("Timestamp (UTC): " + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            sb.AppendLine("OS: " + Environment.OSVersion.VersionString);
            sb.AppendLine("Summary: " + (_summaryLabel != null ? _summaryLabel.Text : ""));
            sb.AppendLine("------------------------------------------------------------");
            for (int i = 0; i < _cards.Length; i++)
            {
                string tag = (_cards[i].Status ?? "checking").ToUpperInvariant();
                sb.AppendLine("[" + tag + "] " + _cards[i].Title);
                sb.AppendLine("  " + _cards[i].Detail);
            }

            var secrets = new List<string>();
            if (_keys != null)
            {
                foreach (var kv in _keys)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value)) secrets.Add(kv.Value.Trim());
                }
            }
            return BrainHost.RedactSecrets(sb.ToString(), secrets);
        }

        private void CopyReportToClipboard()
        {
            try
            {
                string report = BuildDiagnosticReport();
                Clipboard.SetText(report);
                _copyBtn.Text = "Copied!";
                _copyBtn.TextColor = FreefallTheme.Landed;
                _copyBtn.BorderColor = FreefallTheme.Landed;
                _copyFlashTimer.Stop();
                _copyFlashTimer.Start();
            }
            catch { }
        }

        internal bool VerifyLayout(out string detail)
        {
            if (ClientSize.Width != DialogWidth || ClientSize.Height != DialogHeight || FormBorderStyle != FormBorderStyle.None)
            {
                detail = "DoctorDialog size or border invalid (" + ClientSize.Width + "x" + ClientSize.Height + ")";
                return false;
            }
            if (_bodyPanel == null || _bodyPanel.AutoScroll)
            {
                detail = "DoctorDialog body panel missing or unexpectedly enables AutoScroll";
                return false;
            }
            Screen scr = Screen.FromControl(this);
            Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
            if (Left < work.Left || Top < work.Top || Right > work.Right || Bottom > work.Bottom)
            {
                detail = "DoctorDialog outside WorkingArea (bounds=" + Bounds + ", work=" + work + ")";
                return false;
            }
            for (int i = 0; i < _cards.Length; i++)
            {
                DoctorCheckCard c = _cards[i];
                if (c == null || c.Left < 0 || c.Right > _bodyPanel.Width || c.Top < 0 || c.Bottom > _bodyPanel.Height)
                {
                    detail = "DoctorDialog card #" + i + " clipped or overflowing body panel";
                    return false;
                }
                if (i > 0 && c.Top < _cards[i - 1].Bottom)
                {
                    detail = "DoctorDialog card #" + i + " overlaps previous card";
                    return false;
                }
            }
            if (_rerunBtn == null || _copyBtn == null || _closeBtn == null ||
                _rerunBtn.Right >= _copyBtn.Left || _copyBtn.Right >= _closeBtn.Left ||
                _closeBtn.Right > DialogWidth - 8)
            {
                detail = "DoctorDialog footer buttons overlap or clip";
                return false;
            }
            detail = "DoctorDialog OK (" + DialogWidth + "x" + DialogHeight + ", 6 cards, zero clipping)";
            return true;
        }

        private bool ReadFallbackLink(string key)
        {
            bool v;
            return _fallbackLinks != null && _fallbackLinks.TryGetValue(key, out v) && v;
        }

        private bool HasNonEmptyKey(string envName)
        {
            if (string.IsNullOrWhiteSpace(envName)) return false;
            string v;
            if (_keys != null && _keys.TryGetValue(envName, out v) && !string.IsNullOrWhiteSpace(v))
            {
                return true;
            }
            string env = Environment.GetEnvironmentVariable(envName);
            return !string.IsNullOrWhiteSpace(env);
        }

        private static string ResolveProviderKeyEnv(string provLow)
        {
            if (provLow.StartsWith("openrouter:")) return "OPENROUTER_API_KEY";
            if (provLow.StartsWith("anthropic:")) return "ANTHROPIC_API_KEY";
            if (provLow.StartsWith("google:") || provLow.StartsWith("gemini:")) return "GEMINI_API_KEY";
            if (provLow.StartsWith("groq:")) return "GROQ_API_KEY";
            return "OPENAI_API_KEY";
        }

        private static Dictionary<string, object> ReadDict(Dictionary<string, object> parent, string key)
        {
            object v;
            if (parent != null && parent.TryGetValue(key, out v))
            {
                return v as Dictionary<string, object>;
            }
            return null;
        }

        private static string ReadString(Dictionary<string, object> parent, string key)
        {
            object v;
            if (parent != null && parent.TryGetValue(key, out v) && v != null)
            {
                return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
            return "";
        }

        private static bool? ReadNullableBool(Dictionary<string, object> parent, string key)
        {
            object v;
            if (parent != null && parent.TryGetValue(key, out v) && v is bool)
            {
                return (bool)v;
            }
            return null;
        }

        private sealed class DoctorCheckCard : Control
        {
            private readonly string _title;
            private readonly FreefallButton _actionBtn;
            private string _status = "checking";
            private string _detail = "Checking...";

            public string Title { get { return _title; } }
            public string Status { get { return _status; } }
            public string Detail { get { return _detail; } }

            public event Action ActionClicked;

            public DoctorCheckCard(string title, string actionLinkText)
            {
                _title = title ?? "";
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.ResizeRedraw,
                    true
                );
                TabStop = false;
                BackColor = FreefallTheme.SurfaceSunken;

                if (!string.IsNullOrWhiteSpace(actionLinkText))
                {
                    int linkW = actionLinkText.Length > 12 ? 84 : 76;
                    _actionBtn = new FreefallButton
                    {
                        Text = actionLinkText,
                        IsLinkStyle = true,
                        BackColor = FreefallTheme.SurfaceSunken,
                        TextAlignment = ContentAlignment.MiddleRight,
                        Size = new Size(linkW, 20),
                        Location = new Point(Width - linkW - 10, 7),
                        Anchor = AnchorStyles.Top | AnchorStyles.Right,
                        TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi,
                        Font = new Font("Segoe UI Semibold", 7.9f)
                    };
                    _actionBtn.Click += delegate
                    {
                        var ev = ActionClicked;
                        if (ev != null) ev();
                    };
                    Controls.Add(_actionBtn);
                }
            }

            public void SetState(string status, string detail)
            {
                _status = string.IsNullOrWhiteSpace(status) ? "checking" : status.Trim().ToLowerInvariant();
                _detail = detail ?? "";
                Invalidate();
            }

            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                if (_actionBtn != null)
                {
                    _actionBtn.Location = new Point(Width - _actionBtn.Width - 10, 7);
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                using (var bg = new SolidBrush(FreefallTheme.Surface))
                {
                    g.FillRectangle(bg, ClientRectangle);
                }

                RectangleF rect = new RectangleF(0.6f, 0.6f, Width - 1.4f, Height - 1.4f);
                using (var path = FreefallGfx.RoundedRect(rect, 9f))
                using (var fill = new SolidBrush(FreefallTheme.SurfaceSunken))
                using (var pen = new Pen(FreefallTheme.Hairline, 1f))
                {
                    g.FillPath(fill, path);
                    g.DrawPath(pen, path);
                }

                // Status pill
                Color pillFill;
                Color pillText;
                string pillLabel;
                if (_status == "ok")
                {
                    pillFill = FreefallTheme.LandedSoft;
                    pillText = FreefallTheme.Landed;
                    pillLabel = "OK";
                }
                else if (_status == "warn")
                {
                    pillFill = FreefallTheme.HoldSoft;
                    pillText = FreefallTheme.IsLight ? FreefallTheme.HoldDeep : FreefallTheme.Hold;
                    pillLabel = "Warn";
                }
                else if (_status == "issue")
                {
                    pillFill = FreefallTheme.CutawaySoft;
                    pillText = FreefallTheme.Cutaway;
                    pillLabel = "Issue";
                }
                else
                {
                    pillFill = FreefallTheme.SkySoft;
                    pillText = FreefallTheme.Sky;
                    pillLabel = "...";
                }

                RectangleF pillR = new RectangleF(12f, 8f, 48f, 18f);
                using (var pp = FreefallGfx.RoundedRect(pillR, 9f))
                using (var pbr = new SolidBrush(pillFill))
                {
                    g.FillPath(pbr, pp);
                }
                using (var pf = new Font("Segoe UI Semibold", 7.3f))
                using (var ptb = new SolidBrush(pillText))
                using (var psf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                {
                    g.DrawString(pillLabel, pf, ptb, pillR, psf);
                }

                // Title
                float titleRight = _actionBtn != null ? (_actionBtn.Left - 8f) : (Width - 12f);
                float titleW = Math.Max(60f, titleRight - 68f);
                using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    sf.HotkeyPrefix = HotkeyPrefix.None;
                    sf.Trimming = StringTrimming.EllipsisCharacter;
                    sf.Alignment = StringAlignment.Near;
                    sf.LineAlignment = StringAlignment.Center;

                    using (var tf = new Font("Segoe UI Semibold", 8.8f))
                    using (var tbr = new SolidBrush(FreefallTheme.Ink))
                    {
                        g.DrawString(_title, tf, tbr, new RectangleF(68f, 7f, titleW, 20f), sf);
                    }

                    using (var df = new Font("Segoe UI", 8.0f))
                    using (var dbr = new SolidBrush(FreefallTheme.Ink2))
                    {
                        g.DrawString(_detail, df, dbr, new RectangleF(12f, 30f, Width - 24f, 18f), sf);
                    }
                }
            }
        }
    }

    // =========================================================================
    // 9. RoutineManagerDialog & SaveRoutineNameDialog — Teach-a-Routine UI
    // =========================================================================
    public sealed class RoutineManagerDialog : Form
    {
        private const int DialogWidth = 520;
        private const int DialogHeight = 420;

        private readonly bool _persistChanges;
        private readonly List<SavedRoutine> _routines;
        private readonly Icon _windowIcon;
        private readonly Label _subtitleLabel;
        private readonly RoutineListPanel _listPanel;
        private readonly FreefallButton _recordNewBtn;
        private readonly FreefallButton _runNowBtn;
        private readonly FreefallButton _deleteBtn;
        private readonly FreefallButton _closeBtn;

        public event Action RecordNewRequested;
        public event Action<SavedRoutine> RunRoutineRequested;

        public int RoutineCount { get { return _routines.Count; } }

        public RoutineManagerDialog(IList<SavedRoutine> overrideRoutines = null)
        {
            _persistChanges = (overrideRoutines == null);
            _routines = overrideRoutines != null
                ? new List<SavedRoutine>(overrideRoutines)
                : RoutineStore.Load();

            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.Manual;
            Text = "Teach-a-Routine \u00B7 Saved Routines";
            ClientSize = new Size(DialogWidth, DialogHeight);
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);

            _windowIcon = DropIconFactory.CreateIcon(false);
            Icon = _windowIcon;

            const int titleBarH = 36;
            const int footerH = 52;
            int bodyH = DialogHeight - titleBarH - footerH;

            var titleBar = DialogChromeHelper.BuildFramelessTitleBar(
                this,
                "Teach-a-Routine \u00B7 Saved Routines",
                DialogWidth,
                delegate { Close(); }
            );
            Controls.Add(titleBar);

            var body = new Panel
            {
                Location = new Point(0, titleBarH),
                Size = new Size(DialogWidth, bodyH),
                BackColor = FreefallTheme.Surface
            };
            Controls.Add(body);

            _subtitleLabel = new Label
            {
                Text = "Replay recorded clicks & keys in < 1 s with zero AI calls (say \"run routine <name>\" or press Esc \u00D7 2 to stop).",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI", 8.1f),
                AutoSize = false,
                UseMnemonic = false,
                Location = new Point(16, 10),
                Size = new Size(DialogWidth - 32, 32)
            };
            body.Controls.Add(_subtitleLabel);

            var listCard = new RoundedPanel
            {
                Location = new Point(14, 46),
                Size = new Size(DialogWidth - 28, bodyH - 56),
                CornerRadius = 10,
                FillColor = FreefallTheme.SurfaceSunken,
                BorderColor = FreefallTheme.Hairline
            };
            body.Controls.Add(listCard);

            _listPanel = new RoutineListPanel
            {
                Location = new Point(4, 4),
                Size = new Size(listCard.Width - 8, listCard.Height - 8),
                BackColor = FreefallTheme.SurfaceSunken
            };
            _listPanel.SelectionChanged += delegate { UpdateActionButtons(); };
            _listPanel.RoutineDoubleClicked += r => { TriggerRunRoutine(r); };
            listCard.Controls.Add(_listPanel);

            var footSep = new Panel
            {
                Location = new Point(0, DialogHeight - footerH),
                Size = new Size(DialogWidth, 1),
                BackColor = FreefallTheme.Hairline
            };
            Controls.Add(footSep);

            var footBar = new Panel
            {
                Location = new Point(0, DialogHeight - footerH + 1),
                Size = new Size(DialogWidth, footerH - 1),
                BackColor = FreefallTheme.SurfaceSunken
            };
            footBar.MouseDown += (s, e) => DialogChromeHelper.BeginWindowDrag(this, e);
            Controls.Add(footBar);

            _recordNewBtn = new FreefallButton
            {
                Text = "Record New",
                Icon = FreefallIconGlyph.Play,
                IconSize = 10,
                Location = new Point(14, 11),
                Size = new Size(116, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.3f)
            };
            _recordNewBtn.Click += delegate
            {
                var ev = RecordNewRequested;
                if (ev != null) ev();
                Close();
            };
            footBar.Controls.Add(_recordNewBtn);

            _runNowBtn = new FreefallButton
            {
                Text = "Run Now",
                Icon = FreefallIconGlyph.Bolt,
                IconSize = 11,
                Location = new Point(138, 11),
                Size = new Size(96, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.3f),
                Enabled = false
            };
            _runNowBtn.Click += delegate { TriggerRunRoutine(_listPanel.SelectedRoutine); };
            footBar.Controls.Add(_runNowBtn);

            _deleteBtn = new FreefallButton
            {
                Text = "Delete",
                Icon = FreefallIconGlyph.Trash,
                IconSize = 11,
                Location = new Point(242, 11),
                Size = new Size(86, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.CutawaySoft,
                TextColor = FreefallTheme.Cutaway,
                BorderColor = Color.FromArgb(110, FreefallTheme.Cutaway),
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.3f),
                Enabled = false
            };
            _deleteBtn.Click += delegate { DeleteSelectedRoutine(); };
            footBar.Controls.Add(_deleteBtn);

            _closeBtn = new FreefallButton
            {
                Text = "Close",
                Location = new Point(DialogWidth - 14 - 80, 11),
                Size = new Size(80, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.3f)
            };
            _closeBtn.Click += delegate { Close(); };
            footBar.Controls.Add(_closeBtn);

            CancelButton = _closeBtn;

            _listPanel.SetRoutines(_routines);
            UpdateActionButtons();
            PositionInWorkingArea();
        }

        private void TriggerRunRoutine(SavedRoutine routine)
        {
            if (routine == null) return;
            var ev = RunRoutineRequested;
            if (ev != null) ev(routine);
            Close();
        }

        private void DeleteSelectedRoutine()
        {
            SavedRoutine sel = _listPanel.SelectedRoutine;
            if (sel == null) return;
            if (_persistChanges)
            {
                RoutineStore.Delete(sel.Id);
            }
            for (int i = _routines.Count - 1; i >= 0; i--)
            {
                if (_routines[i] != null && string.Equals(_routines[i].Id, sel.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _routines.RemoveAt(i);
                }
            }
            _listPanel.SetRoutines(_routines);
            UpdateActionButtons();
        }

        private void UpdateActionButtons()
        {
            bool hasSel = _listPanel != null && _listPanel.SelectedRoutine != null;
            if (_runNowBtn != null) _runNowBtn.Enabled = hasSel;
            if (_deleteBtn != null) _deleteBtn.Enabled = hasSel;
        }

        private void PositionInWorkingArea()
        {
            Screen scr = Screen.FromPoint(Cursor.Position);
            Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
            int x = work.Left + (work.Width - DialogWidth) / 2;
            int y = work.Top + (work.Height - DialogHeight) / 2;
            x = Math.Max(work.Left + 8, Math.Min(work.Right - DialogWidth - 8, x));
            y = Math.Max(work.Top + 8, Math.Min(work.Bottom - DialogHeight - 8, y));
            Location = new Point(x, y);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        internal bool VerifyLayout(out string detail)
        {
            if (FormBorderStyle != FormBorderStyle.None || ClientSize.Width != DialogWidth || ClientSize.Height != DialogHeight)
            {
                detail = "RoutineManagerDialog border or size invalid";
                return false;
            }
            if (_recordNewBtn == null || _runNowBtn == null || _deleteBtn == null || _closeBtn == null)
            {
                detail = "RoutineManagerDialog action buttons missing";
                return false;
            }
            if (_recordNewBtn.Right >= _runNowBtn.Left || _runNowBtn.Right >= _deleteBtn.Left || _deleteBtn.Right >= _closeBtn.Left)
            {
                detail = "RoutineManagerDialog footer buttons overlap";
                return false;
            }
            detail = "RoutineManagerDialog OK (" + _routines.Count + " routines)";
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _windowIcon != null)
            {
                try { _windowIcon.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }

        private sealed class RoutineListPanel : Control
        {
            private const int RowH = 48;
            private List<SavedRoutine> _items = new List<SavedRoutine>();
            private int _selectedIndex = -1;
            private int _hoverIndex = -1;
            private int _scrollOffset = 0;

            public event Action SelectionChanged;
            public event Action<SavedRoutine> RoutineDoubleClicked;

            public SavedRoutine SelectedRoutine
            {
                get
                {
                    if (_selectedIndex >= 0 && _selectedIndex < _items.Count) return _items[_selectedIndex];
                    return null;
                }
            }

            public RoutineListPanel()
            {
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.ResizeRedraw,
                    true);
                Cursor = Cursors.Hand;
            }

            public void SetRoutines(List<SavedRoutine> items)
            {
                _items = items != null ? new List<SavedRoutine>(items) : new List<SavedRoutine>();
                _selectedIndex = _items.Count > 0 ? 0 : -1;
                _hoverIndex = -1;
                _scrollOffset = 0;
                Invalidate();
                var ev = SelectionChanged;
                if (ev != null) ev();
            }

            protected override void OnMouseWheel(MouseEventArgs e)
            {
                base.OnMouseWheel(e);
                int maxScroll = Math.Max(0, _items.Count * RowH - Height);
                _scrollOffset = Math.Max(0, Math.Min(maxScroll, _scrollOffset + (e.Delta > 0 ? -RowH : RowH)));
                Invalidate();
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int idx = (e.Y + _scrollOffset) / RowH;
                if (idx < 0 || idx >= _items.Count) idx = -1;
                if (idx != _hoverIndex)
                {
                    _hoverIndex = idx;
                    Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
                    Invalidate();
                }
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                if (_hoverIndex != -1) { _hoverIndex = -1; Invalidate(); }
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;
                int idx = (e.Y + _scrollOffset) / RowH;
                if (idx >= 0 && idx < _items.Count)
                {
                    _selectedIndex = idx;
                    Invalidate();
                    var ev = SelectionChanged;
                    if (ev != null) ev();
                }
            }

            protected override void OnMouseDoubleClick(MouseEventArgs e)
            {
                base.OnMouseDoubleClick(e);
                if (e.Button != MouseButtons.Left) return;
                int idx = (e.Y + _scrollOffset) / RowH;
                if (idx >= 0 && idx < _items.Count)
                {
                    _selectedIndex = idx;
                    var ev = RoutineDoubleClicked;
                    if (ev != null) ev(_items[idx]);
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.Clear(FreefallTheme.SurfaceSunken);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                if (_items.Count == 0)
                {
                    using (var f = new Font("Segoe UI", 8.8f))
                    using (var br = new SolidBrush(FreefallTheme.Ink3))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                    {
                        g.DrawString("No routines saved yet.\nClick \"Record New\" to teach Updraft a repeatable sequence.", f, br, new RectangleF(16f, 0f, Width - 32f, Height), sf);
                    }
                    return;
                }

                bool hasScroll = (_items.Count * RowH) > Height;
                int contentRight = hasScroll ? (Width - 10) : (Width - 4);

                using (var titleFont = new Font("Segoe UI Semibold", 8.9f))
                using (var subFont = new Font("Segoe UI", 7.8f))
                using (var badgeFont = new Font("Segoe UI Semibold", 7.2f))
                using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    sf.HotkeyPrefix = HotkeyPrefix.None;
                    sf.Trimming = StringTrimming.EllipsisCharacter;

                    for (int i = 0; i < _items.Count; i++)
                    {
                        SavedRoutine r = _items[i];
                        if (r == null) continue;
                        int ry = i * RowH - _scrollOffset;
                        if (ry + RowH < 0 || ry > Height) continue;

                        bool sel = (i == _selectedIndex);
                        bool hov = (i == _hoverIndex);
                        RectangleF rect = new RectangleF(3f, ry + 2f, contentRight - 4f, RowH - 4f);
                        if (sel || hov)
                        {
                            Color bg = sel ? FreefallTheme.SurfaceElevated : Color.FromArgb(140, FreefallTheme.SurfaceElevated);
                            using (var rp = FreefallGfx.RoundedRect(rect, 8f))
                            {
                                using (var br = new SolidBrush(bg)) g.FillPath(br, rp);
                                if (sel)
                                {
                                    using (var pen = new Pen(FreefallTheme.Canopy, 1.1f)) g.DrawPath(pen, rp);
                                }
                            }
                        }

                        int stepCnt = r.Steps != null ? r.Steps.Count : 0;
                        string stepBadge = stepCnt.ToString(CultureInfo.InvariantCulture) + (stepCnt == 1 ? " step" : " steps");
                        float stepBadgeW = 58f;
                        RectangleF stepR = new RectangleF(rect.Right - stepBadgeW - 10f, rect.Y + (rect.Height - 19f) * 0.5f, stepBadgeW, 19f);
                        using (var bp = FreefallGfx.RoundedRect(stepR, 9.5f))
                        using (var bbr = new SolidBrush(FreefallTheme.CanopySoft))
                        {
                            g.FillPath(bbr, bp);
                        }
                        using (var bf = new SolidBrush(FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi))
                        using (var bsf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                        {
                            g.DrawString(stepBadge, badgeFont, bf, stepR, bsf);
                        }

                        float textRight = stepR.Left - 8f;
                        if (!string.IsNullOrWhiteSpace(r.AppHint))
                        {
                            string appLbl = r.AppHint.Trim();
                            SizeF appSz = g.MeasureString(appLbl, badgeFont, 110, sf);
                            float appW = Math.Max(44f, Math.Min(110f, appSz.Width + 12f));
                            RectangleF appR = new RectangleF(textRight - appW, rect.Y + (rect.Height - 19f) * 0.5f, appW, 19f);
                            using (var ap = FreefallGfx.RoundedRect(appR, 9.5f))
                            using (var abr = new SolidBrush(FreefallTheme.SkySoft))
                            {
                                g.FillPath(abr, ap);
                            }
                            using (var af = new SolidBrush(FreefallTheme.IsLight ? FreefallTheme.SkyDark : FreefallTheme.Sky))
                            using (var asf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                            {
                                g.DrawString(appLbl, badgeFont, af, appR, asf);
                            }
                            textRight = appR.Left - 8f;
                        }

                        float textW = Math.Max(60f, textRight - (rect.X + 12f));
                        string name = string.IsNullOrWhiteSpace(r.Name) ? "Untitled Routine" : r.Name.Trim();
                        using (var tbr = new SolidBrush(FreefallTheme.Ink))
                        {
                            g.DrawString(name, titleFont, tbr, new RectangleF(rect.X + 12f, rect.Y + 6f, textW, 18f), sf);
                        }

                        string sub = "Say \"run routine " + name + "\"";
                        using (var sbr = new SolidBrush(FreefallTheme.Ink3))
                        {
                            g.DrawString(sub, subFont, sbr, new RectangleF(rect.X + 12f, rect.Y + 24f, textW, 15f), sf);
                        }
                    }
                }
            }
        }
    }

    public sealed class SaveRoutineNameDialog : Form
    {
        private readonly DarkTextField _nameField;
        private readonly Icon _windowIcon;

        public string RoutineName { get; private set; }

        public SaveRoutineNameDialog(int stepCount, string appHint)
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            KeyPreview = true;
            StartPosition = FormStartPosition.CenterScreen;
            Text = "Save Routine";
            ClientSize = new Size(388, 174);
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);

            _windowIcon = DropIconFactory.CreateIcon(false);
            Icon = _windowIcon;

            var titleBar = DialogChromeHelper.BuildFramelessTitleBar(this, "Save Recorded Routine", ClientSize.Width, delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            });
            Controls.Add(titleBar);

            string appPart = string.IsNullOrWhiteSpace(appHint) ? "" : (" \u00B7 " + appHint.Trim());
            Controls.Add(new Label
            {
                Text = "Recorded " + stepCount.ToString(CultureInfo.InvariantCulture) + (stepCount == 1 ? " step" : " steps") + appPart + ". Give this routine a voice-friendly name:",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI", 8.3f),
                AutoSize = false,
                UseMnemonic = false,
                Location = new Point(16, 48),
                Size = new Size(ClientSize.Width - 32, 30)
            });

            _nameField = new DarkTextField
            {
                Location = new Point(16, 84),
                Size = new Size(ClientSize.Width - 32, 28),
                PlaceholderText = "e.g. Export YouTube clip, Morning tabs...",
                Font = new Font("Segoe UI", 8.8f)
            };
            Controls.Add(_nameField);

            var saveBtn = new FreefallButton
            {
                Text = "Save Routine",
                Location = new Point(ClientSize.Width - 16 - 108 - 8 - 76, 128),
                Size = new Size(108, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 8.4f)
            };
            saveBtn.Click += delegate { Commit(); };
            Controls.Add(saveBtn);

            var cancelBtn = new FreefallButton
            {
                Text = "Discard",
                Location = new Point(ClientSize.Width - 16 - 76, 128),
                Size = new Size(76, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink2,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 8.3f)
            };
            cancelBtn.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            Controls.Add(cancelBtn);

            AcceptButton = saveBtn;
            CancelButton = cancelBtn;

            Shown += delegate
            {
                try
                {
                    Activate();
                    _nameField.FocusInput();
                }
                catch { }
            };
        }

        private void Commit()
        {
            string val = (_nameField.Text ?? "").Trim();
            if (string.IsNullOrEmpty(val)) val = "My Routine";
            RoutineName = val;
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Win32.SetCaptureVisibility(Handle, true);
            FreefallGfx.ApplyFormBackdrop(this, FreefallTheme.AcrylicEnabled, FreefallTheme.Hairline, 0.97);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!DialogChromeHelper.IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _windowIcon != null)
            {
                try { _windowIcon.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }

    // 14. CodePatchDiffDialog — visual green/red unified diff preview before applying file-level code fixes
    public sealed class CodePatchDiffDialog : Form
    {
        public event Action<bool> Decided;
        private readonly DateTime _shownUtc = DateTime.UtcNow;
        private bool _decided;

        public double ElapsedWaitSeconds
        {
            get { return Math.Max(0.0, (DateTime.UtcNow - _shownUtc).TotalSeconds); }
        }

        public CodePatchDiffDialog(ConfirmPromptEvent req)
        {
            string raw = (req != null ? req.Summary : "") ?? "";
            string headerLine = "Apply Code Fix";
            string diffBody = raw;
            if (raw.StartsWith("PATCH_DIFF:", StringComparison.Ordinal))
            {
                int nl = raw.IndexOf('\n');
                if (nl > 0)
                {
                    headerLine = "Apply Code Fix \u2014 " + raw.Substring("PATCH_DIFF:".Length, nl - "PATCH_DIFF:".Length).Trim();
                    diffBody = raw.Substring(nl + 1);
                }
                else
                {
                    headerLine = "Apply Code Fix \u2014 " + raw.Substring("PATCH_DIFF:".Length).Trim();
                    diffBody = "";
                }
            }

            Text = headerLine;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(700, 480);
            BackColor = Color.FromArgb(18, 22, 30);
            ForeColor = Color.FromArgb(232, 238, 246);
            Font = new Font("Segoe UI", 9.5f);

            var titleLbl = new Label
            {
                Text = headerLine,
                Font = new Font("Segoe UI Semibold", 11.5f),
                ForeColor = Color.FromArgb(94, 212, 255),
                AutoSize = false,
                Bounds = new Rectangle(16, 14, 650, 26)
            };
            var subLbl = new Label
            {
                Text = "Review the exact unified diff below. A timestamped backup is saved automatically before patching.",
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = Color.FromArgb(164, 176, 194),
                AutoSize = false,
                Bounds = new Rectangle(16, 40, 650, 20)
            };

            var rtb = new RichTextBox
            {
                ReadOnly = true,
                BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(12, 16, 22),
                ForeColor = Color.FromArgb(220, 228, 240),
                Font = new Font("Consolas", 9.5f),
                WordWrap = false,
                ScrollBars = RichTextBoxScrollBars.Both,
                Bounds = new Rectangle(16, 68, 652, 316)
            };
            PopulateDiffColors(rtb, diffBody);

            var cancelBtn = new Button
            {
                Text = "Cancel",
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(38, 46, 58),
                ForeColor = Color.FromArgb(226, 232, 240),
                Bounds = new Rectangle(466, 396, 94, 34),
                Cursor = Cursors.Hand
            };
            cancelBtn.FlatAppearance.BorderColor = Color.FromArgb(72, 84, 102);
            cancelBtn.Click += delegate { Finish(false); };

            var applyBtn = new Button
            {
                Text = "Apply Fix",
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(28, 128, 72),
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 9.5f),
                Bounds = new Rectangle(570, 396, 98, 34),
                Cursor = Cursors.Hand
            };
            applyBtn.FlatAppearance.BorderColor = Color.FromArgb(46, 168, 98);
            applyBtn.Click += delegate { Finish(true); };

            Controls.Add(titleLbl);
            Controls.Add(subLbl);
            Controls.Add(rtb);
            Controls.Add(cancelBtn);
            Controls.Add(applyBtn);

            AcceptButton = applyBtn;
            CancelButton = cancelBtn;
            FormClosing += delegate { if (!_decided) Finish(false); };
        }

        private static void PopulateDiffColors(RichTextBox rtb, string diff)
        {
            if (rtb == null || string.IsNullOrEmpty(diff)) return;
            string[] lines = diff.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i];
                Color fg = Color.FromArgb(215, 224, 236);
                if (ln.StartsWith("+++", StringComparison.Ordinal) || ln.StartsWith("---", StringComparison.Ordinal))
                    fg = Color.FromArgb(148, 163, 184);
                else if (ln.StartsWith("@@", StringComparison.Ordinal))
                    fg = Color.FromArgb(94, 212, 255);
                else if (ln.StartsWith("+", StringComparison.Ordinal))
                    fg = Color.FromArgb(110, 231, 155);
                else if (ln.StartsWith("-", StringComparison.Ordinal))
                    fg = Color.FromArgb(252, 134, 134);

                rtb.SelectionStart = rtb.TextLength;
                rtb.SelectionLength = 0;
                rtb.SelectionColor = fg;
                rtb.AppendText(ln + (i + 1 < lines.Length ? Environment.NewLine : ""));
            }
            rtb.SelectionStart = 0;
            rtb.ScrollToCaret();
        }

        private void Finish(bool approved)
        {
            if (_decided) return;
            _decided = true;
            var ev = Decided;
            if (ev != null)
            {
                try { ev(approved); } catch { }
            }
            try { Close(); } catch { }
        }
    }
}
