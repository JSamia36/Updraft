using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace FreefallWindows
{
    public sealed class UiElementRef
    {
        public int Id;
        public AutomationElement AutomationElement;
        public string ControlType = "";
        public string Name = "";
        public Rectangle GlobalRect;
        public Point ScreenCenterPx;
        public Point FrameCenterPx;
        public int SnapshotSeq;
        public int ProcessId;
    }

    public sealed class CapturedFrame
    {
        public uint Seq;
        public double Timestamp;
        public byte[] JpegBytes;
        public int Width;
        public int Height;
        public DisplayInfo Display;
        public Rectangle SourceRect;
        public bool Changed;
        public int[] ChangedRect; // [x, y, w, h] in frame pixels; empty = unchanged heartbeat
        public double[] Region;   // [x, y, w, h] screen coords when cropped (Private mode); null for full display
        public List<Rectangle> Windows = new List<Rectangle>();
        public int? WindowCount;
    }

    public sealed class ScreenCapturer : IDisposable
    {
        private const int HighDetailMaxEdge = 1600;
        private const long HighDetailJpegQuality = 82L;
        private const int FastMaxEdge = 1280;
        private const long FastJpegQuality = 74L;
        private const int CombinedHighDetailMaxEdge = 2400;
        private const long CombinedHighDetailJpegQuality = 84L;
        private const int CombinedFastMaxEdge = 1920;
        private const long CombinedFastJpegQuality = 76L;
        private const int NativeSnipMaxEdge = 2048;
        private const long NativeSnipJpegQuality = 92L;
        private const int ThumbW = 48;
        private const int ThumbH = 27;
        private const double ChangeThreshold = 1.6;
        private const int CellDiffThreshold = 10;
        private const double HeartbeatSec = 2.0;
        private const int PrivateCropPad = 8;

        private sealed class FrameHistoryEntry
        {
            public uint Seq;
            public double Timestamp;
            public int[] ChangedRect;
        }

        private sealed class PrivateWindowTarget
        {
            public AppWindowInfo Window;
            public Rectangle Clipped;
            public int ZIndex;
        }

        private readonly object _lock = new object();
        private readonly object _bufLock = new object();
        private readonly Dictionary<uint, CapturedFrame> _history = new Dictionary<uint, CapturedFrame>();
        private readonly Queue<uint> _order = new Queue<uint>();
        private readonly List<FrameHistoryEntry> _staleHistory = new List<FrameHistoryEntry>(64);
        private readonly ImageCodecInfo _jpegCodec;
        private Func<List<ScreenMark>> _userInkProvider;
        private Bitmap _rawBmp;
        private Bitmap _privateMaskedBmp;
        private Bitmap _printWinBmp;
        private Bitmap _thumbBmp;
        private Bitmap _scaledBmp;
        private byte[] _thumbRowBuf;
        private byte[] _printRowBuf;
        private byte[] _lastThumb;
        private Size _lastSourceSize = Size.Empty;
        private Size _lastTargetSize = Size.Empty;
        private int _lastDisplayId = -1;
        private int _lastWindowCount = -1;
        private double _lastSentTime = -10.0;
        private uint _seq = 0;
        private CapturedFrame _latest;
        private CapturedFrame _pendingSnipFrame;

        private readonly object _pinLock = new object();
        private bool _hasPinnedDisplay;
        private int _pinnedDisplayId;
        private long _pinnedUntilTimestamp;

        private readonly object _uiaLock = new object();
        private Dictionary<int, UiElementRef> _uiaElements = new Dictionary<int, UiElementRef>();
        private List<string> _lastHarvestedLines = new List<string>();
        private int _uiaSnapshotSeq = 0;

        public int LastUiSnapshotSeq
        {
            get
            {
                lock (_uiaLock)
                {
                    return _uiaSnapshotSeq;
                }
            }
        }

        private static readonly int OwnPid = Process.GetCurrentProcess().Id;

        private static readonly Regex ExplicitDisplayNumRegex =
            new Regex(@"\b(?:monitor|display|screen)\s+(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] CodeKeywords = new[]
        {
            "code", "coding", "function", "functions", "class", "classes", "method", "methods",
            "python", "typescript", "javascript", "c#", "rust", "bug", "bugs", "error", "errors",
            "exception", "traceback", "script", "scripts", "terminal", "console", "ide",
            "vs code", "vscode", "antigravity", "cursor", "compiler", "syntax",
            "variable", "variables", "loop", "loops", "line "
        };

        private static readonly string[] CodeEditorApps = new[]
        {
            "Code", "Antigravity", "Cursor", "devenv", "pycharm64", "rider64", "idea64",
            "WindowsTerminal", "notepad++", "sublime_text", "Code - Insiders", "windsurf",
            "zed", "webstorm64", "clion64", "goland64"
        };

        private static readonly string[] TerminalApps = new[]
        {
            "WindowsTerminal", "powershell", "pwsh", "cmd"
        };

        private static readonly string[] ExcelKeywords = new[]
        {
            "excel", "spreadsheet", "spreadsheets", "sheet", "sheets", "worksheet", "worksheets",
            "workbook", "formula", "formulas", "cell", "cells", "column", "columns", "row", "rows",
            "chart", "pivot"
        };

        private static readonly string[] WordKeywords = new[]
        {
            "word", "document", "documents"
        };

        private static readonly string[] PowerPointKeywords = new[]
        {
            "powerpoint", "slide", "slides"
        };

        private static readonly string[] CreativeKeywords = new[]
        {
            "davinci", "resolve", "timeline", "playhead", "clip", "clips",
            "premiere", "capcut", "blender", "photoshop"
        };

        private static readonly string[] CreativeApps = new[]
        {
            "Resolve", "Adobe Premiere Pro", "CapCut", "blender", "Photoshop", "AfterFX", "clipchamp"
        };

        private static readonly string[] BrowserKeywords = new[]
        {
            "chrome", "edge", "firefox", "browser", "website", "websites", "webpage", "webpages", "tab", "tabs"
        };

        private static readonly string[] BrowserApps = new[]
        {
            "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc"
        };

        // Mode-adaptive quality: Guide = true (1600px / q82), Drive/Background/Dry-run/Live = false (1280px / q74)
        public bool HighDetailMode = true;

        // Smart multi-monitor capture state
        public int LastCapturedDisplayId { get { return _lastDisplayId; } }
        public int LastExternalDisplayId;
        public bool PreferExternalDisplay = true;
        public int ActiveCapturedDisplayId { get; private set; }

        // Private single-app capture state
        public string CaptureMode = "screen"; // "screen" | "app"
        public string PrivateApp = "";
        public int BoundTargetPid { get; private set; }
        public long BoundProcessStartTicks { get; private set; }
        public string BoundTargetName { get; private set; }
        public string PrivateUnavailableReason { get; private set; }
        public bool LastPrivateUsedDirectWindowCapture { get; private set; }

        public bool IsPrivateMode
        {
            get { return string.Equals(CaptureMode, "app", StringComparison.OrdinalIgnoreCase); }
        }

        public ScreenCapturer(Func<List<ScreenMark>> userInkProvider = null)
        {
            _jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            _userInkProvider = userInkProvider;
        }

        public void SetUserInkProvider(Func<List<ScreenMark>> provider)
        {
            _userInkProvider = provider;
        }

        public bool HasPendingSnipFrame
        {
            get
            {
                lock (_lock)
                {
                    return _pendingSnipFrame != null;
                }
            }
        }

        public void SetOneShotSnipFrame(CapturedFrame snipFrame)
        {
            lock (_lock)
            {
                _pendingSnipFrame = snipFrame;
            }
        }

        public void ClearOneShotSnipFrame()
        {
            lock (_lock)
            {
                _pendingSnipFrame = null;
            }
        }

        /// <summary>
        /// Captures globalRect at true 1:1 native pixel resolution (no downscaling up to 2048px,
        /// JPEG quality 92) so tiny math formulas, code, and error text stay razor sharp.
        /// </summary>
        public CapturedFrame CaptureRegionNative(Rectangle globalRect)
        {
            if (globalRect.Width < 4 || globalRect.Height < 4) return null;

            Rectangle vScreen = Win32.VirtualScreenBounds();
            Rectangle clamped = Rectangle.Intersect(globalRect, vScreen);
            if (clamped.Width < 4 || clamped.Height < 4) return null;

            var displays = Win32.ListDisplays();
            DisplayInfo display = PickDisplayForRect(clamped, displays);

            int targetW = clamped.Width;
            int targetH = clamped.Height;
            int longest = Math.Max(targetW, targetH);
            if (longest > NativeSnipMaxEdge)
            {
                double ratio = (double)NativeSnipMaxEdge / longest;
                targetW = Math.Max(1, (int)Math.Round(targetW * ratio));
                targetH = Math.Max(1, (int)Math.Round(targetH * ratio));
            }

            byte[] jpeg;
            using (var raw = new Bitmap(clamped.Width, clamped.Height, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(raw))
                {
                    g.CopyFromScreen(clamped.X, clamped.Y, 0, 0, clamped.Size, CopyPixelOperation.SourceCopy);
                    CompositeUserInk(g, clamped.X, clamped.Y);
                }

                if (targetW == raw.Width && targetH == raw.Height)
                {
                    jpeg = EncodeJpeg(raw, NativeSnipJpegQuality);
                }
                else
                {
                    using (var scaled = new Bitmap(targetW, targetH, PixelFormat.Format24bppRgb))
                    {
                        using (var sg = Graphics.FromImage(scaled))
                        {
                            sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            sg.DrawImage(raw, 0, 0, targetW, targetH);
                        }
                        jpeg = EncodeJpeg(scaled, NativeSnipJpegQuality);
                    }
                }
            }

            lock (_lock)
            {
                _seq++;
                var frame = new CapturedFrame
                {
                    Seq = _seq,
                    Timestamp = 0.0,
                    JpegBytes = jpeg,
                    Width = targetW,
                    Height = targetH,
                    Display = display,
                    SourceRect = clamped,
                    Changed = true,
                    ChangedRect = new int[] { 0, 0, targetW, targetH },
                    Region = new double[] { clamped.X, clamped.Y, clamped.Width, clamped.Height },
                    Windows = new List<Rectangle>(),
                    WindowCount = null
                };
                _history[frame.Seq] = frame;
                _order.Enqueue(frame.Seq);
                while (_order.Count > 24)
                {
                    uint old = _order.Dequeue();
                    _history.Remove(old);
                }
                return frame;
            }
        }

        public void ConfigureCapture(string captureMode, string privateApp)
        {
            lock (_lock)
            {
                string normMode = string.Equals(captureMode, "app", StringComparison.OrdinalIgnoreCase) ? "app" : "screen";
                string normApp = (privateApp ?? "").Trim();
                bool changed = !string.Equals(CaptureMode, normMode, StringComparison.OrdinalIgnoreCase) ||
                               !string.Equals(PrivateApp, normApp, StringComparison.OrdinalIgnoreCase);
                CaptureMode = normMode;
                PrivateApp = normApp;
                if (changed)
                {
                    ResetTargetBindingLocked();
                    _lastThumb = null;
                    _lastSourceSize = Size.Empty;
                    _lastTargetSize = Size.Empty;
                    _lastWindowCount = -1;
                }
            }
        }

        public void ResetTargetBinding()
        {
            lock (_lock)
            {
                ResetTargetBindingLocked();
            }
        }

        private void ResetTargetBindingLocked()
        {
            BoundTargetPid = 0;
            BoundProcessStartTicks = 0;
            BoundTargetName = null;
            PrivateUnavailableReason = null;
            LastPrivateUsedDirectWindowCapture = false;
        }

        /// <summary>
        /// Temporarily pins Auto display selection (PickDisplay(0)) to displayId (-1 for All Monitors
        /// combined, or 1..N for a specific monitor) for the next `seconds`.
        /// </summary>
        public void PinDisplayForNextFrames(int displayId, double seconds)
        {
            lock (_pinLock)
            {
                if ((displayId != -1 && displayId <= 0) || seconds <= 0.0)
                {
                    _hasPinnedDisplay = false;
                    _pinnedDisplayId = 0;
                    _pinnedUntilTimestamp = 0;
                    return;
                }
                double clampedSec = Math.Min(60.0, seconds);
                _hasPinnedDisplay = true;
                _pinnedDisplayId = displayId;
                _pinnedUntilTimestamp = Stopwatch.GetTimestamp() + (long)(clampedSec * Stopwatch.Frequency);
            }
        }

        public bool TryGetActivePinnedDisplayId(out int displayId)
        {
            lock (_pinLock)
            {
                if (!_hasPinnedDisplay)
                {
                    displayId = 0;
                    return false;
                }
                if (Stopwatch.GetTimestamp() <= _pinnedUntilTimestamp)
                {
                    displayId = _pinnedDisplayId;
                    return true;
                }
                _hasPinnedDisplay = false;
                _pinnedDisplayId = 0;
                _pinnedUntilTimestamp = 0;
                displayId = 0;
                return false;
            }
        }

        private static DisplayInfo CreateCombinedDisplayInfo()
        {
            Rectangle v = Win32.VirtualScreenBounds();
            return new DisplayInfo
            {
                Id = 0,
                X = v.Left,
                Y = v.Top,
                Width = Math.Max(1, v.Width),
                Height = Math.Max(1, v.Height),
                Scale = 1.0,
                IsMain = true,
                DeviceName = "ALL"
            };
        }

        private static DisplayInfo ResolveDisplayByIdOrOrdinal(List<DisplayInfo> displays, int displayId)
        {
            if (displays == null || displays.Count == 0 || displayId <= 0) return null;
            for (int i = 0; i < displays.Count; i++)
            {
                if (displays[i].Id == displayId) return displays[i];
            }
            if (displayId >= 1 && displayId <= displays.Count)
            {
                return displays[displayId - 1];
            }
            return null;
        }

        public DisplayInfo PickDisplay(int preferredDisplayId)
        {
            if (preferredDisplayId == -1)
            {
                return CreateCombinedDisplayInfo();
            }
            var displays = Win32.ListDisplays();
            if (displays.Count == 0)
            {
                return new DisplayInfo { Id = 1, X = 0, Y = 0, Width = 1920, Height = 1080, Scale = 1.0, IsMain = true };
            }
            if (preferredDisplayId > 0)
            {
                var exact = ResolveDisplayByIdOrOrdinal(displays, preferredDisplayId);
                if (exact != null) return exact;
            }
            int pinnedId;
            if (TryGetActivePinnedDisplayId(out pinnedId))
            {
                if (pinnedId == -1)
                {
                    return CreateCombinedDisplayInfo();
                }
                if (pinnedId > 0)
                {
                    var pinned = ResolveDisplayByIdOrOrdinal(displays, pinnedId);
                    if (pinned != null) return pinned;
                }
            }
            Point cursor = Win32.CursorPosition();
            if (PreferExternalDisplay && LastExternalDisplayId > 0)
            {
                int ptPid = Win32.WindowProcessIdAtPoint(cursor);
                if (ptPid == OwnPid)
                {
                    var ext = displays.FirstOrDefault(d => d.Id == LastExternalDisplayId);
                    if (ext != null) return ext;
                }
            }
            foreach (var d in displays)
            {
                if (cursor.X >= d.X && cursor.X < d.X + d.Width && cursor.Y >= d.Y && cursor.Y < d.Y + d.Height)
                {
                    return d;
                }
            }
            return displays[0];
        }

        public int SuggestDisplayForPrompt(string promptText, Point? cursorAtTrigger, out string reason)
        {
            var displays = Win32.ListDisplaysWithApps();
            if (displays.Count <= 1)
            {
                reason = "single monitor";
                return displays.Count == 1 ? displays[0].Id : 1;
            }

            string lower = (promptText ?? "").Trim().ToLowerInvariant();

            if (!string.IsNullOrEmpty(lower))
            {
                // 1. Explicit all/both monitors requests
                if (ContainsPhrase(lower, "both monitors") ||
                    ContainsPhrase(lower, "both screens") ||
                    ContainsPhrase(lower, "all monitors") ||
                    ContainsPhrase(lower, "all screens") ||
                    ContainsPhrase(lower, "both displays") ||
                    ContainsPhrase(lower, "all displays"))
                {
                    reason = "both monitors requested";
                    return -1;
                }

                // 2. Explicit left / right monitor requests
                if (ContainsPhrase(lower, "left monitor") ||
                    ContainsPhrase(lower, "left screen") ||
                    ContainsPhrase(lower, "left display"))
                {
                    DisplayAppSummary leftMon = displays[0];
                    for (int i = 1; i < displays.Count; i++)
                    {
                        if (displays[i].X < leftMon.X) leftMon = displays[i];
                    }
                    reason = "left monitor requested";
                    return leftMon.Id;
                }

                if (ContainsPhrase(lower, "right monitor") ||
                    ContainsPhrase(lower, "right screen") ||
                    ContainsPhrase(lower, "right display"))
                {
                    DisplayAppSummary rightMon = displays[0];
                    for (int i = 1; i < displays.Count; i++)
                    {
                        if (displays[i].X > rightMon.X) rightMon = displays[i];
                    }
                    reason = "right monitor requested";
                    return rightMon.Id;
                }

                // 3. Explicit numbered monitor/display/screen (exact ID first, then 1-based ordinal)
                Match numMatch = ExplicitDisplayNumRegex.Match(lower);
                if (numMatch.Success)
                {
                    int reqId;
                    if (int.TryParse(numMatch.Groups[1].Value, out reqId))
                    {
                        for (int i = 0; i < displays.Count; i++)
                        {
                            if (displays[i].Id == reqId)
                            {
                                reason = "Monitor " + reqId + " requested";
                                return displays[i].Id;
                            }
                        }
                        if (reqId >= 1 && reqId <= displays.Count)
                        {
                            int ordId = displays[reqId - 1].Id;
                            reason = "Monitor " + ordId + " requested";
                            return ordId;
                        }
                    }
                }

                // 4. Explicit other/second monitor
                if (ContainsPhrase(lower, "other monitor") ||
                    ContainsPhrase(lower, "other screen") ||
                    ContainsPhrase(lower, "other display") ||
                    ContainsPhrase(lower, "second monitor") ||
                    ContainsPhrase(lower, "second screen"))
                {
                    int currentId = ActiveCapturedDisplayId;
                    if (currentId <= 0)
                    {
                        DisplayInfo cur = PickDisplay(0);
                        currentId = cur != null ? cur.Id : 0;
                    }
                    for (int i = 0; i < displays.Count; i++)
                    {
                        if (displays[i].Id != currentId)
                        {
                            reason = "other monitor requested";
                            return displays[i].Id;
                        }
                    }
                }

                // 5. Smart App/Topic matching
                if (MatchesAnyKeyword(lower, CodeKeywords))
                {
                    // Check explicitly named editor/terminal first if unambiguous
                    int specificId;
                    string specificReason;
                    if (TryMatchSpecificCodeApp(lower, displays, out specificId, out specificReason))
                    {
                        reason = specificReason;
                        return specificId;
                    }
                    List<DisplayAppSummary> codeDisplays = FindDisplaysWithApps(displays, CodeEditorApps);
                    if (codeDisplays.Count == 1)
                    {
                        reason = "code editor on Monitor " + codeDisplays[0].Id;
                        return codeDisplays[0].Id;
                    }
                    if (codeDisplays.Count > 1)
                    {
                        int preferredCode = PickPreferredFromMatchingDisplays(codeDisplays, cursorAtTrigger);
                        if (preferredCode > 0)
                        {
                            reason = "active code editor on Monitor " + preferredCode;
                            return preferredCode;
                        }
                        reason = "code editors on multiple monitors";
                        return -1;
                    }
                }

                if (MatchesAnyKeyword(lower, ExcelKeywords))
                {
                    List<DisplayAppSummary> excelDisplays = FindDisplaysWithApps(displays, new[] { "EXCEL" });
                    if (excelDisplays.Count == 1)
                    {
                        reason = "Excel on Monitor " + excelDisplays[0].Id;
                        return excelDisplays[0].Id;
                    }
                    if (excelDisplays.Count > 1)
                    {
                        int preferredExcel = PickPreferredFromMatchingDisplays(excelDisplays, cursorAtTrigger);
                        if (preferredExcel > 0)
                        {
                            reason = "active Excel on Monitor " + preferredExcel;
                            return preferredExcel;
                        }
                        reason = "Excel on multiple monitors";
                        return -1;
                    }
                }

                if (MatchesAnyKeyword(lower, WordKeywords))
                {
                    List<DisplayAppSummary> wordDisplays = FindDisplaysWithApps(displays, new[] { "WINWORD" });
                    if (wordDisplays.Count == 1)
                    {
                        reason = "Word on Monitor " + wordDisplays[0].Id;
                        return wordDisplays[0].Id;
                    }
                    if (wordDisplays.Count > 1)
                    {
                        int preferredWord = PickPreferredFromMatchingDisplays(wordDisplays, cursorAtTrigger);
                        if (preferredWord > 0)
                        {
                            reason = "active Word on Monitor " + preferredWord;
                            return preferredWord;
                        }
                        reason = "Word on multiple monitors";
                        return -1;
                    }
                }

                if (MatchesAnyKeyword(lower, PowerPointKeywords))
                {
                    List<DisplayAppSummary> pptDisplays = FindDisplaysWithApps(displays, new[] { "POWERPNT" });
                    if (pptDisplays.Count == 1)
                    {
                        reason = "PowerPoint on Monitor " + pptDisplays[0].Id;
                        return pptDisplays[0].Id;
                    }
                    if (pptDisplays.Count > 1)
                    {
                        int preferredPpt = PickPreferredFromMatchingDisplays(pptDisplays, cursorAtTrigger);
                        if (preferredPpt > 0)
                        {
                            reason = "active PowerPoint on Monitor " + preferredPpt;
                            return preferredPpt;
                        }
                        reason = "PowerPoint on multiple monitors";
                        return -1;
                    }
                }

                if (MatchesAnyKeyword(lower, CreativeKeywords))
                {
                    int specificId;
                    string specificReason;
                    if (TryMatchSpecificCreativeApp(lower, displays, out specificId, out specificReason))
                    {
                        reason = specificReason;
                        return specificId;
                    }
                    List<DisplayAppSummary> creativeDisplays = FindDisplaysWithApps(displays, CreativeApps);
                    if (creativeDisplays.Count == 1)
                    {
                        reason = "creative app on Monitor " + creativeDisplays[0].Id;
                        return creativeDisplays[0].Id;
                    }
                    if (creativeDisplays.Count > 1)
                    {
                        int preferredCreative = PickPreferredFromMatchingDisplays(creativeDisplays, cursorAtTrigger);
                        if (preferredCreative > 0)
                        {
                            reason = "active creative app on Monitor " + preferredCreative;
                            return preferredCreative;
                        }
                        reason = "creative apps on multiple monitors";
                        return -1;
                    }
                }

                if (MatchesAnyKeyword(lower, BrowserKeywords))
                {
                    int specificId;
                    string specificReason;
                    if (TryMatchSpecificBrowserApp(lower, displays, out specificId, out specificReason))
                    {
                        reason = specificReason;
                        return specificId;
                    }
                    List<DisplayAppSummary> browserDisplays = FindDisplaysWithApps(displays, BrowserApps);
                    if (browserDisplays.Count == 1)
                    {
                        reason = "browser on Monitor " + browserDisplays[0].Id;
                        return browserDisplays[0].Id;
                    }
                    if (browserDisplays.Count > 1)
                    {
                        int preferredBrowser = PickPreferredFromMatchingDisplays(browserDisplays, cursorAtTrigger);
                        if (preferredBrowser > 0)
                        {
                            reason = "active browser on Monitor " + preferredBrowser;
                            return preferredBrowser;
                        }
                        reason = "browser on multiple monitors";
                        return -1;
                    }
                }
            }

            // 6. Cursor fallback when over an external app
            if (cursorAtTrigger.HasValue)
            {
                Point pt = cursorAtTrigger.Value;
                if (Win32.WindowProcessIdAtPoint(pt) != OwnPid)
                {
                    for (int i = 0; i < displays.Count; i++)
                    {
                        var d = displays[i];
                        if (pt.X >= d.X && pt.X < d.X + d.Width && pt.Y >= d.Y && pt.Y < d.Y + d.Height)
                        {
                            reason = "cursor on Monitor " + d.Id;
                            return d.Id;
                        }
                    }
                }
            }

            int activePinnedId;
            if (TryGetActivePinnedDisplayId(out activePinnedId) && activePinnedId > 0)
            {
                for (int i = 0; i < displays.Count; i++)
                {
                    if (displays[i].Id == activePinnedId)
                    {
                        reason = "recent active display Monitor " + activePinnedId;
                        return activePinnedId;
                    }
                }
            }

            if (LastExternalDisplayId > 0)
            {
                for (int i = 0; i < displays.Count; i++)
                {
                    if (displays[i].Id == LastExternalDisplayId)
                    {
                        reason = "last external app on Monitor " + LastExternalDisplayId;
                        return LastExternalDisplayId;
                    }
                }
            }

            reason = "auto";
            return 0;
        }

        private int PickPreferredFromMatchingDisplays(List<DisplayAppSummary> matches, Point? cursorAtTrigger)
        {
            if (matches == null || matches.Count == 0) return 0;
            // 1. Prefer the matching monitor currently under the user's cursor (if over an external app).
            if (cursorAtTrigger.HasValue)
            {
                Point pt = cursorAtTrigger.Value;
                if (Win32.WindowProcessIdAtPoint(pt) != OwnPid)
                {
                    for (int i = 0; i < matches.Count; i++)
                    {
                        var d = matches[i];
                        if (pt.X >= d.X && pt.X < d.X + d.Width && pt.Y >= d.Y && pt.Y < d.Y + d.Height)
                        {
                            return d.Id;
                        }
                    }
                }
            }
            // 2. Prefer the matching monitor where the user's last focused external app lives
            //    (e.g. VS Code on Monitor 6 while Antigravity sits open on Monitor 5 -> crisp single-monitor 1600x900!).
            if (LastExternalDisplayId > 0)
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    if (matches[i].Id == LastExternalDisplayId) return LastExternalDisplayId;
                }
            }
            // 3. Prefer the currently active captured monitor if it's one of the matches.
            if (ActiveCapturedDisplayId > 0)
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    if (matches[i].Id == ActiveCapturedDisplayId) return ActiveCapturedDisplayId;
                }
            }
            return 0;
        }

        private static bool TryMatchSpecificCodeApp(string lower, List<DisplayAppSummary> displays, out int displayId, out string reason)
        {
            displayId = 0;
            reason = null;
            if (ContainsKeyword(lower, "vs code") || ContainsKeyword(lower, "vscode"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "Code", "Code - Insiders" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "VS Code on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "antigravity"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "Antigravity" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "Antigravity on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "cursor"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "Cursor" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "Cursor on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "terminal") || ContainsKeyword(lower, "console"))
            {
                var m = FindDisplaysWithApps(displays, TerminalApps);
                if (m.Count == 1) { displayId = m[0].Id; reason = "terminal on Monitor " + m[0].Id; return true; }
            }
            return false;
        }

        private static bool TryMatchSpecificCreativeApp(string lower, List<DisplayAppSummary> displays, out int displayId, out string reason)
        {
            displayId = 0;
            reason = null;
            if (ContainsKeyword(lower, "davinci") || ContainsKeyword(lower, "resolve"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "Resolve" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "DaVinci Resolve on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "premiere"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "Adobe Premiere Pro" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "Premiere on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "capcut"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "CapCut" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "CapCut on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "blender"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "blender" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "Blender on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "photoshop"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "Photoshop" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "Photoshop on Monitor " + m[0].Id; return true; }
            }
            return false;
        }

        private static bool TryMatchSpecificBrowserApp(string lower, List<DisplayAppSummary> displays, out int displayId, out string reason)
        {
            displayId = 0;
            reason = null;
            if (ContainsKeyword(lower, "chrome"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "chrome" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "Chrome on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "edge"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "msedge" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "Edge on Monitor " + m[0].Id; return true; }
            }
            if (ContainsKeyword(lower, "firefox"))
            {
                var m = FindDisplaysWithApps(displays, new[] { "firefox" });
                if (m.Count == 1) { displayId = m[0].Id; reason = "Firefox on Monitor " + m[0].Id; return true; }
            }
            return false;
        }

        private static List<DisplayAppSummary> FindDisplaysWithApps(List<DisplayAppSummary> displays, string[] appNames)
        {
            var matched = new List<DisplayAppSummary>();
            if (displays == null || appNames == null || appNames.Length == 0) return matched;
            for (int i = 0; i < displays.Count; i++)
            {
                var d = displays[i];
                if (d == null || d.Apps == null || d.Apps.Count == 0) continue;
                bool hit = false;
                for (int a = 0; a < d.Apps.Count && !hit; a++)
                {
                    string proc = d.Apps[a];
                    if (string.IsNullOrEmpty(proc)) continue;
                    for (int k = 0; k < appNames.Length; k++)
                    {
                        if (string.Equals(proc, appNames[k], StringComparison.OrdinalIgnoreCase))
                        {
                            hit = true;
                            break;
                        }
                    }
                }
                if (hit) matched.Add(d);
            }
            return matched;
        }

        private static bool ContainsPhrase(string lower, string phrase)
        {
            return ContainsKeyword(lower, phrase);
        }

        private static bool MatchesAnyKeyword(string lower, string[] keywords)
        {
            for (int i = 0; i < keywords.Length; i++)
            {
                if (ContainsKeyword(lower, keywords[i])) return true;
            }
            return false;
        }

        private static bool ContainsKeyword(string lower, string kw)
        {
            if (string.IsNullOrEmpty(lower) || string.IsNullOrEmpty(kw)) return false;
            int idx = 0;
            bool checkStartBoundary = char.IsLetterOrDigit(kw[0]);
            bool checkEndBoundary = char.IsLetterOrDigit(kw[kw.Length - 1]);
            while (idx <= lower.Length - kw.Length)
            {
                int found = lower.IndexOf(kw, idx, StringComparison.Ordinal);
                if (found < 0) return false;
                bool startOk = !checkStartBoundary || found == 0 || !char.IsLetterOrDigit(lower[found - 1]);
                int endPos = found + kw.Length;
                bool endOk = !checkEndBoundary || endPos >= lower.Length || !char.IsLetterOrDigit(lower[endPos]);
                if (startOk && endOk) return true;
                idx = found + 1;
            }
            return false;
        }

        public string DescribeActiveCaptureTarget(int preferredDisplayId)
        {
            if (IsPrivateMode)
            {
                string app = !string.IsNullOrWhiteSpace(BoundTargetName) ? BoundTargetName : PrivateApp;
                return string.IsNullOrWhiteSpace(app) ? "Private" : ("Private \u00B7 " + app.Trim());
            }
            if (preferredDisplayId == -1)
            {
                return "All Monitors";
            }
            DisplayInfo display = PickDisplay(preferredDisplayId);
            if (preferredDisplayId > 0)
            {
                int id = display != null && display.Id > 0 ? display.Id : preferredDisplayId;
                return "Monitor " + id;
            }
            if (display != null && display.Id == 0)
            {
                return "Auto \u00B7 All";
            }
            int autoId = display != null && display.Id > 0 ? display.Id : 1;
            return "Auto \u00B7 Mon " + autoId;
        }

        private static DisplayInfo PickDisplayForRect(Rectangle rect, List<DisplayInfo> displays)
        {
            if (displays == null || displays.Count == 0)
            {
                return new DisplayInfo { Id = 1, X = 0, Y = 0, Width = 1920, Height = 1080, Scale = 1.0, IsMain = true };
            }
            DisplayInfo best = displays[0];
            long bestArea = -1;
            for (int i = 0; i < displays.Count; i++)
            {
                var d = displays[i];
                var dr = new Rectangle(d.X, d.Y, d.Width, d.Height);
                var inter = Rectangle.Intersect(rect, dr);
                long area = (long)Math.Max(0, inter.Width) * Math.Max(0, inter.Height);
                if (area > bestArea)
                {
                    bestArea = area;
                    best = d;
                }
            }
            return best;
        }

        /// <summary>
        /// Ensures the Private target app is bound to an exact (Pid, ProcessStartTicks) instance
        /// and returns its visible windows in Z-order. Fails closed if unavailable or exited.
        /// </summary>
        private bool ResolvePrivateTarget(out List<AppWindowInfo> allZOrder, out List<AppWindowInfo> targetWindows)
        {
            allZOrder = Win32.ListTopLevelWindowsZOrder(true, false);
            targetWindows = new List<AppWindowInfo>();

            string desired = (PrivateApp ?? "").Trim();
            if (string.IsNullOrEmpty(desired))
            {
                PrivateUnavailableReason = "Private mode: no app picked";
                return false;
            }

            int ownPid = Process.GetCurrentProcess().Id;

            if (BoundTargetPid > 0)
            {
                long currentStart = Win32.GetProcessStartTicks(BoundTargetPid);
                if (currentStart == 0 || currentStart != BoundProcessStartTicks)
                {
                    // Bound process exited (or PID was recycled by another app) -> fail closed.
                    PrivateUnavailableReason = "Target app exited";
                    return false;
                }
            }
            else
            {
                // Find first visible window matching PrivateApp (exact process name first, then substring).
                AppWindowInfo matched = null;
                for (int i = 0; i < allZOrder.Count; i++)
                {
                    var w = allZOrder[i];
                    if (w.Pid == ownPid || w.IsClickThrough) continue;
                    if (string.Equals(w.ProcessName, desired, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = w;
                        break;
                    }
                }
                if (matched == null)
                {
                    for (int i = 0; i < allZOrder.Count; i++)
                    {
                        var w = allZOrder[i];
                        if (w.Pid == ownPid || w.IsClickThrough) continue;
                        if ((!string.IsNullOrEmpty(w.ProcessName) && w.ProcessName.IndexOf(desired, StringComparison.OrdinalIgnoreCase) >= 0) ||
                            (!string.IsNullOrEmpty(w.Title) && w.Title.IndexOf(desired, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            matched = w;
                            break;
                        }
                    }
                }
                if (matched == null || matched.ProcessStartTicks == 0)
                {
                    PrivateUnavailableReason = "Target app \"" + desired + "\" is not visible on screen";
                    return false;
                }
                BoundTargetPid = matched.Pid;
                BoundProcessStartTicks = matched.ProcessStartTicks;
                BoundTargetName = string.IsNullOrEmpty(matched.ProcessName) ? desired : matched.ProcessName;
            }

            for (int i = 0; i < allZOrder.Count; i++)
            {
                var w = allZOrder[i];
                if (w.Pid == BoundTargetPid && w.Bounds.Width >= 8 && w.Bounds.Height >= 8)
                {
                    targetWindows.Add(w);
                }
            }

            if (targetWindows.Count == 0)
            {
                PrivateUnavailableReason = "Target app \"" + (BoundTargetName ?? desired) + "\" is minimized or hidden";
                return false;
            }

            PrivateUnavailableReason = null;
            return true;
        }

        public bool IsTargetWindowAt(Point screenPt)
        {
            string blocker;
            return IsTargetWindowAt(screenPt, out blocker);
        }

        /// <summary>
        /// Checks whether the frontmost non-click-through window at screenPt belongs to the
        /// bound Private target app. In whole-screen mode, returns true.
        /// </summary>
        public bool IsTargetWindowAt(Point screenPt, out string blockerName)
        {
            blockerName = null;
            if (!IsPrivateMode) return true;
            if (BoundTargetPid <= 0)
            {
                blockerName = null;
                return false;
            }
            long currentStart = Win32.GetProcessStartTicks(BoundTargetPid);
            if (currentStart == 0 || currentStart != BoundProcessStartTicks)
            {
                blockerName = null;
                return false;
            }

            var stack = Win32.ListTopLevelWindowsZOrder(true, false);
            for (int i = 0; i < stack.Count; i++)
            {
                var w = stack[i];
                if (w.IsClickThrough) continue;
                if (!w.Bounds.Contains(screenPt)) continue;
                if (w.Pid == BoundTargetPid)
                {
                    return true;
                }
                blockerName = string.IsNullOrEmpty(w.ProcessName) ? "another window" : w.ProcessName;
                return false;
            }
            blockerName = null;
            return false;
        }

        private static Bitmap EnsureBitmap(ref Bitmap cached, int width, int height)
        {
            return EnsureBitmap(ref cached, width, height, PixelFormat.Format24bppRgb);
        }

        private static Bitmap EnsureBitmap(ref Bitmap cached, int width, int height, PixelFormat format)
        {
            if (cached != null && cached.Width == width && cached.Height == height && cached.PixelFormat == format)
            {
                return cached;
            }
            if (cached != null)
            {
                try { cached.Dispose(); } catch { }
                cached = null;
            }
            cached = new Bitmap(width, height, format);
            return cached;
        }

        private static void DisposeBitmap(ref Bitmap bmp)
        {
            if (bmp != null)
            {
                try { bmp.Dispose(); } catch { }
                bmp = null;
            }
        }

        public void Dispose()
        {
            lock (_bufLock)
            {
                DisposeBitmap(ref _rawBmp);
                DisposeBitmap(ref _privateMaskedBmp);
                DisposeBitmap(ref _printWinBmp);
                DisposeBitmap(ref _thumbBmp);
                DisposeBitmap(ref _scaledBmp);
                _thumbRowBuf = null;
                _printRowBuf = null;
            }
        }

        public CapturedFrame CaptureIfChanged(int preferredDisplayId, double nowSec, bool force)
        {
            CapturedFrame pendingSnip = null;
            bool hasPendingSnip = false;
            lock (_lock)
            {
                if (_pendingSnipFrame != null)
                {
                    hasPendingSnip = true;
                    if (force)
                    {
                        pendingSnip = _pendingSnipFrame;
                        _pendingSnipFrame = null;
                    }
                }
            }
            if (hasPendingSnip)
            {
                if (pendingSnip == null)
                {
                    // Keep the one-shot snip frame intact until the forced prompt capture runs.
                    return null;
                }
                return CommitPendingSnipFrame(pendingSnip, nowSec);
            }

            if (IsPrivateMode)
            {
                return CapturePrivateIfChanged(nowSec, force);
            }

            PrivateUnavailableReason = null;
            LastPrivateUsedDirectWindowCapture = false;
            DisplayInfo display = PickDisplay(preferredDisplayId);
            if (display.Width <= 0 || display.Height <= 0) return null;
            ActiveCapturedDisplayId = (display.Id == 0) ? -1 : display.Id;

            var sourceRect = new Rectangle(display.X, display.Y, display.Width, display.Height);
            lock (_bufLock)
            {
                Bitmap raw = EnsureBitmap(ref _rawBmp, sourceRect.Width, sourceRect.Height);
                using (var g = Graphics.FromImage(raw))
                {
                    g.CopyFromScreen(sourceRect.X, sourceRect.Y, 0, 0, sourceRect.Size, CopyPixelOperation.SourceCopy);
                    CompositeUserInk(g, sourceRect.X, sourceRect.Y);
                }
                return FinalizeFrameLocked(raw, display, sourceRect, null, null, null, nowSec, force);
            }
        }

        private CapturedFrame CommitPendingSnipFrame(CapturedFrame snipFrame, double nowSec)
        {
            lock (_bufLock)
            {
                _lastThumb = null;
                _lastSourceSize = Size.Empty;
                _lastTargetSize = Size.Empty;
                _lastWindowCount = -1;
                _lastSentTime = nowSec;
                PrivateUnavailableReason = null;
                LastPrivateUsedDirectWindowCapture = false;
                if (snipFrame.Display != null)
                {
                    ActiveCapturedDisplayId = snipFrame.Display.Id == 0 ? -1 : snipFrame.Display.Id;
                }

                lock (_lock)
                {
                    _seq++;
                    snipFrame.Seq = _seq;
                    snipFrame.Timestamp = nowSec;
                    snipFrame.Changed = true;
                    snipFrame.ChangedRect = new int[] { 0, 0, Math.Max(1, snipFrame.Width), Math.Max(1, snipFrame.Height) };
                    _latest = snipFrame;
                    _history[snipFrame.Seq] = snipFrame;
                    _order.Enqueue(snipFrame.Seq);
                    while (_order.Count > 24)
                    {
                        uint old = _order.Dequeue();
                        _history.Remove(old);
                    }
                    _staleHistory.Add(new FrameHistoryEntry
                    {
                        Seq = snipFrame.Seq,
                        Timestamp = snipFrame.Timestamp,
                        ChangedRect = snipFrame.ChangedRect
                    });
                    if (_staleHistory.Count > 64)
                    {
                        _staleHistory.RemoveRange(0, _staleHistory.Count - 64);
                    }
                    return snipFrame;
                }
            }
        }

        private CapturedFrame CapturePrivateIfChanged(double nowSec, bool force)
        {
            List<AppWindowInfo> allZOrder;
            List<AppWindowInfo> targetWindows;
            if (!ResolvePrivateTarget(out allZOrder, out targetWindows))
            {
                LastPrivateUsedDirectWindowCapture = false;
                return null;
            }

            var displays = Win32.ListDisplays();
            DisplayInfo display = PickDisplayForRect(targetWindows[0].Bounds, displays);
            ActiveCapturedDisplayId = display.Id;
            var dispRect = new Rectangle(display.X, display.Y, display.Width, display.Height);

            var zIndexByHwnd = new Dictionary<IntPtr, int>(allZOrder.Count);
            for (int i = 0; i < allZOrder.Count; i++)
            {
                if (!zIndexByHwnd.ContainsKey(allZOrder[i].Hwnd))
                {
                    zIndexByHwnd[allZOrder[i].Hwnd] = i;
                }
            }

            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
            var onDisplayWindows = new List<Rectangle>();
            var onDisplayTargets = new List<PrivateWindowTarget>();
            for (int i = 0; i < targetWindows.Count; i++)
            {
                var tw = targetWindows[i];
                var clipped = Rectangle.Intersect(tw.Bounds, dispRect);
                if (clipped.Width < 8 || clipped.Height < 8) continue;
                int zIdx;
                if (!zIndexByHwnd.TryGetValue(tw.Hwnd, out zIdx)) zIdx = allZOrder.Count;
                onDisplayWindows.Add(clipped);
                onDisplayTargets.Add(new PrivateWindowTarget
                {
                    Window = tw,
                    Clipped = clipped,
                    ZIndex = zIdx
                });
                if (clipped.Left < x0) x0 = clipped.Left;
                if (clipped.Top < y0) y0 = clipped.Top;
                if (clipped.Right > x1) x1 = clipped.Right;
                if (clipped.Bottom > y1) y1 = clipped.Bottom;
            }

            if (onDisplayWindows.Count == 0 || x1 <= x0 || y1 <= y0)
            {
                LastPrivateUsedDirectWindowCapture = false;
                PrivateUnavailableReason = "Target app has no visible window on display";
                return null;
            }

            int cx0 = Math.Max(dispRect.Left, x0 - PrivateCropPad);
            int cy0 = Math.Max(dispRect.Top, y0 - PrivateCropPad);
            int cx1 = Math.Min(dispRect.Right, x1 + PrivateCropPad);
            int cy1 = Math.Min(dispRect.Bottom, y1 + PrivateCropPad);
            if (cx1 - cx0 < 16 || cy1 - cy0 < 16)
            {
                LastPrivateUsedDirectWindowCapture = false;
                PrivateUnavailableReason = "Target app window too small to capture";
                return null;
            }

            var cropRect = new Rectangle(cx0, cy0, cx1 - cx0, cy1 - cy0);

            lock (_bufLock)
            {
                Bitmap masked = EnsureBitmap(ref _privateMaskedBmp, cropRect.Width, cropRect.Height);
                Bitmap screenCrop = null;
                bool anyDirectSucceeded = false;

                using (var mg = Graphics.FromImage(masked))
                {
                    mg.Clear(Color.Black);

                    // Draw target windows back-to-front so front target dialogs overlay main target windows.
                    // Try direct PrintWindow(PW_RENDERFULLCONTENT) first so overlapping foreign windows never
                    // obscure the chosen app; fall back per-window to Z-order masked CopyFromScreen if blank/failed.
                    for (int i = onDisplayTargets.Count - 1; i >= 0; i--)
                    {
                        var entry = onDisplayTargets[i];
                        if (TryRenderWindowDirectLocked(entry.Window, entry.Clipped, mg, cropRect))
                        {
                            anyDirectSucceeded = true;
                            continue;
                        }

                        if (screenCrop == null)
                        {
                            screenCrop = EnsureBitmap(ref _rawBmp, cropRect.Width, cropRect.Height);
                            using (var sg = Graphics.FromImage(screenCrop))
                            {
                                sg.CopyFromScreen(cropRect.X, cropRect.Y, 0, 0, cropRect.Size, CopyPixelOperation.SourceCopy);
                            }
                        }

                        var localWin = new Rectangle(
                            entry.Clipped.X - cropRect.X,
                            entry.Clipped.Y - cropRect.Y,
                            entry.Clipped.Width,
                            entry.Clipped.Height);

                        using (var fallbackRegion = new Region(localWin))
                        {
                            for (int z = 0; z < entry.ZIndex && z < allZOrder.Count; z++)
                            {
                                var other = allZOrder[z];
                                if (other.IsClickThrough || other.Pid == BoundTargetPid) continue;
                                var inter = Rectangle.Intersect(other.Bounds, entry.Clipped);
                                if (inter.Width <= 0 || inter.Height <= 0) continue;
                                fallbackRegion.Exclude(new Rectangle(
                                    inter.X - cropRect.X,
                                    inter.Y - cropRect.Y,
                                    inter.Width,
                                    inter.Height));
                            }
                            mg.SetClip(fallbackRegion, CombineMode.Replace);
                            mg.DrawImageUnscaled(screenCrop, 0, 0);
                            mg.ResetClip();
                        }
                    }

                    using (var targetClip = new Region())
                    {
                        targetClip.MakeEmpty();
                        for (int i = 0; i < onDisplayWindows.Count; i++)
                        {
                            var r = onDisplayWindows[i];
                            targetClip.Union(new Rectangle(r.X - cropRect.X, r.Y - cropRect.Y, r.Width, r.Height));
                        }
                        mg.SetClip(targetClip, CombineMode.Replace);
                        CompositeUserInk(mg, cropRect.X, cropRect.Y);
                        mg.ResetClip();
                    }
                }

                LastPrivateUsedDirectWindowCapture = anyDirectSucceeded;
                double[] region = new double[] { cropRect.X, cropRect.Y, cropRect.Width, cropRect.Height };
                return FinalizeFrameLocked(masked, display, cropRect, region, onDisplayWindows, onDisplayWindows.Count, nowSec, force);
            }
        }

        private bool TryRenderWindowDirectLocked(AppWindowInfo w, Rectangle clippedScreenRect, Graphics targetCanvas, Rectangle cropRect)
        {
            if (w == null || w.Hwnd == IntPtr.Zero) return false;
            try
            {
                int winOriginX = w.Bounds.X;
                int winOriginY = w.Bounds.Y;
                int winW = w.Bounds.Width;
                int winH = w.Bounds.Height;

                Win32.RECT rawRect;
                if (Win32.GetWindowRect(w.Hwnd, out rawRect))
                {
                    int rw = rawRect.Right - rawRect.Left;
                    int rh = rawRect.Bottom - rawRect.Top;
                    if (rw >= 8 && rh >= 8)
                    {
                        winOriginX = rawRect.Left;
                        winOriginY = rawRect.Top;
                        winW = rw;
                        winH = rh;
                    }
                }

                if (winW < 8 || winH < 8 || winW > 16384 || winH > 16384) return false;

                Bitmap winBmp = EnsureBitmap(ref _printWinBmp, winW, winH, PixelFormat.Format32bppRgb);
                bool printed;
                using (var wg = Graphics.FromImage(winBmp))
                {
                    wg.Clear(Color.Black);
                    IntPtr hdc = wg.GetHdc();
                    try
                    {
                        printed = Win32.PrintWindow(w.Hwnd, hdc, Win32.PW_RENDERFULLCONTENT);
                    }
                    finally
                    {
                        wg.ReleaseHdc(hdc);
                    }
                }
                if (!printed) return false;

                var wantedSrc = new Rectangle(
                    clippedScreenRect.X - winOriginX,
                    clippedScreenRect.Y - winOriginY,
                    clippedScreenRect.Width,
                    clippedScreenRect.Height);
                var validSrc = Rectangle.Intersect(wantedSrc, new Rectangle(0, 0, winW, winH));
                if (validSrc.Width < 4 || validSrc.Height < 4) return false;

                if (!HasNonZeroRgbPixelsLocked(winBmp, validSrc)) return false;

                int dstX = (clippedScreenRect.X - cropRect.X) + (validSrc.X - wantedSrc.X);
                int dstY = (clippedScreenRect.Y - cropRect.Y) + (validSrc.Y - wantedSrc.Y);
                var dstRect = new Rectangle(dstX, dstY, validSrc.Width, validSrc.Height);
                targetCanvas.DrawImage(winBmp, dstRect, validSrc, GraphicsUnit.Pixel);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool HasNonZeroRgbPixelsLocked(Bitmap bmp, Rectangle area)
        {
            var data = bmp.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                if (stride <= 0) return false;
                if (_printRowBuf == null || _printRowBuf.Length < stride)
                {
                    _printRowBuf = new byte[stride];
                }
                byte[] row = _printRowBuf;
                int bytesToScan = area.Width * 4;
                int rowStep = area.Height > 64 ? 2 : 1;
                for (int y = 0; y < area.Height; y += rowStep)
                {
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, bytesToScan);
                    for (int o = 0; o < bytesToScan; o += 4)
                    {
                        if (row[o] != 0 || row[o + 1] != 0 || row[o + 2] != 0)
                        {
                            return true;
                        }
                    }
                }
                if (rowStep > 1 && area.Height > 1)
                {
                    int lastY = area.Height - 1;
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0, lastY * data.Stride), row, 0, bytesToScan);
                    for (int o = 0; o < bytesToScan; o += 4)
                    {
                        if (row[o] != 0 || row[o + 1] != 0 || row[o + 2] != 0)
                        {
                            return true;
                        }
                    }
                }
                return false;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        private void CompositeUserInk(Graphics g, int originX, int originY)
        {
            var inkProvider = _userInkProvider;
            if (inkProvider == null) return;
            var userMarks = inkProvider();
            if (userMarks == null || userMarks.Count == 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < userMarks.Count; i++)
            {
                MonitorOverlayWindow.DrawMark(g, userMarks[i], originX, originY);
            }
        }

        private CapturedFrame FinalizeFrameLocked(
            Bitmap raw,
            DisplayInfo display,
            Rectangle sourceRect,
            double[] region,
            List<Rectangle> windows,
            int? windowCount,
            double nowSec,
            bool force)
        {
            bool isCombined = (display != null && display.Id == 0);
            ActiveCapturedDisplayId = isCombined ? -1 : (display != null && display.Id > 0 ? display.Id : 1);
            int maxEdge = isCombined
                ? (HighDetailMode ? CombinedHighDetailMaxEdge : CombinedFastMaxEdge)
                : (HighDetailMode ? HighDetailMaxEdge : FastMaxEdge);
            long jpegQuality = isCombined
                ? (HighDetailMode ? CombinedHighDetailJpegQuality : CombinedFastJpegQuality)
                : (HighDetailMode ? HighDetailJpegQuality : FastJpegQuality);
            int targetW = sourceRect.Width;
            int targetH = sourceRect.Height;
            int longest = Math.Max(targetW, targetH);
            if (longest > maxEdge)
            {
                double ratio = (double)maxEdge / longest;
                targetW = Math.Max(1, (int)Math.Round(targetW * ratio));
                targetH = Math.Max(1, (int)Math.Round(targetH * ratio));
            }

            byte[] thumb = ComputeThumbLocked(raw);
            int dispId = display != null ? display.Id : -1;
            bool sizeChanged = _lastThumb == null || _lastSourceSize != sourceRect.Size || _lastTargetSize != new Size(targetW, targetH) || _lastDisplayId != dispId;
            bool windowCountChanged = windowCount.HasValue && windowCount.Value != _lastWindowCount;

            int[] changedRect;
            bool changed;
            if (sizeChanged)
            {
                changed = true;
                changedRect = new int[] { 0, 0, targetW, targetH };
            }
            else
            {
                double diff = MeanAbsDiff(_lastThumb, thumb);
                changed = diff >= ChangeThreshold || windowCountChanged;
                if (changed)
                {
                    changedRect = ComputeChangedRect(_lastThumb, thumb, targetW, targetH);
                    if (changedRect == null || changedRect.Length == 0)
                    {
                        changedRect = new int[] { 0, 0, targetW, targetH };
                    }
                }
                else
                {
                    changedRect = new int[0];
                }
            }

            if (!force && !changed && (nowSec - _lastSentTime) < HeartbeatSec)
            {
                return null;
            }

            _lastThumb = thumb;
            _lastSourceSize = sourceRect.Size;
            _lastTargetSize = new Size(targetW, targetH);
            _lastDisplayId = dispId;
            _lastWindowCount = windowCount.HasValue ? windowCount.Value : -1;
            _lastSentTime = nowSec;

            byte[] jpeg;
            if (targetW == raw.Width && targetH == raw.Height)
            {
                jpeg = EncodeJpeg(raw, jpegQuality);
            }
            else
            {
                Bitmap scaled = EnsureBitmap(ref _scaledBmp, targetW, targetH);
                using (var sg = Graphics.FromImage(scaled))
                {
                    sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    sg.DrawImage(raw, 0, 0, targetW, targetH);
                }
                jpeg = EncodeJpeg(scaled, jpegQuality);
            }

            lock (_lock)
            {
                _seq++;
                var frame = new CapturedFrame
                {
                    Seq = _seq,
                    Timestamp = nowSec,
                    JpegBytes = jpeg,
                    Width = targetW,
                    Height = targetH,
                    Display = display,
                    SourceRect = sourceRect,
                    Changed = changed,
                    ChangedRect = changedRect,
                    Region = region,
                    Windows = windows != null ? new List<Rectangle>(windows) : new List<Rectangle>(),
                    WindowCount = windowCount
                };
                _latest = frame;
                _history[frame.Seq] = frame;
                _order.Enqueue(frame.Seq);
                while (_order.Count > 24)
                {
                    uint old = _order.Dequeue();
                    _history.Remove(old);
                }
                _staleHistory.Add(new FrameHistoryEntry
                {
                    Seq = frame.Seq,
                    Timestamp = frame.Timestamp,
                    ChangedRect = frame.ChangedRect
                });
                if (_staleHistory.Count > 64)
                {
                    _staleHistory.RemoveRange(0, _staleHistory.Count - 64);
                }
                return frame;
            }
        }

        public bool IsStale(uint frameSeq, Point targetFramePt, double nowSec)
        {
            return IsStale(frameSeq, targetFramePt, nowSec, 48, 1500.0);
        }

        /// <summary>
        /// Port of upstream FrameHistory.isStale: drops a command whose frame is older than
        /// staleMs (1500 ms) when any subsequent frame's changed_rect overlaps targetFramePt +/- radius (48 px).
        /// </summary>
        public bool IsStale(uint frameSeq, Point targetFramePt, double nowSec, int radius, double staleMs)
        {
            if (frameSeq == 0) return false;
            lock (_lock)
            {
                FrameHistoryEntry baseEntry = null;
                int baseIdx = -1;
                for (int i = 0; i < _staleHistory.Count; i++)
                {
                    if (_staleHistory[i].Seq == frameSeq)
                    {
                        baseEntry = _staleHistory[i];
                        baseIdx = i;
                        break;
                    }
                }
                if (baseEntry == null) return false;
                if ((nowSec - baseEntry.Timestamp) * 1000.0 <= staleMs) return false;

                for (int i = baseIdx + 1; i < _staleHistory.Count; i++)
                {
                    var e = _staleHistory[i];
                    if (e.Seq <= frameSeq) continue;
                    int[] r = e.ChangedRect;
                    if (r == null) return true; // unknown region -> assume changed
                    if (r.Length == 0) continue; // unchanged heartbeat
                    if (r.Length != 4) return true;
                    bool hit = targetFramePt.X + radius >= r[0] &&
                               targetFramePt.X - radius <= r[0] + r[2] &&
                               targetFramePt.Y + radius >= r[1] &&
                               targetFramePt.Y - radius <= r[1] + r[3];
                    if (hit) return true;
                }
                return false;
            }
        }

        public CapturedFrame GetFrame(uint seq)
        {
            lock (_lock)
            {
                CapturedFrame f;
                if (seq > 0 && _history.TryGetValue(seq, out f)) return f;
                return _latest;
            }
        }

        public Point FrameToScreen(uint seq, double fx, double fy)
        {
            var f = GetFrame(seq);
            if (f == null || f.Width <= 0 || f.Height <= 0)
            {
                return new Point((int)Math.Round(fx), (int)Math.Round(fy));
            }
            Rectangle src = !f.SourceRect.IsEmpty
                ? f.SourceRect
                : (f.Display != null ? new Rectangle(f.Display.X, f.Display.Y, f.Display.Width, f.Display.Height) : new Rectangle(0, 0, f.Width, f.Height));
            double sx = src.X + (fx * src.Width / f.Width);
            double sy = src.Y + (fy * src.Height / f.Height);
            return new Point((int)Math.Round(sx), (int)Math.Round(sy));
        }

        public Point ScreenToFrame(uint seq, Point screenPt)
        {
            var f = GetFrame(seq);
            if (f == null || f.Width <= 0 || f.Height <= 0) return screenPt;
            Rectangle src = !f.SourceRect.IsEmpty
                ? f.SourceRect
                : (f.Display != null ? new Rectangle(f.Display.X, f.Display.Y, f.Display.Width, f.Display.Height) : new Rectangle(0, 0, f.Width, f.Height));
            if (src.Width <= 0 || src.Height <= 0) return screenPt;
            int fx = (int)Math.Round((screenPt.X - src.X) * (double)f.Width / src.Width);
            int fy = (int)Math.Round((screenPt.Y - src.Y) * (double)f.Height / src.Height);
            return new Point(fx, fy);
        }

        public Rectangle FrameRectToScreen(uint seq, double fx, double fy, double fw, double fh)
        {
            var p1 = FrameToScreen(seq, fx, fy);
            var p2 = FrameToScreen(seq, fx + fw, fy + fh);
            return new Rectangle(p1.X, p1.Y, Math.Max(4, p2.X - p1.X), Math.Max(4, p2.Y - p1.Y));
        }

        public double FrameScaleX(uint seq)
        {
            var f = GetFrame(seq);
            if (f == null || f.Width <= 0) return 1.0;
            int srcW = !f.SourceRect.IsEmpty ? f.SourceRect.Width : (f.Display != null ? f.Display.Width : f.Width);
            return (double)srcW / f.Width;
        }

        private byte[] EncodeJpeg(Bitmap bmp, long quality)
        {
            using (var ms = new MemoryStream())
            using (var encParams = new EncoderParameters(1))
            {
                encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                bmp.Save(ms, _jpegCodec, encParams);
                return ms.ToArray();
            }
        }

        private byte[] ComputeThumbLocked(Bitmap src)
        {
            byte[] buf = new byte[ThumbW * ThumbH];
            Bitmap small = EnsureBitmap(ref _thumbBmp, ThumbW, ThumbH);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.Low;
                g.DrawImage(src, 0, 0, ThumbW, ThumbH);
            }
            var data = small.LockBits(new Rectangle(0, 0, ThumbW, ThumbH), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                if (_thumbRowBuf == null || _thumbRowBuf.Length < data.Stride)
                {
                    _thumbRowBuf = new byte[data.Stride];
                }
                byte[] row = _thumbRowBuf;
                int idx = 0;
                for (int y = 0; y < ThumbH; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, data.Stride);
                    for (int x = 0; x < ThumbW; x++)
                    {
                        int o = x * 3;
                        buf[idx++] = (byte)((row[o] + row[o + 1] + row[o + 2]) / 3);
                    }
                }
            }
            finally
            {
                small.UnlockBits(data);
            }
            return buf;
        }

        private static double MeanAbsDiff(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return 255.0;
            long sum = 0;
            for (int i = 0; i < a.Length; i++)
            {
                sum += Math.Abs(a[i] - b[i]);
            }
            return (double)sum / a.Length;
        }

        private static int[] ComputeChangedRect(byte[] prev, byte[] curr, int frameW, int frameH)
        {
            if (prev == null || curr == null || prev.Length != curr.Length)
            {
                return new int[] { 0, 0, frameW, frameH };
            }
            int minX = ThumbW, minY = ThumbH, maxX = -1, maxY = -1;
            int idx = 0;
            for (int y = 0; y < ThumbH; y++)
            {
                for (int x = 0; x < ThumbW; x++)
                {
                    if (Math.Abs(prev[idx] - curr[idx]) >= CellDiffThreshold)
                    {
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
                    idx++;
                }
            }
            if (maxX < minX || maxY < minY)
            {
                return new int[0];
            }
            int fx0 = Math.Max(0, (int)Math.Floor(minX * (double)frameW / ThumbW));
            int fy0 = Math.Max(0, (int)Math.Floor(minY * (double)frameH / ThumbH));
            int fx1 = Math.Min(frameW, (int)Math.Ceiling((maxX + 1) * (double)frameW / ThumbW));
            int fy1 = Math.Min(frameH, (int)Math.Ceiling((maxY + 1) * (double)frameH / ThumbH));
            return new int[] { fx0, fy0, Math.Max(1, fx1 - fx0), Math.Max(1, fy1 - fy0) };
        }

        public bool TryGetUiElement(int id, out UiElementRef elementRef)
        {
            lock (_uiaLock)
            {
                if (_uiaElements != null && _uiaElements.TryGetValue(id, out elementRef) && elementRef != null)
                {
                    return true;
                }
            }
            elementRef = null;
            return false;
        }

        public List<string> GetLastHarvestedElementLines()
        {
            lock (_uiaLock)
            {
                return new List<string>(_lastHarvestedLines);
            }
        }

        public void ClearUiElements()
        {
            lock (_uiaLock)
            {
                _uiaElements.Clear();
                _lastHarvestedLines.Clear();
            }
        }

        /// <summary>
        /// Lightweight, time-budgeted UI Automation interactive element harvester.
        /// Walks the foreground external window (never Updraft's own PID, never password values)
        /// within the strict wall-clock budgetMs (default 45 ms), stores an in-memory map
        /// `id -> UiElementRef`, and returns compact brain-ready lines:
        /// `#1 [Button] "Save" @ 420 88`.
        /// </summary>
        public List<string> HarvestActiveWindowElements(IntPtr targetHwnd, Rectangle captureBounds, int maxElements = 42, int budgetMs = 45)
        {
            int cap = Math.Max(1, Math.Min(45, maxElements));
            int effectiveBudget = Math.Max(5, Math.Min(250, budgetMs));
            var sw = Stopwatch.StartNew();

            CapturedFrame latest;
            lock (_lock)
            {
                latest = _latest;
            }

            Rectangle bounds = captureBounds;
            if (bounds.IsEmpty && latest != null)
            {
                bounds = !latest.SourceRect.IsEmpty
                    ? latest.SourceRect
                    : (latest.Display != null
                        ? new Rectangle(latest.Display.X, latest.Display.Y, latest.Display.Width, latest.Display.Height)
                        : Rectangle.Empty);
            }

            int frameW = (latest != null && latest.Width > 0) ? latest.Width : (bounds.Width > 0 ? bounds.Width : 0);
            int frameH = (latest != null && latest.Height > 0) ? latest.Height : (bounds.Height > 0 ? bounds.Height : 0);

            IntPtr hwnd = ResolveHarvestTargetHwnd(targetHwnd);
            if (hwnd == IntPtr.Zero)
            {
                StoreHarvestedElements(new List<UiElementRef>(), new List<string>());
                return new List<string>();
            }

            uint targetPidU = 0;
            try { Win32.GetWindowThreadProcessId(hwnd, out targetPidU); } catch { }
            int targetPid = (int)targetPidU;
            if (targetPid <= 0 || targetPid == OwnPid)
            {
                StoreHarvestedElements(new List<UiElementRef>(), new List<string>());
                return new List<string>();
            }
            if (IsPrivateMode && BoundTargetPid > 0 && targetPid != BoundTargetPid)
            {
                StoreHarvestedElements(new List<UiElementRef>(), new List<string>());
                return new List<string>();
            }

            AutomationElement rootEl = null;
            try
            {
                rootEl = AutomationElement.FromHandle(hwnd);
            }
            catch
            {
                rootEl = null;
            }
            if (rootEl == null)
            {
                StoreHarvestedElements(new List<UiElementRef>(), new List<string>());
                return new List<string>();
            }

            var collected = new List<UiElementRef>(cap);
            var dedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<AutomationElement>();
            queue.Enqueue(rootEl);

            var walker = TreeWalker.ControlViewWalker;
            int visited = 0;
            const int maxVisited = 500;
            int collectCap = Math.Min(cap * 2, 84);

            while (queue.Count > 0 && visited < maxVisited && collected.Count < collectCap)
            {
                if (sw.ElapsedMilliseconds >= effectiveBudget) break;

                AutomationElement el = queue.Dequeue();
                visited++;
                if (el == null) continue;

                try
                {
                    int elPid = el.Current.ProcessId;
                    if (elPid == OwnPid) continue;
                    if (IsPrivateMode && BoundTargetPid > 0 && elPid != BoundTargetPid) continue;

                    // Privacy: never inspect or descend into password fields.
                    if (el.Current.IsPassword) continue;

                    bool isOffscreen = el.Current.IsOffscreen;
                    if (isOffscreen && visited > 1) continue;

                    if (!isOffscreen)
                    {
                        string interactiveType = MapInteractiveControlType(el.Current.ControlType);
                        if (interactiveType != null && el.Current.IsEnabled)
                        {
                            var rect = el.Current.BoundingRectangle;
                            if (!rect.IsEmpty &&
                                !double.IsNaN(rect.Left) && !double.IsNaN(rect.Top) &&
                                !double.IsNaN(rect.Width) && !double.IsNaN(rect.Height) &&
                                !double.IsInfinity(rect.Left) && !double.IsInfinity(rect.Top) &&
                                rect.Width >= 4.0 && rect.Height >= 4.0 &&
                                rect.Width <= 16384.0 && rect.Height <= 16384.0)
                            {
                                var globalRect = new Rectangle(
                                    (int)Math.Round(rect.Left),
                                    (int)Math.Round(rect.Top),
                                    (int)Math.Round(rect.Width),
                                    (int)Math.Round(rect.Height));
                                var screenCenter = new Point(
                                    globalRect.Left + globalRect.Width / 2,
                                    globalRect.Top + globalRect.Height / 2);

                                bool insideCapture = bounds.IsEmpty || bounds.Contains(screenCenter);
                                if (insideCapture)
                                {
                                    Point frameCenter = screenCenter;
                                    if (!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0 && frameW > 0 && frameH > 0)
                                    {
                                        int fx = (int)Math.Round((screenCenter.X - bounds.X) * (double)frameW / bounds.Width);
                                        int fy = (int)Math.Round((screenCenter.Y - bounds.Y) * (double)frameH / bounds.Height);
                                        if (fx < 0) fx = 0;
                                        if (fx > frameW) fx = frameW;
                                        if (fy < 0) fy = 0;
                                        if (fy > frameH) fy = frameH;
                                        frameCenter = new Point(fx, fy);
                                    }

                                    string cleanName = ExtractSafeElementName(el, interactiveType);
                                    bool keep = !string.IsNullOrEmpty(cleanName) ||
                                                interactiveType == "Edit" ||
                                                interactiveType == "ComboBox";
                                    if (keep)
                                    {
                                        if (string.IsNullOrEmpty(cleanName))
                                        {
                                            cleanName = interactiveType == "Edit" ? "Text field" : interactiveType;
                                        }
                                        string key = interactiveType + "|" + cleanName + "|" + (frameCenter.X / 8) + "|" + (frameCenter.Y / 8);
                                        if (dedupe.Add(key))
                                        {
                                            collected.Add(new UiElementRef
                                            {
                                                AutomationElement = el,
                                                ControlType = interactiveType,
                                                Name = cleanName,
                                                GlobalRect = globalRect,
                                                ScreenCenterPx = screenCenter,
                                                FrameCenterPx = frameCenter,
                                                ProcessId = elPid
                                            });
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (sw.ElapsedMilliseconds >= effectiveBudget) break;

                    AutomationElement child = walker.GetFirstChild(el);
                    int childCount = 0;
                    while (child != null && childCount < 60)
                    {
                        if (sw.ElapsedMilliseconds >= effectiveBudget) break;
                        queue.Enqueue(child);
                        child = walker.GetNextSibling(child);
                        childCount++;
                    }
                }
                catch { }
            }

            // Sort in clean top-to-bottom, left-to-right reading order.
            collected.Sort(delegate(UiElementRef a, UiElementRef b)
            {
                int rowA = a.FrameCenterPx.Y / 12;
                int rowB = b.FrameCenterPx.Y / 12;
                if (rowA != rowB) return rowA.CompareTo(rowB);
                return a.FrameCenterPx.X.CompareTo(b.FrameCenterPx.X);
            });

            int take = Math.Min(cap, collected.Count);
            var finalRefs = new List<UiElementRef>(take);
            var lines = new List<string>(take);
            int seq;
            lock (_uiaLock)
            {
                _uiaSnapshotSeq++;
                seq = _uiaSnapshotSeq;
            }

            for (int i = 0; i < take; i++)
            {
                UiElementRef item = collected[i];
                item.Id = i + 1;
                item.SnapshotSeq = seq;
                finalRefs.Add(item);
                lines.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "#{0} [{1}] \"{2}\" @ {3} {4}",
                    item.Id,
                    item.ControlType,
                    item.Name,
                    item.FrameCenterPx.X,
                    item.FrameCenterPx.Y));
            }

            StoreHarvestedElements(finalRefs, lines);
            return new List<string>(lines);
        }

        private void StoreHarvestedElements(List<UiElementRef> refs, List<string> lines)
        {
            var map = new Dictionary<int, UiElementRef>(refs != null ? refs.Count : 0);
            if (refs != null)
            {
                for (int i = 0; i < refs.Count; i++)
                {
                    map[refs[i].Id] = refs[i];
                }
            }
            lock (_uiaLock)
            {
                _uiaElements = map;
                _lastHarvestedLines = lines != null ? new List<string>(lines) : new List<string>();
            }
        }

        private IntPtr ResolveHarvestTargetHwnd(IntPtr targetHwnd)
        {
            if (targetHwnd != IntPtr.Zero)
            {
                try
                {
                    if (Win32.IsWindow(targetHwnd)) return targetHwnd;
                }
                catch { }
                return IntPtr.Zero;
            }

            if (IsPrivateMode)
            {
                if (BoundTargetPid <= 0) return IntPtr.Zero;
                try
                {
                    var wins = Win32.ListTopLevelWindowsZOrder(false, false);
                    for (int i = 0; i < wins.Count; i++)
                    {
                        if (wins[i].Pid == BoundTargetPid && wins[i].Hwnd != IntPtr.Zero)
                        {
                            return wins[i].Hwnd;
                        }
                    }
                }
                catch { }
                return IntPtr.Zero;
            }

            try
            {
                IntPtr fg = Win32.GetForegroundWindow();
                uint fgPid = 0;
                if (fg != IntPtr.Zero)
                {
                    Win32.GetWindowThreadProcessId(fg, out fgPid);
                }
                if (fg != IntPtr.Zero && fgPid != 0 && (int)fgPid != OwnPid)
                {
                    return fg;
                }

                IntPtr ext = Win32.LastExternalHwnd;
                if (ext != IntPtr.Zero && Win32.IsUsableExternalWindow(ext, OwnPid))
                {
                    return ext;
                }
                return Win32.GetValidExternalHwnd(OwnPid);
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private static string MapInteractiveControlType(ControlType ct)
        {
            if (ct == null) return null;
            if (ct == ControlType.Button) return "Button";
            if (ct == ControlType.Edit) return "Edit";
            if (ct == ControlType.ComboBox) return "ComboBox";
            if (ct == ControlType.TabItem) return "TabItem";
            if (ct == ControlType.MenuItem) return "MenuItem";
            if (ct == ControlType.Hyperlink) return "Hyperlink";
            if (ct == ControlType.CheckBox) return "CheckBox";
            if (ct == ControlType.RadioButton) return "RadioButton";
            if (ct == ControlType.ListItem) return "ListItem";
            return null;
        }

        private static string ExtractSafeElementName(AutomationElement el, string controlType)
        {
            string raw = null;
            try { raw = el.Current.Name; } catch { }
            if (string.IsNullOrWhiteSpace(raw))
            {
                try { raw = el.Current.HelpText; } catch { }
            }
            if (string.IsNullOrWhiteSpace(raw) && (controlType == "Edit" || controlType == "ComboBox" || controlType == "Button"))
            {
                try
                {
                    string autoId = el.Current.AutomationId;
                    if (!string.IsNullOrWhiteSpace(autoId) && autoId.Length <= 32 && autoId.IndexOf('-') < 0)
                    {
                        raw = autoId;
                    }
                }
                catch { }
            }
            return SanitizeElementLabel(raw, 48);
        }

        private static string SanitizeElementLabel(string raw, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
            bool lastSpace = true;
            for (int i = 0; i < raw.Length && sb.Length < maxLen; i++)
            {
                char ch = raw[i];
                if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                {
                    if (!lastSpace)
                    {
                        sb.Append(' ');
                        lastSpace = true;
                    }
                }
                else if (ch == '"')
                {
                    sb.Append('\'');
                    lastSpace = false;
                }
                else
                {
                    sb.Append(ch);
                    lastSpace = false;
                }
            }
            return sb.ToString().Trim();
        }

        private int _docHarvestInFlight = 0;
        private readonly object _docCacheLock = new object();
        private IntPtr _docCacheHwnd = IntPtr.Zero;
        private string _docCacheText = "";

        /// <summary>
        /// Fast, strictly time-bounded (max 250ms), read-only UIA TextPattern snapshot of the active
        /// document window (e.g. Microsoft Word, Notepad, WordPad, OneNote). Tries O(1) FocusedElement
        /// first so it never stalls walking Word's massive Ribbon UIA tree, and falls back to cached
        /// text if UIA is temporarily busy during a paste/reflow.
        /// </summary>
        public string HarvestActiveDocumentText(IntPtr preferredHwnd, int maxChars)
        {
            if (maxChars <= 0) maxChars = 2400;
            IntPtr targetHwnd = ResolveHarvestTargetHwnd(preferredHwnd);
            if (targetHwnd == IntPtr.Zero) return "";
            uint upid;
            Win32.GetWindowThreadProcessId(targetHwnd, out upid);
            if (upid == 0 || (int)upid == OwnPid) return "";
            if (IsPrivateMode && BoundTargetPid > 0 && (int)upid != BoundTargetPid) return "";

            if (System.Threading.Interlocked.CompareExchange(ref _docHarvestInFlight, 1, 0) != 0)
            {
                lock (_docCacheLock)
                {
                    return (_docCacheHwnd == targetHwnd) ? (_docCacheText ?? "") : "";
                }
            }

            string harvested = null;
            using (var done = new System.Threading.ManualResetEventSlim(false))
            {
                var t = new System.Threading.Thread(delegate()
                {
                    try
                    {
                        harvested = HarvestDocumentTextCore(targetHwnd, (int)upid, maxChars);
                        lock (_docCacheLock)
                        {
                            _docCacheHwnd = targetHwnd;
                            _docCacheText = harvested ?? "";
                        }
                    }
                    catch { }
                    finally
                    {
                        System.Threading.Interlocked.Exchange(ref _docHarvestInFlight, 0);
                        try { done.Set(); } catch { }
                    }
                });
                t.IsBackground = true;
                t.Start();
                if (done.Wait(250))
                {
                    return harvested ?? "";
                }
            }

            // UIA was busy (>250ms, e.g. Word reflowing a paste): return last known text for this window immediately.
            lock (_docCacheLock)
            {
                return (_docCacheHwnd == targetHwnd) ? (_docCacheText ?? "") : "";
            }
        }

        private static string HarvestDocumentTextCore(IntPtr targetHwnd, int targetPid, int maxChars)
        {
            AutomationElement doc = null;

            // Fast O(1) path: in Microsoft Word / Notepad, FocusedElement IS the Document surface (or a direct child).
            try
            {
                var focused = AutomationElement.FocusedElement;
                var cur = focused;
                for (int depth = 0; cur != null && depth < 4; depth++)
                {
                    int curPid = 0;
                    try { curPid = cur.Current.ProcessId; } catch { }
                    if (curPid != targetPid) break;
                    ControlType ct = null;
                    try { ct = cur.Current.ControlType; } catch { }
                    if (ct == ControlType.Document)
                    {
                        doc = cur;
                        break;
                    }
                    try { cur = TreeWalker.ControlViewWalker.GetParent(cur); }
                    catch { break; }
                }
            }
            catch { }

            // Fallback: find the Document control under targetHwnd if focus was on Ribbon/toolbar.
            if (doc == null)
            {
                var root = AutomationElement.FromHandle(targetHwnd);
                if (root == null) return "";
                var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document);
                doc = root.FindFirst(TreeScope.Descendants, cond);
                if (doc == null) return "";
            }

            try
            {
                if (doc.Current.IsPassword) return "";
            }
            catch { }

            object patObj;
            if (!doc.TryGetCurrentPattern(TextPattern.Pattern, out patObj)) return "";
            var tp = patObj as TextPattern;
            if (tp == null || tp.DocumentRange == null) return "";

            string raw = tp.DocumentRange.GetText(maxChars);
            if (string.IsNullOrWhiteSpace(raw)) return "";

            var sb = new StringBuilder(Math.Min(raw.Length, maxChars));
            int consecutiveNewlines = 0;
            for (int i = 0; i < raw.Length && sb.Length < maxChars; i++)
            {
                char ch = raw[i];
                if (ch == '\r')
                {
                    if (i + 1 < raw.Length && raw[i + 1] == '\n') i++;
                    consecutiveNewlines++;
                    if (consecutiveNewlines <= 2) sb.Append('\n');
                }
                else if (ch == '\n')
                {
                    consecutiveNewlines++;
                    if (consecutiveNewlines <= 2) sb.Append('\n');
                }
                else if (ch == '\t')
                {
                    consecutiveNewlines = 0;
                    sb.Append('\t');
                }
                else if (!char.IsControl(ch))
                {
                    consecutiveNewlines = 0;
                    sb.Append(ch);
                }
            }
            return sb.ToString().Trim();
        }
    }
}
