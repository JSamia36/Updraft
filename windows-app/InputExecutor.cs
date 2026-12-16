using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FreefallWindows
{
    public sealed class ExecOutcome
    {
        public bool Ok;
        public string Error;
        public string Via = "noop";
        public string Detail = "";
        public string LocalNote = null;
        public Point? CursorPoint = null;
    }

    public sealed class ElementSnapshot
    {
        public string Role = "";
        public string Name = "";
        public Rectangle ScreenBounds;
        public bool Enabled = true;
        public int Pid;

        public Point Center
        {
            get { return new Point(ScreenBounds.Left + ScreenBounds.Width / 2, ScreenBounds.Top + ScreenBounds.Height / 2); }
        }
    }

    public sealed class ElementTableEntry
    {
        public int N;
        public string Role = "";
        public string Title;
        public string Label;
        public string Id;
        public string Value;
        public bool Enabled = true;
        public bool Actionable;
        public int X;
        public int Y;
        public int W;
        public int H;
        public ElementSnapshot Snapshot;
        public AutomationElement Element;

        public Dictionary<string, object> ToWireDict(bool includeN)
        {
            var d = new Dictionary<string, object>
            {
                { "role", Role ?? "unknown" },
                { "x", X },
                { "y", Y },
                { "w", W },
                { "h", H }
            };
            if (includeN && N > 0) d["n"] = N;
            if (!string.IsNullOrEmpty(Title)) d["title"] = Title;
            if (!string.IsNullOrEmpty(Label)) d["label"] = Label;
            if (!string.IsNullOrEmpty(Id)) d["id"] = Id;
            if (!string.IsNullOrEmpty(Value)) d["value"] = Value;
            if (!Enabled) d["enabled"] = false;
            return d;
        }

        public bool WireEquals(ElementTableEntry other)
        {
            if (other == null) return false;
            return N == other.N &&
                   X == other.X && Y == other.Y && W == other.W && H == other.H &&
                   Enabled == other.Enabled &&
                   string.Equals(Role, other.Role, StringComparison.Ordinal) &&
                   string.Equals(Title, other.Title, StringComparison.Ordinal) &&
                   string.Equals(Label, other.Label, StringComparison.Ordinal) &&
                   string.Equals(Id, other.Id, StringComparison.Ordinal) &&
                   string.Equals(Value, other.Value, StringComparison.Ordinal);
        }
    }

    public sealed class ElementTableSnapshot
    {
        public string TableId = "";
        public uint FrameSeq;
        public int FrameWidth;
        public int FrameHeight;
        public bool Truncated;
        public List<ElementTableEntry> Entries = new List<ElementTableEntry>();

        public ElementTableEntry Find(int n)
        {
            if (n <= 0 || Entries == null) return null;
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].N == n) return Entries[i];
            }
            return null;
        }

        public bool SameEntriesAs(ElementTableSnapshot other)
        {
            if (other == null) return false;
            if (FrameWidth != other.FrameWidth || FrameHeight != other.FrameHeight) return false;
            if (Entries.Count != other.Entries.Count) return false;
            for (int i = 0; i < Entries.Count; i++)
            {
                if (!Entries[i].WireEquals(other.Entries[i])) return false;
            }
            return true;
        }
    }

    public sealed class TypingStep
    {
        public bool IsUnicode;
        public ushort Vk;
        public bool Shift;
        public bool Ctrl;
        public bool Alt;
        public string UnicodeText;
        public char SourceChar;
    }

    public sealed class InputExecutor
    {
        private static readonly int OwnPid = Process.GetCurrentProcess().Id;
        private static int _mouseInjectingDepth;
        private static int _keyInjectingDepth;
        private static long _lastMouseInjectedTimestamp;
        private static long _lastKeyInjectedTimestamp;

        private readonly ScreenCapturer _capturer;
        private readonly OverlayForm _overlay;
        private readonly HashSet<string> _heldKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _heldMouse = null;
        private readonly object _heldLock = new object();

        private readonly object _tableLock = new object();
        private readonly Dictionary<string, ElementTableSnapshot> _tables = new Dictionary<string, ElementTableSnapshot>();
        private readonly Queue<string> _tableOrder = new Queue<string>();
        private ElementTableSnapshot _latestTable;

        /// <summary>
        /// Pacing profile: "careful" | "normal" | "fast".
        /// </summary>
        public string Speed = "normal";

        /// <summary>
        /// Handle of Freefall's own MainForm popover so Drive clicks never accidentally click Freefall
        /// unless AllowOwnWindowClick is explicitly enabled.
        /// </summary>
        public IntPtr OwnWindowHandle = IntPtr.Zero;
        public bool AllowOwnWindowClick = false;
        public bool RestoreExternalFocus = true;

        public static bool IsInjecting
        {
            get { return Thread.VolatileRead(ref _mouseInjectingDepth) > 0 || Thread.VolatileRead(ref _keyInjectingDepth) > 0; }
        }

        public static bool IsMouseInjectingOrGrace(int graceMs)
        {
            if (Thread.VolatileRead(ref _mouseInjectingDepth) > 0) return true;
            return IsTimestampWithinMs(Interlocked.Read(ref _lastMouseInjectedTimestamp), graceMs);
        }

        public static bool IsKeyInjectingOrGrace(int graceMs)
        {
            if (Thread.VolatileRead(ref _keyInjectingDepth) > 0) return true;
            return IsTimestampWithinMs(Interlocked.Read(ref _lastKeyInjectedTimestamp), graceMs);
        }

        public static bool IsInjectingOrGrace(int graceMs)
        {
            return IsMouseInjectingOrGrace(graceMs) || IsKeyInjectingOrGrace(graceMs);
        }

        private static bool IsTimestampWithinMs(long stamp, int graceMs)
        {
            if (stamp <= 0 || graceMs <= 0) return false;
            long now = Stopwatch.GetTimestamp();
            long elapsedTicks = now - stamp;
            if (elapsedTicks < 0) return false;
            double elapsedMs = elapsedTicks * 1000.0 / Stopwatch.Frequency;
            return elapsedMs <= graceMs;
        }

        private static void BeginMouseInjection()
        {
            Interlocked.Increment(ref _mouseInjectingDepth);
            Interlocked.Exchange(ref _lastMouseInjectedTimestamp, Stopwatch.GetTimestamp());
        }

        private static void EndMouseInjection()
        {
            Interlocked.Exchange(ref _lastMouseInjectedTimestamp, Stopwatch.GetTimestamp());
            Interlocked.Decrement(ref _mouseInjectingDepth);
        }

        private static void BeginKeyInjection()
        {
            Interlocked.Increment(ref _keyInjectingDepth);
            Interlocked.Exchange(ref _lastKeyInjectedTimestamp, Stopwatch.GetTimestamp());
        }

        private static void EndKeyInjection()
        {
            Interlocked.Exchange(ref _lastKeyInjectedTimestamp, Stopwatch.GetTimestamp());
            Interlocked.Decrement(ref _keyInjectingDepth);
        }

        /// <summary>
        /// Optional step-by-step Guide hooks. When set and executing in `guide` mode,
        /// marks are staged into the interactive GuideWalkthrough instead of dumping all
        /// steps onto the screen at once.
        /// </summary>
        public Action<ScreenMark, Point?> GuideMarkHandler;
        public Func<bool> GuideClearHandler;

        /// <summary>
        /// Live action feedback fired during Drive, Background, and Dry-run actions for HUD
        /// click ripples, drag trails, and live action pill labels.
        /// Args: (friendly short action label, primary screen point or null, optional drag end point or null).
        /// </summary>
        public event Action<string, Point?, Point?> ActionVisualized;

        /// <summary>
        /// Fired when the brain executes `switch_display N` (-1 for All Monitors combined, or 1..N).
        /// </summary>
        public event Action<int> DisplaySwitched;

        /// <summary>
        /// Fired when the brain emits an Updraft Board interactive chalkboard command (`wb_*`).
        /// Always read-only visual; executes in ALL modes with zero mouse/keyboard injection.
        /// </summary>
        public event Action<WhiteboardCommand> WhiteboardCommandReceived;

        private static readonly Dictionary<string, ushort> VkMap = BuildVkMap();
        private static readonly HashSet<ushort> ExtendedVks = new HashSet<ushort>
        {
            0x2D, 0x2E, 0x24, 0x23, 0x21, 0x22, 0x25, 0x26, 0x27, 0x28, 0x90, 0x2C, 0x91, 0x5B, 0x5C, 0xA3, 0xA5, 0x6F
        };

        private static readonly HashSet<string> GuideAllowedVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "say", "done", "note", "task", "wait", "inspect", "switch_display", "point", "circle", "arrow", "highlight", "clear",
            "wb_open", "wb_clear", "wb_clarify", "wb_text", "wb_ellipse", "wb_box", "wb_arrow", "wb_line", "wb_plot"
        };

        private static readonly HashSet<string> PrimaryActionableRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "button", "edit", "combobox", "tabitem", "menuitem", "hyperlink", "checkbox", "radiobutton", "listitem"
        };

        private static readonly HashSet<string> ActionableRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "button", "edit", "checkbox", "radiobutton", "combobox", "hyperlink", "menuitem",
            "tabitem", "listitem", "treeitem", "slider", "spinner", "splitbutton", "dataitem", "document"
        };

        private static readonly HashSet<string> ValuePreviewRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "edit", "combobox", "document", "spinner", "slider", "dataitem"
        };

        private static readonly HashSet<string> TogglePreviewRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "checkbox", "radiobutton"
        };

        private static readonly HashSet<string> TextRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "edit", "document", "combobox"
        };

        private static readonly Dictionary<string, string> KnownWindowsApps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "chrome", "chrome.exe" },
            { "google chrome", "chrome.exe" },
            { "edge", "msedge.exe" },
            { "microsoft edge", "msedge.exe" },
            { "firefox", "firefox.exe" },
            { "mozilla firefox", "firefox.exe" },
            { "vscode", "Code.exe" },
            { "vs code", "Code.exe" },
            { "visual studio code", "Code.exe" },
            { "code", "Code.exe" },
            { "notepad", "notepad.exe" },
            { "wordpad", "wordpad.exe" },
            { "calculator", "calc.exe" },
            { "calc", "calc.exe" },
            { "terminal", "wt.exe" },
            { "windows terminal", "wt.exe" },
            { "powershell", "powershell.exe" },
            { "cmd", "cmd.exe" },
            { "command prompt", "cmd.exe" },
            { "explorer", "explorer.exe" },
            { "file explorer", "explorer.exe" },
            { "word", "WINWORD.EXE" },
            { "microsoft word", "WINWORD.EXE" },
            { "ms word", "WINWORD.EXE" },
            { "winword", "WINWORD.EXE" },
            { "excel", "EXCEL.EXE" },
            { "microsoft excel", "EXCEL.EXE" },
            { "ms excel", "EXCEL.EXE" },
            { "powerpoint", "POWERPNT.EXE" },
            { "microsoft powerpoint", "POWERPNT.EXE" },
            { "ms powerpoint", "POWERPNT.EXE" },
            { "ppt", "POWERPNT.EXE" },
            { "powerpnt", "POWERPNT.EXE" },
            { "outlook", "OUTLOOK.EXE" },
            { "microsoft outlook", "OUTLOOK.EXE" },
            { "ms outlook", "OUTLOOK.EXE" },
            { "olk", "olk.exe" },
            { "onenote", "ONENOTE.EXE" },
            { "microsoft onenote", "ONENOTE.EXE" },
            { "paint", "mspaint.exe" },
            { "mspaint", "mspaint.exe" },
            { "microsoft paint", "mspaint.exe" },
            { "settings", "ms-settings:" },
            { "task manager", "taskmgr.exe" },
            { "spotify", "Spotify.exe" },
            { "slack", "slack.exe" },
            { "discord", "Discord.exe" },
            { "teams", "ms-teams.exe" },
            { "microsoft teams", "ms-teams.exe" },
            { "davinci", "Resolve.exe" },
            { "davinci resolve", "Resolve.exe" },
            { "resolve", "Resolve.exe" },
            { "premiere", "Adobe Premiere Pro.exe" },
            { "premiere pro", "Adobe Premiere Pro.exe" },
            { "adobe premiere", "Adobe Premiere Pro.exe" },
            { "adobe premiere pro", "Adobe Premiere Pro.exe" },
            { "after effects", "AfterFX.exe" },
            { "adobe after effects", "AfterFX.exe" },
            { "photoshop", "Photoshop.exe" },
            { "adobe photoshop", "Photoshop.exe" },
            { "capcut", "CapCut.exe" },
            { "clipchamp", "clipchamp.exe" },
            { "microsoft clipchamp", "clipchamp.exe" },
            { "obs", "obs64.exe" },
            { "obs studio", "obs64.exe" },
            { "blender", "blender.exe" },
            { "audacity", "audacity.exe" },
            { "vlc", "vlc.exe" },
            { "antigravity", "Antigravity.exe" },
            { "codex", "Codex.exe" },
            { "claude", "Claude.exe" },
            { "cursor", "Cursor.exe" },
            { "notion", "Notion.exe" },
            { "figma", "Figma.exe" }
        };

        public InputExecutor(ScreenCapturer capturer, OverlayForm overlay)
        {
            _capturer = capturer;
            _overlay = overlay;
        }

        private double SpeedFactor()
        {
            if (string.Equals(Speed, "fast", StringComparison.OrdinalIgnoreCase)) return 0.45;
            if (string.Equals(Speed, "careful", StringComparison.OrdinalIgnoreCase)) return 2.2;
            return 1.0;
        }

        private void PaceSleep(int baseMs)
        {
            int ms = Math.Max(1, (int)Math.Round(baseMs * SpeedFactor()));
            Thread.Sleep(ms);
        }

        private void EmitActionVisualized(string label, Point? primary, Point? secondary)
        {
            var ev = ActionVisualized;
            if (ev == null || string.IsNullOrEmpty(label)) return;
            try
            {
                ev(label, primary, secondary);
            }
            catch { }
        }

        private void FlyBuddyForAction(Point target)
        {
            if (_overlay != null && _overlay.Buddy != null)
            {
                _overlay.Buddy.FlyTo(target, false);
            }
            if (string.Equals(Speed, "fast", StringComparison.OrdinalIgnoreCase))
            {
                Thread.Sleep(10);
            }
            else if (string.Equals(Speed, "careful", StringComparison.OrdinalIgnoreCase))
            {
                Thread.Sleep(220);
            }
            else
            {
                Thread.Sleep(75);
            }
        }

        public void RegisterElementTable(ElementTableSnapshot table)
        {
            if (table == null || string.IsNullOrEmpty(table.TableId)) return;
            lock (_tableLock)
            {
                _tables[table.TableId] = table;
                _tableOrder.Enqueue(table.TableId);
                _latestTable = table;
                while (_tableOrder.Count > 8)
                {
                    string old = _tableOrder.Dequeue();
                    _tables.Remove(old);
                }
            }
        }

        public ElementTableSnapshot LookupElementTable(string tableId)
        {
            lock (_tableLock)
            {
                if (!string.IsNullOrEmpty(tableId))
                {
                    ElementTableSnapshot snap;
                    if (_tables.TryGetValue(tableId, out snap)) return snap;
                    return null;
                }
                return _latestTable;
            }
        }

        public void ClearElementTables()
        {
            lock (_tableLock)
            {
                _tables.Clear();
                _tableOrder.Clear();
                _latestTable = null;
            }
        }

        public string[] HeldKeyList()
        {
            lock (_heldLock)
            {
                var arr = new string[_heldKeys.Count];
                _heldKeys.CopyTo(arr);
                return arr;
            }
        }

        public bool HasHeldInput
        {
            get
            {
                lock (_heldLock)
                {
                    return _heldMouse != null || _heldKeys.Count > 0;
                }
            }
        }

        public string[] ReleaseAllHeld()
        {
            var released = new List<string>();
            lock (_heldLock)
            {
                if (_heldMouse != null)
                {
                    PostMouseButton(_heldMouse, false);
                    released.Add("mouse:" + _heldMouse);
                    _heldMouse = null;
                }
                foreach (string k in _heldKeys)
                {
                    ushort vk;
                    if (VkMap.TryGetValue(k, out vk))
                    {
                        PostVk(vk, true);
                    }
                    released.Add(k);
                }
                _heldKeys.Clear();
            }
            return released.ToArray();
        }

        public static bool TryExtractTargetPoint(string line, out Point framePt)
        {
            framePt = Point.Empty;
            string trimmed = (line ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed)) return false;
            string verb, rest;
            SplitVerb(trimmed, out verb, out rest);
            if (verb == "click" || verb == "double" || verb == "move" || verb == "drag" || verb == "scroll")
            {
                if (rest.StartsWith("#")) return false;
                int[] n = ParseInts(rest, 2);
                if (n != null)
                {
                    framePt = new Point(n[0], n[1]);
                    return true;
                }
            }
            return false;
        }

        public static bool TryExtractWaitMs(string line, out int waitMs)
        {
            waitMs = 0;
            string trimmed = (line ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed)) return false;
            string verb, rest;
            SplitVerb(trimmed, out verb, out rest);
            if (verb == "wait")
            {
                int ms;
                if (int.TryParse(rest.Trim(), out ms))
                {
                    waitMs = Math.Max(0, Math.Min(10000, ms));
                    return true;
                }
            }
            return false;
        }

        public ExecOutcome Execute(string line, string mode, uint frameSeq, bool driveConsent)
        {
            return Execute(line, mode, frameSeq, driveConsent, null, null, null);
        }

        public ExecOutcome Execute(string line, string mode, uint frameSeq, bool driveConsent, ElementTableSnapshot elementTable)
        {
            return Execute(line, mode, frameSeq, driveConsent, elementTable, null, null);
        }

        public ExecOutcome Execute(string line, string mode, uint frameSeq, bool driveConsent, ElementTableSnapshot elementTable, string structuredVerb, Dictionary<string, object> structuredArgs)
        {
            string trimmed = (line ?? "").Trim();
            string verb;
            string rest;
            if (!string.IsNullOrWhiteSpace(structuredVerb))
            {
                verb = structuredVerb.Trim().ToLowerInvariant();
                string dummy;
                SplitVerb(trimmed, out dummy, out rest);
            }
            else
            {
                if (string.IsNullOrEmpty(trimmed))
                {
                    return new ExecOutcome { Ok = true, Via = "noop" };
                }
                SplitVerb(trimmed, out verb, out rest);
            }

            if (verb == "ink")
            {
                SplitVerb(rest, out verb, out rest);
            }

            // Updraft Board (`wb_*`) visual commands are read-only and execute in ALL modes.
            if (verb.StartsWith("wb_", StringComparison.OrdinalIgnoreCase))
            {
                WhiteboardCommand wbCmd = ParseWhiteboardCommand(verb, rest, structuredArgs);
                if (wbCmd == null)
                {
                    return new ExecOutcome { Ok = false, Error = "bad_command", Via = "noop" };
                }
                var wbEv = WhiteboardCommandReceived;
                if (wbEv != null)
                {
                    try { wbEv(wbCmd); } catch { }
                }
                return new ExecOutcome { Ok = true, Via = "noop", Detail = verb };
            }

            // Hard client-side Guide mode barrier: never acts.
            if (mode == "guide" && !GuideAllowedVerbs.Contains(verb))
            {
                return new ExecOutcome { Ok = false, Error = "guide_mode" };
            }

            // Element commands: press #N, click #N, type #N "text", focus #N, point #N ["label"]
            if (verb == "focus" || ((verb == "press" || verb == "click" || verb == "type" || verb == "point") && rest.StartsWith("#")))
            {
                return ExecuteElementCommand(verb, rest, mode, frameSeq, driveConsent, elementTable);
            }

            // Non-acting / visual verbs work in every mode.
            if (verb == "say" || verb == "done" || verb == "note" || verb == "task")
            {
                return new ExecOutcome { Ok = true, Via = "noop" };
            }
            if (verb == "switch_display")
            {
                int n;
                if (!int.TryParse((rest ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) || n < 0 || n > 16)
                {
                    return new ExecOutcome { Ok = false, Error = "bad_command" };
                }
                int target = (n == 0) ? -1 : n;
                if (_capturer != null)
                {
                    _capturer.PinDisplayForNextFrames(target, 45.0);
                    if (target > 0)
                    {
                        _capturer.LastExternalDisplayId = target;
                    }
                }
                var swEv = DisplaySwitched;
                if (swEv != null)
                {
                    try { swEv(target); } catch { }
                }
                return new ExecOutcome
                {
                    Ok = true,
                    Via = "noop",
                    Detail = "switched display to " + (target == -1 ? "all" : target.ToString(CultureInfo.InvariantCulture))
                };
            }
            if (verb == "inspect")
            {
                int[] n = ParseInts(rest, 4);
                if (n != null && n[2] > 0 && n[3] > 0)
                {
                    Rectangle r = _capturer.FrameRectToScreen(frameSeq, n[0], n[1], n[2], n[3]);
                    if (_overlay != null)
                    {
                        _overlay.AddInspectMark(r, 1200);
                    }
                    Point focus = new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
                    return new ExecOutcome { Ok = true, Via = "noop", Detail = "inspect " + r, CursorPoint = focus };
                }
                return new ExecOutcome { Ok = true, Via = "noop" };
            }
            if (verb == "wait")
            {
                int ms;
                if (int.TryParse(rest.Trim(), out ms))
                {
                    Thread.Sleep(Math.Max(0, Math.Min(10000, ms)));
                }
                return new ExecOutcome { Ok = true, Via = "noop" };
            }
            if (verb == "clear")
            {
                var clearHandler = (mode == "guide") ? GuideClearHandler : null;
                if (clearHandler != null)
                {
                    if (clearHandler()) _overlay.ClearAiMarks();
                }
                else
                {
                    _overlay.ClearAiMarks();
                }
                return new ExecOutcome { Ok = true, Via = "noop", Detail = "cleared marks" };
            }
            if (verb == "highlight")
            {
                int[] n = ParseInts(rest, 4);
                if (n == null) return new ExecOutcome { Ok = false, Error = "bad_command" };
                if (n[2] < 4 && n[3] < 4)
                {
                    // Ignore degenerate 1x1-style bogus highlight boxes
                    return new ExecOutcome { Ok = true, Via = "noop", Detail = "ignored tiny highlight" };
                }
                Rectangle r = _capturer.FrameRectToScreen(frameSeq, n[0], n[1], n[2], n[3]);
                Point focus = ComputeHighlightFocusPoint(r);
                EmitVisualMark(mode, new ScreenMark
                {
                    Kind = MarkKind.Highlight,
                    Rect = r,
                    Color = FreefallTheme.Yellow
                }, focus);
                return new ExecOutcome { Ok = true, Via = "noop", Detail = "highlight " + r, CursorPoint = focus };
            }
            if (verb == "circle")
            {
                int[] n = ParseInts(rest, 3);
                if (n == null) return new ExecOutcome { Ok = false, Error = "bad_command" };
                Point c = _capturer.FrameToScreen(frameSeq, n[0], n[1]);
                int rad = Math.Max(12, (int)Math.Round(n[2] * _capturer.FrameScaleX(frameSeq)));
                Point focus = ComputeCircleFocusPoint(c, rad);
                EmitVisualMark(mode, new ScreenMark
                {
                    Kind = MarkKind.Circle,
                    P1 = c,
                    Radius = rad,
                    Color = FreefallTheme.Canopy
                }, focus);
                return new ExecOutcome { Ok = true, Via = "noop", Detail = "circle " + c, CursorPoint = focus };
            }
            if (verb == "arrow")
            {
                int[] n = ParseInts(rest, 4);
                if (n == null) return new ExecOutcome { Ok = false, Error = "bad_command" };
                Point p1 = _capturer.FrameToScreen(frameSeq, n[0], n[1]);
                Point p2 = _capturer.FrameToScreen(frameSeq, n[2], n[3]);
                EmitVisualMark(mode, new ScreenMark
                {
                    Kind = MarkKind.Arrow,
                    P1 = p1,
                    P2 = p2,
                    Color = FreefallTheme.Canopy
                }, p2);
                return new ExecOutcome { Ok = true, Via = "noop", Detail = "arrow", CursorPoint = p2 };
            }
            if (verb == "point")
            {
                var m = Regex.Match(rest, @"^(-?\d+(?:\.\d+)?)[\s,]+(-?\d+(?:\.\d+)?)(.*)$");
                if (!m.Success) return new ExecOutcome { Ok = false, Error = "bad_command" };
                double fx = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double fy = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                string lbl = Unquote(m.Groups[3].Value.Trim());
                Point p = _capturer.FrameToScreen(frameSeq, fx, fy);
                EmitVisualMark(mode, new ScreenMark
                {
                    Kind = MarkKind.Point,
                    P1 = p,
                    Label = lbl,
                    Color = FreefallTheme.Canopy
                }, p);
                return new ExecOutcome { Ok = true, Via = "noop", Detail = "point " + lbl, CursorPoint = p };
            }

            // Dry-run mode: visualize target on screen and post nothing.
            if (mode == "dry-run")
            {
                VisualizeDryRun(verb, rest, frameSeq);
                return new ExecOutcome { Ok = true, Via = "dry-run", Detail = trimmed };
            }

            // `open "App Name"` works in both Background and Drive modes.
            if (verb == "open")
            {
                string target = Unquote(rest);
                return ExecuteOpen(target);
            }

            // Background mode: UI Automation first for clicks/types when possible;
            // Drive mode requires explicit user consent.
            if (mode == "drive" && !driveConsent)
            {
                return new ExecOutcome { Ok = false, Error = "drive_consent_required" };
            }

            if (mode == "background")
            {
                var bg = TryBackgroundUia(verb, rest, frameSeq);
                if (bg != null) return bg;
                if (!driveConsent)
                {
                    string bgErr;
                    if (verb == "type")
                    {
                        bgErr = "Background UIA cannot type into this app (no ValuePattern); enable Drive mode to type directly";
                    }
                    else if (verb == "click" || verb == "double")
                    {
                        bgErr = "Background UIA cannot click this target directly (no InvokePattern); enable Drive mode to click directly";
                    }
                    else
                    {
                        bgErr = "Background mode cannot execute '" + verb + "' directly; enable Drive mode";
                    }
                    return new ExecOutcome
                    {
                        Ok = false,
                        Error = bgErr
                    };
                }
            }

            // Drive mode (or authorized fallback): live Win32 SendInput tagged with OUR_TAG.
            return ExecuteSendInput(verb, rest, frameSeq);
        }

        private ExecOutcome ExecuteElementCommand(string verb, string rest, string mode, uint frameSeq, bool driveConsent, ElementTableSnapshot providedTable)
        {
            var m = Regex.Match(rest, @"^#(\d{1,6})(.*)$");
            if (!m.Success)
            {
                return new ExecOutcome { Ok = false, Error = "bad_command" };
            }
            int elemN;
            if (!int.TryParse(m.Groups[1].Value, out elemN) || elemN <= 0 || elemN > 100000)
            {
                return new ExecOutcome { Ok = false, Error = "bad_command" };
            }
            string tail = m.Groups[2].Value.Trim();

            ElementTableSnapshot table = providedTable;
            if (table == null && _capturer != null)
            {
                UiElementRef harvestedRef;
                if (_capturer.TryGetUiElement(elemN, out harvestedRef) && harvestedRef != null)
                {
                    return ExecuteUiElementRefCommand(verb, elemN, tail, mode, driveConsent, harvestedRef);
                }
            }
            if (table == null)
            {
                table = LookupElementTable(null);
            }
            if (table == null)
            {
                return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element table unavailable" };
            }
            ElementTableEntry entry = table.Find(elemN);
            if (entry == null || entry.Snapshot == null || entry.Element == null)
            {
                return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " not in table" };
            }

            if (_capturer.IsPrivateMode)
            {
                if (_capturer.BoundTargetPid <= 0)
                {
                    return new ExecOutcome { Ok = false, Error = "no_target_app" };
                }
                if (entry.Snapshot.Pid != _capturer.BoundTargetPid)
                {
                    return new ExecOutcome { Ok = false, Error = "off_target_element" };
                }
            }

            // Live UIA re-verification before acting on #N.
            ElementSnapshot liveSnap;
            string drift = VerifyElementLive(entry.Snapshot, entry.Element, out liveSnap);
            if (drift != null)
            {
                if (drift == "off_target_element")
                {
                    return new ExecOutcome { Ok = false, Error = "off_target_element" };
                }
                return new ExecOutcome { Ok = false, Error = "stale_target", Detail = drift };
            }

            Point center = liveSnap.Center;
            if (verb == "point")
            {
                string label = Unquote(tail.TrimStart(':').Trim());
                bool hasBounds = liveSnap.ScreenBounds.Width > 2 && liveSnap.ScreenBounds.Height > 2;
                Point focus = hasBounds ? ComputeHighlightFocusPoint(liveSnap.ScreenBounds) : center;
                EmitVisualMark(mode, new ScreenMark
                {
                    Kind = MarkKind.Point,
                    P1 = center,
                    Label = label,
                    Color = FreefallTheme.Canopy
                }, focus);
                if (hasBounds)
                {
                    EmitVisualMark(mode, new ScreenMark
                    {
                        Kind = MarkKind.Highlight,
                        Rect = liveSnap.ScreenBounds,
                        Color = FreefallTheme.Canopy
                    }, focus);
                }
                return new ExecOutcome { Ok = true, Via = "noop", Detail = "point #" + elemN, CursorPoint = focus };
            }

            if (verb != "focus" && !liveSnap.Enabled)
            {
                return new ExecOutcome { Ok = false, Error = "element_disabled" };
            }

            if (mode == "dry-run")
            {
                _overlay.Buddy.FlyTo(center, false);
                _overlay.AddMark(new ScreenMark
                {
                    Kind = MarkKind.DryRun,
                    P1 = center,
                    Label = verb + " #" + elemN,
                    ExpiresAt = DateTime.UtcNow.AddSeconds(6)
                });
                EmitActionVisualized("Preview \u00B7 " + FriendlyVerbLabel(verb) + " #" + elemN, center, null);
                return new ExecOutcome { Ok = true, Via = "dry-run", Detail = verb + " #" + elemN, CursorPoint = center };
            }

            if (mode == "drive" && !driveConsent)
            {
                return new ExecOutcome { Ok = false, Error = "drive_consent_required" };
            }

            if (verb == "focus")
            {
                if (TryFocusElement(entry.Element))
                {
                    EmitActionVisualized("Focus", center, null);
                    return new ExecOutcome { Ok = true, Via = "ax-focus", CursorPoint = center };
                }
                return FallbackClickAtScreenPoint(center, mode, driveConsent);
            }

            if (verb == "press" || verb == "click")
            {
                if (TextRoles.Contains(liveSnap.Role))
                {
                    if (TryFocusElement(entry.Element))
                    {
                        EmitActionVisualized("Focus", center, null);
                        return new ExecOutcome { Ok = true, Via = "ax-focus", CursorPoint = center };
                    }
                }
                else
                {
                    var uiaRes = TryInvokeElement(entry.Element, center);
                    if (uiaRes != null)
                    {
                        EmitActionVisualized("Click", center, null);
                        return uiaRes;
                    }
                }
                return FallbackClickAtScreenPoint(center, mode, driveConsent);
            }

            if (verb == "type")
            {
                string rawText = tail;
                if (rawText.StartsWith(":")) rawText = rawText.Substring(1).Trim();
                string text = Unquote(rawText);
                if (string.IsNullOrEmpty(text))
                {
                    return new ExecOutcome { Ok = false, Error = "bad_command" };
                }

                bool focused = TryFocusElement(entry.Element);
                try
                {
                    object pat;
                    if (!entry.Element.Current.IsPassword && entry.Element.TryGetCurrentPattern(ValuePattern.Pattern, out pat))
                    {
                        var vp = (ValuePattern)pat;
                        if (!vp.Current.IsReadOnly)
                        {
                            vp.SetValue(text);
                            EmitActionVisualized(FormatTypeActionLabel(text), center, null);
                            return new ExecOutcome { Ok = true, Via = "ax-value", CursorPoint = center };
                        }
                    }
                }
                catch { }

                if (mode != "drive" && !driveConsent)
                {
                    return new ExecOutcome { Ok = false, Error = "Background UIA could not type into #" + elemN };
                }

                if (!focused)
                {
                    var clickOut = FallbackClickAtScreenPoint(center, "drive", driveConsent);
                    if (!clickOut.Ok) return clickOut;
                    PaceSleep(40);
                }

                // In Private mode, verify the target app is frontmost before posting key events.
                if (_capturer.IsPrivateMode)
                {
                    int fgPid;
                    string fgName;
                    if (!Win32.ForegroundWindowInfo(out fgPid, out fgName) || fgPid != _capturer.BoundTargetPid)
                    {
                        var clickOut = FallbackClickAtScreenPoint(center, "drive", driveConsent);
                        if (!clickOut.Ok) return clickOut;
                        bool becameFront = false;
                        for (int i = 0; i < 20; i++)
                        {
                            Thread.Sleep(25);
                            if (Win32.ForegroundWindowInfo(out fgPid, out fgName) && fgPid == _capturer.BoundTargetPid)
                            {
                                becameFront = true;
                                break;
                            }
                        }
                        if (!becameFront)
                        {
                            return new ExecOutcome { Ok = false, Error = "off_target_element", LocalNote = "Target app is not frontmost" };
                        }
                    }
                }

                EmitActionVisualized(FormatTypeActionLabel(text), center, null);
                PostUnicodePaced(text);
                return new ExecOutcome { Ok = true, Via = "hid-events", CursorPoint = center };
            }

            return new ExecOutcome { Ok = false, Error = "bad_command" };
        }

        private ExecOutcome ExecuteUiElementRefCommand(string verb, int elemN, string tail, string mode, bool driveConsent, UiElementRef uiRef)
        {
            if (uiRef == null || uiRef.AutomationElement == null)
            {
                return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " unavailable" };
            }

            AutomationElement el = uiRef.AutomationElement;
            int livePid;
            bool enabled;
            bool isPassword;
            Rectangle liveBounds = uiRef.GlobalRect;
            Point center = uiRef.ScreenCenterPx;

            try
            {
                livePid = el.Current.ProcessId;
                if (livePid == OwnPid)
                {
                    return new ExecOutcome { Ok = false, Error = "off_target_element", Detail = "element belongs to Updraft" };
                }
                if (_capturer != null && _capturer.IsPrivateMode)
                {
                    if (_capturer.BoundTargetPid <= 0)
                    {
                        return new ExecOutcome { Ok = false, Error = "no_target_app" };
                    }
                    if (livePid != _capturer.BoundTargetPid)
                    {
                        return new ExecOutcome { Ok = false, Error = "off_target_element" };
                    }
                }
                if (uiRef.ProcessId > 0 && livePid != uiRef.ProcessId)
                {
                    return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " process changed" };
                }
                if (el.Current.IsOffscreen)
                {
                    return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " is offscreen" };
                }

                enabled = el.Current.IsEnabled;
                isPassword = el.Current.IsPassword;

                var rect = el.Current.BoundingRectangle;
                if (!rect.IsEmpty &&
                    !double.IsNaN(rect.Left) && !double.IsNaN(rect.Top) &&
                    !double.IsNaN(rect.Width) && !double.IsNaN(rect.Height) &&
                    rect.Width >= 2.0 && rect.Height >= 2.0)
                {
                    liveBounds = new Rectangle(
                        (int)Math.Round(rect.Left),
                        (int)Math.Round(rect.Top),
                        (int)Math.Round(rect.Width),
                        (int)Math.Round(rect.Height));
                    center = new Point(liveBounds.Left + liveBounds.Width / 2, liveBounds.Top + liveBounds.Height / 2);
                }
            }
            catch (ElementNotAvailableException)
            {
                return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " is no longer available" };
            }
            catch
            {
                return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " became unavailable" };
            }

            if (verb == "point")
            {
                string label = Unquote(tail.TrimStart(':').Trim());
                bool hasBounds = liveBounds.Width > 2 && liveBounds.Height > 2;
                EmitVisualMark(mode, new ScreenMark
                {
                    Kind = MarkKind.Point,
                    P1 = center,
                    Label = label,
                    Color = FreefallTheme.Canopy
                }, center);
                if (hasBounds)
                {
                    EmitVisualMark(mode, new ScreenMark
                    {
                        Kind = MarkKind.Highlight,
                        Rect = liveBounds,
                        Color = FreefallTheme.Canopy
                    }, center);
                }
                return new ExecOutcome { Ok = true, Via = "noop", Detail = "point #" + elemN, CursorPoint = center };
            }

            if (verb != "focus" && !enabled)
            {
                return new ExecOutcome { Ok = false, Error = "element_disabled" };
            }

            if (mode == "dry-run")
            {
                if (_overlay != null)
                {
                    if (_overlay.Buddy != null) _overlay.Buddy.FlyTo(center, false);
                    _overlay.AddMark(new ScreenMark
                    {
                        Kind = MarkKind.DryRun,
                        P1 = center,
                        Label = verb + " #" + elemN,
                        ExpiresAt = DateTime.UtcNow.AddSeconds(6)
                    });
                }
                EmitActionVisualized("Preview \u00B7 " + FriendlyVerbLabel(verb) + " #" + elemN, center, null);
                return new ExecOutcome { Ok = true, Via = "dry-run", Detail = verb + " #" + elemN, CursorPoint = center };
            }

            if (mode == "drive" && !driveConsent)
            {
                return new ExecOutcome { Ok = false, Error = "drive_consent_required" };
            }

            if (verb == "focus")
            {
                bool staleFocus;
                if (TryFocusElementStrict(el, out staleFocus))
                {
                    EmitActionVisualized("Focus", center, null);
                    return new ExecOutcome { Ok = true, Via = "ax-focus", CursorPoint = center };
                }
                if (staleFocus)
                {
                    return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " went stale during focus" };
                }
                return FallbackClickAtScreenPoint(center, mode, driveConsent);
            }

            if (verb == "press" || verb == "click")
            {
                bool staleInvoke;
                ExecOutcome invoked = TryInvokeElementStrict(el, center, out staleInvoke);
                if (staleInvoke)
                {
                    return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " went stale during press" };
                }
                if (invoked != null)
                {
                    EmitActionVisualized("Click", center, null);
                    return invoked;
                }
                return FallbackClickAtScreenPoint(center, mode, driveConsent);
            }

            if (verb == "type")
            {
                string rawText = tail;
                if (rawText.StartsWith(":")) rawText = rawText.Substring(1).Trim();
                string text = Unquote(rawText);
                if (string.IsNullOrEmpty(text))
                {
                    return new ExecOutcome { Ok = false, Error = "bad_command" };
                }

                bool staleFocus;
                bool focused = TryFocusElementStrict(el, out staleFocus);
                if (staleFocus)
                {
                    return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " went stale before typing" };
                }

                if (mode == "background")
                {
                    try
                    {
                        object pat;
                        if (!isPassword && el.TryGetCurrentPattern(ValuePattern.Pattern, out pat))
                        {
                            var vp = (ValuePattern)pat;
                            if (!vp.Current.IsReadOnly)
                            {
                                vp.SetValue(text);
                                EmitActionVisualized(FormatTypeActionLabel(text), center, null);
                                return new ExecOutcome { Ok = true, Via = "ax-value", CursorPoint = center };
                            }
                        }
                    }
                    catch (ElementNotAvailableException)
                    {
                        return new ExecOutcome { Ok = false, Error = "stale_target", Detail = "element #" + elemN + " went stale during type" };
                    }
                    catch { }

                    if (!driveConsent)
                    {
                        return new ExecOutcome { Ok = false, Error = "Background UIA could not type into #" + elemN };
                    }
                }

                int fgPid = 0;
                string fgName = null;
                bool targetIsForeground = Win32.ForegroundWindowInfo(out fgPid, out fgName) && fgPid == livePid;
                if (!focused || !targetIsForeground)
                {
                    var clickOut = FallbackClickAtScreenPoint(center, "drive", driveConsent);
                    if (!clickOut.Ok) return clickOut;
                    PaceSleep(45);
                }

                if (_capturer != null && _capturer.IsPrivateMode)
                {
                    if (!Win32.ForegroundWindowInfo(out fgPid, out fgName) || fgPid != _capturer.BoundTargetPid)
                    {
                        bool becameFront = false;
                        for (int i = 0; i < 16; i++)
                        {
                            Thread.Sleep(25);
                            if (Win32.ForegroundWindowInfo(out fgPid, out fgName) && fgPid == _capturer.BoundTargetPid)
                            {
                                becameFront = true;
                                break;
                            }
                        }
                        if (!becameFront)
                        {
                            return new ExecOutcome { Ok = false, Error = "off_target_element", LocalNote = "Target app is not frontmost" };
                        }
                    }
                }

                if (text.Length >= 80 || text.IndexOf('\n') >= 0)
                {
                    ExecOutcome pasteOut = ExecutePaste(text);
                    if (pasteOut.Ok)
                    {
                        pasteOut.CursorPoint = center;
                        return pasteOut;
                    }
                }

                EmitActionVisualized(FormatTypeActionLabel(text), center, null);
                PostUnicodePaced(text);
                return new ExecOutcome { Ok = true, Via = "hid-events", CursorPoint = center };
            }

            return new ExecOutcome { Ok = false, Error = "bad_command" };
        }

        private static bool TryFocusElementStrict(AutomationElement el, out bool isStale)
        {
            isStale = false;
            if (el == null) return false;
            try
            {
                if (el.Current.IsKeyboardFocusable)
                {
                    el.SetFocus();
                    return true;
                }
            }
            catch (ElementNotAvailableException)
            {
                isStale = true;
            }
            catch { }
            return false;
        }

        private static ExecOutcome TryInvokeElementStrict(AutomationElement el, Point center, out bool isStale)
        {
            isStale = false;
            if (el == null) return null;
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out pat))
                {
                    ((InvokePattern)pat).Invoke();
                    return new ExecOutcome { Ok = true, Via = "ax-press", CursorPoint = center };
                }
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pat))
                {
                    ((SelectionItemPattern)pat).Select();
                    return new ExecOutcome { Ok = true, Via = "ax-press", CursorPoint = center };
                }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out pat))
                {
                    ((TogglePattern)pat).Toggle();
                    return new ExecOutcome { Ok = true, Via = "ax-press", CursorPoint = center };
                }
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out pat))
                {
                    var ep = (ExpandCollapsePattern)pat;
                    if (ep.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) ep.Expand();
                    else ep.Collapse();
                    return new ExecOutcome { Ok = true, Via = "ax-press", CursorPoint = center };
                }
            }
            catch (ElementNotAvailableException)
            {
                isStale = true;
            }
            catch { }
            return null;
        }

        private ExecOutcome FallbackClickAtScreenPoint(Point screenPt, string mode, bool driveConsent)
        {
            if (mode == "background" && !driveConsent)
            {
                return new ExecOutcome
                {
                    Ok = false,
                    Error = "Background UIA could not invoke element directly; switch to Drive mode"
                };
            }
            if (_capturer.IsPrivateMode)
            {
                string blocker;
                if (!_capturer.IsTargetWindowAt(screenPt, out blocker))
                {
                    return new ExecOutcome
                    {
                        Ok = false,
                        Error = "off_target_app",
                        LocalNote = blocker != null ? ("Blocked by " + blocker) : "Point is outside target app window"
                    };
                }
            }
            var ownBlocked = CheckOwnWindowClickTarget(screenPt);
            if (ownBlocked != null) return ownBlocked;
            EmitActionVisualized("Click", screenPt, null);
            FlyBuddyForAction(screenPt);
            PostMouseMove(screenPt.X, screenPt.Y);
            PaceSleep(25);
            PostMouseButton("left", true);
            PaceSleep(30);
            PostMouseButton("left", false);
            PaceSleep(20);
            return new ExecOutcome { Ok = true, Via = "hid-events", CursorPoint = screenPt };
        }

        private static bool TryFocusElement(AutomationElement el)
        {
            try
            {
                if (el != null && el.Current.IsKeyboardFocusable)
                {
                    el.SetFocus();
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static ExecOutcome TryInvokeElement(AutomationElement el, Point center)
        {
            if (el == null) return null;
            try
            {
                object pat;
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out pat))
                {
                    ((InvokePattern)pat).Invoke();
                    return new ExecOutcome { Ok = true, Via = "ax-press", CursorPoint = center };
                }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out pat))
                {
                    ((TogglePattern)pat).Toggle();
                    return new ExecOutcome { Ok = true, Via = "ax-press", CursorPoint = center };
                }
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pat))
                {
                    ((SelectionItemPattern)pat).Select();
                    return new ExecOutcome { Ok = true, Via = "ax-press", CursorPoint = center };
                }
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out pat))
                {
                    var ep = (ExpandCollapsePattern)pat;
                    if (ep.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) ep.Expand();
                    else ep.Collapse();
                    return new ExecOutcome { Ok = true, Via = "ax-press", CursorPoint = center };
                }
            }
            catch { }
            return null;
        }

        private static string VerifyElementLive(ElementSnapshot expected, AutomationElement el, out ElementSnapshot live)
        {
            live = null;
            if (el == null || expected == null) return "element gone";
            try
            {
                if (el.Current.IsOffscreen) return "element offscreen";
                int pid = el.Current.ProcessId;
                if (pid != expected.Pid) return "off_target_element";

                string role = NormalizeControlRole(el.Current.ControlType);
                if (!string.Equals(role, expected.Role, StringComparison.Ordinal)) return "role changed";

                string name = ComposeElementIdentityName(el);
                if (!string.Equals(name, expected.Name, StringComparison.Ordinal)) return "label changed";

                var rect = el.Current.BoundingRectangle;
                if (rect.IsEmpty || rect.Width < 2 || rect.Height < 2) return "frame unknown";

                var bounds = new Rectangle(
                    (int)Math.Round(rect.Left),
                    (int)Math.Round(rect.Top),
                    (int)Math.Round(rect.Width),
                    (int)Math.Round(rect.Height));

                if (Math.Abs(bounds.X - expected.ScreenBounds.X) > 2 ||
                    Math.Abs(bounds.Y - expected.ScreenBounds.Y) > 2 ||
                    Math.Abs(bounds.Width - expected.ScreenBounds.Width) > 2 ||
                    Math.Abs(bounds.Height - expected.ScreenBounds.Height) > 2)
                {
                    return "frame changed";
                }

                live = new ElementSnapshot
                {
                    Role = role,
                    Name = name,
                    ScreenBounds = bounds,
                    Enabled = el.Current.IsEnabled,
                    Pid = pid
                };
                return null;
            }
            catch
            {
                return "element gone";
            }
        }

        private static string NormalizeControlRole(ControlType ct)
        {
            if (ct == null || string.IsNullOrEmpty(ct.ProgrammaticName)) return "unknown";
            return ct.ProgrammaticName.Replace("ControlType.", "").ToLowerInvariant();
        }

        private static string ComposeElementIdentityName(AutomationElement el)
        {
            string name = (el.Current.Name ?? "").Trim();
            string help = (el.Current.HelpText ?? "").Trim();
            string autoId = (el.Current.AutomationId ?? "").Trim();
            return name + "\u001F" + help + "\u001F" + autoId;
        }

        private static double GetDisplayScaleForPoint(Point pt)
        {
            try
            {
                var displays = Win32.ListDisplays();
                for (int i = 0; i < displays.Count; i++)
                {
                    var d = displays[i];
                    if (pt.X >= d.X && pt.Y >= d.Y && pt.X < d.X + d.Width && pt.Y < d.Y + d.Height)
                    {
                        return Math.Max(1.0, Math.Min(3.0, d.Scale));
                    }
                }
            }
            catch { }
            return 1.0;
        }

        private static int ClampInt(int val, int min, int max)
        {
            if (max < min) return min;
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        /// <summary>
        /// Computes a non-overlapping focus point for the Drop cursor outside a highlighted rectangle,
        /// preferring the left gutter, then right edge, then above, then below.
        /// </summary>
        public static Point ComputeHighlightFocusPoint(Rectangle r)
        {
            Rectangle work = Screen.FromRectangle(r).WorkingArea;
            Point mid = new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
            double scale = GetDisplayScaleForPoint(mid);
            return ComputeHighlightFocusPoint(r, work, scale);
        }

        public static Point ComputeHighlightFocusPoint(Rectangle r, Rectangle work, double scale)
        {
            double s = Math.Max(1.0, Math.Min(3.0, scale));
            int dropSize = (int)Math.Round(24.0 * s);
            int halfDrop = (int)Math.Round(11.0 * s);
            int gutterClear = (int)Math.Round(36.0 * s);
            int leftOffset = (int)Math.Round(28.0 * s);
            int rightOffset = (int)Math.Round(12.0 * s);
            int topOffset = (int)Math.Round(28.0 * s);
            int bottomOffset = (int)Math.Round(12.0 * s);
            int margin = (int)Math.Round(8.0 * s);

            int midY = ClampInt(r.Top + r.Height / 2 - halfDrop, work.Top + margin, work.Bottom - dropSize - margin);

            if (r.Left - gutterClear >= work.Left)
            {
                return new Point(r.Left - leftOffset, midY);
            }
            if (r.Right + gutterClear <= work.Right)
            {
                return new Point(r.Right + rightOffset, midY);
            }

            int topLeftX = ClampInt(r.Left + (int)Math.Round(8.0 * s), work.Left + margin, work.Right - dropSize - margin);
            if (r.Top - gutterClear >= work.Top)
            {
                return new Point(topLeftX, r.Top - topOffset);
            }
            int belowY = ClampInt(r.Bottom + bottomOffset, work.Top + margin, work.Bottom - dropSize - margin);
            return new Point(topLeftX, belowY);
        }

        /// <summary>
        /// Computes a non-overlapping focus point for the Drop cursor on the outer rim of a circle mark.
        /// </summary>
        public static Point ComputeCircleFocusPoint(Point center, int radius)
        {
            Rectangle work = Screen.FromPoint(center).WorkingArea;
            double scale = GetDisplayScaleForPoint(center);
            return ComputeCircleFocusPoint(center, radius, work, scale);
        }

        public static Point ComputeCircleFocusPoint(Point center, int radius, Rectangle work, double scale)
        {
            double s = Math.Max(1.0, Math.Min(3.0, scale));
            int rad = Math.Max(12, radius);
            int dropSize = (int)Math.Round(24.0 * s);
            int halfDrop = (int)Math.Round(11.0 * s);
            int rimClear = (int)Math.Round(34.0 * s);
            int leftOffset = (int)Math.Round(28.0 * s);
            int rightOffset = (int)Math.Round(12.0 * s);
            int margin = (int)Math.Round(8.0 * s);

            int cy = ClampInt(center.Y - halfDrop, work.Top + margin, work.Bottom - dropSize - margin);
            if (center.X - rad - rimClear >= work.Left)
            {
                return new Point(center.X - rad - leftOffset, cy);
            }
            if (center.X + rad + rimClear <= work.Right)
            {
                return new Point(center.X + rad + rightOffset, cy);
            }

            int cx = ClampInt(center.X - halfDrop, work.Left + margin, work.Right - dropSize - margin);
            if (center.Y - rad - rimClear >= work.Top)
            {
                return new Point(cx, center.Y - rad - leftOffset);
            }
            int belowY = ClampInt(center.Y + rad + rightOffset, work.Top + margin, work.Bottom - dropSize - margin);
            return new Point(cx, belowY);
        }

        private void EmitVisualMark(string mode, ScreenMark mark, Point focus)
        {
            var handler = (mode == "guide") ? GuideMarkHandler : null;
            if (handler != null)
            {
                handler(mark, focus);
                return;
            }
            _overlay.Buddy.FlyTo(focus, true);
            _overlay.AddMark(mark);
        }

        private void VisualizeDryRun(string verb, string rest, uint frameSeq)
        {
            if (verb == "drag")
            {
                int[] n4 = ParseInts(rest, 4);
                if (n4 != null)
                {
                    Point p1 = _capturer.FrameToScreen(frameSeq, n4[0], n4[1]);
                    Point p2 = _capturer.FrameToScreen(frameSeq, n4[2], n4[3]);
                    if (_overlay != null)
                    {
                        if (_overlay.Buddy != null) _overlay.Buddy.FlyTo(p1, false);
                        _overlay.AddMark(new ScreenMark
                        {
                            Kind = MarkKind.DryRun,
                            P1 = p1,
                            Label = "drag " + n4[0] + "," + n4[1] + " \u2192 " + n4[2] + "," + n4[3],
                            ExpiresAt = DateTime.UtcNow.AddSeconds(6)
                        });
                    }
                    EmitActionVisualized("Preview \u00B7 Drag", p1, p2);
                    return;
                }
            }
            if (verb == "click" || verb == "double" || verb == "move" || verb == "scroll" || verb == "drag")
            {
                int[] n = ParseInts(rest, 2);
                if (n != null)
                {
                    Point p = _capturer.FrameToScreen(frameSeq, n[0], n[1]);
                    if (_overlay != null)
                    {
                        if (_overlay.Buddy != null) _overlay.Buddy.FlyTo(p, false);
                        _overlay.AddMark(new ScreenMark
                        {
                            Kind = MarkKind.DryRun,
                            P1 = p,
                            Label = verb + " " + n[0] + "," + n[1],
                            ExpiresAt = DateTime.UtcNow.AddSeconds(6)
                        });
                    }
                    EmitActionVisualized("Preview \u00B7 " + FriendlyVerbLabel(verb), p, null);
                }
                return;
            }
            if (verb == "press")
            {
                EmitActionVisualized("Preview \u00B7 " + FormatShortcutActionLabel(rest), null, null);
            }
            else if (verb == "type")
            {
                EmitActionVisualized("Preview \u00B7 " + FormatTypeActionLabel(Unquote(rest)), null, null);
            }
            else if (verb == "paste")
            {
                EmitActionVisualized("Preview \u00B7 " + FormatPasteActionLabel(Unquote(rest)), null, null);
            }
            else if (verb == "open")
            {
                string target = Unquote(rest);
                EmitActionVisualized("Preview \u00B7 Open" + (string.IsNullOrEmpty(target) ? "" : (" " + target)), null, null);
            }
            else if (verb == "hold" || verb == "release")
            {
                EmitActionVisualized("Preview \u00B7 " + FriendlyVerbLabel(verb), null, null);
            }
        }

        private ExecOutcome TryBackgroundUia(string verb, string rest, uint frameSeq)
        {
            if (verb == "click" || verb == "double")
            {
                int[] n = ParseInts(rest, 2);
                if (n == null) return null;
                Point screenPt = _capturer.FrameToScreen(frameSeq, n[0], n[1]);
                if (_capturer.IsPrivateMode)
                {
                    string blocker;
                    if (!_capturer.IsTargetWindowAt(screenPt, out blocker))
                    {
                        return new ExecOutcome
                        {
                            Ok = false,
                            Error = "off_target_app",
                            LocalNote = blocker != null ? ("Blocked by " + blocker) : "Point is outside target app window"
                        };
                    }
                }
                try
                {
                    var el = AutomationElement.FromPoint(new System.Windows.Point(screenPt.X, screenPt.Y));
                    if (el == null) return null;
                    if (_capturer.IsPrivateMode && _capturer.BoundTargetPid > 0 && el.Current.ProcessId != _capturer.BoundTargetPid)
                    {
                        return new ExecOutcome { Ok = false, Error = "off_target_app" };
                    }
                    var invoked = TryInvokeElement(el, screenPt);
                    if (invoked != null)
                    {
                        EmitActionVisualized(verb == "double" ? "Double-click" : "Click", screenPt, null);
                        return invoked;
                    }
                    if (TryFocusElement(el))
                    {
                        EmitActionVisualized("Focus", screenPt, null);
                        return new ExecOutcome { Ok = true, Via = "ax-focus", CursorPoint = screenPt };
                    }
                }
                catch { }
                return null;
            }
            if (verb == "type")
            {
                EnsureExternalFocusIfOwnForeground();
                string text = Unquote(rest);
                try
                {
                    var focused = AutomationElement.FocusedElement;
                    if (focused != null)
                    {
                        int focusedPid = focused.Current.ProcessId;
                        if (focusedPid == OwnPid)
                        {
                            return null;
                        }
                        if (_capturer.IsPrivateMode && _capturer.BoundTargetPid > 0 && focusedPid != _capturer.BoundTargetPid)
                        {
                            return new ExecOutcome { Ok = false, Error = "off_target_app" };
                        }
                        object pat;
                        if (!focused.Current.IsPassword && focused.TryGetCurrentPattern(ValuePattern.Pattern, out pat))
                        {
                            var vp = (ValuePattern)pat;
                            if (!vp.Current.IsReadOnly)
                            {
                                vp.SetValue(text);
                                EmitActionVisualized(FormatTypeActionLabel(text), null, null);
                                return new ExecOutcome { Ok = true, Via = "ax-value" };
                            }
                        }
                    }
                }
                catch { }
                return null;
            }
            return null;
        }

        private static readonly Dictionary<string, string[]> CanonicalAppStems = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "excel", new[] { "EXCEL" } },
            { "microsoft excel", new[] { "EXCEL" } },
            { "ms excel", new[] { "EXCEL" } },
            { "excel.exe", new[] { "EXCEL" } },
            { "word", new[] { "WINWORD" } },
            { "microsoft word", new[] { "WINWORD" } },
            { "ms word", new[] { "WINWORD" } },
            { "winword", new[] { "WINWORD" } },
            { "winword.exe", new[] { "WINWORD" } },
            { "powerpoint", new[] { "POWERPNT" } },
            { "microsoft powerpoint", new[] { "POWERPNT" } },
            { "ms powerpoint", new[] { "POWERPNT" } },
            { "ppt", new[] { "POWERPNT" } },
            { "powerpnt", new[] { "POWERPNT" } },
            { "powerpnt.exe", new[] { "POWERPNT" } },
            { "outlook", new[] { "OUTLOOK", "olk" } },
            { "microsoft outlook", new[] { "OUTLOOK", "olk" } },
            { "ms outlook", new[] { "OUTLOOK", "olk" } },
            { "olk", new[] { "olk", "OUTLOOK" } },
            { "olk.exe", new[] { "olk", "OUTLOOK" } },
            { "outlook.exe", new[] { "OUTLOOK", "olk" } },
            { "onenote", new[] { "ONENOTE" } },
            { "microsoft onenote", new[] { "ONENOTE" } },
            { "edge", new[] { "msedge" } },
            { "microsoft edge", new[] { "msedge" } },
            { "msedge", new[] { "msedge" } },
            { "msedge.exe", new[] { "msedge" } },
            { "chrome", new[] { "chrome" } },
            { "google chrome", new[] { "chrome" } },
            { "chrome.exe", new[] { "chrome" } },
            { "firefox", new[] { "firefox" } },
            { "mozilla firefox", new[] { "firefox" } },
            { "vs code", new[] { "Code" } },
            { "vscode", new[] { "Code" } },
            { "visual studio code", new[] { "Code" } },
            { "code", new[] { "Code" } },
            { "davinci", new[] { "Resolve" } },
            { "davinci resolve", new[] { "Resolve" } },
            { "resolve", new[] { "Resolve" } },
            { "notepad", new[] { "Notepad" } },
            { "notepad.exe", new[] { "Notepad" } },
            { "wordpad", new[] { "wordpad" } },
            { "terminal", new[] { "WindowsTerminal", "wt" } },
            { "windows terminal", new[] { "WindowsTerminal", "wt" } },
            { "wt", new[] { "WindowsTerminal", "wt" } },
            { "powershell", new[] { "powershell", "pwsh", "WindowsTerminal" } },
            { "cmd", new[] { "cmd", "WindowsTerminal" } },
            { "command prompt", new[] { "cmd", "WindowsTerminal" } },
            { "explorer", new[] { "explorer" } },
            { "file explorer", new[] { "explorer" } },
            { "calculator", new[] { "CalculatorApp", "Calculator" } },
            { "calc", new[] { "CalculatorApp", "Calculator" } },
            { "paint", new[] { "mspaint", "Paint" } },
            { "mspaint", new[] { "mspaint", "Paint" } },
            { "microsoft paint", new[] { "mspaint", "Paint" } },
            { "settings", new[] { "SystemSettings", "Settings" } },
            { "task manager", new[] { "Taskmgr" } },
            { "taskmgr", new[] { "Taskmgr" } },
            { "spotify", new[] { "Spotify" } },
            { "slack", new[] { "slack" } },
            { "discord", new[] { "Discord" } },
            { "teams", new[] { "ms-teams", "Teams" } },
            { "microsoft teams", new[] { "ms-teams", "Teams" } },
            { "premiere", new[] { "Adobe Premiere Pro" } },
            { "premiere pro", new[] { "Adobe Premiere Pro" } },
            { "adobe premiere", new[] { "Adobe Premiere Pro" } },
            { "adobe premiere pro", new[] { "Adobe Premiere Pro" } },
            { "after effects", new[] { "AfterFX" } },
            { "adobe after effects", new[] { "AfterFX" } },
            { "photoshop", new[] { "Photoshop" } },
            { "adobe photoshop", new[] { "Photoshop" } },
            { "capcut", new[] { "CapCut" } },
            { "clipchamp", new[] { "Clipchamp" } },
            { "microsoft clipchamp", new[] { "Clipchamp" } },
            { "obs", new[] { "obs64" } },
            { "obs studio", new[] { "obs64" } },
            { "blender", new[] { "blender" } },
            { "audacity", new[] { "Audacity" } },
            { "vlc", new[] { "vlc" } },
            { "antigravity", new[] { "Antigravity" } },
            { "codex", new[] { "Codex" } },
            { "claude", new[] { "Claude" } },
            { "cursor", new[] { "Cursor" } },
            { "notion", new[] { "Notion" } },
            { "figma", new[] { "Figma" } }
        };

        private sealed class ShortcutEntry
        {
            public string Stem;
            public string FullPath;
        }

        private sealed class StartAppEntry
        {
            public string Name;
            public string AppId;
        }

        private static readonly object _launcherCacheLock = new object();
        private static List<ShortcutEntry> _cachedStartMenuShortcuts;
        private static long _cachedStartMenuTicks;
        private static List<StartAppEntry> _cachedAppsFolderEntries;
        private static long _cachedAppsFolderTicks;
        private const int LauncherCacheTtlSeconds = 60;

        public static string[] ResolveCanonicalAppStems(string name)
        {
            string clean = (name ?? "").Trim();
            if (string.IsNullOrEmpty(clean)) return new string[0];

            var stems = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] mapped;
            if (CanonicalAppStems.TryGetValue(clean, out mapped) && mapped != null)
            {
                for (int i = 0; i < mapped.Length; i++)
                {
                    if (!string.IsNullOrEmpty(mapped[i]) && seen.Add(mapped[i]))
                    {
                        stems.Add(mapped[i]);
                    }
                }
            }

            string knownExe;
            if (KnownWindowsApps.TryGetValue(clean, out knownExe) &&
                !string.IsNullOrEmpty(knownExe) &&
                !knownExe.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) &&
                !knownExe.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                string exeStem = "";
                try
                {
                    exeStem = Path.GetFileNameWithoutExtension(knownExe) ?? "";
                }
                catch { }
                if (!string.IsNullOrEmpty(exeStem) && seen.Add(exeStem))
                {
                    stems.Add(exeStem);
                }
            }

            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && clean.Length > 4)
            {
                string rawStem = clean.Substring(0, clean.Length - 4);
                if (!string.IsNullOrEmpty(rawStem) && seen.Add(rawStem))
                {
                    stems.Add(rawStem);
                }
            }

            if (seen.Add(clean))
            {
                stems.Add(clean);
            }
            return stems.ToArray();
        }

        private IntPtr FindExistingAppWindow(string cleanName, string extraStem)
        {
            string[] stems = ResolveCanonicalAppStems(cleanName);
            for (int i = 0; i < stems.Length; i++)
            {
                IntPtr found = Win32.FindAppWindow(stems[i]);
                if (found != IntPtr.Zero) return found;
            }
            if (!string.IsNullOrEmpty(extraStem))
            {
                IntPtr found = Win32.FindAppWindow(extraStem);
                if (found != IntPtr.Zero) return found;
            }
            return IntPtr.Zero;
        }

        private void FocusAndPinAppWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            Win32.FocusWindow(hwnd);
            Win32.RecordExternalWindow(hwnd, OwnPid);
            int dispId = Win32.DisplayIdForWindow(hwnd);
            if (dispId > 0 && _capturer != null)
            {
                _capturer.LastExternalDisplayId = dispId;
                _capturer.PinDisplayForNextFrames(dispId, 4.0);
            }
        }

        private static Process StartResolvedTarget(string resolved)
        {
            if (string.IsNullOrWhiteSpace(resolved)) return null;

            ProcessStartInfo psi;
            if (resolved.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                psi = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + resolved + "\"",
                    UseShellExecute = true
                };
            }
            else
            {
                psi = new ProcessStartInfo
                {
                    FileName = resolved,
                    UseShellExecute = true
                };
                try
                {
                    if (!resolved.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(resolved))
                    {
                        string dir = Path.GetDirectoryName(resolved);
                        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        {
                            psi.WorkingDirectory = dir;
                        }
                    }
                }
                catch { }
            }
            return Process.Start(psi);
        }

        private ExecOutcome ExecuteOpen(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new ExecOutcome { Ok = false, Error = "open_not_found" };
            }
            string clean = name.Trim();

            if (_capturer != null && _capturer.IsPrivateMode)
            {
                string target = (_capturer.BoundTargetName ?? _capturer.PrivateApp ?? "").Trim();
                if (string.IsNullOrEmpty(target) ||
                    (clean.IndexOf(target, StringComparison.OrdinalIgnoreCase) < 0 &&
                     target.IndexOf(clean, StringComparison.OrdinalIgnoreCase) < 0))
                {
                    return new ExecOutcome { Ok = false, Error = "off_target_app" };
                }
            }

            // Special user folders
            string folderPath = ResolveKnownFolder(clean);
            if (folderPath != null && Directory.Exists(folderPath))
            {
                if (_capturer != null && _capturer.IsPrivateMode) return new ExecOutcome { Ok = false, Error = "off_target_app" };
                Process.Start(new ProcessStartInfo { FileName = folderPath, UseShellExecute = true });
                EmitActionVisualized("Open \u00B7 " + clean, null, null);
                return new ExecOutcome { Ok = true, Via = "hid-events", Detail = "opened folder " + folderPath };
            }

            // Step 1: Search existing running windows via Win32.FindAppWindow (skips MsoSplash & tiny windows).
            IntPtr existingHwnd = FindExistingAppWindow(clean, null);
            if (existingHwnd != IntPtr.Zero)
            {
                FocusAndPinAppWindow(existingHwnd);
                EmitActionVisualized("Open \u00B7 " + clean, null, null);
                return new ExecOutcome
                {
                    Ok = true,
                    Via = "hid-events",
                    Detail = "focused existing " + clean + " (already open)"
                };
            }

            // Step 2: Resolve via 5-Layer Universal Windows App Launcher and launch via ShellExecute.
            string resolved = ResolveLaunchTarget(clean);
            Process launched = null;
            string launchedTarget = resolved;
            bool started = false;
            try
            {
                launched = StartResolvedTarget(resolved);
                started = true;
            }
            catch
            {
                // Backup attempt via shell:AppsFolder AUMID if primary target failed (e.g. missing fallback exe)
                if (!resolved.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                {
                    string fallbackAppId = FindAppsFolderAppId(clean);
                    if (!string.IsNullOrEmpty(fallbackAppId))
                    {
                        try
                        {
                            launchedTarget = "shell:AppsFolder\\" + fallbackAppId;
                            launched = StartResolvedTarget(launchedTarget);
                            started = true;
                        }
                        catch { }
                    }
                }

                // Classic / New Outlook cross-fallback
                if (!started && (string.Equals(clean, "outlook", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(clean, "microsoft outlook", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(clean, "ms outlook", StringComparison.OrdinalIgnoreCase)))
                {
                    string alt = string.Equals(resolved, "olk.exe", StringComparison.OrdinalIgnoreCase) ? "OUTLOOK.EXE" : "olk.exe";
                    try
                    {
                        launchedTarget = alt;
                        launched = Process.Start(new ProcessStartInfo { FileName = alt, UseShellExecute = true });
                        started = true;
                    }
                    catch { }
                }

                if (!started)
                {
                    return new ExecOutcome { Ok = false, Error = "open_not_found" };
                }
            }

            bool wantsExplorer = string.Equals(clean, "explorer", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(clean, "file explorer", StringComparison.OrdinalIgnoreCase);
            string extraStem = null;
            try
            {
                if (!string.IsNullOrEmpty(launchedTarget) &&
                    launchedTarget.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    string stem = Path.GetFileNameWithoutExtension(launchedTarget);
                    if (!string.IsNullOrEmpty(stem) &&
                        (wantsExplorer || !string.Equals(stem, "explorer", StringComparison.OrdinalIgnoreCase)))
                    {
                        extraStem = stem;
                    }
                }
            }
            catch { }
            if (string.IsNullOrEmpty(extraStem) && launched != null)
            {
                try
                {
                    string pName = launched.ProcessName;
                    if (!string.IsNullOrEmpty(pName) &&
                        (wantsExplorer || !string.Equals(pName, "explorer", StringComparison.OrdinalIgnoreCase)))
                    {
                        extraStem = pName;
                    }
                }
                catch { }
            }

            // Step 3: Poll up to 6.0s (40 x 150ms) for the real main window (skipping MsoSplash!).
            IntPtr appearedHwnd = IntPtr.Zero;
            for (int step = 0; step < 40; step++)
            {
                Thread.Sleep(150);
                appearedHwnd = FindExistingAppWindow(clean, extraStem);
                if (appearedHwnd != IntPtr.Zero)
                {
                    FocusAndPinAppWindow(appearedHwnd);
                    if (Win32.GetRootWindow(Win32.GetForegroundWindow()) != Win32.GetRootWindow(appearedHwnd))
                    {
                        Thread.Sleep(100);
                        FocusAndPinAppWindow(appearedHwnd);
                    }
                    break;
                }
            }

            EmitActionVisualized("Open \u00B7 " + clean, null, null);
            return new ExecOutcome
            {
                Ok = true,
                Via = "hid-events",
                Detail = appearedHwnd != IntPtr.Zero
                    ? ("launched and focused " + launchedTarget)
                    : ("launched " + launchedTarget)
            };
        }

        /// <summary>
        /// 5-Layer Universal Windows App Launcher resolver:
        /// 1) Registry App Paths (HKCU + HKLM, 64-bit &amp; 32-bit) with File.Exists verification
        /// 2) Known Office / Creative / Dev / System install directories
        /// 3) Start Menu .lnk shortcut search (CommonPrograms + Programs, cached)
        /// 4) shell:AppsFolder AUMID lookup for Store/MSIX apps (COM + PowerShell fallback, cached)
        /// 5) Direct KnownWindowsApps / raw target fallback
        /// </summary>
        public static string ResolveLaunchTarget(string name)
        {
            string clean = (name ?? "").Trim();
            if (string.IsNullOrEmpty(clean)) return "";

            // Already a direct existing file path or Windows protocol/AppsFolder URI.
            try
            {
                if (File.Exists(clean)) return clean;
            }
            catch { }
            if (clean.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
                clean.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
            {
                return clean;
            }

            string knownDirect;
            if (KnownWindowsApps.TryGetValue(clean, out knownDirect) &&
                !string.IsNullOrEmpty(knownDirect) &&
                (knownDirect.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ||
                 knownDirect.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)))
            {
                return knownDirect;
            }

            // Layer 1: Registry App Paths (HKCU + HKLM).
            string[] candidateExes = GetCandidateExeNames(clean);
            for (int i = 0; i < candidateExes.Length; i++)
            {
                string regPath = LookupRegistryAppPath(candidateExes[i]);
                if (!string.IsNullOrEmpty(regPath)) return regPath;
            }

            // Layer 2: Known Office / Creative / Dev / System install directories.
            string knownDirPath = ProbeKnownInstallDirs(clean, candidateExes);
            if (!string.IsNullOrEmpty(knownDirPath)) return knownDirPath;

            // Layer 3: Start Menu .lnk search (cached).
            string lnkPath = FindStartMenuShortcut(clean);
            if (!string.IsNullOrEmpty(lnkPath)) return lnkPath;

            // Layer 4: shell:AppsFolder AUMID lookup for Store/MSIX apps (cached).
            string appId = FindAppsFolderAppId(clean);
            if (!string.IsNullOrEmpty(appId)) return "shell:AppsFolder\\" + appId;

            // Layer 5: Direct KnownWindowsApps / raw target fallback.
            if (!string.IsNullOrEmpty(knownDirect)) return knownDirect;
            return clean;
        }

        public static string ResolveKnownAppTarget(string name)
        {
            return ResolveLaunchTarget(name);
        }

        private static string[] GetCandidateExeNames(string clean)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<string> addExe = delegate(string exe)
            {
                if (string.IsNullOrWhiteSpace(exe)) return;
                string trimmed = exe.Trim();
                if (trimmed.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    trimmed = trimmed + ".exe";
                }
                if (seen.Add(trimmed)) list.Add(trimmed);
            };

            string low = clean.ToLowerInvariant();
            if (low == "word" || low == "microsoft word" || low == "ms word" || low == "winword" || low == "winword.exe")
            {
                addExe("WINWORD.EXE");
            }
            else if (low == "excel" || low == "microsoft excel" || low == "ms excel" || low == "excel.exe")
            {
                addExe("EXCEL.EXE");
            }
            else if (low == "powerpoint" || low == "microsoft powerpoint" || low == "ms powerpoint" || low == "ppt" || low == "powerpnt" || low == "powerpnt.exe")
            {
                addExe("POWERPNT.EXE");
            }
            else if (low == "outlook" || low == "microsoft outlook" || low == "ms outlook" || low == "outlook.exe")
            {
                addExe("OUTLOOK.EXE");
                addExe("olk.exe");
            }
            else if (low == "olk" || low == "olk.exe")
            {
                addExe("olk.exe");
                addExe("OUTLOOK.EXE");
            }
            else if (low == "onenote" || low == "microsoft onenote")
            {
                addExe("ONENOTE.EXE");
            }
            else if (low == "teams" || low == "microsoft teams")
            {
                addExe("ms-teams.exe");
                addExe("Teams.exe");
            }

            string mapped;
            if (KnownWindowsApps.TryGetValue(clean, out mapped) && !string.IsNullOrEmpty(mapped))
            {
                addExe(mapped);
            }

            string[] stems;
            if (CanonicalAppStems.TryGetValue(clean, out stems) && stems != null)
            {
                for (int i = 0; i < stems.Length; i++) addExe(stems[i]);
            }

            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                addExe(clean);
            }
            else if (clean.IndexOf(' ') < 0 && clean.IndexOf('\\') < 0 && clean.IndexOf('/') < 0)
            {
                addExe(clean);
            }

            return list.ToArray();
        }

        private static string LookupRegistryAppPath(string exeName)
        {
            if (string.IsNullOrWhiteSpace(exeName)) return null;
            string subPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName.Trim();

            string found = ReadAppPathFromHive(RegistryHive.CurrentUser, RegistryView.Registry64, subPath);
            if (!string.IsNullOrEmpty(found)) return found;
            found = ReadAppPathFromHive(RegistryHive.CurrentUser, RegistryView.Registry32, subPath);
            if (!string.IsNullOrEmpty(found)) return found;
            found = ReadAppPathFromHive(RegistryHive.LocalMachine, RegistryView.Registry64, subPath);
            if (!string.IsNullOrEmpty(found)) return found;
            found = ReadAppPathFromHive(RegistryHive.LocalMachine, RegistryView.Registry32, subPath);
            if (!string.IsNullOrEmpty(found)) return found;
            return null;
        }

        private static string ReadAppPathFromHive(RegistryHive hive, RegistryView view, string subPath)
        {
            try
            {
                using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (var key = baseKey.OpenSubKey(subPath, false))
                {
                    if (key == null) return null;
                    object raw = key.GetValue(null);
                    if (raw == null) return null;
                    string path = Convert.ToString(raw).Trim();
                    if (path.Length >= 2 && path[0] == '"' && path[path.Length - 1] == '"')
                    {
                        path = path.Substring(1, path.Length - 2).Trim();
                    }
                    if (string.IsNullOrEmpty(path)) return null;
                    path = Environment.ExpandEnvironmentVariables(path);
                    if (File.Exists(path)) return path;
                }
            }
            catch { }
            return null;
        }

        private static string ProbeKnownInstallDirs(string clean, string[] candidateExes)
        {
            string low = clean.ToLowerInvariant();
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

            // Office Click-to-Run & MSI install directories (Office16 / Office15, 64-bit & 32-bit)
            if (candidateExes != null)
            {
                string[] officeRoots = new[]
                {
                    Path.Combine(pf, @"Microsoft Office\root\Office16"),
                    Path.Combine(pf86, @"Microsoft Office\root\Office16"),
                    Path.Combine(pf, @"Microsoft Office\Office16"),
                    Path.Combine(pf86, @"Microsoft Office\Office16"),
                    Path.Combine(pf, @"Microsoft Office\root\Office15"),
                    Path.Combine(pf86, @"Microsoft Office\root\Office15"),
                    Path.Combine(pf, @"Microsoft Office\Office15")
                };
                for (int i = 0; i < candidateExes.Length; i++)
                {
                    string exe = candidateExes[i];
                    if (string.Equals(exe, "WINWORD.EXE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(exe, "EXCEL.EXE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(exe, "POWERPNT.EXE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(exe, "OUTLOOK.EXE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(exe, "ONENOTE.EXE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(exe, "MSACCESS.EXE", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(exe, "MSPUB.EXE", StringComparison.OrdinalIgnoreCase))
                    {
                        for (int r = 0; r < officeRoots.Length; r++)
                        {
                            string candidate = Path.Combine(officeRoots[r], exe);
                            try { if (File.Exists(candidate)) return candidate; } catch { }
                        }
                    }
                }
            }

            if (low == "chrome" || low == "google chrome")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
                    Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                    Path.Combine(localApp, @"Google\Chrome\Application\chrome.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "edge" || low == "microsoft edge")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                    Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "firefox" || low == "mozilla firefox")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(pf, @"Mozilla Firefox\firefox.exe"),
                    Path.Combine(pf86, @"Mozilla Firefox\firefox.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "vs code" || low == "vscode" || low == "visual studio code" || low == "code")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"Programs\Microsoft VS Code\Code.exe"),
                    Path.Combine(pf, @"Microsoft VS Code\Code.exe"),
                    Path.Combine(pf86, @"Microsoft VS Code\Code.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "davinci" || low == "davinci resolve" || low == "resolve")
            {
                string resolved = FirstExistingFile(new[]
                {
                    @"C:\Program Files\Blackmagic Design\DaVinci Resolve\Resolve.exe",
                    Path.Combine(pf, @"Blackmagic Design\DaVinci Resolve\Resolve.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "premiere" || low == "premiere pro" || low == "adobe premiere" || low == "adobe premiere pro")
            {
                string resolved = FindLatestGlobExe(Path.Combine(pf, "Adobe"), "Adobe Premiere Pro*", "Adobe Premiere Pro.exe");
                if (resolved != null) return resolved;
            }
            else if (low == "after effects" || low == "adobe after effects")
            {
                string resolved = FindLatestGlobExe(Path.Combine(pf, "Adobe"), "Adobe After Effects*", @"Support Files\AfterFX.exe");
                if (resolved != null) return resolved;
            }
            else if (low == "photoshop" || low == "adobe photoshop")
            {
                string resolved = FindLatestGlobExe(Path.Combine(pf, "Adobe"), "Adobe Photoshop*", "Photoshop.exe");
                if (resolved != null) return resolved;
            }
            else if (low == "capcut")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"CapCut\Apps\CapCut.exe"),
                    Path.Combine(pf, @"CapCut\CapCut.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "obs" || low == "obs studio")
            {
                string resolved = FirstExistingFile(new[]
                {
                    @"C:\Program Files\obs-studio\bin\64bit\obs64.exe",
                    Path.Combine(pf, @"obs-studio\bin\64bit\obs64.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "blender")
            {
                string resolved = FindLatestGlobExe(Path.Combine(pf, "Blender Foundation"), "Blender*", "blender.exe");
                if (resolved != null) return resolved;
            }
            else if (low == "audacity")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(pf, @"Audacity\Audacity.exe"),
                    Path.Combine(pf86, @"Audacity\Audacity.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "vlc")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(pf, @"VideoLAN\VLC\vlc.exe"),
                    Path.Combine(pf86, @"VideoLAN\VLC\vlc.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "spotify")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(appData, @"Spotify\Spotify.exe"),
                    Path.Combine(localApp, @"Microsoft\WindowsApps\Spotify.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "slack")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"slack\slack.exe"),
                    Path.Combine(pf, @"Slack\slack.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "discord")
            {
                string resolved = FindLatestGlobExe(Path.Combine(localApp, "Discord"), "app-*", "Discord.exe");
                if (resolved != null) return resolved;
            }
            else if (low == "antigravity")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"Programs\Antigravity\Antigravity.exe"),
                    Path.Combine(pf, @"Antigravity\Antigravity.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "codex")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"Programs\Codex\Codex.exe"),
                    Path.Combine(localApp, @"Programs\OpenAI Codex\Codex.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "claude")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"AnthropicClaude\claude.exe"),
                    Path.Combine(localApp, @"Programs\Claude\Claude.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "cursor")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"Programs\cursor\Cursor.exe"),
                    Path.Combine(pf, @"cursor\Cursor.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "notion")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"Programs\Notion\Notion.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "figma")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(localApp, @"Figma\Figma.exe")
                });
                if (resolved != null) return resolved;
            }
            else if (low == "wordpad")
            {
                string resolved = FirstExistingFile(new[]
                {
                    Path.Combine(pf, @"Windows NT\Accessories\wordpad.exe"),
                    Path.Combine(pf86, @"Windows NT\Accessories\wordpad.exe")
                });
                if (resolved != null) return resolved;
            }

            // Built-in Windows System32 & WindowsApps App Execution Aliases (notepad, calc, mspaint, wt, ms-teams, etc.)
            if (candidateExes != null)
            {
                string winAppsDir = Path.Combine(localApp, @"Microsoft\WindowsApps");
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                for (int i = 0; i < candidateExes.Length; i++)
                {
                    string exe = candidateExes[i];
                    string resolved = FirstExistingFile(new[]
                    {
                        Path.Combine(sys32, exe),
                        Path.Combine(winAppsDir, exe),
                        Path.Combine(winDir, exe)
                    });
                    if (resolved != null) return resolved;
                }
            }

            return null;
        }

        private static List<string> BuildAppSearchTerms(string clean)
        {
            var terms = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = delegate(string t)
            {
                if (string.IsNullOrWhiteSpace(t)) return;
                string v = t.Trim();
                if (seen.Add(v)) terms.Add(v);
            };

            add(clean);
            if (clean.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase) && clean.Length > 10)
            {
                add(clean.Substring(10));
            }
            else if (clean.StartsWith("MS ", StringComparison.OrdinalIgnoreCase) && clean.Length > 3)
            {
                add(clean.Substring(3));
            }
            else if (clean.StartsWith("Adobe ", StringComparison.OrdinalIgnoreCase) && clean.Length > 6)
            {
                add(clean.Substring(6));
            }
            else if (clean.StartsWith("Google ", StringComparison.OrdinalIgnoreCase) && clean.Length > 7)
            {
                add(clean.Substring(7));
            }

            string low = clean.ToLowerInvariant();
            if (low == "vs code" || low == "vscode" || low == "code") add("Visual Studio Code");
            else if (low == "davinci" || low == "resolve") add("DaVinci Resolve");
            else if (low == "calc") add("Calculator");
            else if (low == "mspaint") add("Paint");
            else if (low == "winword" || low == "winword.exe") { add("Word"); add("Microsoft Word"); }
            else if (low == "powerpnt" || low == "powerpnt.exe" || low == "ppt") { add("PowerPoint"); add("Microsoft PowerPoint"); }
            else if (low == "olk" || low == "olk.exe") add("Outlook");
            else if (low == "chrome") add("Google Chrome");
            else if (low == "edge") add("Microsoft Edge");
            else if (low == "firefox") add("Mozilla Firefox");
            else if (low == "obs") add("OBS Studio");
            else if (low == "wt" || low == "terminal") add("Windows Terminal");
            else if (low == "clipchamp") add("Microsoft Clipchamp");
            else if (low == "teams") add("Microsoft Teams");
            return terms;
        }

        private static bool IsAuxiliaryShortcutName(string candidateName, string rawQuery)
        {
            if (string.IsNullOrEmpty(candidateName)) return true;
            string[] badWords = new[] { "uninstall", "readme", "documentation", "license", "website", "release notes" };
            for (int i = 0; i < badWords.Length; i++)
            {
                if (candidateName.IndexOf(badWords[i], StringComparison.OrdinalIgnoreCase) >= 0 &&
                    (rawQuery == null || rawQuery.IndexOf(badWords[i], StringComparison.OrdinalIgnoreCase) < 0))
                {
                    return true;
                }
            }
            return false;
        }

        private static List<ShortcutEntry> GetStartMenuShortcutsCached()
        {
            long now = DateTime.UtcNow.Ticks;
            lock (_launcherCacheLock)
            {
                if (_cachedStartMenuShortcuts != null &&
                    (now - _cachedStartMenuTicks) < TimeSpan.TicksPerSecond * LauncherCacheTtlSeconds)
                {
                    return _cachedStartMenuShortcuts;
                }
            }

            var list = new List<ShortcutEntry>();
            string[] roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            };
            for (int i = 0; i < roots.Length; i++)
            {
                if (!string.IsNullOrEmpty(roots[i]) && Directory.Exists(roots[i]))
                {
                    CollectLnkFilesRecursive(roots[i], list);
                }
            }

            lock (_launcherCacheLock)
            {
                _cachedStartMenuShortcuts = list;
                _cachedStartMenuTicks = DateTime.UtcNow.Ticks;
            }
            return list;
        }

        private static void CollectLnkFilesRecursive(string dir, List<ShortcutEntry> dest)
        {
            try
            {
                string[] files = Directory.GetFiles(dir, "*.lnk");
                for (int i = 0; i < files.Length; i++)
                {
                    string stem = Path.GetFileNameWithoutExtension(files[i]);
                    if (!string.IsNullOrEmpty(stem))
                    {
                        dest.Add(new ShortcutEntry { Stem = stem, FullPath = files[i] });
                    }
                }
            }
            catch { }

            try
            {
                string[] subDirs = Directory.GetDirectories(dir);
                for (int i = 0; i < subDirs.Length; i++)
                {
                    CollectLnkFilesRecursive(subDirs[i], dest);
                }
            }
            catch { }
        }

        private static string FindStartMenuShortcut(string clean)
        {
            var shortcuts = GetStartMenuShortcutsCached();
            if (shortcuts == null || shortcuts.Count == 0) return null;

            List<string> terms = BuildAppSearchTerms(clean);

            // Pass 1: Exact stem match (e.g. "Word.lnk", "Excel.lnk", "DaVinci Resolve.lnk").
            for (int t = 0; t < terms.Count; t++)
            {
                for (int i = 0; i < shortcuts.Count; i++)
                {
                    if (string.Equals(shortcuts[i].Stem, terms[t], StringComparison.OrdinalIgnoreCase))
                    {
                        return shortcuts[i].FullPath;
                    }
                }
            }

            // Pass 2: Word-boundary match (prefer shortest non-auxiliary shortcut stem).
            string bestPath = null;
            int bestLen = int.MaxValue;
            for (int t = 0; t < terms.Count; t++)
            {
                string term = terms[t];
                if (term.Length < 2) continue;
                string pattern = @"\b" + Regex.Escape(term) + @"\b";
                for (int i = 0; i < shortcuts.Count; i++)
                {
                    string stem = shortcuts[i].Stem;
                    if (IsAuxiliaryShortcutName(stem, clean)) continue;
                    if (Regex.IsMatch(stem, pattern, RegexOptions.IgnoreCase))
                    {
                        if (stem.Length < bestLen)
                        {
                            bestLen = stem.Length;
                            bestPath = shortcuts[i].FullPath;
                        }
                    }
                }
                if (bestPath != null) return bestPath;
            }

            // Pass 3: Substring match (only for terms >= 4 chars, prefer shortest stem).
            for (int t = 0; t < terms.Count; t++)
            {
                string term = terms[t];
                if (term.Length < 4) continue;
                for (int i = 0; i < shortcuts.Count; i++)
                {
                    string stem = shortcuts[i].Stem;
                    if (IsAuxiliaryShortcutName(stem, clean)) continue;
                    if (stem.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (stem.Length < bestLen)
                        {
                            bestLen = stem.Length;
                            bestPath = shortcuts[i].FullPath;
                        }
                    }
                }
                if (bestPath != null) return bestPath;
            }

            return null;
        }

        private static List<StartAppEntry> GetAppsFolderEntriesCached()
        {
            long now = DateTime.UtcNow.Ticks;
            lock (_launcherCacheLock)
            {
                if (_cachedAppsFolderEntries != null &&
                    (now - _cachedAppsFolderTicks) < TimeSpan.TicksPerSecond * LauncherCacheTtlSeconds)
                {
                    return _cachedAppsFolderEntries;
                }
            }

            List<StartAppEntry> entries = QueryAppsFolderViaCom();
            if (entries == null || entries.Count == 0)
            {
                entries = QueryAppsFolderViaPowerShell();
            }
            if (entries == null)
            {
                entries = new List<StartAppEntry>();
            }

            lock (_launcherCacheLock)
            {
                _cachedAppsFolderEntries = entries;
                _cachedAppsFolderTicks = DateTime.UtcNow.Ticks;
            }
            return entries;
        }

        private static List<StartAppEntry> QueryAppsFolderViaCom()
        {
            List<StartAppEntry> result = null;
            var sta = new Thread(delegate()
            {
                object shell = null;
                object folder = null;
                object items = null;
                try
                {
                    Type shellType = Type.GetTypeFromProgID("Shell.Application");
                    if (shellType == null) return;
                    shell = Activator.CreateInstance(shellType);
                    if (shell == null) return;
                    folder = shellType.InvokeMember(
                        "NameSpace",
                        BindingFlags.InvokeMethod,
                        null,
                        shell,
                        new object[] { "shell:AppsFolder" }
                    );
                    if (folder == null) return;
                    items = folder.GetType().InvokeMember(
                        "Items",
                        BindingFlags.InvokeMethod,
                        null,
                        folder,
                        null
                    );
                    if (items == null) return;
                    var list = new List<StartAppEntry>();
                    var enumerable = items as IEnumerable;
                    if (enumerable != null)
                    {
                        foreach (object item in enumerable)
                        {
                            if (item == null) continue;
                            try
                            {
                                object nameObj = item.GetType().InvokeMember("Name", BindingFlags.GetProperty, null, item, null);
                                object pathObj = item.GetType().InvokeMember("Path", BindingFlags.GetProperty, null, item, null);
                                string itemName = nameObj != null ? Convert.ToString(nameObj).Trim() : "";
                                string itemPath = pathObj != null ? Convert.ToString(pathObj).Trim() : "";
                                if (!string.IsNullOrEmpty(itemName) && !string.IsNullOrEmpty(itemPath))
                                {
                                    list.Add(new StartAppEntry { Name = itemName, AppId = itemPath });
                                }
                            }
                            catch { }
                            finally
                            {
                                try { if (Marshal.IsComObject(item)) Marshal.ReleaseComObject(item); } catch { }
                            }
                        }
                    }
                    result = list;
                }
                catch { }
                finally
                {
                    try { if (items != null && Marshal.IsComObject(items)) Marshal.ReleaseComObject(items); } catch { }
                    try { if (folder != null && Marshal.IsComObject(folder)) Marshal.ReleaseComObject(folder); } catch { }
                    try { if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell); } catch { }
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.IsBackground = true;
            sta.Start();
            if (!sta.Join(2000))
            {
                return null;
            }
            return result;
        }

        private static List<StartAppEntry> QueryAppsFolderViaPowerShell()
        {
            var list = new List<StartAppEntry>();
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -NonInteractive -Command \"Get-StartApps | ForEach-Object { $_.Name + [char]9 + $_.AppID }\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null) return list;
                    string output = "";
                    var reader = new Thread(delegate()
                    {
                        try { output = proc.StandardOutput.ReadToEnd(); } catch { }
                    });
                    reader.IsBackground = true;
                    reader.Start();
                    if (!proc.WaitForExit(2000))
                    {
                        try { proc.Kill(); } catch { }
                        return list;
                    }
                    reader.Join(500);
                    if (!string.IsNullOrEmpty(output))
                    {
                        string[] lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            int tab = lines[i].IndexOf('\t');
                            if (tab > 0 && tab + 1 < lines[i].Length)
                            {
                                string n = lines[i].Substring(0, tab).Trim();
                                string id = lines[i].Substring(tab + 1).Trim();
                                if (!string.IsNullOrEmpty(n) && !string.IsNullOrEmpty(id))
                                {
                                    list.Add(new StartAppEntry { Name = n, AppId = id });
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        private static string FindAppsFolderAppId(string clean)
        {
            var apps = GetAppsFolderEntriesCached();
            if (apps == null || apps.Count == 0) return null;

            List<string> terms = BuildAppSearchTerms(clean);

            // Pass 1: Exact name match.
            for (int t = 0; t < terms.Count; t++)
            {
                for (int i = 0; i < apps.Count; i++)
                {
                    if (string.Equals(apps[i].Name, terms[t], StringComparison.OrdinalIgnoreCase))
                    {
                        return apps[i].AppId;
                    }
                }
            }

            // Pass 2: Word-boundary match (prefer shortest non-auxiliary name).
            string bestId = null;
            int bestLen = int.MaxValue;
            for (int t = 0; t < terms.Count; t++)
            {
                string term = terms[t];
                if (term.Length < 2) continue;
                string pattern = @"\b" + Regex.Escape(term) + @"\b";
                for (int i = 0; i < apps.Count; i++)
                {
                    string appName = apps[i].Name;
                    if (IsAuxiliaryShortcutName(appName, clean)) continue;
                    if (Regex.IsMatch(appName, pattern, RegexOptions.IgnoreCase))
                    {
                        if (appName.Length < bestLen)
                        {
                            bestLen = appName.Length;
                            bestId = apps[i].AppId;
                        }
                    }
                }
                if (bestId != null) return bestId;
            }

            // Pass 3: Substring match (terms >= 4 chars).
            for (int t = 0; t < terms.Count; t++)
            {
                string term = terms[t];
                if (term.Length < 4) continue;
                for (int i = 0; i < apps.Count; i++)
                {
                    string appName = apps[i].Name;
                    if (IsAuxiliaryShortcutName(appName, clean)) continue;
                    if (appName.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (appName.Length < bestLen)
                        {
                            bestLen = appName.Length;
                            bestId = apps[i].AppId;
                        }
                    }
                }
                if (bestId != null) return bestId;
            }

            return null;
        }

        private static string FirstExistingFile(string[] candidates)
        {
            if (candidates == null) return null;
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    if (!string.IsNullOrEmpty(candidates[i]) && File.Exists(candidates[i]))
                    {
                        return candidates[i];
                    }
                }
                catch { }
            }
            return null;
        }

        private static string FindLatestGlobExe(string parentDir, string folderPattern, string relativeExe)
        {
            try
            {
                if (string.IsNullOrEmpty(parentDir) || !Directory.Exists(parentDir)) return null;
                string[] dirs = Directory.GetDirectories(parentDir, folderPattern);
                if (dirs == null || dirs.Length == 0) return null;
                Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
                for (int i = dirs.Length - 1; i >= 0; i--)
                {
                    string exe = Path.Combine(dirs[i], relativeExe);
                    if (File.Exists(exe)) return exe;
                }
            }
            catch { }
            return null;
        }

        private static string ResolveKnownFolder(string name)
        {
            string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            switch (name.ToLowerInvariant())
            {
                case "downloads": return Path.Combine(user, "Downloads");
                case "documents": return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                case "desktop": return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                case "pictures": return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                case "music": return Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
                case "videos": return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                case "home": return user;
                default: return null;
            }
        }

        private ExecOutcome CheckPrivateClickTarget(Point screenPt)
        {
            if (!_capturer.IsPrivateMode) return null;
            if (_capturer.BoundTargetPid <= 0)
            {
                return new ExecOutcome { Ok = false, Error = "no_target_app" };
            }
            string blocker;
            if (!_capturer.IsTargetWindowAt(screenPt, out blocker))
            {
                return new ExecOutcome
                {
                    Ok = false,
                    Error = "off_target_app",
                    LocalNote = blocker != null ? ("Blocked by " + blocker) : "Point is outside target app window"
                };
            }
            return null;
        }

        private ExecOutcome CheckOwnWindowClickTarget(Point screenPt)
        {
            if (AllowOwnWindowClick || OwnWindowHandle == IntPtr.Zero) return null;
            try
            {
                IntPtr ownRoot = Win32.GetRootWindow(OwnWindowHandle);
                IntPtr ptRoot = Win32.GetRootWindowAtPoint(screenPt);
                if (ownRoot != IntPtr.Zero && ptRoot == ownRoot)
                {
                    return new ExecOutcome
                    {
                        Ok = false,
                        Error = "occluded_by_freefall",
                        LocalNote = "Click target is behind the Updraft window; move or hide Updraft to click there"
                    };
                }
            }
            catch { }
            return null;
        }

        private void EnsureExternalFocusForTyping()
        {
            EnsureExternalFocusIfOwnForeground();
        }

        private void EnsureExternalFocusIfOwnForeground()
        {
            if (!RestoreExternalFocus) return;
            try
            {
                if (!Win32.IsForegroundOwnProcess(OwnPid)) return;
                if (Win32.FocusExternalWindow(OwnPid, Win32.LastExternalHwnd))
                {
                    for (int i = 0; i < 12; i++)
                    {
                        if (!Win32.IsForegroundOwnProcess(OwnPid)) break;
                        Thread.Sleep(10);
                    }
                    Thread.Sleep(40);
                }
            }
            catch { }
        }

        private ExecOutcome ExecuteSendInput(string verb, string rest, uint frameSeq)
        {
            try
            {
                if (verb == "move")
                {
                    int[] n = ParseInts(rest, 2);
                    if (n == null) return new ExecOutcome { Ok = false, Error = "bad_command" };
                    Point p = _capturer.FrameToScreen(frameSeq, n[0], n[1]);
                    EmitActionVisualized("Move", p, null);
                    FlyBuddyForAction(p);
                    PostMouseMove(p.X, p.Y);
                    return new ExecOutcome { Ok = true, Via = "hid-events", CursorPoint = p };
                }
                if (verb == "click" || verb == "double")
                {
                    string[] tokens = Regex.Split(rest.Trim(), @"[\s,]+");
                    double dfx, dfy;
                    if (tokens.Length < 2 ||
                        !double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out dfx) ||
                        !double.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out dfy))
                    {
                        return new ExecOutcome { Ok = false, Error = "bad_command" };
                    }
                    int fx = (int)Math.Round(dfx);
                    int fy = (int)Math.Round(dfy);
                    string btn = "left";
                    int count = (verb == "double") ? 2 : 1;
                    for (int i = 2; i < tokens.Length; i++)
                    {
                        string t = tokens[i].ToLowerInvariant();
                        if (t == "left" || t == "right" || t == "middle") btn = t;
                        else if (t == "x2") count = 2;
                        else if (t == "x3") count = 3;
                    }
                    Point p = _capturer.FrameToScreen(frameSeq, fx, fy);
                    var blocked = CheckPrivateClickTarget(p);
                    if (blocked != null) return blocked;
                    var ownBlocked = CheckOwnWindowClickTarget(p);
                    if (ownBlocked != null) return ownBlocked;

                    string clickLabel = count == 2 ? "Double-click"
                        : count == 3 ? "Triple-click"
                        : btn == "right" ? "Right-click"
                        : btn == "middle" ? "Middle-click"
                        : "Click";
                    EmitActionVisualized(clickLabel, p, null);
                    FlyBuddyForAction(p);
                    PostMouseMove(p.X, p.Y);
                    PaceSleep(25);
                    for (int c = 0; c < count; c++)
                    {
                        PostMouseButton(btn, true);
                        PaceSleep(30);
                        PostMouseButton(btn, false);
                        if (c + 1 < count) PaceSleep(50);
                    }
                    PaceSleep(20);
                    return new ExecOutcome { Ok = true, Via = "hid-events", CursorPoint = p };
                }
                if (verb == "drag")
                {
                    int[] n = ParseInts(rest, 4);
                    if (n == null) return new ExecOutcome { Ok = false, Error = "bad_command" };
                    string btn = "left";
                    string[] tokens = Regex.Split(rest.Trim(), @"[\s,]+");
                    for (int i = 4; i < tokens.Length; i++)
                    {
                        string t = tokens[i].Trim().ToLowerInvariant();
                        if (t == "left" || t == "right" || t == "middle")
                        {
                            btn = t;
                            break;
                        }
                    }
                    Point p1 = _capturer.FrameToScreen(frameSeq, n[0], n[1]);
                    Point p2 = _capturer.FrameToScreen(frameSeq, n[2], n[3]);
                    var blocked1 = CheckPrivateClickTarget(p1);
                    if (blocked1 != null) return blocked1;
                    var blocked2 = CheckPrivateClickTarget(p2);
                    if (blocked2 != null) return blocked2;
                    var ownBlocked1 = CheckOwnWindowClickTarget(p1);
                    if (ownBlocked1 != null) return ownBlocked1;

                    string dragLabel = btn == "middle" ? "Pan \u00B7 Middle drag"
                        : btn == "right" ? "Right drag"
                        : "Drag";
                    EmitActionVisualized(dragLabel, p1, p2);
                    FlyBuddyForAction(p1);
                    PostMouseMove(p1.X, p1.Y);
                    PaceSleep(20);
                    PostMouseButton(btn, true);
                    try
                    {
                        PaceSleep(20);
                        if (_overlay != null && _overlay.Buddy != null)
                        {
                            _overlay.Buddy.FlyTo(p2, false);
                        }
                        double dist = Math.Sqrt((double)(p2.X - p1.X) * (p2.X - p1.X) + (double)(p2.Y - p1.Y) * (p2.Y - p1.Y));
                        int steps = Math.Max(10, Math.Min(24, (int)Math.Round(dist / 45.0)));
                        for (int i = 1; i <= steps; i++)
                        {
                            int x = p1.X + (p2.X - p1.X) * i / steps;
                            int y = p1.Y + (p2.Y - p1.Y) * i / steps;
                            PostMouseMove(x, y);
                            PaceSleep(10);
                        }
                    }
                    finally
                    {
                        try { PostMouseButton(btn, false); } catch { }
                    }
                    return new ExecOutcome { Ok = true, Via = "hid-events", CursorPoint = p2 };
                }
                if (verb == "scroll")
                {
                    int[] n = ParseInts(rest, 4);
                    if (n == null) return new ExecOutcome { Ok = false, Error = "bad_command" };
                    Point p = _capturer.FrameToScreen(frameSeq, n[0], n[1]);
                    var blocked = CheckPrivateClickTarget(p);
                    if (blocked != null) return blocked;
                    var ownBlocked = CheckOwnWindowClickTarget(p);
                    if (ownBlocked != null) return ownBlocked;
                    EnsureExternalFocusIfOwnForeground();

                    string scrollLabel = n[3] > 0 ? "Scroll down"
                        : n[3] < 0 ? "Scroll up"
                        : n[2] > 0 ? "Scroll right"
                        : n[2] < 0 ? "Scroll left"
                        : "Scroll";
                    EmitActionVisualized(scrollLabel, p, null);
                    FlyBuddyForAction(p);
                    PostMouseMove(p.X, p.Y);
                    PaceSleep(15);
                    // Grammar: DY > 0 scrolls down by ~DY pixels (40px ≈ 1 notch = -120 wheel delta)
                    if (n[3] != 0)
                    {
                        int notches = Math.Max(1, (int)Math.Round(Math.Abs(n[3]) / 40.0));
                        int delta = (n[3] > 0 ? -1 : 1) * notches * Win32.WHEEL_DELTA;
                        DispatchMouseInputs(new[] { MakeMouse(Win32.MOUSEEVENTF_WHEEL, 0, 0, (uint)delta) });
                    }
                    if (n[2] != 0)
                    {
                        int notches = Math.Max(1, (int)Math.Round(Math.Abs(n[2]) / 40.0));
                        int delta = (n[2] > 0 ? 1 : -1) * notches * Win32.WHEEL_DELTA;
                        DispatchMouseInputs(new[] { MakeMouse(Win32.MOUSEEVENTF_HWHEEL, 0, 0, (uint)delta) });
                    }
                    return new ExecOutcome { Ok = true, Via = "hid-events", CursorPoint = p };
                }
                if (verb == "type")
                {
                    EnsureExternalFocusForTyping();
                    if (_capturer != null && _capturer.IsPrivateMode)
                    {
                        int fgPid;
                        string fgName;
                        if (!Win32.ForegroundWindowInfo(out fgPid, out fgName) || fgPid != _capturer.BoundTargetPid)
                        {
                            return new ExecOutcome { Ok = false, Error = "off_target_app", LocalNote = "Target app is not frontmost" };
                        }
                    }
                    string text = Unquote(rest);
                    EmitActionVisualized(FormatTypeActionLabel(text), null, null);
                    PostUnicodePaced(text);
                    return new ExecOutcome { Ok = true, Via = "hid-events" };
                }
                if (verb == "paste")
                {
                    EnsureExternalFocusForTyping();
                    if (_capturer != null && _capturer.IsPrivateMode)
                    {
                        int fgPid;
                        string fgName;
                        if (!Win32.ForegroundWindowInfo(out fgPid, out fgName) || fgPid != _capturer.BoundTargetPid)
                        {
                            return new ExecOutcome { Ok = false, Error = "off_target_app", LocalNote = "Target app is not frontmost" };
                        }
                    }
                    string text = Unquote(rest);
                    return ExecutePaste(text);
                }
                if (verb == "press")
                {
                    EnsureExternalFocusIfOwnForeground();
                    if (_capturer.IsPrivateMode)
                    {
                        int fgPid;
                        string fgName;
                        if (!Win32.ForegroundWindowInfo(out fgPid, out fgName) || fgPid != _capturer.BoundTargetPid)
                        {
                            return new ExecOutcome { Ok = false, Error = "off_target_app", LocalNote = "Target app is not frontmost" };
                        }
                    }
                    List<string> parts = SplitKeyCombo(rest.Trim().ToLowerInvariant());
                    if (parts.Count == 0)
                    {
                        return new ExecOutcome { Ok = false, Error = "bad_command" };
                    }
                    var vks = new List<ushort>();
                    foreach (string rawPart in parts)
                    {
                        ushort vk;
                        if (!TryResolveVk(rawPart, out vk))
                        {
                            return new ExecOutcome { Ok = false, Error = "unknown_key:" + rawPart };
                        }
                        vks.Add(vk);
                    }
                    EmitActionVisualized(FormatShortcutActionLabel(rest), null, null);
                    for (int i = 0; i < vks.Count; i++) PostVk(vks[i], false);
                    PaceSleep(25);
                    for (int i = vks.Count - 1; i >= 0; i--) PostVk(vks[i], true);
                    return new ExecOutcome { Ok = true, Via = "hid-events" };
                }
                if (verb == "hold")
                {
                    string k = NormalizeKey(rest.Trim().ToLowerInvariant());
                    if (k.StartsWith("mouse"))
                    {
                        Point cur = Win32.CursorPosition();
                        var blocked = CheckPrivateClickTarget(cur);
                        if (blocked != null) return blocked;
                        var ownBlocked = CheckOwnWindowClickTarget(cur);
                        if (ownBlocked != null) return ownBlocked;
                        string btn = k.Contains("right") ? "right" : k.Contains("middle") ? "middle" : "left";
                        EmitActionVisualized("Hold " + btn, cur, null);
                        PostMouseButton(btn, true);
                        lock (_heldLock) _heldMouse = btn;
                        return new ExecOutcome { Ok = true, Via = "hid-events" };
                    }
                    EnsureExternalFocusIfOwnForeground();
                    ushort vk;
                    if (!TryResolveVk(k, out vk)) return new ExecOutcome { Ok = false, Error = "unknown_key:" + k };
                    EmitActionVisualized("Hold \u00B7 " + FormatKeyDisplayToken(k), null, null);
                    PostVk(vk, false);
                    lock (_heldLock) _heldKeys.Add(k);
                    return new ExecOutcome { Ok = true, Via = "hid-events" };
                }
                if (verb == "release")
                {
                    string k = NormalizeKey(rest.Trim().ToLowerInvariant());
                    if (k == "all")
                    {
                        EmitActionVisualized("Release \u00B7 All", null, null);
                        ReleaseAllHeld();
                        return new ExecOutcome { Ok = true, Via = "hid-events" };
                    }
                    if (k.StartsWith("mouse"))
                    {
                        EmitActionVisualized("Release mouse", Win32.CursorPosition(), null);
                        lock (_heldLock)
                        {
                            string btn = _heldMouse ?? "left";
                            PostMouseButton(btn, false);
                            _heldMouse = null;
                        }
                        return new ExecOutcome { Ok = true, Via = "hid-events" };
                    }
                    ushort vk;
                    if (!TryResolveVk(k, out vk)) return new ExecOutcome { Ok = false, Error = "unknown_key:" + k };
                    EmitActionVisualized("Release \u00B7 " + FormatKeyDisplayToken(k), null, null);
                    PostVk(vk, true);
                    lock (_heldLock) _heldKeys.Remove(k);
                    return new ExecOutcome { Ok = true, Via = "hid-events" };
                }
                return new ExecOutcome { Ok = false, Error = "bad_command" };
            }
            catch (Exception ex)
            {
                return new ExecOutcome { Ok = false, Error = ex.Message };
            }
        }

        /// <summary>
        /// Builds a numbered, actionable-first UI Automation element table for `ax.elements` and `ax.query`
        /// (skipping Freefall's own PID, password subtrees, and offscreen elements).
        /// </summary>
        public ElementTableSnapshot BuildElementTable(CapturedFrame frame, int targetPid, int limit = 150)
        {
            var snap = new ElementTableSnapshot
            {
                FrameSeq = frame != null ? frame.Seq : 0,
                FrameWidth = frame != null ? frame.Width : 0,
                FrameHeight = frame != null ? frame.Height : 0
            };
            if (frame == null || frame.Width <= 0 || frame.Height <= 0) return snap;

            Rectangle src = !frame.SourceRect.IsEmpty
                ? frame.SourceRect
                : (frame.Display != null ? new Rectangle(frame.Display.X, frame.Display.Y, frame.Display.Width, frame.Display.Height) : new Rectangle(0, 0, frame.Width, frame.Height));
            if (src.Width <= 0 || src.Height <= 0) return snap;

            var roots = new List<IntPtr>();
            if (targetPid > 0)
            {
                if (targetPid == OwnPid) return snap;
                var wins = Win32.ListTopLevelWindowsZOrder(false, false);
                for (int i = 0; i < wins.Count; i++)
                {
                    if (wins[i].Pid == targetPid) roots.Add(wins[i].Hwnd);
                }
            }
            else
            {
                IntPtr fg = Win32.GetForegroundWindow();
                uint fgPid = 0;
                if (fg != IntPtr.Zero)
                {
                    Win32.GetWindowThreadProcessId(fg, out fgPid);
                }
                if (fg == IntPtr.Zero || fgPid == 0 || (int)fgPid == OwnPid)
                {
                    IntPtr ext = Win32.LastExternalHwnd;
                    if (ext != IntPtr.Zero && Win32.IsUsableExternalWindow(ext, OwnPid))
                    {
                        fg = ext;
                    }
                    else
                    {
                        fg = Win32.GetValidExternalHwnd(OwnPid);
                    }
                }
                if (fg != IntPtr.Zero) roots.Add(fg);
            }
            if (roots.Count == 0) return snap;

            var collected = new List<ElementTableEntry>();
            int collectCap = Math.Max(limit * 3, 240);
            int visited = 0;
            const int maxNodes = 2500;
            var walker = TreeWalker.ControlViewWalker;

            for (int r = 0; r < roots.Count && collected.Count < collectCap && visited < maxNodes; r++)
            {
                AutomationElement rootEl;
                try { rootEl = AutomationElement.FromHandle(roots[r]); } catch { continue; }
                if (rootEl == null) continue;

                var queue = new Queue<AutomationElement>();
                queue.Enqueue(rootEl);

                while (queue.Count > 0 && collected.Count < collectCap && visited < maxNodes)
                {
                    var el = queue.Dequeue();
                    visited++;
                    try
                    {
                        // Privacy & isolation: never traverse Freefall's own process or password subtrees.
                        int elPid = el.Current.ProcessId;
                        if (elPid == OwnPid) continue;
                        if (targetPid > 0 && elPid != targetPid) continue;
                        if (el.Current.IsPassword) continue;
                        if (el.Current.IsOffscreen) continue;

                        var rect = el.Current.BoundingRectangle;
                        if (!rect.IsEmpty && rect.Width >= 4 && rect.Height >= 4)
                        {
                            double fx = (rect.Left - src.X) * frame.Width / src.Width;
                            double fy = (rect.Top - src.Y) * frame.Height / src.Height;
                            double fw = rect.Width * frame.Width / src.Width;
                            double fh = rect.Height * frame.Height / src.Height;

                            if (fx >= -2 && fy >= -2 && fx < frame.Width && fy < frame.Height && fx + fw > 0 && fy + fh > 0)
                            {
                                int x1 = Math.Max(0, (int)Math.Round(fx));
                                int y1 = Math.Max(0, (int)Math.Round(fy));
                                int x2 = Math.Min(frame.Width, (int)Math.Round(fx + fw));
                                int y2 = Math.Min(frame.Height, (int)Math.Round(fy + fh));
                                int cw = Math.Max(1, x2 - x1);
                                int ch = Math.Max(1, y2 - y1);

                                string role = NormalizeControlRole(el.Current.ControlType);
                                string name = (el.Current.Name ?? "").Trim();
                                string help = (el.Current.HelpText ?? "").Trim();
                                string autoId = (el.Current.AutomationId ?? "").Trim();
                                bool actionable = ActionableRoles.Contains(role);

                                if (actionable || !string.IsNullOrEmpty(name))
                                {
                                    var bounds = new Rectangle(
                                        (int)Math.Round(rect.Left),
                                        (int)Math.Round(rect.Top),
                                        (int)Math.Round(rect.Width),
                                        (int)Math.Round(rect.Height));
                                    bool enabled = el.Current.IsEnabled;
                                    string valuePreview = TryReadValuePreview(el, role);

                                    var entry = new ElementTableEntry
                                    {
                                        Role = role,
                                        Title = string.IsNullOrEmpty(name) ? null : Truncate(name, 80),
                                        Label = string.IsNullOrEmpty(help) ? null : Truncate(help, 80),
                                        Id = string.IsNullOrEmpty(autoId) ? null : Truncate(autoId, 60),
                                        Value = valuePreview,
                                        Enabled = enabled,
                                        Actionable = actionable,
                                        X = x1,
                                        Y = y1,
                                        W = cw,
                                        H = ch,
                                        Element = el,
                                        Snapshot = new ElementSnapshot
                                        {
                                            Role = role,
                                            Name = name + "\u001F" + help + "\u001F" + autoId,
                                            ScreenBounds = bounds,
                                            Enabled = enabled,
                                            Pid = elPid
                                        }
                                    };
                                    collected.Add(entry);
                                }
                            }
                        }

                        var child = walker.GetFirstChild(el);
                        int children = 0;
                        while (child != null && children < 80)
                        {
                            queue.Enqueue(child);
                            child = walker.GetNextSibling(child);
                            children++;
                        }
                    }
                    catch { }
                }
            }

            // Order: primary actionable enabled (0) -> secondary actionable enabled (1) ->
            // actionable disabled (2) -> other named controls (3), then clean top-to-bottom / left-to-right reading order.
            var indexed = new List<KeyValuePair<int, ElementTableEntry>>(collected.Count);
            for (int i = 0; i < collected.Count; i++) indexed.Add(new KeyValuePair<int, ElementTableEntry>(i, collected[i]));
            indexed.Sort(delegate(KeyValuePair<int, ElementTableEntry> a, KeyValuePair<int, ElementTableEntry> b)
            {
                int ga = ElementPriorityTier(a.Value);
                int gb = ElementPriorityTier(b.Value);
                if (ga != gb) return ga.CompareTo(gb);
                int rowA = a.Value.Y / 8;
                int rowB = b.Value.Y / 8;
                if (rowA != rowB) return rowA.CompareTo(rowB);
                if (a.Value.X != b.Value.X) return a.Value.X.CompareTo(b.Value.X);
                return a.Key.CompareTo(b.Key);
            });

            int take = Math.Min(limit, indexed.Count);
            for (int i = 0; i < take; i++)
            {
                var entry = indexed[i].Value;
                entry.N = i + 1;
                snap.Entries.Add(entry);
            }
            snap.Truncated = indexed.Count > take || collected.Count >= collectCap;
            return snap;
        }

        private static int ElementPriorityTier(ElementTableEntry entry)
        {
            if (entry == null) return 3;
            if (PrimaryActionableRoles.Contains(entry.Role ?? ""))
            {
                return entry.Enabled ? 0 : 2;
            }
            if (entry.Actionable)
            {
                return entry.Enabled ? 1 : 2;
            }
            return 3;
        }

        private static string TryReadValuePreview(AutomationElement el, string role)
        {
            if (el == null || string.IsNullOrEmpty(role)) return null;
            try
            {
                if (el.Current.IsPassword) return null;
                if (ValuePreviewRoles.Contains(role))
                {
                    object pat;
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out pat))
                    {
                        var vp = pat as ValuePattern;
                        if (vp != null)
                        {
                            string raw = vp.Current.Value;
                            if (!string.IsNullOrEmpty(raw))
                            {
                                string clean = CollapseWhitespace(raw);
                                if (!string.IsNullOrEmpty(clean))
                                {
                                    return Truncate(clean, 40);
                                }
                            }
                        }
                    }
                }
                else if (TogglePreviewRoles.Contains(role))
                {
                    object pat;
                    if (el.TryGetCurrentPattern(TogglePattern.Pattern, out pat))
                    {
                        var tp = pat as TogglePattern;
                        if (tp != null)
                        {
                            ToggleState st = tp.Current.ToggleState;
                            if (st == ToggleState.On) return "checked";
                            if (st == ToggleState.Off) return "unchecked";
                            if (st == ToggleState.Indeterminate) return "mixed";
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string CollapseWhitespace(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(Math.Min(s.Length, 64));
            bool lastSpace = true;
            for (int i = 0; i < s.Length && sb.Length < 48; i++)
            {
                char ch = s[i];
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    if (!lastSpace)
                    {
                        sb.Append(' ');
                        lastSpace = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    lastSpace = false;
                }
            }
            return sb.ToString().Trim();
        }

        public List<Dictionary<string, object>> QueryForegroundElements(CapturedFrame frame)
        {
            int targetPid = _capturer.IsPrivateMode ? _capturer.BoundTargetPid : 0;
            if (_capturer.IsPrivateMode && targetPid <= 0)
            {
                return new List<Dictionary<string, object>>();
            }
            var table = BuildElementTable(frame, targetPid, 100);
            var list = new List<Dictionary<string, object>>(table.Entries.Count);
            for (int i = 0; i < table.Entries.Count; i++)
            {
                list.Add(table.Entries[i].ToWireDict(true));
            }
            return list;
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s;
            return s.Substring(0, maxLen);
        }

        public static List<TypingStep> PlanTypingSteps(string text, IntPtr hkl, bool capsLockOn)
        {
            var steps = new List<TypingStep>();
            if (string.IsNullOrEmpty(text)) return steps;

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        continue;
                    }
                    steps.Add(new TypingStep { IsUnicode = false, Vk = (ushort)Win32.VK_RETURN, SourceChar = '\n' });
                    continue;
                }
                if (ch == '\n')
                {
                    steps.Add(new TypingStep { IsUnicode = false, Vk = (ushort)Win32.VK_RETURN, SourceChar = '\n' });
                    continue;
                }
                if (ch == '\t')
                {
                    steps.Add(new TypingStep { IsUnicode = false, Vk = (ushort)Win32.VK_TAB, SourceChar = '\t' });
                    continue;
                }

                // Printable ASCII (0x20..0x7E): prefer real hardware-like VK + scan code synthesis
                // so WinUI 3 Notepad, VS Code, Electron, Chrome, DaVinci Resolve, and WinForms all
                // process every keystroke in exact order without dropping KEYEVENTF_UNICODE bursts.
                if (ch >= 0x20 && ch <= 0x7E)
                {
                    short mapped = hkl != IntPtr.Zero ? Win32.VkKeyScanExW(ch, hkl) : Win32.VkKeyScanW(ch);
                    if (mapped != -1)
                    {
                        ushort vk = (ushort)(mapped & 0xFF);
                        int modBits = (mapped >> 8) & 0xFF;
                        // Bit 3..7 represent Kana/reserved modifiers; only use VK path for standard Shift/Ctrl/Alt.
                        if (vk != 0 && (modBits & ~0x07) == 0)
                        {
                            bool shift = (modBits & 1) != 0;
                            bool ctrl = (modBits & 2) != 0;
                            bool alt = (modBits & 4) != 0;
                            if (capsLockOn && vk >= 0x41 && vk <= 0x5A)
                            {
                                shift = !shift;
                            }
                            steps.Add(new TypingStep
                            {
                                IsUnicode = false,
                                Vk = vk,
                                Shift = shift,
                                Ctrl = ctrl,
                                Alt = alt,
                                SourceChar = ch
                            });
                            continue;
                        }
                    }
                }

                // Surrogate pairs (e.g. emoji) stay paired as a single Unicode typing step.
                if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    steps.Add(new TypingStep
                    {
                        IsUnicode = true,
                        UnicodeText = text.Substring(i, 2),
                        SourceChar = ch
                    });
                    i++;
                    continue;
                }

                steps.Add(new TypingStep
                {
                    IsUnicode = true,
                    UnicodeText = ch.ToString(),
                    SourceChar = ch
                });
            }
            return steps;
        }

        private int CharPacingDelayMs()
        {
            if (string.Equals(Speed, "fast", StringComparison.OrdinalIgnoreCase)) return 3;
            if (string.Equals(Speed, "careful", StringComparison.OrdinalIgnoreCase)) return 10;
            return 5;
        }

        private void PostUnicodePaced(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            PostUnicode(text, CharPacingDelayMs());
        }

        public static void ComputeAbsoluteVirtualCoords(int x, int y, Rectangle virtualBounds, out int nx, out int ny)
        {
            int vw = Math.Max(1, virtualBounds.Width);
            int vh = Math.Max(1, virtualBounds.Height);
            double fx = ((x - virtualBounds.Left) + 0.5) * 65536.0 / vw;
            double fy = ((y - virtualBounds.Top) + 0.5) * 65536.0 / vh;
            nx = Math.Max(0, Math.Min(65535, (int)Math.Floor(fx)));
            ny = Math.Max(0, Math.Min(65535, (int)Math.Floor(fy)));
        }

        public static void PostMouseMove(int x, int y)
        {
            Rectangle v = Win32.VirtualScreenBounds();
            int nx, ny;
            ComputeAbsoluteVirtualCoords(x, y, v, out nx, out ny);
            BeginMouseInjection();
            try
            {
                DispatchInputsRaw(new[]
                {
                    MakeMouse(Win32.MOUSEEVENTF_MOVE | Win32.MOUSEEVENTF_ABSOLUTE | Win32.MOUSEEVENTF_VIRTUALDESK, nx, ny, 0)
                });
                // Verify cursor actually landed within <= 1 px (guards mixed-DPI multi-monitor warps).
                Point actual = Win32.CursorPosition();
                if (Math.Abs(actual.X - x) > 1 || Math.Abs(actual.Y - y) > 1)
                {
                    Win32.SetCursorPos(x, y);
                    DispatchInputsRaw(new[] { MakeMouse(Win32.MOUSEEVENTF_MOVE, 0, 0, 0) });
                }
            }
            finally
            {
                EndMouseInjection();
            }
        }

        private static void PostMouseButton(string button, bool down)
        {
            uint flag;
            switch (button)
            {
                case "right": flag = down ? Win32.MOUSEEVENTF_RIGHTDOWN : Win32.MOUSEEVENTF_RIGHTUP; break;
                case "middle": flag = down ? Win32.MOUSEEVENTF_MIDDLEDOWN : Win32.MOUSEEVENTF_MIDDLEUP; break;
                default: flag = down ? Win32.MOUSEEVENTF_LEFTDOWN : Win32.MOUSEEVENTF_LEFTUP; break;
            }
            DispatchMouseInputs(new[] { MakeMouse(flag, 0, 0, 0) });
        }

        private static Win32.INPUT MakeVkInput(ushort vk, bool up)
        {
            ushort scan = (ushort)(Win32.MapVirtualKeyW(vk, 0) & 0xFF);
            uint flags = up ? Win32.KEYEVENTF_KEYUP : 0;
            if (ExtendedVks.Contains(vk)) flags |= Win32.KEYEVENTF_EXTENDEDKEY;
            return MakeKey(vk, scan, flags);
        }

        private static void PostVk(ushort vk, bool up)
        {
            DispatchKeyInputs(new[] { MakeVkInput(vk, up) });
        }

        private static void PostUnicode(string text)
        {
            PostUnicode(text, 5);
        }

        private static void PostUnicode(string text, int delayMs)
        {
            if (string.IsNullOrEmpty(text)) return;
            IntPtr hkl = Win32.GetForegroundKeyboardLayout();
            bool capsOn = Win32.IsCapsLockOn();
            List<TypingStep> steps = PlanTypingSteps(text, hkl, capsOn);
            int settleMs = Math.Max(2, delayMs);

            for (int i = 0; i < steps.Count; i++)
            {
                TypingStep step = steps[i];
                if (!step.IsUnicode)
                {
                    var seq = new List<Win32.INPUT>(8);
                    if (step.Ctrl) seq.Add(MakeVkInput((ushort)Win32.VK_LCONTROL, false));
                    if (step.Alt) seq.Add(MakeVkInput((ushort)Win32.VK_LMENU, false));
                    if (step.Shift) seq.Add(MakeVkInput((ushort)Win32.VK_LSHIFT, false));
                    seq.Add(MakeVkInput(step.Vk, false));
                    seq.Add(MakeVkInput(step.Vk, true));
                    if (step.Shift) seq.Add(MakeVkInput((ushort)Win32.VK_LSHIFT, true));
                    if (step.Alt) seq.Add(MakeVkInput((ushort)Win32.VK_LMENU, true));
                    if (step.Ctrl) seq.Add(MakeVkInput((ushort)Win32.VK_LCONTROL, true));
                    DispatchKeyInputs(seq.ToArray());
                }
                else if (!string.IsNullOrEmpty(step.UnicodeText))
                {
                    var seq = new List<Win32.INPUT>(step.UnicodeText.Length * 2);
                    for (int u = 0; u < step.UnicodeText.Length; u++)
                    {
                        char uc = step.UnicodeText[u];
                        seq.Add(MakeKey(0, uc, Win32.KEYEVENTF_UNICODE));
                        seq.Add(MakeKey(0, uc, Win32.KEYEVENTF_UNICODE | Win32.KEYEVENTF_KEYUP));
                    }
                    DispatchKeyInputs(seq.ToArray());
                }

                if (i + 1 < steps.Count || step.Vk == (ushort)Win32.VK_RETURN || step.Vk == (ushort)Win32.VK_TAB)
                {
                    Thread.Sleep(settleMs);
                }
            }
        }

        private static Win32.INPUT MakeMouse(uint flags, int dx, int dy, uint data)
        {
            var inp = new Win32.INPUT { type = Win32.INPUT_MOUSE };
            inp.u.mi = new Win32.MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = data,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = Win32.OUR_TAG
            };
            return inp;
        }

        private static Win32.INPUT MakeKey(ushort vk, ushort scan, uint flags)
        {
            var inp = new Win32.INPUT { type = Win32.INPUT_KEYBOARD };
            inp.u.ki = new Win32.KEYBDINPUT
            {
                wVk = vk,
                wScan = scan,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = Win32.OUR_TAG
            };
            return inp;
        }

        private static void DispatchMouseInputs(Win32.INPUT[] inputs)
        {
            if (inputs == null || inputs.Length == 0) return;
            BeginMouseInjection();
            try
            {
                DispatchInputsRaw(inputs);
            }
            finally
            {
                EndMouseInjection();
            }
        }

        private static void DispatchKeyInputs(Win32.INPUT[] inputs)
        {
            if (inputs == null || inputs.Length == 0) return;
            BeginKeyInjection();
            try
            {
                DispatchInputsRaw(inputs);
            }
            finally
            {
                EndKeyInjection();
            }
        }

        private static void DispatchInputsRaw(Win32.INPUT[] inputs)
        {
            if (inputs == null || inputs.Length == 0) return;
            uint sent = Win32.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(Win32.INPUT)));
            if (sent != inputs.Length)
            {
                throw new InvalidOperationException("SendInput blocked (target window may be elevated / UIPI)");
            }
        }

        private static void SplitVerb(string line, out string verb, out string rest)
        {
            int idx = line.IndexOf(' ');
            if (idx < 0)
            {
                verb = line.ToLowerInvariant();
                rest = "";
            }
            else
            {
                verb = line.Substring(0, idx).ToLowerInvariant();
                rest = line.Substring(idx + 1).Trim();
            }
        }

        private static int[] ParseInts(string rest, int count)
        {
            string[] parts = Regex.Split(rest.Trim(), @"[\s,]+");
            if (parts.Length < count) return null;
            int[] outArr = new int[count];
            for (int i = 0; i < count; i++)
            {
                double val;
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out val))
                {
                    return null;
                }
                outArr[i] = (int)Math.Round(val);
            }
            return outArr;
        }

        public static string Unquote(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            if (s.Length >= 2 && ((s[0] == '"' && s[s.Length - 1] == '"') || (s[0] == '\'' && s[s.Length - 1] == '\'')))
            {
                string inner = s.Substring(1, s.Length - 2);
                var sb = new StringBuilder(inner.Length);
                for (int i = 0; i < inner.Length; i++)
                {
                    if (inner[i] == '\\' && i + 1 < inner.Length)
                    {
                        char nxt = inner[++i];
                        if (nxt == 'n') sb.Append('\n');
                        else if (nxt == 'r') sb.Append('\r');
                        else if (nxt == 't') sb.Append('\t');
                        else sb.Append(nxt);
                    }
                    else sb.Append(inner[i]);
                }
                return sb.ToString();
            }
            return s;
        }

        private static List<string> SplitKeyCombo(string combo)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(combo)) return result;
            if (combo == "+")
            {
                result.Add("+");
                return result;
            }
            bool endsWithPlusKey = combo.EndsWith("++", StringComparison.Ordinal);
            string body = endsWithPlusKey ? combo.Substring(0, combo.Length - 2) : combo;
            string[] raw = body.Split('+');
            for (int i = 0; i < raw.Length; i++)
            {
                string tok = raw[i].Trim();
                if (!string.IsNullOrEmpty(tok)) result.Add(tok);
            }
            if (endsWithPlusKey) result.Add("+");
            return result;
        }

        public static bool TryResolveVk(string keyName, out ushort vk)
        {
            vk = 0;
            if (string.IsNullOrWhiteSpace(keyName)) return false;
            string k = NormalizeKey(keyName.Trim().ToLowerInvariant());
            return VkMap.TryGetValue(k, out vk);
        }

        private static string FriendlyVerbLabel(string verb)
        {
            switch ((verb ?? "").ToLowerInvariant())
            {
                case "click": return "Click";
                case "double": return "Double-click";
                case "drag": return "Drag";
                case "scroll": return "Scroll";
                case "move": return "Move";
                case "type": return "Type";
                case "paste": return "Paste";
                case "press": return "Key";
                case "focus": return "Focus";
                case "hold": return "Hold";
                case "release": return "Release";
                case "open": return "Open";
                default: return string.IsNullOrEmpty(verb) ? "Action" : verb;
            }
        }

        private static string FormatTypeActionLabel(string text)
        {
            string clean = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (string.IsNullOrEmpty(clean)) return "Type";
            if (clean.Length > 18) clean = clean.Substring(0, 18) + "\u2026";
            return "Type \u00B7 " + clean;
        }

        public static string NormalizeClipboardLineEndings(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
        }

        private static string FormatPastePreview(string text)
        {
            string clean = (text ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
            while (clean.IndexOf("  ", StringComparison.Ordinal) >= 0)
            {
                clean = clean.Replace("  ", " ");
            }
            if (string.IsNullOrEmpty(clean)) return "text";
            if (clean.Length > 24) clean = clean.Substring(0, 24) + "\u2026";
            return clean;
        }

        private static string FormatPasteActionLabel(string text)
        {
            return "Paste \u00B7 " + FormatPastePreview(text);
        }

        private static bool TrySetClipboardText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                Clipboard.SetDataObject(text, true, 5, 15);
                return true;
            }
            catch { }

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetText(text, TextDataFormat.UnicodeText);
                    return true;
                }
                catch
                {
                    Thread.Sleep(15);
                }
            }
            return false;
        }

        private ExecOutcome ExecutePaste(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return new ExecOutcome { Ok = false, Error = "bad_command" };
            }

            string normalized = NormalizeClipboardLineEndings(text);
            string shortPreview = FormatPastePreview(text);
            EmitActionVisualized("Paste \u00B7 " + shortPreview, null, null);

            Exception pasteError = null;
            var sta = new Thread(delegate()
            {
                bool hadPrevText = false;
                string prevText = null;
                try
                {
                    try
                    {
                        if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                        {
                            prevText = Clipboard.GetText(TextDataFormat.UnicodeText);
                            hadPrevText = true;
                        }
                        else if (Clipboard.ContainsText())
                        {
                            prevText = Clipboard.GetText();
                            hadPrevText = true;
                        }
                    }
                    catch { }

                    if (!TrySetClipboardText(normalized))
                    {
                        pasteError = new InvalidOperationException("Could not write to Windows clipboard");
                        return;
                    }

                    // Give Windows clipboard listeners / Office OLE apps a moment to observe the new payload
                    Thread.Sleep(30);

                    BeginKeyInjection();
                    try
                    {
                        DispatchInputsRaw(new[] { MakeVkInput((ushort)Win32.VK_LCONTROL, false) });
                        Thread.Sleep(15);
                        DispatchInputsRaw(new[] { MakeVkInput((ushort)'V', false) });
                        Thread.Sleep(15);
                        DispatchInputsRaw(new[] { MakeVkInput((ushort)'V', true) });
                        Thread.Sleep(10);
                        DispatchInputsRaw(new[] { MakeVkInput((ushort)Win32.VK_LCONTROL, true) });
                    }
                    finally
                    {
                        EndKeyInjection();
                    }

                    // Microsoft Word / Excel / Office apps take 150-320ms to read the clipboard on WM_PASTE;
                    // restoring prevText too early races Word and pastes the user's previous clipboard instead!
                    Thread.Sleep(350);
                }
                catch (Exception ex)
                {
                    pasteError = ex;
                }
                finally
                {
                    if (hadPrevText && !string.IsNullOrEmpty(prevText))
                    {
                        try { TrySetClipboardText(prevText); } catch { }
                    }
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.IsBackground = true;
            sta.Start();
            if (!sta.Join(4000))
            {
                return new ExecOutcome { Ok = false, Error = "paste_timeout" };
            }
            if (pasteError != null)
            {
                return new ExecOutcome { Ok = false, Error = pasteError.Message };
            }
            return new ExecOutcome
            {
                Ok = true,
                Via = "hid-events",
                Detail = "pasted " + normalized.Length + " chars"
            };
        }

        private static string FormatKeyDisplayToken(string rawToken)
        {
            string k = NormalizeKey((rawToken ?? "").Trim().ToLowerInvariant());
            switch (k)
            {
                case "control": return "Ctrl";
                case "rightcontrol": return "RCtrl";
                case "option": return "Alt";
                case "rightoption": return "RAlt";
                case "shift": return "Shift";
                case "rightshift": return "RShift";
                case "cmd": return "Win";
                case "rightcmd": return "RWin";
                case "return": return "Enter";
                case "escape": return "Esc";
                case "delete": return "Backspace";
                case "forwarddelete": return "Del";
                case "space": return "Space";
                case "tab": return "Tab";
                case "insert": return "Ins";
                case "home": return "Home";
                case "end": return "End";
                case "pageup": return "PgUp";
                case "pagedown": return "PgDn";
                case "left": return "Left";
                case "right": return "Right";
                case "up": return "Up";
                case "down": return "Down";
                case "printscreen": return "PrtSc";
                case "capslock": return "CapsLock";
                case "numlock": return "NumLock";
                case "pause": return "Pause";
                case "volume_mute": return "Mute";
                case "volume_up": return "Vol+";
                case "volume_down": return "Vol-";
                case "media_next": return "Next";
                case "media_prev": return "Prev";
                case "media_stop": return "Stop";
                case "media_play_pause": return "Play/Pause";
                default:
                    if (k.Length == 1) return k.ToUpperInvariant();
                    if (k.StartsWith("f") && k.Length <= 3) return k.ToUpperInvariant();
                    return k;
            }
        }

        private static string FormatShortcutActionLabel(string comboRaw)
        {
            List<string> parts = SplitKeyCombo((comboRaw ?? "").Trim().ToLowerInvariant());
            if (parts.Count == 0) return "Key";

            var normParts = new List<string>(parts.Count);
            var dispParts = new List<string>(parts.Count);
            for (int i = 0; i < parts.Count; i++)
            {
                string nk = NormalizeKey(parts[i].Trim());
                normParts.Add(nk);
                dispParts.Add(FormatKeyDisplayToken(nk));
            }
            string canonical = string.Join("+", normParts.ToArray());
            string display = string.Join("+", dispParts.ToArray());

            switch (canonical)
            {
                case "control+b": return "Split \u00B7 " + display;
                case "control+z": return "Undo \u00B7 " + display;
                case "control+shift+z":
                case "control+y": return "Redo \u00B7 " + display;
                case "control+s": return "Save \u00B7 " + display;
                case "control+c": return "Copy \u00B7 " + display;
                case "control+v": return "Paste \u00B7 " + display;
                case "control+x": return "Cut \u00B7 " + display;
                case "control+a": return "Select all \u00B7 " + display;
                case "control+t": return "Transition \u00B7 " + display;
                case "shift+t": return "Audio transition \u00B7 " + display;
                case "shift+delete":
                case "shift+forwarddelete": return "Ripple delete \u00B7 " + display;
                case "shift+z": return "Fit timeline \u00B7 " + display;
                case "option+s": return "Serial node \u00B7 " + display;
                case "option+p": return "Parallel node \u00B7 " + display;
                case "option+tab": return "Switch app \u00B7 " + display;
                case "space": return "Play/Pause \u00B7 Space";
                case "volume_mute": return "Mute \u00B7 Audio";
                case "volume_up": return "Volume up";
                case "volume_down": return "Volume down";
                case "media_play_pause": return "Media \u00B7 Play/Pause";
                case "media_next": return "Media \u00B7 Next";
                case "media_prev": return "Media \u00B7 Prev";
                case "media_stop": return "Media \u00B7 Stop";
                default: return display;
            }
        }

        private static string NormalizeKey(string k)
        {
            switch (k)
            {
                case "ctrl": return "control";
                case "rctrl":
                case "rightctrl": return "rightcontrol";
                case "alt": return "option";
                case "ralt":
                case "rightalt": return "rightoption";
                case "rshift": return "rightshift";
                case "win":
                case "super":
                case "meta":
                case "command": return "cmd";
                case "rwin":
                case "rightwin": return "rightcmd";
                case "enter": return "return";
                case "esc": return "escape";
                case "backspace": return "delete";
                case "del": return "forwarddelete";
                case "ins": return "insert";
                case "plus": return "+";
                case "equal":
                case "equals": return "=";
                case "minus": return "-";
                case "comma": return ",";
                case "period":
                case "dot": return ".";
                case "slash": return "/";
                case "backslash": return "\\";
                case "semicolon": return ";";
                case "quote":
                case "apostrophe": return "'";
                case "grave":
                case "backtick":
                case "tilde": return "`";
                case "bracketleft":
                case "lbracket":
                case "leftbracket": return "[";
                case "bracketright":
                case "rbracket":
                case "rightbracket": return "]";
                case "pgup": return "pageup";
                case "pgdn": return "pagedown";
                case "prtsc":
                case "prtscr":
                case "print": return "printscreen";
                case "break": return "pause";
                case "volumemute":
                case "mute": return "volume_mute";
                case "volumedown": return "volume_down";
                case "volumeup": return "volume_up";
                case "medianext":
                case "nexttrack": return "media_next";
                case "mediaprev":
                case "mediaprevious":
                case "prevtrack": return "media_prev";
                case "mediastop": return "media_stop";
                case "mediaplaypause":
                case "playpause": return "media_play_pause";
                default: return k;
            }
        }

        private static Dictionary<string, ushort> BuildVkMap()
        {
            var m = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
            for (char c = 'a'; c <= 'z'; c++) m[c.ToString()] = (ushort)char.ToUpperInvariant(c);
            for (char c = '0'; c <= '9'; c++) m[c.ToString()] = (ushort)c;

            // Numpad keys (0x60..0x69 + operators)
            for (int d = 0; d <= 9; d++)
            {
                ushort vkNum = (ushort)(0x60 + d);
                m["num" + d] = vkNum;
                m["numpad" + d] = vkNum;
            }
            m["numpad_multiply"] = 0x6A; m["multiply"] = 0x6A;
            m["numpad_add"] = 0x6B; m["add"] = 0x6B;
            m["numpad_subtract"] = 0x6D; m["subtract"] = 0x6D;
            m["numpad_decimal"] = 0x6E; m["decimal"] = 0x6E;
            m["numpad_divide"] = 0x6F; m["divide"] = 0x6F;

            // Punctuation / OEM keys (US VK codes)
            m["="] = 0xBB; m["equal"] = 0xBB; m["equals"] = 0xBB; m["+"] = 0xBB; m["plus"] = 0xBB;
            m["-"] = 0xBD; m["minus"] = 0xBD;
            m["["] = 0xDB; m["bracketleft"] = 0xDB; m["lbracket"] = 0xDB; m["leftbracket"] = 0xDB;
            m["]"] = 0xDD; m["bracketright"] = 0xDD; m["rbracket"] = 0xDD; m["rightbracket"] = 0xDD;
            m["'"] = 0xDE; m["quote"] = 0xDE; m["apostrophe"] = 0xDE;
            m[";"] = 0xBA; m["semicolon"] = 0xBA;
            m["\\"] = 0xDC; m["backslash"] = 0xDC;
            m[","] = 0xBC; m["comma"] = 0xBC;
            m["/"] = 0xBF; m["slash"] = 0xBF;
            m["."] = 0xBE; m["period"] = 0xBE; m["dot"] = 0xBE;
            m["`"] = 0xC0; m["grave"] = 0xC0; m["backtick"] = 0xC0; m["tilde"] = 0xC0;

            // Navigation, editing & system keys
            m["return"] = 0x0D; m["enter"] = 0x0D;
            m["tab"] = 0x09;
            m["space"] = 0x20;
            m["delete"] = 0x08; m["backspace"] = 0x08;
            m["escape"] = 0x1B; m["esc"] = 0x1B;
            m["insert"] = 0x2D; m["ins"] = 0x2D;
            m["forwarddelete"] = 0x2E; m["del"] = 0x2E;
            m["home"] = 0x24; m["end"] = 0x23;
            m["pageup"] = 0x21; m["pgup"] = 0x21;
            m["pagedown"] = 0x22; m["pgdn"] = 0x22;
            m["left"] = 0x25; m["up"] = 0x26; m["right"] = 0x27; m["down"] = 0x28;
            m["printscreen"] = 0x2C; m["prtsc"] = 0x2C; m["prtscr"] = 0x2C;
            m["capslock"] = 0x14;
            m["numlock"] = 0x90;
            m["scrolllock"] = 0x91;
            m["pause"] = 0x13; m["break"] = 0x13;

            // Function keys F1..F24
            for (int f = 1; f <= 24; f++) m["f" + f] = (ushort)(0x6F + f);

            // Media & volume keys
            m["volume_mute"] = 0xAD;
            m["volume_down"] = 0xAE;
            m["volume_up"] = 0xAF;
            m["media_next"] = 0xB0;
            m["media_prev"] = 0xB1;
            m["media_stop"] = 0xB2;
            m["media_play_pause"] = 0xB3;

            // Modifiers
            m["cmd"] = 0x5B; m["win"] = 0x5B; m["super"] = 0x5B; m["meta"] = 0x5B; m["command"] = 0x5B;
            m["shift"] = 0xA0;
            m["option"] = 0xA4; m["alt"] = 0xA4;
            m["control"] = 0xA2; m["ctrl"] = 0xA2;
            m["rightcmd"] = 0x5C; m["rightwin"] = 0x5C;
            m["rightshift"] = 0xA1;
            m["rightoption"] = 0xA5; m["rightalt"] = 0xA5;
            m["rightcontrol"] = 0xA3; m["rightctrl"] = 0xA3;
            return m;
        }

        private static readonly HashSet<string> WbValidColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cyan", "green", "yellow", "orange", "pink", "red", "blue", "white"
        };

        private static readonly HashSet<string> WbValidSizes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sm", "md", "lg", "xl"
        };

        private static string NormalizeWbColor(string raw, string fallback)
        {
            string s = (raw ?? "").Trim().ToLowerInvariant();
            return WbValidColors.Contains(s) ? s : fallback;
        }

        private static string NormalizeWbSize(string raw, string fallback)
        {
            string s = (raw ?? "").Trim().ToLowerInvariant();
            return WbValidSizes.Contains(s) ? s : fallback;
        }

        private static bool TryReadDictDouble(Dictionary<string, object> d, string key, out double val)
        {
            val = 0.0;
            if (d == null) return false;
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return false;
            try
            {
                val = Convert.ToDouble(o, CultureInfo.InvariantCulture);
                return !double.IsNaN(val) && !double.IsInfinity(val);
            }
            catch { return false; }
        }

        private static string ReadDictString(Dictionary<string, object> d, string key, string fallback)
        {
            if (d == null) return fallback;
            object o;
            if (d.TryGetValue(key, out o) && o != null)
            {
                return Convert.ToString(o, CultureInfo.InvariantCulture);
            }
            return fallback;
        }

        private static bool ReadDictBool(Dictionary<string, object> d, string key, bool fallback)
        {
            if (d == null) return fallback;
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return fallback;
            if (o is bool) return (bool)o;
            string s = Convert.ToString(o, CultureInfo.InvariantCulture).Trim().ToLowerInvariant();
            if (s == "true" || s == "1" || s == "yes" || s == "curved") return true;
            if (s == "false" || s == "0" || s == "no" || s == "straight") return false;
            return fallback;
        }

        private static List<PointF> ReadDictPoints(Dictionary<string, object> d, string key)
        {
            var pts = new List<PointF>();
            if (d == null) return pts;
            object o;
            if (!d.TryGetValue(key, out o) || o == null) return pts;
            var outer = o as IEnumerable;
            if (outer == null || o is string) return pts;
            foreach (object item in outer)
            {
                var pair = item as IEnumerable;
                if (pair == null || item is string) continue;
                var coords = new List<double>();
                foreach (object c in pair)
                {
                    if (c == null) continue;
                    try { coords.Add(Convert.ToDouble(c, CultureInfo.InvariantCulture)); } catch { }
                    if (coords.Count >= 2) break;
                }
                if (coords.Count >= 2)
                {
                    pts.Add(new PointF((float)coords[0], (float)coords[1]));
                }
            }
            return pts;
        }

        private static List<string> TokenizeWbLine(string rest)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(rest)) return tokens;
            int i = 0;
            int n = rest.Length;
            while (i < n)
            {
                while (i < n && char.IsWhiteSpace(rest[i])) i++;
                if (i >= n) break;
                if (rest[i] == '"' || rest[i] == '\'')
                {
                    char q = rest[i++];
                    var sb = new StringBuilder();
                    while (i < n && rest[i] != q)
                    {
                        if (rest[i] == '\\' && i + 1 < n)
                        {
                            i++;
                            if (rest[i] == 'n') sb.Append('\n');
                            else sb.Append(rest[i]);
                            i++;
                        }
                        else
                        {
                            sb.Append(rest[i++]);
                        }
                    }
                    if (i < n && rest[i] == q) i++;
                    tokens.Add("\"" + sb.ToString() + "\"");
                }
                else
                {
                    int start = i;
                    while (i < n && !char.IsWhiteSpace(rest[i])) i++;
                    tokens.Add(rest.Substring(start, i - start));
                }
            }
            return tokens;
        }

        private static string StripTokenQuotes(string tok)
        {
            if (string.IsNullOrEmpty(tok)) return "";
            if (tok.Length >= 2 && tok[0] == '"' && tok[tok.Length - 1] == '"')
            {
                return tok.Substring(1, tok.Length - 2);
            }
            return tok;
        }

        private static WhiteboardCommand ParseWhiteboardCommand(string verb, string rest, Dictionary<string, object> args)
        {
            string v = (verb ?? "").Trim().ToLowerInvariant();
            if (v == "wb_open")
            {
                string title = args != null ? ReadDictString(args, "text", "") : Unquote(rest);
                return new WhiteboardCommand { Verb = "wb_open", Text = (title ?? "").Trim() };
            }
            if (v == "wb_clarify")
            {
                string title = args != null ? ReadDictString(args, "text", "") : Unquote(rest);
                return new WhiteboardCommand { Verb = "wb_clarify", Text = (title ?? "").Trim() };
            }
            if (v == "wb_clear")
            {
                return new WhiteboardCommand { Verb = "wb_clear" };
            }
            if (v == "wb_text")
            {
                if (args != null)
                {
                    double x, y;
                    if (!TryReadDictDouble(args, "x", out x) || !TryReadDictDouble(args, "y", out y)) return null;
                    return new WhiteboardCommand
                    {
                        Verb = "wb_text",
                        X = x,
                        Y = y,
                        Text = ReadDictString(args, "text", ""),
                        ColorName = NormalizeWbColor(ReadDictString(args, "color", "cyan"), "cyan"),
                        SizeName = NormalizeWbSize(ReadDictString(args, "size", "md"), "md")
                    };
                }
                var toks = TokenizeWbLine(rest);
                double tx, ty;
                if (toks.Count < 3 ||
                    !double.TryParse(toks[0], NumberStyles.Float, CultureInfo.InvariantCulture, out tx) ||
                    !double.TryParse(toks[1], NumberStyles.Float, CultureInfo.InvariantCulture, out ty))
                {
                    return null;
                }
                string text = StripTokenQuotes(toks[2]);
                string col = "cyan";
                string sz = "md";
                for (int i = 3; i < toks.Count; i++)
                {
                    string t = StripTokenQuotes(toks[i]).ToLowerInvariant();
                    if (WbValidColors.Contains(t)) col = t;
                    else if (WbValidSizes.Contains(t)) sz = t;
                }
                return new WhiteboardCommand { Verb = "wb_text", X = tx, Y = ty, Text = text, ColorName = col, SizeName = sz };
            }
            if (v == "wb_ellipse")
            {
                if (args != null)
                {
                    double x, y, rx, ry;
                    if (!TryReadDictDouble(args, "x", out x) || !TryReadDictDouble(args, "y", out y) ||
                        !TryReadDictDouble(args, "rx", out rx) || !TryReadDictDouble(args, "ry", out ry))
                    {
                        return null;
                    }
                    return new WhiteboardCommand
                    {
                        Verb = "wb_ellipse",
                        X = x,
                        Y = y,
                        Rx = rx,
                        Ry = ry,
                        ColorName = NormalizeWbColor(ReadDictString(args, "color", "cyan"), "cyan"),
                        Text = ReadDictString(args, "text", "")
                    };
                }
                var toks = TokenizeWbLine(rest);
                double x2, y2, rx2, ry2;
                if (toks.Count < 4 ||
                    !double.TryParse(toks[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x2) ||
                    !double.TryParse(toks[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y2) ||
                    !double.TryParse(toks[2], NumberStyles.Float, CultureInfo.InvariantCulture, out rx2) ||
                    !double.TryParse(toks[3], NumberStyles.Float, CultureInfo.InvariantCulture, out ry2))
                {
                    return null;
                }
                string col = "cyan";
                string lbl = "";
                for (int i = 4; i < toks.Count; i++)
                {
                    if (toks[i].StartsWith("\"")) lbl = StripTokenQuotes(toks[i]);
                    else if (WbValidColors.Contains(toks[i])) col = toks[i].ToLowerInvariant();
                    else if (string.IsNullOrEmpty(lbl)) lbl = toks[i];
                }
                return new WhiteboardCommand { Verb = "wb_ellipse", X = x2, Y = y2, Rx = rx2, Ry = ry2, ColorName = col, Text = lbl };
            }
            if (v == "wb_box")
            {
                if (args != null)
                {
                    double x, y, w, h;
                    if (!TryReadDictDouble(args, "x", out x) || !TryReadDictDouble(args, "y", out y) ||
                        !TryReadDictDouble(args, "w", out w) || !TryReadDictDouble(args, "h", out h))
                    {
                        return null;
                    }
                    return new WhiteboardCommand
                    {
                        Verb = "wb_box",
                        X = x,
                        Y = y,
                        W = w,
                        H = h,
                        ColorName = NormalizeWbColor(ReadDictString(args, "color", "yellow"), "yellow"),
                        Text = ReadDictString(args, "text", "")
                    };
                }
                var toks = TokenizeWbLine(rest);
                double x2, y2, w2, h2;
                if (toks.Count < 4 ||
                    !double.TryParse(toks[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x2) ||
                    !double.TryParse(toks[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y2) ||
                    !double.TryParse(toks[2], NumberStyles.Float, CultureInfo.InvariantCulture, out w2) ||
                    !double.TryParse(toks[3], NumberStyles.Float, CultureInfo.InvariantCulture, out h2))
                {
                    return null;
                }
                string col = "yellow";
                string lbl = "";
                for (int i = 4; i < toks.Count; i++)
                {
                    if (toks[i].StartsWith("\"")) lbl = StripTokenQuotes(toks[i]);
                    else if (WbValidColors.Contains(toks[i])) col = toks[i].ToLowerInvariant();
                    else if (string.IsNullOrEmpty(lbl)) lbl = toks[i];
                }
                return new WhiteboardCommand { Verb = "wb_box", X = x2, Y = y2, W = w2, H = h2, ColorName = col, Text = lbl };
            }
            if (v == "wb_arrow")
            {
                if (args != null)
                {
                    double x1, y1, x2, y2;
                    if (!TryReadDictDouble(args, "x1", out x1) || !TryReadDictDouble(args, "y1", out y1) ||
                        !TryReadDictDouble(args, "x2", out x2) || !TryReadDictDouble(args, "y2", out y2))
                    {
                        return null;
                    }
                    return new WhiteboardCommand
                    {
                        Verb = "wb_arrow",
                        X1 = x1,
                        Y1 = y1,
                        X2 = x2,
                        Y2 = y2,
                        ColorName = NormalizeWbColor(ReadDictString(args, "color", "green"), "green"),
                        Curved = ReadDictBool(args, "curved", false),
                        Text = ReadDictString(args, "text", "")
                    };
                }
                var toks = TokenizeWbLine(rest);
                double ax1, ay1, ax2, ay2;
                if (toks.Count < 4 ||
                    !double.TryParse(toks[0], NumberStyles.Float, CultureInfo.InvariantCulture, out ax1) ||
                    !double.TryParse(toks[1], NumberStyles.Float, CultureInfo.InvariantCulture, out ay1) ||
                    !double.TryParse(toks[2], NumberStyles.Float, CultureInfo.InvariantCulture, out ax2) ||
                    !double.TryParse(toks[3], NumberStyles.Float, CultureInfo.InvariantCulture, out ay2))
                {
                    return null;
                }
                string col = "green";
                bool curved = false;
                string lbl = "";
                for (int i = 4; i < toks.Count; i++)
                {
                    if (toks[i].StartsWith("\"")) lbl = StripTokenQuotes(toks[i]);
                    else if (string.Equals(toks[i], "curved", StringComparison.OrdinalIgnoreCase)) curved = true;
                    else if (string.Equals(toks[i], "straight", StringComparison.OrdinalIgnoreCase)) curved = false;
                    else if (WbValidColors.Contains(toks[i])) col = toks[i].ToLowerInvariant();
                }
                return new WhiteboardCommand { Verb = "wb_arrow", X1 = ax1, Y1 = ay1, X2 = ax2, Y2 = ay2, ColorName = col, Curved = curved, Text = lbl };
            }
            if (v == "wb_line")
            {
                if (args != null)
                {
                    double x1, y1, x2, y2;
                    if (!TryReadDictDouble(args, "x1", out x1) || !TryReadDictDouble(args, "y1", out y1) ||
                        !TryReadDictDouble(args, "x2", out x2) || !TryReadDictDouble(args, "y2", out y2))
                    {
                        return null;
                    }
                    return new WhiteboardCommand
                    {
                        Verb = "wb_line",
                        X1 = x1,
                        Y1 = y1,
                        X2 = x2,
                        Y2 = y2,
                        ColorName = NormalizeWbColor(ReadDictString(args, "color", "white"), "white")
                    };
                }
                var toks = TokenizeWbLine(rest);
                double lx1, ly1, lx2, ly2;
                if (toks.Count < 4 ||
                    !double.TryParse(toks[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lx1) ||
                    !double.TryParse(toks[1], NumberStyles.Float, CultureInfo.InvariantCulture, out ly1) ||
                    !double.TryParse(toks[2], NumberStyles.Float, CultureInfo.InvariantCulture, out lx2) ||
                    !double.TryParse(toks[3], NumberStyles.Float, CultureInfo.InvariantCulture, out ly2))
                {
                    return null;
                }
                string col = toks.Count >= 5 ? NormalizeWbColor(StripTokenQuotes(toks[4]), "white") : "white";
                return new WhiteboardCommand { Verb = "wb_line", X1 = lx1, Y1 = ly1, X2 = lx2, Y2 = ly2, ColorName = col };
            }
            if (v == "wb_plot")
            {
                if (args != null)
                {
                    List<PointF> pts = ReadDictPoints(args, "points");
                    if (pts.Count < 2) return null;
                    return new WhiteboardCommand
                    {
                        Verb = "wb_plot",
                        Points = pts,
                        ColorName = NormalizeWbColor(ReadDictString(args, "color", "cyan"), "cyan"),
                        Text = ReadDictString(args, "text", "")
                    };
                }
                var toks = TokenizeWbLine(rest);
                var pts2 = new List<PointF>();
                string col = "cyan";
                string lbl = "";
                for (int i = 0; i < toks.Count; i++)
                {
                    string tok = toks[i];
                    if (tok.StartsWith("\""))
                    {
                        lbl = StripTokenQuotes(tok);
                    }
                    else if (WbValidColors.Contains(tok))
                    {
                        col = tok.ToLowerInvariant();
                    }
                    else if (tok.Contains(","))
                    {
                        string[] parts = tok.Split(',');
                        double px, py;
                        if (parts.Length == 2 &&
                            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out px) &&
                            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out py))
                        {
                            pts2.Add(new PointF((float)px, (float)py));
                        }
                    }
                }
                if (pts2.Count < 2) return null;
                return new WhiteboardCommand { Verb = "wb_plot", Points = pts2, ColorName = col, Text = lbl };
            }
            return null;
        }
    }
}
