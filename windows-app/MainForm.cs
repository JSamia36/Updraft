using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FreefallWindows
{
    /// <summary>
    /// Minimalist 380px Windows companion popover matching macOS PopoverView.swift:
    /// Header -> Full-width Disclosure + compact model pill -> Ask field -> Talk hint ->
    /// Borderless Live row -> Elevated-pill Mode segments + note -> (Now card when active) ->
    /// Dynamic compact Recent -> Razor-thin 22px MCP strip -> Clean Footer.
    /// </summary>
    public sealed class MainForm : Form
    {
        private const int PopoverWidth = 380;
        private const int Pad = 14;
        private const int InnerWidth = PopoverWidth - Pad * 2; // 352

        private static readonly bool IsWin11OrNewer = Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22000;

        private const int HOTKEY_ID_WHITEBOARD = 0x4642; // 'FB'
        private const int HOTKEY_ID_SNIP = 0x4653; // 'FS'
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint VK_B = 0x42;
        private const uint VK_S = 0x53;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private readonly AppSettings _settings;
        private readonly bool _wasFreshInstall;
        private Dictionary<string, string> _keys;
        private readonly BrainHost _brain;
        private readonly ScreenCapturer _capturer;
        private readonly OverlayForm _overlay;
        private readonly EpicPenDock _penDock;
        private readonly ExplanationCard _explainCard;
        private readonly WhiteboardForm _whiteboard;
        private readonly MiniHudForm _miniHud;
        private readonly GuideWalkthrough _walkthrough;
        private readonly InputExecutor _executor;
        private readonly ProtocolClient _client;
        private readonly VoiceEngine _voice;
        private readonly HandsFreeVoiceMonitor _handsFree;
        private readonly SoundCues _sounds;
        private readonly PcmVoicePlayer _livePlayer;
        private readonly SafetyHooks _hooks;
        private readonly ScreenWatcher _watcher;
        private readonly RoutineRecorder _routineRecorder;
        private readonly RoutineReplayer _routineReplayer;
        private CancellationTokenSource _routineReplayCts;
        private List<VoiceMacro> _macros = new List<VoiceMacro>();
        private string _handsFreeMicDevice = "";
        private bool _runtimeStarted;
        private readonly NotifyIcon _tray;
        private readonly Dictionary<string, ToolStripMenuItem> _trayModeItems = new Dictionary<string, ToolStripMenuItem>(StringComparer.OrdinalIgnoreCase);
        private readonly ToolTip _toolTip = new ToolTip();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private static readonly int OwnPid = Process.GetCurrentProcess().Id;

        // History & live task state
        private readonly List<HistoryEntry> _history;
        private readonly List<string> _statusFeed = new List<string>();
        private HistoryEntry _activeTask;
        private double? _pendingConfirmWaitedMs;

        // Icons (disposed cleanly)
        private Icon _windowIcon;
        private Icon _trayIcon;
        private bool _lastTrayActive;

        // Header controls (PopoverView.swift:75-91)
        private readonly Panel _header;
        private readonly Panel _logoPanel;
        private readonly Label _brandLabel;
        private readonly Panel _statusDotPanel;
        private Color _statusDotColor = FreefallTheme.Hold;
        private readonly Label _statusLabel;
        private readonly FreefallButton _quickActionsBtn;
        private readonly FreefallButton _penBtn;
        private readonly FreefallButton _settingsBtn;
        private readonly FreefallButton _hideBtn;

        // Disclosure + compact model pill + contextual Clear Ink
        private readonly Panel _sendingDotPanel;
        private Color _sendingDotColor = FreefallTheme.Ink3;
        private readonly Label _sendingLabel;
        private readonly Panel _modelStrip;
        private readonly FreefallButton _modelPillBtn;
        private ContextMenuStrip _modelMenu;
        private readonly FreefallButton _monitorPillBtn;
        private ContextMenuStrip _monitorMenu;
        private bool _monitorPillShown;
        private readonly FreefallButton _clearInkBtn;
        private bool _clearInkShown;

        private static readonly System.Text.RegularExpressions.Regex ExplicitScreenNumRegex =
            new System.Text.RegularExpressions.Regex(@"\b(?:monitor|display|screen)\s+\d+\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

        // Ask field + mic + talk hint (PopoverView.swift:93-134)
        private readonly RoundedPanel _updateBanner;
        private readonly Panel _updateBannerDot;
        private readonly Label _updateBannerLabel;
        private readonly FreefallButton _updateNowBtn;
        private readonly FreefallButton _updateDismissBtn;
        private readonly RoundedPanel _featureBanner;
        private readonly Panel _featureBannerDot;
        private readonly Label _featureBannerLabel;
        private readonly FreefallButton _featureBannerActionBtn;
        private bool _featureBannerShown;
        private string _featureBannerKind = "";
        private Color _featureBannerDotColor = FreefallTheme.Sky;
        private int _pendingSnipWidth;
        private int _pendingSnipHeight;
        private readonly RoundedPanel _askWrap;
        private readonly FreefallButton _micBtn;
        private readonly TextBox _promptBox;
        private readonly FreefallButton _askBtn;
        private readonly WaveformMeter _waveformMeter;
        private readonly Panel _talkHintRow;
        private readonly Label _holdLbl;
        private readonly KeycapBadge _talkKeycap;
        private readonly Label _toTalkLbl;
        private readonly Label _instantLbl;

        // Borderless Live row (PopoverView.swift:137-150)
        private readonly Panel _liveRow;
        private readonly Panel _liveDotPanel;
        private readonly Label _liveTitleLabel;
        private readonly Label _liveSubLabel;
        private readonly FreefallButton _liveAddKeyBtn;
        private readonly FreefallToggleSwitch _liveSwitch;
        private bool _liveOn;
        private string _liveDetailText;
        private bool _liveError;
        private MicRecorder _liveMic;
        private int _liveAudioSeq;

        // Compact Hands-Free (VAD) row right below Live row
        private readonly Panel _handsFreeRow;
        private readonly Panel _handsFreeDotPanel;
        private readonly Label _handsFreeTitleLabel;
        private readonly Label _handsFreeSubLabel;
        private readonly FreefallToggleSwitch _handsFreeSwitch;

        // Refined Mode segments + note (Components.swift:34-65)
        private readonly RoundedPanel _segPanel;
        private readonly Dictionary<string, FreefallButton> _modeButtons = new Dictionary<string, FreefallButton>();
        private readonly Label _modeNoteLabel;
        private readonly Font _modeRegularFont;
        private readonly Font _modeActiveFont;

        // Now card (dynamic, shown ONLY when active)
        private readonly Panel _nowSep;
        private readonly Label _nowHeader;
        private readonly RoundedPanel _nowCard;
        private readonly Label _nowTitleLabel;
        private readonly Label _nowElapsedLabel;
        private readonly FreefallButton _nowPauseBtn;
        private readonly FreefallButton _nowStopBtn;
        private readonly NowStepsPanel _nowStepsPanel;

        // Dynamic compact Recent list (PopoverView.swift:219-237)
        private readonly Panel _recentSep;
        private readonly Label _recentHeader;
        private readonly FreefallButton _seeAllBtn;
        private readonly TaskListPanel _taskListPanel;

        // Razor-thin 22px MCP pill strip
        private readonly Panel _mcpStrip;
        private readonly Label _mcpLbl;
        private readonly Dictionary<string, FreefallButton> _linkBtns = new Dictionary<string, FreefallButton>();
        private readonly Dictionary<string, bool> _linkState = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        // Clean Footer + expandable log (PopoverView.swift:239-246)
        private readonly Panel _footerSep;
        private readonly Panel _footerBar;
        private readonly FreefallButton _footerHistoryBtn;
        private readonly FreefallButton _footerSettingsBtn;
        private readonly FreefallButton _footerLogBtn;
        private readonly FreefallButton _footerBoardBtn;
        private readonly FreefallButton _footerSnipBtn;
        private readonly FreefallButton _footerUndoBtn;
        private readonly FreefallButton _footerQuitBtn;
        private readonly RoundedPanel _logWrap;
        private readonly TextBox _logBox;
        private readonly ContextMenuStrip _trayMenu;
        private readonly ToolStripMenuItem _trayModeMenuItem;
        private readonly ToolStripMenuItem _trayMonitorMenuItem;
        private readonly ToolStripMenuItem _trayStartWithWindowsItem;
        private readonly ToolStripMenuItem _trayHandsFreeItem;
        private readonly ToolStripMenuItem _trayMiniHudItem;
        private readonly ToolStripMenuItem _trayWatchItem;
        private readonly ToolStripMenuItem _trayTeachRoutineItem;
        private readonly ToolStripMenuItem _trayCheckUpdatesItem;
        private UpdateCheckResult _availableUpdate;
        private bool _updateBannerShown;
        private bool _updateBannerDismissed;
        private bool _updateCheckInFlight;

        // Timers & state
        private MicRecorder _activeMic;
        private readonly System.Windows.Forms.Timer _micPollTimer;
        private readonly System.Windows.Forms.Timer _uiTimer;
        private readonly System.Windows.Forms.Timer _followUpTimer;
        private readonly System.Windows.Forms.Timer _followUpArmTimer;
        private readonly DateTime _startUtc = DateTime.UtcNow;
        private bool _followUpListening;
        private bool _hadActiveTurnInProgress;
        private bool _turnCompletedAwaitingFollowUp;
        private bool _logExpanded;
        private bool _restarting;
        private bool _lastTaskFinished;
        private bool _pendingWalkthroughResetOnNewTask;
        private bool _cleanedUp;
        private string _currentBrainLabel = "Starting";
        private string _pendingPromptAfterConsent;
        private volatile string _activeTurnMode;
        private volatile string _activeTurnReason;
        private bool _autoConsentPrompted;
        private bool _canUndoLastDrive;
        private bool _meterVisible;
        private DateTime _miniHudMicDownUtc = DateTime.MinValue;
        private bool _miniHudToggleRecording;
        private bool _whiteboardHotkeyRegistered;
        private bool _snipHotkeyRegistered;
        private volatile bool _whiteboardSessionActive;
        private Point? _lastVoiceCursor;
        private volatile bool _clarifyTurnActive;
        private volatile bool _clarifyFromBoard;
        private volatile bool _clarifyFromGuideCard;
        private bool _boardClarifyMicActive;

        // Per-task speech & escalation tracking so silent Drive/investigation completions always speak & show answer
        private int _taskSpokeCount;
        private string _lastSpokenInTask = "";
        private bool _taskWasEscalated;
        private string _lastDoneAnnouncedTaskId = "";
        private string _lastDoneAnnouncedText = "";
        private readonly HashSet<string> _announcedDoneRunKeys = new HashSet<string>(StringComparer.Ordinal);

        private string EffectiveTurnMode
        {
            get
            {
                if (string.Equals(_settings.Mode, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    string active = _activeTurnMode;
                    return string.IsNullOrEmpty(active) ? "guide" : active;
                }
                return _settings.Mode ?? "guide";
            }
        }

        private static readonly string[][] ProviderPresets = new[]
        {
            new[] { "Codex App (ChatGPT Plan)", "chatgpt:", "Codex App" },
            new[] { "Claude CLI (No Key)", "claude-cli:haiku", "Claude CLI" },
            new[] { "Claude CLI Sonnet", "claude-cli:sonnet", "Claude Sonnet" },
            new[] { "Ollama Gemma 4 Vision", "ollama:gemma4:e4b", "Ollama Gemma 4" },
            new[] { "Ollama Qwen 3.5", "ollama:qwen3.5:9b", "Ollama Qwen 3.5" },
            new[] { "Anthropic API", "anthropic:claude-haiku-4-5", "Anthropic API" },
            new[] { "OpenAI API", "openai:gpt-4o-mini", "OpenAI API" },
            new[] { "Gemini API", "gemini:gemini-2.5-flash", "Gemini API" },
            new[] { "OpenRouter", "openrouter:anthropic/claude-haiku-4-5", "OpenRouter" },
            new[] { "Demo (Offline)", "fake:demo", "Demo" }
        };

        private static readonly Dictionary<string, string> ModeNotes = new Dictionary<string, string>
        {
            { "auto", "Smart mode \u2014 Guide for questions & explanations, Drive for actions & editing." },
            { "guide", "Explains, points and draws. You do the clicking; it never acts." },
            { "dry-run", "Shows what it would do. Nothing is clicked." },
            { "background", "Acts in your apps while you keep working. Your pointer stays put." },
            { "drive", "Uses your real mouse and keyboard. Move or press Esc twice to stop." }
        };

        public MainForm()
            : this(null)
        {
        }

        internal MainForm(AppSettings overrideSettings)
        {
            string settingsFile = Path.Combine(SecureConfig.DataDir, "windows-app.json");
            _wasFreshInstall = !File.Exists(settingsFile);

            _settings = overrideSettings ?? SecureConfig.LoadSettings();
            FreefallTheme.AcrylicEnabled = _settings.AcrylicBackdrop;
            FreefallTheme.VisibleToCapture = _settings.LetModelSeeFreefall;
            FreefallTheme.ApplyTheme(_settings.ThemeMode);
            _keys = SecureConfig.LoadKeys();
            _history = HistoryStore.Load();

            _brain = new BrainHost();
            _overlay = new OverlayForm(this);
            _capturer = new ScreenCapturer(_overlay.SnapshotUserMarks);
            _penDock = new EpicPenDock(_overlay);
            _explainCard = new ExplanationCard();
            _whiteboard = new WhiteboardForm();
            _miniHud = new MiniHudForm(_settings.LetModelSeeFreefall);
            _walkthrough = new GuideWalkthrough();
            _executor = new InputExecutor(_capturer, _overlay);
            _executor.GuideMarkHandler = OnGuideMarkReceived;
            _executor.GuideClearHandler = OnGuideClearReceived;
            _client = new ProtocolClient(_capturer, _executor, _overlay);
            _voice = new VoiceEngine();
            _handsFree = new HandsFreeVoiceMonitor();
            _macros = MacroStore.Load();
            _sounds = new SoundCues(_settings.SoundCuesEnabled);
            _livePlayer = new PcmVoicePlayer();
            _hooks = new SafetyHooks();
            _watcher = new ScreenWatcher();
            _routineRecorder = new RoutineRecorder(_hooks);
            _routineReplayer = new RoutineReplayer(_executor, _capturer);

            ApplySettingsToRuntime();

            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            KeyPreview = true;
            ShowInTaskbar = true;
            DoubleBuffered = true;
            Text = "Updraft";
            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;
            Font = new Font("Segoe UI", 9.0f);
            ClientSize = new Size(PopoverWidth, 380);

            _modeRegularFont = new Font("Segoe UI", 8.0f);
            _modeActiveFont = new Font("Segoe UI Semibold", 8.0f);

            _windowIcon = DropIconFactory.CreateIcon(false);
            Icon = _windowIcon;

            // =================================================================
            // 1. Clean Minimalist Header (PopoverView.swift:75-91)
            // =================================================================
            _header = new Panel { Location = new Point(0, 0), Size = new Size(PopoverWidth, 40), BackColor = FreefallTheme.Surface };
            _header.MouseDown += DragWindowMouseDown;

            _logoPanel = new Panel { Location = new Point(Pad, 11), Size = new Size(18, 18), BackColor = FreefallTheme.Surface };
            _logoPanel.Paint += (s, e) => FreefallGfx.PaintDropMark(e.Graphics, new RectangleF(0f, 0f, 18f, 18f));
            _logoPanel.MouseDown += DragWindowMouseDown;

            _brandLabel = new Label
            {
                Text = "Updraft",
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI Semibold", 10.2f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(38, 10)
            };
            _brandLabel.MouseDown += DragWindowMouseDown;

            _statusDotPanel = new Panel { Location = new Point(192, 16), Size = new Size(8, 8), BackColor = FreefallTheme.Surface };
            _statusDotPanel.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new SolidBrush(_statusDotColor))
                    e.Graphics.FillEllipse(br, 1f, 1f, 6f, 6f);
            };
            _statusDotPanel.MouseDown += OnStatusHeaderMouseDown;

            _statusLabel = new Label
            {
                Text = "Starting",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.1f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(204, 12)
            };
            _statusLabel.MouseDown += OnStatusHeaderMouseDown;

            _quickActionsBtn = MakeQuietHeaderIconBtn(FreefallIconGlyph.Bolt, PopoverWidth - 114, "Quick Workflow Actions (Ctrl+K)");
            _quickActionsBtn.Click += delegate { OpenQuickActionsMenu(); };

            _penBtn = MakeQuietHeaderIconBtn(FreefallIconGlyph.Draw, PopoverWidth - 88, "Epic Pen screen draw tools (Ctrl+Shift+D)");
            _penBtn.Click += delegate { TogglePenDock(); };

            _settingsBtn = MakeQuietHeaderIconBtn(FreefallIconGlyph.Settings, PopoverWidth - 62, "Settings");
            _settingsBtn.Click += delegate { OpenSettings(0); };

            _hideBtn = MakeQuietHeaderIconBtn(FreefallIconGlyph.Close, PopoverWidth - 36, "Hide to system tray");
            _hideBtn.IconSize = 11;
            _hideBtn.Click += delegate { Hide(); };

            _header.Controls.Add(_logoPanel);
            _header.Controls.Add(_brandLabel);
            _header.Controls.Add(_statusDotPanel);
            _header.Controls.Add(_statusLabel);
            _header.Controls.Add(_quickActionsBtn);
            _header.Controls.Add(_penBtn);
            _header.Controls.Add(_settingsBtn);
            _header.Controls.Add(_hideBtn);

            // =================================================================
            // 2. Full-Width Disclosure + Compact Clickable Model Pill
            // =================================================================
            _sendingDotPanel = new Panel { Location = new Point(Pad, 46), Size = new Size(8, 8), BackColor = FreefallTheme.Surface };
            _sendingDotPanel.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new SolidBrush(_sendingDotColor))
                    e.Graphics.FillEllipse(br, 1f, 1f, 6f, 6f);
            };

            _sendingLabel = new Label
            {
                Text = "Shared when you ask",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.1f),
                AutoSize = false,
                AutoEllipsis = false,
                UseMnemonic = false,
                Location = new Point(Pad + 12, 42),
                Size = new Size(InnerWidth - 12, 18)
            };

            _modelStrip = new Panel { Location = new Point(Pad, 62), Size = new Size(InnerWidth, 22), BackColor = FreefallTheme.Surface };
            _modelPillBtn = new FreefallButton
            {
                Text = "Codex App \u25BE",
                Icon = FreefallIconGlyph.Cpu,
                IconSize = 11,
                Location = new Point(0, 0),
                Size = new Size(138, 22),
                CornerRadius = 11,
                FillColor = FreefallTheme.SurfaceSunken,
                TextColor = FreefallTheme.Ink2,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI", 7.8f)
            };
            _modelPillBtn.Click += delegate { OpenModelSwitcherMenu(); };
            _toolTip.SetToolTip(_modelPillBtn, "Switch active AI provider / model");

            _monitorPillBtn = new FreefallButton
            {
                Text = "Auto \u00B7 Mon 1 \u25BE",
                Icon = FreefallIconGlyph.Monitor,
                IconSize = 11,
                Location = new Point(144, 0),
                Size = new Size(118, 22),
                CornerRadius = 11,
                FillColor = FreefallTheme.SurfaceSunken,
                TextColor = FreefallTheme.Ink2,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI", 7.8f),
                Visible = false
            };
            _monitorPillBtn.Click += delegate { OpenMonitorSwitcherMenu(); };
            _toolTip.SetToolTip(_monitorPillBtn, "Switch which monitor Updraft looks at");

            _clearInkBtn = new FreefallButton
            {
                Text = "Clear ink",
                Location = new Point(InnerWidth - 66, 0),
                Size = new Size(66, 22),
                CornerRadius = 11,
                FillColor = FreefallTheme.CanopySoft,
                TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi,
                BorderColor = Color.FromArgb(110, FreefallTheme.Canopy),
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 7.6f),
                Visible = false
            };
            _clearInkBtn.Click += delegate { ClearVisuals(); };
            _toolTip.SetToolTip(_clearInkBtn, "Clear screen drawings & highlights");

            _modelStrip.Controls.Add(_modelPillBtn);
            _modelStrip.Controls.Add(_monitorPillBtn);
            _modelStrip.Controls.Add(_clearInkBtn);

            // =================================================================
            // 2b. Compact GitHub Update Banner (shown only when an update is available)
            // =================================================================
            _updateBanner = new RoundedPanel
            {
                Location = new Point(Pad, 90),
                Size = new Size(InnerWidth, 32),
                CornerRadius = 8,
                FillColor = FreefallTheme.CanopySoft,
                BorderColor = Color.FromArgb(FreefallTheme.IsLight ? 140 : 120, FreefallTheme.Canopy),
                BorderWidth = 1f,
                Visible = false
            };
            _updateBannerDot = new Panel
            {
                Location = new Point(10, 12),
                Size = new Size(8, 8),
                BackColor = FreefallTheme.CanopySoft
            };
            _updateBannerDot.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new SolidBrush(FreefallTheme.Canopy))
                    e.Graphics.FillEllipse(br, 1f, 1f, 6f, 6f);
            };
            _updateBannerLabel = new Label
            {
                Text = "Update available",
                ForeColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi,
                BackColor = FreefallTheme.CanopySoft,
                Font = new Font("Segoe UI Semibold", 8.1f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(22, 8),
                Size = new Size(InnerWidth - 140, 17)
            };
            _updateNowBtn = new FreefallButton
            {
                Text = "Update Now",
                Location = new Point(InnerWidth - 114, 4),
                Size = new Size(86, 24),
                CornerRadius = 6,
                FillColor = FreefallTheme.Canopy,
                TextColor = Color.White,
                Font = new Font("Segoe UI Semibold", 7.8f)
            };
            _updateNowBtn.Click += delegate
            {
                if (_availableUpdate != null && _availableUpdate.UpdateAvailable)
                {
                    PromptAndInstallUpdate(_availableUpdate);
                }
            };
            _toolTip.SetToolTip(_updateNowBtn, "Download update from GitHub and relaunch Updraft");

            _updateDismissBtn = new FreefallButton
            {
                Icon = FreefallIconGlyph.Close,
                IconSize = 9,
                Location = new Point(InnerWidth - 25, 5),
                Size = new Size(21, 22),
                CornerRadius = 5,
                FillColor = Color.Transparent,
                TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi
            };
            _updateDismissBtn.Click += delegate
            {
                _updateBannerDismissed = true;
                _updateBannerShown = false;
                _updateBanner.Visible = false;
                Relayout(positionOnScreen: false);
            };
            _toolTip.SetToolTip(_updateDismissBtn, "Dismiss update banner");

            _updateBanner.Controls.Add(_updateBannerDot);
            _updateBanner.Controls.Add(_updateBannerLabel);
            _updateBanner.Controls.Add(_updateNowBtn);
            _updateBanner.Controls.Add(_updateDismissBtn);

            // =================================================================
            // 2c. Live Feature Status Banner (Snip Ready / Watch & Notify / Recording Routine)
            // =================================================================
            _featureBanner = new RoundedPanel
            {
                Location = new Point(Pad, 90),
                Size = new Size(InnerWidth, 30),
                CornerRadius = 8,
                FillColor = FreefallTheme.SkySoft,
                BorderColor = Color.FromArgb(130, FreefallTheme.Sky),
                BorderWidth = 1f,
                Visible = false
            };
            _featureBannerDot = new Panel
            {
                Location = new Point(10, 11),
                Size = new Size(8, 8),
                BackColor = FreefallTheme.SkySoft
            };
            _featureBannerDot.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new SolidBrush(_featureBannerDotColor))
                    e.Graphics.FillEllipse(br, 1f, 1f, 6f, 6f);
            };
            _featureBannerLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.IsLight ? FreefallTheme.SkyDark : FreefallTheme.Sky,
                BackColor = FreefallTheme.SkySoft,
                Font = new Font("Segoe UI Semibold", 7.8f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(22, 7),
                Size = new Size(InnerWidth - 82, 16)
            };
            _featureBannerActionBtn = new FreefallButton
            {
                Text = "Stop",
                Location = new Point(InnerWidth - 58, 4),
                Size = new Size(52, 22),
                CornerRadius = 6,
                FillColor = FreefallTheme.SurfaceElevated,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 0.9f,
                Font = new Font("Segoe UI Semibold", 7.5f)
            };
            _featureBannerActionBtn.Click += delegate { OnFeatureBannerActionClicked(); };
            _featureBanner.Controls.Add(_featureBannerDot);
            _featureBanner.Controls.Add(_featureBannerLabel);
            _featureBanner.Controls.Add(_featureBannerActionBtn);

            // =================================================================
            // 3. Ask Field (40px tall) + Talk Hint (PopoverView.swift:93-134)
            // =================================================================
            _askWrap = new RoundedPanel
            {
                Location = new Point(Pad, 90),
                Size = new Size(InnerWidth, 40),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceSunken,
                BorderColor = FreefallTheme.Hairline
            };

            _micBtn = new FreefallButton
            {
                IsCircular = true,
                OutlineOnly = true,
                Icon = FreefallIconGlyph.Mic,
                IconSize = 13,
                FillColor = FreefallTheme.Canopy,
                BorderColor = FreefallTheme.Canopy,
                BorderWidth = 1.3f,
                TextColor = FreefallTheme.Canopy,
                Location = new Point(6, 6),
                Size = new Size(28, 28)
            };
            string initialPtt = SecureConfig.NormalizePttHotkey(_settings.PttHotkey);
            _toolTip.SetToolTip(_micBtn, "Hold to talk (or hold " + initialPtt + " from any app)");
            _micBtn.MouseDown += delegate { StartPushToTalk(); };
            _micBtn.MouseUp += delegate { StopPushToTalk(); };

            _promptBox = new TextBox
            {
                Location = new Point(42, 11),
                Width = InnerWidth - 78,
                Height = 20,
                BackColor = FreefallTheme.SurfaceSunken,
                ForeColor = FreefallTheme.Ink,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 9.4f)
            };
            _promptBox.HandleCreated += delegate
            {
                Win32.SetCueBanner(_promptBox.Handle, "Ask Updraft to do something");
            };
            _promptBox.GotFocus += delegate
            {
                _askWrap.BorderColor = Color.FromArgb(165, FreefallTheme.Canopy);
                _askWrap.BorderWidth = 1.4f;
            };
            _promptBox.LostFocus += delegate
            {
                _askWrap.BorderColor = FreefallTheme.Hairline;
                _askWrap.BorderWidth = 1.0f;
            };
            _promptBox.TextChanged += delegate { UpdateAskSubmitStyle(); };
            _promptBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter && !e.Shift)
                {
                    e.SuppressKeyPress = true;
                    SubmitPrompt();
                }
            };

            _askBtn = new FreefallButton
            {
                Icon = FreefallIconGlyph.ArrowUp,
                IconSize = 12,
                Location = new Point(InnerWidth - 31, 7),
                Size = new Size(25, 25),
                CornerRadius = 7,
                FillColor = Color.Transparent,
                TextColor = FreefallTheme.Ink3
            };
            _askBtn.Click += delegate { SubmitPrompt(); };
            _toolTip.SetToolTip(_askBtn, "Ask Updraft (Enter)");

            _askWrap.Controls.Add(_micBtn);
            _askWrap.Controls.Add(_promptBox);
            _askWrap.Controls.Add(_askBtn);

            _waveformMeter = new WaveformMeter(12)
            {
                Location = new Point(Pad, 146),
                Size = new Size(InnerWidth, 22),
                Visible = false
            };

            _talkHintRow = new Panel { Location = new Point(Pad, 136), Size = new Size(InnerWidth, 20), BackColor = FreefallTheme.Surface };
            _holdLbl = new Label
            {
                Text = "Hold",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(0, 3)
            };
            _talkKeycap = new KeycapBadge(SecureConfig.NormalizePttHotkey(_settings.PttHotkey)) { Location = new Point(28, 1) };
            _toTalkLbl = new Label
            {
                Text = "to talk from any app",
                ForeColor = FreefallTheme.Ink2,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(_talkKeycap.Right + 5, 3)
            };
            _instantLbl = new Label
            {
                Text = "Instant: \u201Cscroll down\u201D",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI", 7.5f),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                Location = new Point(InnerWidth - 122, 2),
                Size = new Size(122, 16)
            };
            _toolTip.SetToolTip(
                _instantLbl,
                "Instant commands need no model: scroll down, scroll up, next tab, previous tab, back, forward, zoom in, zoom out, copy, paste, undo, redo"
            );
            _talkHintRow.Controls.Add(_holdLbl);
            _talkHintRow.Controls.Add(_talkKeycap);
            _talkHintRow.Controls.Add(_toTalkLbl);
            _talkHintRow.Controls.Add(_instantLbl);

            // =================================================================
            // 4. Borderless Live Row (PopoverView.swift:137-150)
            // =================================================================
            _liveRow = new Panel { Location = new Point(Pad, 164), Size = new Size(InnerWidth, 34), BackColor = FreefallTheme.Surface };

            _liveDotPanel = new Panel { Location = new Point(0, 13), Size = new Size(8, 8), BackColor = FreefallTheme.Surface };
            _liveDotPanel.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color c = _liveError ? FreefallTheme.Cutaway : (_liveOn ? FreefallTheme.Canopy : FreefallTheme.Ink3);
                using (var br = new SolidBrush(c))
                    e.Graphics.FillEllipse(br, 1f, 1f, 6f, 6f);
            };

            _liveTitleLabel = new Label
            {
                Text = "Live",
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI Semibold", 8.4f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(14, 1)
            };

            _liveAddKeyBtn = new FreefallButton
            {
                Text = "Add key",
                IsLinkStyle = true,
                TextColor = FreefallTheme.CanopyDark,
                TextAlignment = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI Semibold", 7.8f),
                Location = new Point(46, 0),
                Size = new Size(56, 17),
                Visible = false
            };
            _liveAddKeyBtn.Click += delegate { OpenSettings(1); };
            _toolTip.SetToolTip(_liveAddKeyBtn, "Open Settings > Models to add your API key");

            _liveSubLabel = new Label
            {
                Text = "Talk while it watches and acts",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 7.7f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(14, 17),
                Size = new Size(InnerWidth - 54, 15)
            };

            _liveSwitch = new FreefallToggleSwitch
            {
                Location = new Point(InnerWidth - 34, 7),
                Size = new Size(34, 19),
                Checked = false
            };
            _liveSwitch.CheckedChanged += OnLiveSwitchChanged;
            _toolTip.SetToolTip(_liveSwitch, "Toggle continuous Live voice & screen session");

            _liveRow.Controls.Add(_liveDotPanel);
            _liveRow.Controls.Add(_liveTitleLabel);
            _liveRow.Controls.Add(_liveAddKeyBtn);
            _liveRow.Controls.Add(_liveSubLabel);
            _liveRow.Controls.Add(_liveSwitch);

            // Compact borderless Hands-Free (VAD) row directly below Live row
            const string handsFreeTip = "Hands-Free Voice (Ctrl+Shift+M) \u2014 speak naturally without holding Ctrl+Space";
            _handsFreeRow = new Panel { Location = new Point(Pad, 200), Size = new Size(InnerWidth, 24), BackColor = FreefallTheme.Surface };

            _handsFreeDotPanel = new Panel { Location = new Point(0, 8), Size = new Size(8, 8), BackColor = FreefallTheme.Surface };
            _handsFreeDotPanel.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color c;
                if (_settings.HandsFreeEnabled)
                {
                    c = _handsFree.IsSpeechActive ? FreefallTheme.Canopy : FreefallTheme.Landed;
                }
                else if (_followUpListening)
                {
                    c = _handsFree.IsSpeechActive ? FreefallTheme.Canopy : FreefallTheme.Sky;
                }
                else
                {
                    c = FreefallTheme.Ink3;
                }
                using (var br = new SolidBrush(c))
                    e.Graphics.FillEllipse(br, 1f, 1f, 6f, 6f);
            };

            _handsFreeTitleLabel = new Label
            {
                Text = "Hands-Free",
                ForeColor = FreefallTheme.Ink,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI Semibold", 8.2f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(14, 4)
            };

            _handsFreeSubLabel = new Label
            {
                Text = "Ctrl+Shift+M \u00B7 speak naturally",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI", 7.6f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                Location = new Point(88, 5),
                Size = new Size(InnerWidth - 128, 15)
            };

            _handsFreeSwitch = new FreefallToggleSwitch
            {
                Location = new Point(InnerWidth - 34, 2),
                Size = new Size(34, 19),
                Checked = _settings.HandsFreeEnabled
            };
            _handsFreeSwitch.CheckedChanged += delegate
            {
                SetHandsFreeEnabled(_handsFreeSwitch.Checked, playSound: true);
            };

            _toolTip.SetToolTip(_handsFreeRow, handsFreeTip);
            _toolTip.SetToolTip(_handsFreeDotPanel, handsFreeTip);
            _toolTip.SetToolTip(_handsFreeTitleLabel, handsFreeTip);
            _toolTip.SetToolTip(_handsFreeSubLabel, handsFreeTip);
            _toolTip.SetToolTip(_handsFreeSwitch, handsFreeTip);

            _handsFreeRow.Controls.Add(_handsFreeDotPanel);
            _handsFreeRow.Controls.Add(_handsFreeTitleLabel);
            _handsFreeRow.Controls.Add(_handsFreeSubLabel);
            _handsFreeRow.Controls.Add(_handsFreeSwitch);

            // =================================================================
            // 5. Refined Elevated-Pill Mode Segments + Note (Components.swift:34-65)
            // =================================================================
            _segPanel = new RoundedPanel
            {
                Location = new Point(Pad, 202),
                Size = new Size(InnerWidth, 30),
                CornerRadius = 9,
                FillColor = FreefallTheme.SurfaceSunken,
                BorderColor = FreefallTheme.Hairline
            };
            string[][] modes = new[]
            {
                new[] { "auto", "Auto", "Auto (Smart)", "Smart mode \u2014 Guide for questions & explanations, Drive for actions & editing" },
                new[] { "guide", "Guide", "Guide", ModeNotes["guide"] },
                new[] { "dry-run", "Dry-run", "Dry-run", ModeNotes["dry-run"] },
                new[] { "background", "Bg", "Background", "Background \u2014 UI Automation without moving your mouse" },
                new[] { "drive", "Drive", "Drive", ModeNotes["drive"] }
            };
            int segGap = 2;
            int segPad = 3;
            int[] segWidths = new[] { 68, 68, 82, 52, 68 }; // 338 + 4*2 + 2*3 = 352 == InnerWidth
            int segX = segPad;
            for (int i = 0; i < modes.Length; i++)
            {
                string modeKey = modes[i][0];
                int segW = segWidths[i];
                var b = new FreefallButton
                {
                    Text = modes[i][1],
                    Location = new Point(segX, 3),
                    Size = new Size(segW, 24),
                    CornerRadius = 6,
                    Font = _modeRegularFont
                };
                b.Click += delegate { SelectModeAsync(modeKey); };
                _toolTip.SetToolTip(b, modes[i][3]);
                _modeButtons[modeKey] = b;
                _segPanel.Controls.Add(b);
                segX += segW + segGap;
            }

            _modeNoteLabel = new Label
            {
                Text = ModeNotes["auto"],
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.0f),
                UseMnemonic = false,
                Location = new Point(Pad, 237),
                Size = new Size(InnerWidth, 28)
            };

            // =================================================================
            // 6. Now Card (dynamic — ONLY shown when active; Stop lives here!)
            // =================================================================
            _nowSep = new Panel { Size = new Size(PopoverWidth, 1), BackColor = FreefallTheme.Hairline, Visible = false };
            _nowHeader = new Label
            {
                Text = "Now",
                ForeColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI Semibold", 7.8f),
                AutoSize = true,
                UseMnemonic = false,
                Visible = false
            };

            _nowCard = new RoundedPanel
            {
                Size = new Size(InnerWidth, 82),
                CornerRadius = 10,
                FillColor = FreefallTheme.SurfaceSunken,
                BorderColor = FreefallTheme.Hairline,
                Visible = false
            };

            _nowTitleLabel = new Label
            {
                Text = "",
                ForeColor = FreefallTheme.Ink,
                Font = new Font("Segoe UI Semibold", 8.8f),
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                BackColor = FreefallTheme.SurfaceSunken,
                Location = new Point(10, 9),
                Size = new Size(160, 18)
            };

            _nowElapsedLabel = new Label
            {
                Text = "0:00",
                ForeColor = FreefallTheme.Ink2,
                Font = new Font("Consolas", 8.0f),
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleRight,
                UseMnemonic = false,
                BackColor = FreefallTheme.SurfaceSunken,
                Location = new Point(172, 10),
                Size = new Size(38, 17)
            };

            _nowPauseBtn = new FreefallButton
            {
                Text = "Pause",
                Icon = FreefallIconGlyph.Pause,
                IconSize = 9,
                Location = new Point(213, 7),
                Size = new Size(68, 22),
                CornerRadius = 11,
                FillColor = FreefallTheme.Surface,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 7.6f)
            };
            _nowPauseBtn.Click += delegate { ToggleNowPause(); };
            _toolTip.SetToolTip(_nowPauseBtn, "Pause task execution between steps");

            _nowStopBtn = new FreefallButton
            {
                Text = "Stop",
                DotColor = FreefallTheme.Cutaway,
                DotSquare = true,
                Location = new Point(InnerWidth - 66, 7),
                Size = new Size(56, 22),
                CornerRadius = 11,
                FillColor = FreefallTheme.Surface,
                TextColor = FreefallTheme.Ink,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 1f,
                Font = new Font("Segoe UI Semibold", 7.6f)
            };
            _nowStopBtn.Click += delegate { TriggerEmergencyStop("now-card"); };

            _nowStepsPanel = new NowStepsPanel
            {
                Location = new Point(10, 34),
                Size = new Size(InnerWidth - 20, 44),
                BackColor = FreefallTheme.SurfaceSunken
            };

            _nowCard.Controls.Add(_nowTitleLabel);
            _nowCard.Controls.Add(_nowElapsedLabel);
            _nowCard.Controls.Add(_nowPauseBtn);
            _nowCard.Controls.Add(_nowStopBtn);
            _nowCard.Controls.Add(_nowStepsPanel);

            // =================================================================
            // 7. Dynamic Compact Recent List (PopoverView.swift:219-237)
            // =================================================================
            _recentSep = new Panel { Size = new Size(PopoverWidth, 1), BackColor = FreefallTheme.Hairline };
            _recentHeader = new Label
            {
                Text = "Recent",
                ForeColor = FreefallTheme.Ink3,
                Font = new Font("Segoe UI Semibold", 7.8f),
                AutoSize = true,
                UseMnemonic = false
            };

            _seeAllBtn = new FreefallButton
            {
                Text = "See all",
                IsLinkStyle = true,
                TextColor = FreefallTheme.Ink2,
                TextAlignment = ContentAlignment.MiddleRight,
                Size = new Size(48, 18),
                Font = new Font("Segoe UI", 8.0f)
            };
            _seeAllBtn.Click += delegate { OpenHistory(null); };

            _taskListPanel = new TaskListPanel
            {
                Size = new Size(InnerWidth, 24)
            };
            _taskListPanel.TaskActionRequested += OnTaskInlineAction;
            _taskListPanel.TaskClicked += entry => OpenHistory(entry != null ? entry.Id : null);

            // =================================================================
            // 8. Razor-Thin 22px MCP Pill Strip (Codex / Antigravity / Claude)
            // =================================================================
            _mcpStrip = new Panel { Size = new Size(InnerWidth, 22), BackColor = FreefallTheme.Surface };
            _mcpLbl = new Label
            {
                Text = "MCP",
                ForeColor = FreefallTheme.Ink3,
                BackColor = FreefallTheme.Surface,
                Font = new Font("Segoe UI Semibold", 7.3f),
                AutoSize = true,
                UseMnemonic = false,
                Location = new Point(0, 4)
            };
            _mcpStrip.Controls.Add(_mcpLbl);
            AddLinkPill("chatgpt", "Codex", 34, 72);
            AddLinkPill("antigravity", "Antigravity", 112, 90);
            AddLinkPill("claude", "Claude", 208, 72);

            // =================================================================
            // 9. Clean Footer (PopoverView.swift:239-246)
            // =================================================================
            _footerSep = new Panel { Size = new Size(PopoverWidth, 1), BackColor = FreefallTheme.Hairline };
            _footerBar = new Panel { Size = new Size(PopoverWidth, 34), BackColor = FreefallTheme.Surface };

            _footerHistoryBtn = new FreefallButton
            {
                Text = "History",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleLeft,
                Location = new Point(Pad, 7),
                Size = new Size(46, 20),
                TextColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.2f)
            };
            _footerHistoryBtn.Click += delegate { OpenHistory(null); };

            _footerSettingsBtn = new FreefallButton
            {
                Text = "Settings",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleLeft,
                Location = new Point(66, 7),
                Size = new Size(50, 20),
                TextColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.2f)
            };
            _footerSettingsBtn.Click += delegate { OpenSettings(0); };

            _footerLogBtn = new FreefallButton
            {
                Text = "Log",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleLeft,
                Location = new Point(122, 7),
                Size = new Size(26, 20),
                TextColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.2f)
            };
            _footerLogBtn.Click += delegate { ToggleLog(); };

            _footerBoardBtn = new FreefallButton
            {
                Text = "Board",
                Location = new Point(154, 7),
                Size = new Size(50, 20),
                CornerRadius = 10,
                FillColor = FreefallTheme.SurfaceSunken,
                TextColor = FreefallTheme.Ink2,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 0.9f,
                Font = new Font("Segoe UI Semibold", 7.6f)
            };
            _footerBoardBtn.Click += delegate { ToggleWhiteboard(); };
            _toolTip.SetToolTip(_footerBoardBtn, "Open Updraft Blackboard (Ctrl+Shift+B)");

            _footerSnipBtn = new FreefallButton
            {
                Text = "Snip",
                Location = new Point(208, 7),
                Size = new Size(46, 20),
                CornerRadius = 10,
                FillColor = FreefallTheme.SurfaceSunken,
                TextColor = FreefallTheme.Ink2,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 0.9f,
                Font = new Font("Segoe UI Semibold", 7.6f)
            };
            _footerSnipBtn.Click += delegate { TriggerSnipToAsk(); };
            _toolTip.SetToolTip(_footerSnipBtn, "Snip a screen region to ask (1:1 crisp · Ctrl+Shift+S)");

            _footerUndoBtn = new FreefallButton
            {
                Text = "\u21B6 Undo",
                Location = new Point(258, 7),
                Size = new Size(62, 20),
                CornerRadius = 10,
                FillColor = FreefallTheme.CanopySoft,
                TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi,
                BorderColor = Color.FromArgb(110, FreefallTheme.Canopy),
                BorderWidth = 0.9f,
                Font = new Font("Segoe UI Semibold", 7.6f),
                Visible = false
            };
            _footerUndoBtn.Click += delegate { TriggerOneClickUndoAsync(); };
            _toolTip.SetToolTip(_footerUndoBtn, "Undo last Drive edit in 1 click (Ctrl+Z)");

            _footerQuitBtn = new FreefallButton
            {
                Text = "Quit",
                IsLinkStyle = true,
                TextAlignment = ContentAlignment.MiddleRight,
                Location = new Point(PopoverWidth - Pad - 36, 7),
                Size = new Size(36, 20),
                TextColor = FreefallTheme.Ink2,
                Font = new Font("Segoe UI", 8.2f)
            };
            _footerQuitBtn.Click += delegate { QuitApp(); };

            _footerBar.Controls.Add(_footerHistoryBtn);
            _footerBar.Controls.Add(_footerSettingsBtn);
            _footerBar.Controls.Add(_footerLogBtn);
            _footerBar.Controls.Add(_footerBoardBtn);
            _footerBar.Controls.Add(_footerSnipBtn);
            _footerBar.Controls.Add(_footerUndoBtn);
            _footerBar.Controls.Add(_footerQuitBtn);

            // =================================================================
            // 10. Expandable Brain Log
            // =================================================================
            _logWrap = new RoundedPanel
            {
                Size = new Size(InnerWidth, 140),
                CornerRadius = 8,
                FillColor = FreefallTheme.SurfaceSunken,
                BorderColor = FreefallTheme.Hairline,
                Visible = false
            };
            _logBox = new TextBox
            {
                Location = new Point(6, 6),
                Size = new Size(InnerWidth - 12, 128),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = FreefallTheme.SurfaceSunken,
                ForeColor = FreefallTheme.Ink2,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 7.9f)
            };
            _logBox.HandleCreated += delegate { FreefallGfx.ApplyScrollbarTheme(_logBox.Handle); };
            _logWrap.Controls.Add(_logBox);

            Controls.Add(_header);
            Controls.Add(_sendingDotPanel);
            Controls.Add(_sendingLabel);
            Controls.Add(_modelStrip);
            Controls.Add(_updateBanner);
            Controls.Add(_featureBanner);
            Controls.Add(_askWrap);
            Controls.Add(_waveformMeter);
            Controls.Add(_talkHintRow);
            Controls.Add(_liveRow);
            Controls.Add(_handsFreeRow);
            Controls.Add(_segPanel);
            Controls.Add(_modeNoteLabel);
            Controls.Add(_nowSep);
            Controls.Add(_nowHeader);
            Controls.Add(_nowCard);
            Controls.Add(_recentSep);
            Controls.Add(_recentHeader);
            Controls.Add(_seeAllBtn);
            Controls.Add(_taskListPanel);
            Controls.Add(_mcpStrip);
            Controls.Add(_footerSep);
            Controls.Add(_footerBar);
            Controls.Add(_logWrap);

            // =================================================================
            // System Tray Icon (single left-click toggles popover, main.swift:58,111-114)
            // =================================================================
            _trayMenu = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink,
                ShowImageMargin = false,
                ShowCheckMargin = true
            };
            _trayMenu.Items.Add("Open Updraft", null, delegate { TogglePopoverVisibility(); });
            _trayMenu.Items.Add("Quick Actions (Ctrl+K)...", null, delegate { OpenQuickActionsMenu(); });
            _trayMenu.Items.Add("-");

            _trayModeMenuItem = new ToolStripMenuItem("Mode")
            {
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            var modeDropDown = _trayModeMenuItem.DropDown as ToolStripDropDownMenu;
            if (modeDropDown != null)
            {
                modeDropDown.ShowImageMargin = false;
                modeDropDown.ShowCheckMargin = true;
                modeDropDown.BackColor = FreefallTheme.SurfaceElevated;
                modeDropDown.ForeColor = FreefallTheme.Ink;
            }
            for (int i = 0; i < modes.Length; i++)
            {
                string mk = modes[i][0];
                var mi = new ToolStripMenuItem(modes[i][2])
                {
                    BackColor = FreefallTheme.SurfaceElevated,
                    ForeColor = FreefallTheme.Ink
                };
                mi.Click += delegate { SelectModeAsync(mk); };
                _trayModeItems[mk] = mi;
                _trayModeMenuItem.DropDownItems.Add(mi);
            }
            _trayMenu.Items.Add(_trayModeMenuItem);

            _trayMonitorMenuItem = new ToolStripMenuItem("Monitor")
            {
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            var monDropDown = _trayMonitorMenuItem.DropDown as ToolStripDropDownMenu;
            if (monDropDown != null)
            {
                monDropDown.ShowImageMargin = false;
                monDropDown.ShowCheckMargin = true;
                monDropDown.BackColor = FreefallTheme.SurfaceElevated;
                monDropDown.ForeColor = FreefallTheme.Ink;
            }
            _trayMonitorMenuItem.DropDownOpening += delegate { RebuildTrayMonitorSubmenu(); };
            _trayMenu.Items.Add(_trayMonitorMenuItem);

            _trayHandsFreeItem = new ToolStripMenuItem("Hands-Free Voice (Ctrl+Shift+M)")
            {
                Checked = _settings.HandsFreeEnabled,
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            _trayHandsFreeItem.Click += delegate { ToggleHandsFreeVoice(playSound: true); };
            _trayMenu.Items.Add(_trayHandsFreeItem);

            _trayMiniHudItem = new ToolStripMenuItem("Show Floating Mini-HUD")
            {
                Checked = _settings.ShowMiniHud,
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            _trayMiniHudItem.Click += delegate { ToggleMiniHudEnabled(); };
            _trayMenu.Items.Add(_trayMiniHudItem);

            _trayMenu.Items.Add("Toggle Epic Pen Draw (Ctrl+Shift+D)", null, delegate { TogglePenDock(); });
            _trayMenu.Items.Add("Toggle Updraft Board (Ctrl+Shift+B)", null, delegate { ToggleWhiteboard(); });
            _trayMenu.Items.Add("Snip Region to Ask (Ctrl+Shift+S)", null, delegate { TriggerSnipToAsk(); });
            _trayWatchItem = new ToolStripMenuItem("Watch && Notify (Render / Build)...")
            {
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            _trayWatchItem.Click += delegate
            {
                if (_watcher != null && _watcher.IsWatching)
                {
                    _watcher.StopWatch();
                    RefreshFeatureBanner();
                }
                else
                {
                    StartWatchAndNotifyFlow(null);
                }
            };
            _trayMenu.Items.Add(_trayWatchItem);

            _trayTeachRoutineItem = new ToolStripMenuItem("Teach a Routine (Record Clicks && Keys)")
            {
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            _trayTeachRoutineItem.Click += delegate { ToggleRoutineRecording(); };
            _trayMenu.Items.Add(_trayTeachRoutineItem);
            _trayMenu.Items.Add("Manage / Run Routines...", null, delegate { OpenRoutineManagerDialog(); });
            _trayMenu.Items.Add("Clear Screen Ink", null, delegate { ClearVisuals(); });
            _trayMenu.Items.Add("-");
            _trayMenu.Items.Add("History...", null, delegate { OpenHistory(null); });
            _trayMenu.Items.Add("Settings...", null, delegate { OpenSettings(0); });
            _trayMenu.Items.Add("Diagnostics / Doctor...", null, delegate { OpenDoctorDialog(); });
            _trayCheckUpdatesItem = new ToolStripMenuItem("Check for Updates...")
            {
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            _trayCheckUpdatesItem.Click += delegate { OnTrayCheckUpdatesClicked(); };
            _trayMenu.Items.Add(_trayCheckUpdatesItem);

            _trayStartWithWindowsItem = new ToolStripMenuItem("Start with Windows")
            {
                Checked = IsStartWithWindowsEnabled(),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            _trayStartWithWindowsItem.Click += delegate { ToggleStartWithWindows(); };
            _trayMenu.Items.Add(_trayStartWithWindowsItem);
            _trayMenu.Opening += delegate
            {
                try { _trayStartWithWindowsItem.Checked = IsStartWithWindowsEnabled(); } catch { }
            };
            _trayMenu.Items.Add("-");
            _trayMenu.Items.Add("Quit Updraft", null, delegate { QuitApp(); });

            _trayIcon = DropIconFactory.CreateIcon(false);
            _tray = new NotifyIcon
            {
                Text = ClampTrayText("Updraft \u2014 Talk, it clicks or explains on screen"),
                Icon = _trayIcon,
                ContextMenuStrip = _trayMenu,
                Visible = true
            };
            _tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    TogglePopoverVisibility();
                }
            };

            // Wire protocol, overlay, walkthrough, voice error, display hot-plug, and safety hooks
            _overlay.StopRequested += delegate { SafeUi(() => TriggerEmergencyStop("overlay-pill")); };
            _overlay.ToolChanged += delegate
            {
                SafeUi(() =>
                {
                    UpdatePenButtonStyle();
                    RefreshClearInkVisibility();
                });
            };
            _explainCard.ClearRequested += ClearVisuals;
            _explainCard.NextRequested += OnGuideNextClicked;
            _explainCard.BackRequested += OnGuideBackClicked;
            _explainCard.ReplayRequested += OnGuideReplayClicked;
            _explainCard.DismissRequested += AcknowledgeAndDismissGuide;
            _explainCard.ClarifyRequested += OnExplainCardClarifyRequested;
            _explainCard.FixRequested += OnExplainCardFixRequested;
            _walkthrough.Dismissed += delegate { SafeUi(OnWalkthroughDismissed); };

            _whiteboard.StepActivated += OnWhiteboardStepActivated;
            _whiteboard.DrawSpeedChanged += OnWhiteboardDrawSpeedChanged;
            _whiteboard.ClarifySubmitted += OnWhiteboardClarifySubmitted;
            _whiteboard.ClarifyMicDown += OnWhiteboardClarifyMicDown;
            _whiteboard.ClarifyMicUp += OnWhiteboardClarifyMicUp;
            _whiteboard.LessonDismissed += delegate
            {
                SafeUi(() =>
                {
                    _whiteboardSessionActive = false;
                    ClearClarifyTurnState(disarmBoard: true);
                    _voice.StopSpeaking();
                    SyncWalkthroughState(_walkthrough.IsActive);
                });
            };
            _whiteboard.VisibilityChanged += delegate
            {
                SafeUi(() =>
                {
                    UpdateBoardButtonStyle();
                    if (!_whiteboard.Visible)
                    {
                        _whiteboardSessionActive = false;
                        ClearClarifyTurnState(disarmBoard: true);
                        if (!_walkthrough.IsActive)
                        {
                            SyncWalkthroughState(false);
                        }
                    }
                    PushBoardContextAsync();
                });
            };
            _client.BoardContextProvider = BuildActiveBoardContext;

            _voice.ErrorOccurred += err =>
            {
                if (string.IsNullOrWhiteSpace(err)) return;
                string safeErr = BrainHost.RedactSecrets(err, _keys != null ? _keys.Values : null);
                AppendLog("[voice error] " + safeErr);
                AddStatusNote("Voice: " + safeErr);
            };
            _voice.SpeakingChanged += OnVoiceSpeakingChanged;
            _livePlayer.PlayingChanged += OnLivePlayerPlayingChanged;

            _handsFree.SpeechStarted += OnHandsFreeSpeechStarted;
            _handsFree.LevelChanged += OnHandsFreeLevelChanged;
            _handsFree.BandsChanged += OnHandsFreeBandsChanged;
            _handsFree.SpeechEnded += OnHandsFreeSpeechEnded;
            _handsFree.UtteranceCaptured += OnHandsFreeUtteranceCaptured;

            _miniHud.OpenPopoverRequested += delegate { SafeUi(ShowAndActivatePopover); };
            _miniHud.MicDownRequested += delegate { SafeUi(OnMiniHudMicDown); };
            _miniHud.MicUpRequested += delegate { SafeUi(OnMiniHudMicUp); };

            _executor.ActionVisualized += (lbl, p1, p2) =>
            {
                if (p1.HasValue && IsPreClickTargetAction(lbl))
                {
                    _overlay.AddTargetPreview(p1.Value);
                }
                _overlay.AddActionEffect(lbl, p1, p2);
            };
            _executor.DisplaySwitched += OnExecutorDisplaySwitched;
            _executor.WhiteboardCommandReceived += OnExecutorWhiteboardCommand;

            _brain.LogLine += AppendLog;
            _client.LogLine += AppendLog;
            _client.StatusChanged += UpdateBrainStatus;
            _client.SayReceived += OnSayReceived;
            _client.TranscriptReceived += OnTranscriptReceived;
            _client.LiveTranscriptReceived += OnLiveTranscriptReceived;
            _client.TaskDetailUpdated += OnTaskDetailUpdated;
            _client.CommandCompleted += OnCommandCompleted;
            _client.ClockReported += OnClockReported;
            _client.LiveStateChanged += OnLiveStateChanged;
            _client.LiveActivityChanged += OnLiveActivityChanged;
            _client.LiveActivityDetailChanged += OnLiveActivityDetailChanged;
            _client.VoiceAudioReceived += OnVoiceAudioReceived;
            _client.ErrorReceived += OnBrainError;
            _client.ConfirmRequested += OnConfirmRequested;
            _client.WalkthroughControlReceived += OnWalkthroughControlReceived;
            _client.ModeRouted += OnModeRouted;
            _client.MacroMatched += (trig, prompt, mode) => SafeUi(() => AddStatusNote("\u26A1 Macro: " + trig));
            _client.SmartDisplaySelected += OnSmartDisplaySelected;

            _watcher.WatchTriggered += OnScreenWatchTriggered;
            _watcher.WatchStatusChanged += OnScreenWatchStatusChanged;
            _routineRecorder.StepRecorded += OnRoutineStepRecorded;
            _routineRecorder.RecordingStatusChanged += OnRoutineStatusChanged;

            _hooks.AgentBusyCheck = () => _client.IsExecutingDriveInput || (_currentBrainLabel == "Working" && _client.IsBusy);
            _hooks.MouseInjectionCheck = () => InputExecutor.IsMouseInjectingOrGrace(80);
            _hooks.KeyInjectionCheck = () => InputExecutor.IsKeyInjectingOrGrace(80);
            _hooks.EmergencyStop += delegate { SafeUi(() => TriggerEmergencyStop("escape")); };
            _hooks.SingleEscape += delegate { SafeUi(OnSingleEscape); };
            _hooks.ToggleDrawMode += delegate { SafeUi(TogglePenDock); };
            _hooks.TogglePopover += delegate { SafeUi(TogglePopoverVisibility); };
            _hooks.ToggleHandsFree += delegate { SafeUi(() => ToggleHandsFreeVoice(playSound: true)); };
            _hooks.PushToTalkPressed += delegate { SafeUi(StartPushToTalk); };
            _hooks.PushToTalkReleased += delegate { SafeUi(StopPushToTalk); };
            _hooks.RealUserInput += kind =>
            {
                string eff = EffectiveTurnMode;
                if (eff != "drive" && eff != "dry-run") return;
                bool isMouseMove = string.Equals(kind, "mouse_move", StringComparison.OrdinalIgnoreCase);
                bool activeDriveInput = _client.IsExecutingDriveInput;
                // Mouse movement only pauses while Updraft is actively executing Drive input (or within 1.2s grace);
                // deliberate clicks/scrolls/keys pause whenever Updraft is Working or executing Drive input.
                // Never pause during "Thinking" between turns (double-Esc remains an instant kill-switch anytime).
                if (isMouseMove)
                {
                    if (activeDriveInput)
                    {
                        SafeUi(() => TriggerUserTakeover(kind));
                    }
                }
                else if (activeDriveInput || _currentBrainLabel == "Working")
                {
                    SafeUi(() => TriggerUserTakeover(kind));
                }
            };

            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            _micPollTimer = new System.Windows.Forms.Timer { Interval = 45 };
            _micPollTimer.Tick += delegate { PollMic(); };

            // Idle CPU optimization: _uiTimer ONLY runs while _activeTask is active/queued!
            _uiTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _uiTimer.Tick += delegate { RefreshNowCardTick(); };

            _followUpTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            _followUpTimer.Tick += delegate { OnFollowUpWindowExpired(); };

            _followUpArmTimer = new System.Windows.Forms.Timer { Interval = 300 };
            _followUpArmTimer.Tick += delegate { OnFollowUpArmTick(); };

            Activated += delegate
            {
                RefreshExternalDisplay();
                RefreshClearInkVisibility();
            };
            VisibleChanged += delegate { SyncMiniHudVisibility(); };
            Resize += delegate { SyncMiniHudVisibility(); };

            SyncProviderPillText();
            SyncMonitorPill();
            RefreshModePills();
            UpdateHandsFreeUi();
            LayoutHeaderStatus();
            UpdateDisclosureUi();
            UpdateMiniHudStatus();
            RefreshTaskViews();
            Relayout(positionOnScreen: true);

            Shown += async delegate
            {
                _runtimeStarted = true;
                _hooks.Start();
                SyncHandsFreeRuntime();
                RefreshLinkStatusAsync();
                if (_settings.AutoCheckUpdates)
                {
                    ScheduleStartupUpdateCheck();
                }

                if (_wasFreshInstall && !_settings.Onboarded)
                {
                    ShowOnboardingModal();
                }

                if (EnsureDisclosureConsent(includeLive: false))
                {
                    await StartBrainAndConnectAsync();
                }
                else
                {
                    UpdateBrainStatus("Consent needed");
                }
            };
        }

        private FreefallButton MakeQuietHeaderIconBtn(FreefallIconGlyph icon, int x, string tip)
        {
            var b = new FreefallButton
            {
                Icon = icon,
                IconSize = 13,
                Location = new Point(x, 8),
                Size = new Size(24, 24),
                CornerRadius = 6,
                FillColor = Color.Transparent,
                TextColor = FreefallTheme.Ink2
            };
            _toolTip.SetToolTip(b, tip);
            return b;
        }

        private void LayoutHeaderStatus()
        {
            int textW = TextRenderer.MeasureText(_statusLabel.Text ?? "", _statusLabel.Font).Width;
            int rightEdge = _quickActionsBtn.Left - 8;
            int labelLeft = Math.Max(114, rightEdge - textW);
            _statusLabel.Location = new Point(labelLeft, 12);
            _statusDotPanel.Location = new Point(labelLeft - 11, 16);
        }

        private void UpdateAskSubmitStyle()
        {
            bool hasText = !string.IsNullOrWhiteSpace(_promptBox.Text);
            _askBtn.FillColor = hasText ? FreefallTheme.Canopy : Color.Transparent;
            _askBtn.TextColor = hasText ? Color.White : FreefallTheme.Ink3;
        }

        private void ApplySettingsToRuntime()
        {
            FreefallTheme.VisibleToCapture = _settings.LetModelSeeFreefall;
            _overlay.Buddy.ShowBuddy = _settings.ShowBuddy;
            _overlay.Buddy.FollowPointer = _settings.FollowCursor;
            _overlay.ShareUserInkWithAi = _settings.ShareUserInk;
            _overlay.SetVisibleToCapture(_settings.LetModelSeeFreefall);
            if (_penDock != null && !_penDock.IsDisposed)
            {
                _penDock.SetVisibleToCapture(_settings.LetModelSeeFreefall);
            }
            if (_explainCard != null && !_explainCard.IsDisposed)
            {
                _explainCard.SetVisibleToCapture(_settings.LetModelSeeFreefall);
            }
            _overlay.SetPrivateBoundaryLabel(
                string.Equals(_settings.CaptureMode, "app", StringComparison.OrdinalIgnoreCase)
                    ? _settings.PrivateApp
                    : null
            );

            _capturer.ConfigureCapture(_settings.CaptureMode, _settings.PrivateApp);
            _executor.Speed = _settings.Speed ?? "normal";
            _executor.AllowOwnWindowClick = false;

            _client.CaptureDisplayId = _settings.CaptureDisplayId;
            _client.DriveConsent = _settings.DriveConsent;
            _client.Confirmations = _settings.Confirmations;
            _client.CaptureMode = _settings.CaptureMode ?? "screen";
            _client.PrivateApp = _settings.PrivateApp ?? "";
            _client.SetMode(_settings.Mode ?? "auto");

            _hooks.Tolerance = _settings.PointerTolerance ?? "standard";
            _hooks.PttHotkey = SecureConfig.NormalizePttHotkey(_settings.PttHotkey);
            UpdatePttHintUi();

            _voice.TtsEnabled = _settings.TtsEnabled;
            _voice.EngineMode = _settings.VoiceEngine ?? "neural";
            _voice.BrainPort = (_brain != null && _brain.Port > 0)
                ? _brain.Port
                : (_settings.PreferredPort > 0 ? _settings.PreferredPort : NeuralTts.DefaultPort);
            _voice.NeuralVoiceId = NeuralTts.NormalizeVoiceId(_settings.NeuralVoiceId);
            _voice.VoiceName = _settings.VoiceName ?? "";
            _voice.VoiceRate = _settings.VoiceRate;
            string openAiKey;
            _voice.OpenAiApiKey = (_keys != null && _keys.TryGetValue("OPENAI_API_KEY", out openAiKey)) ? openAiKey : "";
            bool elKeyFromEnv;
            _voice.ElevenLabsApiKey = SecureConfig.ResolveElevenLabsApiKey(_keys, _settings, out elKeyFromEnv);
            _voice.ElevenLabsVoiceId = ElevenLabsTts.NormalizeVoiceId(_settings.ElevenLabsVoiceId);
            _voice.ElevenLabsModelId = ElevenLabsTts.NormalizeModelId(_settings.ElevenLabsModelId);
            _sounds.Enabled = _settings.SoundCuesEnabled;
            if (_whiteboard != null && !_whiteboard.IsDisposed)
            {
                _whiteboard.SetDrawSpeed(_settings.BoardDrawSpeed, notify: false);
            }

            _handsFree.Sensitivity = Math.Max(1, Math.Min(10, _settings.VadSensitivity));
            _macros = MacroStore.Load();
            _client.VoiceMacros = _macros;
            if (_settings.FollowUpListenSec <= 0 || _settings.HandsFreeEnabled)
            {
                CancelFollowUpWindow(resetVisuals: true);
            }
            if (_runtimeStarted)
            {
                SyncHandsFreeRuntime();
            }
            if (_handsFreeRow != null)
            {
                UpdateHandsFreeUi();
            }
            if (_trayMiniHudItem != null)
            {
                _trayMiniHudItem.Checked = _settings.ShowMiniHud;
            }
            if (_miniHud != null && !_miniHud.IsDisposed)
            {
                _miniHud.SetVisibleToCapture(_settings.LetModelSeeFreefall);
            }
            SyncMiniHudVisibility();
            UpdateMiniHudStatus();

            if (IsHandleCreated)
            {
                Win32.SetCaptureVisibility(Handle, _settings.LetModelSeeFreefall);
            }
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            SafeUi(() =>
            {
                try { Win32.InvalidateDisplayCache(); } catch { }
                try { _overlay.RebuildDisplays(); } catch { }
                SyncMonitorPill();
                UpdateDisclosureUi();
            });
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e != null && e.Category == UserPreferenceCategory.General &&
                string.Equals(_settings.ThemeMode, "system", StringComparison.OrdinalIgnoreCase))
            {
                SafeUi(ApplyThemeToUi);
            }
        }

        public void ApplyThemeToUi()
        {
            if (IsDisposed || _cleanedUp) return;

            FreefallTheme.AcrylicEnabled = _settings.AcrylicBackdrop;
            FreefallTheme.ApplyTheme(_settings.ThemeMode);

            BackColor = FreefallTheme.Surface;
            ForeColor = FreefallTheme.Ink;

            _header.BackColor = FreefallTheme.Surface;
            _logoPanel.BackColor = FreefallTheme.Surface;
            _brandLabel.ForeColor = FreefallTheme.Ink;
            _brandLabel.BackColor = FreefallTheme.Surface;
            _statusDotPanel.BackColor = FreefallTheme.Surface;
            _statusLabel.ForeColor = FreefallTheme.Ink2;
            _statusLabel.BackColor = FreefallTheme.Surface;
            _quickActionsBtn.TextColor = FreefallTheme.Ink2;
            _settingsBtn.TextColor = FreefallTheme.Ink2;
            _hideBtn.TextColor = FreefallTheme.Ink2;
            UpdatePenButtonStyle();

            _sendingDotPanel.BackColor = FreefallTheme.Surface;
            _sendingLabel.ForeColor = FreefallTheme.Ink2;
            _sendingLabel.BackColor = FreefallTheme.Surface;
            _modelStrip.BackColor = FreefallTheme.Surface;
            _modelPillBtn.FillColor = FreefallTheme.SurfaceSunken;
            _modelPillBtn.TextColor = FreefallTheme.Ink2;
            _modelPillBtn.BorderColor = FreefallTheme.Hairline;
            SyncMonitorPill();
            _clearInkBtn.FillColor = FreefallTheme.CanopySoft;
            _clearInkBtn.TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi;
            _clearInkBtn.BorderColor = Color.FromArgb(110, FreefallTheme.Canopy);

            _updateBanner.FillColor = FreefallTheme.CanopySoft;
            _updateBanner.BorderColor = Color.FromArgb(FreefallTheme.IsLight ? 140 : 120, FreefallTheme.Canopy);
            _updateBannerDot.BackColor = FreefallTheme.CanopySoft;
            _updateBannerDot.Invalidate();
            _updateBannerLabel.BackColor = FreefallTheme.CanopySoft;
            _updateBannerLabel.ForeColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi;
            _updateNowBtn.FillColor = FreefallTheme.Canopy;
            _updateNowBtn.TextColor = Color.White;
            _updateDismissBtn.TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi;

            _askWrap.FillColor = FreefallTheme.SurfaceSunken;
            _askWrap.BorderColor = _promptBox.Focused ? Color.FromArgb(165, FreefallTheme.Canopy) : FreefallTheme.Hairline;
            _promptBox.BackColor = FreefallTheme.SurfaceSunken;
            _promptBox.ForeColor = FreefallTheme.Ink;
            SetMicVisualState(_activeMic != null);
            UpdateAskSubmitStyle();

            _waveformMeter.Invalidate();
            _talkHintRow.BackColor = FreefallTheme.Surface;
            _holdLbl.ForeColor = FreefallTheme.Ink2;
            _holdLbl.BackColor = FreefallTheme.Surface;
            _toTalkLbl.ForeColor = FreefallTheme.Ink2;
            _toTalkLbl.BackColor = FreefallTheme.Surface;
            _instantLbl.ForeColor = FreefallTheme.Ink3;
            _instantLbl.BackColor = FreefallTheme.Surface;
            _talkKeycap.Invalidate();

            _liveRow.BackColor = FreefallTheme.Surface;
            _liveDotPanel.BackColor = FreefallTheme.Surface;
            _liveTitleLabel.ForeColor = FreefallTheme.Ink;
            _liveTitleLabel.BackColor = FreefallTheme.Surface;
            _liveAddKeyBtn.TextColor = FreefallTheme.CanopyDark;
            _liveSubLabel.BackColor = FreefallTheme.Surface;
            UpdateLiveUi();

            _handsFreeRow.BackColor = FreefallTheme.Surface;
            _handsFreeDotPanel.BackColor = FreefallTheme.Surface;
            _handsFreeTitleLabel.ForeColor = FreefallTheme.Ink;
            _handsFreeTitleLabel.BackColor = FreefallTheme.Surface;
            _handsFreeSubLabel.BackColor = FreefallTheme.Surface;
            UpdateHandsFreeUi();

            _segPanel.FillColor = FreefallTheme.SurfaceSunken;
            _segPanel.BorderColor = FreefallTheme.Hairline;
            _modeNoteLabel.ForeColor = FreefallTheme.Ink2;
            _modeNoteLabel.BackColor = FreefallTheme.Surface;
            RefreshModePills();

            _nowSep.BackColor = FreefallTheme.Hairline;
            _nowHeader.ForeColor = FreefallTheme.Ink3;
            _nowHeader.BackColor = FreefallTheme.Surface;
            _nowCard.FillColor = FreefallTheme.SurfaceSunken;
            _nowCard.BorderColor = FreefallTheme.Hairline;
            _nowTitleLabel.ForeColor = FreefallTheme.Ink;
            _nowTitleLabel.BackColor = FreefallTheme.SurfaceSunken;
            _nowElapsedLabel.ForeColor = FreefallTheme.Ink2;
            _nowElapsedLabel.BackColor = FreefallTheme.SurfaceSunken;
            _nowStopBtn.DotColor = FreefallTheme.Cutaway;
            _nowStopBtn.FillColor = FreefallTheme.Surface;
            _nowStopBtn.TextColor = FreefallTheme.Ink;
            _nowStopBtn.BorderColor = FreefallTheme.Hairline;
            UpdateNowPauseButtonStyle();
            _nowStepsPanel.BackColor = FreefallTheme.SurfaceSunken;

            _recentSep.BackColor = FreefallTheme.Hairline;
            _recentHeader.ForeColor = FreefallTheme.Ink3;
            _recentHeader.BackColor = FreefallTheme.Surface;
            _seeAllBtn.TextColor = FreefallTheme.Ink2;
            _taskListPanel.BackColor = FreefallTheme.Surface;

            _mcpStrip.BackColor = FreefallTheme.Surface;
            _mcpLbl.ForeColor = FreefallTheme.Ink3;
            _mcpLbl.BackColor = FreefallTheme.Surface;
            foreach (var kv in _linkBtns)
            {
                bool linked = _linkState.ContainsKey(kv.Key) && _linkState[kv.Key];
                StyleLinkPill(kv.Key, linked);
            }

            _footerSep.BackColor = FreefallTheme.Hairline;
            _footerBar.BackColor = FreefallTheme.Surface;
            _footerHistoryBtn.TextColor = FreefallTheme.Ink2;
            _footerSettingsBtn.TextColor = FreefallTheme.Ink2;
            _footerLogBtn.TextColor = _logExpanded ? FreefallTheme.CanopyDark : FreefallTheme.Ink2;
            UpdateBoardButtonStyle();
            UpdateSnipButtonStyle();
            RefreshFeatureBanner();
            _footerUndoBtn.FillColor = FreefallTheme.CanopySoft;
            _footerUndoBtn.TextColor = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi;
            _footerUndoBtn.BorderColor = Color.FromArgb(110, FreefallTheme.Canopy);
            _footerQuitBtn.TextColor = FreefallTheme.Ink2;

            _logWrap.FillColor = FreefallTheme.SurfaceSunken;
            _logWrap.BorderColor = FreefallTheme.Hairline;
            _logBox.BackColor = FreefallTheme.SurfaceSunken;
            _logBox.ForeColor = FreefallTheme.Ink2;
            if (_logBox.IsHandleCreated) FreefallGfx.ApplyScrollbarTheme(_logBox.Handle);

            if (_trayMenu != null)
            {
                _trayMenu.BackColor = FreefallTheme.SurfaceElevated;
                _trayMenu.ForeColor = FreefallTheme.Ink;
                foreach (ToolStripItem item in _trayMenu.Items)
                {
                    item.BackColor = FreefallTheme.SurfaceElevated;
                    item.ForeColor = FreefallTheme.Ink;
                }
                if (_trayModeMenuItem != null)
                {
                    var dd = _trayModeMenuItem.DropDown as ToolStripDropDownMenu;
                    if (dd != null)
                    {
                        dd.BackColor = FreefallTheme.SurfaceElevated;
                        dd.ForeColor = FreefallTheme.Ink;
                    }
                    foreach (ToolStripItem sub in _trayModeMenuItem.DropDownItems)
                    {
                        sub.BackColor = FreefallTheme.SurfaceElevated;
                        sub.ForeColor = FreefallTheme.Ink;
                    }
                }
            }

            RefreshStatusDotColor();
            UpdateDisclosureUi();
            FreefallGfx.ApplyFormBackdrop(this, _settings.AcrylicBackdrop, FreefallTheme.Hairline, 0.96);

            try { if (_explainCard != null && !_explainCard.IsDisposed) _explainCard.ApplyTheme(_settings.AcrylicBackdrop); } catch { }
            try { if (_penDock != null && !_penDock.IsDisposed) _penDock.ApplyTheme(_settings.AcrylicBackdrop); } catch { }
            try { if (_miniHud != null && !_miniHud.IsDisposed) _miniHud.ApplyTheme(_settings.AcrylicBackdrop); } catch { }
            try { if (_overlay != null) _overlay.RefreshTheme(); } catch { }

            Invalidate(true);
        }

        private void RefreshStatusDotColor()
        {
            string display = _currentBrainLabel == "Listening" ? "Ready" : (_currentBrainLabel ?? "Idle");
            if (display == "Ready") _statusDotColor = FreefallTheme.Landed;
            else if (display.Contains("Listen") || display.Contains("Think") || display.Contains("Work") || display.Contains("Transcrib"))
                _statusDotColor = FreefallTheme.Canopy;
            else if (display.Contains("Wait") || display.Contains("Pause") || display.Contains("Start") || display.Contains("Connect") || display.Contains("Consent"))
                _statusDotColor = FreefallTheme.Hold;
            else _statusDotColor = FreefallTheme.Cutaway;
            _statusDotPanel.Invalidate();
        }

        private void SyncUiTimer()
        {
            bool active = _activeTask != null && (_activeTask.State == "active" || _activeTask.State == "queued");
            if (active && !_uiTimer.Enabled)
            {
                _uiTimer.Start();
            }
            else if (!active && _uiTimer.Enabled)
            {
                _uiTimer.Stop();
            }
        }

        private void RefreshClearInkVisibility()
        {
            bool hasMarks = _overlay != null && _overlay.MarkCount > 0;
            if (_clearInkShown != hasMarks || _clearInkBtn.Visible != hasMarks)
            {
                _clearInkShown = hasMarks;
                _clearInkBtn.Visible = hasMarks;
                LayoutModelStrip();
            }
        }

        private void Relayout(bool positionOnScreen = false)
        {
            int y = _header.Bottom + 2;

            // 2. Full-width Disclosure (1-2 lines, NEVER truncates!)
            Size discMeasured = TextRenderer.MeasureText(
                _sendingLabel.Text ?? "",
                _sendingLabel.Font,
                new Size(InnerWidth - 12, 60),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPadding
            );
            int discH = Math.Max(16, Math.Min(36, discMeasured.Height + 2));
            _sendingDotPanel.Location = new Point(Pad, y + 4);
            _sendingLabel.Location = new Point(Pad + 12, y);
            _sendingLabel.Size = new Size(InnerWidth - 12, discH);
            y += discH + 6;

            // Compact Model Pill + Monitor Pill (+ contextual Clear Ink right-aligned)
            LayoutModelStrip();
            _modelStrip.Location = new Point(Pad, y);
            y += _modelStrip.Height + 8;

            // Optional sleek GitHub Update Banner (zero overlap with Ask box or Mode bar)
            if (_updateBannerShown)
            {
                _updateBanner.Location = new Point(Pad, y);
                y += _updateBanner.Height + 8;
            }

            // Optional Live Feature Banner (Snip ready / Watch & Notify / Routine Recording)
            if (_featureBannerShown)
            {
                _featureBanner.Location = new Point(Pad, y);
                y += _featureBanner.Height + 7;
            }

            // 3. Ask field + optional waveform meter + talk hint
            _askWrap.Location = new Point(Pad, y);
            y += _askWrap.Height;
            if (_meterVisible)
            {
                _waveformMeter.Location = new Point(Pad, y + 4);
                y += _waveformMeter.Height + 5;
            }
            _talkHintRow.Location = new Point(Pad, y + 6);
            y += 6 + _talkHintRow.Height + 10;

            // 4. Borderless Live row + compact Hands-Free (VAD) row
            _liveRow.Location = new Point(Pad, y);
            y += _liveRow.Height + 3;
            _handsFreeRow.Location = new Point(Pad, y);
            y += _handsFreeRow.Height + 7;

            // 5. Mode segments + dynamic note
            _segPanel.Location = new Point(Pad, y);
            y += _segPanel.Height + 6;

            Size noteMeasured = TextRenderer.MeasureText(
                _modeNoteLabel.Text ?? "",
                _modeNoteLabel.Font,
                new Size(InnerWidth, 60),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPadding
            );
            int noteH = Math.Max(16, Math.Min(34, noteMeasured.Height + 2));
            _modeNoteLabel.Location = new Point(Pad, y);
            _modeNoteLabel.Size = new Size(InnerWidth, noteH);
            y += noteH + 10;

            // 6. Now Card (only when active)
            bool hasNow = _activeTask != null && (_activeTask.State == "active" || _activeTask.State == "queued");
            _nowSep.Visible = hasNow;
            _nowHeader.Visible = hasNow;
            _nowCard.Visible = hasNow;
            if (hasNow)
            {
                _nowSep.Location = new Point(0, y);
                y += 10;
                _nowHeader.Location = new Point(Pad, y);
                y += 17;

                int stepCount = (_activeTask.Steps != null) ? Math.Min(5, _activeTask.Steps.Count) : 0;
                int stepsH = Math.Max(24, stepCount * 24 + 2);
                _nowStepsPanel.Size = new Size(InnerWidth - 20, stepsH);
                _nowCard.Size = new Size(InnerWidth, 38 + stepsH);
                _nowCard.Location = new Point(Pad, y);
                y += _nowCard.Height + 12;
            }

            // 7. Dynamic Compact Recent list
            _recentSep.Location = new Point(0, y);
            y += 10;
            _recentHeader.Location = new Point(Pad, y);
            _seeAllBtn.Location = new Point(PopoverWidth - Pad - _seeAllBtn.Width, y - 1);
            y += 18;

            int recentH = _taskListPanel.PreferredHeight;
            _taskListPanel.Location = new Point(Pad, y);
            _taskListPanel.Size = new Size(InnerWidth, recentH);
            y += recentH + 8;

            // 8. Razor-thin 22px MCP pill strip
            _mcpStrip.Location = new Point(Pad, y);
            y += _mcpStrip.Height + 8;

            // 9. Clean Footer
            _footerSep.Location = new Point(0, y);
            y += 1;
            _footerBar.Location = new Point(0, y);
            y += _footerBar.Height;

            if (_logExpanded)
            {
                _logWrap.Visible = true;
                _logWrap.Location = new Point(Pad, y + 2);
                y += _logWrap.Height + 12;
            }
            else
            {
                _logWrap.Visible = false;
            }

            int oldBottom = Bottom;
            ClientSize = new Size(PopoverWidth, y);

            if (positionOnScreen)
            {
                ApplyInitialPopoverPosition();
            }
            else if (Visible)
            {
                Rectangle work = Screen.FromControl(this).WorkingArea;
                int newTop = Math.Max(work.Top + 12, Math.Min(work.Bottom - Height - 12, oldBottom - Height));
                int newLeft = Math.Max(work.Left + 12, Math.Min(work.Right - Width - 12, Left));
                Location = new Point(newLeft, newTop);
            }
            Invalidate();
        }

        private void ApplyInitialPopoverPosition()
        {
            if (_settings.PopoverX.HasValue && _settings.PopoverY.HasValue)
            {
                Point saved = new Point(_settings.PopoverX.Value, _settings.PopoverY.Value);
                Screen scr = Screen.FromPoint(saved);
                Rectangle work = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
                int x = Math.Max(work.Left + 8, Math.Min(work.Right - Width - 8, saved.X));
                int y = Math.Max(work.Top + 8, Math.Min(work.Bottom - Height - 8, saved.Y));
                Location = new Point(x, y);
                return;
            }
            Rectangle primary = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(primary.Right - Width - 18, primary.Bottom - Height - 18);
        }

        private void SavePopoverPosition()
        {
            try
            {
                Rectangle work = Screen.FromControl(this).WorkingArea;
                int x = Math.Max(work.Left + 8, Math.Min(work.Right - Width - 8, Left));
                int y = Math.Max(work.Top + 8, Math.Min(work.Bottom - Height - 8, Top));
                _settings.PopoverX = x;
                _settings.PopoverY = y;
                SecureConfig.SaveSettings(_settings);
            }
            catch { }
        }

        private void AddLinkPill(string targetKey, string label, int x, int w)
        {
            var b = new FreefallButton
            {
                Text = label,
                DotColor = FreefallTheme.Ink3,
                Location = new Point(x, 1),
                Size = new Size(w, 20),
                CornerRadius = 10,
                FillColor = FreefallTheme.SurfaceSunken,
                TextColor = FreefallTheme.Ink2,
                BorderColor = FreefallTheme.Hairline,
                BorderWidth = 0.9f,
                Font = new Font("Segoe UI", 7.5f),
                Tag = label
            };
            b.Click += delegate { ToggleLinkAsync(targetKey); };
            _toolTip.SetToolTip(b, "Click to link or unlink Updraft MCP with " + label);
            _linkBtns[targetKey] = b;
            _linkState[targetKey] = false;
            _mcpStrip.Controls.Add(b);
        }

        private void RefreshLinkStatusAsync()
        {
            Task.Run(() =>
            {
                try
                {
                    string raw = _brain.RunLinkCommand("status --json");
                    var data = _json.Deserialize<Dictionary<string, object>>(raw);
                    if (data == null) return;
                    SafeUi(() =>
                    {
                        foreach (var kv in _linkBtns)
                        {
                            bool linked = false;
                            if (data.ContainsKey(kv.Key))
                            {
                                var entry = data[kv.Key] as Dictionary<string, object>;
                                if (entry != null && entry.ContainsKey("linked") && entry["linked"] is bool)
                                    linked = (bool)entry["linked"];
                            }
                            _linkState[kv.Key] = linked;
                            StyleLinkPill(kv.Key, linked);
                        }
                    });
                }
                catch { }
            });
        }

        private void ToggleLinkAsync(string targetKey)
        {
            bool currentlyLinked = _linkState.ContainsKey(targetKey) && _linkState[targetKey];
            string args = targetKey + (currentlyLinked ? " --unlink --json" : " --json");
            AddStatusNote((currentlyLinked ? "Unlinking " : "Linking ") + targetKey + " MCP...");
            Task.Run(() =>
            {
                try
                {
                    string raw = _brain.RunLinkCommand(args);
                    AppendLog("[link] " + raw);
                    RefreshLinkStatusAsync();
                    SafeUi(() => AddStatusNote((currentlyLinked ? "Unlinked " : "Linked ") + targetKey + " MCP."));
                }
                catch (Exception ex)
                {
                    AppendLog("[link err] " + ex.Message);
                }
            });
        }

        private void StyleLinkPill(string key, bool linked)
        {
            FreefallButton b;
            if (!_linkBtns.TryGetValue(key, out b)) return;
            b.DotColor = linked ? FreefallTheme.Landed : FreefallTheme.Ink3;
            b.FillColor = linked ? FreefallTheme.LandedSoft : FreefallTheme.SurfaceSunken;
            b.TextColor = linked ? FreefallTheme.Landed : FreefallTheme.Ink2;
            b.BorderColor = linked ? Color.FromArgb(FreefallTheme.IsLight ? 140 : 115, FreefallTheme.Landed) : FreefallTheme.Hairline;
        }

        private void TogglePenDock()
        {
            if (_penDock.Visible)
            {
                _penDock.Hide();
                _overlay.SetPenTool(PenTool.Cursor);
            }
            else
            {
                _penDock.Show();
                _penDock.BringToFront();
                if (_overlay.ActiveTool == PenTool.Cursor)
                {
                    _overlay.SetPenTool(PenTool.Highlighter);
                }
            }
            UpdatePenButtonStyle();
            RefreshClearInkVisibility();
        }

        private void UpdatePenButtonStyle()
        {
            bool active = _penDock.Visible && _overlay.ActiveTool != PenTool.Cursor;
            _penBtn.FillColor = active ? FreefallTheme.Canopy : Color.Transparent;
            _penBtn.TextColor = active ? Color.White : FreefallTheme.Ink2;
        }

        private void ToggleWhiteboard()
        {
            if (_whiteboard == null || _whiteboard.IsDisposed) return;
            _whiteboard.ToggleVisibility();
            UpdateBoardButtonStyle();
        }

        private void UpdateBoardButtonStyle()
        {
            if (_footerBoardBtn == null) return;
            bool open = _whiteboard != null && !_whiteboard.IsDisposed && _whiteboard.Visible;
            if (open)
            {
                Color accent = FreefallTheme.Sky;
                _footerBoardBtn.FillColor = Color.FromArgb(FreefallTheme.IsLight ? 28 : 42, accent);
                _footerBoardBtn.TextColor = FreefallTheme.IsLight ? Color.FromArgb(255, 0x03, 0x69, 0xA1) : accent;
                _footerBoardBtn.BorderColor = Color.FromArgb(140, accent);
            }
            else
            {
                _footerBoardBtn.FillColor = FreefallTheme.SurfaceSunken;
                _footerBoardBtn.TextColor = FreefallTheme.Ink2;
                _footerBoardBtn.BorderColor = FreefallTheme.Hairline;
            }
        }

        private BoardStepContext BuildActiveBoardContext()
        {
            try
            {
                if (_whiteboard != null && !_whiteboard.IsDisposed && _whiteboard.Visible && _whiteboard.HasSteps)
                {
                    return _whiteboard.GetActiveStepContext(_clarifyTurnActive);
                }
                if (_explainCard != null && !_explainCard.IsDisposed && _explainCard.Visible)
                {
                    return _explainCard.GetActiveStepContext(_clarifyTurnActive);
                }
            }
            catch { }
            return null;
        }

        private void PushBoardContextAsync(BoardStepContext overrideCtx = null)
        {
            if (!_client.IsConnected) return;
            _client.PushClientStateNowAsync(overrideCtx).ContinueWith(
                t => { if (t.Exception != null) { } },
                TaskContinuationOptions.OnlyOnFaulted
            );
        }

        private void ClearClarifyTurnState(bool disarmBoard)
        {
            _clarifyTurnActive = false;
            _clarifyFromBoard = false;
            _clarifyFromGuideCard = false;
            _boardClarifyMicActive = false;
            _walkthrough.DisarmClarificationInsert();
            SafeUi(() =>
            {
                if (_whiteboard != null && !_whiteboard.IsDisposed)
                {
                    _whiteboard.SetClarifyMicRecording(false);
                    if (disarmBoard)
                    {
                        _whiteboard.DisarmClarificationInsert();
                    }
                    else
                    {
                        _whiteboard.SetClarifyBusy(false);
                    }
                }
                if (_explainCard != null && !_explainCard.IsDisposed)
                {
                    _explainCard.SetClarifyBusy(false);
                }
            });
        }

        private static bool IsNavigationVoiceCommand(string text)
        {
            string s = (text ?? "").Trim().ToLowerInvariant().TrimEnd('.', '!', '?', ',');
            if (string.IsNullOrEmpty(s)) return false;
            return s == "next" || s == "next step" || s == "continue" || s == "go on" || s == "keep going" ||
                   s == "back" || s == "go back" || s == "previous" || s == "previous step" ||
                   s == "repeat" || s == "replay" || s == "say that again" ||
                   s == "got it" || s == "done" || s == "dismiss" || s == "close" || s == "thanks" || s == "thank you";
        }

        private async void OnWhiteboardClarifySubmitted(string question)
        {
            if (string.IsNullOrWhiteSpace(question)) return;
            if (_whiteboard == null || _whiteboard.IsDisposed) return;
            _clarifyTurnActive = true;
            _clarifyFromBoard = true;
            _clarifyFromGuideCard = false;
            _whiteboardSessionActive = true;
            _whiteboard.ArmClarificationInsert();
            _whiteboard.SetClarifyBusy(true);
            await SubmitPromptTextAsync(question.Trim(), null, allowMacroExpand: false, isBoardClarify: true, isGuideClarify: false);
        }

        private void OnWhiteboardClarifyMicDown()
        {
            _boardClarifyMicActive = true;
            StartPushToTalk(fromBoardClarifyMic: true);
        }

        private void OnWhiteboardClarifyMicUp()
        {
            StopPushToTalk();
        }

        private async void OnExplainCardClarifyRequested(string question)
        {
            if (string.IsNullOrWhiteSpace(question)) return;
            if (_explainCard == null || _explainCard.IsDisposed) return;
            bool isGuideWalkthroughOrGuideAnswer =
                _walkthrough.IsActive ||
                string.Equals(EffectiveTurnMode, "guide", StringComparison.OrdinalIgnoreCase);
            if (!isGuideWalkthroughOrGuideAnswer)
            {
                // Answering a Drive-mode clarifying question (e.g. "Excel IP sheet"):
                // do NOT tag as a Guide step clarification so Auto/Drive keeps driving!
                _clarifyTurnActive = false;
                _clarifyFromBoard = false;
                _clarifyFromGuideCard = false;
                _explainCard.SetClarifyBusy(false);
                _explainCard.Hide();
                await SubmitPromptTextAsync(question.Trim(), null, allowMacroExpand: false, isBoardClarify: false, isGuideClarify: false);
                return;
            }
            _clarifyTurnActive = true;
            _clarifyFromBoard = false;
            _clarifyFromGuideCard = true;
            _explainCard.SetClarifyBusy(true);
            await SubmitPromptTextAsync(question.Trim(), null, allowMacroExpand: false, isBoardClarify: false, isGuideClarify: true);
        }

        private async void OnExplainCardFixRequested()
        {
            if (IsDisposed || _cleanedUp) return;
            if (_explainCard != null && !_explainCard.IsDisposed)
            {
                _explainCard.Hide();
            }
            bool ok = await EnsureModeAsync("drive");
            if (!ok) return;
            await SubmitPromptTextAsync("Go ahead and apply the fix you just found", null, allowMacroExpand: false);
        }

        private void OnWhiteboardDrawSpeedChanged(double speed)
        {
            _settings.BoardDrawSpeed = SecureConfig.NormalizeBoardDrawSpeed(speed);
            try { SecureConfig.SaveSettings(_settings); } catch { }
        }

        internal static bool ShouldOfferFixAction(string answerText)
        {
            if (string.IsNullOrWhiteSpace(answerText)) return false;
            string low = answerText.ToLowerInvariant();
            string[] cues = new[]
            {
                "bug", "issue", "error", "css", "overflow", "flex", "fix", "broken",
                "missing", "syntax", "exception", "crash", "misaligned", "clipped",
                "typo", "invalid", "failed", ".css", ".js", ".ts", ".py", ".cs", ".html",
                "style", "layout", "line ", "change ", "replace ", "add `"
            };
            for (int i = 0; i < cues.Length; i++)
            {
                if (low.IndexOf(cues[i], StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        private void OnWhiteboardStepActivated(int stepIndex, string narration)
        {
            SafeUi(() =>
            {
                if (!string.IsNullOrWhiteSpace(narration))
                {
                    _sounds.PlayStep();
                    _voice.Speak(narration, interrupt: true);
                }
                // Sync paired on-screen GuideWalkthrough highlights if any exist for this step
                var snap = _walkthrough.JumpToStep(stepIndex);
                if (snap != null && snap.Step != null && snap.Step.Marks.Count > 0)
                {
                    _overlay.ReplaceAiMarks(snap.Step.Marks, snap.StepBadgeText);
                    if (snap.Step.FocusPoint.HasValue)
                    {
                        _overlay.Buddy.FlyTo(snap.Step.FocusPoint.Value, true);
                    }
                    RefreshClearInkVisibility();
                }
                PushBoardContextAsync();
            });
        }

        private void OnExecutorWhiteboardCommand(WhiteboardCommand cmd)
        {
            if (cmd == null) return;
            // Set synchronously BEFORE SafeUi/BeginInvoke so subsequent `say` events
            // arriving on the WebSocket thread ALWAYS see the active board session in strict order!
            _whiteboardSessionActive = true;
            bool isClarify = string.Equals(cmd.Verb, "wb_clarify", StringComparison.OrdinalIgnoreCase);
            bool isOpen = string.Equals(cmd.Verb, "wb_open", StringComparison.OrdinalIgnoreCase);
            if (isClarify)
            {
                _clarifyTurnActive = true;
                _clarifyFromBoard = true;
                _clarifyFromGuideCard = false;
            }
            else if (isOpen)
            {
                _clarifyTurnActive = false;
                _clarifyFromBoard = false;
                _clarifyFromGuideCard = false;
            }
            SafeUi(() =>
            {
                if (_whiteboard == null || _whiteboard.IsDisposed) return;
                if (isOpen || isClarify)
                {
                    _explainCard.Hide();
                    SyncWalkthroughState(true);
                }
                _whiteboard.ExecuteCommand(cmd);
                UpdateBoardButtonStyle();
            });
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _executor.OwnWindowHandle = Handle;
            Win32.SetCaptureVisibility(Handle, _settings.LetModelSeeFreefall);
            FreefallGfx.ApplyFormBackdrop(this, _settings.AcrylicBackdrop, FreefallTheme.Hairline, 0.96);
            try
            {
                _whiteboardHotkeyRegistered = RegisterHotKey(Handle, HOTKEY_ID_WHITEBOARD, MOD_CONTROL | MOD_SHIFT, VK_B);
            }
            catch { }
            try
            {
                _snipHotkeyRegistered = RegisterHotKey(Handle, HOTKEY_ID_SNIP, MOD_CONTROL | MOD_SHIFT, VK_S);
            }
            catch { }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.K))
            {
                OpenQuickActionsMenu();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Shift | Keys.B))
            {
                ToggleWhiteboard();
                return true;
            }
            if (keyData == (Keys.Control | Keys.Shift | Keys.S))
            {
                TriggerSnipToAsk();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID_WHITEBOARD)
            {
                ToggleWhiteboard();
                return;
            }
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID_SNIP)
            {
                TriggerSnipToAsk();
                return;
            }
            if (m.Msg == Win32.WM_ACTIVATE)
            {
                int state = m.WParam.ToInt32() & 0xFFFF;
                if (state != Win32.WA_INACTIVE && m.LParam != IntPtr.Zero)
                {
                    Win32.RecordExternalWindow(m.LParam, OwnPid);
                }
            }
            if (Program.ActivateMessageId != 0 && m.Msg == Program.ActivateMessageId)
            {
                ShowAndActivatePopover();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!IsWin11OrNewer)
            {
                using (var pen = new Pen(FreefallTheme.Hairline, 1.2f))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        private void DragWindowMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Point before = Location;
                Win32.ReleaseCapture();
                Win32.SendMessage(Handle, 0xA1, new IntPtr(2), IntPtr.Zero);
                if (Location != before)
                {
                    SavePopoverPosition();
                }
            }
        }

        private bool IsAgentActive()
        {
            return _liveOn ||
                   _activeMic != null ||
                   _followUpListening ||
                   _activeTask != null ||
                   _client.IsBusy ||
                   _currentBrainLabel == "Working" ||
                   _currentBrainLabel == "Thinking" ||
                   _currentBrainLabel == "Listening (mic)";
        }

        private void RefreshExternalDisplay()
        {
            try
            {
                Win32.RecordForegroundExternalWindow(OwnPid);
                int extId = Win32.ForegroundExternalDisplayId(OwnPid);
                if (extId > 0)
                {
                    _capturer.LastExternalDisplayId = extId;
                }
            }
            catch { }
        }

        private void ShowAndActivatePopover()
        {
            RefreshExternalDisplay();
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            try
            {
                Screen scr = Screen.FromControl(this);
                Rectangle work = scr != null
                    ? scr.WorkingArea
                    : (Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1280, 720));
                int maxX = Math.Max(work.Left + 8, work.Right - Width - 8);
                int maxY = Math.Max(work.Top + 8, work.Bottom - Height - 8);
                int cx = Math.Max(work.Left + 8, Math.Min(maxX, Left));
                int cy = Math.Max(work.Top + 8, Math.Min(maxY, Top));
                if (cx != Left || cy != Top)
                {
                    Location = new Point(cx, cy);
                }
            }
            catch { }
            Show();
            BringToFront();
            Activate();
            try
            {
                if (IsHandleCreated)
                {
                    if (Win32.IsIconic(Handle)) Win32.ShowWindow(Handle, Win32.SW_RESTORE);
                    Win32.BringWindowToTop(Handle);
                    Win32.SetForegroundWindow(Handle);
                }
            }
            catch { }

            bool activatedOwnedModal = false;
            try
            {
                Form[] owned = OwnedForms;
                if (owned != null)
                {
                    for (int i = 0; i < owned.Length; i++)
                    {
                        Form child = owned[i];
                        if (child != null && !child.IsDisposed && child.Visible)
                        {
                            if (child.WindowState == FormWindowState.Minimized)
                            {
                                child.WindowState = FormWindowState.Normal;
                            }
                            child.BringToFront();
                            child.Activate();
                            if (child.IsHandleCreated)
                            {
                                if (Win32.IsIconic(child.Handle)) Win32.ShowWindow(child.Handle, Win32.SW_RESTORE);
                                Win32.BringWindowToTop(child.Handle);
                                Win32.SetForegroundWindow(child.Handle);
                            }
                            activatedOwnedModal = true;
                        }
                    }
                }
            }
            catch { }

            RefreshClearInkVisibility();
            if (!activatedOwnedModal)
            {
                try { _promptBox.Focus(); } catch { }
            }
        }

        private void TogglePopoverVisibility()
        {
            if (Visible && WindowState != FormWindowState.Minimized)
            {
                Hide();
                return;
            }
            ShowAndActivatePopover();
        }

        private void SyncWalkthroughState(bool active)
        {
            _client.WalkthroughActive = active;
            if (!_client.IsConnected) return;
            _client.SendWalkthroughStateAsync(active).ContinueWith(
                t => { if (t.Exception != null) { } },
                TaskContinuationOptions.OnlyOnFaulted
            );
        }

        private void UpdateDisclosureUi()
        {
            var recipients = DisclosureHelper.ResolveRecipients(_settings, _keys, _liveOn);
            bool active = _client.IsConnected && (IsAgentActive() || _liveOn);
            string indicator = DisclosureHelper.IndicatorText(_settings.CaptureMode, _settings.PrivateApp, recipients, active);
            string menuTitle = DisclosureHelper.MenuBarTitle(_settings.CaptureMode, _settings.PrivateApp, recipients, active);
            string targetDesc = _capturer.DescribeActiveCaptureTarget(_settings.CaptureDisplayId);

            string displayLabel = indicator;
            if (_settings.CaptureMode != "app" && (_settings.CaptureDisplayId > 0 || _settings.CaptureDisplayId == -1) && !string.IsNullOrWhiteSpace(targetDesc))
            {
                displayLabel = targetDesc + " \u00B7 " + indicator;
            }
            string sendingTip = string.IsNullOrWhiteSpace(targetDesc)
                ? indicator
                : (indicator + " (" + targetDesc + ")");

            bool textChanged = _sendingLabel.Text != displayLabel;
            _sendingLabel.Text = displayLabel;
            _toolTip.SetToolTip(_sendingLabel, sendingTip);
            _toolTip.SetToolTip(_sendingDotPanel, sendingTip);
            _sendingDotColor = active ? FreefallTheme.Canopy : (recipients.Count == 0 ? FreefallTheme.Landed : FreefallTheme.Ink3);
            _sendingDotPanel.Invalidate();
            if (textChanged)
            {
                Relayout(positionOnScreen: false);
            }

            // Update dynamic tray icon + tooltip
            bool trayActive = IsAgentActive();
            if (trayActive != _lastTrayActive)
            {
                _lastTrayActive = trayActive;
                var nextIcon = DropIconFactory.CreateIcon(trayActive);
                var old = _trayIcon;
                _trayIcon = nextIcon;
                _tray.Icon = _trayIcon;
                if (old != null) old.Dispose();
            }

            string trayTip = _client.IsConnected
                ? ("Updraft: " + menuTitle)
                : "Updraft \u2014 Talk, it clicks or explains on screen";
            _tray.Text = ClampTrayText(trayTip);
        }

        private static string ClampTrayText(string text)
        {
            string s = text ?? "Updraft";
            if (s.Length <= 63) return s;
            return s.Substring(0, 60) + "...";
        }

        private bool EnsureDisclosureConsent(bool includeLive)
        {
            var recipients = DisclosureHelper.ResolveRecipients(_settings, _keys, includeLive);
            if (!DisclosureHelper.NeedsConsent(_settings, recipients))
            {
                return true;
            }
            var unaccepted = DisclosureHelper.UnacceptedRecipients(_settings, recipients);
            using (var dlg = new ShareConsentDialog(_settings, recipients, unaccepted))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    ApplySettingsToRuntime();
                    UpdateDisclosureUi();
                    return true;
                }
            }
            return false;
        }

        private async Task StartBrainAndConnectAsync()
        {
            if (_restarting) return;
            _restarting = true;
            try
            {
                UpdateDisclosureUi();
                UpdateBrainStatus("Starting...");
                bool started = await _brain.StartAsync(_settings, _keys);
                if (!started)
                {
                    UpdateBrainStatus("Error");
                    return;
                }
                if (_brain.Port > 0)
                {
                    _voice.BrainPort = _brain.Port;
                }
                _voice.NeuralVoiceId = NeuralTts.NormalizeVoiceId(_settings.NeuralVoiceId);
                UpdateBrainStatus("Connecting...");
                _client.VoiceMacros = _macros;
                await _client.ConnectAsync(
                    _brain.WsUrl,
                    _settings.Mode,
                    _settings.DriveConsent,
                    _settings.Confirmations,
                    _settings.CaptureMode,
                    _settings.PrivateApp
                );
                UpdateBrainStatus("Ready");
                await SyncWakeWordClientStateAsync(_settings.HandsFreeEnabled && _settings.WakeWordOnly);
                UpdateDisclosureUi();
                AddStatusNote("Connected (" + _settings.Provider + ", " + _settings.Mode + ")");
            }
            catch (Exception ex)
            {
                AppendLog("[connect error] " + ex.Message);
                UpdateBrainStatus("Offline");
            }
            finally
            {
                _restarting = false;
            }
        }

        private async void SelectModeAsync(string mode)
        {
            await EnsureModeAsync(mode);
        }

        private async Task<bool> EnsureModeAsync(string mode)
        {
            string norm = (mode ?? "").Trim().ToLowerInvariant();
            if (norm != "auto" && norm != "guide" && norm != "dry-run" && norm != "background" && norm != "drive")
            {
                return true;
            }
            if (string.Equals(_settings.Mode, norm, StringComparison.OrdinalIgnoreCase))
            {
                if (norm == "auto" && !_settings.DriveConsent)
                {
                    await PromptEnableAutoDriveConsentAsync();
                }
                return true;
            }
            if (norm == "auto" && !_settings.DriveConsent && !_autoConsentPrompted)
            {
                _autoConsentPrompted = true;
                var res = MessageBox.Show(
                    "Auto mode uses Guide for questions and explanations, and can use Drive for action commands " +
                    "(moving your mouse, clicking, and pressing shortcuts).\n" +
                    "Moving your mouse, pressing any key, or pressing Esc twice stops Drive immediately.\n\n" +
                    "Allow Auto mode to use Drive for action commands?\n" +
                    "(Choose No to still use Auto mode safely via Background / Dry-run.)",
                    "Allow Auto Mode Drive Actions",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question
                );
                if (res == DialogResult.Yes)
                {
                    _settings.DriveConsent = true;
                }
            }
            else if (norm == "drive" && !_settings.DriveConsent)
            {
                var res = MessageBox.Show(
                    "Drive mode lets Updraft move your real mouse and type into apps.\n" +
                    "Moving your mouse, pressing any key, or pressing Esc twice stops it immediately.\n\n" +
                    "Enable Drive mode?",
                    "Allow Updraft Drive Mode",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning
                );
                if (res != DialogResult.Yes) return false;
                _settings.DriveConsent = true;
            }
            _settings.Mode = norm;
            _activeTurnMode = null;
            _activeTurnReason = null;
            _client.DriveConsent = _settings.DriveConsent;
            _client.SetMode(norm);
            SecureConfig.SaveSettings(_settings);
            if (norm != "guide" && norm != "auto" && _walkthrough.IsActive)
            {
                AcknowledgeAndDismissGuide();
            }
            RefreshModePills();
            Relayout(positionOnScreen: false);

            if (_brain.IsRunning)
            {
                try
                {
                    _client.VoiceMacros = _macros;
                    if (_client.IsConnected)
                    {
                        // Update mode in-place over the existing WebSocket so conversation memory
                        // (recent_history & guide_history) is preserved across mode switches!
                        await _client.SendClientStateAsync();
                    }
                    else
                    {
                        await _client.ConnectAsync(
                            _brain.WsUrl,
                            _settings.Mode,
                            _settings.DriveConsent,
                            _settings.Confirmations,
                            _settings.CaptureMode,
                            _settings.PrivateApp
                        );
                    }
                    AddStatusNote("Mode -> " + norm);
                }
                catch (Exception ex)
                {
                    AppendLog("[mode switch error] " + ex.Message);
                }
            }
            return true;
        }

        private static string FormatModeDisplayName(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant();
            if (m == "auto") return "Auto";
            if (m == "guide") return "Guide";
            if (m == "dry-run") return "Dry-run";
            if (m == "background") return "Background";
            if (m == "drive") return "Drive";
            return string.IsNullOrEmpty(mode) ? "Guide" : mode;
        }

        private static Color SemanticColorForMode(string modeKey)
        {
            if (modeKey == "drive") return FreefallTheme.Hold;
            if (modeKey == "guide") return FreefallTheme.CanopyDark;
            if (modeKey == "background") return FreefallTheme.Landed;
            if (modeKey == "auto") return FreefallTheme.Canopy;
            return FreefallTheme.SkyDark;
        }

        private async Task<bool> PromptEnableAutoDriveConsentAsync()
        {
            if (_settings.DriveConsent) return true;
            _autoConsentPrompted = true;
            var res = MessageBox.Show(
                "Updraft needs Drive permission to click and type directly in your apps.\n" +
                "Moving your mouse, pressing any key, or pressing Esc twice stops it immediately.\n\n" +
                "Allow Updraft to click and type in Drive mode?",
                "Allow Updraft to Click & Type",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question
            );
            if (res == DialogResult.Yes)
            {
                _settings.DriveConsent = true;
                _client.DriveConsent = true;
                SecureConfig.SaveSettings(_settings);
                RefreshModePills();
                Relayout(positionOnScreen: false);
                try
                {
                    if (_client.IsConnected) await _client.SendClientStateAsync();
                }
                catch { }
                if (Win32.IsForegroundOwnProcess(OwnPid))
                {
                    Win32.FocusExternalWindow(OwnPid, Win32.LastExternalHwnd);
                }
                AddStatusNote("Drive clicking & typing enabled for Auto mode");
                return true;
            }
            return false;
        }

        private void OnModeRouted(string routedMode, string reason)
        {
            string norm = (routedMode ?? "guide").Trim().ToLowerInvariant();
            _activeTurnMode = norm;
            _activeTurnReason = (reason ?? "").Trim();
            if (_activeTurnReason.IndexOf("escalated", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _taskWasEscalated = true;
            }
            SafeUi(() =>
            {
                if (norm != "guide" && _walkthrough.IsActive)
                {
                    AcknowledgeAndDismissGuide();
                }
                RefreshModePills();
                Relayout(positionOnScreen: false);
                if (string.Equals(_settings.Mode, "auto", StringComparison.OrdinalIgnoreCase) &&
                    !_settings.DriveConsent &&
                    !_autoConsentPrompted &&
                    _activeTurnReason.IndexOf("no drive consent", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var ignored = PromptEnableAutoDriveConsentAsync();
                }
            });
        }

        private void RefreshModePills()
        {
            string curMode = string.IsNullOrWhiteSpace(_settings.Mode) ? "auto" : _settings.Mode.Trim().ToLowerInvariant();
            string activeRouted = _activeTurnMode;
            foreach (var kv in _modeButtons)
            {
                bool active = string.Equals(kv.Key, curMode, StringComparison.OrdinalIgnoreCase);
                Color semantic = (kv.Key == "auto" && !string.IsNullOrEmpty(activeRouted))
                    ? SemanticColorForMode(activeRouted)
                    : SemanticColorForMode(kv.Key);

                kv.Value.FillColor = active ? FreefallTheme.SurfaceElevated : Color.Transparent;
                kv.Value.BorderColor = active ? FreefallTheme.Hairline : Color.Transparent;
                kv.Value.BorderWidth = active ? 0.9f : 0f;
                kv.Value.TextColor = active ? FreefallTheme.Ink : FreefallTheme.Ink2;
                kv.Value.Font = active ? _modeActiveFont : _modeRegularFont;
                kv.Value.DotColor = active ? semantic : Color.Transparent;
                kv.Value.AccentBarColor = active ? (Color?)Color.FromArgb(195, semantic) : null;
            }
            foreach (var kv in _trayModeItems)
            {
                kv.Value.Checked = string.Equals(kv.Key, curMode, StringComparison.OrdinalIgnoreCase);
            }

            if (curMode == "auto" && !string.IsNullOrEmpty(activeRouted))
            {
                string prettyMode = FormatModeDisplayName(activeRouted);
                string reason = _activeTurnReason;
                _modeNoteLabel.Text = string.IsNullOrEmpty(reason)
                    ? ("Auto \u2192 " + prettyMode)
                    : ("Auto \u2192 " + prettyMode + " (" + reason + ")");
                UpdateMiniHudStatus();
                return;
            }

            bool isDemo = (_settings.Provider ?? "").StartsWith("fake:", StringComparison.OrdinalIgnoreCase);
            if (isDemo && curMode != "guide")
            {
                _modeNoteLabel.Text = "The Demo model always runs as a dry run (or Guide): it plans and clicks nothing.";
                UpdateMiniHudStatus();
                return;
            }
            if (curMode == "auto" && !_settings.DriveConsent)
            {
                _modeNoteLabel.Text = "Auto mode \u2014 Guide for questions. Click Auto or Drive to enable clicking & typing.";
                UpdateMiniHudStatus();
                return;
            }
            string note;
            if (ModeNotes.TryGetValue(curMode, out note))
            {
                _modeNoteLabel.Text = note;
            }
            UpdateMiniHudStatus();
        }

        internal bool VerifyModeSegments(out string detail)
        {
            string[] expected = new[] { "auto", "guide", "dry-run", "background", "drive" };
            if (_modeButtons.Count != expected.Length)
            {
                detail = "expected 5 mode segments, found " + _modeButtons.Count;
                return false;
            }
            int prevRight = 0;
            for (int i = 0; i < expected.Length; i++)
            {
                string key = expected[i];
                FreefallButton btn;
                if (!_modeButtons.TryGetValue(key, out btn) || btn == null)
                {
                    detail = "missing mode segment: " + key;
                    return false;
                }
                if (!_trayModeItems.ContainsKey(key))
                {
                    detail = "missing tray mode item: " + key;
                    return false;
                }
                if (btn.Left < prevRight || btn.Right > _segPanel.Width)
                {
                    detail = "segment overlap or overflow on " + key + " (" + btn.Left + ".." + btn.Right + " in " + _segPanel.Width + ")";
                    return false;
                }
                Size measured = TextRenderer.MeasureText(btn.Text ?? "", _modeActiveFont);
                if (measured.Width + 14 > btn.Width)
                {
                    detail = "segment text may clip on " + key + " (text=" + measured.Width + "px, btn=" + btn.Width + "px)";
                    return false;
                }
                prevRight = btn.Right;
            }
            bool expectAuto = string.Equals(_settings.Mode, "auto", StringComparison.OrdinalIgnoreCase);
            if (_client.AutoMode != expectAuto)
            {
                detail = "ProtocolClient.AutoMode mismatch (expected " + expectAuto + ", got " + _client.AutoMode + ")";
                return false;
            }
            detail = "5 segments OK";
            return true;
        }

        private void SyncProviderPillText()
        {
            string label = ShortProviderLabel(_settings.Provider);
            string text = label + " \u25BE";
            _modelPillBtn.Text = text;
            LayoutModelStrip();
        }

        private void LayoutModelStrip()
        {
            if (_modelPillBtn == null || _monitorPillBtn == null || _clearInkBtn == null) return;
            bool showMonitor = _monitorPillShown;
            bool showClear = _clearInkShown;
            int rightLimit = showClear ? (_clearInkBtn.Left - 6) : InnerWidth;

            int modelIdeal = Math.Max(84, TextRenderer.MeasureText(_modelPillBtn.Text ?? "", _modelPillBtn.Font).Width + 30);
            if (!showMonitor)
            {
                _modelPillBtn.Location = new Point(0, 0);
                _modelPillBtn.Width = Math.Max(84, Math.Min(Math.Min(230, rightLimit), modelIdeal));
                return;
            }

            const int gap = 6;
            int monIdeal = Math.Max(86, TextRenderer.MeasureText(_monitorPillBtn.Text ?? "", _monitorPillBtn.Font).Width + 30);
            int modelW = modelIdeal;
            int monW = monIdeal;
            if (modelW + gap + monW > rightLimit)
            {
                int avail = Math.Max(160, rightLimit - gap);
                monW = Math.Min(monIdeal, Math.Max(86, (avail / 2) + 8));
                modelW = Math.Max(74, avail - monW);
                monW = Math.Max(80, avail - modelW);
            }
            _modelPillBtn.Location = new Point(0, 0);
            _modelPillBtn.Width = modelW;
            _monitorPillBtn.Location = new Point(_modelPillBtn.Right + gap, 0);
            _monitorPillBtn.Width = monW;
        }

        private void SyncMonitorPill()
        {
            if (_monitorPillBtn == null) return;
            List<DisplayAppSummary> displays;
            try { displays = Win32.ListDisplaysWithApps(); }
            catch { displays = new List<DisplayAppSummary>(); }

            bool isPrivate = _capturer.IsPrivateMode || string.Equals(_settings.CaptureMode, "app", StringComparison.OrdinalIgnoreCase);
            bool show = !isPrivate && displays.Count > 1;
            _monitorPillShown = show;
            _monitorPillBtn.Visible = show;
            if (!show)
            {
                LayoutModelStrip();
                return;
            }

            string text;
            if (_settings.AskMonitorBeforeCapture)
            {
                text = "Ask Screen \u25BE";
            }
            else if (_settings.CaptureDisplayId == -1)
            {
                text = "All Screens \u25BE";
            }
            else if (_settings.CaptureDisplayId > 0)
            {
                DisplayAppSummary match = FindDisplaySummary(displays, _settings.CaptureDisplayId);
                if (match != null && !string.IsNullOrWhiteSpace(match.PositionTag))
                {
                    text = "Mon " + match.Id + " (" + match.PositionTag.Trim() + ") \u25BE";
                }
                else
                {
                    text = "Mon " + _settings.CaptureDisplayId + " \u25BE";
                }
            }
            else
            {
                int pinnedId;
                if (_capturer.TryGetActivePinnedDisplayId(out pinnedId))
                {
                    text = (pinnedId == -1) ? "Auto \u00B7 All \u25BE" : ("Auto \u00B7 Mon " + pinnedId + " \u25BE");
                }
                else if (_capturer.ActiveCapturedDisplayId == -1)
                {
                    text = "Auto \u00B7 All \u25BE";
                }
                else if (_capturer.ActiveCapturedDisplayId > 0)
                {
                    text = "Auto \u00B7 Mon " + _capturer.ActiveCapturedDisplayId + " \u25BE";
                }
                else
                {
                    DisplayInfo picked = _capturer.PickDisplay(0);
                    if (picked != null && picked.Id == 0)
                    {
                        text = "Auto \u00B7 All \u25BE";
                    }
                    else
                    {
                        int id = (picked != null && picked.Id > 0) ? picked.Id : displays[0].Id;
                        text = "Auto \u00B7 Mon " + id + " \u25BE";
                    }
                }
            }

            _monitorPillBtn.Text = text;
            bool accented = _settings.AskMonitorBeforeCapture || _settings.CaptureDisplayId == -1;
            _monitorPillBtn.FillColor = accented ? FreefallTheme.CanopySoft : FreefallTheme.SurfaceSunken;
            _monitorPillBtn.TextColor = accented
                ? (FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi)
                : FreefallTheme.Ink2;
            _monitorPillBtn.BorderColor = accented
                ? Color.FromArgb(110, FreefallTheme.Canopy)
                : FreefallTheme.Hairline;

            string desc = _capturer.DescribeActiveCaptureTarget(_settings.CaptureDisplayId);
            string tip = _settings.AskMonitorBeforeCapture
                ? "Ask which monitor before each request (click to switch)"
                : ("Switch captured monitor \u2014 " + (string.IsNullOrWhiteSpace(desc) ? text : desc));
            _toolTip.SetToolTip(_monitorPillBtn, tip);

            LayoutModelStrip();
        }

        private static DisplayAppSummary FindDisplaySummary(IList<DisplayAppSummary> displays, int displayId)
        {
            if (displays == null || displayId <= 0) return null;
            for (int i = 0; i < displays.Count; i++)
            {
                if (displays[i] != null && displays[i].Id == displayId) return displays[i];
            }
            return null;
        }

        private static string FormatMenuAppsSuffix(IList<string> apps, int maxCount)
        {
            if (apps == null || apps.Count == 0) return "";
            var picked = new List<string>();
            int limit = Math.Min(maxCount, apps.Count);
            for (int i = 0; i < limit; i++)
            {
                if (!string.IsNullOrWhiteSpace(apps[i])) picked.Add(apps[i].Trim());
            }
            if (picked.Count == 0) return "";
            return " (" + string.Join(", ", picked.ToArray()) + ")";
        }

        private string FormatDisplayStatusNote(int displayId, string reason)
        {
            if (displayId == -1) return "Looking at All Monitors";
            if (displayId == 0) return "Display set to Auto (Smart)";

            List<DisplayAppSummary> displays;
            try { displays = Win32.ListDisplaysWithApps(); }
            catch { displays = new List<DisplayAppSummary>(); }

            DisplayAppSummary d = FindDisplaySummary(displays, displayId);
            string pos = (d != null && !string.IsNullOrWhiteSpace(d.PositionTag))
                ? (" (" + d.PositionTag.Trim() + ")")
                : "";
            string appHint = "";
            if (d != null && d.Apps != null && d.Apps.Count > 0 && !string.IsNullOrWhiteSpace(d.Apps[0]))
            {
                appHint = " \u2014 " + d.Apps[0].Trim();
            }
            else if (!string.IsNullOrWhiteSpace(reason) && !string.Equals(reason, "auto", StringComparison.OrdinalIgnoreCase))
            {
                appHint = " \u2014 " + reason.Trim();
            }
            return "Looking at Monitor " + displayId + pos + appHint;
        }

        private void OpenMonitorSwitcherMenu()
        {
            if (_monitorMenu != null)
            {
                _monitorMenu.Dispose();
                _monitorMenu = null;
            }

            _monitorMenu = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink,
                ShowImageMargin = false,
                ShowCheckMargin = true,
                Font = new Font("Segoe UI", 8.4f)
            };

            var autoItem = new ToolStripMenuItem("Auto (Smart \u2014 detects code && apps)")
            {
                Checked = (_settings.CaptureDisplayId == 0),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            autoItem.Click += delegate { SelectCaptureDisplayAsync(0); };
            _monitorMenu.Items.Add(autoItem);

            var allItem = new ToolStripMenuItem("All Monitors (See both at once)")
            {
                Checked = (_settings.CaptureDisplayId == -1),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            allItem.Click += delegate { SelectCaptureDisplayAsync(-1); };
            _monitorMenu.Items.Add(allItem);

            List<DisplayAppSummary> displays;
            try { displays = Win32.ListDisplaysWithApps(); }
            catch { displays = new List<DisplayAppSummary>(); }

            if (displays.Count > 0)
            {
                _monitorMenu.Items.Add("-");
                for (int i = 0; i < displays.Count; i++)
                {
                    DisplayAppSummary d = displays[i];
                    if (d == null) continue;
                    int targetId = d.Id;
                    string pos = string.IsNullOrWhiteSpace(d.PositionTag) ? "" : (" \u00B7 " + d.PositionTag.Trim());
                    string apps = FormatMenuAppsSuffix(d.Apps, 3);
                    string title = ("Monitor " + d.Id + pos + apps).Replace("&", "&&");
                    var monItem = new ToolStripMenuItem(title)
                    {
                        Checked = (_settings.CaptureDisplayId == targetId),
                        BackColor = FreefallTheme.SurfaceElevated,
                        ForeColor = FreefallTheme.Ink
                    };
                    monItem.Click += delegate { SelectCaptureDisplayAsync(targetId); };
                    _monitorMenu.Items.Add(monItem);
                }
            }

            _monitorMenu.Items.Add("-");
            var askItem = new ToolStripMenuItem("Ask which monitor before each request")
            {
                Checked = _settings.AskMonitorBeforeCapture,
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            askItem.Click += delegate
            {
                _settings.AskMonitorBeforeCapture = !_settings.AskMonitorBeforeCapture;
                SecureConfig.SaveSettings(_settings);
                SyncMonitorPill();
                UpdateDisclosureUi();
                AddStatusNote(_settings.AskMonitorBeforeCapture
                    ? "Ask which monitor enabled"
                    : "Ask which monitor disabled");
            };
            _monitorMenu.Items.Add(askItem);

            _monitorMenu.Show(_monitorPillBtn, new Point(0, _monitorPillBtn.Height + 3));
        }

        private async void SelectCaptureDisplayAsync(int displayId)
        {
            _settings.CaptureDisplayId = displayId;
            SecureConfig.SaveSettings(_settings);
            _client.CaptureDisplayId = displayId;
            _capturer.PinDisplayForNextFrames(0, 0);
            SyncMonitorPill();
            UpdateDisclosureUi();
            AddStatusNote(FormatDisplayStatusNote(displayId, null));
            if (_client.IsConnected)
            {
                try
                {
                    await _client.SendFrameOnceAsync(true);
                    await _client.SendClientStateAsync();
                }
                catch { }
            }
        }

        private void OnSmartDisplaySelected(int displayId, string reason)
        {
            SafeUi(() =>
            {
                SyncMonitorPill();
                UpdateDisclosureUi();
                AddStatusNote(FormatDisplayStatusNote(displayId, reason));
            });
        }

        private void OnExecutorDisplaySwitched(int displayId)
        {
            SafeUi(() =>
            {
                SyncMonitorPill();
                UpdateDisclosureUi();
                AddStatusNote(FormatDisplayStatusNote(displayId, null));
            });
        }

        private static bool PromptExplicitlyNamesDisplay(string promptText)
        {
            if (string.IsNullOrWhiteSpace(promptText)) return false;
            string lower = promptText.Trim().ToLowerInvariant();
            if (lower.Contains("both monitors") || lower.Contains("both screens") || lower.Contains("both displays") ||
                lower.Contains("all monitors") || lower.Contains("all screens") || lower.Contains("all displays") ||
                lower.Contains("left monitor") || lower.Contains("left screen") || lower.Contains("left display") ||
                lower.Contains("right monitor") || lower.Contains("right screen") || lower.Contains("right display") ||
                lower.Contains("other monitor") || lower.Contains("other screen") || lower.Contains("other display") ||
                lower.Contains("second monitor") || lower.Contains("second screen"))
            {
                return true;
            }
            return ExplicitScreenNumRegex.IsMatch(lower);
        }

        private bool TryPickMonitorForRequest(Point? cursorHint, out int chosenDisplayId)
        {
            chosenDisplayId = 0;
            if (!_settings.AskMonitorBeforeCapture || _capturer.IsPrivateMode ||
                string.Equals(_settings.CaptureMode, "app", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            List<DisplayAppSummary> displays;
            try { displays = Win32.ListDisplaysWithApps(); }
            catch { return true; }

            if (displays.Count <= 1) return true;

            bool formVisible = Visible && WindowState != FormWindowState.Minimized;
            Point anchor = formVisible
                ? new Point(Left + Width / 2, Top + Math.Min(150, Height / 2))
                : (cursorHint.HasValue ? cursorHint.Value : Win32.CursorPosition());

            int activeId = _settings.CaptureDisplayId != 0
                ? _settings.CaptureDisplayId
                : _capturer.ActiveCapturedDisplayId;

            using (var picker = new MonitorPickerDialog(displays, activeId, anchor, true))
            {
                DialogResult dr = formVisible ? picker.ShowDialog(this) : picker.ShowDialog();
                if (dr != DialogResult.OK || picker.Cancelled)
                {
                    return false;
                }
                chosenDisplayId = picker.SelectedDisplayId;
                return true;
            }
        }

        internal bool VerifyMonitorPillLayout(out string detail)
        {
            var displays = Win32.ListDisplays();
            bool expectedVisible = displays.Count > 1 && !_capturer.IsPrivateMode;
            if (_monitorPillShown != expectedVisible)
            {
                detail = "monitor pill visibility mismatch (expected=" + expectedVisible + ", actual=" + _monitorPillShown + ")";
                return false;
            }
            if (expectedVisible)
            {
                if (_modelPillBtn.Right >= _monitorPillBtn.Left)
                {
                    detail = "model pill overlaps monitor pill (" + _modelPillBtn.Right + " >= " + _monitorPillBtn.Left + ")";
                    return false;
                }
                if (_monitorPillBtn.Right > InnerWidth)
                {
                    detail = "monitor pill exceeds strip width (" + _monitorPillBtn.Right + " > " + InnerWidth + ")";
                    return false;
                }
                if (_clearInkShown && _monitorPillBtn.Right >= _clearInkBtn.Left)
                {
                    detail = "monitor pill overlaps Clear ink (" + _monitorPillBtn.Right + " >= " + _clearInkBtn.Left + ")";
                    return false;
                }
            }
            detail = expectedVisible
                ? ("Monitor pill OK ('" + _monitorPillBtn.Text + "', x=" + _monitorPillBtn.Left + ".." + _monitorPillBtn.Right + "/" + InnerWidth + ")")
                : "Monitor pill hidden cleanly (single monitor or private mode)";
            return true;
        }

        private static string ShortProviderLabel(string spec)
        {
            string s = (spec ?? "").Trim();
            for (int i = 0; i < ProviderPresets.Length; i++)
            {
                if (string.Equals(ProviderPresets[i][1], s, StringComparison.OrdinalIgnoreCase))
                {
                    return ProviderPresets[i][2];
                }
            }
            if (string.IsNullOrEmpty(s)) return "Codex App";
            if (s.Length > 24) return s.Substring(0, 21) + "...";
            return s;
        }

        private void OpenModelSwitcherMenu()
        {
            if (_modelMenu != null)
            {
                _modelMenu.Dispose();
                _modelMenu = null;
            }

            _modelMenu = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink,
                ShowImageMargin = false,
                ShowCheckMargin = true,
                Font = new Font("Segoe UI", 8.4f)
            };

            for (int i = 0; i < ProviderPresets.Length; i++)
            {
                string title = ProviderPresets[i][0];
                string spec = ProviderPresets[i][1];
                bool selected = string.Equals(spec, _settings.Provider, StringComparison.OrdinalIgnoreCase);
                var item = new ToolStripMenuItem(title.Replace("&", "&&"))
                {
                    Checked = selected,
                    BackColor = FreefallTheme.SurfaceElevated,
                    ForeColor = FreefallTheme.Ink
                };
                item.Click += delegate { SelectProviderSpecAsync(spec); };
                _modelMenu.Items.Add(item);
            }

            _modelMenu.Items.Add("-");
            var more = new ToolStripMenuItem("Configure models & keys...")
            {
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink2
            };
            more.Click += delegate { OpenSettings(1); };
            _modelMenu.Items.Add(more);

            _modelMenu.Show(_modelPillBtn, new Point(0, _modelPillBtn.Height + 3));
        }

        private async void SelectProviderSpecAsync(string spec)
        {
            if (string.Equals(spec, _settings.Provider, StringComparison.OrdinalIgnoreCase)) return;

            string prev = _settings.Provider;
            _settings.Provider = spec;
            if (!EnsureDisclosureConsent(includeLive: _liveOn))
            {
                _settings.Provider = prev;
                SyncProviderPillText();
                return;
            }
            SecureConfig.SaveSettings(_settings);
            SyncProviderPillText();
            SyncMonitorPill();
            RefreshModePills();
            UpdateDisclosureUi();
            await StartBrainAndConnectAsync();
        }

        // --- Live Mode streaming ---
        private async void OnLiveSwitchChanged(object sender, EventArgs e)
        {
            bool wantLive = _liveSwitch.Checked;
            if (wantLive)
            {
                if (!EnsureDisclosureConsent(includeLive: true))
                {
                    _liveSwitch.SetCheckedSilent(false);
                    return;
                }
                await StartLiveModeAsync();
            }
            else
            {
                await StopLiveModeAsync();
            }
        }

        private async Task StartLiveModeAsync()
        {
            if (_liveOn) return;
            _liveError = false;
            _liveDetailText = "Starting Live session...";
            UpdateLiveUi();
            try
            {
                if (!_client.IsConnected) await StartBrainAndConnectAsync();
                if (!_client.IsConnected)
                {
                    _liveError = true;
                    _liveDetailText = "Could not connect to brain for Live mode";
                    _liveSwitch.SetCheckedSilent(false);
                    UpdateLiveUi();
                    return;
                }

                StopLiveMicOnly();
                CancelFollowUpWindow(resetVisuals: false);
                if (_handsFree.IsRunning) _handsFree.Stop();
                _liveAudioSeq = 0;
                _liveMic = new MicRecorder(_settings.MicDevice, recordToBuffer: false);
                _liveMic.OnChunk += OnLiveMicChunk;
                _liveMic.OnBands += OnLiveMicBands;
                _liveMic.OnLevel += level =>
                {
                    SafeUi(() =>
                    {
                        _overlay.Buddy.RawMicLevel = level;
                    });
                };

                _liveOn = true;
                _waveformMeter.Active = true;
                SetMeterVisible(true);
                string liveProv = string.IsNullOrWhiteSpace(_settings.LiveProvider) ? null : _settings.LiveProvider.Trim();
                await _client.SendLiveStartAsync(liveProv);
                _overlay.Buddy.SetState(BuddyState.Listening, "Live");
                UpdateLiveUi();
                UpdateDisclosureUi();
                UpdateMiniHudStatus();
            }
            catch (Exception ex)
            {
                StopLiveMicOnly();
                _liveOn = false;
                _liveError = true;
                _liveDetailText = "Live failed: " + ex.Message;
                _liveSwitch.SetCheckedSilent(false);
                _waveformMeter.Reset();
                SetMeterVisible(false);
                UpdateLiveUi();
                UpdateDisclosureUi();
                UpdateMiniHudStatus();
                SyncHandsFreeRuntime();
            }
        }

        private async Task StopLiveModeAsync()
        {
            StopLiveMicOnly();
            _livePlayer.Flush();
            _liveOn = false;
            _liveError = false;
            _liveDetailText = null;
            _waveformMeter.Reset();
            SetMeterVisible(false);
            _overlay.Buddy.RawMicLevel = 0.0;
            UpdateLiveUi();
            UpdateDisclosureUi();
            UpdateMiniHudStatus();
            SyncHandsFreeRuntime();
            try { await _client.SendLiveStopAsync(); } catch { }
            if (!_client.IsBusy)
            {
                _overlay.Buddy.SetState(BuddyState.Idle, "");
                UpdateBrainStatus("Ready");
            }
        }

        private void SetMeterVisible(bool visible)
        {
            if (_meterVisible != visible || _waveformMeter.Visible != visible)
            {
                _meterVisible = visible;
                _waveformMeter.Visible = visible;
                Relayout(positionOnScreen: false);
            }
        }

        private void PushWaveformBands(double[] bands)
        {
            if (bands == null || bands.Length == 0) return;
            double[] snap = new double[bands.Length];
            Array.Copy(bands, snap, bands.Length);
            SafeUi(() =>
            {
                if (_waveformMeter != null && !_waveformMeter.IsDisposed && _meterVisible)
                {
                    _waveformMeter.SetBands(snap);
                }
                if (_miniHud != null && !_miniHud.IsDisposed && _miniHud.Visible)
                {
                    _miniHud.SetBands(snap);
                }
            });
        }

        private void OnLiveMicBands(double[] bands)
        {
            if (!_liveOn) return;
            PushWaveformBands(bands);
        }

        private void OnActiveMicBands(double[] bands)
        {
            if (_activeMic == null) return;
            PushWaveformBands(bands);
        }

        private void StopLiveMicOnly()
        {
            if (_liveMic != null)
            {
                try { _liveMic.Stop(); } catch { }
                try { _liveMic.Dispose(); } catch { }
                _liveMic = null;
            }
        }

        private void OnLiveMicChunk(byte[] pcm)
        {
            if (!_liveOn || pcm == null || pcm.Length == 0 || !_client.IsConnected) return;
            uint seq = (uint)Interlocked.Increment(ref _liveAudioSeq);
            Task.Run(async () =>
            {
                try { await _client.SendAudioChunkAsync(pcm, seq); } catch { }
            });
        }

        private void OnLiveStateChanged(LiveStateEvent ev)
        {
            SafeUi(() =>
            {
                if (ev == null) return;
                _liveOn = ev.On;
                _liveSwitch.SetCheckedSilent(ev.On);
                if (!string.IsNullOrWhiteSpace(ev.Error))
                {
                    _liveError = true;
                    _liveDetailText = ev.Error;
                    if (!ev.On)
                    {
                        StopLiveMicOnly();
                        _waveformMeter.Reset();
                        SetMeterVisible(false);
                    }
                }
                else if (ev.On)
                {
                    _liveError = false;
                    string prov = string.IsNullOrWhiteSpace(ev.Provider) ? "Live" : ev.Provider;
                    string fps = ev.Fps.HasValue ? string.Format(CultureInfo.InvariantCulture, " \u00B7 {0:0.#} fps", ev.Fps.Value) : "";
                    _liveDetailText = prov + fps;
                }
                else
                {
                    _liveError = false;
                    _liveDetailText = null;
                    StopLiveMicOnly();
                    _waveformMeter.Reset();
                    SetMeterVisible(false);
                }
                UpdateLiveUi();
                UpdateDisclosureUi();
                UpdateMiniHudStatus();
                if (!_liveOn) SyncHandsFreeRuntime();
            });
        }

        private void OnLiveActivityChanged(string kind)
        {
            if (string.Equals(kind, "interrupted", StringComparison.OrdinalIgnoreCase))
            {
                _livePlayer.Flush();
                _voice.StopSpeaking();
            }
        }

        private void OnLiveActivityDetailChanged(LiveActivityEvent ev)
        {
            if (ev != null && ev.Interrupted)
            {
                _livePlayer.Flush();
                _voice.StopSpeaking();
            }
        }

        private void OnVoiceAudioReceived(byte[] pcm)
        {
            if (pcm == null || pcm.Length == 0) return;
            _livePlayer.Enqueue(pcm);
        }

        private void OnLiveTranscriptReceived(string role, string text, bool isFinal)
        {
            if (!isFinal || string.IsNullOrWhiteSpace(text)) return;
            SafeUi(() =>
            {
                if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    _overlay.Buddy.ShowTranscript(text);
                    AddStatusNote("You: " + text);
                }
                else
                {
                    if (EffectiveTurnMode == "guide")
                    {
                        _overlay.Buddy.ClearBubble();
                    }
                    else
                    {
                        _overlay.Buddy.ShowSay(text);
                    }
                    AddStatusNote("Updraft: " + (text.Length > 64 ? text.Substring(0, 64) + "..." : text));
                }
            });
        }

        private void UpdateLiveUi()
        {
            _liveDotPanel.Invalidate();
            _liveSubLabel.ForeColor = _liveError ? FreefallTheme.Cutaway : FreefallTheme.Ink2;
            if (!string.IsNullOrWhiteSpace(_liveDetailText))
            {
                _liveSubLabel.Text = _liveDetailText;
            }
            else
            {
                _liveSubLabel.Text = _liveOn ? "Listening and watching" : "Talk while it watches and acts";
            }

            bool missingKey = _liveError && IsMissingKeyError(_liveDetailText);
            _liveAddKeyBtn.Visible = missingKey;
            _toolTip.SetToolTip(_liveSubLabel, _liveSubLabel.Text);
        }

        private static bool IsMissingKeyError(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg)) return false;
            return msg.IndexOf("API_KEY", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("missing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   msg.IndexOf("key", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // --- Quick Workflow Actions (⚡ / Ctrl+K) ---
        private string GetActiveAppName()
        {
            string app = (_client.LastFrontmostApp ?? "").Trim();
            if (!string.IsNullOrEmpty(app)) return app;
            try
            {
                int fgPid;
                string fgName;
                if (Win32.ForegroundWindowInfo(out fgPid, out fgName) && fgPid != OwnPid && !string.IsNullOrWhiteSpace(fgName))
                {
                    return fgName.Trim();
                }
            }
            catch { }
            return "";
        }

        private void OpenQuickActionsMenu()
        {
            if (IsDisposed || _cleanedUp) return;

            string appName = GetActiveAppName();
            List<string> openApps = null;
            try { openApps = Win32.ListOpenAppNames(); } catch { }
            _macros = MacroStore.Load();

            Point? anchor = null;
            if (Visible && WindowState != FormWindowState.Minimized)
            {
                try
                {
                    anchor = _quickActionsBtn.PointToScreen(new Point(_quickActionsBtn.Width, _quickActionsBtn.Height));
                }
                catch { }
            }

            PaletteCommandItem chosen = null;
            var paletteItems = CommandPaletteDialog.BuildDefaultItems(appName, openApps, _macros, _settings);
            paletteItems.Add(new PaletteCommandItem
            {
                Id = "tool.whiteboard",
                Title = "Open Updraft Board (Visual Tutor)",
                Subtitle = "Interactive animated chalkboard & step-by-step visual tutor (Ctrl+Shift+B)",
                Category = "Tools",
                ActionKey = "tool:whiteboard",
                Keywords = "updraft board whiteboard blackboard chalkboard visual tutor diagram math draw",
                Priority = 74
            });
            using (var dlg = new CommandPaletteDialog(paletteItems, appName, anchor, true))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    chosen = dlg.SelectedCommand;
                }
            }
            if (chosen != null)
            {
                ExecutePaletteCommand(chosen);
            }
        }

        private void ExecutePaletteCommand(PaletteCommandItem cmd)
        {
            if (cmd == null) return;
            string actionKey = (cmd.ActionKey ?? "").Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(actionKey))
            {
                if (actionKey.StartsWith("mode:", StringComparison.Ordinal))
                {
                    SelectModeAsync(actionKey.Substring(5));
                    return;
                }
                if (actionKey == "tool:handsfree")
                {
                    ToggleHandsFreeVoice(playSound: true);
                    return;
                }
                if (actionKey == "tool:draw")
                {
                    TogglePenDock();
                    return;
                }
                if (actionKey == "tool:whiteboard")
                {
                    ToggleWhiteboard();
                    return;
                }
                if (actionKey == "tool:snip")
                {
                    TriggerSnipToAsk();
                    return;
                }
                if (actionKey == "tool:watch")
                {
                    StartWatchAndNotifyFlow(null);
                    return;
                }
                if (actionKey.StartsWith("tool:watch:", StringComparison.Ordinal))
                {
                    string customLabel = (cmd.ActionKey ?? "").Length > 11 ? cmd.ActionKey.Substring(11).Trim() : null;
                    StartWatchAndNotifyFlow(customLabel);
                    return;
                }
                if (actionKey == "tool:teach_routine")
                {
                    ToggleRoutineRecording();
                    return;
                }
                if (actionKey == "tool:routines")
                {
                    OpenRoutineManagerDialog();
                    return;
                }
                if (actionKey == "tool:settings")
                {
                    OpenSettings(0);
                    return;
                }
                if (actionKey == "tool:history")
                {
                    OpenHistory(null);
                    return;
                }
                if (actionKey == "tool:macros")
                {
                    OpenSettings(2);
                    return;
                }
                if (actionKey == "tool:undo")
                {
                    TriggerOneClickUndoAsync();
                    return;
                }
                if (actionKey == "tool:updates")
                {
                    CheckForUpdatesInteractiveAsync();
                    return;
                }
                if (actionKey == "tool:doctor")
                {
                    OpenDoctorDialog();
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(cmd.Prompt))
            {
                var ignored = RunQuickWorkflowActionAsync(cmd.Prompt, cmd.TargetMode, false);
            }
        }

        // --- Floating Mini-HUD Pill & 1-Click Drive Undo ---
        private void ToggleMiniHudEnabled()
        {
            _settings.ShowMiniHud = !_settings.ShowMiniHud;
            if (_trayMiniHudItem != null) _trayMiniHudItem.Checked = _settings.ShowMiniHud;
            try { SecureConfig.SaveSettings(_settings); } catch { }
            SyncMiniHudVisibility();
            UpdateMiniHudStatus();
            AddStatusNote(_settings.ShowMiniHud ? "Floating Mini-HUD ON (shown when minimized)" : "Floating Mini-HUD OFF");
        }

        private void SyncMiniHudVisibility()
        {
            if (_miniHud == null || _miniHud.IsDisposed || _cleanedUp || IsDisposed) return;
            bool mainHidden = !Visible || WindowState == FormWindowState.Minimized;
            bool shouldShow = _runtimeStarted && _settings.ShowMiniHud && mainHidden;
            if (shouldShow)
            {
                UpdateMiniHudStatus();
                if (!_miniHud.Visible)
                {
                    _miniHud.PositionDefault();
                    _miniHud.Show();
                }
            }
            else
            {
                if (_miniHud.Visible)
                {
                    _miniHud.Hide();
                }
            }
        }

        private void UpdateMiniHudStatus()
        {
            if (_miniHud == null || _miniHud.IsDisposed || _cleanedUp) return;

            bool listening = (_activeMic != null) || _liveOn || _followUpListening || (_settings.HandsFreeEnabled && _handsFree.IsSpeechActive);
            string display = _currentBrainLabel == "Listening" ? "Ready" : (_currentBrainLabel ?? "Ready");
            bool busy = _client.IsBusy ||
                        display.IndexOf("Think", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        display.IndexOf("Work", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        display.IndexOf("Transcrib", StringComparison.OrdinalIgnoreCase) >= 0;

            string label;
            if (_liveOn)
            {
                label = "Live";
            }
            else if (_followUpListening)
            {
                label = _handsFree.IsSpeechActive ? "Listening" : "Follow-up...";
            }
            else if (listening)
            {
                label = "Listening";
            }
            else if (busy)
            {
                label = display.IndexOf("Transcrib", StringComparison.OrdinalIgnoreCase) >= 0 ? "Transcribing" : "Thinking";
            }
            else if (_settings.HandsFreeEnabled)
            {
                label = _settings.WakeWordOnly ? "Hey Updraft" : "Hands-Free";
            }
            else
            {
                string modeName = FormatModeDisplayName(_settings.Mode);
                label = modeName + " \u00B7 " + display;
            }

            Color dotCol = _followUpListening
                ? (_handsFree.IsSpeechActive ? FreefallTheme.Canopy : FreefallTheme.Sky)
                : (listening ? FreefallTheme.Canopy : _statusDotColor);
            if (!listening && !busy && _settings.HandsFreeEnabled && display == "Ready")
            {
                dotCol = FreefallTheme.Landed;
            }
            _miniHud.SetStatus(label, dotCol, listening, busy);
        }

        private void OnMiniHudMicDown()
        {
            if (_liveOn) return;
            if (_activeMic != null)
            {
                _miniHudToggleRecording = false;
                StopPushToTalk();
                return;
            }
            _miniHudMicDownUtc = DateTime.UtcNow;
            _miniHudToggleRecording = false;
            StartPushToTalk();
        }

        private void OnMiniHudMicUp()
        {
            if (_activeMic == null) return;
            double heldMs = (DateTime.UtcNow - _miniHudMicDownUtc).TotalMilliseconds;
            if (heldMs < 240.0 && !_miniHudToggleRecording)
            {
                // Quick click starts click-to-talk; next click stops & sends
                _miniHudToggleRecording = true;
                return;
            }
            _miniHudToggleRecording = false;
            StopPushToTalk();
        }

        private void SetCanUndoLastDrive(bool canUndo)
        {
            _canUndoLastDrive = canUndo;
            if (_footerUndoBtn != null && !_footerUndoBtn.IsDisposed && _footerUndoBtn.Visible != _canUndoLastDrive)
            {
                _footerUndoBtn.Visible = _canUndoLastDrive;
            }
        }

        private async void TriggerOneClickUndoAsync()
        {
            if (IsDisposed || _cleanedUp) return;
            try
            {
                if (!_client.IsConnected)
                {
                    await StartBrainAndConnectAsync();
                }
                if (!_client.IsConnected) return;
                if (Win32.IsForegroundOwnProcess(OwnPid))
                {
                    Win32.FocusExternalWindow(OwnPid, Win32.LastExternalHwnd);
                }
                AddStatusNote("Undo (Ctrl+Z)");
                await _client.SendTextAsync("undo", null);
            }
            catch (Exception ex)
            {
                AppendLog("[undo error] " + ex.Message);
            }
        }

        private async Task SyncWakeWordClientStateAsync(bool handsFreeSource)
        {
            if (!_client.IsConnected) return;
            try
            {
                string wakeWord = string.IsNullOrWhiteSpace(_settings.WakeWord) ? "updraft" : _settings.WakeWord.Trim();
                bool requireWake = _settings.WakeWordOnly && handsFreeSource;
                await _client.SendEventAsync("client.state", new Dictionary<string, object>
                {
                    { "wake_word_only", requireWake },
                    { "wake_word", wakeWord }
                });
            }
            catch { }
        }

        private async Task RunQuickWorkflowActionAsync(string prompt, string targetMode, bool allowMacroExpand)
        {
            if (string.IsNullOrWhiteSpace(prompt)) return;
            string normTarget = (targetMode ?? "").Trim().ToLowerInvariant();
            if (string.Equals(_settings.Mode, "auto", StringComparison.OrdinalIgnoreCase))
            {
                if (normTarget == "drive" && !_settings.DriveConsent)
                {
                    _autoConsentPrompted = true;
                    var res = MessageBox.Show(
                        "This action uses Drive mode to control your mouse and keyboard.\n" +
                        "Moving your mouse, pressing any key, or pressing Esc twice stops it immediately.\n\n" +
                        "Allow Auto mode to use Drive for action commands?",
                        "Allow Auto Mode Drive Actions",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning
                    );
                    if (res == DialogResult.Yes)
                    {
                        _settings.DriveConsent = true;
                        _client.DriveConsent = true;
                        SecureConfig.SaveSettings(_settings);
                        try
                        {
                            if (_client.IsConnected) await _client.SendClientStateAsync();
                        }
                        catch { }
                    }
                }
                else if (normTarget == "dry-run" || normTarget == "background")
                {
                    bool ok = await EnsureModeAsync(normTarget);
                    if (!ok) return;
                }
            }
            else if (!string.IsNullOrWhiteSpace(normTarget))
            {
                bool ok = await EnsureModeAsync(normTarget);
                if (!ok) return;
            }
            await SubmitPromptTextAsync(prompt, null, allowMacroExpand);
        }

        // --- Pre-Click Target Glow, Now Card Pause/Resume & 4s Follow-Up Listening ---
        private bool IsPreClickTargetAction(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return false;
            string eff = EffectiveTurnMode;
            bool isDriveOrDry = string.Equals(eff, "drive", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(eff, "dry-run", StringComparison.OrdinalIgnoreCase) ||
                                label.StartsWith("Preview", StringComparison.OrdinalIgnoreCase);
            if (!isDriveOrDry) return false;
            return label.IndexOf("click", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("double", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   label.IndexOf("drag", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void ToggleNowPause()
        {
            if (_cleanedUp || IsDisposed) return;
            if (_client.IsPaused)
            {
                _client.ResumeExecution();
                UpdateNowPauseButtonStyle();
                _overlay.Buddy.SetState(BuddyState.Working, "Working");
                UpdateBrainStatus("Working");
                AddStatusNote("Resumed");
            }
            else
            {
                _client.PauseExecution();
                UpdateNowPauseButtonStyle();
                _overlay.Buddy.SetState(BuddyState.Paused, "Paused");
                UpdateBrainStatus("Paused");
                AddStatusNote("Paused");
            }
        }

        private void UpdateNowPauseButtonStyle()
        {
            if (_nowPauseBtn == null || _nowPauseBtn.IsDisposed) return;
            bool paused = _client != null && _client.IsPaused;
            if (paused)
            {
                _nowPauseBtn.Text = "Resume";
                _nowPauseBtn.Icon = FreefallIconGlyph.Play;
                _nowPauseBtn.FillColor = FreefallTheme.HoldSoft;
                _nowPauseBtn.TextColor = FreefallTheme.IsLight ? FreefallTheme.HoldDeep : FreefallTheme.Hold;
                _nowPauseBtn.BorderColor = Color.FromArgb(145, FreefallTheme.Hold);
                _toolTip.SetToolTip(_nowPauseBtn, "Resume paused task execution");
            }
            else
            {
                _nowPauseBtn.Text = "Pause";
                _nowPauseBtn.Icon = FreefallIconGlyph.Pause;
                _nowPauseBtn.FillColor = FreefallTheme.Surface;
                _nowPauseBtn.TextColor = FreefallTheme.Ink;
                _nowPauseBtn.BorderColor = FreefallTheme.Hairline;
                _toolTip.SetToolTip(_nowPauseBtn, "Pause task execution between steps");
            }
        }

        private void ResetTaskSpeechTracking()
        {
            _taskSpokeCount = 0;
            _lastSpokenInTask = "";
            _taskWasEscalated = false;
            _lastDoneAnnouncedTaskId = "";
            _lastDoneAnnouncedText = "";
        }

        private void MarkTurnStarted()
        {
            CancelFollowUpWindow(resetVisuals: false);
            ResetTaskSpeechTracking();
            _hadActiveTurnInProgress = true;
            _turnCompletedAwaitingFollowUp = false;
        }

        private void MarkTurnFinishedForFollowUp()
        {
            if (!_hadActiveTurnInProgress) return;
            _hadActiveTurnInProgress = false;
            if (_settings.FollowUpListenSec <= 0 || _settings.HandsFreeEnabled || _liveOn || _activeMic != null)
            {
                return;
            }
            _turnCompletedAwaitingFollowUp = true;
            ScheduleFollowUpArmCheck(_voice.TtsEnabled ? 350 : 200);
        }

        private void ScheduleFollowUpArmCheck(int delayMs)
        {
            if (_cleanedUp || IsDisposed || _followUpArmTimer == null) return;
            _followUpArmTimer.Stop();
            _followUpArmTimer.Interval = Math.Max(80, delayMs);
            _followUpArmTimer.Start();
        }

        private void OnFollowUpArmTick()
        {
            if (_followUpArmTimer != null) _followUpArmTimer.Stop();
            if (_cleanedUp || IsDisposed || !_turnCompletedAwaitingFollowUp) return;

            if (_settings.FollowUpListenSec <= 0 || _settings.HandsFreeEnabled || _liveOn || _activeMic != null ||
                !_client.IsConnected || _client.IsBusy || _client.IsPaused)
            {
                _turnCompletedAwaitingFollowUp = false;
                return;
            }

            if (_voice.IsSpeaking || _livePlayer.IsPlaying)
            {
                // Still speaking TTS — OnVoiceSpeakingChanged(false) will re-trigger when speech ends.
                return;
            }

            _turnCompletedAwaitingFollowUp = false;
            StartFollowUpWindow();
        }

        private void StartFollowUpWindow()
        {
            if (_cleanedUp || IsDisposed) return;
            if (_settings.FollowUpListenSec <= 0 || _settings.HandsFreeEnabled || _liveOn || _activeMic != null || _followUpListening) return;
            if (!_client.IsConnected || _client.IsBusy || _client.IsPaused) return;

            try
            {
                _handsFree.Sensitivity = Math.Max(1, Math.Min(10, _settings.VadSensitivity));
                _handsFree.Suppressed = false;
                _handsFree.SuppressForMs(350);
                string desiredDevice = _settings.MicDevice ?? "";
                if (!_handsFree.IsRunning || !string.Equals(_handsFreeMicDevice, desiredDevice, StringComparison.Ordinal))
                {
                    if (_handsFree.IsRunning) _handsFree.Stop();
                    _handsFreeMicDevice = desiredDevice;
                    _handsFree.Start(desiredDevice);
                }
            }
            catch (Exception ex)
            {
                AppendLog("[follow-up mic error] " + ex.Message);
                CancelFollowUpWindow(resetVisuals: false);
                return;
            }

            _followUpListening = true;
            int ms = Math.Max(1, Math.Min(30, _settings.FollowUpListenSec)) * 1000;
            if (_followUpTimer != null)
            {
                _followUpTimer.Stop();
                _followUpTimer.Interval = ms;
                _followUpTimer.Start();
            }

            _overlay.Buddy.SetState(BuddyState.Listening, "Listening (follow-up)...");
            _statusLabel.Text = "Listening (follow-up)...";
            _statusDotColor = FreefallTheme.Sky;
            LayoutHeaderStatus();
            _statusDotPanel.Invalidate();
            UpdateHandsFreeUi();
            UpdateDisclosureUi();
            UpdateMiniHudStatus();
        }

        private void OnFollowUpWindowExpired()
        {
            if (_followUpTimer != null) _followUpTimer.Stop();
            if (!_followUpListening) return;
            if (_handsFree.IsSpeechActive) return;
            CancelFollowUpWindow(resetVisuals: true);
        }

        private void CancelFollowUpWindow(bool resetVisuals)
        {
            if (_followUpTimer != null)
            {
                try { _followUpTimer.Stop(); } catch { }
            }
            if (_followUpArmTimer != null)
            {
                try { _followUpArmTimer.Stop(); } catch { }
            }
            _turnCompletedAwaitingFollowUp = false;

            if (!_followUpListening) return;
            _followUpListening = false;

            if (!_settings.HandsFreeEnabled && _handsFree != null && _handsFree.IsRunning)
            {
                try { _handsFree.Stop(); } catch { }
            }

            if (resetVisuals && !_cleanedUp && !IsDisposed)
            {
                if (!_liveOn && _activeMic == null)
                {
                    _waveformMeter.Reset();
                    SetMeterVisible(false);
                    _overlay.Buddy.RawMicLevel = 0.0;
                }
                if (!_client.IsBusy && _overlay.Buddy.State == BuddyState.Listening)
                {
                    _overlay.Buddy.SetState(BuddyState.Idle, "");
                }
                if (_statusLabel != null && !_statusLabel.IsDisposed)
                {
                    string display = _currentBrainLabel == "Listening" ? "Ready" : (_currentBrainLabel ?? "Ready");
                    _statusLabel.Text = display;
                    LayoutHeaderStatus();
                    RefreshStatusDotColor();
                }
            }

            if (!_cleanedUp && !IsDisposed)
            {
                UpdateHandsFreeUi();
                UpdateDisclosureUi();
                UpdateMiniHudStatus();
            }
        }

        // --- Hands-Free Voice (VAD), Speculative Prefetch & Echo Suppression ---
        private void FirePrefetchFrame()
        {
            try
            {
                Task t = _client.PrefetchFrameAsync();
                if (t != null)
                {
                    t.ContinueWith(
                        done => { if (done.Exception != null) { } },
                        TaskContinuationOptions.OnlyOnFaulted
                    );
                }
            }
            catch { }
        }

        private void ToggleHandsFreeVoice(bool playSound)
        {
            SetHandsFreeEnabled(!_settings.HandsFreeEnabled, playSound);
        }

        private void SetHandsFreeEnabled(bool enabled, bool playSound)
        {
            if (enabled)
            {
                CancelFollowUpWindow(resetVisuals: false);
            }
            bool changed = (_settings.HandsFreeEnabled != enabled);
            _settings.HandsFreeEnabled = enabled;
            if (_handsFreeSwitch != null) _handsFreeSwitch.SetCheckedSilent(enabled);
            if (_trayHandsFreeItem != null) _trayHandsFreeItem.Checked = enabled;

            if (changed)
            {
                try { SecureConfig.SaveSettings(_settings); } catch { }
            }

            SyncHandsFreeRuntime();
            UpdateHandsFreeUi();

            if (changed)
            {
                if (playSound)
                {
                    if (enabled) _sounds.PlayListenStart();
                    else _sounds.PlayListenStop();
                }
                AddStatusNote(enabled ? "Hands-Free Voice ON (Ctrl+Shift+M)" : "Hands-Free Voice OFF");
            }
        }

        private void SyncHandsFreeRuntime()
        {
            if (_cleanedUp || IsDisposed) return;
            _handsFree.Sensitivity = Math.Max(1, Math.Min(10, _settings.VadSensitivity));

            bool shouldRun = _runtimeStarted && (_settings.HandsFreeEnabled || _followUpListening) && !_liveOn && _activeMic == null;
            string desiredDevice = _settings.MicDevice ?? "";

            if (shouldRun)
            {
                if (!_handsFree.IsRunning || !string.Equals(_handsFreeMicDevice, desiredDevice, StringComparison.Ordinal))
                {
                    try
                    {
                        if (_handsFree.IsRunning) _handsFree.Stop();
                        _handsFreeMicDevice = desiredDevice;
                        _handsFree.Start(desiredDevice);
                    }
                    catch (Exception ex)
                    {
                        AppendLog("[hands-free mic error] " + ex.Message);
                        if (_followUpListening)
                        {
                            CancelFollowUpWindow(resetVisuals: true);
                        }
                        else
                        {
                            _settings.HandsFreeEnabled = false;
                            if (_handsFreeSwitch != null) _handsFreeSwitch.SetCheckedSilent(false);
                            if (_trayHandsFreeItem != null) _trayHandsFreeItem.Checked = false;
                        }
                    }
                }
            }
            else
            {
                if (_handsFree.IsRunning)
                {
                    try { _handsFree.Stop(); } catch { }
                }
            }
        }

        private void UpdateHandsFreeUi()
        {
            if (_handsFreeRow == null) return;
            if (_handsFreeSwitch != null) _handsFreeSwitch.SetCheckedSilent(_settings.HandsFreeEnabled);
            if (_trayHandsFreeItem != null) _trayHandsFreeItem.Checked = _settings.HandsFreeEnabled;
            _handsFreeDotPanel.Invalidate();

            if (_settings.HandsFreeEnabled)
            {
                if (_handsFree.IsSpeechActive)
                {
                    _handsFreeSubLabel.ForeColor = FreefallTheme.CanopyDark;
                    _handsFreeSubLabel.Text = "Hearing you\u2026";
                }
                else if (_liveOn)
                {
                    _handsFreeSubLabel.ForeColor = FreefallTheme.Ink3;
                    _handsFreeSubLabel.Text = "Paused during Live session";
                }
                else
                {
                    _handsFreeSubLabel.ForeColor = FreefallTheme.Landed;
                    _handsFreeSubLabel.Text = _settings.WakeWordOnly
                        ? "Listening (\u201CHey Updraft\u201D)"
                        : "Listening \u00B7 Ctrl+Shift+M";
                }
            }
            else if (_followUpListening)
            {
                _handsFreeSubLabel.ForeColor = _handsFree.IsSpeechActive ? FreefallTheme.CanopyDark : FreefallTheme.Sky;
                _handsFreeSubLabel.Text = _handsFree.IsSpeechActive ? "Hearing follow-up\u2026" : "Listening (follow-up)...";
            }
            else
            {
                _handsFreeSubLabel.ForeColor = FreefallTheme.Ink3;
                _handsFreeSubLabel.Text = "Ctrl+Shift+M \u00B7 speak naturally";
            }
            UpdateMiniHudStatus();
        }

        private void OnVoiceSpeakingChanged(bool speaking)
        {
            bool sup = speaking || _livePlayer.IsPlaying;
            _handsFree.Suppressed = sup;
            SafeUi(() =>
            {
                if (_whiteboard != null && !_whiteboard.IsDisposed)
                {
                    _whiteboard.SetSpeaking(speaking);
                }
                if (!sup && _turnCompletedAwaitingFollowUp)
                {
                    ScheduleFollowUpArmCheck(250);
                }
            });
            if (!sup)
            {
                _handsFree.SuppressForMs(350);
            }
        }

        private void OnLivePlayerPlayingChanged(bool playing)
        {
            bool sup = playing || _voice.IsSpeaking;
            _handsFree.Suppressed = sup;
            if (!sup)
            {
                _handsFree.SuppressForMs(350);
                SafeUi(() =>
                {
                    if (_turnCompletedAwaitingFollowUp)
                    {
                        ScheduleFollowUpArmCheck(250);
                    }
                });
            }
        }

        private void OnHandsFreeSpeechStarted()
        {
            bool allowHf = _settings.HandsFreeEnabled || _followUpListening;
            if (_handsFree.Suppressed || _liveOn || _activeMic != null || !allowHf) return;
            FirePrefetchFrame();
            SafeUi(() =>
            {
                bool activeAllowed = _settings.HandsFreeEnabled || _followUpListening;
                if (_liveOn || _activeMic != null || !activeAllowed) return;
                bool isFollowUp = _followUpListening && !_settings.HandsFreeEnabled;
                if (isFollowUp && _followUpTimer != null)
                {
                    _followUpTimer.Stop();
                }
                RefreshExternalDisplay();
                _sounds.PlayListenStart();
                _waveformMeter.Active = true;
                SetMeterVisible(true);
                _overlay.Buddy.SetState(BuddyState.Listening, isFollowUp ? "Listening (follow-up)..." : "Listening");
                UpdateBrainStatus("Listening (mic)");
                UpdateHandsFreeUi();
                UpdateMiniHudStatus();
            });
        }

        private void OnHandsFreeLevelChanged(double level)
        {
            if (_liveOn || _activeMic != null || !_handsFree.IsRunning) return;
            double clamped = Math.Max(0.0, Math.Min(1.0, level));
            _overlay.Buddy.RawMicLevel = clamped;
        }

        private void OnHandsFreeBandsChanged(double[] bands)
        {
            if (_liveOn || _activeMic != null || !_handsFree.IsRunning || !_handsFree.IsSpeechActive) return;
            PushWaveformBands(bands);
        }

        private void OnHandsFreeSpeechEnded()
        {
            SafeUi(() =>
            {
                if (!_liveOn && _activeMic == null)
                {
                    _waveformMeter.Reset();
                    SetMeterVisible(false);
                    _overlay.Buddy.RawMicLevel = 0.0;
                }
                UpdateHandsFreeUi();
                UpdateMiniHudStatus();
            });
        }

        private void OnHandsFreeUtteranceCaptured(byte[] pcm, Point cursor)
        {
            bool fromFollowUp = _followUpListening && !_settings.HandsFreeEnabled;
            if (_handsFree.Suppressed || _liveOn || _activeMic != null || (!_settings.HandsFreeEnabled && !fromFollowUp)) return;
            if (pcm == null || pcm.Length < MicRecorder.SampleRate / 3)
            {
                SafeUi(() =>
                {
                    if (fromFollowUp)
                    {
                        CancelFollowUpWindow(resetVisuals: true);
                    }
                    else if (!_client.IsBusy && _overlay.Buddy.State == BuddyState.Listening)
                    {
                        _overlay.Buddy.SetState(BuddyState.Idle, "");
                        UpdateBrainStatus("Ready");
                    }
                });
                return;
            }
            SafeUi(() =>
            {
                bool wasFollowUp = _followUpListening && !_settings.HandsFreeEnabled;
                if (wasFollowUp)
                {
                    CancelFollowUpWindow(resetVisuals: false);
                }
                var ignored = HandleHandsFreeUtteranceAsync(pcm, cursor, wasFollowUp);
            });
        }

        private async Task HandleHandsFreeUtteranceAsync(byte[] pcm, Point cursor, bool fromFollowUp = false)
        {
            if (_handsFree.Suppressed || _liveOn || _activeMic != null || (!_settings.HandsFreeEnabled && !fromFollowUp)) return;
            if (!_client.IsConnected)
            {
                _overlay.Buddy.SetState(BuddyState.Idle, "");
                UpdateBrainStatus("Offline");
                return;
            }
            if (!EnsureDisclosureConsent(includeLive: _liveOn))
            {
                _overlay.Buddy.SetState(BuddyState.Idle, "");
                UpdateBrainStatus("Consent needed");
                return;
            }

            _sounds.PlayListenStop();
            _lastTaskFinished = false;
            bool keepWalkthrough = ((EffectiveTurnMode == "guide" || _settings.Mode == "auto") && _walkthrough.IsActive);
            if (!keepWalkthrough)
            {
                _pendingWalkthroughResetOnNewTask = false;
                _walkthrough.BeginNewTurn();
                _overlay.ClearAiMarks();
                _explainCard.ResetForNewTurn();
                _explainCard.Hide();
                SyncWalkthroughState(false);
            }
            else
            {
                _pendingWalkthroughResetOnNewTask = true;
            }
            RefreshClearInkVisibility();

            if (_settings.SttMode == "brain")
            {
                int pickedDisplayId = 0;
                if (!_capturer.HasPendingSnipFrame && _settings.AskMonitorBeforeCapture && !_capturer.IsPrivateMode)
                {
                    if (!TryPickMonitorForRequest(cursor, out pickedDisplayId))
                    {
                        _overlay.Buddy.SetState(BuddyState.Idle, "");
                        UpdateBrainStatus("Ready");
                        return;
                    }
                    if (pickedDisplayId == -1 || pickedDisplayId > 0)
                    {
                        _capturer.PinDisplayForNextFrames(pickedDisplayId, 15.0);
                        SyncMonitorPill();
                        AddStatusNote(FormatDisplayStatusNote(pickedDisplayId, null));
                    }
                }
                MarkTurnStarted();
                UpdateBrainStatus("Transcribing...");
                _overlay.Buddy.SetState(BuddyState.Thinking, "Transcribing");
                try
                {
                    if (pickedDisplayId == -1 || pickedDisplayId > 0)
                    {
                        _client.CaptureDisplayId = pickedDisplayId;
                        await _client.SendFrameOnceAsync(true);
                        await _client.SendClientStateAsync();
                    }
                    await SyncWakeWordClientStateAsync(!fromFollowUp);
                    _lastVoiceCursor = cursor;
                    await _client.SendAudioAsync(pcm, cursor);
                    SafeUi(RefreshFeatureBanner);
                }
                catch (Exception ex)
                {
                    _hadActiveTurnInProgress = false;
                    AppendLog("[hands-free voice error] " + ex.Message);
                    UpdateBrainStatus("Ready");
                }
                finally
                {
                    if ((pickedDisplayId == -1 || pickedDisplayId > 0) && _settings.CaptureDisplayId == 0)
                    {
                        _client.CaptureDisplayId = 0;
                    }
                }
                return;
            }

            UpdateBrainStatus("Transcribing...");
            _overlay.Buddy.SetState(BuddyState.Thinking, "Transcribing");
            try
            {
                string transcript = await VoiceEngine.TranscribeOfflineAsync(pcm, MicRecorder.SampleRate);
                if (string.IsNullOrWhiteSpace(transcript))
                {
                    _overlay.Buddy.SetState(BuddyState.Idle, "");
                    UpdateBrainStatus("Ready");
                    return;
                }
                if (_settings.WakeWordOnly && !fromFollowUp)
                {
                    string stripped;
                    if (!VoiceEngine.TryStripWakeWord(transcript, _settings.WakeWord, out stripped))
                    {
                        AppendLog("[wake-word] ignored (no wake word): " + transcript);
                        _overlay.Buddy.SetState(BuddyState.Idle, "");
                        UpdateBrainStatus("Ready");
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(stripped))
                    {
                        AddStatusNote("Wake word heard \u2014 say your command");
                        _overlay.Buddy.SetState(BuddyState.Idle, "");
                        UpdateBrainStatus("Ready");
                        return;
                    }
                    transcript = stripped;
                }
                await SubmitPromptTextAsync(transcript, cursor, allowMacroExpand: true);
            }
            catch (Exception ex)
            {
                AppendLog("[hands-free voice error] " + ex.Message);
                UpdateBrainStatus("Ready");
            }
        }

        // --- Ask & Push-to-Talk ---
        private async void SubmitPrompt()
        {
            string text = _promptBox.Text.Trim();
            if (string.IsNullOrEmpty(text)) return;
            _promptBox.Clear();
            await SubmitPromptTextAsync(text);
        }

        private async Task SubmitPromptTextAsync(string text, Point? cursorOverride = null, bool allowMacroExpand = true, bool isBoardClarify = false, bool isGuideClarify = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            if (!isBoardClarify && !isGuideClarify)
            {
                Task localTask;
                if (TryHandleLocalV050Command(text, out localTask))
                {
                    if (localTask != null) await localTask;
                    return;
                }
            }

            if (allowMacroExpand && !isBoardClarify && !isGuideClarify)
            {
                var matched = MacroStore.Match(_macros, text, GetActiveAppName());
                if (matched != null && !string.IsNullOrWhiteSpace(matched.Prompt))
                {
                    AddStatusNote("Macro: " + matched.Trigger);
                    if (!string.IsNullOrWhiteSpace(matched.Mode))
                    {
                        bool modeOk = await EnsureModeAsync(matched.Mode);
                        if (!modeOk) return;
                    }
                    text = matched.Prompt;
                }
            }

            if (!EnsureDisclosureConsent(includeLive: _liveOn))
            {
                ClearClarifyTurnState(disarmBoard: true);
                _pendingPromptAfterConsent = text;
                return;
            }
            _pendingPromptAfterConsent = null;

            int pickedDisplayId = 0;
            if (!isBoardClarify && !isGuideClarify && !_capturer.HasPendingSnipFrame && _settings.AskMonitorBeforeCapture && !_capturer.IsPrivateMode && !PromptExplicitlyNamesDisplay(text))
            {
                if (!TryPickMonitorForRequest(cursorOverride, out pickedDisplayId))
                {
                    return;
                }
                if (pickedDisplayId == -1 || pickedDisplayId > 0)
                {
                    _capturer.PinDisplayForNextFrames(pickedDisplayId, 15.0);
                    SyncMonitorPill();
                    AddStatusNote(FormatDisplayStatusNote(pickedDisplayId, null));
                }
            }

            RefreshExternalDisplay();
            MarkTurnStarted();
            _voice.StopSpeaking();
            _livePlayer.Flush();
            _lastTaskFinished = false;

            if (isBoardClarify && _whiteboard != null && !_whiteboard.IsDisposed && _whiteboard.Visible && _whiteboard.HasSteps)
            {
                _clarifyTurnActive = true;
                _clarifyFromBoard = true;
                _clarifyFromGuideCard = false;
                _whiteboardSessionActive = true;
                _whiteboard.ArmClarificationInsert();
                _whiteboard.SetClarifyBusy(true);
                _pendingWalkthroughResetOnNewTask = false;
            }
            else if (isGuideClarify && _explainCard != null && !_explainCard.IsDisposed && _explainCard.Visible)
            {
                _clarifyTurnActive = true;
                _clarifyFromBoard = false;
                _clarifyFromGuideCard = true;
                _walkthrough.ArmClarificationInsert();
                if (_client.CaptureDisplayId == 0 && _capturer.LastCapturedDisplayId > 0)
                {
                    _capturer.PinDisplayForNextFrames(_capturer.LastCapturedDisplayId, 15.0);
                }
                _explainCard.SetClarifyBusy(true);
                _pendingWalkthroughResetOnNewTask = false;
            }
            else
            {
                ClearClarifyTurnState(disarmBoard: true);
                bool keepWalkthrough = ((EffectiveTurnMode == "guide" || _settings.Mode == "auto") && _walkthrough.IsActive);
                if (!keepWalkthrough)
                {
                    _pendingWalkthroughResetOnNewTask = false;
                    _walkthrough.BeginNewTurn();
                    _overlay.ClearAiMarks();
                    _explainCard.ResetForNewTurn();
                    _explainCard.Hide();
                    SyncWalkthroughState(false);
                }
                else
                {
                    _pendingWalkthroughResetOnNewTask = true;
                }
            }
            RefreshClearInkVisibility();
            AddStatusNote((isBoardClarify || isGuideClarify ? "Clarify: " : "You: ") + text);
            _overlay.Buddy.ShowTranscript(text);
            UpdateBrainStatus("Thinking...");
            _overlay.Buddy.SetState(BuddyState.Thinking, "Thinking");
            UpdateDisclosureUi();
            try
            {
                if (!_client.IsConnected) await StartBrainAndConnectAsync();
                if (pickedDisplayId == -1 || pickedDisplayId > 0)
                {
                    _client.CaptureDisplayId = pickedDisplayId;
                    await _client.SendFrameOnceAsync(true);
                    await _client.SendClientStateAsync();
                }
                if (isBoardClarify && _whiteboard != null && !_whiteboard.IsDisposed)
                {
                    await _client.PushClientStateNowAsync(_whiteboard.GetActiveStepContext(true));
                }
                else if (isGuideClarify && _explainCard != null && !_explainCard.IsDisposed)
                {
                    await _client.PushClientStateNowAsync(_explainCard.GetActiveStepContext(true));
                }
                await _client.SendTextAsync(text, cursorOverride);
                RefreshFeatureBanner();
            }
            catch (Exception ex)
            {
                _hadActiveTurnInProgress = false;
                ClearClarifyTurnState(disarmBoard: true);
                AppendLog("[send error] " + ex.Message);
                _overlay.Buddy.SetState(BuddyState.Error, "Error");
                UpdateBrainStatus("Ready");
                UpdateDisclosureUi();
            }
            finally
            {
                if ((pickedDisplayId == -1 || pickedDisplayId > 0) && _settings.CaptureDisplayId == 0)
                {
                    _client.CaptureDisplayId = 0;
                }
            }
        }

        private void StartPushToTalk()
        {
            StartPushToTalk(false);
        }

        private void StartPushToTalk(bool fromBoardClarifyMic)
        {
            if (_activeMic != null || _liveOn) return;
            CancelFollowUpWindow(resetVisuals: false);
            FirePrefetchFrame();
            if (_handsFree.IsRunning)
            {
                try { _handsFree.Stop(); } catch { }
            }
            RefreshExternalDisplay();
            _voice.StopSpeaking();
            _livePlayer.Flush();
            _lastTaskFinished = false;
            bool boardVisibleWithSteps = (_whiteboard != null && !_whiteboard.IsDisposed && _whiteboard.Visible && _whiteboard.HasSteps);
            bool keepWalkthrough = fromBoardClarifyMic || boardVisibleWithSteps || ((EffectiveTurnMode == "guide" || _settings.Mode == "auto") && _walkthrough.IsActive);
            if (!keepWalkthrough)
            {
                _pendingWalkthroughResetOnNewTask = false;
                _walkthrough.BeginNewTurn();
                _overlay.ClearAiMarks();
                _explainCard.ResetForNewTurn();
                _explainCard.Hide();
                SyncWalkthroughState(false);
            }
            else if (!fromBoardClarifyMic && !boardVisibleWithSteps)
            {
                _pendingWalkthroughResetOnNewTask = true;
            }
            RefreshClearInkVisibility();
            try
            {
                _activeMic = new MicRecorder(_settings.MicDevice, recordToBuffer: true);
                _activeMic.OnBands += OnActiveMicBands;
                _sounds.PlayListenStart();
                SetMicVisualState(listening: true);
                if (fromBoardClarifyMic && _whiteboard != null && !_whiteboard.IsDisposed)
                {
                    _whiteboard.SetClarifyMicRecording(true);
                }
                _waveformMeter.Active = true;
                SetMeterVisible(true);
                _overlay.Buddy.SetState(BuddyState.Listening, "Listening");
                UpdateBrainStatus("Listening (mic)");
                UpdateDisclosureUi();
                UpdateMiniHudStatus();
                _micPollTimer.Start();
            }
            catch (Exception ex)
            {
                _boardClarifyMicActive = false;
                if (_whiteboard != null && !_whiteboard.IsDisposed) _whiteboard.SetClarifyMicRecording(false);
                AppendLog("[mic error] " + ex.Message);
                SyncHandsFreeRuntime();
            }
        }

        private void SetMicVisualState(bool listening)
        {
            _micBtn.OutlineOnly = !listening;
            _micBtn.FillColor = FreefallTheme.Canopy;
            _micBtn.BorderColor = FreefallTheme.Canopy;
            _micBtn.TextColor = listening ? Color.White : FreefallTheme.Canopy;
            _talkKeycap.Lit = listening;
        }

        private void PollMic()
        {
            if (_activeMic == null) return;
            try
            {
                _activeMic.Poll();
                double norm = _activeMic.LastLevel;
                _overlay.Buddy.RawMicLevel = norm;
            }
            catch { }
        }

        private async void StopPushToTalk()
        {
            if (_activeMic == null) return;
            _micPollTimer.Stop();
            _miniHudToggleRecording = false;
            bool wasBoardMic = _boardClarifyMicActive;
            _boardClarifyMicActive = false;
            if (_whiteboard != null && !_whiteboard.IsDisposed) _whiteboard.SetClarifyMicRecording(false);
            _waveformMeter.Reset();
            SetMeterVisible(false);
            _overlay.Buddy.RawMicLevel = 0.0;
            SetMicVisualState(listening: false);

            Point cursorAtRelease = Win32.CursorPosition();
            int peakHeard = _activeMic.MaxPeak;
            byte[] pcm = _activeMic.StopAndGetPcm();
            _activeMic = null;
            SyncHandsFreeRuntime();
            UpdateDisclosureUi();
            UpdateMiniHudStatus();

            if (pcm == null || pcm.Length < MicRecorder.SampleRate / 3)
            {
                ClearClarifyTurnState(disarmBoard: true);
                _overlay.Buddy.SetState(BuddyState.Idle, "");
                UpdateBrainStatus("Ready");
                return;
            }
            if (peakHeard < 120)
            {
                ClearClarifyTurnState(disarmBoard: true);
                AddStatusNote("(Mic audio was silent — pick your mic in Settings > Voice)");
                _overlay.Buddy.SetState(BuddyState.Idle, "");
                UpdateBrainStatus("Ready");
                return;
            }

            if (!EnsureDisclosureConsent(includeLive: _liveOn))
            {
                ClearClarifyTurnState(disarmBoard: true);
                _overlay.Buddy.SetState(BuddyState.Idle, "");
                UpdateBrainStatus("Consent needed");
                return;
            }

            _sounds.PlayListenStop();
            bool boardVisibleWithSteps = (_whiteboard != null && !_whiteboard.IsDisposed && _whiteboard.Visible && _whiteboard.HasSteps);

            if (_settings.SttMode == "brain")
            {
                int pickedDisplayId = 0;
                if (!wasBoardMic && !boardVisibleWithSteps && !_capturer.HasPendingSnipFrame && _settings.AskMonitorBeforeCapture && !_capturer.IsPrivateMode)
                {
                    if (!TryPickMonitorForRequest(cursorAtRelease, out pickedDisplayId))
                    {
                        _overlay.Buddy.SetState(BuddyState.Idle, "");
                        UpdateBrainStatus("Ready");
                        return;
                    }
                    if (pickedDisplayId == -1 || pickedDisplayId > 0)
                    {
                        _capturer.PinDisplayForNextFrames(pickedDisplayId, 15.0);
                        SyncMonitorPill();
                        AddStatusNote(FormatDisplayStatusNote(pickedDisplayId, null));
                    }
                }
                bool armBoardFollowUp = wasBoardMic || boardVisibleWithSteps;
                if (armBoardFollowUp && _whiteboard != null && !_whiteboard.IsDisposed)
                {
                    _clarifyTurnActive = true;
                    _clarifyFromBoard = true;
                    _clarifyFromGuideCard = false;
                    _whiteboardSessionActive = true;
                    _whiteboard.ArmClarificationInsert();
                    _whiteboard.SetClarifyBusy(true);
                }
                MarkTurnStarted();
                UpdateBrainStatus("Transcribing...");
                _overlay.Buddy.SetState(BuddyState.Thinking, "Transcribing");
                try
                {
                    if (!_client.IsConnected) await StartBrainAndConnectAsync();
                    if (pickedDisplayId == -1 || pickedDisplayId > 0)
                    {
                        _client.CaptureDisplayId = pickedDisplayId;
                        await _client.SendFrameOnceAsync(true);
                        await _client.SendClientStateAsync();
                    }
                    if (armBoardFollowUp && _whiteboard != null && !_whiteboard.IsDisposed)
                    {
                        await _client.PushClientStateNowAsync(_whiteboard.GetActiveStepContext(true));
                    }
                    await SyncWakeWordClientStateAsync(false);
                    _lastVoiceCursor = cursorAtRelease;
                    await _client.SendAudioAsync(pcm, cursorAtRelease);
                    SafeUi(RefreshFeatureBanner);
                }
                catch (Exception ex)
                {
                    _hadActiveTurnInProgress = false;
                    ClearClarifyTurnState(disarmBoard: true);
                    AppendLog("[voice error] " + ex.Message);
                    UpdateBrainStatus("Ready");
                }
                finally
                {
                    if ((pickedDisplayId == -1 || pickedDisplayId > 0) && _settings.CaptureDisplayId == 0)
                    {
                        _client.CaptureDisplayId = 0;
                    }
                }
                return;
            }

            UpdateBrainStatus("Transcribing...");
            _overlay.Buddy.SetState(BuddyState.Thinking, "Transcribing");
            try
            {
                string transcript = await VoiceEngine.TranscribeOfflineAsync(pcm, MicRecorder.SampleRate);
                if (string.IsNullOrWhiteSpace(transcript))
                {
                    ClearClarifyTurnState(disarmBoard: true);
                    AddStatusNote("(No speech heard)");
                    _overlay.Buddy.SetState(BuddyState.Idle, "");
                    UpdateBrainStatus("Ready");
                    return;
                }
                bool isBoardFollowUp = (wasBoardMic || boardVisibleWithSteps) && !IsNavigationVoiceCommand(transcript);
                await SubmitPromptTextAsync(transcript, cursorAtRelease, allowMacroExpand: !isBoardFollowUp, isBoardClarify: isBoardFollowUp, isGuideClarify: false);
            }
            catch (Exception ex)
            {
                ClearClarifyTurnState(disarmBoard: true);
                AppendLog("[voice error] " + ex.Message);
                UpdateBrainStatus("Ready");
            }
        }

        // --- Single Esc, Guide walkthrough, Stop & Takeover ---
        private void OnSingleEscape()
        {
            _hadActiveTurnInProgress = false;
            CancelFollowUpWindow(resetVisuals: true);
            _voice.StopSpeaking();
            _livePlayer.Flush();

            if (_walkthrough.TryDismissIfActive())
            {
                _overlay.DismissGuideInk();
                _overlay.Buddy.ClearBubble();
                _overlay.Buddy.SetState(BuddyState.Idle, "");
                _explainCard.Hide();
            }
            else if (_explainCard.Visible)
            {
                _overlay.DismissGuideInk();
                _explainCard.Hide();
            }

            if (_overlay.ActiveTool != PenTool.Cursor)
            {
                _overlay.SetPenTool(PenTool.Cursor);
                UpdatePenButtonStyle();
            }
            RefreshClearInkVisibility();
        }

        private void OnWalkthroughDismissed()
        {
            _pendingWalkthroughResetOnNewTask = false;
            SyncWalkthroughState(false);
            _overlay.DismissGuideInk();
            _explainCard.Hide();
            RefreshClearInkVisibility();
        }

        private void ClearVisuals()
        {
            _pendingWalkthroughResetOnNewTask = false;
            _whiteboardSessionActive = false;
            if (_whiteboard != null && !_whiteboard.IsDisposed) _whiteboard.EndSession();
            _walkthrough.Dismiss();
            SyncWalkthroughState(false);
            _overlay.ClearMarks();
            _overlay.Buddy.ClearBubble();
            _explainCard.Hide();
            _voice.StopSpeaking();
            _livePlayer.Flush();
            RefreshClearInkVisibility();
        }

        private void AcknowledgeAndDismissGuide()
        {
            _pendingWalkthroughResetOnNewTask = false;
            _whiteboardSessionActive = false;
            if (_whiteboard != null && !_whiteboard.IsDisposed) _whiteboard.EndSession();
            _walkthrough.Dismiss();
            SyncWalkthroughState(false);
            _voice.StopSpeaking();
            _overlay.DismissGuideInk();
            _overlay.Buddy.ClearBubble();
            _overlay.Buddy.SetState(BuddyState.Idle, "");
            _explainCard.Hide();
            RefreshClearInkVisibility();
        }

        private void OnWalkthroughControlReceived(string action)
        {
            if (string.IsNullOrWhiteSpace(action)) return;
            SafeUi(() =>
            {
                _pendingWalkthroughResetOnNewTask = false;
                ClearClarifyTurnState(disarmBoard: true);
                string norm = action.Trim().ToLowerInvariant();
                if (_whiteboard != null && !_whiteboard.IsDisposed && _whiteboard.Visible && _whiteboard.HasSteps)
                {
                    switch (norm)
                    {
                        case "next":
                            _whiteboard.StepNext(speakNarration: true);
                            return;
                        case "prev":
                            _whiteboard.StepBack(speakNarration: true);
                            return;
                        case "repeat":
                            _whiteboard.ReplayCurrentStep(speakNarration: true);
                            return;
                        case "dismiss":
                            _whiteboardSessionActive = false;
                            _whiteboard.EndSession();
                            _voice.StopSpeaking();
                            _whiteboard.Hide();
                            SyncWalkthroughState(_walkthrough.IsActive);
                            return;
                    }
                }
                switch (norm)
                {
                    case "next":
                        OnGuideNextClicked();
                        break;
                    case "prev":
                        OnGuideBackClicked();
                        break;
                    case "repeat":
                        OnGuideReplayClicked();
                        break;
                    case "dismiss":
                        AcknowledgeAndDismissGuide();
                        break;
                }
            });
        }

        private Point? GetExplainCardAnchor()
        {
            if (_capturer != null && _capturer.LastCapturedDisplayId > 0)
            {
                try
                {
                    var displays = Win32.ListDisplaysWithApps();
                    for (int i = 0; i < displays.Count; i++)
                    {
                        var d = displays[i];
                        if (d != null && d.Id == _capturer.LastCapturedDisplayId && d.Width > 0 && d.Height > 0)
                        {
                            Screen capturedScr = Screen.FromPoint(new Point(d.X + d.Width / 2, d.Y + d.Height / 2));
                            Screen formScr = Visible ? Screen.FromPoint(Location) : null;
                            if (capturedScr != null &&
                                (formScr == null || !string.Equals(capturedScr.DeviceName, formScr.DeviceName, StringComparison.OrdinalIgnoreCase)))
                            {
                                Rectangle work = capturedScr.WorkingArea;
                                return new Point(work.Right - 460, work.Bottom - 20);
                            }
                            break;
                        }
                    }
                }
                catch { }
            }
            return Visible ? (Point?)Location : null;
        }

        private void OnGuideMarkReceived(ScreenMark mark, Point? focusPoint)
        {
            bool paintLiveNow;
            bool replaceExistingMarks;
            _walkthrough.AddMark(mark, focusPoint, out paintLiveNow, out replaceExistingMarks);
            if (paintLiveNow)
            {
                if (focusPoint.HasValue) _overlay.Buddy.FlyTo(focusPoint.Value, true);
                var cur = _walkthrough.CurrentSnapshot();
                if (replaceExistingMarks && cur != null && cur.Step != null)
                {
                    _overlay.ReplaceAiMarks(cur.Step.Marks, cur.StepBadgeText);
                }
                else
                {
                    _overlay.AddMark(mark);
                }
                SafeUi(() =>
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                    _overlay.Buddy.ClearBubble();
                    if (!_whiteboardSessionActive && cur != null && cur.Step != null && !string.IsNullOrWhiteSpace(cur.Step.SayText))
                    {
                        _explainCard.ShowStep(cur, GetExplainCardAnchor());
                    }
                    RefreshClearInkVisibility();
                });
            }
        }

        private bool OnGuideClearReceived()
        {
            bool cleared = _walkthrough.HandleClear();
            SafeUi(RefreshClearInkVisibility);
            return cleared;
        }

        private void OnGuideNextClicked()
        {
            var next = _walkthrough.NextStep();
            if (next == null)
            {
                AcknowledgeAndDismissGuide();
                return;
            }
            PresentGuideStep(next, speak: true);
        }

        private void OnGuideBackClicked()
        {
            var prev = _walkthrough.PrevStep();
            if (prev != null) PresentGuideStep(prev, speak: true);
        }

        private void OnGuideReplayClicked()
        {
            var cur = _walkthrough.CurrentSnapshot();
            if (cur != null && cur.Step != null && !string.IsNullOrWhiteSpace(cur.Step.SayText))
            {
                _voice.Speak(cur.Step.SayText, interrupt: true);
            }
        }

        private void PresentGuideStep(GuideViewSnapshot snap, bool speak)
        {
            if (snap == null || snap.Step == null) return;
            _overlay.ReplaceAiMarks(snap.Step.Marks, snap.StepBadgeText);
            _overlay.Buddy.DismissTranscriptBubble();
            _overlay.Buddy.ClearBubble();
            RefreshClearInkVisibility();
            if (snap.Step.FocusPoint.HasValue)
            {
                _overlay.Buddy.FlyTo(snap.Step.FocusPoint.Value, true);
            }
            if (!string.IsNullOrWhiteSpace(snap.Step.SayText))
            {
                _explainCard.ShowStep(snap, GetExplainCardAnchor());
                _sounds.PlayStep();
                if (speak) _voice.Speak(snap.Step.SayText, interrupt: true);
            }
            else
            {
                _sounds.PlayStep();
            }
            PushBoardContextAsync();
        }

        private async void TriggerEmergencyStop(string reason)
        {
            _hadActiveTurnInProgress = false;
            CancelActiveRoutineReplay();
            ClearClarifyTurnState(disarmBoard: true);
            CancelFollowUpWindow(resetVisuals: false);
            _client.ResumeExecution();
            UpdateNowPauseButtonStyle();
            _sounds.PlayError();
            _voice.StopSpeaking();
            _livePlayer.Flush();
            _executor.ReleaseAllHeld();
            _overlay.SetPenTool(PenTool.Cursor);
            UpdatePenButtonStyle();
            _overlay.Buddy.SetState(BuddyState.Paused, "Stopped");
            AddStatusNote("Stopped (" + reason + ")");
            UpdateBrainStatus("Paused");
            if (_liveOn)
            {
                await StopLiveModeAsync();
            }
            UpdateDisclosureUi();
            try { await _client.SendNackAsync("escape"); } catch { }
            UpdateNowPauseButtonStyle();
        }

        private async void TriggerUserTakeover(string kind)
        {
            _hadActiveTurnInProgress = false;
            CancelActiveRoutineReplay();
            ClearClarifyTurnState(disarmBoard: true);
            CancelFollowUpWindow(resetVisuals: false);
            _client.ResumeExecution();
            UpdateNowPauseButtonStyle();
            _executor.ReleaseAllHeld();
            string reasonNote = "Paused: user took over (" + (kind ?? "input") + ")";
            if (_activeTask != null)
            {
                if (_activeTask.Notes == null) _activeTask.Notes = new List<string>();
                _activeTask.Notes.Add(reasonNote);
                HistoryStore.Save(_history);
            }
            _overlay.Buddy.SetState(BuddyState.Paused, "Paused");
            _overlay.Buddy.ShowSay("Paused — you took over.");
            AddStatusNote("Paused (user " + kind + ")");
            UpdateBrainStatus("Paused");
            UpdateDisclosureUi();
            try { await _client.SendNackAsync("user-input"); } catch { }
            UpdateNowPauseButtonStyle();
        }

        // --- Protocol Events -> Now Card & HistoryStore ---
        private void OnTranscriptReceived(string text)
        {
            SafeUi(() =>
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    _hadActiveTurnInProgress = false;
                    ClearClarifyTurnState(disarmBoard: true);
                    CancelFollowUpWindow(resetVisuals: false);
                    AddStatusNote("(No speech heard \u2014 hold " + _hooks.PttHotkey + " while talking, or check Settings > Voice)");
                    _overlay.Buddy.SetState(BuddyState.Idle, "");
                    UpdateBrainStatus("Ready");
                    return;
                }
                if (IsLocalV050VoiceTrigger(text))
                {
                    AddStatusNote("Voice: " + text);
                    _overlay.Buddy.ShowTranscript(text);
                    var cancelTask = _client.SendNackAsync("local-command");
                    if (cancelTask != null)
                    {
                        cancelTask.ContinueWith(t => { if (t.Exception != null) { } }, TaskContinuationOptions.OnlyOnFaulted);
                    }
                    _hadActiveTurnInProgress = false;
                    UpdateBrainStatus("Ready");
                    Task localTask;
                    TryHandleLocalV050Command(text, out localTask);
                    return;
                }
                AddStatusNote("Voice: " + text);
                _overlay.Buddy.ShowTranscript(text);
                UpdateBrainStatus("Thinking");
                if (_client != null && _client.IsConnected && _client.CaptureDisplayId == 0 && !_client.IsPrivateMode && !_capturer.HasPendingSnipFrame)
                {
                    string routeReason;
                    int suggested = _capturer.SuggestDisplayForPrompt(text, _lastVoiceCursor, out routeReason);
                    if ((suggested == -1 || suggested > 0) && suggested != _capturer.LastCapturedDisplayId)
                    {
                        var routeTask = _client.PrepareDisplayForPromptAsync(text, _lastVoiceCursor);
                        if (routeTask != null)
                        {
                            routeTask.ContinueWith(t => { if (t.Exception != null) { } }, TaskContinuationOptions.OnlyOnFaulted);
                        }
                    }
                }
            });
        }

        private void OnSayReceived(string text)
        {
            string trimmedSay = (text ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmedSay))
            {
                _taskSpokeCount++;
                _lastSpokenInTask = trimmedSay;
            }

            if (_whiteboard != null && !_whiteboard.IsDisposed && (_whiteboardSessionActive || _whiteboard.IsSessionActive || (_clarifyFromBoard && _whiteboard.Visible)))
            {
                // Keep any paired on-screen Guide marks aligned with whiteboard step indices
                if (!_clarifyFromBoard)
                {
                    bool ignoredWalkSpeak;
                    _walkthrough.AddSay(trimmedSay, out ignoredWalkSpeak);
                }
                SyncWalkthroughState(true);
                SafeUi(() =>
                {
                    if (_whiteboard == null || _whiteboard.IsDisposed) return;
                    _overlay.Buddy.DismissTranscriptBubble();
                    _overlay.Buddy.ClearBubble();
                    _explainCard.Hide();
                    bool speakNow;
                    _whiteboard.AddNarration(trimmedSay, out speakNow);
                    if (speakNow)
                    {
                        _sounds.PlayStep();
                        _voice.Speak(trimmedSay, interrupt: true);
                        AddStatusNote("Board: " + (trimmedSay.Length > 64 ? trimmedSay.Substring(0, 64) + "..." : trimmedSay));
                    }
                });
                return;
            }

            if (_clarifyFromGuideCard && _explainCard != null && !_explainCard.IsDisposed)
            {
                if (_walkthrough.IsActive || _walkthrough.IsAwaitingClarification)
                {
                    bool speakNow;
                    var snap = _walkthrough.AddSay(trimmedSay, out speakNow);
                    if (snap == null) return;
                    SyncWalkthroughState(true);
                    SafeUi(() =>
                    {
                        _overlay.Buddy.DismissTranscriptBubble();
                        _overlay.Buddy.ClearBubble();
                        _explainCard.SetClarifyBusy(false);
                        _explainCard.SetClarifyExpanded(false);
                        if (speakNow)
                        {
                            // Clear old step's highlights cleanly and display only the new clarification step's marks
                            _overlay.ReplaceAiMarks(snap.Step.Marks, snap.StepBadgeText);
                            if (snap.Step.FocusPoint.HasValue) _overlay.Buddy.FlyTo(snap.Step.FocusPoint.Value, true);
                            _explainCard.ShowStep(snap, GetExplainCardAnchor());
                            _sounds.PlayStep();
                            _voice.Speak(snap.Step.SayText, interrupt: true);
                            AddStatusNote("Clarify: " + (trimmedSay.Length > 64 ? trimmedSay.Substring(0, 64) + "..." : trimmedSay));
                        }
                        else
                        {
                            // Queued clarification step 2..N: keep current step visible/speaking and only update step count
                            _explainCard.ShowStep(snap, GetExplainCardAnchor());
                        }
                        RefreshClearInkVisibility();
                    });
                    return;
                }

                SafeUi(() =>
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                    _overlay.Buddy.ClearBubble();
                    _explainCard.SetClarifyBusy(false);
                    _explainCard.SetClarifyExpanded(false);
                    _explainCard.ShowAnswer(trimmedSay, GetExplainCardAnchor(), ShouldOfferFixAction(trimmedSay));
                    _sounds.PlayStep();
                    _voice.Speak(trimmedSay, interrupt: true);
                    AddStatusNote("Clarify: " + (trimmedSay.Length > 64 ? trimmedSay.Substring(0, 64) + "..." : trimmedSay));
                });
                return;
            }

            if (EffectiveTurnMode == "guide" || _taskWasEscalated || _walkthrough.IsActive)
            {
                bool speakNow;
                var snap = _walkthrough.AddSay(text, out speakNow);
                if (snap == null) return;
                SyncWalkthroughState(true);
                SafeUi(() =>
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                    _overlay.Buddy.ClearBubble();
                    Point? anchor = GetExplainCardAnchor();
                    if (speakNow)
                    {
                        if (snap.Step.Marks.Count > 0 && !string.IsNullOrEmpty(snap.StepBadgeText))
                        {
                            _overlay.ReplaceAiMarks(snap.Step.Marks, snap.StepBadgeText);
                        }
                        if (snap.Step.FocusPoint.HasValue) _overlay.Buddy.FlyTo(snap.Step.FocusPoint.Value, true);
                        _explainCard.ShowStep(snap, anchor);
                        _sounds.PlayStep();
                        _voice.Speak(snap.Step.SayText, interrupt: true);
                        AddStatusNote("Updraft: " + (text.Length > 64 ? text.Substring(0, 64) + "..." : text));
                    }
                    else
                    {
                        if (snap.Step != null && snap.Step.Marks.Count > 0)
                        {
                            _overlay.ReplaceAiMarks(snap.Step.Marks, snap.StepBadgeText);
                        }
                        _explainCard.ShowStep(snap, anchor);
                    }
                    RefreshClearInkVisibility();
                });
                return;
            }

            SafeUi(() =>
            {
                if (text.Length > 60)
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                    _overlay.Buddy.ClearBubble();
                    _explainCard.ShowMessage(text, GetExplainCardAnchor());
                }
                else
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                    _overlay.Buddy.ShowSay(text);
                }
                _voice.Speak(text, interrupt: false);
                AddStatusNote("Updraft: " + (text.Length > 64 ? text.Substring(0, 64) + "..." : text));
            });
        }

        private void HandleTaskLifecycleTransition(string title, string state)
        {
            bool preserveBoardClarify = _clarifyFromBoard && _whiteboard != null && !_whiteboard.IsDisposed && _whiteboard.Visible;
            bool preserveGuideClarify = _clarifyFromGuideCard && _explainCard != null && !_explainCard.IsDisposed && _explainCard.Visible;

            if (state == "active" && _lastTaskFinished)
            {
                ResetTaskSpeechTracking();
                if (!preserveBoardClarify)
                {
                    _whiteboardSessionActive = false;
                    if (_whiteboard != null && !_whiteboard.IsDisposed) _whiteboard.EndSession();
                }
            }
            if (state == "active" && (_lastTaskFinished || _pendingWalkthroughResetOnNewTask) && (EffectiveTurnMode == "guide" || _settings.Mode == "auto"))
            {
                _lastTaskFinished = false;
                _pendingWalkthroughResetOnNewTask = false;
                if (!preserveBoardClarify && !preserveGuideClarify)
                {
                    _whiteboardSessionActive = false;
                    if (_whiteboard != null && !_whiteboard.IsDisposed) _whiteboard.EndSession();
                    _walkthrough.BeginNewTurn();
                    SyncWalkthroughState(false);
                    _overlay.ClearAiMarks();
                    SafeUi(() =>
                    {
                        _explainCard.ResetForNewTurn();
                        _explainCard.Hide();
                        RefreshClearInkVisibility();
                    });
                }
            }
            else if (state == "done" || state == "stopped")
            {
                _lastTaskFinished = true;
                ClearClarifyTurnState(disarmBoard: true);
            }

            SafeUi(() =>
            {
                if (state == "done" || state == "stopped")
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                    if (_client.IsPaused) _client.ResumeExecution();
                    UpdateNowPauseButtonStyle();
                }
                if (state == "done" && !_walkthrough.IsActive)
                {
                    _overlay.Buddy.SetState(BuddyState.Done, "Done");
                    if (EffectiveTurnMode == "drive")
                    {
                        SetCanUndoLastDrive(true);
                    }
                    if (EffectiveTurnMode != "guide")
                    {
                        _sounds.PlayDone();
                    }
                }
                if (state == "done")
                {
                    MarkTurnFinishedForFollowUp();
                }
                else if (state == "stopped")
                {
                    _hadActiveTurnInProgress = false;
                    CancelFollowUpWindow(resetVisuals: false);
                }
            });
        }

        private readonly HashSet<string> _terminalTaskRunKeys = new HashSet<string>(StringComparer.Ordinal);

        private void OnTaskDetailUpdated(TaskUpdateEvent ev)
        {
            if (ev == null) return;
            string sid = _client.SessionId ?? "local";
            string runKey = HistoryStore.MakeRunKey(sid, ev.TaskId);
            bool isTerminalState =
                string.Equals(ev.State, "done", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ev.State, "stopped", StringComparison.OrdinalIgnoreCase);

            // Detect stale re-broadcasts of already-finished older tasks (publish_tasks() emits every
            // task in the session whenever a new task starts or finishes). Ignoring stale terminal
            // broadcasts prevents earlier tasks from wiping active Clarify state or re-speaking answers!
            bool wasAlreadyTerminal = _terminalTaskRunKeys.Contains(runKey);
            if (!wasAlreadyTerminal)
            {
                for (int i = 0; i < _history.Count; i++)
                {
                    if (_history[i].RunKey == runKey)
                    {
                        string prevState = _history[i].State ?? "";
                        if (string.Equals(prevState, "done", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(prevState, "stopped", StringComparison.OrdinalIgnoreCase))
                        {
                            wasAlreadyTerminal = true;
                            _terminalTaskRunKeys.Add(runKey);
                        }
                        break;
                    }
                }
            }

            if (isTerminalState)
            {
                _terminalTaskRunKeys.Add(runKey);
            }
            else if (string.Equals(ev.State, "active", StringComparison.OrdinalIgnoreCase))
            {
                // A reactivated task may transition to terminal again later.
                _terminalTaskRunKeys.Remove(runKey);
            }

            bool shouldRunLifecycle = !isTerminalState || !wasAlreadyTerminal;
            if (shouldRunLifecycle)
            {
                HandleTaskLifecycleTransition(ev.Title, ev.State);
            }

            SafeUi(() =>
            {
                bool wasAlreadyDone = _announcedDoneRunKeys.Contains(runKey) || wasAlreadyTerminal;

                var entry = HistoryStore.UpsertTask(_history, sid, ev.TaskId, ev.Title, ev.State, EffectiveTurnMode, ev.Notes);
                if (entry != null)
                {
                    if (ev.State == "active") _activeTask = entry;
                    else if (_activeTask != null && _activeTask.RunKey == entry.RunKey && isTerminalState)
                    {
                        _activeTask = HistoryStore.FindActiveTask(_history, sid);
                        if (_activeTask == null && _client.IsPaused)
                        {
                            _client.ResumeExecution();
                        }
                    }
                }
                HistoryStore.Save(_history);
                UpdateNowPauseButtonStyle();
                SyncUiTimer();
                RefreshTaskViews();
                UpdateDisclosureUi();

                if (string.Equals(ev.State, "done", StringComparison.OrdinalIgnoreCase) && !wasAlreadyDone)
                {
                    _announcedDoneRunKeys.Add(runKey);
                    // When an interactive Guide walkthrough is active, Step 1..N are already narrated
                    // interactively via OnSayReceived — do not interrupt by reading the summary aloud.
                    if (!_walkthrough.IsActive)
                    {
                        string summary = ExtractDoneSummaryFromTask(ev);
                        if (!string.IsNullOrEmpty(summary))
                        {
                            AnnounceTaskDoneSummary(ev.TaskId, summary);
                        }
                    }
                }
            });
        }

        private static string NormalizeSpeechCompare(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var sb = new System.Text.StringBuilder(s.Length);
            bool prevSpace = false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (char.IsWhiteSpace(ch))
                {
                    if (!prevSpace && sb.Length > 0) sb.Append(' ');
                    prevSpace = true;
                }
                else
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    prevSpace = false;
                }
            }
            return sb.ToString().Trim();
        }

        private static bool IsSubstantiveDoneSummary(string text)
        {
            string s = (text ?? "").Trim();
            if (string.IsNullOrEmpty(s)) return false;
            string low = s.ToLowerInvariant().TrimEnd('.', '!', '?');
            if (low == "done" || low == "completed" || low == "complete" || low == "ok" ||
                low == "asked" || low == "stopped" || low == "timeout" || low == "cancelled" ||
                low == "canceled" || low == "(nothing)" || low == "finished")
            {
                return false;
            }
            if (low.StartsWith("walkthrough:", StringComparison.Ordinal)) return false;
            return true;
        }

        private static string ExtractDoneSummaryFromTask(TaskUpdateEvent ev)
        {
            if (ev == null) return "";
            if (IsSubstantiveDoneSummary(ev.Summary))
            {
                return ev.Summary.Trim();
            }
            if (ev.Notes != null)
            {
                for (int i = ev.Notes.Count - 1; i >= 0; i--)
                {
                    string n = (ev.Notes[i] ?? "").Trim();
                    if (IsSubstantiveDoneSummary(n))
                    {
                        return n;
                    }
                }
            }
            return "";
        }

        private static string ExtractDoneSummaryFromLine(string line)
        {
            string s = (line ?? "").Trim();
            if (s.Length <= 5 || !s.StartsWith("done ", StringComparison.OrdinalIgnoreCase)) return "";
            string rest = s.Substring(5).Trim();
            if (rest.Length >= 2 && ((rest[0] == '"' && rest[rest.Length - 1] == '"') || (rest[0] == '\'' && rest[rest.Length - 1] == '\'')))
            {
                rest = rest.Substring(1, rest.Length - 2).Trim();
            }
            return rest;
        }

        private void AnnounceTaskDoneSummary(string taskId, string rawSummary)
        {
            string summary = (rawSummary ?? "").Trim();
            if (!IsSubstantiveDoneSummary(summary)) return;

            string normSummary = NormalizeSpeechCompare(summary);
            if (string.Equals(normSummary, NormalizeSpeechCompare(_lastDoneAnnouncedText), StringComparison.Ordinal) &&
                (string.IsNullOrEmpty(taskId) || string.Equals(taskId, _lastDoneAnnouncedTaskId, StringComparison.Ordinal)))
            {
                return;
            }

            bool wasSilentBefore = (_taskSpokeCount == 0);
            bool alreadySpoken = !string.IsNullOrEmpty(_lastSpokenInTask) &&
                string.Equals(NormalizeSpeechCompare(_lastSpokenInTask), normSummary, StringComparison.Ordinal);

            _lastDoneAnnouncedTaskId = taskId ?? "";
            _lastDoneAnnouncedText = summary;

            AddStatusNote("Answer: " + (summary.Length > 96 ? summary.Substring(0, 96) + "..." : summary));

            bool boardActive = (_whiteboard != null && !_whiteboard.IsDisposed && (_whiteboardSessionActive || _whiteboard.IsSessionActive));
            // Never overwrite an active step-by-step walkthrough (including escalated Guide -> inspect -> teach turns)
            // or speak a 1-line `done` summary over Step 1 of the walkthrough!
            if (_walkthrough.IsActive || boardActive)
            {
                return;
            }

            if (!alreadySpoken)
            {
                _voice.Speak(summary, interrupt: false);
                _taskSpokeCount++;
                _lastSpokenInTask = summary;
            }

            bool showAnswerCard = _taskWasEscalated || (wasSilentBefore && summary.Length >= 28);
            bool offerFix = ShouldOfferFixAction(summary);
            Point? anchor = GetExplainCardAnchor();
            if (showAnswerCard)
            {
                _overlay.Buddy.DismissTranscriptBubble();
                _overlay.Buddy.ClearBubble();
                _explainCard.ShowAnswer(summary, anchor, offerFix);
            }
            else if (!alreadySpoken)
            {
                if (summary.Length > 60)
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                    _overlay.Buddy.ClearBubble();
                    _explainCard.ShowAnswer(summary, anchor, offerFix);
                }
                else
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                    _overlay.Buddy.ShowSay(summary);
                }
            }
        }

        private void OnCommandCompleted(CommandDoneEvent ev)
        {
            if (ev == null) return;
            SafeUi(() =>
            {
                string sid = _client.SessionId ?? "local";
                var step = new StepClockEntry
                {
                    CmdId = ev.CmdId ?? "",
                    Line = ev.Line ?? "",
                    Text = StepClockEntry.DescribeLine(ev.Line ?? ""),
                    Status = ev.Ok ? "done" : "failed",
                    Ok = ev.Ok,
                    Via = ev.Via ?? ""
                };
                if (_pendingConfirmWaitedMs.HasValue)
                {
                    step.WaitedMs = _pendingConfirmWaitedMs.Value;
                    _pendingConfirmWaitedMs = null;
                }
                HistoryStore.RecordStep(_history, sid, step);
                HistoryStore.Save(_history);
                if (ev.Ok)
                {
                    string doneText = ExtractDoneSummaryFromLine(ev.Line);
                    if (!string.IsNullOrEmpty(doneText))
                    {
                        AnnounceTaskDoneSummary(_activeTask != null ? _activeTask.TaskId : "", doneText);
                    }
                }
                if (ev.Ok && EffectiveTurnMode == "drive")
                {
                    SetCanUndoLastDrive(true);
                }
                if (!ev.Ok && !string.IsNullOrEmpty(ev.Error) &&
                    (ev.Error.IndexOf("drive_consent_required", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     ev.Error.IndexOf("enable Drive mode", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    AddStatusNote("Enable Drive mode (or click Auto) to let Updraft click & type directly");
                }
                RefreshTaskViews();
                RefreshClearInkVisibility();
            });
        }

        private void OnClockReported(ClockReportEvent ev)
        {
            if (ev == null) return;
            SafeUi(() =>
            {
                string sid = _client.SessionId ?? "local";
                HistoryStore.ApplyClock(_history, sid, ev.CmdId, ev.Obs, ev.Net, ev.Inf, ev.Disp, ev.App, ev.Fb);
                HistoryStore.Save(_history);
                RefreshTaskViews();
            });
        }

        private async void OnTaskInlineAction(string actionType, string taskId)
        {
            try
            {
                await _client.SendTaskActionAsync(actionType, taskId);
            }
            catch (Exception ex)
            {
                AppendLog("[task action error] " + ex.Message);
            }
        }

        private void RefreshTaskViews()
        {
            bool wasVisible = _nowCard.Visible;
            int prevRecentH = _taskListPanel.Height;
            bool hasNow = _activeTask != null && (_activeTask.State == "active" || _activeTask.State == "queued");
            if (hasNow)
            {
                _nowTitleLabel.Text = string.IsNullOrWhiteSpace(_activeTask.Title) ? "Working..." : _activeTask.Title;
                _nowElapsedLabel.Text = FormatElapsed(_activeTask.DurationSec);
                _nowStepsPanel.SetSteps(_activeTask.Steps, (DateTime.UtcNow - _startUtc).TotalSeconds);
            }
            UpdateNowPauseButtonStyle();
            _taskListPanel.SetData(_history, _statusFeed, _activeTask != null ? _activeTask.Id : null);
            SyncUiTimer();
            if (wasVisible != hasNow || hasNow || _taskListPanel.PreferredHeight != prevRecentH)
            {
                Relayout(positionOnScreen: false);
            }
        }

        private void RefreshNowCardTick()
        {
            if (_activeTask != null && (_activeTask.State == "active" || _activeTask.State == "queued"))
            {
                _nowElapsedLabel.Text = FormatElapsed(_activeTask.DurationSec);
                _nowStepsPanel.SetAnimTime((DateTime.UtcNow - _startUtc).TotalSeconds);
            }
            else
            {
                _uiTimer.Stop();
            }
        }

        private static string FormatElapsed(double sec)
        {
            int total = Math.Max(0, (int)sec);
            return (total / 60).ToString(CultureInfo.InvariantCulture) + ":" + (total % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        private void OnBrainError(string msg)
        {
            SafeUi(() =>
            {
                _hadActiveTurnInProgress = false;
                CancelFollowUpWindow(resetVisuals: false);
                _sounds.PlayError();
                _overlay.Buddy.SetState(BuddyState.Error, "Error");
                AddStatusNote("Error: " + msg);
                UpdateDisclosureUi();
            });
        }

        private static bool IsStartWithWindowsEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    if (key == null) return false;
                    object val = key.GetValue("Updraft");
                    return val != null && !string.IsNullOrWhiteSpace(val.ToString());
                }
            }
            catch { return false; }
        }

        private void ToggleStartWithWindows()
        {
            bool enable = !IsStartWithWindowsEnabled();
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key != null)
                    {
                        if (enable)
                        {
                            string exePath = Application.ExecutablePath;
                            key.SetValue("Updraft", "\"" + exePath + "\"");
                        }
                        else
                        {
                            key.DeleteValue("Updraft", false);
                        }
                    }
                }
                _trayStartWithWindowsItem.Checked = IsStartWithWindowsEnabled();
                AddStatusNote(enable ? "Start with Windows enabled" : "Start with Windows disabled");
            }
            catch (Exception ex)
            {
                AppendLog("[startup toggle error] " + ex.Message);
            }
        }

        private void RebuildTrayMonitorSubmenu()
        {
            if (_trayMonitorMenuItem == null) return;
            _trayMonitorMenuItem.DropDownItems.Clear();

            var autoItem = new ToolStripMenuItem("Auto (Smart)")
            {
                Checked = (_settings.CaptureDisplayId == 0),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            autoItem.Click += delegate { SelectCaptureDisplayAsync(0); };
            _trayMonitorMenuItem.DropDownItems.Add(autoItem);

            var allItem = new ToolStripMenuItem("All Monitors")
            {
                Checked = (_settings.CaptureDisplayId == -1),
                BackColor = FreefallTheme.SurfaceElevated,
                ForeColor = FreefallTheme.Ink
            };
            allItem.Click += delegate { SelectCaptureDisplayAsync(-1); };
            _trayMonitorMenuItem.DropDownItems.Add(allItem);

            List<DisplayAppSummary> displays;
            try { displays = Win32.ListDisplaysWithApps(); }
            catch { displays = new List<DisplayAppSummary>(); }

            if (displays.Count > 0)
            {
                _trayMonitorMenuItem.DropDownItems.Add("-");
                for (int i = 0; i < displays.Count; i++)
                {
                    DisplayAppSummary d = displays[i];
                    if (d == null) continue;
                    int targetId = d.Id;
                    string pos = string.IsNullOrWhiteSpace(d.PositionTag) ? "" : (" \u00B7 " + d.PositionTag.Trim());
                    var monItem = new ToolStripMenuItem(("Monitor " + d.Id + pos).Replace("&", "&&"))
                    {
                        Checked = (_settings.CaptureDisplayId == targetId),
                        BackColor = FreefallTheme.SurfaceElevated,
                        ForeColor = FreefallTheme.Ink
                    };
                    monItem.Click += delegate { SelectCaptureDisplayAsync(targetId); };
                    _trayMonitorMenuItem.DropDownItems.Add(monItem);
                }
            }
        }

        private void OnConfirmRequested(ConfirmPromptEvent req)
        {
            SafeUi(() =>
            {
                _overlay.Buddy.SetState(BuddyState.Waiting, "Waiting for you");
                bool isPatchDiff = req != null && !string.IsNullOrEmpty(req.Summary) &&
                                   req.Summary.StartsWith("PATCH_DIFF:", StringComparison.Ordinal);
                if (isPatchDiff)
                {
                    var diffDlg = new CodePatchDiffDialog(req);
                    diffDlg.Decided += async approved =>
                    {
                        double waitedMs = Math.Max(0.0, diffDlg.ElapsedWaitSeconds * 1000.0);
                        if (waitedMs > 0.0) _pendingConfirmWaitedMs = waitedMs;
                        AddStatusNote(approved ? "Applied code fix" : "Cancelled code fix");
                        await _client.SendConfirmReplyAsync(req.ConfirmId, approved);
                    };
                    diffDlg.Show();
                    return;
                }
                Point tip = new Point((int)_overlay.Buddy.Tip.X, (int)_overlay.Buddy.Tip.Y);
                var dlg = new ConfirmDialog(req, _settings.CountdownSec, tip, true);
                dlg.Decided += async approved =>
                {
                    double waitedMs = Math.Max(0.0, dlg.ElapsedWaitSeconds * 1000.0);
                    if (waitedMs > 0.0)
                    {
                        _pendingConfirmWaitedMs = waitedMs;
                        if (_activeTask != null && _activeTask.Steps != null && _activeTask.Steps.Count > 0)
                        {
                            var lastStep = _activeTask.Steps[_activeTask.Steps.Count - 1];
                            if (lastStep != null && string.Equals(lastStep.Status, "waiting", StringComparison.OrdinalIgnoreCase))
                            {
                                lastStep.WaitedMs = waitedMs;
                                _pendingConfirmWaitedMs = null;
                                HistoryStore.Save(_history);
                            }
                        }
                    }
                    AddStatusNote((approved ? "Approved: " : "Cancelled: ") + req.Summary);
                    await _client.SendConfirmReplyAsync(req.ConfirmId, approved);
                };
                dlg.Show();
            });
        }

        // --- Dialog Launchers ---
        private void OpenDoctorDialog()
        {
            int jumpSettingsTab = -1;
            bool connected = _client != null && _client.IsConnected;
            int port = (_brain != null && _brain.Port > 0) ? _brain.Port : _settings.PreferredPort;
            using (var dlg = new DoctorDialog(_settings, _keys, _brain, connected, port, _linkState, true))
            {
                dlg.OpenSettingsTabRequested += tabIdx => { jumpSettingsTab = tabIdx; };
                dlg.ShowDialog(this);
            }
            if (jumpSettingsTab >= 0)
            {
                OpenSettings(jumpSettingsTab);
            }
        }

        private async void OpenSettings(int initialTab = 0)
        {
            bool runOnboarding = false;
            bool runDoctor = false;
            bool retryBrain = false;
            UpdateCheckResult pendingUpdate = null;
            int prevDisplayId = _settings.CaptureDisplayId;
            using (var dlg = new SettingsDialog(_settings, _keys, _brain, initialTab, _currentBrainLabel))
            {
                if (_availableUpdate != null)
                {
                    dlg.SetKnownUpdate(_availableUpdate);
                }
                dlg.RunOnboardingRequested += delegate { runOnboarding = true; dlg.Close(); };
                dlg.RunDoctorRequested += delegate { runDoctor = true; dlg.Close(); };
                dlg.RetryConnectionRequested += delegate { retryBrain = true; };
                dlg.UpdateChecked += upd => { SafeUi(() => ApplyUpdateCheckResult(upd, forceShowBanner: false)); };
                dlg.InstallUpdateRequested += upd => { pendingUpdate = upd; dlg.Close(); };
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    _keys = SecureConfig.LoadKeys();
                    if (_settings.CaptureDisplayId != prevDisplayId)
                    {
                        _capturer.PinDisplayForNextFrames(0, 0);
                    }
                    ApplySettingsToRuntime();
                    ApplyThemeToUi();
                    SyncProviderPillText();
                    SyncMonitorPill();
                    RefreshModePills();
                    UpdateDisclosureUi();
                    RefreshLinkStatusAsync();
                    if (dlg.RestartBrainNeeded)
                    {
                        if (EnsureDisclosureConsent(includeLive: _liveOn))
                        {
                            await StartBrainAndConnectAsync();
                        }
                    }
                    else
                    {
                        if (_settings.CaptureDisplayId != prevDisplayId && _client.IsConnected)
                        {
                            try { await _client.SendFrameOnceAsync(true); } catch { }
                        }
                        await _client.SendClientStateAsync();
                        await SyncWakeWordClientStateAsync(_settings.HandsFreeEnabled && _settings.WakeWordOnly);
                    }
                }
            }
            if (pendingUpdate != null)
            {
                PromptAndInstallUpdate(pendingUpdate);
                return;
            }
            if (retryBrain)
            {
                await StartBrainAndConnectAsync();
            }
            if (runOnboarding)
            {
                ShowOnboardingModal();
                return;
            }
            if (runDoctor)
            {
                OpenDoctorDialog();
            }
        }

        // --- GitHub Auto-Updater ---
        private void ScheduleStartupUpdateCheck()
        {
            Task.Run(async delegate
            {
                try
                {
                    await Task.Delay(4000);
                    if (IsDisposed || _cleanedUp) return;
                    UpdateCheckResult res = await AppUpdater.CheckForUpdatesAsync();
                    if (IsDisposed || _cleanedUp || res == null || !res.Ok) return;
                    SafeUi(() => ApplyUpdateCheckResult(res, forceShowBanner: false));
                }
                catch { }
            });
        }

        public void ApplyUpdateCheckResult(UpdateCheckResult result, bool forceShowBanner = false)
        {
            if (IsDisposed || _cleanedUp || result == null || !result.Ok) return;
            _availableUpdate = result;

            if (result.UpdateAvailable)
            {
                string ver = string.IsNullOrWhiteSpace(result.LatestVersion) ? "new" : result.LatestVersion;
                if (_trayCheckUpdatesItem != null)
                {
                    _trayCheckUpdatesItem.Text = "Update Available (v" + ver + ")...";
                }
                if (forceShowBanner)
                {
                    _updateBannerDismissed = false;
                }
                if (!_updateBannerDismissed)
                {
                    _updateBannerLabel.Text = "Update available: v" + ver;
                    _updateBannerShown = true;
                    _updateBanner.Visible = true;
                    Relayout(positionOnScreen: false);
                }
            }
            else
            {
                if (_trayCheckUpdatesItem != null)
                {
                    _trayCheckUpdatesItem.Text = "Check for Updates...";
                }
                if (_updateBannerShown)
                {
                    _updateBannerShown = false;
                    _updateBanner.Visible = false;
                    Relayout(positionOnScreen: false);
                }
            }
        }

        internal bool VerifyUpdateBannerLayout(out string detail)
        {
            if (_updateBanner == null || _updateBannerLabel == null || _updateNowBtn == null || _updateDismissBtn == null)
            {
                detail = "Update banner controls missing";
                return false;
            }
            var sample = new UpdateCheckResult
            {
                Ok = true,
                UpdateAvailable = true,
                CurrentVersion = AppUpdater.CurrentVersion,
                LatestVersion = "0.6.0",
                ReleaseTitle = "Updraft v0.6.0",
                ReleaseNotes = "1-click GitHub auto-updater",
                DownloadUrl = "https://github.com/JSamia36/Updraft/releases/download/v0.6.0/Updraft-Windows-Setup.zip",
                AssetName = "Updraft-Windows-Setup.zip",
                AssetSizeBytes = 1500000
            };
            ApplyUpdateCheckResult(sample, forceShowBanner: true);
            if (!_updateBannerShown ||
                _updateBanner.Top < _modelStrip.Bottom ||
                _updateBanner.Bottom >= _askWrap.Top ||
                _updateBannerLabel.Right > _updateNowBtn.Left ||
                _updateNowBtn.Right > _updateDismissBtn.Left ||
                _updateDismissBtn.Right > _updateBanner.Width)
            {
                detail = string.Format(
                    CultureInfo.InvariantCulture,
                    "Update banner overlap or clipping (banner={0}, modelStrip={1}, askWrap={2})",
                    _updateBanner.Bounds,
                    _modelStrip.Bounds,
                    _askWrap.Bounds
                );
                return false;
            }
            detail = "Update banner OK (" + _updateBanner.Bounds + ", zero overlap)";
            return true;
        }

        private void OnTrayCheckUpdatesClicked()
        {
            if (_availableUpdate != null && _availableUpdate.UpdateAvailable)
            {
                PromptAndInstallUpdate(_availableUpdate);
                return;
            }
            CheckForUpdatesInteractiveAsync();
        }

        private async void CheckForUpdatesInteractiveAsync()
        {
            if (_updateCheckInFlight || IsDisposed || _cleanedUp) return;
            _updateCheckInFlight = true;
            AddStatusNote("Checking GitHub for updates...");
            try
            {
                UpdateCheckResult res = await AppUpdater.CheckForUpdatesAsync();
                if (IsDisposed || _cleanedUp) return;

                if (res == null || !res.Ok)
                {
                    string err = (res != null && !string.IsNullOrWhiteSpace(res.Error))
                        ? res.Error
                        : "Could not check GitHub for updates right now.";
                    AddStatusNote("Update check failed.");
                    MessageBox.Show(
                        this,
                        err + "\n\nYou can also check manually at:\n" + AppUpdater.ReleasesPageUrl,
                        "Updraft Updates",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information
                    );
                    return;
                }

                ApplyUpdateCheckResult(res, forceShowBanner: true);
                if (res.UpdateAvailable)
                {
                    AddStatusNote("Update available: v" + res.LatestVersion);
                    PromptAndInstallUpdate(res);
                }
                else
                {
                    AddStatusNote("Updraft v" + AppUpdater.CurrentVersion + " is up to date.");
                    MessageBox.Show(
                        this,
                        "You're up to date!\n\nInstalled: v" + AppUpdater.CurrentVersion +
                        (!string.IsNullOrWhiteSpace(res.LatestVersion) ? ("\nLatest on GitHub: v" + res.LatestVersion) : ""),
                        "Updraft Updates",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information
                    );
                }
            }
            finally
            {
                _updateCheckInFlight = false;
            }
        }

        private void PromptAndInstallUpdate(UpdateCheckResult update)
        {
            if (update == null || !update.UpdateAvailable || IsDisposed || _cleanedUp) return;

            string summary = AppUpdater.SummarizeReleaseNotes(update.ReleaseNotes, 140);
            if (string.IsNullOrWhiteSpace(summary))
            {
                summary = !string.IsNullOrWhiteSpace(update.ReleaseTitle)
                    ? update.ReleaseTitle
                    : ("Updraft for Windows v" + update.LatestVersion);
            }
            string sizeNote = AppUpdater.FormatSizeMb(update.AssetSizeBytes);
            string versionLine = "Current: v" + AppUpdater.CurrentVersion + "  \u2192  New: v" + update.LatestVersion +
                (!string.IsNullOrEmpty(sizeNote) ? (" (" + sizeNote + ")") : "");

            string msg =
                versionLine + "\n\n" +
                summary + "\n\n" +
                "Your settings and API keys stay untouched.\n" +
                "Updraft will close briefly, download the update from GitHub, and relaunch automatically.\n\n" +
                "Update now?";

            DialogResult choice = MessageBox.Show(
                this,
                msg,
                "Update Updraft to v" + update.LatestVersion,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question
            );
            if (choice != DialogResult.Yes) return;

            string repoRoot = BrainHost.FindRepoRoot();
            string launchErr;
            bool started = AppUpdater.LaunchUpdateInstaller(update, repoRoot, Process.GetCurrentProcess().Id, out launchErr);
            if (!started)
            {
                MessageBox.Show(
                    this,
                    "Could not launch the auto-updater:\n\n" + launchErr +
                    "\n\nYou can download the latest release manually from:\n" + AppUpdater.ReleasesPageUrl,
                    "Updraft Updates",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning
                );
                return;
            }

            QuitApp();
        }

        private void OpenHistory(string selectEntryId)
        {
            string replayPrompt = null;
            SavedBoardSession openBoardSession = null;
            using (var dlg = new HistoryDialog(_history, selectEntryId, true))
            {
                dlg.ReplayRequested += title =>
                {
                    replayPrompt = title;
                    dlg.Close();
                };
                dlg.OpenBoardSessionRequested += sess =>
                {
                    openBoardSession = sess;
                };
                dlg.HistoryCleared += delegate
                {
                    _history.Clear();
                    _activeTask = null;
                    HistoryStore.Save(_history);
                    RefreshTaskViews();
                };
                dlg.ShowDialog(this);
            }
            if (openBoardSession != null && _whiteboard != null && !_whiteboard.IsDisposed)
            {
                _whiteboard.LoadSavedSession(openBoardSession);
                UpdateBoardButtonStyle();
                AddStatusNote("Loaded Board: " + (openBoardSession.Title ?? "Saved Session"));
                return;
            }
            if (!string.IsNullOrWhiteSpace(replayPrompt))
            {
                RunDryRunPrompt(replayPrompt);
            }
        }

        // =====================================================================
        // v0.5.0 Engines: Snip-to-Ask, Watch & Notify, Teach-a-Routine & PTT Hint
        // =====================================================================

        private void UpdatePttHintUi()
        {
            string ptt = (_hooks != null && !string.IsNullOrWhiteSpace(_hooks.PttHotkey))
                ? _hooks.PttHotkey
                : SecureConfig.NormalizePttHotkey(_settings.PttHotkey);
            if (_talkKeycap != null && !_talkKeycap.IsDisposed)
            {
                _talkKeycap.Text = ptt;
                if (_toTalkLbl != null && !_toTalkLbl.IsDisposed)
                {
                    _toTalkLbl.Location = new Point(_talkKeycap.Right + 5, 3);
                }
            }
            if (_micBtn != null && !_micBtn.IsDisposed)
            {
                _toolTip.SetToolTip(_micBtn, "Hold to talk (or hold " + ptt + " from any app)");
            }
            if (_handsFreeRow != null && !_handsFreeRow.IsDisposed)
            {
                string hfTip = "Hands-Free Voice (Ctrl+Shift+M) \u2014 speak naturally without holding " + ptt;
                _toolTip.SetToolTip(_handsFreeRow, hfTip);
                if (_handsFreeDotPanel != null) _toolTip.SetToolTip(_handsFreeDotPanel, hfTip);
                if (_handsFreeTitleLabel != null) _toolTip.SetToolTip(_handsFreeTitleLabel, hfTip);
                if (_handsFreeSubLabel != null) _toolTip.SetToolTip(_handsFreeSubLabel, hfTip);
                if (_handsFreeSwitch != null) _toolTip.SetToolTip(_handsFreeSwitch, hfTip);
            }
            RefreshFeatureBanner();
        }

        private void UpdateSnipButtonStyle()
        {
            if (_footerSnipBtn == null || _footerSnipBtn.IsDisposed) return;
            bool hasSnip = _capturer != null && _capturer.HasPendingSnipFrame;
            if (hasSnip)
            {
                Color accent = FreefallTheme.Sky;
                _footerSnipBtn.FillColor = Color.FromArgb(FreefallTheme.IsLight ? 28 : 42, accent);
                _footerSnipBtn.TextColor = FreefallTheme.IsLight ? FreefallTheme.SkyDark : accent;
                _footerSnipBtn.BorderColor = Color.FromArgb(145, accent);
            }
            else
            {
                _footerSnipBtn.FillColor = FreefallTheme.SurfaceSunken;
                _footerSnipBtn.TextColor = FreefallTheme.Ink2;
                _footerSnipBtn.BorderColor = FreefallTheme.Hairline;
            }
        }

        private void RefreshFeatureBanner()
        {
            if (_featureBanner == null || _featureBanner.IsDisposed) return;

            bool recording = _routineRecorder != null && _routineRecorder.IsRecording;
            bool watching = _watcher != null && _watcher.IsWatching;
            bool hasSnip = _capturer != null && _capturer.HasPendingSnipFrame;

            if (recording)
            {
                _featureBannerKind = "routine";
                int cnt = _routineRecorder.StepCount;
                Color bg = FreefallTheme.CanopySoft;
                Color fg = FreefallTheme.IsLight ? FreefallTheme.CanopyDeep : FreefallTheme.CanopyHi;
                _featureBannerDotColor = FreefallTheme.Canopy;
                _featureBanner.FillColor = bg;
                _featureBanner.BorderColor = Color.FromArgb(135, FreefallTheme.Canopy);
                _featureBannerDot.BackColor = bg;
                _featureBannerLabel.BackColor = bg;
                _featureBannerLabel.ForeColor = fg;
                _featureBannerLabel.Text = "Recording routine (" + cnt.ToString(CultureInfo.InvariantCulture) + (cnt == 1 ? " step" : " steps") + ") \u2014 click Stop to save";
                _featureBannerActionBtn.Text = "Stop";
                _featureBannerActionBtn.FillColor = FreefallTheme.Canopy;
                _featureBannerActionBtn.TextColor = Color.White;
                _featureBannerActionBtn.BorderColor = FreefallTheme.Canopy;
                _featureBannerShown = true;
                _featureBanner.Visible = true;
            }
            else if (watching)
            {
                _featureBannerKind = "watch";
                string lbl = string.IsNullOrWhiteSpace(_watcher.WatchLabel) ? "region" : _watcher.WatchLabel;
                Color bg = FreefallTheme.SkySoft;
                Color fg = FreefallTheme.IsLight ? FreefallTheme.SkyDark : FreefallTheme.Sky;
                _featureBannerDotColor = FreefallTheme.Sky;
                _featureBanner.FillColor = bg;
                _featureBanner.BorderColor = Color.FromArgb(135, FreefallTheme.Sky);
                _featureBannerDot.BackColor = bg;
                _featureBannerLabel.BackColor = bg;
                _featureBannerLabel.ForeColor = fg;
                _featureBannerLabel.Text = "Watching: " + lbl + " \u00B7 click Stop to cancel";
                _featureBannerActionBtn.Text = "Stop";
                _featureBannerActionBtn.FillColor = FreefallTheme.SurfaceElevated;
                _featureBannerActionBtn.TextColor = FreefallTheme.Ink;
                _featureBannerActionBtn.BorderColor = FreefallTheme.Hairline;
                _featureBannerShown = true;
                _featureBanner.Visible = true;
            }
            else if (hasSnip)
            {
                _featureBannerKind = "snip";
                string ptt = _hooks != null ? _hooks.PttHotkey : SecureConfig.NormalizePttHotkey(_settings.PttHotkey);
                Color bg = FreefallTheme.SkySoft;
                Color fg = FreefallTheme.IsLight ? FreefallTheme.SkyDark : FreefallTheme.Sky;
                _featureBannerDotColor = FreefallTheme.Sky;
                _featureBanner.FillColor = bg;
                _featureBanner.BorderColor = Color.FromArgb(135, FreefallTheme.Sky);
                _featureBannerDot.BackColor = bg;
                _featureBannerLabel.BackColor = bg;
                _featureBannerLabel.ForeColor = fg;
                _featureBannerLabel.Text = string.Format(
                    CultureInfo.InvariantCulture,
                    "Snip ready ({0}\u00D7{1} px) \u2014 type or hold {2} to ask!",
                    _pendingSnipWidth,
                    _pendingSnipHeight,
                    ptt);
                _featureBannerActionBtn.Text = "Clear";
                _featureBannerActionBtn.FillColor = FreefallTheme.SurfaceElevated;
                _featureBannerActionBtn.TextColor = FreefallTheme.Ink;
                _featureBannerActionBtn.BorderColor = FreefallTheme.Hairline;
                _featureBannerShown = true;
                _featureBanner.Visible = true;
                if (_promptBox != null && _promptBox.IsHandleCreated)
                {
                    Win32.SetCueBanner(_promptBox.Handle, "Ask about your snipped region...");
                }
            }
            else
            {
                bool wasShown = _featureBannerShown;
                _featureBannerKind = "";
                _featureBannerShown = false;
                _featureBanner.Visible = false;
                if (_promptBox != null && _promptBox.IsHandleCreated)
                {
                    Win32.SetCueBanner(_promptBox.Handle, "Ask Updraft to do something");
                }
                if (wasShown)
                {
                    Relayout(positionOnScreen: false);
                }
            }

            if (_trayWatchItem != null)
            {
                _trayWatchItem.Text = watching ? ("Stop Watching (" + (_watcher.WatchLabel ?? "region") + ")") : "Watch && Notify (Render / Build)...";
            }
            if (_trayTeachRoutineItem != null)
            {
                _trayTeachRoutineItem.Text = recording ? "Stop && Save Routine Recording" : "Teach a Routine (Record Clicks && Keys)";
            }

            UpdateSnipButtonStyle();
            _featureBannerDot.Invalidate();
            if (_featureBannerShown)
            {
                Relayout(positionOnScreen: false);
            }
        }

        private void OnFeatureBannerActionClicked()
        {
            if (_featureBannerKind == "routine")
            {
                StopAndSaveRoutineRecording();
            }
            else if (_featureBannerKind == "watch")
            {
                if (_watcher != null) _watcher.StopWatch();
                AddStatusNote("Stopped Watch & Notify");
                RefreshFeatureBanner();
            }
            else if (_featureBannerKind == "snip")
            {
                _capturer.ClearOneShotSnipFrame();
                _pendingSnipWidth = 0;
                _pendingSnipHeight = 0;
                RefreshFeatureBanner();
            }
        }

        private void TriggerSnipToAsk()
        {
            if (IsDisposed || _cleanedUp) return;
            bool wasVisible = Visible && WindowState != FormWindowState.Minimized;
            if (wasVisible)
            {
                Hide();
                Application.DoEvents();
                System.Threading.Thread.Sleep(60);
            }

            Rectangle? region = null;
            try
            {
                region = SnipOverlayForm.CaptureRegionDialog("Drag to Snip & Ask (1:1 crisp capture) \u00B7 Esc to cancel");
            }
            catch (Exception ex)
            {
                AppendLog("[snip error] " + ex.Message);
            }

            if (region.HasValue)
            {
                CapturedFrame frame = _capturer.CaptureRegionNative(region.Value);
                if (frame != null)
                {
                    _capturer.SetOneShotSnipFrame(frame);
                    _pendingSnipWidth = frame.Width;
                    _pendingSnipHeight = frame.Height;
                    _sounds.PlayStep();
                    ShowAndActivatePopover();
                    RefreshFeatureBanner();
                    AddStatusNote(string.Format(CultureInfo.InvariantCulture, "Snip ready ({0}\u00D7{1} px)", frame.Width, frame.Height));
                    try { _promptBox.Focus(); } catch { }
                    return;
                }
            }

            if (wasVisible)
            {
                ShowAndActivatePopover();
            }
        }

        private void StartWatchAndNotifyFlow(string suggestedLabel)
        {
            if (IsDisposed || _cleanedUp) return;
            bool wasVisible = Visible && WindowState != FormWindowState.Minimized;
            if (wasVisible)
            {
                Hide();
                Application.DoEvents();
                System.Threading.Thread.Sleep(60);
            }

            Rectangle? region = null;
            try
            {
                region = SnipOverlayForm.CaptureRegionDialog("Drag over progress bar or build output to Watch & Notify \u00B7 Esc to cancel");
            }
            catch (Exception ex)
            {
                AppendLog("[watch snip error] " + ex.Message);
            }

            if (region.HasValue)
            {
                string label = (suggestedLabel ?? "").Trim();
                if (string.IsNullOrEmpty(label))
                {
                    string activeApp = (GetActiveAppName() ?? "").ToLowerInvariant();
                    if (activeApp.IndexOf("resolve", StringComparison.Ordinal) >= 0) label = "DaVinci render";
                    else if (activeApp.IndexOf("code", StringComparison.Ordinal) >= 0 || activeApp.IndexOf("terminal", StringComparison.Ordinal) >= 0 || activeApp.IndexOf("powershell", StringComparison.Ordinal) >= 0) label = "build output";
                    else label = "screen activity";
                }
                try
                {
                    _watcher.StartWatch(region.Value, label, WatchMode.UntilSettled);
                    _sounds.PlayStep();
                    AddStatusNote("Watching: " + label);
                    RefreshFeatureBanner();
                }
                catch (Exception ex)
                {
                    AppendLog("[watch start error] " + ex.Message);
                }
            }

            if (wasVisible)
            {
                ShowAndActivatePopover();
            }
        }

        private void OnScreenWatchStatusChanged(string status)
        {
            if (string.IsNullOrWhiteSpace(status)) return;
            SafeUi(() =>
            {
                if (_watcher != null && _watcher.IsWatching && _featureBannerKind == "watch" && _featureBannerLabel != null && !_featureBannerLabel.IsDisposed)
                {
                    _featureBannerLabel.Text = status + " \u00B7 click Stop";
                }
            });
        }

        private void OnScreenWatchTriggered(string label, string reason)
        {
            SafeUi(() =>
            {
                string cleanLabel = string.IsNullOrWhiteSpace(label) ? "watched task" : label.Trim();
                RefreshFeatureBanner();
                _sounds.PlayDone();
                _voice.Speak("Your " + cleanLabel + " just finished!", true);
                string cardMsg = "Watch Complete: " + cleanLabel;
                if (!string.IsNullOrWhiteSpace(reason))
                {
                    cardMsg += "\n\n" + reason.Trim();
                }
                _explainCard.ShowAnswer(cardMsg, Location, false);
                AddStatusNote("Watch Complete: " + cleanLabel);
            });
        }

        private void ToggleRoutineRecording()
        {
            if (_routineRecorder == null) return;
            if (_routineRecorder.IsRecording)
            {
                StopAndSaveRoutineRecording();
            }
            else
            {
                string appHint = GetActiveAppName();
                _routineRecorder.StartRecording(appHint);
                _sounds.PlayListenStart();
                AddStatusNote("Recording routine — perform your clicks & keys, then click Stop");
                RefreshFeatureBanner();
            }
        }

        private void StopAndSaveRoutineRecording()
        {
            if (_routineRecorder == null || !_routineRecorder.IsRecording) return;
            int stepCount = _routineRecorder.StepCount;
            string appHint = _routineRecorder.AppHint;
            SavedRoutine recorded = _routineRecorder.StopRecording("New Routine");
            _sounds.PlayListenStop();
            RefreshFeatureBanner();

            if (recorded == null || recorded.Steps == null || recorded.Steps.Count == 0)
            {
                AddStatusNote("Routine recording stopped (0 steps recorded)");
                return;
            }

            using (var nameDlg = new SaveRoutineNameDialog(recorded.Steps.Count, appHint))
            {
                if (nameDlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(nameDlg.RoutineName))
                {
                    recorded.Name = nameDlg.RoutineName.Trim();
                    RoutineStore.AddOrUpdate(recorded);
                    AddStatusNote("Saved routine \"" + recorded.Name + "\" (" + stepCount + " steps)");
                    _voice.Speak("Saved routine " + recorded.Name + ".", true);
                }
                else
                {
                    AddStatusNote("Discarded routine recording");
                }
            }
        }

        private void OnRoutineStepRecorded(RoutineStep step, int totalSteps)
        {
            SafeUi(RefreshFeatureBanner);
        }

        private void OnRoutineStatusChanged(string status)
        {
            SafeUi(RefreshFeatureBanner);
        }

        private void OpenRoutineManagerDialog()
        {
            if (IsDisposed || _cleanedUp) return;
            bool startRecord = false;
            SavedRoutine runRoutine = null;
            using (var dlg = new RoutineManagerDialog())
            {
                dlg.RecordNewRequested += delegate { startRecord = true; };
                dlg.RunRoutineRequested += r => { runRoutine = r; };
                dlg.ShowDialog(this);
            }
            if (startRecord)
            {
                ToggleRoutineRecording();
            }
            else if (runRoutine != null)
            {
                var ignored = ReplayRoutineAsync(runRoutine);
            }
        }

        private void CancelActiveRoutineReplay()
        {
            CancellationTokenSource cts = Interlocked.Exchange(ref _routineReplayCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        }

        private async Task ReplayRoutineAsync(SavedRoutine routine)
        {
            if (routine == null || IsDisposed || _cleanedUp) return;
            if (!_settings.DriveConsent)
            {
                bool ok = await PromptEnableAutoDriveConsentAsync();
                if (!ok) return;
            }

            CancelActiveRoutineReplay();
            var cts = new CancellationTokenSource();
            _routineReplayCts = cts;

            AddStatusNote("Running routine: " + routine.Name + " (" + (routine.Steps != null ? routine.Steps.Count : 0) + " steps)");
            _overlay.Buddy.SetState(BuddyState.Working, "Routine");
            UpdateBrainStatus("Working");

            try
            {
                if (Win32.IsForegroundOwnProcess(OwnPid))
                {
                    Win32.FocusExternalWindow(OwnPid, Win32.LastExternalHwnd);
                    await Task.Delay(80, cts.Token);
                }
                RoutineReplayResult res = await _routineReplayer.ReplayAsync(routine, cts.Token, _settings.DriveConsent);
                if (res != null && res.Ok)
                {
                    _sounds.PlayDone();
                    AddStatusNote("Routine done: " + routine.Name + " (" + res.StepsExecuted + "/" + res.TotalSteps + ")");
                    _overlay.Buddy.SetState(BuddyState.Done, "Done");
                }
                else if (res != null && res.Cancelled)
                {
                    AddStatusNote("Routine cancelled: " + routine.Name);
                    _overlay.Buddy.SetState(BuddyState.Paused, "Stopped");
                }
                else
                {
                    _sounds.PlayError();
                    string err = (res != null && !string.IsNullOrWhiteSpace(res.Error)) ? res.Error : "Routine replay failed";
                    AddStatusNote("Routine error: " + err);
                    _overlay.Buddy.SetState(BuddyState.Error, "Error");
                }
            }
            catch (OperationCanceledException)
            {
                AddStatusNote("Routine cancelled: " + routine.Name);
                _overlay.Buddy.SetState(BuddyState.Paused, "Stopped");
            }
            finally
            {
                if (ReferenceEquals(_routineReplayCts, cts))
                {
                    _routineReplayCts = null;
                }
                try { cts.Dispose(); } catch { }
                UpdateBrainStatus("Ready");
            }
        }

        private static bool TryExtractRoutineQuery(string text, out string routineQuery)
        {
            routineQuery = "";
            string s = (text ?? "").Trim().TrimEnd('.', '!', '?');
            if (s.Length < 11) return false;
            string low = s.ToLowerInvariant();
            string[] prefixes = new[]
            {
                "run routine ",
                "replay routine ",
                "play routine ",
                "execute routine ",
                "run my routine ",
                "run the routine "
            };
            for (int i = 0; i < prefixes.Length; i++)
            {
                if (low.StartsWith(prefixes[i], StringComparison.Ordinal))
                {
                    routineQuery = s.Substring(prefixes[i].Length).Trim().Trim('"', '\'');
                    return !string.IsNullOrEmpty(routineQuery);
                }
            }
            return false;
        }

        private bool TryExtractWatchRequest(string text, out string watchLabel)
        {
            watchLabel = "";
            string low = (text ?? "").Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
            if (string.IsNullOrEmpty(low)) return false;

            bool matches =
                low.IndexOf("watch this render", StringComparison.Ordinal) >= 0 ||
                low.IndexOf("watch the render", StringComparison.Ordinal) >= 0 ||
                low.IndexOf("watch this build", StringComparison.Ordinal) >= 0 ||
                low.IndexOf("watch the build", StringComparison.Ordinal) >= 0 ||
                low.IndexOf("watch this download", StringComparison.Ordinal) >= 0 ||
                low.IndexOf("watch this export", StringComparison.Ordinal) >= 0 ||
                low.IndexOf("watch & notify", StringComparison.Ordinal) >= 0 ||
                low.IndexOf("watch and notify", StringComparison.Ordinal) >= 0 ||
                ((low.IndexOf("tell me when", StringComparison.Ordinal) >= 0 ||
                  low.IndexOf("notify me when", StringComparison.Ordinal) >= 0 ||
                  low.IndexOf("let me know when", StringComparison.Ordinal) >= 0) &&
                 (low.IndexOf("finish", StringComparison.Ordinal) >= 0 ||
                  low.IndexOf("done", StringComparison.Ordinal) >= 0 ||
                  low.IndexOf("complete", StringComparison.Ordinal) >= 0));

            if (!matches) return false;

            if (low.IndexOf("davinci", StringComparison.Ordinal) >= 0 || low.IndexOf("resolve", StringComparison.Ordinal) >= 0)
                watchLabel = "DaVinci render";
            else if (low.IndexOf("render", StringComparison.Ordinal) >= 0)
                watchLabel = (GetActiveAppName() ?? "").IndexOf("resolve", StringComparison.OrdinalIgnoreCase) >= 0 ? "DaVinci render" : "render";
            else if (low.IndexOf("build", StringComparison.Ordinal) >= 0 || low.IndexOf("compile", StringComparison.Ordinal) >= 0)
                watchLabel = "build";
            else if (low.IndexOf("download", StringComparison.Ordinal) >= 0)
                watchLabel = "download";
            else if (low.IndexOf("export", StringComparison.Ordinal) >= 0)
                watchLabel = "export";
            else
                watchLabel = "watched task";
            return true;
        }

        private bool IsLocalV050VoiceTrigger(string text)
        {
            string q;
            if (TryExtractRoutineQuery(text, out q)) return true;
            string lbl;
            if (TryExtractWatchRequest(text, out lbl)) return true;
            return false;
        }

        private bool TryHandleLocalV050Command(string text, out Task runningTask)
        {
            runningTask = null;
            string routineQuery;
            if (TryExtractRoutineQuery(text, out routineQuery))
            {
                SavedRoutine found = RoutineStore.FindByName(routineQuery);
                if (found != null)
                {
                    runningTask = ReplayRoutineAsync(found);
                }
                else
                {
                    string msg = "No saved routine matched \"" + routineQuery + "\". Open Ctrl+K \u2192 Manage / Run Routines to view or record one.";
                    AddStatusNote(msg);
                    _voice.Speak("I couldn't find a saved routine named " + routineQuery + ".", true);
                }
                return true;
            }

            string watchLabel;
            if (TryExtractWatchRequest(text, out watchLabel))
            {
                StartWatchAndNotifyFlow(watchLabel);
                return true;
            }

            return false;
        }

        private void ShowOnboardingModal()
        {
            bool runDemo = false;
            var recipients = DisclosureHelper.ResolveRecipients(_settings, _keys, false);
            using (var dlg = new OnboardingDialog(_settings, recipients, _keys))
            {
                dlg.TryDryRunRequested += delegate { runDemo = true; };
                dlg.ShowDialog(this);
            }
            _keys = SecureConfig.LoadKeys();
            ApplySettingsToRuntime();
            SyncProviderPillText();
            SyncMonitorPill();
            RefreshModePills();
            UpdateDisclosureUi();
            if (runDemo)
            {
                RunDryRunPrompt("scroll down");
            }
        }

        private async void RunDryRunPrompt(string prompt)
        {
            if (_settings.Mode != "dry-run")
            {
                _settings.Mode = "dry-run";
                _activeTurnMode = null;
                _activeTurnReason = null;
                _client.SetMode("dry-run");
                SecureConfig.SaveSettings(_settings);
                RefreshModePills();
                Relayout(positionOnScreen: false);
                if (_brain.IsRunning)
                {
                    try
                    {
                        _client.VoiceMacros = _macros;
                        await _client.ConnectAsync(
                            _brain.WsUrl,
                            _settings.Mode,
                            _settings.DriveConsent,
                            _settings.Confirmations,
                            _settings.CaptureMode,
                            _settings.PrivateApp
                        );
                    }
                    catch { }
                }
            }
            await SubmitPromptTextAsync(prompt);
        }

        private void ToggleLog()
        {
            _logExpanded = !_logExpanded;
            _footerLogBtn.TextColor = _logExpanded ? FreefallTheme.CanopyDark : FreefallTheme.Ink2;
            Relayout(positionOnScreen: false);
        }

        private bool IsBrainStatusReconnectable()
        {
            string s = (_currentBrainLabel ?? "").Trim();
            return string.Equals(s, "Offline", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s, "Error", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s, "Disconnected", StringComparison.OrdinalIgnoreCase);
        }

        private async void OnStatusHeaderMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && IsBrainStatusReconnectable())
            {
                AddStatusNote("Reconnecting local brain...");
                await StartBrainAndConnectAsync();
                return;
            }
            DragWindowMouseDown(sender, e);
        }

        private void UpdateBrainStatus(string status)
        {
            SafeUi(() =>
            {
                string display = status == "Listening" ? "Ready" : (status ?? "Idle");
                _currentBrainLabel = status ?? "Idle";
                _statusLabel.Text = display;
                LayoutHeaderStatus();
                _overlay.Buddy.SetBrainLabel(status ?? "Idle");

                if (display == "Ready") _statusDotColor = FreefallTheme.Landed;
                else if (display.Contains("Listen") || display.Contains("Think") || display.Contains("Work") || display.Contains("Transcrib"))
                    _statusDotColor = FreefallTheme.Canopy;
                else if (display.Contains("Wait") || display.Contains("Pause") || display.Contains("Start") || display.Contains("Connect") || display.Contains("Consent"))
                    _statusDotColor = FreefallTheme.Hold;
                else _statusDotColor = FreefallTheme.Cutaway;

                bool canReconnect = IsBrainStatusReconnectable();
                _statusLabel.Cursor = canReconnect ? Cursors.Hand : Cursors.Default;
                _statusDotPanel.Cursor = canReconnect ? Cursors.Hand : Cursors.Default;
                _statusLabel.ForeColor = canReconnect ? FreefallTheme.Cutaway : FreefallTheme.Ink2;
                string tip = canReconnect ? "Click to reconnect local brain" : "Updraft local brain status";
                _toolTip.SetToolTip(_statusLabel, tip);
                _toolTip.SetToolTip(_statusDotPanel, tip);

                _statusDotPanel.Invalidate();
                if (string.Equals(status, "Listening", StringComparison.OrdinalIgnoreCase))
                {
                    _overlay.Buddy.DismissTranscriptBubble();
                }
                if (string.Equals(status, "Listening", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(status, "Disconnected", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(status, "Offline", StringComparison.OrdinalIgnoreCase))
                {
                    ClearClarifyTurnState(disarmBoard: true);
                    if (_client.IsPaused)
                    {
                        _client.ResumeExecution();
                    }
                    UpdateNowPauseButtonStyle();
                    if (_activeTurnMode != null || _activeTurnReason != null)
                    {
                        _activeTurnMode = null;
                        _activeTurnReason = null;
                        RefreshModePills();
                        Relayout(positionOnScreen: false);
                    }
                }
                UpdateDisclosureUi();
                UpdateMiniHudStatus();

                if (string.Equals(status, "Listening", StringComparison.OrdinalIgnoreCase))
                {
                    MarkTurnFinishedForFollowUp();
                }

                if (display == "Ready" && !string.IsNullOrEmpty(_pendingPromptAfterConsent))
                {
                    string p = _pendingPromptAfterConsent;
                    _pendingPromptAfterConsent = null;
                    var ignored = SubmitPromptTextAsync(p);
                }
            });
        }

        private static readonly object _diagLogLock = new object();
        private static readonly string _diagLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".freefall",
            "session-events.log");

        private static void WriteDiagnosticLogLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            try
            {
                string sanitized = line;
                int skIdx = sanitized.IndexOf("sk_", StringComparison.OrdinalIgnoreCase);
                if (skIdx >= 0) sanitized = sanitized.Substring(0, skIdx) + "[REDACTED]";
                string entry = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ", CultureInfo.InvariantCulture) + sanitized + Environment.NewLine;
                lock (_diagLogLock)
                {
                    string dir = Path.GetDirectoryName(_diagLogPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    if (File.Exists(_diagLogPath))
                    {
                        var fi = new FileInfo(_diagLogPath);
                        if (fi.Length > 180000)
                        {
                            string existing = File.ReadAllText(_diagLogPath, System.Text.Encoding.UTF8);
                            int keepFrom = Math.Max(0, existing.Length - 90000);
                            int nl = existing.IndexOf('\n', keepFrom);
                            File.WriteAllText(_diagLogPath, (nl >= 0 && nl + 1 < existing.Length) ? existing.Substring(nl + 1) : "", System.Text.Encoding.UTF8);
                        }
                    }
                    File.AppendAllText(_diagLogPath, entry, System.Text.Encoding.UTF8);
                }
            }
            catch { }
        }

        private void AddStatusNote(string text)
        {
            WriteDiagnosticLogLine("[status] " + text);
            SafeUi(() =>
            {
                _statusFeed.Insert(0, DateTime.Now.ToString("HH:mm ", CultureInfo.InvariantCulture) + text);
                while (_statusFeed.Count > 20) _statusFeed.RemoveAt(_statusFeed.Count - 1);
                int prevH = _taskListPanel.Height;
                _taskListPanel.SetData(_history, _statusFeed, _activeTask != null ? _activeTask.Id : null);
                if (_taskListPanel.PreferredHeight != prevH)
                {
                    Relayout(positionOnScreen: false);
                }
            });
        }

        private void AppendLog(string line)
        {
            WriteDiagnosticLogLine("[log] " + line);
            SafeUi(() =>
            {
                if (_logBox.TextLength > 24000) _logBox.Text = _logBox.Text.Substring(12000);
                _logBox.AppendText(DateTime.Now.ToString("HH:mm:ss ", CultureInfo.InvariantCulture) + line + Environment.NewLine);
            });
        }

        private void SafeUi(Action action)
        {
            if (IsDisposed || _cleanedUp) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(action); } catch { }
            }
            else action();
        }

        private void QuitApp()
        {
            Close();
        }

        private void CleanupResources()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;

            try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
            try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            try { _toolTip.Dispose(); } catch { }
            try { _uiTimer.Stop(); _uiTimer.Dispose(); } catch { }
            try { _micPollTimer.Stop(); _micPollTimer.Dispose(); } catch { }
            try { _followUpTimer.Stop(); _followUpTimer.Dispose(); } catch { }
            try { _followUpArmTimer.Stop(); _followUpArmTimer.Dispose(); } catch { }
            _followUpListening = false;
            _turnCompletedAwaitingFollowUp = false;
            StopLiveMicOnly();
            try { if (_activeMic != null) { _activeMic.Dispose(); _activeMic = null; } } catch { }
            try { _handsFree.Dispose(); } catch { }
            try { _livePlayer.Dispose(); } catch { }
            try { CancelActiveRoutineReplay(); } catch { }
            try { if (_watcher != null) _watcher.Dispose(); } catch { }
            try { if (_routineRecorder != null) _routineRecorder.Dispose(); } catch { }
            try { _hooks.Dispose(); } catch { }
            try { _sounds.Dispose(); } catch { }
            try { _voice.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
            try { _capturer.Dispose(); } catch { }
            try { _brain.Dispose(); } catch { }
            try { if (_modelMenu != null) { _modelMenu.Dispose(); _modelMenu = null; } } catch { }
            try { if (_monitorMenu != null) { _monitorMenu.Dispose(); _monitorMenu = null; } } catch { }
            try { if (_whiteboardHotkeyRegistered && IsHandleCreated) UnregisterHotKey(Handle, HOTKEY_ID_WHITEBOARD); } catch { }
            try { if (_snipHotkeyRegistered && IsHandleCreated) UnregisterHotKey(Handle, HOTKEY_ID_SNIP); } catch { }
            try { if (_penDock != null && !_penDock.IsDisposed) _penDock.Close(); } catch { }
            try { if (_explainCard != null && !_explainCard.IsDisposed) _explainCard.Close(); } catch { }
            try { if (_whiteboard != null && !_whiteboard.IsDisposed) _whiteboard.Close(); } catch { }
            try { if (_miniHud != null && !_miniHud.IsDisposed) _miniHud.Close(); } catch { }
            try { if (_overlay != null) _overlay.Close(); } catch { }
            try { if (_windowIcon != null) { _windowIcon.Dispose(); _windowIcon = null; } } catch { }
            try { if (_trayIcon != null) { _trayIcon.Dispose(); _trayIcon = null; } } catch { }
            try { _modeRegularFont.Dispose(); } catch { }
            try { _modeActiveFont.Dispose(); } catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            CleanupResources();
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CleanupResources();
            }
            base.Dispose(disposing);
        }

        // =====================================================================
        // Live Now Card Step Timeline Renderer (PopoverView.swift:163-217)
        // =====================================================================
        private sealed class NowStepsPanel : Panel
        {
            private List<StepClockEntry> _steps = new List<StepClockEntry>();
            private double _animSec;

            public NowStepsPanel()
            {
                DoubleBuffered = true;
            }

            public void SetSteps(List<StepClockEntry> steps, double animSec)
            {
                _steps = steps != null ? new List<StepClockEntry>(steps) : new List<StepClockEntry>();
                _animSec = animSec;
                Invalidate();
            }

            public void SetAnimTime(double animSec)
            {
                _animSec = animSec;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(BackColor);

                if (_steps.Count == 0)
                {
                    using (var f = new Font("Segoe UI", 8.2f))
                    using (var br = new SolidBrush(FreefallTheme.Ink2))
                    {
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(1, 4, 16, 16), "active", _animSec);
                        g.DrawString("Planning next step...", f, br, 24, 4);
                    }
                    return;
                }

                int start = Math.Max(0, _steps.Count - 5);
                int count = _steps.Count - start;
                if (count > 1)
                {
                    using (var rail = new Pen(FreefallTheme.Hairline, 1f))
                    {
                        g.DrawLine(rail, 9, 12, 9, (count - 1) * 24 + 12);
                    }
                }

                using (var bodyFont = new Font("Segoe UI", 8.3f))
                using (var boldFont = new Font("Segoe UI Semibold", 8.3f))
                using (var monoFont = new Font("Consolas", 7.8f))
                using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    sf.HotkeyPrefix = HotkeyPrefix.None;
                    sf.Trimming = StringTrimming.EllipsisCharacter;

                    for (int i = 0; i < count; i++)
                    {
                        var s = _steps[start + i];
                        int y = i * 24;
                        using (var mask = new SolidBrush(BackColor))
                        {
                            g.FillEllipse(mask, 0, y + 3, 18, 18);
                        }
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(1, y + 4, 16, 16), s.Status, _animSec);

                        bool highlight = s.Status == "active" || s.Status == "waiting";
                        string label = !string.IsNullOrWhiteSpace(s.Text) ? s.Text : (s.Line ?? "");
                        using (var br = new SolidBrush(s.Status == "todo" ? FreefallTheme.Ink3 : FreefallTheme.Ink))
                        {
                            g.DrawString(label, highlight ? boldFont : bodyFont, br, new RectangleF(24, y + 4, Width - 74, 18), sf);
                        }

                        if (s.TotalMs > 0.0)
                        {
                            sf.Alignment = StringAlignment.Far;
                            using (var br = new SolidBrush(FreefallTheme.Ink3))
                            {
                                g.DrawString(string.Format(CultureInfo.InvariantCulture, "{0:0.0} s", s.TotalMs / 1000.0), monoFont, br, new RectangleF(Width - 50, y + 5, 48, 16), sf);
                            }
                            sf.Alignment = StringAlignment.Near;
                        }
                    }
                }
            }
        }

        // =====================================================================
        // Dynamic Borderless Recent List (PopoverView.swift:219-237)
        // =====================================================================
        private sealed class TaskListPanel : Panel
        {
            private sealed class HitBtn
            {
                public Rectangle Rect;
                public string ActionType;
                public string TaskId;
                public string Label;
                public Color Color;
            }

            private readonly List<HistoryEntry> _tasks = new List<HistoryEntry>();
            private readonly List<string> _feed = new List<string>();
            private readonly List<HitBtn> _hitBtns = new List<HitBtn>();
            private int _hoverRow = -1;
            private int _hoverBtnIdx = -1;

            public event Action<string, string> TaskActionRequested;
            public event Action<HistoryEntry> TaskClicked;

            public int PreferredHeight
            {
                get
                {
                    if (_tasks.Count > 0)
                    {
                        return _tasks.Count * 26;
                    }
                    if (_feed.Count > 0)
                    {
                        return Math.Min(2, _feed.Count) * 22 + 2;
                    }
                    return 24;
                }
            }

            public TaskListPanel()
            {
                DoubleBuffered = true;
                BackColor = FreefallTheme.Surface;
            }

            public void SetData(List<HistoryEntry> history, List<string> statusFeed, string excludeTaskId)
            {
                _tasks.Clear();
                if (history != null)
                {
                    for (int i = 0; i < history.Count && _tasks.Count < 4; i++)
                    {
                        var h = history[i];
                        if (h == null) continue;
                        if (!string.IsNullOrEmpty(excludeTaskId) && h.Id == excludeTaskId) continue;
                        _tasks.Add(h);
                    }
                }
                _feed.Clear();
                if (statusFeed != null)
                {
                    for (int i = 0; i < statusFeed.Count && i < 2; i++) _feed.Add(statusFeed[i]);
                }
                Invalidate();
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int row = e.Y / 26;
                int newRow = (row >= 0 && row < _tasks.Count) ? row : -1;
                int newBtn = -1;
                for (int i = 0; i < _hitBtns.Count; i++)
                {
                    if (_hitBtns[i].Rect.Contains(e.Location)) { newBtn = i; break; }
                }

                if (newRow != _hoverRow || newBtn != _hoverBtnIdx)
                {
                    _hoverRow = newRow;
                    _hoverBtnIdx = newBtn;
                    Cursor = (newRow >= 0 || newBtn >= 0) ? Cursors.Hand : Cursors.Default;
                    Invalidate();
                }
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                _hoverRow = -1;
                _hoverBtnIdx = -1;
                Cursor = Cursors.Default;
                Invalidate();
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;
                for (int i = 0; i < _hitBtns.Count; i++)
                {
                    if (_hitBtns[i].Rect.Contains(e.Location))
                    {
                        var ev = TaskActionRequested;
                        if (ev != null) ev(_hitBtns[i].ActionType, _hitBtns[i].TaskId);
                        return;
                    }
                }
                if (_hoverRow >= 0 && _hoverRow < _tasks.Count)
                {
                    var ev = TaskClicked;
                    if (ev != null) ev(_tasks[_hoverRow]);
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(BackColor);
                _hitBtns.Clear();

                if (_tasks.Count == 0)
                {
                    using (var f = new Font("Segoe UI", 8.2f))
                    using (var br = new SolidBrush(FreefallTheme.Ink2))
                    using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                    {
                        sf.HotkeyPrefix = HotkeyPrefix.None;
                        sf.Trimming = StringTrimming.EllipsisCharacter;
                        if (_feed.Count == 0)
                        {
                            g.DrawString("Nothing yet. Ask for something above.", f, br, new RectangleF(0, 3, Width, 20), sf);
                        }
                        else
                        {
                            for (int i = 0; i < _feed.Count; i++)
                            {
                                int y = i * 22;
                                if (y + 18 > Height) break;
                                using (var dbr = new SolidBrush(FreefallTheme.Ink3))
                                    g.FillEllipse(dbr, 2, y + 7, 5, 5);
                                g.DrawString(_feed[i], f, br, new RectangleF(13, y + 2, Width - 14, 18), sf);
                            }
                        }
                    }
                    return;
                }

                using (var titleFont = new Font("Segoe UI", 8.4f))
                using (var monoFont = new Font("Consolas", 7.7f))
                using (var btnFont = new Font("Segoe UI Semibold", 7.1f))
                using (var sf = new StringFormat(StringFormatFlags.NoWrap))
                {
                    sf.HotkeyPrefix = HotkeyPrefix.None;
                    sf.Trimming = StringTrimming.EllipsisCharacter;

                    for (int i = 0; i < _tasks.Count; i++)
                    {
                        var t = _tasks[i];
                        int y = i * 26;
                        if (y + 24 > Height) break;

                        Rectangle rowRect = new Rectangle(0, y, Width, 24);
                        bool hov = (i == _hoverRow);
                        if (hov)
                        {
                            using (var p = FreefallGfx.RoundedRect(rowRect, 6f))
                            using (var br = new SolidBrush(FreefallTheme.SurfaceElevated))
                            {
                                g.FillPath(br, p);
                            }
                        }

                        string st = t.State == "active" ? "active"
                            : t.State == "queued" ? "waiting"
                            : t.Landed ? "done" : "failed";
                        FreefallGfx.DrawStepGlyph(g, new RectangleF(2, y + 4, 16, 16), st, 0.0);

                        bool showActions = !string.IsNullOrEmpty(t.TaskId) && (t.State == "active" || t.State == "queued");
                        int rightReserved = 76;
                        if (showActions)
                        {
                            int rx = rowRect.Right - 2;
                            AddInlineBtn(ref rx, y + 3, 48, "Dismiss", "task.dismiss", t.TaskId, FreefallTheme.Cutaway);
                            AddInlineBtn(ref rx, y + 3, 38, "Done", "task.finish", t.TaskId, FreefallTheme.Landed);
                            if (t.State == "queued")
                            {
                                AddInlineBtn(ref rx, y + 3, 50, "Activate", "task.activate", t.TaskId, FreefallTheme.Canopy);
                            }
                            rightReserved = rowRect.Right - rx + 6;
                        }

                        string title = string.IsNullOrWhiteSpace(t.Title) ? "(Untitled task)" : t.Title;
                        using (var br = new SolidBrush(FreefallTheme.Ink))
                        {
                            g.DrawString(title, titleFont, br, new RectangleF(24, y + 4, Math.Max(40, Width - 26 - rightReserved), 18), sf);
                        }

                        if (!showActions)
                        {
                            sf.Alignment = StringAlignment.Far;
                            string dur = t.DurationSec < 60.0
                                ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} s", t.DurationSec)
                                : FormatElapsed(t.DurationSec);
                            using (var br = new SolidBrush(FreefallTheme.Ink3))
                            {
                                g.DrawString(dur, monoFont, br, new RectangleF(rowRect.Right - 74, y + 5, 38, 16), sf);
                                g.DrawString(FormatAgo(t.StartedUtc), monoFont, br, new RectangleF(rowRect.Right - 34, y + 5, 32, 16), sf);
                            }
                            sf.Alignment = StringAlignment.Near;
                        }
                    }

                    for (int i = 0; i < _hitBtns.Count; i++)
                    {
                        var hb = _hitBtns[i];
                        bool bhov = (i == _hoverBtnIdx);
                        using (var p = FreefallGfx.RoundedRect(hb.Rect, 5f))
                        {
                            using (var br = new SolidBrush(bhov ? hb.Color : Color.FromArgb(36, hb.Color)))
                            {
                                g.FillPath(br, p);
                            }
                            using (var pen = new Pen(Color.FromArgb(135, hb.Color), 1f))
                            {
                                g.DrawPath(pen, p);
                            }
                        }
                        using (var bsf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, HotkeyPrefix = HotkeyPrefix.None })
                        using (var tbr = new SolidBrush(bhov ? Color.White : hb.Color))
                        {
                            g.DrawString(hb.Label, btnFont, tbr, hb.Rect, bsf);
                        }
                    }
                }
            }

            private void AddInlineBtn(ref int rx, int y, int w, string label, string actionType, string taskId, Color color)
            {
                rx -= w;
                _hitBtns.Add(new HitBtn
                {
                    Rect = new Rectangle(rx, y, w, 18),
                    ActionType = actionType,
                    TaskId = taskId,
                    Label = label,
                    Color = color
                });
                rx -= 4;
            }

            private static string FormatAgo(DateTime utc)
            {
                double s = Math.Max(0.0, (DateTime.UtcNow - utc).TotalSeconds);
                if (s < 3600.0) return Math.Max(1, (int)(s / 60.0)) + "m";
                if (s < 86400.0) return ((int)(s / 3600.0)) + "h";
                return utc.ToLocalTime().ToString("ddd", CultureInfo.InvariantCulture);
            }
        }
    }
}
