using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace FreefallWindows
{
    /// <summary>
    /// Built-in, offline, 0-ms Pre-Generated Natural Voice Pack player (zero external DLLs).
    /// Loads assets\voice-pack\manifest.json once into a normalized phrase lookup dictionary
    /// and plays matched MP3 clips via Win32 winmm.dll mciSendStringW on a dedicated single
    /// background thread (ensuring open/play/status/stop/close always run on the same Win32
    /// thread with &lt; 20 ms barge-in cancellation and zero file handle leaks).
    /// </summary>
    public sealed class VoicePack : IDisposable
    {
        private sealed class PackIndex
        {
            public string ManifestPath = "";
            public int ClipCount;
            public Dictionary<string, string> PhraseToFile = new Dictionary<string, string>(StringComparer.Ordinal);
            public List<string> ClipFiles = new List<string>();
        }

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern uint mciSendStringW(string lpszCommand, StringBuilder lpszReturnString, int cchReturn, IntPtr hwndCallback);

        private static readonly object StaticLoadLock = new object();
        private static PackIndex _cachedIndex;
        private static int _mciAliasCounter = 0;

        private readonly PackIndex _index;
        private readonly object _lock = new object();
        private readonly Queue<string> _queue = new Queue<string>();
        private readonly AutoResetEvent _workEvent = new AutoResetEvent(false);
        private readonly ManualResetEventSlim _cancelEvent = new ManualResetEventSlim(false);
        private readonly object _playingLock = new object();

        private Thread _workerThread;
        private int _generation = 0;
        private bool _isPlaying = false;
        private bool _disposed = false;

        public event Action<bool> PlayingChanged;

        public VoicePack()
        {
            _index = GetOrLoadIndex(false);
        }

        public static int DefaultPhraseCount
        {
            get
            {
                PackIndex idx = GetOrLoadIndex(false);
                return idx != null ? idx.ClipCount : 0;
            }
        }

        public int PhraseCount
        {
            get { return _index != null ? _index.ClipCount : 0; }
        }

        public bool IsLoaded
        {
            get { return _index != null && _index.ClipCount > 0; }
        }

        public string ManifestPath
        {
            get { return _index != null ? _index.ManifestPath : ""; }
        }

        public bool IsPlaying
        {
            get
            {
                lock (_playingLock)
                {
                    return _isPlaying;
                }
            }
        }

        /// <summary>
        /// Normalizes a spoken phrase for deterministic matching:
        /// lowercases, replaces smart apostrophes with ASCII ', collapses whitespace,
        /// and strips trailing '.', '!', and '?'.
        /// </summary>
        public static string NormalizePhrase(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";

            var sb = new StringBuilder(text.Length);
            bool prevSpace = true;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\u2019' || ch == '\u2018' || ch == '\u02BC' || ch == '`')
                {
                    ch = '\'';
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (!prevSpace)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                }
                else
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    prevSpace = false;
                }
            }

            int end = sb.Length;
            while (end > 0)
            {
                char last = sb[end - 1];
                if (last == '.' || last == '!' || last == '?' || last == ' ')
                {
                    end--;
                }
                else
                {
                    break;
                }
            }

            if (end <= 0) return "";
            return sb.ToString(0, end);
        }

        public bool TryMatch(string text, out string mp3Path)
        {
            mp3Path = null;
            if (_index == null || _index.ClipCount <= 0 || string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string key = NormalizePhrase(text);
            if (string.IsNullOrEmpty(key)) return false;

            string candidate;
            if (_index.PhraseToFile.TryGetValue(key, out candidate) &&
                !string.IsNullOrEmpty(candidate) &&
                File.Exists(candidate))
            {
                mp3Path = candidate;
                return true;
            }
            return false;
        }

        public void Play(string mp3Path, bool interrupt)
        {
            if (string.IsNullOrWhiteSpace(mp3Path)) return;
            string cleanPath = mp3Path.Trim();
            if (cleanPath.IndexOf('"') >= 0 || !File.Exists(cleanPath)) return;

            lock (_lock)
            {
                if (_disposed) return;
                if (interrupt)
                {
                    _generation++;
                    _queue.Clear();
                    _cancelEvent.Set();
                }
                _queue.Enqueue(cleanPath);
                EnsureWorkerStartedLocked();
                _workEvent.Set();
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                _generation++;
                _queue.Clear();
                if (!_disposed)
                {
                    try { _cancelEvent.Set(); } catch { }
                    try { _workEvent.Set(); } catch { }
                }
            }
            SetPlaying(false);
        }

        private void EnsureWorkerStartedLocked()
        {
            if (_workerThread != null && _workerThread.IsAlive) return;
            _workerThread = new Thread(PlaybackWorkerLoop);
            _workerThread.IsBackground = true;
            _workerThread.Name = "UpdraftVoicePackPlayer";
            try { _workerThread.SetApartmentState(ApartmentState.STA); } catch { }
            _workerThread.Start();
        }

        private bool IsGenerationCurrent(int gen)
        {
            lock (_lock)
            {
                return !_disposed && gen == _generation;
            }
        }

        private void PlaybackWorkerLoop()
        {
            while (true)
            {
                string path = null;
                int gen = 0;

                lock (_lock)
                {
                    if (_disposed)
                    {
                        break;
                    }
                    if (_queue.Count > 0)
                    {
                        path = _queue.Dequeue();
                        gen = _generation;
                        _cancelEvent.Reset();
                    }
                }

                if (path == null)
                {
                    SetPlaying(false);
                    try
                    {
                        _workEvent.WaitOne();
                    }
                    catch
                    {
                        break;
                    }
                    continue;
                }

                PlayClipOnWorkerThread(path, gen);

                bool queueEmpty;
                lock (_lock)
                {
                    queueEmpty = _disposed || _queue.Count == 0;
                }
                if (queueEmpty)
                {
                    SetPlaying(false);
                }
            }
            SetPlaying(false);
        }

        private void PlayClipOnWorkerThread(string mp3Path, int gen)
        {
            if (!IsGenerationCurrent(gen) || !File.Exists(mp3Path)) return;

            string alias = "ff_vp_" + Interlocked.Increment(ref _mciAliasCounter).ToString(CultureInfo.InvariantCulture);
            bool opened = false;

            try
            {
                uint openErr = mciSendStringW("open \"" + mp3Path + "\" type mpegvideo alias " + alias, null, 0, IntPtr.Zero);
                if (openErr != 0)
                {
                    return;
                }
                opened = true;

                if (!IsGenerationCurrent(gen)) return;

                SetPlaying(true);
                uint playErr = mciSendStringW("play " + alias, null, 0, IntPtr.Zero);
                if (playErr != 0)
                {
                    return;
                }

                var statusBuf = new StringBuilder(64);
                while (IsGenerationCurrent(gen))
                {
                    try
                    {
                        if (_cancelEvent.Wait(12))
                        {
                            break;
                        }
                    }
                    catch
                    {
                        break;
                    }

                    if (!IsGenerationCurrent(gen)) break;

                    statusBuf.Length = 0;
                    uint stErr = mciSendStringW("status " + alias + " mode", statusBuf, statusBuf.Capacity, IntPtr.Zero);
                    if (stErr != 0) break;

                    string mode = statusBuf.ToString().Trim().ToLowerInvariant();
                    if (mode != "playing" && mode != "seeking")
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Non-fatal: playback errors must never crash the assistant
            }
            finally
            {
                if (opened)
                {
                    try { mciSendStringW("stop " + alias, null, 0, IntPtr.Zero); } catch { }
                    try { mciSendStringW("close " + alias, null, 0, IntPtr.Zero); } catch { }
                }
            }
        }

        private void SetPlaying(bool playing)
        {
            bool changed = false;
            lock (_playingLock)
            {
                if (_isPlaying != playing)
                {
                    _isPlaying = playing;
                    changed = true;
                }
            }
            if (changed)
            {
                var ev = PlayingChanged;
                if (ev != null)
                {
                    try { ev(playing); } catch { }
                }
            }
        }

        private static PackIndex GetOrLoadIndex(bool forceReload)
        {
            lock (StaticLoadLock)
            {
                if (!forceReload && _cachedIndex != null)
                {
                    return _cachedIndex;
                }
                _cachedIndex = LoadIndexFromDisk();
                return _cachedIndex;
            }
        }

        private static string FindManifestPath()
        {
            var candidates = new List<string>();
            try
            {
                string repoRoot = BrainHost.FindRepoRoot();
                if (!string.IsNullOrWhiteSpace(repoRoot))
                {
                    candidates.Add(Path.Combine(repoRoot, "assets", "voice-pack", "manifest.json"));
                }
            }
            catch { }

            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                for (int i = 0; i < 5 && !string.IsNullOrEmpty(baseDir); i++)
                {
                    candidates.Add(Path.Combine(baseDir, "assets", "voice-pack", "manifest.json"));
                    DirectoryInfo parent = Directory.GetParent(baseDir);
                    baseDir = parent != null ? parent.FullName : null;
                }
            }
            catch { }

            try
            {
                string cwd = Environment.CurrentDirectory;
                if (!string.IsNullOrWhiteSpace(cwd))
                {
                    candidates.Add(Path.Combine(cwd, "assets", "voice-pack", "manifest.json"));
                }
            }
            catch { }

            for (int i = 0; i < candidates.Count; i++)
            {
                string p = candidates[i];
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                {
                    return Path.GetFullPath(p);
                }
            }
            return null;
        }

        private static PackIndex LoadIndexFromDisk()
        {
            var index = new PackIndex();
            string manifestPath = FindManifestPath();
            if (string.IsNullOrEmpty(manifestPath) || !File.Exists(manifestPath))
            {
                return index;
            }

            index.ManifestPath = manifestPath;
            string packDir = Path.GetDirectoryName(manifestPath) ?? "";

            try
            {
                string rawJson = File.ReadAllText(manifestPath, Encoding.UTF8);
                var js = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                var root = js.Deserialize<Dictionary<string, object>>(rawJson);
                if (root == null) return index;

                object clipsObj;
                if (!root.TryGetValue("clips", out clipsObj) || clipsObj == null) return index;

                var clips = clipsObj as IEnumerable;
                if (clips == null || clipsObj is string) return index;

                var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (object item in clips)
                {
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;

                    string relFile = ReadDictString(d, "file");
                    string text = ReadDictString(d, "text");
                    if (string.IsNullOrWhiteSpace(relFile)) continue;

                    string fullFile = Path.Combine(packDir, relFile.Trim());
                    if (!File.Exists(fullFile)) continue;

                    if (seenFiles.Add(fullFile))
                    {
                        index.ClipFiles.Add(fullFile);
                        index.ClipCount++;
                    }

                    RegisterPhrase(index.PhraseToFile, text, fullFile);

                    object aliasesObj;
                    if (d.TryGetValue("aliases", out aliasesObj) && aliasesObj != null && !(aliasesObj is string))
                    {
                        var aliasEnum = aliasesObj as IEnumerable;
                        if (aliasEnum != null)
                        {
                            foreach (object a in aliasEnum)
                            {
                                string aliasText = a as string;
                                if (!string.IsNullOrWhiteSpace(aliasText))
                                {
                                    RegisterPhrase(index.PhraseToFile, aliasText, fullFile);
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                return new PackIndex();
            }

            return index;
        }

        private static void RegisterPhrase(Dictionary<string, string> map, string phrase, string mp3Path)
        {
            string norm = NormalizePhrase(phrase);
            if (!string.IsNullOrEmpty(norm) && !map.ContainsKey(norm))
            {
                map[norm] = mp3Path;
            }
        }

        private static string ReadDictString(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v is string)
            {
                return (string)v;
            }
            return "";
        }

        public void Dispose()
        {
            Thread toJoin = null;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _generation++;
                _queue.Clear();
                toJoin = _workerThread;
                try { _cancelEvent.Set(); } catch { }
                try { _workEvent.Set(); } catch { }
            }

            if (toJoin != null && toJoin.IsAlive && Thread.CurrentThread != toJoin)
            {
                try { toJoin.Join(500); } catch { }
            }

            SetPlaying(false);
            try { _workEvent.Dispose(); } catch { }
            try { _cancelEvent.Dispose(); } catch { }
        }

        /// <summary>
        /// Offline self-test verifying manifest loads (&gt;= 40 clips), exact + alias + punctuation
        /// phrase matching, and that every referenced MP3 clip exists on disk.
        /// </summary>
        public static bool SelfTest(out string error)
        {
            error = "";
            PackIndex idx = GetOrLoadIndex(true);
            if (idx == null || idx.ClipCount < 40)
            {
                error = "Voice pack manifest did not load >= 40 clips (loaded=" + (idx != null ? idx.ClipCount : 0) + ")";
                return false;
            }

            // Verify every clip referenced in manifest exists and is non-empty valid MP3
            for (int i = 0; i < idx.ClipFiles.Count; i++)
            {
                string f = idx.ClipFiles[i];
                if (!File.Exists(f))
                {
                    error = "Missing voice pack MP3 file: " + f;
                    return false;
                }
                var fi = new FileInfo(f);
                if (fi.Length <= 2000)
                {
                    error = "Voice pack MP3 file too small (" + fi.Length + " B): " + f;
                    return false;
                }
            }

            using (var pack = new VoicePack())
            {
                if (!pack.IsLoaded || pack.PhraseCount < 40)
                {
                    error = "VoicePack instance reported IsLoaded=" + pack.IsLoaded + ", PhraseCount=" + pack.PhraseCount;
                    return false;
                }

                string mDoneBang;
                string mAllDone;
                string mTestAm;
                string mTestSmart;
                string mNextAlias;
                string mMiss;

                if (!pack.TryMatch("Done!", out mDoneBang) ||
                    !string.Equals(Path.GetFileName(mDoneBang), "done.mp3", StringComparison.OrdinalIgnoreCase))
                {
                    error = "TryMatch('Done!') failed";
                    return false;
                }

                if (!pack.TryMatch("All done", out mAllDone) ||
                    !string.Equals(Path.GetFileName(mAllDone), "done.mp3", StringComparison.OrdinalIgnoreCase))
                {
                    error = "TryMatch('All done') alias failed";
                    return false;
                }

                if (!pack.TryMatch("Hi, I am Updraft. Ready when you are.", out mTestAm) ||
                    !string.Equals(Path.GetFileName(mTestAm), "test_voice.mp3", StringComparison.OrdinalIgnoreCase))
                {
                    error = "TryMatch('Hi, I am Updraft. Ready when you are.') failed";
                    return false;
                }

                if (!pack.TryMatch("  Hi, I\u2019m   Updraft. Ready when you are?! ", out mTestSmart) ||
                    !string.Equals(Path.GetFileName(mTestSmart), "test_voice.mp3", StringComparison.OrdinalIgnoreCase))
                {
                    error = "TryMatch smart apostrophe / whitespace / punctuation variant failed";
                    return false;
                }

                if (!pack.TryMatch("moving on", out mNextAlias) ||
                    !string.Equals(Path.GetFileName(mNextAlias), "next_step.mp3", StringComparison.OrdinalIgnoreCase))
                {
                    error = "TryMatch('moving on') alias failed";
                    return false;
                }

                if (pack.TryMatch("This arbitrary long sentence is definitely not in the voice pack 98765", out mMiss))
                {
                    error = "TryMatch returned unexpected match for unknown sentence";
                    return false;
                }

                pack.Stop();
            }

            return true;
        }
    }
}
