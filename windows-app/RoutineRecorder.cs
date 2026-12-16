using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;

namespace FreefallWindows
{
    public sealed class RoutineStep
    {
        public string Kind = "click"; // "click" | "key" | "wait"
        public int X;
        public int Y;
        public string Button = "left";
        public string Keys = "";
        public int DelayMs;
        public string WindowTitle = "";
        public string ProcessName = "";
    }

    public sealed class SavedRoutine
    {
        public string Id = "";
        public string Name = "";
        public string AppHint = "";
        public string CreatedUtc = "";
        public List<RoutineStep> Steps = new List<RoutineStep>();
    }

    public sealed class RoutineReplayResult
    {
        public bool Ok;
        public bool Cancelled;
        public int StepsExecuted;
        public int TotalSteps;
        public string Error = "";
    }

    /// <summary>
    /// Persists Teach-a-Routine macros cleanly in ~/.freefall/routines.json with fuzzy lookup.
    /// </summary>
    public static class RoutineStore
    {
        private static readonly object FileLock = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer
        {
            MaxJsonLength = 16 * 1024 * 1024
        };

        private static readonly HashSet<string> FillerWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "run", "play", "replay", "start", "execute", "do", "my", "the", "a", "an", "routine", "macro", "workflow", "please"
        };

        public static string StorePath
        {
            get { return Path.Combine(SecureConfig.DataDir, "routines.json"); }
        }

        public static List<SavedRoutine> Load()
        {
            return Load(StorePath);
        }

        public static List<SavedRoutine> Load(string filePath)
        {
            lock (FileLock)
            {
                return LoadLocked(filePath);
            }
        }

        public static void Save(List<SavedRoutine> routines)
        {
            Save(routines, StorePath);
        }

        public static void Save(List<SavedRoutine> routines, string filePath)
        {
            lock (FileLock)
            {
                var clean = new List<SavedRoutine>();
                if (routines != null)
                {
                    for (int i = 0; i < routines.Count; i++)
                    {
                        if (routines[i] != null)
                        {
                            clean.Add(NormalizeRoutine(routines[i]));
                        }
                    }
                }
                WriteLocked(clean, filePath);
            }
        }

        public static SavedRoutine AddOrUpdate(SavedRoutine routine)
        {
            return AddOrUpdate(routine, StorePath);
        }

        public static SavedRoutine AddOrUpdate(SavedRoutine routine, string filePath)
        {
            if (routine == null) return null;
            lock (FileLock)
            {
                SavedRoutine norm = NormalizeRoutine(routine);
                List<SavedRoutine> list = LoadLocked(filePath);
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    SavedRoutine existing = list[i];
                    if (existing == null)
                    {
                        list.RemoveAt(i);
                        continue;
                    }
                    bool sameId = !string.IsNullOrEmpty(norm.Id) &&
                                  string.Equals(existing.Id, norm.Id, StringComparison.OrdinalIgnoreCase);
                    bool sameName = !string.IsNullOrEmpty(norm.Name) &&
                                    string.Equals(existing.Name, norm.Name, StringComparison.OrdinalIgnoreCase);
                    if (sameId || sameName)
                    {
                        list.RemoveAt(i);
                    }
                }
                list.Insert(0, norm);
                WriteLocked(list, filePath);
                return norm;
            }
        }

        public static bool Delete(string id)
        {
            return Delete(id, StorePath);
        }

        public static bool Delete(string id, string filePath)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            lock (FileLock)
            {
                List<SavedRoutine> list = LoadLocked(filePath);
                int before = list.Count;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i] != null && string.Equals(list[i].Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        list.RemoveAt(i);
                    }
                }
                if (list.Count == before) return false;
                WriteLocked(list, filePath);
                return true;
            }
        }

        public static SavedRoutine FindByName(string query)
        {
            return FindByName(query, Load());
        }

        public static SavedRoutine FindByName(string query, IList<SavedRoutine> routines)
        {
            if (string.IsNullOrWhiteSpace(query) || routines == null || routines.Count == 0)
            {
                return null;
            }

            string rawQuery = NormalizeText(query);
            string strippedQuery = StripFillerWords(rawQuery);
            if (string.IsNullOrEmpty(rawQuery)) return null;

            // 1. Exact match on full or filler-stripped query.
            for (int i = 0; i < routines.Count; i++)
            {
                SavedRoutine r = routines[i];
                if (r == null || string.IsNullOrWhiteSpace(r.Name)) continue;
                string nameNorm = NormalizeText(r.Name);
                if (string.Equals(nameNorm, rawQuery, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(strippedQuery) &&
                     string.Equals(nameNorm, strippedQuery, StringComparison.OrdinalIgnoreCase)))
                {
                    return r;
                }
            }

            // 2. Fuzzy scoring: substring containment, token overlap, and edit-distance similarity.
            SavedRoutine best = null;
            double bestScore = 0.0;
            List<string> qTokens = TokenizeMeaningful(rawQuery);

            for (int i = 0; i < routines.Count; i++)
            {
                SavedRoutine r = routines[i];
                if (r == null || string.IsNullOrWhiteSpace(r.Name)) continue;
                string nameNorm = NormalizeText(r.Name);
                if (string.IsNullOrEmpty(nameNorm)) continue;

                double score = 0.0;
                if (nameNorm.Contains(rawQuery) || (!string.IsNullOrEmpty(strippedQuery) && nameNorm.Contains(strippedQuery)))
                {
                    score = Math.Max(score, 0.88);
                }
                if (rawQuery.Contains(nameNorm) && nameNorm.Length >= 3)
                {
                    score = Math.Max(score, 0.86);
                }

                List<string> nTokens = TokenizeMeaningful(nameNorm);
                if (qTokens.Count > 0 && nTokens.Count > 0)
                {
                    int hits = 0;
                    for (int qt = 0; qt < qTokens.Count; qt++)
                    {
                        bool matched = false;
                        for (int nt = 0; nt < nTokens.Count; nt++)
                        {
                            if (string.Equals(qTokens[qt], nTokens[nt], StringComparison.OrdinalIgnoreCase) ||
                                (qTokens[qt].Length >= 4 && nTokens[nt].StartsWith(qTokens[qt], StringComparison.OrdinalIgnoreCase)) ||
                                (nTokens[nt].Length >= 4 && qTokens[qt].StartsWith(nTokens[nt], StringComparison.OrdinalIgnoreCase)) ||
                                ComputeSimilarity(qTokens[qt], nTokens[nt]) >= 0.78)
                            {
                                matched = true;
                                break;
                            }
                        }
                        if (matched) hits++;
                    }
                    double overlap = (double)hits / Math.Max(qTokens.Count, nTokens.Count);
                    if (hits > 0 && overlap > score)
                    {
                        score = overlap * 0.85;
                    }
                }

                string target = !string.IsNullOrEmpty(strippedQuery) ? strippedQuery : rawQuery;
                double sim = ComputeSimilarity(target, nameNorm);
                if (sim > score)
                {
                    score = sim;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = r;
                }
            }

            return bestScore >= 0.52 ? best : null;
        }

        private static List<SavedRoutine> LoadLocked(string filePath)
        {
            var result = new List<SavedRoutine>();
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return result;
                string text = File.ReadAllText(filePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(text)) return result;
                var raw = Json.Deserialize<List<SavedRoutine>>(text);
                if (raw == null) return result;
                for (int i = 0; i < raw.Count; i++)
                {
                    if (raw[i] != null)
                    {
                        result.Add(NormalizeRoutine(raw[i]));
                    }
                }
            }
            catch { }
            return result;
        }

        private static void WriteLocked(List<SavedRoutine> routines, string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string payload = Json.Serialize(routines ?? new List<SavedRoutine>());
            string tmpPath = filePath + ".tmp";
            File.WriteAllText(tmpPath, payload, Encoding.UTF8);
            if (File.Exists(filePath))
            {
                File.Copy(tmpPath, filePath, true);
                try { File.Delete(tmpPath); } catch { }
            }
            else
            {
                File.Move(tmpPath, filePath);
            }
        }

        private static SavedRoutine NormalizeRoutine(SavedRoutine src)
        {
            var steps = new List<RoutineStep>();
            if (src.Steps != null)
            {
                int limit = Math.Min(RoutineRecorder.MaxSteps, src.Steps.Count);
                for (int i = 0; i < limit; i++)
                {
                    RoutineStep st = src.Steps[i];
                    if (st == null) continue;
                    string kind = (st.Kind ?? "click").Trim().ToLowerInvariant();
                    if (kind != "click" && kind != "key" && kind != "wait") kind = "click";
                    string btn = (st.Button ?? "left").Trim().ToLowerInvariant();
                    if (btn != "left" && btn != "right" && btn != "middle") btn = "left";
                    steps.Add(new RoutineStep
                    {
                        Kind = kind,
                        X = st.X,
                        Y = st.Y,
                        Button = btn,
                        Keys = (st.Keys ?? "").Trim(),
                        DelayMs = RoutineRecorder.ClampDelayMs(st.DelayMs),
                        WindowTitle = (st.WindowTitle ?? "").Trim(),
                        ProcessName = (st.ProcessName ?? "").Trim()
                    });
                }
            }

            return new SavedRoutine
            {
                Id = string.IsNullOrWhiteSpace(src.Id) ? Guid.NewGuid().ToString("N") : src.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(src.Name) ? "Untitled Routine" : src.Name.Trim(),
                AppHint = (src.AppHint ?? "").Trim(),
                CreatedUtc = string.IsNullOrWhiteSpace(src.CreatedUtc)
                    ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                    : src.CreatedUtc.Trim(),
                Steps = steps
            };
        }

        private static string NormalizeText(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            var sb = new StringBuilder(s.Length);
            bool prevSpace = true;
            for (int i = 0; i < s.Length; i++)
            {
                char c = char.ToLowerInvariant(s[i]);
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(c);
                    prevSpace = false;
                }
                else if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            return sb.ToString().Trim();
        }

        private static string StripFillerWords(string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return "";
            List<string> tokens = TokenizeMeaningful(normalized);
            return string.Join(" ", tokens.ToArray());
        }

        private static List<string> TokenizeMeaningful(string normalized)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(normalized)) return list;
            string[] parts = normalized.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                if (!FillerWords.Contains(parts[i]))
                {
                    list.Add(parts[i]);
                }
            }
            return list;
        }

        private static double ComputeSimilarity(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return 1.0;
            int dist = LevenshteinDistance(a, b);
            int maxLen = Math.Max(a.Length, b.Length);
            return maxLen > 0 ? Math.Max(0.0, 1.0 - ((double)dist / maxLen)) : 0.0;
        }

        private static int LevenshteinDistance(string a, string b)
        {
            int n = a.Length;
            int m = b.Length;
            int[] prev = new int[m + 1];
            int[] curr = new int[m + 1];
            for (int j = 0; j <= m; j++) prev[j] = j;
            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= m; j++)
                {
                    int cost = (a[i - 1] == b[j - 1]) ? 0 : 1;
                    int del = prev[j] + 1;
                    int ins = curr[j - 1] + 1;
                    int sub = prev[j - 1] + cost;
                    int best = del < ins ? del : ins;
                    if (sub < best) best = sub;
                    curr[j] = best;
                }
                int[] swap = prev;
                prev = curr;
                curr = swap;
            }
            return prev[m];
        }
    }

    /// <summary>
    /// Teach-a-Routine macro recorder powered by SafetyHooks low-level click and key events.
    /// Never records Updraft's own window or password fields, caps routines at 40 steps,
    /// and clamps idle delays to at most 1500 ms.
    /// </summary>
    public sealed class RoutineRecorder : IDisposable
    {
        public const int MaxSteps = 40;
        public const int MaxDelayMs = 1500;

        private const int GWL_STYLE = -16;
        private const int ES_PASSWORD = 0x0020;
        private const int EM_GETPASSWORDCHAR = 0x00D2;

        private static readonly int OwnPid = Process.GetCurrentProcess().Id;

        private static readonly HashSet<string> SensitiveProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CredentialUIBroker",
            "consent",
            "KeePass",
            "KeePassXC",
            "1Password",
            "Bitwarden",
            "LastPass",
            "Dashlane",
            "LogonUI"
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public Win32.RECT rcCaret;
        }

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        private readonly SafetyHooks _hooks;
        private readonly object _lock = new object();
        private readonly List<RoutineStep> _steps = new List<RoutineStep>();
        private readonly Stopwatch _clock = new Stopwatch();
        private long _lastEventMs;
        private bool _isRecording;
        private bool _subscribed;
        private string _appHint = "";

        public bool IsRecording
        {
            get { lock (_lock) { return _isRecording; } }
        }

        public int StepCount
        {
            get { lock (_lock) { return _steps.Count; } }
        }

        public string AppHint
        {
            get { lock (_lock) { return _appHint; } }
        }

        public event Action<RoutineStep, int> StepRecorded;
        public event Action<string> RecordingStatusChanged;

        public RoutineRecorder(SafetyHooks hooks = null)
        {
            _hooks = hooks;
        }

        public static int ClampDelayMs(int rawDelayMs)
        {
            if (rawDelayMs <= 0) return 0;
            if (rawDelayMs > MaxDelayMs) return MaxDelayMs;
            return rawDelayMs;
        }

        public void StartRecording(string appHint = null)
        {
            lock (_lock)
            {
                _steps.Clear();
                _appHint = (appHint ?? "").Trim();
                _clock.Restart();
                _lastEventMs = 0;
                _isRecording = true;
                if (_hooks != null && !_subscribed)
                {
                    _hooks.RecordedClick += OnHookRecordedClick;
                    _hooks.RecordedKeyCombo += OnHookRecordedKeyCombo;
                    _subscribed = true;
                }
                if (_hooks != null)
                {
                    _hooks.SetRecordingEnabled(true);
                }
            }
            EmitStatus("Recording routine (0/" + MaxSteps + " steps)...");
        }

        public SavedRoutine StopRecording(string routineName)
        {
            List<RoutineStep> snapshot;
            string hint;
            lock (_lock)
            {
                StopHooksLocked();
                snapshot = new List<RoutineStep>(_steps);
                hint = _appHint;
            }
            EmitStatus("Recorded " + snapshot.Count + " step(s)");
            return new SavedRoutine
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = string.IsNullOrWhiteSpace(routineName) ? "New Routine" : routineName.Trim(),
                AppHint = hint,
                CreatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                Steps = snapshot
            };
        }

        public SavedRoutine StopAndSave(string routineName)
        {
            SavedRoutine routine = StopRecording(routineName);
            return RoutineStore.AddOrUpdate(routine);
        }

        public void CancelRecording()
        {
            lock (_lock)
            {
                StopHooksLocked();
                _steps.Clear();
            }
            EmitStatus("Routine recording cancelled");
        }

        public List<RoutineStep> GetRecordedStepsSnapshot()
        {
            lock (_lock)
            {
                return new List<RoutineStep>(_steps);
            }
        }

        private void StopHooksLocked()
        {
            _isRecording = false;
            _clock.Stop();
            if (_hooks != null)
            {
                _hooks.SetRecordingEnabled(false);
                if (_subscribed)
                {
                    _hooks.RecordedClick -= OnHookRecordedClick;
                    _hooks.RecordedKeyCombo -= OnHookRecordedKeyCombo;
                    _subscribed = false;
                }
            }
        }

        private void OnHookRecordedClick(int x, int y, string button)
        {
            if (Win32.WindowProcessIdAtPoint(new Point(x, y)) == OwnPid) return;

            string procName;
            string winTitle;
            ResolveWindowAtPoint(new Point(x, y), out procName, out winTitle);
            if (IsSensitiveContext(procName, winTitle)) return;

            AddStepInternal("click", x, y, button, "", procName, winTitle, null);
        }

        private void OnHookRecordedKeyCombo(string combo)
        {
            if (string.IsNullOrWhiteSpace(combo)) return;
            if (Win32.IsForegroundOwnProcess(OwnPid)) return;

            string procName;
            string winTitle;
            IntPtr fgHwnd = ResolveForegroundWindow(out procName, out winTitle);
            if (IsSensitiveContext(procName, winTitle)) return;
            if (IsFocusedPasswordField(fgHwnd)) return;

            AddStepInternal("key", 0, 0, "left", combo.Trim().ToLowerInvariant(), procName, winTitle, null);
        }

        /// <summary>
        /// Programmatically appends a step (used by tests and custom UI recorders),
        /// applying the exact same 40-step cap and 1500 ms delay clamping.
        /// </summary>
        public bool TryAddStep(RoutineStep step)
        {
            if (step == null) return false;
            return AddStepInternal(
                step.Kind,
                step.X,
                step.Y,
                step.Button,
                step.Keys,
                step.ProcessName,
                step.WindowTitle,
                step.DelayMs);
        }

        private bool AddStepInternal(
            string kind,
            int x,
            int y,
            string button,
            string keys,
            string processName,
            string windowTitle,
            int? explicitDelayMs)
        {
            RoutineStep added;
            int total;
            bool hitCap = false;

            lock (_lock)
            {
                if (!_isRecording) return false;
                if (_steps.Count >= MaxSteps)
                {
                    return false;
                }

                long nowMs = _clock.ElapsedMilliseconds;
                int delay;
                if (explicitDelayMs.HasValue)
                {
                    delay = ClampDelayMs(explicitDelayMs.Value);
                }
                else
                {
                    delay = _steps.Count == 0 ? 0 : ClampDelayMs((int)Math.Max(0L, nowMs - _lastEventMs));
                }
                _lastEventMs = nowMs;

                string normKind = (kind ?? "click").Trim().ToLowerInvariant();
                if (normKind != "click" && normKind != "key" && normKind != "wait") normKind = "click";
                string normBtn = (button ?? "left").Trim().ToLowerInvariant();
                if (normBtn != "left" && normBtn != "right" && normBtn != "middle") normBtn = "left";

                added = new RoutineStep
                {
                    Kind = normKind,
                    X = x,
                    Y = y,
                    Button = normBtn,
                    Keys = (keys ?? "").Trim(),
                    DelayMs = delay,
                    WindowTitle = (windowTitle ?? "").Trim(),
                    ProcessName = (processName ?? "").Trim()
                };

                if (string.IsNullOrEmpty(_appHint) && !string.IsNullOrEmpty(added.ProcessName))
                {
                    _appHint = added.ProcessName;
                }

                _steps.Add(added);
                total = _steps.Count;
                hitCap = (total >= MaxSteps);
            }

            var ev = StepRecorded;
            if (ev != null)
            {
                try { ev(added, total); } catch { }
            }

            EmitStatus(hitCap
                ? ("Recorded max " + MaxSteps + " steps (ready to save)")
                : ("Recording routine (" + total + "/" + MaxSteps + " steps)..."));

            return true;
        }

        private void EmitStatus(string status)
        {
            var ev = RecordingStatusChanged;
            if (ev == null) return;
            try { ev(status); } catch { }
        }

        private static void ResolveWindowAtPoint(Point pt, out string processName, out string windowTitle)
        {
            processName = "";
            windowTitle = "";
            try
            {
                IntPtr root = Win32.GetRootWindowAtPoint(pt);
                if (root == IntPtr.Zero) return;
                uint upid;
                Win32.GetWindowThreadProcessId(root, out upid);
                if (upid != 0)
                {
                    processName = Win32.GetProcessNameFast((int)upid);
                }
                var sb = new StringBuilder(256);
                Win32.GetWindowTextW(root, sb, sb.Capacity);
                windowTitle = sb.ToString().Trim();
            }
            catch { }
        }

        private static IntPtr ResolveForegroundWindow(out string processName, out string windowTitle)
        {
            processName = "";
            windowTitle = "";
            try
            {
                IntPtr fg = Win32.GetForegroundWindow();
                if (fg == IntPtr.Zero) return IntPtr.Zero;
                uint upid;
                Win32.GetWindowThreadProcessId(fg, out upid);
                if (upid != 0)
                {
                    processName = Win32.GetProcessNameFast((int)upid);
                }
                var sb = new StringBuilder(256);
                Win32.GetWindowTextW(fg, sb, sb.Capacity);
                windowTitle = sb.ToString().Trim();
                return fg;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        private static bool IsSensitiveContext(string processName, string windowTitle)
        {
            if (!string.IsNullOrEmpty(processName) && SensitiveProcesses.Contains(processName))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(windowTitle))
            {
                string low = windowTitle.ToLowerInvariant();
                if (low.Contains("windows security") ||
                    low.Contains("credential") ||
                    low.Contains("sign in") && low.Contains("password"))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsFocusedPasswordField(IntPtr fgHwnd)
        {
            // Fast Win32 check first (Edit controls with ES_PASSWORD or non-zero password char).
            try
            {
                if (fgHwnd != IntPtr.Zero)
                {
                    uint fgPid;
                    uint fgTid = Win32.GetWindowThreadProcessId(fgHwnd, out fgPid);
                    if (fgTid != 0)
                    {
                        var gui = new GUITHREADINFO();
                        gui.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
                        if (GetGUIThreadInfo(fgTid, ref gui) && gui.hwndFocus != IntPtr.Zero)
                        {
                            int style = Win32.GetWindowLong(gui.hwndFocus, GWL_STYLE);
                            if ((style & ES_PASSWORD) != 0) return true;
                            IntPtr pwdChar = Win32.SendMessage(gui.hwndFocus, EM_GETPASSWORDCHAR, IntPtr.Zero, IntPtr.Zero);
                            if (pwdChar != IntPtr.Zero) return true;
                        }
                    }
                }
            }
            catch { }

            // UI Automation check for Chromium / Electron / WPF / UWP password inputs.
            try
            {
                AutomationElement focused = AutomationElement.FocusedElement;
                if (focused != null)
                {
                    if (focused.Current.IsPassword) return true;
                    if (focused.Current.ControlType == ControlType.Edit)
                    {
                        string name = (focused.Current.Name ?? "").ToLowerInvariant();
                        if (name.Contains("password") || name.Contains("passcode") || name.Contains("passphrase"))
                        {
                            return true;
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        public static bool SelfTest(out string error)
        {
            error = null;
            string tmpFile = Path.Combine(Path.GetTempPath(), "updraft-routines-selftest-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                // 1. Delay clamping verification.
                if (ClampDelayMs(-25) != 0 || ClampDelayMs(420) != 420 || ClampDelayMs(8500) != MaxDelayMs)
                {
                    error = "Delay clamping produced unexpected values";
                    return false;
                }

                // 2. Step capping verification (40 max steps).
                using (var rec = new RoutineRecorder())
                {
                    rec.StartRecording("Resolve");
                    for (int i = 0; i < 48; i++)
                    {
                        rec.TryAddStep(new RoutineStep
                        {
                            Kind = (i % 2 == 0) ? "click" : "key",
                            X = 100 + i,
                            Y = 200 + i,
                            Button = "left",
                            Keys = "ctrl+s",
                            DelayMs = 4000,
                            ProcessName = "Resolve",
                            WindowTitle = "DaVinci Resolve"
                        });
                    }
                    SavedRoutine capped = rec.StopRecording("Export YouTube Render");
                    if (capped.Steps.Count != MaxSteps)
                    {
                        error = "Expected recorder to cap at " + MaxSteps + " steps, got " + capped.Steps.Count;
                        return false;
                    }
                    if (capped.Steps[0].DelayMs != MaxDelayMs)
                    {
                        error = "Expected recorded delay to clamp to " + MaxDelayMs + ", got " + capped.Steps[0].DelayMs;
                        return false;
                    }

                    // 3. RoutineStore save/load round-trip.
                    RoutineStore.AddOrUpdate(capped, tmpFile);
                    RoutineStore.AddOrUpdate(new SavedRoutine
                    {
                        Id = "r-clean",
                        Name = "Clean Up Audio",
                        AppHint = "Resolve",
                        Steps = new List<RoutineStep>
                        {
                            new RoutineStep { Kind = "key", Keys = "shift+7", DelayMs = 150, ProcessName = "Resolve" }
                        }
                    }, tmpFile);

                    List<SavedRoutine> loaded = RoutineStore.Load(tmpFile);
                    if (loaded.Count != 2)
                    {
                        error = "Expected 2 routines after round-trip, got " + loaded.Count;
                        return false;
                    }
                    if (loaded[1].Steps.Count != MaxSteps || loaded[1].AppHint != "Resolve")
                    {
                        error = "Routine metadata/steps mismatch after round-trip";
                        return false;
                    }

                    // 4. Fuzzy name lookup verification.
                    SavedRoutine exact = RoutineStore.FindByName("Export YouTube Render", loaded);
                    if (exact == null || exact.Name != "Export YouTube Render")
                    {
                        error = "Exact RoutineStore.FindByName lookup failed";
                        return false;
                    }
                    SavedRoutine spoken = RoutineStore.FindByName("run my youtube render routine", loaded);
                    if (spoken == null || spoken.Name != "Export YouTube Render")
                    {
                        error = "Spoken fuzzy RoutineStore.FindByName lookup failed";
                        return false;
                    }
                    SavedRoutine typo = RoutineStore.FindByName("clen up audo", loaded);
                    if (typo == null || typo.Name != "Clean Up Audio")
                    {
                        error = "Typo-tolerant fuzzy RoutineStore.FindByName lookup failed";
                        return false;
                    }

                    // 5. Delete verification.
                    if (!RoutineStore.Delete("r-clean", tmpFile) || RoutineStore.Load(tmpFile).Count != 1)
                    {
                        error = "RoutineStore.Delete failed";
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
            finally
            {
                try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                try { if (File.Exists(tmpFile + ".tmp")) File.Delete(tmpFile + ".tmp"); } catch { }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                StopHooksLocked();
            }
        }
    }

    /// <summary>
    /// Replays a SavedRoutine asynchronously through InputExecutor while checking
    /// CancellationToken before every delay and every step so Esc x 2 aborts immediately.
    /// </summary>
    public sealed class RoutineReplayer
    {
        private readonly InputExecutor _executor;
        private readonly ScreenCapturer _capturer;

        public event Action<int, int, RoutineStep> StepExecuting;
        public event Action<string> StatusChanged;

        public RoutineReplayer(InputExecutor executor, ScreenCapturer capturer = null)
        {
            _executor = executor;
            _capturer = capturer ?? ExtractCapturer(executor);
        }

        private static ScreenCapturer ExtractCapturer(InputExecutor executor)
        {
            if (executor == null) return null;
            try
            {
                FieldInfo fi = typeof(InputExecutor).GetField("_capturer", BindingFlags.Instance | BindingFlags.NonPublic);
                if (fi != null)
                {
                    return fi.GetValue(executor) as ScreenCapturer;
                }
            }
            catch { }
            return null;
        }

        public async Task<RoutineReplayResult> ReplayAsync(SavedRoutine routine, CancellationToken ct, bool driveConsent = true)
        {
            var result = new RoutineReplayResult();
            if (_executor == null)
            {
                result.Error = "InputExecutor is not initialized";
                return result;
            }
            if (routine == null || routine.Steps == null || routine.Steps.Count == 0)
            {
                result.Error = "Routine has no steps to replay";
                return result;
            }

            result.TotalSteps = routine.Steps.Count;
            EmitStatus("Replaying \"" + routine.Name + "\" (" + result.TotalSteps + " steps)...");

            try
            {
                for (int i = 0; i < routine.Steps.Count; i++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        result.Cancelled = true;
                        EmitStatus("Routine stopped");
                        return result;
                    }

                    RoutineStep step = routine.Steps[i];
                    if (step == null) continue;

                    int delayMs = RoutineRecorder.ClampDelayMs(step.DelayMs);
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs, ct);
                    }

                    if (ct.IsCancellationRequested)
                    {
                        result.Cancelled = true;
                        EmitStatus("Routine stopped");
                        return result;
                    }

                    EmitStep(i + 1, result.TotalSteps, step);

                    string kind = (step.Kind ?? "click").Trim().ToLowerInvariant();
                    if (kind == "wait")
                    {
                        // Delay was already awaited above; if delayMs was 0, pause briefly.
                        if (delayMs == 0)
                        {
                            await Task.Delay(120, ct);
                        }
                        result.StepsExecuted++;
                        continue;
                    }

                    string cmdLine;
                    if (kind == "key")
                    {
                        if (string.IsNullOrWhiteSpace(step.Keys)) continue;
                        cmdLine = "press " + step.Keys.Trim();
                    }
                    else
                    {
                        Point framePt = new Point(step.X, step.Y);
                        if (_capturer != null)
                        {
                            framePt = _capturer.ScreenToFrame(0, framePt);
                        }
                        string btn = (step.Button ?? "left").Trim().ToLowerInvariant();
                        if (btn != "left" && btn != "right" && btn != "middle") btn = "left";
                        cmdLine = btn == "left"
                            ? string.Format(CultureInfo.InvariantCulture, "click {0} {1}", framePt.X, framePt.Y)
                            : string.Format(CultureInfo.InvariantCulture, "click {0} {1} {2}", framePt.X, framePt.Y, btn);
                    }

                    ExecOutcome outcome = await Task.Run(() => _executor.Execute(cmdLine, "drive", 0, driveConsent), ct);
                    if (outcome == null || !outcome.Ok)
                    {
                        result.Ok = false;
                        result.Error = (outcome != null && !string.IsNullOrEmpty(outcome.Error))
                            ? outcome.Error
                            : ("Step " + (i + 1) + " failed");
                        EmitStatus("Routine stopped: " + result.Error);
                        return result;
                    }
                    result.StepsExecuted++;
                }

                result.Ok = true;
                EmitStatus("Finished routine \"" + routine.Name + "\" (" + result.StepsExecuted + " steps)");
                return result;
            }
            catch (OperationCanceledException)
            {
                try { _executor.ReleaseAllHeld(); } catch { }
                result.Cancelled = true;
                result.Ok = false;
                EmitStatus("Routine stopped");
                return result;
            }
            catch (Exception ex)
            {
                try { _executor.ReleaseAllHeld(); } catch { }
                result.Ok = false;
                result.Error = ex.Message;
                EmitStatus("Routine error: " + ex.Message);
                return result;
            }
        }

        private void EmitStep(int stepNum, int totalSteps, RoutineStep step)
        {
            var ev = StepExecuting;
            if (ev == null) return;
            try { ev(stepNum, totalSteps, step); } catch { }
        }

        private void EmitStatus(string status)
        {
            var ev = StatusChanged;
            if (ev == null) return;
            try { ev(status); } catch { }
        }
    }
}
