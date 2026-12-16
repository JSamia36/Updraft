using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FreefallWindows
{
    public sealed class NeuralVoiceInfo
    {
        public string VoiceId = "";
        public string ShortName = "";
        public string DisplayLabel = "";
    }

    public sealed class NeuralTestResult
    {
        public bool Ok;
        public int ElapsedMs;
        public int AudioBytes;
        public string ErrorMessage = "";
    }

    /// <summary>
    /// Free Built-In Neural TTS client powered by the local Updraft brain endpoint
    /// (POST http://127.0.0.1:&lt;port&gt;/v1/tts -> raw audio/mpeg bytes).
    /// Features a 32-entry LRU in-memory MP3 cache for 0 ms replay and a dedicated STA
    /// Win32 winmm mciSendStringW playback worker with &lt; 15 ms instant Stop() barge-in
    /// and deterministic temp .mp3 cleanup (zero file handle leaks, zero external DLLs).
    /// </summary>
    public sealed class NeuralTts : IDisposable
    {
        public const string DefaultVoiceId = "en-US-AvaMultilingualNeural";
        public const string TestSamplePhrase = "Hi, I'm Updraft. Your free built-in neural voice is ready.";
        public const int DefaultPort = 8765;
        public const int RequestTimeoutMs = 6000;
        public const int MaxCachedPhrases = 32;
        public const int MaxCachedTextLength = 320;
        public const int MaxPrefetchTextLength = 600;
        public const int MaxCachedAudioBytes = 512 * 1024;

        public static readonly NeuralVoiceInfo[] BuiltInVoices = new[]
        {
            new NeuralVoiceInfo
            {
                VoiceId = "en-US-AvaMultilingualNeural",
                ShortName = "Ava",
                DisplayLabel = "Ava \u2014 Natural Female (Default)"
            },
            new NeuralVoiceInfo
            {
                VoiceId = "en-US-AndrewMultilingualNeural",
                ShortName = "Andrew",
                DisplayLabel = "Andrew \u2014 Natural Male"
            },
            new NeuralVoiceInfo
            {
                VoiceId = "en-US-AriaNeural",
                ShortName = "Aria",
                DisplayLabel = "Aria \u2014 Crisp Female"
            },
            new NeuralVoiceInfo
            {
                VoiceId = "en-US-BrianMultilingualNeural",
                ShortName = "Brian",
                DisplayLabel = "Brian \u2014 Friendly Male"
            },
            new NeuralVoiceInfo
            {
                VoiceId = "en-US-EmmaMultilingualNeural",
                ShortName = "Emma",
                DisplayLabel = "Emma \u2014 Bright Female"
            }
        };

        private sealed class SpeakJob
        {
            public string Text;
            public int Port;
            public string VoiceId;
            public int Rate;
            public byte[] PreloadedMp3;
            public string PrefetchNextText;
            public Action<string, string> OnFallback;
        }

        private sealed class CacheEntry
        {
            public string Key;
            public byte[] Mp3Bytes;
        }

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern uint mciSendStringW(string lpszCommand, StringBuilder lpszReturnString, int cchReturn, IntPtr hwndCallback);

        private static int _mciAliasCounter = 0;

        private readonly object _lock = new object();
        private readonly Queue<SpeakJob> _queue = new Queue<SpeakJob>();
        private readonly AutoResetEvent _workEvent = new AutoResetEvent(false);
        private readonly ManualResetEventSlim _cancelEvent = new ManualResetEventSlim(false);
        private readonly object _cacheLock = new object();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cacheMap = new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.Ordinal);
        private readonly LinkedList<CacheEntry> _cacheLru = new LinkedList<CacheEntry>();
        private readonly object _playingLock = new object();
        private readonly object _prefetchLock = new object();
        private readonly Dictionary<string, Task> _inFlightPrefetches = new Dictionary<string, Task>(StringComparer.Ordinal);
        private readonly List<HttpWebRequest> _activePrefetchRequests = new List<HttpWebRequest>();

        private Thread _workerThread;
        private HttpWebRequest _activeRequest;
        private int _generation = 0;
        private bool _isPlaying = false;
        private bool _disposed = false;

        public int BrainPort = DefaultPort;

        public event Action<bool> PlayingChanged;
        public event Action<string> ErrorOccurred;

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

        public int CacheCount
        {
            get
            {
                lock (_cacheLock)
                {
                    return _cacheLru.Count;
                }
            }
        }

        public static string NormalizeVoiceId(string voiceId)
        {
            string v = (voiceId ?? "").Trim();
            return string.IsNullOrEmpty(v) ? DefaultVoiceId : v;
        }

        public static string GetShortVoiceName(string voiceId)
        {
            string norm = NormalizeVoiceId(voiceId);
            for (int i = 0; i < BuiltInVoices.Length; i++)
            {
                if (string.Equals(BuiltInVoices[i].VoiceId, norm, StringComparison.OrdinalIgnoreCase))
                {
                    return BuiltInVoices[i].ShortName;
                }
            }
            return norm;
        }

        public static int NormalizeRate(int rate)
        {
            if (rate < -10) return -10;
            if (rate > 10) return 10;
            return rate;
        }

        /// <summary>
        /// Maps Updraft speech rate (-10..+10) to edge-tts style percent delta (-50%..+50%).
        /// </summary>
        public static string MapRateToPercentString(int rate)
        {
            int clamped = NormalizeRate(rate);
            int pct = clamped * 5;
            return (pct >= 0 ? "+" : "") + pct.ToString(CultureInfo.InvariantCulture) + "%";
        }

        public static string BuildEndpointUrl(int port)
        {
            int effectivePort = (port >= 1 && port <= 65535) ? port : DefaultPort;
            return "http://127.0.0.1:" + effectivePort.ToString(CultureInfo.InvariantCulture) + "/v1/tts";
        }

        public static bool IsValidLocalTtsUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            if (trimmed.IndexOf('\r') >= 0 || trimmed.IndexOf('\n') >= 0 || trimmed.IndexOf('"') >= 0) return false;
            Uri uri;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
            if (!string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)) return false;
            if (uri.Port < 1 || uri.Port > 65535) return false;
            return string.Equals(uri.AbsolutePath, "/v1/tts", StringComparison.Ordinal);
        }

        public static string BuildCacheKey(string voiceId, int rate, string text)
        {
            return NormalizeVoiceId(voiceId) + "|" +
                   NormalizeRate(rate).ToString(CultureInfo.InvariantCulture) + "|" +
                   (text ?? "");
        }

        public void ClearCache()
        {
            lock (_cacheLock)
            {
                _cacheMap.Clear();
                _cacheLru.Clear();
            }
        }

        public bool TryGetCached(string key, out byte[] mp3Bytes)
        {
            lock (_cacheLock)
            {
                LinkedListNode<CacheEntry> node;
                if (_cacheMap.TryGetValue(key, out node) && node != null && node.Value != null)
                {
                    _cacheLru.Remove(node);
                    _cacheLru.AddFirst(node);
                    mp3Bytes = node.Value.Mp3Bytes;
                    return true;
                }
            }
            mp3Bytes = null;
            return false;
        }

        public void PutCached(string key, byte[] mp3Bytes)
        {
            if (string.IsNullOrEmpty(key) || mp3Bytes == null || mp3Bytes.Length == 0 || mp3Bytes.Length > MaxCachedAudioBytes)
            {
                return;
            }
            lock (_cacheLock)
            {
                LinkedListNode<CacheEntry> existing;
                if (_cacheMap.TryGetValue(key, out existing) && existing != null)
                {
                    existing.Value.Mp3Bytes = mp3Bytes;
                    _cacheLru.Remove(existing);
                    _cacheLru.AddFirst(existing);
                    return;
                }

                var entry = new CacheEntry { Key = key, Mp3Bytes = mp3Bytes };
                var node = new LinkedListNode<CacheEntry>(entry);
                _cacheLru.AddFirst(node);
                _cacheMap[key] = node;

                while (_cacheLru.Count > MaxCachedPhrases)
                {
                    var last = _cacheLru.Last;
                    if (last == null) break;
                    _cacheLru.RemoveLast();
                    if (last.Value != null && !string.IsNullOrEmpty(last.Value.Key))
                    {
                        _cacheMap.Remove(last.Value.Key);
                    }
                }
            }
        }

        public void Speak(
            string text,
            int brainPort,
            string voiceId,
            int rate,
            bool interrupt,
            Action<string, string> onFallback)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string clean = text.Trim();
            if (clean.Length > 4000) clean = clean.Substring(0, 4000);

            int effectivePort = (brainPort >= 1 && brainPort <= 65535) ? brainPort : BrainPort;
            HttpWebRequest reqToAbort = null;

            lock (_lock)
            {
                if (_disposed) return;
                if (interrupt)
                {
                    _generation++;
                    _queue.Clear();
                    reqToAbort = _activeRequest;
                    _activeRequest = null;
                    _cancelEvent.Set();
                }
                _queue.Enqueue(new SpeakJob
                {
                    Text = clean,
                    Port = effectivePort,
                    VoiceId = NormalizeVoiceId(voiceId),
                    Rate = NormalizeRate(rate),
                    OnFallback = onFallback
                });
                EnsureWorkerStartedLocked();
                _workEvent.Set();
            }

            if (reqToAbort != null)
            {
                try { reqToAbort.Abort(); } catch { }
            }
            if (interrupt)
            {
                AbortAllPrefetchRequests();
            }
        }

        public void SpeakSentences(
            IList<string> sentences,
            int brainPort,
            string voiceId,
            int rate,
            bool interrupt,
            Action<string, string> onFallback)
        {
            if (sentences == null || sentences.Count == 0) return;

            var cleaned = new List<string>(sentences.Count);
            for (int i = 0; i < sentences.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(sentences[i]))
                {
                    string s = sentences[i].Trim();
                    if (s.Length > 4000) s = s.Substring(0, 4000);
                    cleaned.Add(s);
                }
            }
            if (cleaned.Count == 0) return;

            int effectivePort = (brainPort >= 1 && brainPort <= 65535) ? brainPort : BrainPort;
            string normVoice = NormalizeVoiceId(voiceId);
            int normRate = NormalizeRate(rate);
            HttpWebRequest reqToAbort = null;
            int genSnapshot = 0;

            lock (_lock)
            {
                if (_disposed) return;
                if (interrupt)
                {
                    _generation++;
                    _queue.Clear();
                    reqToAbort = _activeRequest;
                    _activeRequest = null;
                    _cancelEvent.Set();
                }
                genSnapshot = _generation;

                for (int i = 0; i < cleaned.Count; i++)
                {
                    _queue.Enqueue(new SpeakJob
                    {
                        Text = cleaned[i],
                        Port = effectivePort,
                        VoiceId = normVoice,
                        Rate = normRate,
                        PrefetchNextText = (i + 1 < cleaned.Count) ? cleaned[i + 1] : null,
                        OnFallback = onFallback
                    });
                }
                EnsureWorkerStartedLocked();
                _workEvent.Set();
            }

            if (reqToAbort != null)
            {
                try { reqToAbort.Abort(); } catch { }
            }
            if (interrupt)
            {
                AbortAllPrefetchRequests();
            }

            if (cleaned.Count >= 2)
            {
                StartPrefetchForGeneration(cleaned[1], effectivePort, normVoice, normRate, genSnapshot);
            }
        }

        public Task PrefetchAsync(string text, int brainPort, string voiceId, int rate)
        {
            int gen;
            lock (_lock)
            {
                if (_disposed) return Task.FromResult(0);
                gen = _generation;
            }
            return StartPrefetchForGeneration(text, brainPort, voiceId, rate, gen);
        }

        private Task StartPrefetchForGeneration(string text, int brainPort, string voiceId, int rate, int gen)
        {
            if (string.IsNullOrWhiteSpace(text)) return Task.FromResult(0);
            string clean = text.Trim();
            if (clean.Length == 0 || clean.Length > MaxPrefetchTextLength) return Task.FromResult(0);

            int effectivePort = (brainPort >= 1 && brainPort <= 65535) ? brainPort : BrainPort;
            string normVoice = NormalizeVoiceId(voiceId);
            int normRate = NormalizeRate(rate);
            string cacheKey = BuildCacheKey(normVoice, normRate, clean);

            byte[] existing;
            if (TryGetCached(cacheKey, out existing) && existing != null && existing.Length >= 128)
            {
                return Task.FromResult(0);
            }

            lock (_prefetchLock)
            {
                Task inFlight;
                if (_inFlightPrefetches.TryGetValue(cacheKey, out inFlight) && inFlight != null && !inFlight.IsCompleted)
                {
                    return inFlight;
                }

                Task task = Task.Run(delegate
                {
                    try
                    {
                        if (!IsGenerationCurrent(gen)) return;
                        byte[] mp3 = FetchMp3ForPrefetch(clean, effectivePort, normVoice, normRate, gen);
                        if (mp3 != null && mp3.Length >= 128 && IsGenerationCurrent(gen))
                        {
                            PutCached(cacheKey, mp3);
                        }
                    }
                    catch { }
                    finally
                    {
                        lock (_prefetchLock)
                        {
                            Task cur;
                            if (_inFlightPrefetches.TryGetValue(cacheKey, out cur) && cur != null && cur.IsCompleted)
                            {
                                _inFlightPrefetches.Remove(cacheKey);
                            }
                        }
                    }
                });
                _inFlightPrefetches[cacheKey] = task;
                return task;
            }
        }

        private void AbortAllPrefetchRequests()
        {
            List<HttpWebRequest> toAbort = null;
            lock (_prefetchLock)
            {
                if (_activePrefetchRequests.Count > 0)
                {
                    toAbort = new List<HttpWebRequest>(_activePrefetchRequests);
                    _activePrefetchRequests.Clear();
                }
                _inFlightPrefetches.Clear();
            }
            if (toAbort != null)
            {
                for (int i = 0; i < toAbort.Count; i++)
                {
                    try { toAbort[i].Abort(); } catch { }
                }
            }
        }

        private void WaitForInFlightPrefetch(string cacheKey, int gen)
        {
            Task inFlight = null;
            lock (_prefetchLock)
            {
                _inFlightPrefetches.TryGetValue(cacheKey, out inFlight);
            }
            if (inFlight == null || inFlight.IsCompleted) return;

            var sw = Stopwatch.StartNew();
            while (!inFlight.IsCompleted && IsGenerationCurrent(gen) && sw.ElapsedMilliseconds < RequestTimeoutMs)
            {
                try
                {
                    if (_cancelEvent.Wait(10)) break;
                }
                catch
                {
                    break;
                }
            }
        }

        public void Stop()
        {
            HttpWebRequest reqToAbort = null;
            lock (_lock)
            {
                _generation++;
                _queue.Clear();
                reqToAbort = _activeRequest;
                _activeRequest = null;
                if (!_disposed)
                {
                    try { _cancelEvent.Set(); } catch { }
                    try { _workEvent.Set(); } catch { }
                }
            }
            if (reqToAbort != null)
            {
                try { reqToAbort.Abort(); } catch { }
            }
            AbortAllPrefetchRequests();
            SetPlaying(false);
        }

        public Task<NeuralTestResult> TestVoiceAsync(int port, string voice, int rate)
        {
            int effectivePort = (port >= 1 && port <= 65535) ? port : BrainPort;
            string cleanVoice = NormalizeVoiceId(voice);
            int cleanRate = NormalizeRate(rate);

            return Task.Run(delegate
            {
                Stop();
                int gen;
                lock (_lock)
                {
                    if (_disposed)
                    {
                        return new NeuralTestResult
                        {
                            Ok = false,
                            ElapsedMs = 0,
                            AudioBytes = 0,
                            ErrorMessage = "Neural TTS engine disposed."
                        };
                    }
                    gen = _generation;
                }

                var sw = Stopwatch.StartNew();
                try
                {
                    byte[] mp3 = FetchMp3FromBrain(TestSamplePhrase, effectivePort, cleanVoice, cleanRate, gen);
                    sw.Stop();
                    if (!IsGenerationCurrent(gen))
                    {
                        return new NeuralTestResult
                        {
                            Ok = false,
                            ElapsedMs = (int)sw.ElapsedMilliseconds,
                            AudioBytes = 0,
                            ErrorMessage = "Playback stopped."
                        };
                    }
                    if (mp3 == null || mp3.Length < 128)
                    {
                        return new NeuralTestResult
                        {
                            Ok = false,
                            ElapsedMs = (int)sw.ElapsedMilliseconds,
                            AudioBytes = mp3 != null ? mp3.Length : 0,
                            ErrorMessage = "Local brain returned empty audio."
                        };
                    }

                    string key = BuildCacheKey(cleanVoice, cleanRate, TestSamplePhrase);
                    PutCached(key, mp3);

                    lock (_lock)
                    {
                        if (_disposed || gen != _generation)
                        {
                            return new NeuralTestResult
                            {
                                Ok = false,
                                ElapsedMs = (int)sw.ElapsedMilliseconds,
                                AudioBytes = mp3.Length,
                                ErrorMessage = "Playback stopped."
                            };
                        }
                        _queue.Enqueue(new SpeakJob
                        {
                            Text = TestSamplePhrase,
                            Port = effectivePort,
                            VoiceId = cleanVoice,
                            Rate = cleanRate,
                            PreloadedMp3 = mp3
                        });
                        EnsureWorkerStartedLocked();
                        _workEvent.Set();
                    }

                    return new NeuralTestResult
                    {
                        Ok = true,
                        ElapsedMs = (int)sw.ElapsedMilliseconds,
                        AudioBytes = mp3.Length,
                        ErrorMessage = ""
                    };
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    return new NeuralTestResult
                    {
                        Ok = false,
                        ElapsedMs = (int)sw.ElapsedMilliseconds,
                        AudioBytes = 0,
                        ErrorMessage = ex.Message
                    };
                }
            });
        }

        private void EnsureWorkerStartedLocked()
        {
            if (_workerThread != null && _workerThread.IsAlive) return;
            _workerThread = new Thread(PlaybackWorkerLoop);
            _workerThread.IsBackground = true;
            _workerThread.Name = "UpdraftNeuralTtsPlayer";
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
                SpeakJob job = null;
                int gen = 0;

                lock (_lock)
                {
                    if (_disposed)
                    {
                        break;
                    }
                    if (_queue.Count > 0)
                    {
                        job = _queue.Dequeue();
                        gen = _generation;
                        _cancelEvent.Reset();
                    }
                }

                if (job == null)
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

                ExecuteJobOnWorkerThread(job, gen);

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

        private void ExecuteJobOnWorkerThread(SpeakJob job, int gen)
        {
            if (job == null || !IsGenerationCurrent(gen)) return;

            byte[] mp3Bytes = job.PreloadedMp3;
            string cacheKey = BuildCacheKey(job.VoiceId, job.Rate, job.Text);
            bool cacheLookupEligible = job.Text != null && job.Text.Length <= MaxPrefetchTextLength;
            bool cacheStoreEligible = job.Text != null && job.Text.Length <= MaxCachedTextLength;

            if (!string.IsNullOrWhiteSpace(job.PrefetchNextText))
            {
                StartPrefetchForGeneration(job.PrefetchNextText, job.Port, job.VoiceId, job.Rate, gen);
            }

            if (mp3Bytes == null && cacheLookupEligible)
            {
                byte[] cached;
                if (TryGetCached(cacheKey, out cached) && cached != null && cached.Length >= 128)
                {
                    mp3Bytes = cached;
                }
                else
                {
                    WaitForInFlightPrefetch(cacheKey, gen);
                    if (!IsGenerationCurrent(gen)) return;
                    if (TryGetCached(cacheKey, out cached) && cached != null && cached.Length >= 128)
                    {
                        mp3Bytes = cached;
                    }
                }
            }

            if (mp3Bytes == null)
            {
                try
                {
                    mp3Bytes = FetchMp3FromBrain(job.Text, job.Port, job.VoiceId, job.Rate, gen);
                    if (!IsGenerationCurrent(gen)) return;
                    if (mp3Bytes == null || mp3Bytes.Length < 128)
                    {
                        throw new InvalidOperationException("Local neural TTS returned empty audio.");
                    }
                    if (cacheStoreEligible)
                    {
                        PutCached(cacheKey, mp3Bytes);
                    }
                }
                catch (Exception ex)
                {
                    if (!IsGenerationCurrent(gen)) return;
                    string err = ex.Message ?? "Neural TTS request failed.";
                    if (job.OnFallback != null)
                    {
                        try { job.OnFallback(job.Text, err); } catch { }
                    }
                    else
                    {
                        var ev = ErrorOccurred;
                        if (ev != null)
                        {
                            try { ev(err); } catch { }
                        }
                    }
                    return;
                }
            }

            if (!IsGenerationCurrent(gen)) return;

            bool played = PlayMp3BytesOnStaThread(mp3Bytes, gen);
            if (!played && IsGenerationCurrent(gen))
            {
                const string playErr = "Failed to play neural TTS MP3 audio.";
                if (job.OnFallback != null)
                {
                    try { job.OnFallback(job.Text, playErr); } catch { }
                }
                else
                {
                    var ev = ErrorOccurred;
                    if (ev != null)
                    {
                        try { ev(playErr); } catch { }
                    }
                }
            }
        }

        private byte[] FetchMp3FromBrain(string text, int port, string voiceId, int rate, int gen)
        {
            string url = BuildEndpointUrl(port);
            if (!IsValidLocalTtsUrl(url))
            {
                throw new InvalidOperationException("Invalid local TTS endpoint URL.");
            }

            var js = new JavaScriptSerializer();
            var payload = new Dictionary<string, object>
            {
                { "text", text ?? "" },
                { "voice", NormalizeVoiceId(voiceId) },
                { "rate", NormalizeRate(rate) },
                { "engine", "auto" }
            };
            byte[] bodyBytes = Encoding.UTF8.GetBytes(js.Serialize(payload));

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.Timeout = RequestTimeoutMs;
            req.ReadWriteTimeout = RequestTimeoutMs;
            req.ContentType = "application/json";
            req.Accept = "audio/mpeg";
            req.Proxy = null;
            req.ContentLength = bodyBytes.Length;

            lock (_lock)
            {
                if (_disposed || gen != _generation) return null;
                _activeRequest = req;
            }

            try
            {
                using (var reqStream = req.GetRequestStream())
                {
                    reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                }

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    if (code < 200 || code >= 300)
                    {
                        throw new InvalidOperationException("HTTP " + code.ToString(CultureInfo.InvariantCulture));
                    }
                    using (var respStream = resp.GetResponseStream())
                    {
                        if (respStream == null) return null;
                        using (var ms = new MemoryStream(16384))
                        {
                            byte[] buf = new byte[8192];
                            int n;
                            while ((n = respStream.Read(buf, 0, buf.Length)) > 0)
                            {
                                if (!IsGenerationCurrent(gen)) return null;
                                ms.Write(buf, 0, n);
                            }
                            return ms.ToArray();
                        }
                    }
                }
            }
            catch (WebException wex)
            {
                if (!IsGenerationCurrent(gen)) return null;
                var httpResp = wex.Response as HttpWebResponse;
                if (httpResp != null)
                {
                    int code = (int)httpResp.StatusCode;
                    string detail = "";
                    try
                    {
                        using (var es = httpResp.GetResponseStream())
                        if (es != null)
                        using (var sr = new StreamReader(es, Encoding.UTF8))
                        {
                            detail = (sr.ReadToEnd() ?? "").Trim();
                            if (detail.Length > 140) detail = detail.Substring(0, 139) + "\u2026";
                        }
                    }
                    catch { }
                    throw new InvalidOperationException("HTTP " + code.ToString(CultureInfo.InvariantCulture) + (string.IsNullOrEmpty(detail) ? "" : (": " + detail)));
                }
                throw new InvalidOperationException("Local brain TTS unreachable (" + wex.Message + ")");
            }
            finally
            {
                lock (_lock)
                {
                    if (_activeRequest == req) _activeRequest = null;
                }
            }
        }

        private byte[] FetchMp3ForPrefetch(string text, int port, string voiceId, int rate, int gen)
        {
            string url = BuildEndpointUrl(port);
            if (!IsValidLocalTtsUrl(url) || !IsGenerationCurrent(gen)) return null;

            var js = new JavaScriptSerializer();
            var payload = new Dictionary<string, object>
            {
                { "text", text ?? "" },
                { "voice", NormalizeVoiceId(voiceId) },
                { "rate", NormalizeRate(rate) },
                { "engine", "auto" }
            };
            byte[] bodyBytes = Encoding.UTF8.GetBytes(js.Serialize(payload));

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.Timeout = RequestTimeoutMs;
            req.ReadWriteTimeout = RequestTimeoutMs;
            req.ContentType = "application/json";
            req.Accept = "audio/mpeg";
            req.Proxy = null;
            req.ContentLength = bodyBytes.Length;

            lock (_prefetchLock)
            {
                if (!IsGenerationCurrent(gen)) return null;
                _activePrefetchRequests.Add(req);
            }

            try
            {
                using (var reqStream = req.GetRequestStream())
                {
                    reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    if (code < 200 || code >= 300) return null;
                    using (var respStream = resp.GetResponseStream())
                    {
                        if (respStream == null) return null;
                        using (var ms = new MemoryStream(16384))
                        {
                            byte[] buf = new byte[8192];
                            int n;
                            while ((n = respStream.Read(buf, 0, buf.Length)) > 0)
                            {
                                if (!IsGenerationCurrent(gen)) return null;
                                ms.Write(buf, 0, n);
                            }
                            return ms.ToArray();
                        }
                    }
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                lock (_prefetchLock)
                {
                    _activePrefetchRequests.Remove(req);
                }
            }
        }

        private bool PlayMp3BytesOnStaThread(byte[] mp3Bytes, int gen)
        {
            if (mp3Bytes == null || mp3Bytes.Length < 128 || !IsGenerationCurrent(gen)) return false;

            string tempPath = Path.Combine(Path.GetTempPath(), "updraft-ntts-" + Guid.NewGuid().ToString("N") + ".mp3");
            string alias = "ff_ntts_" + Interlocked.Increment(ref _mciAliasCounter).ToString(CultureInfo.InvariantCulture);
            bool opened = false;

            try
            {
                File.WriteAllBytes(tempPath, mp3Bytes);
                if (!IsGenerationCurrent(gen)) return true;

                uint openErr = mciSendStringW("open \"" + tempPath + "\" type mpegvideo alias " + alias, null, 0, IntPtr.Zero);
                if (openErr != 0)
                {
                    return false;
                }
                opened = true;

                if (!IsGenerationCurrent(gen)) return true;

                SetPlaying(true);
                uint playErr = mciSendStringW("play " + alias, null, 0, IntPtr.Zero);
                if (playErr != 0)
                {
                    return false;
                }

                var statusBuf = new StringBuilder(64);
                while (IsGenerationCurrent(gen))
                {
                    try
                    {
                        if (_cancelEvent.Wait(10))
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
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (opened)
                {
                    try { mciSendStringW("stop " + alias, null, 0, IntPtr.Zero); } catch { }
                    try { mciSendStringW("close " + alias, null, 0, IntPtr.Zero); } catch { }
                }
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch { }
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

        public void Dispose()
        {
            Thread toJoin = null;
            HttpWebRequest reqToAbort = null;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _generation++;
                _queue.Clear();
                reqToAbort = _activeRequest;
                _activeRequest = null;
                toJoin = _workerThread;
                try { _cancelEvent.Set(); } catch { }
                try { _workEvent.Set(); } catch { }
            }

            if (reqToAbort != null)
            {
                try { reqToAbort.Abort(); } catch { }
            }
            AbortAllPrefetchRequests();

            if (toJoin != null && toJoin.IsAlive && Thread.CurrentThread != toJoin)
            {
                try { toJoin.Join(500); } catch { }
            }

            SetPlaying(false);
            try { _workEvent.Dispose(); } catch { }
            try { _cancelEvent.Dispose(); } catch { }
        }

        /// <summary>
        /// Offline self-test verifying curated voices list, rate clamping/mapping,
        /// strict local loopback URL validation, and 32-entry LRU cache eviction.
        /// </summary>
        public static bool SelfTest(out string error)
        {
            error = "";

            // 1. Voices list checks
            if (BuiltInVoices == null || BuiltInVoices.Length != 5)
            {
                error = "Expected 5 curated built-in neural voices";
                return false;
            }
            string[] expectedIds = new[]
            {
                "en-US-AvaMultilingualNeural",
                "en-US-AndrewMultilingualNeural",
                "en-US-AriaNeural",
                "en-US-BrianMultilingualNeural",
                "en-US-EmmaMultilingualNeural"
            };
            for (int i = 0; i < expectedIds.Length; i++)
            {
                if (!string.Equals(BuiltInVoices[i].VoiceId, expectedIds[i], StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(BuiltInVoices[i].DisplayLabel))
                {
                    error = "BuiltInVoices entry mismatch at index " + i.ToString(CultureInfo.InvariantCulture);
                    return false;
                }
            }
            if (!string.Equals(NormalizeVoiceId(""), DefaultVoiceId, StringComparison.Ordinal) ||
                !string.Equals(NormalizeVoiceId("  en-US-AriaNeural  "), "en-US-AriaNeural", StringComparison.Ordinal))
            {
                error = "NormalizeVoiceId failed";
                return false;
            }

            // 2. Rate mapping checks
            if (NormalizeRate(-25) != -10 || NormalizeRate(25) != 10 || NormalizeRate(0) != 0 ||
                MapRateToPercentString(0) != "+0%" ||
                MapRateToPercentString(4) != "+20%" ||
                MapRateToPercentString(-4) != "-20%")
            {
                error = "Rate clamping/mapping check failed";
                return false;
            }

            // 3. URL safety checks
            string validUrl = BuildEndpointUrl(8765);
            if (!string.Equals(validUrl, "http://127.0.0.1:8765/v1/tts", StringComparison.Ordinal) ||
                !IsValidLocalTtsUrl(validUrl) ||
                !IsValidLocalTtsUrl(BuildEndpointUrl(0)))
            {
                error = "BuildEndpointUrl or IsValidLocalTtsUrl rejected valid loopback URL";
                return false;
            }
            string[] unsafeUrls = new[]
            {
                "",
                null,
                "http://example.com:8765/v1/tts",
                "https://127.0.0.1:8765/v1/tts",
                "http://127.0.0.1:8765/v1/other",
                "http://user:pass@127.0.0.1:8765/v1/tts",
                "file:///C:/Windows/System32/cmd.exe"
            };
            for (int i = 0; i < unsafeUrls.Length; i++)
            {
                if (IsValidLocalTtsUrl(unsafeUrls[i]))
                {
                    error = "IsValidLocalTtsUrl accepted unsafe URL: " + (unsafeUrls[i] ?? "<null>");
                    return false;
                }
            }

            // 4. 32-entry LRU cache checks
            using (var ntts = new NeuralTts())
            {
                for (int i = 0; i < MaxCachedPhrases + 4; i++)
                {
                    string key = BuildCacheKey(DefaultVoiceId, 0, "phrase-" + i.ToString(CultureInfo.InvariantCulture));
                    ntts.PutCached(key, new byte[] { 0x49, 0x44, 0x33, (byte)(i & 0xFF) });
                    if (i == 0)
                    {
                        // Touch phrase-0 early; it will still be evicted once 32 newer items are added
                        byte[] hit;
                        if (!ntts.TryGetCached(key, out hit) || hit == null || hit.Length != 4)
                        {
                            error = "LRU cache immediate hit failed";
                            return false;
                        }
                    }
                }
                if (ntts.CacheCount != MaxCachedPhrases)
                {
                    error = "LRU cache count expected " + MaxCachedPhrases + ", got " + ntts.CacheCount;
                    return false;
                }
                byte[] evicted;
                string oldestKey = BuildCacheKey(DefaultVoiceId, 0, "phrase-0");
                if (ntts.TryGetCached(oldestKey, out evicted))
                {
                    error = "LRU cache did not evict oldest entry";
                    return false;
                }
                byte[] newest;
                string newestKey = BuildCacheKey(DefaultVoiceId, 0, "phrase-" + (MaxCachedPhrases + 3).ToString(CultureInfo.InvariantCulture));
                if (!ntts.TryGetCached(newestKey, out newest) || newest == null || newest.Length != 4)
                {
                    error = "LRU cache did not retain newest entry";
                    return false;
                }
                ntts.ClearCache();
                if (ntts.CacheCount != 0)
                {
                    error = "LRU ClearCache failed";
                    return false;
                }
                ntts.Stop();
            }

            return true;
        }
    }
}
