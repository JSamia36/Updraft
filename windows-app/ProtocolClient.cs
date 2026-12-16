using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FreefallWindows
{
    public sealed class ConfirmPromptEvent
    {
        public string ConfirmId;
        public string CmdId;
        public string Summary;
        public double CountdownSec;
    }

    public sealed class TaskUpdateEvent
    {
        public string TaskId = "";
        public string Title = "";
        public string State = "";
        public string Summary = "";
        public List<string> Notes = new List<string>();
    }

    public sealed class ClockReportEvent
    {
        public string CmdId = "";
        public double? Obs;
        public double? Net;
        public double? Inf;
        public double? Line;
        public double? Disp;
        public double? App;
        public double? Fb;
    }

    public sealed class LiveStateEvent
    {
        public bool On;
        public string Provider;
        public double? Fps;
        public int? AudioRate;
        public string Error;
    }

    public sealed class LiveActivityEvent
    {
        public string Who = "";
        public bool Active;
        public bool Interrupted;
    }

    public sealed class SafetyEvent
    {
        public string CmdId = "";
        public double? Risk;
        public string Outcome;
        public string Reason;
        public bool Finished;
    }

    public sealed class CommandDoneEvent
    {
        public string CmdId = "";
        public string Line = "";
        public bool Ok;
        public string Via = "";
        public string Error;
        public string LocalNote;
    }

    /// <summary>
    /// Full Freefall v1 WebSocket client speaking protocol/freefall-protocol.v1.json.
    /// </summary>
    public sealed class ProtocolClient : IDisposable
    {
        private sealed class QueuedCommand
        {
            public string CmdId = "";
            public string Line = "";
            public string Verb = "";
            public Dictionary<string, object> Args;
            public string Mode = "";
            public uint FrameSeq;
            public string ElementTableId;
            public int? ElementN;
        }

        private static readonly int OwnPid = Process.GetCurrentProcess().Id;
        private const double IdleStateIntervalSec = 5.0;
        private const double IdleFrameHeartbeatSec = 30.0;

        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _frameLock = new SemaphoreSlim(1, 1);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly ScreenCapturer _capturer;
        private readonly InputExecutor _executor;
        private readonly OverlayForm _overlay;

        private readonly object _clipLock = new object();
        private List<Rectangle> _lastClipRects;
        private double _lastFrameSentSec = -100.0;
        private bool _switchOverrideActive = false;
        private int _switchOverrideBaseDisplayId = 0;
        private long _lastDriveInputTicks = 0;

        private readonly object _cmdLock = new object();
        private readonly Queue<QueuedCommand> _cmdQueue = new Queue<QueuedCommand>();
        private QueuedCommand _inFlightCmd;
        private CancellationTokenSource _cmdCts;
        private TaskCompletionSource<bool> _pauseGate;
        private bool _cmdPumping = false;
        private int _cmdGeneration = 0;

        private readonly object _elemLock = new object();
        private bool _readingElements = false;
        private CapturedFrame _pendingElementFrame;
        private ElementTableSnapshot _lastPushedTable;
        private List<string> _lastSentClientElements = new List<string>();
        private int _tableCounter = 0;

        private ClientWebSocket _ws;
        private CancellationTokenSource _cts;
        private Task _recvTask;
        private Task _frameTask;

        public string SessionId { get; private set; }
        public string LastFrontmostApp { get; private set; }
        public string CurrentMode = "guide";
        public bool AutoMode = false;
        public string ActiveTurnMode { get; private set; }
        public bool DriveConsent = false;
        public bool Confirmations = true;
        public int CaptureDisplayId = 0;
        public string CaptureMode = "screen"; // "screen" | "app"
        public string PrivateApp = "";
        public volatile bool IsLiveActive;
        public volatile bool WalkthroughActive;
        public volatile bool IsPaused;
        public IList<VoiceMacro> VoiceMacros;
        public Func<BoardStepContext> BoardContextProvider;

        public bool IsPrivateMode
        {
            get { return string.Equals(CaptureMode, "app", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(PrivateApp); }
        }

        public bool IsConnected { get { return _ws != null && _ws.State == WebSocketState.Open; } }

        public bool IsBusy
        {
            get
            {
                lock (_cmdLock)
                {
                    return _inFlightCmd != null || _cmdQueue.Count > 0 || _executor.HasHeldInput;
                }
            }
        }

        public bool IsExecutingDriveInput
        {
            get
            {
                if (_executor != null && _executor.HasHeldInput) return true;
                lock (_cmdLock)
                {
                    if (_inFlightCmd != null && IsDriveInputVerb(ExtractCommandVerb(_inFlightCmd.Line)))
                    {
                        return true;
                    }
                    foreach (var q in _cmdQueue)
                    {
                        if (q != null && IsDriveInputVerb(ExtractCommandVerb(q.Line)))
                        {
                            return true;
                        }
                    }
                }
                long lastTicks = System.Threading.Interlocked.Read(ref _lastDriveInputTicks);
                if (lastTicks > 0)
                {
                    double elapsedSec = (double)(Stopwatch.GetTimestamp() - lastTicks) / Stopwatch.Frequency;
                    if (elapsedSec >= 0.0 && elapsedSec <= 1.2) return true;
                }
                return false;
            }
        }

        private static bool IsDriveInputVerb(string verb)
        {
            if (string.IsNullOrEmpty(verb)) return false;
            return verb == "click" || verb == "double" || verb == "right_click" ||
                   verb == "move" || verb == "drag" || verb == "down" || verb == "up" ||
                   verb == "scroll" || verb == "type" || verb == "press" ||
                   verb == "key_down" || verb == "key_up" || verb == "paste" ||
                   verb == "open" || verb == "focus";
        }

        // Backwards-compatible events
        public event Action<string> StatusChanged;
        public event Action<string> SayReceived;
        public event Action<string> TranscriptReceived;
        public event Action<string> ErrorReceived;
        public event Action<string> LogLine;
        public event Action<ConfirmPromptEvent> ConfirmRequested;
        public event Action<string, string> TaskUpdated;

        // Extended Protocol v1 typed events
        public event Action<TaskUpdateEvent> TaskDetailUpdated;
        public event Action<ClockReportEvent> ClockReported;
        public event Action<LiveStateEvent> LiveStateChanged;
        public event Action<string> LiveActivityChanged;
        public event Action<LiveActivityEvent> LiveActivityDetailChanged;
        public event Action<SafetyEvent> SafetyUpdated;
        public event Action<byte[]> VoiceAudioReceived;
        public event Action<CommandDoneEvent> CommandCompleted;
        public event Action<string, string, bool> LiveTranscriptReceived;
        public event Action<string> WalkthroughControlReceived;
        public event Action<string, string> ModeRouted;
        public event Action<string, string, string> MacroMatched;
        public event Action<int, string> SmartDisplaySelected;

        public ProtocolClient(ScreenCapturer capturer, InputExecutor executor, OverlayForm overlay)
        {
            _capturer = capturer;
            _executor = executor;
            _overlay = overlay;
            LastFrontmostApp = "";
        }

        public void SetMode(string mode)
        {
            if (!string.IsNullOrWhiteSpace(mode))
            {
                string norm = mode.Trim().ToLowerInvariant();
                if (norm == "auto")
                {
                    AutoMode = true;
                    CurrentMode = "guide";
                }
                else
                {
                    AutoMode = false;
                    CurrentMode = norm;
                }
                ActiveTurnMode = null;
            }
            SyncCaptureDetailMode();
        }

        private static bool IsDocumentTextApp(string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return false;
            string low = appName.Trim().ToLowerInvariant();
            if (low.EndsWith(".exe", StringComparison.Ordinal)) low = low.Substring(0, low.Length - 4);
            return low == "winword" || low == "notepad" || low == "wordpad" || low == "onenote";
        }

        private static bool IsTextDenseApp(string appName)
        {
            if (string.IsNullOrWhiteSpace(appName)) return false;
            string low = appName.Trim().ToLowerInvariant();
            if (low.EndsWith(".exe", StringComparison.Ordinal)) low = low.Substring(0, low.Length - 4);
            return low == "excel" || low == "winword" || low == "powerpnt" ||
                   low == "code" || low == "code - insiders" || low == "antigravity" ||
                   low == "cursor" || low == "notion" || low == "windowsterminal" ||
                   low == "notepad++" || low == "sublime_text" || low == "onenote";
        }

        private void SyncCaptureDetailMode()
        {
            if (_capturer != null)
            {
                if (IsLiveActive)
                {
                    _capturer.HighDetailMode = false;
                    return;
                }
                if (IsTextDenseApp(LastFrontmostApp))
                {
                    // Keep crisp 1600px / q82 frames for Word, Excel, PowerPoint, and code editors even in Drive mode
                    // so small document text and cell values are always sharp and legible.
                    _capturer.HighDetailMode = true;
                    return;
                }
                if (!string.IsNullOrEmpty(ActiveTurnMode))
                {
                    _capturer.HighDetailMode = string.Equals(ActiveTurnMode, "guide", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    _capturer.HighDetailMode = AutoMode || string.Equals(CurrentMode, "guide", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        public Task ConnectAsync(string wsUrl, string mode, bool driveConsent, bool confirmations)
        {
            return ConnectAsync(wsUrl, mode, driveConsent, confirmations, CaptureMode, PrivateApp);
        }

        public async Task ConnectAsync(string wsUrl, string mode, bool driveConsent, bool confirmations, string captureMode, string privateApp)
        {
            await DisconnectAsync();
            string normMode = (mode ?? "").Trim().ToLowerInvariant();
            if (normMode == "auto")
            {
                AutoMode = true;
                CurrentMode = "guide";
            }
            else
            {
                AutoMode = false;
                CurrentMode = string.IsNullOrEmpty(normMode) ? "guide" : normMode;
            }
            ActiveTurnMode = null;
            DriveConsent = driveConsent;
            Confirmations = confirmations;
            CaptureMode = string.Equals(captureMode, "app", StringComparison.OrdinalIgnoreCase) ? "app" : "screen";
            PrivateApp = (privateApp ?? "").Trim();
            SessionId = null;
            LastFrontmostApp = IsPrivateMode ? PrivateApp : "";
            IsLiveActive = false;

            SyncCaptureDetailMode();
            _capturer.ConfigureCapture(CaptureMode, PrivateApp);
            if (!IsPrivateMode)
            {
                SyncOverlayClipRects(null);
            }
            _lastFrameSentSec = -100.0;
            _switchOverrideActive = false;
            _switchOverrideBaseDisplayId = 0;
            _executor.ClearElementTables();
            _capturer.ClearUiElements();
            lock (_elemLock)
            {
                _lastPushedTable = null;
                _pendingElementFrame = null;
                _readingElements = false;
                _lastSentClientElements = new List<string>();
                _tableCounter = 0;
            }

            _clock.Restart();
            _cts = new CancellationTokenSource();
            _ws = new ClientWebSocket();
            await _ws.ConnectAsync(new Uri(wsUrl), _cts.Token);

            var displays = new List<Dictionary<string, object>>();
            foreach (var d in Win32.ListDisplays())
            {
                displays.Add(new Dictionary<string, object>
                {
                    { "id", d.Id },
                    { "width_pt", d.Width },
                    { "height_pt", d.Height },
                    { "scale", d.Scale },
                    { "origin", new object[] { d.X, d.Y } }
                });
            }

            var createData = new Dictionary<string, object>
            {
                { "client", "FreefallWindows/0.2" },
                { "displays", displays },
                { "modes", new[] { "dry-run", "background", "drive", "guide" } },
                { "mode", CurrentMode },
                { "auto_mode", AutoMode },
                { "input_backend", (!AutoMode && (CurrentMode == "guide" || CurrentMode == "dry-run")) ? "none" : "sendinput" },
                { "capabilities", new[] { "ax.query", "ax.elements", "live", "voice.out" } },
                { "drive_consent", DriveConsent },
                { "capture", IsPrivateMode ? "app" : "screen" },
                { "confirmations", Confirmations }
            };
            if (IsPrivateMode)
            {
                createData["target_app"] = PrivateApp;
            }
            await SendEventAsync("session.create", createData);

            // Send an initial frame immediately so the brain has screen context right away.
            await SendFrameOnceAsync(true);
            await SendClientStateAsync();

            _recvTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
            _frameTask = Task.Run(() => FrameLoopAsync(_cts.Token));
        }

        public async Task DisconnectAsync()
        {
            CancelQueuedCommandsInternal();
            if (_cts != null)
            {
                try { _cts.Cancel(); } catch { }
            }
            if (_ws != null)
            {
                try
                {
                    if (_ws.State == WebSocketState.Open)
                    {
                        await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                    }
                }
                catch { }
                try { _ws.Dispose(); } catch { }
                _ws = null;
            }
            if (_cts != null)
            {
                _cts.Dispose();
                _cts = null;
            }
            SessionId = null;
            ActiveTurnMode = null;
            IsLiveActive = false;
            SyncCaptureDetailMode();
            SyncOverlayClipRects(null);
        }

        public async Task<int> PrepareDisplayForPromptAsync(string promptText, Point? cursor)
        {
            if (_capturer == null || IsPrivateMode || CaptureDisplayId != 0)
            {
                return CaptureDisplayId;
            }
            string reason;
            int picked = _capturer.SuggestDisplayForPrompt(promptText, cursor, out reason);
            if (picked == -1 || picked > 0)
            {
                _capturer.PinDisplayForNextFrames(picked, 12.0);
                EmitLog("[display] smart router -> " + (picked == -1 ? "All Monitors" : ("Monitor " + picked)) +
                    (string.IsNullOrEmpty(reason) ? "" : (" (" + reason + ")")));
                var ev = SmartDisplaySelected;
                if (ev != null)
                {
                    try { ev(picked, reason ?? ""); } catch { }
                }
                if (IsConnected)
                {
                    await SendFrameOnceAsync(true);
                    await SendClientStateAsync(null, true);
                }
            }
            return picked;
        }

        private int GetEffectiveCaptureDisplayId()
        {
            if (_switchOverrideActive)
            {
                int pinned;
                if (CaptureDisplayId == _switchOverrideBaseDisplayId && _capturer != null && _capturer.TryGetActivePinnedDisplayId(out pinned))
                {
                    return 0;
                }
                _switchOverrideActive = false;
            }
            return CaptureDisplayId;
        }

        public async Task SendTextAsync(string text, Point? pointer)
        {
            if (!IsConnected || string.IsNullOrWhiteSpace(text)) return;
            int prepared = await PrepareDisplayForPromptAsync(text, pointer);
            if (prepared == 0 || CaptureDisplayId != 0 || IsPrivateMode)
            {
                await SendFrameOnceAsync(true);
                await SendClientStateAsync(null, true);
            }
            var data = new Dictionary<string, object> { { "text", text.Trim() } };
            if (pointer.HasValue)
            {
                data["pointer"] = new Dictionary<string, object> { { "x", pointer.Value.X }, { "y", pointer.Value.Y } };
            }
            await SendEventAsync("input.text.append", data);
        }

        public async Task SendAudioAsync(byte[] pcm24k, Point? pointer)
        {
            if (!IsConnected || pcm24k == null || pcm24k.Length == 0) return;
            // Send audio FIRST so Whisper starts transcribing immediately with zero screenshot delay!
            uint seq = 0;
            const int chunkSize = 32768;
            for (int off = 0; off < pcm24k.Length; off += chunkSize)
            {
                int len = Math.Min(chunkSize, pcm24k.Length - off);
                seq++;
                byte[] packet = PackMedia(2, _clock.Elapsed.TotalSeconds, seq, pcm24k, off, len);
                await SendBinaryAsync(packet);
            }
            await SendAudioEndAsync(pointer);
            // Capture a fresh frame and UIA elements in parallel while Whisper transcribes (~150ms).
            await SendFrameOnceAsync(true);
            await SendClientStateAsync(null, true);
        }

        public async Task SendAudioChunkAsync(byte[] pcm24k, uint seq)
        {
            if (!IsConnected || pcm24k == null || pcm24k.Length == 0) return;
            byte[] packet = PackMedia(2, _clock.Elapsed.TotalSeconds, seq, pcm24k, 0, pcm24k.Length);
            await SendBinaryAsync(packet);
        }

        public async Task SendAudioEndAsync(Point? pointer)
        {
            if (!IsConnected) return;
            var endData = new Dictionary<string, object>();
            if (pointer.HasValue)
            {
                endData["pointer"] = new Dictionary<string, object> { { "x", pointer.Value.X }, { "y", pointer.Value.Y } };
            }
            await SendEventAsync("input.audio.end", endData);
        }

        public async Task SendLiveStartAsync(string provider = null)
        {
            if (!IsConnected) return;
            await SendFrameOnceAsync(true);
            var data = new Dictionary<string, object>();
            if (!string.IsNullOrWhiteSpace(provider))
            {
                data["provider"] = provider.Trim();
            }
            await SendEventAsync("live.start", data);
        }

        public async Task SendLiveStopAsync()
        {
            if (!IsConnected) return;
            await SendEventAsync("live.stop", new Dictionary<string, object>());
        }

        public async Task SendTaskActionAsync(string actionType, string taskId)
        {
            if (!IsConnected || string.IsNullOrWhiteSpace(actionType) || string.IsNullOrWhiteSpace(taskId)) return;
            object tidObj = taskId;
            int numericId;
            if (int.TryParse(taskId, out numericId)) tidObj = numericId;
            await SendEventAsync(actionType, new Dictionary<string, object>
            {
                { "task_id", tidObj }
            });
        }

        public Task SendWalkthroughStateAsync(bool active)
        {
            WalkthroughActive = active;
            return SendClientStateAsync();
        }

        public Task SendClientStateAsync()
        {
            return SendClientStateAsync(null, false);
        }

        public Task PushClientStateNowAsync(BoardStepContext boardContextOverride = null)
        {
            if (!IsConnected) return Task.FromResult(0);
            return SendClientStateAsync(boardContextOverride, false);
        }

        public Task SendClientStateAsync(BoardStepContext boardContextOverride)
        {
            return SendClientStateAsync(boardContextOverride, false);
        }

        private bool ShouldHarvestElementsNow(bool forceHarvest)
        {
            if (forceHarvest) return true;
            if (IsBusy || IsLiveActive) return true;
            if (string.Equals(ActiveTurnMode, "drive", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ActiveTurnMode, "background", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private static bool SameStringList(List<string> a, List<string> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }

        public async Task SendClientStateAsync(BoardStepContext boardContextOverride, bool includeElements)
        {
            if (!IsConnected) return;
            Win32.RecordForegroundExternalWindow(OwnPid);
            int extDisplay = Win32.ForegroundExternalDisplayId(OwnPid);
            if (extDisplay > 0)
            {
                _capturer.LastExternalDisplayId = extDisplay;
            }
            Point pt = Win32.CursorPosition();
            bool isOwnProcess;
            string frontmost = ResolveReportedFrontmostApp(out isOwnProcess);
            if (IsPrivateMode)
            {
                LastFrontmostApp = !string.IsNullOrEmpty(frontmost) ? frontmost : (PrivateApp ?? "");
            }
            else if (!isOwnProcess && !string.IsNullOrEmpty(frontmost))
            {
                LastFrontmostApp = frontmost;
            }
            else if (string.IsNullOrEmpty(LastFrontmostApp))
            {
                try
                {
                    var wins = Win32.ListTopLevelWindowsZOrder(false, true);
                    if (wins != null && wins.Count > 0 && !string.IsNullOrEmpty(wins[0].ProcessName))
                    {
                        LastFrontmostApp = wins[0].ProcessName;
                    }
                }
                catch { }
            }
            List<string> openApps;
            if (IsPrivateMode)
            {
                openApps = new List<string>();
                if (!string.IsNullOrEmpty(_capturer.BoundTargetName))
                {
                    openApps.Add(_capturer.BoundTargetName);
                }
            }
            else
            {
                openApps = Win32.ListOpenAppNames();
            }
            var data = new Dictionary<string, object>
            {
                { "held", _executor.HeldKeyList() },
                { "frontmost_app", frontmost },
                { "open_apps", openApps },
                { "pointer", new Dictionary<string, object> { { "x", pt.X }, { "y", pt.Y } } },
                { "drive_consent", DriveConsent },
                { "auto_mode", AutoMode },
                { "mode", CurrentMode },
                { "walkthrough_active", WalkthroughActive },
                { "macros", SerializeVoiceMacros(VoiceMacros) }
            };
            if (!IsPrivateMode)
            {
                data["displays_info"] = BuildDisplaysInfoPayload();
            }
            BoardStepContext bc = boardContextOverride;
            if (bc == null)
            {
                var bcProvider = BoardContextProvider;
                if (bcProvider != null)
                {
                    try { bc = bcProvider(); } catch { }
                }
            }
            if (bc != null && bc.Active)
            {
                data["board_context"] = bc.ToWireDict();
            }
            else if (BoardContextProvider != null)
            {
                data["board_context"] = new Dictionary<string, object> { { "active", false } };
            }

            if (ShouldHarvestElementsNow(includeElements))
            {
                try
                {
                    CapturedFrame latest = _capturer.GetFrame(0);
                    Rectangle captureBounds = latest != null ? latest.SourceRect : Rectangle.Empty;
                    List<string> harvested = _capturer.HarvestActiveWindowElements(IntPtr.Zero, captureBounds, 42, 45);
                    if (harvested != null && harvested.Count > 42)
                    {
                        harvested = harvested.GetRange(0, 42);
                    }
                    bool changed;
                    bool hadPrevious;
                    lock (_elemLock)
                    {
                        hadPrevious = _lastSentClientElements != null && _lastSentClientElements.Count > 0;
                        changed = !SameStringList(_lastSentClientElements, harvested);
                        if (changed || (includeElements && harvested != null && harvested.Count > 0))
                        {
                            _lastSentClientElements = harvested != null ? new List<string>(harvested) : new List<string>();
                        }
                    }
                    if (harvested != null && harvested.Count > 0)
                    {
                        if (changed || includeElements || IsBusy)
                        {
                            data["elements"] = harvested;
                        }
                    }
                    else if (hadPrevious)
                    {
                        data["elements"] = new List<string>();
                    }
                }
                catch { }
            }

            if (includeElements || IsBusy)
            {
                try
                {
                    string docApp = !string.IsNullOrEmpty(frontmost) ? frontmost : LastFrontmostApp;
                    if (IsDocumentTextApp(docApp))
                    {
                        string docText = _capturer.HarvestActiveDocumentText(IntPtr.Zero, 2400);
                        data["document_text"] = docText ?? "";
                    }
                    else
                    {
                        data["document_text"] = "";
                    }
                }
                catch { }
            }

            await SendEventAsync("client.state", data);
        }

        private List<Dictionary<string, object>> BuildDisplaysInfoPayload()
        {
            var result = new List<Dictionary<string, object>>();
            try
            {
                var summaries = Win32.ListDisplaysWithApps();
                if (summaries == null || summaries.Count == 0) return result;
                int activeId = _capturer != null ? _capturer.ActiveCapturedDisplayId : 0;
                if (activeId == 0 && _capturer != null)
                {
                    DisplayInfo picked = _capturer.PickDisplay(GetEffectiveCaptureDisplayId());
                    if (picked != null)
                    {
                        activeId = (picked.Id == 0) ? -1 : picked.Id;
                    }
                }
                int limit = Math.Min(8, summaries.Count);
                for (int i = 0; i < limit; i++)
                {
                    var ds = summaries[i];
                    if (ds == null) continue;
                    bool isCapturing = (activeId == -1) || (activeId == ds.Id);
                    result.Add(new Dictionary<string, object>
                    {
                        { "id", ds.Id },
                        { "label", ds.Label ?? ("Monitor " + ds.Id) },
                        { "position", ds.PositionTag ?? "" },
                        { "width", ds.Width },
                        { "height", ds.Height },
                        { "primary", ds.IsMain },
                        { "capturing", isCapturing },
                        { "apps", ds.Apps ?? new List<string>() }
                    });
                }
            }
            catch { }
            return result;
        }

        private static List<Dictionary<string, object>> SerializeVoiceMacros(IList<VoiceMacro> macros)
        {
            var result = new List<Dictionary<string, object>>();
            if (macros == null) return result;
            try
            {
                int count = macros.Count;
                for (int i = 0; i < count && result.Count < 50; i++)
                {
                    VoiceMacro m = macros[i];
                    if (m == null) continue;
                    string trigger = (m.Trigger ?? "").Trim();
                    string prompt = (m.Prompt ?? "").Trim();
                    if (string.IsNullOrEmpty(trigger) || string.IsNullOrEmpty(prompt)) continue;
                    result.Add(new Dictionary<string, object>
                    {
                        { "trigger", trigger },
                        { "prompt", prompt },
                        { "mode", (m.Mode ?? "").Trim().ToLowerInvariant() },
                        { "app_filter", (m.AppFilter ?? "").Trim() }
                    });
                }
            }
            catch { }
            return result;
        }

        public void PauseExecution()
        {
            lock (_cmdLock)
            {
                if (IsPaused) return;
                IsPaused = true;
                if (_pauseGate == null || _pauseGate.Task.IsCompleted)
                {
                    _pauseGate = new TaskCompletionSource<bool>();
                }
            }
            EmitLog("[cmd] execution paused");
        }

        public void ResumeExecution()
        {
            TaskCompletionSource<bool> gate = null;
            lock (_cmdLock)
            {
                if (!IsPaused && _pauseGate == null) return;
                IsPaused = false;
                gate = _pauseGate;
                _pauseGate = null;
            }
            if (gate != null)
            {
                gate.TrySetResult(true);
            }
            EmitLog("[cmd] execution resumed");
        }

        private string ResolveReportedFrontmostApp(out bool isOwnProcess)
        {
            isOwnProcess = false;
            int fgPid;
            string fgName;
            if (!Win32.ForegroundWindowInfo(out fgPid, out fgName)) return null;
            isOwnProcess = (fgPid == OwnPid);
            if (IsPrivateMode)
            {
                // Privacy: in Private mode never leak another app's name!
                if (_capturer.BoundTargetPid > 0 && fgPid == _capturer.BoundTargetPid)
                {
                    return fgName;
                }
                return null;
            }
            return fgName;
        }

        public async Task SendConfirmReplyAsync(string confirmId, bool approved)
        {
            if (!IsConnected) return;
            await SendEventAsync("confirm.reply", new Dictionary<string, object>
            {
                { "confirm_id", confirmId },
                { "approved", approved }
            });
        }

        public async Task SendNackAsync(string scope)
        {
            string[] cancelledIds = CancelQueuedCommandsInternal();
            string[] released = _executor.ReleaseAllHeld();
            if (!IsConnected) return;
            await SendEventAsync("computer.input.nack", new Dictionary<string, object>
            {
                { "scope", scope },
                { "cmd_ids", cancelledIds },
                { "released", released }
            });
        }

        private string[] CancelQueuedCommandsInternal()
        {
            var ids = new List<string>();
            CancellationTokenSource oldCts = null;
            TaskCompletionSource<bool> oldGate = null;
            lock (_cmdLock)
            {
                _cmdGeneration++;
                if (_inFlightCmd != null && !string.IsNullOrEmpty(_inFlightCmd.CmdId))
                {
                    ids.Add(_inFlightCmd.CmdId);
                }
                while (_cmdQueue.Count > 0)
                {
                    var q = _cmdQueue.Dequeue();
                    if (q != null && !string.IsNullOrEmpty(q.CmdId)) ids.Add(q.CmdId);
                }
                _inFlightCmd = null;
                oldCts = _cmdCts;
                _cmdCts = null;
                IsPaused = false;
                oldGate = _pauseGate;
                _pauseGate = null;
            }
            if (oldGate != null)
            {
                try { oldGate.TrySetResult(true); } catch { }
            }
            if (oldCts != null)
            {
                try { oldCts.Cancel(); } catch { }
                try { oldCts.Dispose(); } catch { }
            }
            return ids.ToArray();
        }

        public async Task SendEventAsync(string type, Dictionary<string, object> data)
        {
            if (_ws == null || _ws.State != WebSocketState.Open) return;
            var env = new Dictionary<string, object>
            {
                { "type", type },
                { "id", NewEventId() },
                { "session", SessionId },
                { "ts", Math.Round(_clock.Elapsed.TotalSeconds, 6) },
                { "data", data ?? new Dictionary<string, object>() }
            };
            byte[] bytes = Encoding.UTF8.GetBytes(_json.Serialize(env));
            await _sendLock.WaitAsync();
            try
            {
                if (_ws != null && _ws.State == WebSocketState.Open)
                {
                    await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _cts != null ? _cts.Token : CancellationToken.None);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private static string NewEventId()
        {
            return "evt_" + Guid.NewGuid().ToString("N").Substring(0, 20);
        }

        private async Task SendBinaryAsync(byte[] bytes)
        {
            if (_ws == null || _ws.State != WebSocketState.Open) return;
            await _sendLock.WaitAsync();
            try
            {
                if (_ws != null && _ws.State == WebSocketState.Open)
                {
                    await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Binary, true, _cts != null ? _cts.Token : CancellationToken.None);
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task FrameLoopAsync(CancellationToken ct)
        {
            int activeTicks = 0;
            double lastIdleStateSec = _clock.Elapsed.TotalSeconds;
            while (!ct.IsCancellationRequested && IsConnected)
            {
                if (IsBusy || IsLiveActive)
                {
                    try { await Task.Delay(350, ct); } catch { break; }
                    if (ct.IsCancellationRequested || !IsConnected) break;

                    try
                    {
                        await SendFrameOnceAsync(false);
                        activeTicks++;
                        if (activeTicks % 4 == 0)
                        {
                            await SendClientStateAsync();
                        }
                        lastIdleStateSec = _clock.Elapsed.TotalSeconds;
                    }
                    catch { }
                }
                else
                {
                    try { await Task.Delay(250, ct); } catch { break; }
                    if (ct.IsCancellationRequested || !IsConnected) break;
                    if (IsBusy || IsLiveActive) continue;

                    double nowSec = _clock.Elapsed.TotalSeconds;
                    try
                    {
                        if ((nowSec - lastIdleStateSec) >= IdleStateIntervalSec)
                        {
                            lastIdleStateSec = nowSec;
                            await SendClientStateAsync();
                        }
                        if ((nowSec - _lastFrameSentSec) >= IdleFrameHeartbeatSec)
                        {
                            await SendFrameOnceAsync(false);
                        }
                    }
                    catch { }
                }
            }
        }

        private void SyncOverlayClipRects(List<Rectangle> rects)
        {
            if (_overlay == null) return;
            List<Rectangle> toApply = null;
            bool changed = false;
            lock (_clipLock)
            {
                bool hasRects = rects != null && rects.Count > 0;
                if (!hasRects)
                {
                    if (_lastClipRects != null)
                    {
                        _lastClipRects = null;
                        changed = true;
                        toApply = null;
                    }
                }
                else
                {
                    bool same = _lastClipRects != null && _lastClipRects.Count == rects.Count;
                    if (same)
                    {
                        for (int i = 0; i < rects.Count; i++)
                        {
                            if (_lastClipRects[i] != rects[i])
                            {
                                same = false;
                                break;
                            }
                        }
                    }
                    if (!same)
                    {
                        _lastClipRects = new List<Rectangle>(rects);
                        toApply = _lastClipRects;
                        changed = true;
                    }
                }
            }
            if (changed)
            {
                _overlay.SetClipRects(toApply);
            }
        }

        /// <summary>
        /// Speculatively captures and pushes a fresh frame (and updates client state / frontmost app)
        /// on speech start (PTT key-down or Hands-Free VAD speech-start) if connected and no capture
        /// is already in flight, so the brain frame ring is already warm before speech ends.
        /// </summary>
        public Task PrefetchFrameAsync()
        {
            if (!IsConnected) return Task.FromResult(0);
            bool acquired = false;
            try
            {
                acquired = _frameLock.Wait(0);
            }
            catch
            {
                return Task.FromResult(0);
            }
            if (!acquired) return Task.FromResult(0);

            return Task.Run(async () =>
            {
                try
                {
                    await SendFrameLockedAsync(true);
                }
                catch { }
                finally
                {
                    try { _frameLock.Release(); } catch { }
                }
                try
                {
                    if (IsConnected) await SendClientStateAsync(null, true);
                }
                catch { }
            });
        }

        public async Task SendFrameOnceAsync(bool force)
        {
            if (!IsConnected) return;
            await _frameLock.WaitAsync();
            try
            {
                await SendFrameLockedAsync(force);
            }
            finally
            {
                _frameLock.Release();
            }
        }

        private async Task SendFrameLockedAsync(bool force)
        {
            if (!IsConnected) return;
            SyncCaptureDetailMode();
            double nowSec = _clock.Elapsed.TotalSeconds;
            var frame = _capturer.CaptureIfChanged(GetEffectiveCaptureDisplayId(), nowSec, force);
            if (IsPrivateMode)
            {
                if (frame != null)
                {
                    SyncOverlayClipRects(frame.Windows);
                }
                else if (!string.IsNullOrEmpty(_capturer.PrivateUnavailableReason))
                {
                    SyncOverlayClipRects(null);
                }
            }
            else
            {
                SyncOverlayClipRects(null);
            }

            if (frame == null) return;
            _lastFrameSentSec = nowSec;
            byte[] packet = PackMedia(1, frame.Timestamp, frame.Seq, frame.JpegBytes, 0, frame.JpegBytes.Length);
            await SendBinaryAsync(packet);

            var meta = new Dictionary<string, object>
            {
                { "seq", (int)frame.Seq },
                { "width", frame.Width },
                { "height", frame.Height },
                { "display", frame.Display != null ? frame.Display.Id : 1 },
                { "scale", frame.Display != null ? frame.Display.Scale : 1.0 },
                { "changed_rect", frame.ChangedRect ?? new int[0] }
            };
            if (frame.Region != null && frame.Region.Length == 4)
            {
                meta["region"] = frame.Region;
            }
            if (frame.WindowCount.HasValue)
            {
                meta["windows"] = frame.WindowCount.Value;
            }
            await SendEventAsync("media.frame.meta", meta);

            if (IsPrivateMode && _capturer.BoundTargetPid > 0)
            {
                ScheduleElementTablePush(frame);
            }
        }

        private void ScheduleElementTablePush(CapturedFrame frame)
        {
            lock (_elemLock)
            {
                if (_readingElements)
                {
                    _pendingElementFrame = frame;
                    return;
                }
                _readingElements = true;
            }
            Task.Run(() => PushElementTableLoopAsync(frame));
        }

        private async Task PushElementTableLoopAsync(CapturedFrame initialFrame)
        {
            CapturedFrame current = initialFrame;
            while (current != null && IsConnected && IsPrivateMode)
            {
                try
                {
                    int targetPid = _capturer.BoundTargetPid;
                    if (targetPid > 0)
                    {
                        var table = _executor.BuildElementTable(current, targetPid, 150);
                        bool same;
                        string reuseId = null;
                        lock (_elemLock)
                        {
                            same = _lastPushedTable != null && _lastPushedTable.SameEntriesAs(table);
                            if (same)
                            {
                                reuseId = _lastPushedTable.TableId;
                            }
                            else
                            {
                                _tableCounter++;
                                table.TableId = "e" + _tableCounter;
                                _lastPushedTable = table;
                            }
                        }

                        if (same)
                        {
                            await SendEventAsync("ax.elements", new Dictionary<string, object>
                            {
                                { "table", reuseId },
                                { "frame_seq", (int)current.Seq },
                                { "frame", new[] { current.Width, current.Height } },
                                { "unchanged", true }
                            });
                        }
                        else
                        {
                            _executor.RegisterElementTable(table);
                            var wireEls = new List<Dictionary<string, object>>(table.Entries.Count);
                            for (int i = 0; i < table.Entries.Count; i++)
                            {
                                wireEls.Add(table.Entries[i].ToWireDict(true));
                            }
                            var payload = new Dictionary<string, object>
                            {
                                { "table", table.TableId },
                                { "frame_seq", (int)current.Seq },
                                { "frame", new[] { current.Width, current.Height } },
                                { "elements", wireEls }
                            };
                            if (table.Truncated) payload["truncated"] = true;
                            await SendEventAsync("ax.elements", payload);
                        }
                    }
                }
                catch { }

                lock (_elemLock)
                {
                    if (_pendingElementFrame != null)
                    {
                        current = _pendingElementFrame;
                        _pendingElementFrame = null;
                    }
                    else
                    {
                        _readingElements = false;
                        current = null;
                    }
                }
            }
            lock (_elemLock)
            {
                _readingElements = false;
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            byte[] buf = new byte[65536];
            var ms = new MemoryStream();
            while (!ct.IsCancellationRequested && _ws != null && _ws.State == WebSocketState.Open)
            {
                try
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await _ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                        if (res.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, res.Count);
                    }
                    while (!res.EndOfMessage);

                    if (res.MessageType == WebSocketMessageType.Text)
                    {
                        string text = Encoding.UTF8.GetString(ms.ToArray());
                        await HandleServerEventAsync(text);
                    }
                    else if (res.MessageType == WebSocketMessageType.Binary)
                    {
                        HandleBinaryMedia(ms.ToArray());
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    EmitLog("[ws] disconnected: " + ex.Message);
                    var ev = StatusChanged;
                    if (ev != null) ev("Disconnected");
                    return;
                }
            }
        }

        private void HandleBinaryMedia(byte[] raw)
        {
            if (raw == null || raw.Length <= 13) return;
            byte kind = raw[0];
            if (kind == 3)
            {
                int pcmLen = raw.Length - 13;
                byte[] pcm = new byte[pcmLen];
                Buffer.BlockCopy(raw, 13, pcm, 0, pcmLen);
                var ev = VoiceAudioReceived;
                if (ev != null) ev(pcm);
            }
        }

        private async Task HandleServerEventAsync(string jsonText)
        {
            var env = _json.Deserialize<Dictionary<string, object>>(jsonText);
            if (env == null || !env.ContainsKey("type")) return;
            string type = env["type"] as string ?? "";
            var data = env.ContainsKey("data") ? env["data"] as Dictionary<string, object> : null;
            if (data == null) data = new Dictionary<string, object>();

            if (type == "session.created")
            {
                SessionId = data.ContainsKey("session") ? Convert.ToString(data["session"]) : null;
                string prov = data.ContainsKey("provider") ? Convert.ToString(data["provider"]) : "";
                EmitLog("Connected to brain (" + prov + ")");
            }
            else if (type == "computer.label.updated")
            {
                string lbl = data.ContainsKey("label") ? Convert.ToString(data["label"]) : "Listening";
                if (lbl == "Paused" || lbl == "Listening")
                {
                    CancelQueuedCommandsInternal();
                }
                if (lbl == "Listening")
                {
                    ActiveTurnMode = null;
                    SyncCaptureDetailMode();
                }
                var ev = StatusChanged;
                if (ev != null) ev(lbl);
            }
            else if (type == "mode.routed")
            {
                string routedMode = (ReadString(data, "mode") ?? "guide").Trim().ToLowerInvariant();
                string reason = ReadString(data, "reason") ?? "";
                ActiveTurnMode = routedMode;
                SyncCaptureDetailMode();
                if ((routedMode == "drive" || (routedMode == "background" && DriveConsent)) &&
                    Win32.IsForegroundOwnProcess(OwnPid))
                {
                    try { Win32.FocusExternalWindow(OwnPid, Win32.LastExternalHwnd); } catch { }
                }
                EmitLog("[auto] routed -> " + routedMode + (string.IsNullOrEmpty(reason) ? "" : (" (" + reason + ")")));
                var ev = ModeRouted;
                if (ev != null) ev(routedMode, reason);
            }
            else if (type == "live.state")
            {
                var ls = new LiveStateEvent
                {
                    On = ReadBool(data, "on", false),
                    Provider = ReadString(data, "provider"),
                    Fps = ReadNullableDouble(data, "fps"),
                    AudioRate = ReadNullableInt(data, "audio_rate"),
                    Error = ReadString(data, "error")
                };
                IsLiveActive = ls.On;
                SyncCaptureDetailMode();
                var ev = LiveStateChanged;
                if (ev != null) ev(ls);
            }
            else if (type == "live.activity")
            {
                string who = ReadString(data, "who") ?? "";
                bool active = ReadBool(data, "active", false);
                bool interrupted = ReadBool(data, "interrupted", false);
                var detail = new LiveActivityEvent { Who = who, Active = active, Interrupted = interrupted };
                var dev = LiveActivityDetailChanged;
                if (dev != null) dev(detail);

                string summary = interrupted ? "interrupted" : (who + ":" + (active ? "active" : "idle"));
                var ev = LiveActivityChanged;
                if (ev != null) ev(summary);
            }
            else if (type == "live.transcript")
            {
                string role = ReadString(data, "role") ?? "user";
                string text = ReadString(data, "text") ?? "";
                bool isFinal = ReadBool(data, "final", true);
                var lev = LiveTranscriptReceived;
                if (lev != null) lev(role, text, isFinal);

                if (string.Equals(role, "agent", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var sev = SayReceived;
                        if (sev != null) sev(text);
                    }
                }
                else
                {
                    EmitLog("[heard] " + (string.IsNullOrWhiteSpace(text) ? "(empty)" : text));
                    var ev = TranscriptReceived;
                    if (ev != null) ev(text);
                }
            }
            else if (type == "say")
            {
                string text = ReadString(data, "text") ?? "";
                if (!string.IsNullOrWhiteSpace(text))
                {
                    EmitLog("[say] " + text);
                    var ev = SayReceived;
                    if (ev != null) ev(text);
                }
            }
            else if (type == "ink.draw")
            {
                HandleInkDraw(data);
            }
            else if (type == "confirm.request")
            {
                var req = new ConfirmPromptEvent
                {
                    ConfirmId = Convert.ToString(data["confirm_id"]),
                    CmdId = data.ContainsKey("cmd_id") ? Convert.ToString(data["cmd_id"]) : "",
                    Summary = data.ContainsKey("summary") ? Convert.ToString(data["summary"]) : "Confirm action",
                    CountdownSec = data.ContainsKey("countdown_s") ? Convert.ToDouble(data["countdown_s"], CultureInfo.InvariantCulture) : 30.0
                };
                var ev = ConfirmRequested;
                if (ev != null) ev(req);
                else await SendConfirmReplyAsync(req.ConfirmId, false);
            }
            else if (type == "computer.commands")
            {
                EnqueueCommands(data);
            }
            else if (type == "cmd")
            {
                var wrapped = new Dictionary<string, object> { { "cmds", new object[] { data } } };
                EnqueueCommands(wrapped);
            }
            else if (type == "computer.safety.started" || type == "computer.safety.finished")
            {
                var se = new SafetyEvent
                {
                    CmdId = ReadString(data, "cmd_id") ?? "",
                    Risk = ReadNullableDouble(data, "risk"),
                    Outcome = ReadString(data, "outcome"),
                    Reason = ReadString(data, "reason"),
                    Finished = (type == "computer.safety.finished")
                };
                var ev = SafetyUpdated;
                if (ev != null) ev(se);
            }
            else if (type == "clock.report")
            {
                var cr = new ClockReportEvent
                {
                    CmdId = ReadString(data, "cmd_id") ?? "",
                    Obs = ReadNullableDouble(data, "obs"),
                    Net = ReadNullableDouble(data, "net"),
                    Inf = ReadNullableDouble(data, "inf"),
                    Line = ReadNullableDouble(data, "line"),
                    Disp = ReadNullableDouble(data, "disp"),
                    App = ReadNullableDouble(data, "app"),
                    Fb = ReadNullableDouble(data, "fb")
                };
                var ev = ClockReported;
                if (ev != null) ev(cr);
            }
            else if (type == "frame.request")
            {
                await SendFrameOnceAsync(true);
            }
            else if (type == "ax.query")
            {
                string qid = data.ContainsKey("query_id") ? Convert.ToString(data["query_id"]) : "";
                await SendFrameOnceAsync(true);
                var latest = _capturer.GetFrame(0);
                var els = _executor.QueryForegroundElements(latest);
                string appName;
                if (IsPrivateMode)
                {
                    appName = _capturer.BoundTargetName;
                }
                else
                {
                    appName = ResolveExternalAppNameForAxQuery();
                }
                var payload = new Dictionary<string, object>
                {
                    { "query_id", qid },
                    { "app", appName },
                    { "elements", els }
                };
                if (latest != null) payload["frame"] = new[] { latest.Width, latest.Height };
                await SendEventAsync("ax.result", payload);
            }
            else if (type == "macro.matched")
            {
                string trigger = ReadString(data, "trigger") ?? "";
                string prompt = ReadString(data, "prompt") ?? "";
                string mode = ReadString(data, "mode") ?? "";
                EmitLog("[macro] matched \"" + trigger + "\"" + (string.IsNullOrEmpty(mode) ? "" : (" (" + mode + ")")));
                var ev = MacroMatched;
                if (ev != null) ev(trigger, prompt, mode);
            }
            else if (type == "task.updated" || type == "task.done")
            {
                string taskId = data.ContainsKey("task_id") && data["task_id"] != null ? Convert.ToString(data["task_id"]) : "";
                string title = ReadString(data, "title") ?? "";
                string state = (type == "task.done") ? "done" : (ReadString(data, "state") ?? "");
                string summary = ReadString(data, "summary") ?? (type == "task.done" ? (ReadString(data, "text") ?? "") : "");
                var notes = new List<string>();
                if (data.ContainsKey("notes") && data["notes"] != null)
                {
                    if (data["notes"] is string)
                    {
                        notes.Add((string)data["notes"]);
                    }
                    else if (data["notes"] is IEnumerable)
                    {
                        foreach (object n in (IEnumerable)data["notes"])
                        {
                            if (n != null) notes.Add(Convert.ToString(n));
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(summary) && notes.Count == 0)
                {
                    notes.Add(summary);
                }
                var detail = new TaskUpdateEvent
                {
                    TaskId = taskId,
                    Title = title,
                    State = state,
                    Summary = summary,
                    Notes = notes
                };
                var dev = TaskDetailUpdated;
                if (dev != null) dev(detail);

                var ev = TaskUpdated;
                if (ev != null) ev(title, state);
            }
            else if (type == "walkthrough.control")
            {
                string action = ReadString(data, "action") ?? "";
                if (!string.IsNullOrWhiteSpace(action))
                {
                    string norm = action.Trim().ToLowerInvariant();
                    EmitLog("[walkthrough] " + norm);
                    var ev = WalkthroughControlReceived;
                    if (ev != null) ev(norm);
                }
            }
            else if (type == "error")
            {
                string msg = ReadString(data, "message") ?? "Unknown error";
                EmitLog("[error] " + msg);
                var ev = ErrorReceived;
                if (ev != null) ev(msg);
            }
        }

        private void EnqueueCommands(Dictionary<string, object> data)
        {
            var cmdsObj = data.ContainsKey("cmds") ? data["cmds"] as IEnumerable : null;
            if (cmdsObj == null) return;
            uint batchSeq = data.ContainsKey("frame_seq") && data["frame_seq"] != null
                ? Convert.ToUInt32(data["frame_seq"], CultureInfo.InvariantCulture)
                : 0;

            bool startPump = false;
            lock (_cmdLock)
            {
                foreach (object itemObj in cmdsObj)
                {
                    var cmd = itemObj as Dictionary<string, object>;
                    if (cmd == null) continue;
                    string cmdId = cmd.ContainsKey("cmd_id") ? Convert.ToString(cmd["cmd_id"]) : "";
                    string line = cmd.ContainsKey("line") ? Convert.ToString(cmd["line"]) : "";
                    string verb = ReadString(cmd, "verb") ?? "";
                    var cmdArgs = cmd.ContainsKey("args") ? cmd["args"] as Dictionary<string, object> : null;
                    string mode = cmd.ContainsKey("mode") && cmd["mode"] != null
                        ? Convert.ToString(cmd["mode"])
                        : (!string.IsNullOrEmpty(ActiveTurnMode) ? ActiveTurnMode : CurrentMode);
                    uint seq = cmd.ContainsKey("frame_seq") && cmd["frame_seq"] != null
                        ? Convert.ToUInt32(cmd["frame_seq"], CultureInfo.InvariantCulture)
                        : batchSeq;

                    string elemTableId = null;
                    int? elemN = null;
                    if (cmd.ContainsKey("element") && cmd["element"] is Dictionary<string, object>)
                    {
                        var elDict = (Dictionary<string, object>)cmd["element"];
                        elemTableId = ReadString(elDict, "table");
                        elemN = ReadNullableInt(elDict, "n");
                    }

                    _cmdQueue.Enqueue(new QueuedCommand
                    {
                        CmdId = cmdId,
                        Line = line,
                        Verb = verb,
                        Args = cmdArgs,
                        Mode = mode,
                        FrameSeq = seq,
                        ElementTableId = elemTableId,
                        ElementN = elemN
                    });
                }

                if (!_cmdPumping && _cmdQueue.Count > 0)
                {
                    _cmdPumping = true;
                    startPump = true;
                }
            }

            if (startPump)
            {
                Task.Run(() => PumpCommandsAsync());
            }
        }

        private string ResolveExternalAppNameForAxQuery()
        {
            int fgPid;
            string fgName;
            if (Win32.ForegroundWindowInfo(out fgPid, out fgName) && fgPid != OwnPid && !string.IsNullOrEmpty(fgName))
            {
                return fgName;
            }
            try
            {
                IntPtr ext = Win32.LastExternalHwnd;
                if (ext == IntPtr.Zero || !Win32.IsUsableExternalWindow(ext, OwnPid))
                {
                    ext = Win32.GetValidExternalHwnd(OwnPid);
                }
                if (ext != IntPtr.Zero)
                {
                    uint upid;
                    Win32.GetWindowThreadProcessId(ext, out upid);
                    if (upid != 0 && (int)upid != OwnPid)
                    {
                        string extName = Win32.GetProcessNameFast((int)upid);
                        if (!string.IsNullOrEmpty(extName)) return extName;
                    }
                }
            }
            catch { }
            return LastFrontmostApp;
        }

        private static async Task WaitPauseGateAsync(Task gateTask, CancellationToken ct)
        {
            if (gateTask == null || gateTask.IsCompleted) return;
            if (!ct.CanBeCanceled)
            {
                await gateTask;
                return;
            }
            var cancelTcs = new TaskCompletionSource<bool>();
            using (ct.Register(delegate { cancelTcs.TrySetResult(true); }))
            {
                await Task.WhenAny(gateTask, cancelTcs.Task);
            }
        }

        private async Task PumpCommandsAsync()
        {
            while (IsConnected)
            {
                Task pauseWait = null;
                CancellationToken pauseCt = CancellationToken.None;
                QueuedCommand cmd = null;
                int gen = 0;
                CancellationToken ct = CancellationToken.None;

                lock (_cmdLock)
                {
                    if (_cmdQueue.Count == 0)
                    {
                        _inFlightCmd = null;
                        _cmdPumping = false;
                        return;
                    }
                    if (IsPaused)
                    {
                        if (_pauseGate == null || _pauseGate.Task.IsCompleted)
                        {
                            _pauseGate = new TaskCompletionSource<bool>();
                        }
                        pauseWait = _pauseGate.Task;
                        pauseCt = _cts != null ? _cts.Token : CancellationToken.None;
                    }
                    else
                    {
                        cmd = _cmdQueue.Dequeue();
                        _inFlightCmd = cmd;
                        gen = _cmdGeneration;
                        if (_cmdCts != null) { try { _cmdCts.Dispose(); } catch { } }
                        _cmdCts = new CancellationTokenSource();
                        ct = _cmdCts.Token;
                    }
                }

                if (pauseWait != null)
                {
                    try { await WaitPauseGateAsync(pauseWait, pauseCt); } catch { }
                    continue;
                }

                EmitLog("[cmd] (" + cmd.Mode + ") " + cmd.Line);
                string cmdVerb = ExtractCommandVerb(cmd.Line);
                string effMode = string.IsNullOrEmpty(cmd.Mode) ? CurrentMode : cmd.Mode;
                bool isDriveOrBg =
                    string.Equals(effMode, "drive", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(effMode, "background", StringComparison.OrdinalIgnoreCase);
                bool isDriveInput = isDriveOrBg && IsDriveInputVerb(cmdVerb);
                if (isDriveInput)
                {
                    System.Threading.Interlocked.Exchange(ref _lastDriveInputTicks, Stopwatch.GetTimestamp());
                }
                ExecOutcome outcome = await ExecuteQueuedCommandAsync(cmd, ct);
                if (isDriveInput)
                {
                    System.Threading.Interlocked.Exchange(ref _lastDriveInputTicks, Stopwatch.GetTimestamp());
                }

                bool stillValid;
                lock (_cmdLock)
                {
                    stillValid = (gen == _cmdGeneration) && (_inFlightCmd == cmd);
                    if (stillValid) _inFlightCmd = null;
                }

                if (!stillValid) continue;

                // Push the switched monitor's fresh frame and UIA state BEFORE acking
                // computer.command.results so Turn 2 immediately sees the new display with zero race.
                if (cmdVerb == "switch_display" && outcome.Ok && IsConnected)
                {
                    try
                    {
                        _switchOverrideBaseDisplayId = CaptureDisplayId;
                        _switchOverrideActive = true;
                        await SendFrameOnceAsync(true);
                        await SendClientStateAsync(null, true);
                    }
                    catch { }
                }

                var r = new Dictionary<string, object>
                {
                    { "cmd_id", cmd.CmdId },
                    { "ok", outcome.Ok },
                    { "at", Math.Round(_clock.Elapsed.TotalSeconds, 6) },
                    { "observed", new Dictionary<string, object> { { "via", outcome.Via ?? "noop" } } }
                };
                if (!outcome.Ok && !string.IsNullOrEmpty(outcome.Error))
                {
                    r["error"] = outcome.Error;
                }

                if (!string.IsNullOrEmpty(outcome.LocalNote))
                {
                    EmitLog("[cmd " + cmd.CmdId + "] " + outcome.LocalNote);
                }

                try
                {
                    await SendEventAsync("computer.command.results", new Dictionary<string, object>
                    {
                        { "results", new[] { r } }
                    });
                }
                catch { }

                var doneEv = CommandCompleted;
                if (doneEv != null)
                {
                    doneEv(new CommandDoneEvent
                    {
                        CmdId = cmd.CmdId,
                        Line = cmd.Line,
                        Ok = outcome.Ok,
                        Via = outcome.Via ?? "noop",
                        Error = outcome.Error,
                        LocalNote = outcome.LocalNote
                    });
                }

                string effVia = outcome.Via ?? "noop";
                bool isImmediateFrameVerb =
                    cmdVerb == "open" || cmdVerb == "paste" ||
                    cmdVerb == "click" || cmdVerb == "double" ||
                    cmdVerb == "type" || cmdVerb == "press" ||
                    cmdVerb == "drag" || cmdVerb == "scroll";
                bool isDryRun = string.Equals(effVia, "dry-run", StringComparison.OrdinalIgnoreCase);
                bool isMutatingAction =
                    outcome.Ok &&
                    !isDryRun &&
                    (isImmediateFrameVerb ||
                     (!string.Equals(effVia, "noop", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(effVia, "none", StringComparison.OrdinalIgnoreCase)));

                if (cmdVerb != "switch_display" && isDriveOrBg && isMutatingAction && IsConnected)
                {
                    bool hasMoreQueued;
                    lock (_cmdLock)
                    {
                        hasMoreQueued = _cmdQueue.Count > 0;
                    }
                    // When more commands are already queued in this batch, execute them immediately
                    // instead of stalling 90ms + UIA harvest between every single keystroke!
                    if (!hasMoreQueued)
                    {
                        try
                        {
                            CancellationToken loopCt = _cts != null ? _cts.Token : CancellationToken.None;
                            await Task.Delay(90, loopCt);
                            bool stillReady;
                            lock (_cmdLock)
                            {
                                stillReady = (gen == _cmdGeneration) && (_cmdQueue.Count == 0);
                            }
                            if (stillReady && !loopCt.IsCancellationRequested && IsConnected)
                            {
                                await SendFrameOnceAsync(true);
                                await SendClientStateAsync(null, true);
                            }
                        }
                        catch { }
                    }
                }
            }

            lock (_cmdLock)
            {
                _inFlightCmd = null;
                _cmdPumping = false;
            }
        }

        private static string ExtractCommandVerb(string line)
        {
            string trimmed = (line ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed)) return "";
            int idx = trimmed.IndexOf(' ');
            string verb = idx < 0 ? trimmed : trimmed.Substring(0, idx);
            return verb.Trim().ToLowerInvariant();
        }

        private async Task<ExecOutcome> ExecuteQueuedCommandAsync(QueuedCommand cmd, CancellationToken ct)
        {
            // 1. Non-blocking wait so NACK / Esc / Stop cancels immediately.
            int waitMs;
            if (InputExecutor.TryExtractWaitMs(cmd.Line, out waitMs))
            {
                try
                {
                    await Task.Delay(waitMs, ct);
                    return new ExecOutcome { Ok = true, Via = "noop" };
                }
                catch (OperationCanceledException)
                {
                    return new ExecOutcome { Ok = false, Error = "cancelled", Via = "none" };
                }
            }

            // 2. Client-side FrameHistory staleness check for coordinate commands.
            Point targetPt;
            if (cmd.FrameSeq > 0 && InputExecutor.TryExtractTargetPoint(cmd.Line, out targetPt))
            {
                if (_capturer.IsStale(cmd.FrameSeq, targetPt, _clock.Elapsed.TotalSeconds))
                {
                    return new ExecOutcome { Ok = false, Error = "stale_target", Via = "none" };
                }
            }

            // 3. Resolve named element table if command targets #N.
            ElementTableSnapshot elemTable = null;
            if (!string.IsNullOrEmpty(cmd.ElementTableId))
            {
                elemTable = _executor.LookupElementTable(cmd.ElementTableId);
                if (elemTable == null)
                {
                    return new ExecOutcome { Ok = false, Error = "stale_target", Via = "none", Detail = "unknown element table " + cmd.ElementTableId };
                }
            }

            // 4. Execute off the WebSocket receive thread.
            return await Task.Run(() => _executor.Execute(cmd.Line, cmd.Mode, cmd.FrameSeq, DriveConsent, elemTable, cmd.Verb, cmd.Args));
        }

        private void HandleInkDraw(Dictionary<string, object> data)
        {
            string shape = data.ContainsKey("shape") ? Convert.ToString(data["shape"]) : "";
            var p = data.ContainsKey("params") ? data["params"] as Dictionary<string, object> : null;
            int ttl = data.ContainsKey("ttl_ms") && data["ttl_ms"] != null ? Convert.ToInt32(data["ttl_ms"], CultureInfo.InvariantCulture) : 1200;
            DateTime? exp = ttl > 0 ? (DateTime?)DateTime.UtcNow.AddMilliseconds(ttl) : null;

            if (shape == "clear")
            {
                _overlay.ClearMarks();
                return;
            }
            if (p == null) return;

            List<Rectangle> clipRects = null;
            if (IsPrivateMode)
            {
                var latest = _capturer.GetFrame(0);
                if (latest != null && latest.Windows != null && latest.Windows.Count > 0)
                {
                    clipRects = new List<Rectangle>(latest.Windows);
                }
            }

            if (shape == "rect" && p.ContainsKey("x") && p.ContainsKey("y") && p.ContainsKey("w") && p.ContainsKey("h"))
            {
                Rectangle r = _capturer.FrameRectToScreen(0, Convert.ToDouble(p["x"], CultureInfo.InvariantCulture), Convert.ToDouble(p["y"], CultureInfo.InvariantCulture), Convert.ToDouble(p["w"], CultureInfo.InvariantCulture), Convert.ToDouble(p["h"], CultureInfo.InvariantCulture));
                _overlay.AddMark(new ScreenMark
                {
                    Kind = MarkKind.Inspect,
                    Rect = r,
                    Color = FreefallTheme.Canopy,
                    ExpiresAt = exp,
                    ClipRects = clipRects
                });
            }
            else if (shape == "circle" && p.ContainsKey("x") && p.ContainsKey("y") && p.ContainsKey("r"))
            {
                Point c = _capturer.FrameToScreen(0, Convert.ToDouble(p["x"], CultureInfo.InvariantCulture), Convert.ToDouble(p["y"], CultureInfo.InvariantCulture));
                int rad = Math.Max(10, (int)Math.Round(Convert.ToDouble(p["r"], CultureInfo.InvariantCulture) * _capturer.FrameScaleX(0)));
                _overlay.AddMark(new ScreenMark
                {
                    Kind = MarkKind.Circle,
                    P1 = c,
                    Radius = rad,
                    Color = FreefallTheme.Canopy,
                    ExpiresAt = exp,
                    ClipRects = clipRects
                });
            }
            else if (shape == "arrow" && p.ContainsKey("x1") && p.ContainsKey("y1") && p.ContainsKey("x2") && p.ContainsKey("y2"))
            {
                Point p1 = _capturer.FrameToScreen(0, Convert.ToDouble(p["x1"], CultureInfo.InvariantCulture), Convert.ToDouble(p["y1"], CultureInfo.InvariantCulture));
                Point p2 = _capturer.FrameToScreen(0, Convert.ToDouble(p["x2"], CultureInfo.InvariantCulture), Convert.ToDouble(p["y2"], CultureInfo.InvariantCulture));
                _overlay.AddMark(new ScreenMark
                {
                    Kind = MarkKind.Arrow,
                    P1 = p1,
                    P2 = p2,
                    Color = FreefallTheme.Canopy,
                    ExpiresAt = exp,
                    ClipRects = clipRects
                });
            }
            else if (shape == "text" && p.ContainsKey("x") && p.ContainsKey("y") && p.ContainsKey("text"))
            {
                Point pt = _capturer.FrameToScreen(0, Convert.ToDouble(p["x"], CultureInfo.InvariantCulture), Convert.ToDouble(p["y"], CultureInfo.InvariantCulture));
                _overlay.AddMark(new ScreenMark
                {
                    Kind = MarkKind.Text,
                    P1 = pt,
                    Label = Convert.ToString(p["text"]),
                    Color = FreefallTheme.Canopy,
                    ExpiresAt = exp,
                    ClipRects = clipRects
                });
            }
        }

        public static byte[] PackMedia(byte kind, double ts, uint seq, byte[] payload, int offset, int length)
        {
            byte[] outBuf = new byte[13 + length];
            outBuf[0] = kind;
            byte[] tsBytes = BitConverter.GetBytes(ts);
            if (BitConverter.IsLittleEndian) Array.Reverse(tsBytes);
            Buffer.BlockCopy(tsBytes, 0, outBuf, 1, 8);
            byte[] seqBytes = BitConverter.GetBytes(seq);
            if (BitConverter.IsLittleEndian) Array.Reverse(seqBytes);
            Buffer.BlockCopy(seqBytes, 0, outBuf, 9, 4);
            Buffer.BlockCopy(payload, offset, outBuf, 13, length);
            return outBuf;
        }

        private static string ReadString(Dictionary<string, object> d, string key)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null) return Convert.ToString(v, CultureInfo.InvariantCulture);
            return null;
        }

        private static bool ReadBool(Dictionary<string, object> d, string key, bool fallback)
        {
            object v;
            if (d.TryGetValue(key, out v) && v is bool) return (bool)v;
            return fallback;
        }

        private static double? ReadNullableDouble(Dictionary<string, object> d, string key)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { }
            }
            return null;
        }

        private static int? ReadNullableInt(Dictionary<string, object> d, string key)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { }
            }
            return null;
        }

        private void EmitLog(string line)
        {
            var ev = LogLine;
            if (ev != null) ev(BrainHost.RedactSecrets(line));
        }

        public void Dispose()
        {
            try { DisconnectAsync().Wait(1000); } catch { }
            _sendLock.Dispose();
            _frameLock.Dispose();
        }
    }
}
