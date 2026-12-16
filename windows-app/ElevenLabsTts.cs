using System;
using System.Collections;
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
    public sealed class ElevenLabsVoice
    {
        public string VoiceId = "";
        public string Name = "";
        public string Category = "";

        public string DisplayLabel
        {
            get
            {
                string n = string.IsNullOrWhiteSpace(Name) ? VoiceId : Name.Trim();
                if (string.IsNullOrWhiteSpace(Category)) return n;
                string cat = Category.Trim();
                if (cat.Length > 1)
                {
                    cat = char.ToUpperInvariant(cat[0]) + cat.Substring(1);
                }
                else
                {
                    cat = cat.ToUpperInvariant();
                }
                return n + " (" + cat + ")";
            }
        }
    }

    public sealed class ElevenLabsModelInfo
    {
        public string ModelId = "";
        public string DisplayLabel = "";
    }

    public sealed class ElevenLabsTestResult
    {
        public bool Ok;
        public int ElapsedMs;
        public string FormatUsed = "";
        public string ErrorMessage = "";
    }

    /// <summary>
    /// Low-latency ElevenLabs streaming TTS engine using zero external DLLs.
    /// Streams raw 24 kHz 16-bit mono PCM directly into Win32 winmm waveOut for ~200 ms TTFB,
    /// automatically falls back to mp3_44100_128 via winmm mciSendStringW on Free-tier accounts
    /// that restrict raw PCM output, caches short phrases (<= 120 chars, LRU 32), and supports
    /// < 20 ms instant barge-in cancellation.
    /// </summary>
    public sealed class ElevenLabsTts : IDisposable
    {
        public const string DefaultVoiceId = "21m00Tcm4TlvDq8ikWAM"; // Rachel
        public const string DefaultVoiceName = "Rachel";
        public const string DefaultModelId = "eleven_flash_v2_5";
        public const string FormatPcm24k = "pcm_24000";
        public const string FormatMp3 = "mp3_44100_128";
        public const string TestSamplePhrase = "Hi, I'm Updraft. Your ElevenLabs voice is connected and ready.";
        public const int MaxCachedPhrases = 32;
        public const int MaxCachedTextLength = 120;
        public const int MaxPrefetchTextLength = 600;

        public static readonly ElevenLabsVoice[] BuiltInVoices = new[]
        {
            new ElevenLabsVoice { VoiceId = "21m00Tcm4TlvDq8ikWAM", Name = "Rachel", Category = "premade" },
            new ElevenLabsVoice { VoiceId = "9BWtsMINqrJLrRacOk9x", Name = "Aria", Category = "premade" },
            new ElevenLabsVoice { VoiceId = "EXAVITQu4vr4xnSDxMaL", Name = "Sarah", Category = "premade" },
            new ElevenLabsVoice { VoiceId = "pNInz6obpgDQGcFmaJgB", Name = "Adam", Category = "premade" },
            new ElevenLabsVoice { VoiceId = "nPczCjzI2devNBz1zQrb", Name = "Brian", Category = "premade" },
            new ElevenLabsVoice { VoiceId = "JBFqnCBsd6RMkjVDRZzb", Name = "George", Category = "premade" },
            new ElevenLabsVoice { VoiceId = "TxGEqnHWrfWFTfGW9XjX", Name = "Josh", Category = "premade" },
            new ElevenLabsVoice { VoiceId = "FGY2WhTYpPnrIDTdsKH5", Name = "Laura", Category = "premade" }
        };

        public static readonly ElevenLabsModelInfo[] BuiltInModels = new[]
        {
            new ElevenLabsModelInfo { ModelId = "eleven_flash_v2_5", DisplayLabel = "Flash v2.5 \u00B7 Fastest (~75 ms)" },
            new ElevenLabsModelInfo { ModelId = "eleven_turbo_v2_5", DisplayLabel = "Turbo v2.5 \u00B7 Balanced" },
            new ElevenLabsModelInfo { ModelId = "eleven_multilingual_v2", DisplayLabel = "Multilingual v2 \u00B7 Expressive" }
        };

        private sealed class SpeakJob
        {
            public string Text;
            public string ApiKey;
            public string VoiceId;
            public string ModelId;
            public int VoiceRate;
            public string PrefetchNextText;
            public Action<string, string> OnFallback;
        }

        private sealed class CacheEntry
        {
            public string Key;
            public string Format;
            public byte[] AudioBytes;
        }

        [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
        private static extern uint mciSendStringW(string lpszCommand, StringBuilder lpszReturnString, int cchReturn, IntPtr hwndCallback);

        private static int _mciAliasCounter = 0;

        static ElevenLabsTts()
        {
            EnsureTls12();
        }

        private static void EnsureTls12()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch { }
        }

        private readonly object _queueLock = new object();
        private readonly Queue<SpeakJob> _queue = new Queue<SpeakJob>();
        private readonly object _cacheLock = new object();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _cacheMap = new Dictionary<string, LinkedListNode<CacheEntry>>(StringComparer.Ordinal);
        private readonly LinkedList<CacheEntry> _cacheLru = new LinkedList<CacheEntry>();
        private readonly object _speakingLock = new object();
        private readonly object _prefetchLock = new object();
        private readonly Dictionary<string, Task> _inFlightPrefetches = new Dictionary<string, Task>(StringComparer.Ordinal);
        private readonly List<HttpWebRequest> _activePrefetchRequests = new List<HttpWebRequest>();
        private readonly StreamWaveOutPlayer _pcmPlayer = new StreamWaveOutPlayer(24000);

        private bool _draining = false;
        private int _generation = 0;
        private HttpWebRequest _activeRequest;
        private CancellationTokenSource _activeCts;
        private ManualResetEventSlim _mciCancelEvent;
        private bool _useMp3FallbackForSession = false;
        private bool _pcmPlaying = false;
        private bool _mciPlaying = false;
        private bool _isSpeaking = false;
        private DateTime _lastSpeechEndUtc = DateTime.MinValue;
        private bool _disposed = false;

        public event Action<bool> PlayingChanged;
        public event Action<string> ErrorOccurred;

        public bool IsSpeaking
        {
            get
            {
                lock (_speakingLock)
                {
                    return _isSpeaking;
                }
            }
        }

        public DateTime LastSpeechEndUtc
        {
            get
            {
                lock (_speakingLock)
                {
                    return _lastSpeechEndUtc;
                }
            }
        }

        public bool UsingMp3Fallback
        {
            get
            {
                lock (_queueLock)
                {
                    return _useMp3FallbackForSession;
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

        public ElevenLabsTts()
        {
            _pcmPlayer.PlayingChanged += OnPcmPlayingChanged;
        }

        private void OnPcmPlayingChanged(bool playing)
        {
            SetPlayingSource(true, playing);
        }

        private void SetPlayingSource(bool isPcm, bool active)
        {
            bool changed = false;
            bool nowSpeaking;
            lock (_speakingLock)
            {
                if (isPcm) _pcmPlaying = active;
                else _mciPlaying = active;
                nowSpeaking = _pcmPlaying || _mciPlaying;
                if (nowSpeaking != _isSpeaking)
                {
                    _isSpeaking = nowSpeaking;
                    if (!nowSpeaking)
                    {
                        _lastSpeechEndUtc = DateTime.UtcNow;
                    }
                    changed = true;
                }
            }
            if (changed)
            {
                var ev = PlayingChanged;
                if (ev != null)
                {
                    try { ev(nowSpeaking); } catch { }
                }
            }
        }

        /// <summary>
        /// Maps Freefall speech rate (-4..+4 -> 0.80..1.20; wider slider values clamped to 0.70..1.20)
        /// to ElevenLabs voice_settings.speed.
        /// </summary>
        public static double MapRateToSpeed(int voiceRate)
        {
            double speed = 1.0 + (voiceRate * 0.05);
            if (speed < 0.70) speed = 0.70;
            if (speed > 1.20) speed = 1.20;
            return Math.Round(speed, 2, MidpointRounding.AwayFromZero);
        }

        public static string NormalizeVoiceId(string voiceId)
        {
            string v = (voiceId ?? "").Trim();
            return string.IsNullOrEmpty(v) ? DefaultVoiceId : v;
        }

        public static string NormalizeModelId(string modelId)
        {
            string m = (modelId ?? "").Trim();
            return string.IsNullOrEmpty(m) ? DefaultModelId : m;
        }

        public static string BuildCacheKey(string voiceId, string modelId, double speed, string format, string text)
        {
            return NormalizeVoiceId(voiceId) + "|" +
                   NormalizeModelId(modelId) + "|" +
                   speed.ToString("0.00", CultureInfo.InvariantCulture) + "|" +
                   (format ?? FormatPcm24k) + "|" +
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

        private bool TryGetCached(string key, out byte[] audioBytes, out string format)
        {
            lock (_cacheLock)
            {
                LinkedListNode<CacheEntry> node;
                if (_cacheMap.TryGetValue(key, out node) && node != null && node.Value != null)
                {
                    _cacheLru.Remove(node);
                    _cacheLru.AddFirst(node);
                    audioBytes = node.Value.AudioBytes;
                    format = node.Value.Format;
                    return true;
                }
            }
            audioBytes = null;
            format = null;
            return false;
        }

        private void PutCached(string key, string format, byte[] audioBytes)
        {
            if (string.IsNullOrEmpty(key) || audioBytes == null || audioBytes.Length == 0) return;
            lock (_cacheLock)
            {
                LinkedListNode<CacheEntry> existing;
                if (_cacheMap.TryGetValue(key, out existing) && existing != null)
                {
                    existing.Value.Format = format;
                    existing.Value.AudioBytes = audioBytes;
                    _cacheLru.Remove(existing);
                    _cacheLru.AddFirst(existing);
                    return;
                }

                var entry = new CacheEntry { Key = key, Format = format, AudioBytes = audioBytes };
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
            string apiKey,
            string voiceId,
            string modelId,
            int voiceRate,
            bool interrupt,
            Action<string, string> onFallback)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string clean = text.Trim();
            if (clean.Length > 4000) clean = clean.Substring(0, 4000);

            HttpWebRequest reqToAbort = null;
            CancellationTokenSource ctsToCancel = null;
            ManualResetEventSlim mciToCancel = null;
            bool startWorker = false;

            lock (_queueLock)
            {
                if (_disposed) return;
                if (interrupt)
                {
                    _generation++;
                    _queue.Clear();
                    reqToAbort = _activeRequest;
                    _activeRequest = null;
                    ctsToCancel = _activeCts;
                    _activeCts = null;
                    mciToCancel = _mciCancelEvent;
                }
                _queue.Enqueue(new SpeakJob
                {
                    Text = clean,
                    ApiKey = (apiKey ?? "").Trim(),
                    VoiceId = NormalizeVoiceId(voiceId),
                    ModelId = NormalizeModelId(modelId),
                    VoiceRate = voiceRate,
                    OnFallback = onFallback
                });
                if (!_draining)
                {
                    _draining = true;
                    startWorker = true;
                }
            }

            if (interrupt)
            {
                CancelActiveIo(reqToAbort, ctsToCancel, mciToCancel);
                AbortAllPrefetchRequests();
                _pcmPlayer.Flush();
            }

            if (startWorker)
            {
                Task.Run(delegate { DrainQueue(); });
            }
        }

        public void SpeakSentences(
            IList<string> sentences,
            string apiKey,
            string voiceId,
            string modelId,
            int voiceRate,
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

            string cleanKey = (apiKey ?? "").Trim();
            string normVoice = NormalizeVoiceId(voiceId);
            string normModel = NormalizeModelId(modelId);

            HttpWebRequest reqToAbort = null;
            CancellationTokenSource ctsToCancel = null;
            ManualResetEventSlim mciToCancel = null;
            bool startWorker = false;
            int genSnapshot = 0;

            lock (_queueLock)
            {
                if (_disposed) return;
                if (interrupt)
                {
                    _generation++;
                    _queue.Clear();
                    reqToAbort = _activeRequest;
                    _activeRequest = null;
                    ctsToCancel = _activeCts;
                    _activeCts = null;
                    mciToCancel = _mciCancelEvent;
                }
                genSnapshot = _generation;

                for (int i = 0; i < cleaned.Count; i++)
                {
                    _queue.Enqueue(new SpeakJob
                    {
                        Text = cleaned[i],
                        ApiKey = cleanKey,
                        VoiceId = normVoice,
                        ModelId = normModel,
                        VoiceRate = voiceRate,
                        PrefetchNextText = (i + 1 < cleaned.Count) ? cleaned[i + 1] : null,
                        OnFallback = onFallback
                    });
                }
                if (!_draining)
                {
                    _draining = true;
                    startWorker = true;
                }
            }

            if (interrupt)
            {
                CancelActiveIo(reqToAbort, ctsToCancel, mciToCancel);
                AbortAllPrefetchRequests();
                _pcmPlayer.Flush();
            }

            if (cleaned.Count >= 2 && !string.IsNullOrEmpty(cleanKey))
            {
                StartPrefetchForGeneration(cleaned[1], cleanKey, normVoice, normModel, voiceRate, genSnapshot);
            }

            if (startWorker)
            {
                Task.Run(delegate { DrainQueue(); });
            }
        }

        public Task PrefetchAsync(string text, string apiKey, string voiceId, string modelId, int voiceRate)
        {
            int gen;
            lock (_queueLock)
            {
                if (_disposed) return Task.FromResult(0);
                gen = _generation;
            }
            return StartPrefetchForGeneration(text, apiKey, voiceId, modelId, voiceRate, gen);
        }

        private Task StartPrefetchForGeneration(string text, string apiKey, string voiceId, string modelId, int voiceRate, int gen)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(apiKey)) return Task.FromResult(0);
            string clean = text.Trim();
            if (clean.Length == 0 || clean.Length > MaxPrefetchTextLength) return Task.FromResult(0);

            string cleanKey = apiKey.Trim();
            string normVoice = NormalizeVoiceId(voiceId);
            string normModel = NormalizeModelId(modelId);
            double speed = MapRateToSpeed(voiceRate);

            bool preferMp3;
            lock (_queueLock)
            {
                preferMp3 = _useMp3FallbackForSession;
            }
            string primaryFormat = preferMp3 ? FormatMp3 : FormatPcm24k;
            string altFormat = primaryFormat == FormatPcm24k ? FormatMp3 : FormatPcm24k;
            string primaryKey = BuildCacheKey(normVoice, normModel, speed, primaryFormat, clean);
            string altKey = BuildCacheKey(normVoice, normModel, speed, altFormat, clean);

            byte[] cachedBytes;
            string cachedFmt;
            if (TryGetCached(primaryKey, out cachedBytes, out cachedFmt) ||
                TryGetCached(altKey, out cachedBytes, out cachedFmt))
            {
                return Task.FromResult(0);
            }

            string dedupeKey = normVoice + "|" + normModel + "|" + speed.ToString("0.00", CultureInfo.InvariantCulture) + "|" + clean;
            lock (_prefetchLock)
            {
                Task inFlight;
                if (_inFlightPrefetches.TryGetValue(dedupeKey, out inFlight) && inFlight != null && !inFlight.IsCompleted)
                {
                    return inFlight;
                }

                var prefetchJob = new SpeakJob
                {
                    Text = clean,
                    ApiKey = cleanKey,
                    VoiceId = normVoice,
                    ModelId = normModel,
                    VoiceRate = voiceRate
                };

                Task task = Task.Run(delegate
                {
                    try
                    {
                        if (!IsGenerationCurrent(gen)) return;
                        string usedFormat;
                        byte[] audio = FetchAudioForPrefetch(prefetchJob, speed, primaryFormat, gen, out usedFormat);
                        if (audio != null && audio.Length >= 2 && IsGenerationCurrent(gen))
                        {
                            string storeKey = BuildCacheKey(normVoice, normModel, speed, usedFormat, clean);
                            PutCached(storeKey, usedFormat, audio);
                        }
                    }
                    catch { }
                    finally
                    {
                        lock (_prefetchLock)
                        {
                            Task cur;
                            if (_inFlightPrefetches.TryGetValue(dedupeKey, out cur) && cur != null && cur.IsCompleted)
                            {
                                _inFlightPrefetches.Remove(dedupeKey);
                            }
                        }
                    }
                });
                _inFlightPrefetches[dedupeKey] = task;
                return task;
            }
        }

        private byte[] FetchAudioForPrefetch(SpeakJob job, double speed, string format, int gen, out string formatUsed)
        {
            formatUsed = format;
            try
            {
                return DownloadRawAudioForPrefetch(job, speed, format, gen);
            }
            catch (ElevenLabsHttpException hex)
            {
                if (format == FormatPcm24k && IsGenerationCurrent(gen) && ShouldFallbackToMp3(hex.StatusCode, hex.ResponseBody))
                {
                    lock (_queueLock)
                    {
                        _useMp3FallbackForSession = true;
                    }
                    formatUsed = FormatMp3;
                    try
                    {
                        return DownloadRawAudioForPrefetch(job, speed, FormatMp3, gen);
                    }
                    catch
                    {
                        return null;
                    }
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        private byte[] DownloadRawAudioForPrefetch(SpeakJob job, double speed, string outputFormat, int gen)
        {
            if (!IsGenerationCurrent(gen)) return null;
            byte[] bodyBytes;
            HttpWebRequest req = CreateTtsRequest(job, speed, outputFormat, out bodyBytes);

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
                using (var resp = GetResponseOrThrow(req, job.ApiKey))
                using (var stream = resp.GetResponseStream())
                {
                    if (stream == null) return null;
                    using (var ms = new MemoryStream(32768))
                    {
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (!IsGenerationCurrent(gen)) return null;
                            ms.Write(buf, 0, n);
                        }
                        return ms.ToArray();
                    }
                }
            }
            finally
            {
                lock (_prefetchLock)
                {
                    _activePrefetchRequests.Remove(req);
                }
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

        private void WaitForInFlightPrefetch(string dedupeKey, int gen)
        {
            Task inFlight = null;
            lock (_prefetchLock)
            {
                _inFlightPrefetches.TryGetValue(dedupeKey, out inFlight);
            }
            if (inFlight == null || inFlight.IsCompleted) return;

            var sw = Stopwatch.StartNew();
            while (!inFlight.IsCompleted && IsGenerationCurrent(gen) && sw.ElapsedMilliseconds < 15000)
            {
                Thread.Sleep(10);
            }
        }

        public void Stop()
        {
            HttpWebRequest reqToAbort = null;
            CancellationTokenSource ctsToCancel = null;
            ManualResetEventSlim mciToCancel = null;

            lock (_queueLock)
            {
                _generation++;
                _queue.Clear();
                reqToAbort = _activeRequest;
                _activeRequest = null;
                ctsToCancel = _activeCts;
                _activeCts = null;
                mciToCancel = _mciCancelEvent;
            }

            CancelActiveIo(reqToAbort, ctsToCancel, mciToCancel);
            AbortAllPrefetchRequests();
            _pcmPlayer.Flush();

            bool changed = false;
            lock (_speakingLock)
            {
                _pcmPlaying = false;
                _mciPlaying = false;
                if (_isSpeaking)
                {
                    _isSpeaking = false;
                    _lastSpeechEndUtc = DateTime.UtcNow;
                    changed = true;
                }
            }
            if (changed)
            {
                var ev = PlayingChanged;
                if (ev != null)
                {
                    try { ev(false); } catch { }
                }
            }
        }

        private static void CancelActiveIo(HttpWebRequest req, CancellationTokenSource cts, ManualResetEventSlim mciCancel)
        {
            if (mciCancel != null)
            {
                try { mciCancel.Set(); } catch { }
            }
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
            if (req != null)
            {
                try { req.Abort(); } catch { }
            }
        }

        private bool IsGenerationCurrent(int gen)
        {
            lock (_queueLock)
            {
                return !_disposed && gen == _generation;
            }
        }

        private void DrainQueue()
        {
            while (true)
            {
                SpeakJob job;
                int gen;
                lock (_queueLock)
                {
                    if (_disposed || _queue.Count == 0)
                    {
                        _draining = false;
                        return;
                    }
                    job = _queue.Dequeue();
                    gen = _generation;
                }

                bool playedAnyAudio = false;
                string formatUsed;
                int elapsedMs;
                string errMsg = null;

                try
                {
                    PlaySingleJob(job, gen, true, out playedAnyAudio, out formatUsed, out elapsedMs);
                }
                catch (Exception ex)
                {
                    if (IsGenerationCurrent(gen))
                    {
                        errMsg = SanitizeError(ex.Message, job.ApiKey);
                    }
                }

                if (!string.IsNullOrEmpty(errMsg) && IsGenerationCurrent(gen))
                {
                    if (job.OnFallback != null && !playedAnyAudio)
                    {
                        try { job.OnFallback(job.Text, errMsg); } catch { }
                    }
                    else
                    {
                        var ev = ErrorOccurred;
                        if (ev != null)
                        {
                            try { ev(errMsg); } catch { }
                        }
                    }
                }
            }
        }

        public Task<ElevenLabsTestResult> TestVoiceAsync(string apiKey, string voiceId, string modelId, int voiceRate)
        {
            string cleanKey = (apiKey ?? "").Trim();
            string cleanVoice = NormalizeVoiceId(voiceId);
            string cleanModel = NormalizeModelId(modelId);

            return Task.Run(delegate
            {
                if (string.IsNullOrEmpty(cleanKey))
                {
                    return new ElevenLabsTestResult
                    {
                        Ok = false,
                        ElapsedMs = 0,
                        FormatUsed = "",
                        ErrorMessage = "No ElevenLabs API key provided."
                    };
                }

                Stop();
                int gen;
                lock (_queueLock)
                {
                    if (_disposed)
                    {
                        return new ElevenLabsTestResult
                        {
                            Ok = false,
                            ElapsedMs = 0,
                            FormatUsed = "",
                            ErrorMessage = "TTS engine disposed."
                        };
                    }
                    gen = _generation;
                }

                var job = new SpeakJob
                {
                    Text = TestSamplePhrase,
                    ApiKey = cleanKey,
                    VoiceId = cleanVoice,
                    ModelId = cleanModel,
                    VoiceRate = voiceRate
                };

                bool playedAny;
                string formatUsed = "";
                int elapsedMs = 0;
                var sw = Stopwatch.StartNew();
                try
                {
                    PlaySingleJob(job, gen, false, out playedAny, out formatUsed, out elapsedMs);
                    sw.Stop();
                    if (!IsGenerationCurrent(gen))
                    {
                        return new ElevenLabsTestResult
                        {
                            Ok = false,
                            ElapsedMs = (int)sw.ElapsedMilliseconds,
                            FormatUsed = formatUsed,
                            ErrorMessage = "Playback stopped."
                        };
                    }
                    return new ElevenLabsTestResult
                    {
                        Ok = playedAny,
                        ElapsedMs = elapsedMs > 0 ? elapsedMs : (int)sw.ElapsedMilliseconds,
                        FormatUsed = formatUsed,
                        ErrorMessage = playedAny ? "" : "ElevenLabs returned empty audio."
                    };
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    return new ElevenLabsTestResult
                    {
                        Ok = false,
                        ElapsedMs = (int)sw.ElapsedMilliseconds,
                        FormatUsed = formatUsed,
                        ErrorMessage = SanitizeError(ex.Message, cleanKey)
                    };
                }
            });
        }

        private void PlaySingleJob(
            SpeakJob job,
            int gen,
            bool useCache,
            out bool playedAnyAudio,
            out string formatUsed,
            out int firstAudioMs)
        {
            playedAnyAudio = false;
            firstAudioMs = 0;

            if (string.IsNullOrWhiteSpace(job.ApiKey))
            {
                formatUsed = "";
                throw new InvalidOperationException("ElevenLabs API key is not configured.");
            }

            double speed = MapRateToSpeed(job.VoiceRate);
            if (!string.IsNullOrWhiteSpace(job.PrefetchNextText))
            {
                StartPrefetchForGeneration(job.PrefetchNextText, job.ApiKey, job.VoiceId, job.ModelId, job.VoiceRate, gen);
            }

            bool preferMp3;
            lock (_queueLock)
            {
                preferMp3 = _useMp3FallbackForSession;
            }
            string primaryFormat = preferMp3 ? FormatMp3 : FormatPcm24k;
            formatUsed = primaryFormat;

            bool cacheLookupEligible = useCache && job.Text.Length <= MaxPrefetchTextLength;
            bool cacheEligible = useCache && job.Text.Length <= MaxCachedTextLength;
            if (cacheLookupEligible)
            {
                string cacheKey = BuildCacheKey(job.VoiceId, job.ModelId, speed, primaryFormat, job.Text);
                string altFormat = primaryFormat == FormatPcm24k ? FormatMp3 : FormatPcm24k;
                string altKey = BuildCacheKey(job.VoiceId, job.ModelId, speed, altFormat, job.Text);
                byte[] cachedBytes;
                string cachedFmt;
                if (TryGetCached(cacheKey, out cachedBytes, out cachedFmt) ||
                    TryGetCached(altKey, out cachedBytes, out cachedFmt))
                {
                    formatUsed = cachedFmt;
                    firstAudioMs = 0;
                    PlayBufferedAudio(cachedBytes, cachedFmt, gen, ref playedAnyAudio);
                    return;
                }

                string dedupeKey = job.VoiceId + "|" + job.ModelId + "|" + speed.ToString("0.00", CultureInfo.InvariantCulture) + "|" + job.Text;
                WaitForInFlightPrefetch(dedupeKey, gen);
                if (!IsGenerationCurrent(gen)) return;

                if (TryGetCached(cacheKey, out cachedBytes, out cachedFmt) ||
                    TryGetCached(altKey, out cachedBytes, out cachedFmt))
                {
                    formatUsed = cachedFmt;
                    firstAudioMs = 0;
                    PlayBufferedAudio(cachedBytes, cachedFmt, gen, ref playedAnyAudio);
                    return;
                }
            }

            var sw = Stopwatch.StartNew();
            if (primaryFormat == FormatPcm24k)
            {
                int httpCode;
                string httpBody;
                try
                {
                    StreamAndPlayPcm(job, speed, gen, cacheEligible, sw, ref playedAnyAudio, ref firstAudioMs);
                    formatUsed = FormatPcm24k;
                    return;
                }
                catch (ElevenLabsHttpException hex)
                {
                    httpCode = hex.StatusCode;
                    httpBody = hex.ResponseBody ?? "";
                    if (!playedAnyAudio && IsGenerationCurrent(gen) && ShouldFallbackToMp3(httpCode, httpBody))
                    {
                        // Retry with MP3 format (Free tier compatibility)
                        sw.Restart();
                        FetchAndPlayMp3(job, speed, gen, cacheEligible, sw, ref playedAnyAudio, ref firstAudioMs);
                        lock (_queueLock)
                        {
                            _useMp3FallbackForSession = true;
                        }
                        formatUsed = FormatMp3;
                        return;
                    }
                    throw;
                }
            }
            else
            {
                FetchAndPlayMp3(job, speed, gen, cacheEligible, sw, ref playedAnyAudio, ref firstAudioMs);
                formatUsed = FormatMp3;
            }
        }

        public static bool ShouldFallbackToMp3(int statusCode, string responseBody)
        {
            if (statusCode != 403 && statusCode != 400) return false;
            string low = (responseBody ?? "").ToLowerInvariant();
            if (low.Contains("invalid_api_key") ||
                low.Contains("quota_exceeded") ||
                low.Contains("voice_not_found") ||
                low.Contains("model_not_found") ||
                low.Contains("unauthorized"))
            {
                return false;
            }
            if (statusCode == 403)
            {
                return true;
            }
            // HTTP 400: fallback only when body indicates output_format / pcm / tier restriction
            return low.Contains("pcm") ||
                   low.Contains("output_format") ||
                   low.Contains("tier") ||
                   low.Contains("subscription") ||
                   low.Contains("plan") ||
                   low.Contains("format");
        }

        public static Dictionary<string, object> BuildVoiceSettings(double speed)
        {
            return new Dictionary<string, object>
            {
                { "stability", 0.42 },
                { "similarity_boost", 0.78 },
                { "style", 0.20 },
                { "use_speaker_boost", true },
                { "speed", speed }
            };
        }

        private HttpWebRequest CreateTtsRequest(SpeakJob job, double speed, string outputFormat, out byte[] bodyBytes)
        {
            EnsureTls12();
            var js = new JavaScriptSerializer();
            var voiceSettings = BuildVoiceSettings(speed);
            var payload = new Dictionary<string, object>
            {
                { "text", job.Text },
                { "model_id", job.ModelId },
                { "voice_settings", voiceSettings }
            };
            bodyBytes = Encoding.UTF8.GetBytes(js.Serialize(payload));

            string url = "https://api.elevenlabs.io/v1/text-to-speech/" +
                         Uri.EscapeDataString(job.VoiceId) +
                         "/stream?output_format=" + Uri.EscapeDataString(outputFormat) +
                         "&optimize_streaming_latency=3";

            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.Timeout = 18000;
            req.ReadWriteTimeout = 18000;
            req.ContentType = "application/json";
            req.Accept = outputFormat.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase) ? "audio/pcm" : "audio/mpeg";
            req.Headers["xi-api-key"] = job.ApiKey;
            req.ContentLength = bodyBytes.Length;
            return req;
        }

        private void StreamAndPlayPcm(
            SpeakJob job,
            double speed,
            int gen,
            bool cacheEligible,
            Stopwatch sw,
            ref bool playedAnyAudio,
            ref int firstAudioMs)
        {
            byte[] bodyBytes;
            HttpWebRequest req = CreateTtsRequest(job, speed, FormatPcm24k, out bodyBytes);
            var cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;

            lock (_queueLock)
            {
                if (_disposed || gen != _generation)
                {
                    cts.Dispose();
                    return;
                }
                _activeRequest = req;
                _activeCts = cts;
            }

            try
            {
                using (var reqStream = req.GetRequestStream())
                {
                    reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                }

                using (var resp = GetResponseOrThrow(req, job.ApiKey))
                using (var stream = resp.GetResponseStream())
                {
                    if (stream == null) return;

                    byte[] readBuf = new byte[4800];
                    var pending = new MemoryStream(9600);
                    MemoryStream cacheStream = cacheEligible ? new MemoryStream(48000) : null;
                    try
                    {
                        int n;
                        while ((n = stream.Read(readBuf, 0, readBuf.Length)) > 0)
                        {
                            if (!IsGenerationCurrent(gen) || token.IsCancellationRequested) return;
                            pending.Write(readBuf, 0, n);
                            if (cacheStream != null)
                            {
                                cacheStream.Write(readBuf, 0, n);
                            }

                            // Lower threshold on first chunk (2400 B = 50 ms) for snappier TTFB, then 4800 B (100 ms)
                            int chunkThreshold = playedAnyAudio ? 4800 : 2400;
                            if (pending.Length >= chunkThreshold)
                            {
                                int even = (int)(pending.Length & ~1L);
                                byte[] all = pending.ToArray();
                                if (!playedAnyAudio)
                                {
                                    firstAudioMs = (int)sw.ElapsedMilliseconds;
                                }
                                _pcmPlayer.Enqueue(all, 0, even);
                                playedAnyAudio = true;
                                pending.SetLength(0);
                                if (all.Length > even) pending.Write(all, even, all.Length - even);
                            }
                        }

                        if (!IsGenerationCurrent(gen) || token.IsCancellationRequested) return;

                        if (pending.Length >= 2)
                        {
                            int even = (int)(pending.Length & ~1L);
                            byte[] tail = pending.ToArray();
                            if (!playedAnyAudio)
                            {
                                firstAudioMs = (int)sw.ElapsedMilliseconds;
                            }
                            _pcmPlayer.Enqueue(tail, 0, even);
                            playedAnyAudio = true;
                        }

                        if (cacheStream != null && cacheStream.Length >= 2 && IsGenerationCurrent(gen))
                        {
                            byte[] fullPcm = cacheStream.ToArray();
                            string key = BuildCacheKey(job.VoiceId, job.ModelId, speed, FormatPcm24k, job.Text);
                            PutCached(key, FormatPcm24k, fullPcm);
                        }
                    }
                    finally
                    {
                        if (cacheStream != null) cacheStream.Dispose();
                        pending.Dispose();
                    }
                }
            }
            finally
            {
                CleanupActiveRequest(req, cts);
            }
        }

        private void FetchAndPlayMp3(
            SpeakJob job,
            double speed,
            int gen,
            bool cacheEligible,
            Stopwatch sw,
            ref bool playedAnyAudio,
            ref int firstAudioMs)
        {
            byte[] bodyBytes;
            HttpWebRequest req = CreateTtsRequest(job, speed, FormatMp3, out bodyBytes);
            var cts = new CancellationTokenSource();
            CancellationToken token = cts.Token;

            lock (_queueLock)
            {
                if (_disposed || gen != _generation)
                {
                    cts.Dispose();
                    return;
                }
                _activeRequest = req;
                _activeCts = cts;
            }

            byte[] mp3Bytes = null;
            try
            {
                using (var reqStream = req.GetRequestStream())
                {
                    reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                }

                using (var resp = GetResponseOrThrow(req, job.ApiKey))
                using (var stream = resp.GetResponseStream())
                {
                    if (stream == null) return;
                    using (var ms = new MemoryStream(32768))
                    {
                        byte[] buf = new byte[8192];
                        int n;
                        while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (!IsGenerationCurrent(gen) || token.IsCancellationRequested) return;
                            ms.Write(buf, 0, n);
                        }
                        mp3Bytes = ms.ToArray();
                    }
                }
            }
            finally
            {
                CleanupActiveRequest(req, cts);
            }

            if (mp3Bytes == null || mp3Bytes.Length == 0 || !IsGenerationCurrent(gen)) return;

            firstAudioMs = (int)sw.ElapsedMilliseconds;
            if (cacheEligible)
            {
                string key = BuildCacheKey(job.VoiceId, job.ModelId, speed, FormatMp3, job.Text);
                PutCached(key, FormatMp3, mp3Bytes);
            }
            PlayMp3ViaMci(mp3Bytes, gen, ref playedAnyAudio);
        }

        private void PlayBufferedAudio(byte[] audioBytes, string format, int gen, ref bool playedAnyAudio)
        {
            if (audioBytes == null || audioBytes.Length == 0 || !IsGenerationCurrent(gen)) return;
            if (string.Equals(format, FormatMp3, StringComparison.OrdinalIgnoreCase))
            {
                PlayMp3ViaMci(audioBytes, gen, ref playedAnyAudio);
            }
            else
            {
                int offset = 0;
                const int chunkSize = 4800;
                while (offset < audioBytes.Length && IsGenerationCurrent(gen))
                {
                    int len = Math.Min(chunkSize, audioBytes.Length - offset);
                    len &= ~1;
                    if (len < 2) break;
                    _pcmPlayer.Enqueue(audioBytes, offset, len);
                    playedAnyAudio = true;
                    offset += len;
                }
            }
        }

        private void PlayMp3ViaMci(byte[] mp3Bytes, int gen, ref bool playedAnyAudio)
        {
            if (mp3Bytes == null || mp3Bytes.Length == 0 || !IsGenerationCurrent(gen)) return;

            string tempPath = Path.Combine(Path.GetTempPath(), "freefall-el-" + Guid.NewGuid().ToString("N") + ".mp3");
            string alias = "ff_el_" + Interlocked.Increment(ref _mciAliasCounter).ToString(CultureInfo.InvariantCulture);
            var cancelEv = new ManualResetEventSlim(false);
            bool opened = false;

            lock (_queueLock)
            {
                if (_disposed || gen != _generation)
                {
                    cancelEv.Dispose();
                    return;
                }
                _mciCancelEvent = cancelEv;
            }

            try
            {
                File.WriteAllBytes(tempPath, mp3Bytes);
                if (!IsGenerationCurrent(gen)) return;

                uint openErr = mciSendStringW("open \"" + tempPath + "\" type mpegvideo alias " + alias, null, 0, IntPtr.Zero);
                if (openErr != 0)
                {
                    throw new InvalidOperationException("Windows MCI could not open MP3 clip (code " + openErr + ").");
                }
                opened = true;

                if (!IsGenerationCurrent(gen)) return;

                SetPlayingSource(false, true);
                uint playErr = mciSendStringW("play " + alias, null, 0, IntPtr.Zero);
                if (playErr != 0)
                {
                    SetPlayingSource(false, false);
                    throw new InvalidOperationException("Windows MCI could not play MP3 clip (code " + playErr + ").");
                }
                playedAnyAudio = true;

                var statusBuf = new StringBuilder(64);
                while (IsGenerationCurrent(gen))
                {
                    if (cancelEv.Wait(15))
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
            finally
            {
                if (opened)
                {
                    try { mciSendStringW("stop " + alias, null, 0, IntPtr.Zero); } catch { }
                    try { mciSendStringW("close " + alias, null, 0, IntPtr.Zero); } catch { }
                }
                SetPlayingSource(false, false);

                lock (_queueLock)
                {
                    if (_mciCancelEvent == cancelEv) _mciCancelEvent = null;
                }
                try { cancelEv.Dispose(); } catch { }
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        private void CleanupActiveRequest(HttpWebRequest req, CancellationTokenSource cts)
        {
            lock (_queueLock)
            {
                if (_activeRequest == req) _activeRequest = null;
                if (_activeCts == cts) _activeCts = null;
            }
            if (cts != null)
            {
                try { cts.Dispose(); } catch { }
            }
        }

        private static HttpWebResponse GetResponseOrThrow(HttpWebRequest req, string apiKey)
        {
            try
            {
                var resp = (HttpWebResponse)req.GetResponse();
                int code = (int)resp.StatusCode;
                if (code < 200 || code >= 300)
                {
                    string body = ReadStreamSafe(resp);
                    resp.Close();
                    throw new ElevenLabsHttpException(code, body, FormatHttpError(code, body, apiKey));
                }
                return resp;
            }
            catch (WebException wex)
            {
                var errResp = wex.Response as HttpWebResponse;
                if (errResp != null)
                {
                    int code = (int)errResp.StatusCode;
                    string body = ReadStreamSafe(errResp);
                    try { errResp.Close(); } catch { }
                    throw new ElevenLabsHttpException(code, body, FormatHttpError(code, body, apiKey));
                }
                throw new InvalidOperationException(SanitizeError(wex.Message, apiKey));
            }
        }

        private static string ReadStreamSafe(HttpWebResponse resp)
        {
            if (resp == null) return "";
            try
            {
                using (var s = resp.GetResponseStream())
                {
                    if (s == null) return "";
                    using (var sr = new StreamReader(s, Encoding.UTF8))
                    {
                        string text = sr.ReadToEnd();
                        return text.Length > 1000 ? text.Substring(0, 1000) : text;
                    }
                }
            }
            catch
            {
                return "";
            }
        }

        private static string FormatHttpError(int statusCode, string body, string apiKey)
        {
            string detail = ExtractApiErrorMessage(body);
            string baseMsg;
            if (statusCode == 401)
            {
                baseMsg = "Invalid ElevenLabs API key (HTTP 401)";
            }
            else if (statusCode == 429)
            {
                baseMsg = "ElevenLabs rate limit or quota reached (HTTP 429)";
            }
            else
            {
                baseMsg = "ElevenLabs HTTP " + statusCode.ToString(CultureInfo.InvariantCulture);
            }
            if (!string.IsNullOrWhiteSpace(detail))
            {
                baseMsg = baseMsg + ": " + detail;
            }
            return SanitizeError(baseMsg, apiKey);
        }

        private static string ExtractApiErrorMessage(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "";
            try
            {
                var js = new JavaScriptSerializer();
                var dict = js.Deserialize<Dictionary<string, object>>(body);
                if (dict != null)
                {
                    object det;
                    if (dict.TryGetValue("detail", out det) && det != null)
                    {
                        var detDict = det as Dictionary<string, object>;
                        if (detDict != null)
                        {
                            object msg;
                            if (detDict.TryGetValue("message", out msg) && msg is string && !string.IsNullOrWhiteSpace((string)msg))
                            {
                                return ((string)msg).Trim();
                            }
                            object st;
                            if (detDict.TryGetValue("status", out st) && st is string && !string.IsNullOrWhiteSpace((string)st))
                            {
                                return ((string)st).Trim();
                            }
                        }
                        string detStr = det as string;
                        if (!string.IsNullOrWhiteSpace(detStr)) return detStr.Trim();
                    }
                }
            }
            catch { }
            return "";
        }

        private static string SanitizeError(string message, string apiKey)
        {
            string msg = message ?? "Unknown ElevenLabs error";
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                msg = BrainHost.RedactSecrets(msg, new[] { apiKey });
            }
            else
            {
                msg = BrainHost.RedactSecrets(msg, null);
            }
            return msg;
        }

        public static Task<List<ElevenLabsVoice>> FetchVoicesAsync(string apiKey)
        {
            string cleanKey = (apiKey ?? "").Trim();
            return Task.Run(delegate
            {
                if (string.IsNullOrEmpty(cleanKey))
                {
                    throw new InvalidOperationException("Enter an ElevenLabs API key first.");
                }
                EnsureTls12();
                var req = (HttpWebRequest)WebRequest.Create("https://api.elevenlabs.io/v1/voices");
                req.Method = "GET";
                req.Timeout = 15000;
                req.ReadWriteTimeout = 15000;
                req.Accept = "application/json";
                req.Headers["xi-api-key"] = cleanKey;

                using (var resp = GetResponseOrThrow(req, cleanKey))
                using (var stream = resp.GetResponseStream())
                {
                    if (stream == null) return new List<ElevenLabsVoice>();
                    using (var sr = new StreamReader(stream, Encoding.UTF8))
                    {
                        string json = sr.ReadToEnd();
                        return ParseVoicesJson(json);
                    }
                }
            });
        }

        public static List<ElevenLabsVoice> ParseVoicesJson(string json)
        {
            var custom = new List<ElevenLabsVoice>();
            var premade = new List<ElevenLabsVoice>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(json)) return premade;

            var js = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            var root = js.Deserialize<Dictionary<string, object>>(json);
            if (root == null) return premade;

            object voicesObj;
            if (!root.TryGetValue("voices", out voicesObj) || voicesObj == null) return premade;

            var arr = voicesObj as IEnumerable;
            if (arr == null || voicesObj is string) return premade;

            foreach (object item in arr)
            {
                var d = item as Dictionary<string, object>;
                if (d == null) continue;
                string vid = ReadDictString(d, "voice_id");
                string name = ReadDictString(d, "name");
                string cat = ReadDictString(d, "category");
                if (string.IsNullOrWhiteSpace(vid) || !seen.Add(vid)) continue;
                var v = new ElevenLabsVoice
                {
                    VoiceId = vid.Trim(),
                    Name = string.IsNullOrWhiteSpace(name) ? vid.Trim() : name.Trim(),
                    Category = (cat ?? "").Trim()
                };
                if (string.Equals(v.Category, "premade", StringComparison.OrdinalIgnoreCase))
                {
                    premade.Add(v);
                }
                else
                {
                    custom.Add(v);
                }
            }

            custom.Sort(delegate(ElevenLabsVoice a, ElevenLabsVoice b)
            {
                return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });
            premade.Sort(delegate(ElevenLabsVoice a, ElevenLabsVoice b)
            {
                return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });

            var result = new List<ElevenLabsVoice>(custom.Count + premade.Count);
            result.AddRange(custom);
            result.AddRange(premade);
            return result;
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
            lock (_queueLock)
            {
                if (_disposed) return;
                _disposed = true;
            }
            Stop();
            try { _pcmPlayer.PlayingChanged -= OnPcmPlayingChanged; } catch { }
            _pcmPlayer.Dispose();
        }

        internal static bool SelfTest(out string detail)
        {
            // 1. Built-in voice IDs must all be non-empty and unique
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < BuiltInVoices.Length; i++)
            {
                string id = BuiltInVoices[i].VoiceId;
                if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                {
                    detail = "duplicate or empty built-in voice ID at index " + i;
                    return false;
                }
            }

            // 2. Speed mapping (-4..+4 -> 0.80..1.20, clamped 0.70..1.20) & natural voice settings
            if (Math.Abs(MapRateToSpeed(-4) - 0.80) > 0.001 ||
                Math.Abs(MapRateToSpeed(0) - 1.00) > 0.001 ||
                Math.Abs(MapRateToSpeed(4) - 1.20) > 0.001 ||
                Math.Abs(MapRateToSpeed(-10) - 0.70) > 0.001 ||
                Math.Abs(MapRateToSpeed(10) - 1.20) > 0.001)
            {
                detail = "MapRateToSpeed bounds invalid";
                return false;
            }
            var vs = BuildVoiceSettings(1.0);
            if (Math.Abs(Convert.ToDouble(vs["stability"], CultureInfo.InvariantCulture) - 0.42) > 0.001 ||
                Math.Abs(Convert.ToDouble(vs["similarity_boost"], CultureInfo.InvariantCulture) - 0.78) > 0.001 ||
                Math.Abs(Convert.ToDouble(vs["style"], CultureInfo.InvariantCulture) - 0.20) > 0.001 ||
                !Convert.ToBoolean(vs["use_speaker_boost"], CultureInfo.InvariantCulture))
            {
                detail = "BuildVoiceSettings expressive defaults invalid";
                return false;
            }

            // 3. MP3 fallback heuristic
            if (!ShouldFallbackToMp3(403, "{\"detail\":{\"status\":\"output_format_not_allowed\"}}") ||
                ShouldFallbackToMp3(403, "{\"detail\":{\"status\":\"invalid_api_key\"}}") ||
                ShouldFallbackToMp3(401, "") ||
                !ShouldFallbackToMp3(400, "pcm_24000 requires paid tier"))
            {
                detail = "ShouldFallbackToMp3 classification invalid";
                return false;
            }

            // 4. Voices JSON parser (custom sorted ahead of premade)
            string sampleJson = "{\"voices\":[{\"voice_id\":\"v1\",\"name\":\"Rachel\",\"category\":\"premade\"},{\"voice_id\":\"v2\",\"name\":\"My Clone\",\"category\":\"cloned\"}]}";
            var parsed = ParseVoicesJson(sampleJson);
            if (parsed.Count != 2 || parsed[0].VoiceId != "v2" || parsed[1].VoiceId != "v1")
            {
                detail = "ParseVoicesJson ordering or parsing failed";
                return false;
            }

            // 5. LRU cache eviction cap (32) + secret redaction check
            using (var tts = new ElevenLabsTts())
            {
                for (int i = 0; i < MaxCachedPhrases + 5; i++)
                {
                    tts.PutCached("k" + i.ToString(CultureInfo.InvariantCulture), FormatPcm24k, new byte[] { 1, 2, 3, 4 });
                }
                if (tts.CacheCount != MaxCachedPhrases)
                {
                    detail = "LRU cache exceeded max capacity: " + tts.CacheCount;
                    return false;
                }
                byte[] unusedBytes;
                string unusedFmt;
                if (tts.TryGetCached("k0", out unusedBytes, out unusedFmt) ||
                    !tts.TryGetCached("k" + (MaxCachedPhrases + 4).ToString(CultureInfo.InvariantCulture), out unusedBytes, out unusedFmt))
                {
                    detail = "LRU cache eviction order invalid";
                    return false;
                }
                tts.Stop();
            }

            string redacted = BrainHost.RedactSecrets("err xi-api-key sk_0123456789abcdef0123456789 failed");
            if (redacted.Contains("sk_0123456789"))
            {
                detail = "BrainHost.RedactSecrets did not scrub ElevenLabs sk_ key";
                return false;
            }

            detail = "ElevenLabsTts self-test OK (" + BuiltInVoices.Length + " voices, LRU=" + MaxCachedPhrases + ")";
            return true;
        }

        private sealed class ElevenLabsHttpException : Exception
        {
            public readonly int StatusCode;
            public readonly string ResponseBody;

            public ElevenLabsHttpException(int statusCode, string responseBody, string message)
                : base(message)
            {
                StatusCode = statusCode;
                ResponseBody = responseBody ?? "";
            }
        }

        /// <summary>
        /// Real-time winmm.dll waveOut PCM player for streaming 16-bit signed mono PCM chunks.
        /// </summary>
        private sealed class StreamWaveOutPlayer : IDisposable
        {
            private const uint WHDR_DONE = 1;
            private const uint WAVE_MAPPER = 0xFFFFFFFFU;
            private const int PlaybackPollIntervalMs = 40;
            private const int IdleCheckIntervalMs = 1000;
            private const int IdleCloseMs = 5000;

            private sealed class OutBuf
            {
                public IntPtr Header;
                public IntPtr Data;
                public bool Prepared;
            }

            [StructLayout(LayoutKind.Sequential, Pack = 2)]
            private struct WAVEFORMATEX
            {
                public ushort wFormatTag, nChannels;
                public uint nSamplesPerSec, nAvgBytesPerSec;
                public ushort nBlockAlign, wBitsPerSample, cbSize;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct WAVEHDR
            {
                public IntPtr lpData;
                public uint dwBufferLength, dwBytesRecorded;
                public UIntPtr dwUser;
                public uint dwFlags, dwLoops;
                public IntPtr lpNext;
                public UIntPtr reserved;
            }

            [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr hwo, uint uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
            [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
            [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);
            [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);
            [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr hwo);
            [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr hwo);

            private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
            private readonly int _sampleRate;
            private readonly object _lock = new object();
            private readonly Queue<OutBuf> _active = new Queue<OutBuf>();
            private IntPtr _handle = IntPtr.Zero;
            private Timer _pollTimer;
            private long _lastActivityTick;
            private bool _isPlaying = false;
            private bool _disposed = false;

            public event Action<bool> PlayingChanged;

            public StreamWaveOutPlayer(int sampleRate)
            {
                _sampleRate = sampleRate > 0 ? sampleRate : 24000;
            }

            public void Enqueue(byte[] pcm, int offset, int length)
            {
                if (pcm == null || length < 2) return;
                int evenLen = length & ~1;
                if (evenLen <= 0 || offset < 0 || offset + evenLen > pcm.Length) return;

                bool notifyPlaying = false;
                lock (_lock)
                {
                    if (_disposed) return;
                    EnsureOpenLocked();
                    if (_handle == IntPtr.Zero) return;
                    ReapDoneLocked();

                    var item = new OutBuf();
                    try
                    {
                        item.Data = Marshal.AllocHGlobal(evenLen);
                        Marshal.Copy(pcm, offset, item.Data, evenLen);
                        item.Header = Marshal.AllocHGlobal((int)HeaderSize);
                        Marshal.StructureToPtr(new WAVEHDR
                        {
                            lpData = item.Data,
                            dwBufferLength = (uint)evenLen
                        }, item.Header, false);

                        if (waveOutPrepareHeader(_handle, item.Header, HeaderSize) != 0)
                        {
                            FreeItem(item);
                            return;
                        }
                        item.Prepared = true;
                        if (waveOutWrite(_handle, item.Header, HeaderSize) != 0)
                        {
                            try { waveOutUnprepareHeader(_handle, item.Header, HeaderSize); } catch { }
                            item.Prepared = false;
                            FreeItem(item);
                            return;
                        }
                        _active.Enqueue(item);
                        _lastActivityTick = Stopwatch.GetTimestamp();
                        if (!_isPlaying)
                        {
                            _isPlaying = true;
                            notifyPlaying = true;
                        }
                        ArmTimerLocked(PlaybackPollIntervalMs);
                    }
                    catch
                    {
                        if (item.Prepared && _handle != IntPtr.Zero)
                        {
                            try { waveOutUnprepareHeader(_handle, item.Header, HeaderSize); } catch { }
                        }
                        FreeItem(item);
                    }
                }
                if (notifyPlaying)
                {
                    RaisePlayingChanged(true);
                }
            }

            public void Flush()
            {
                bool notifyStopped = false;
                lock (_lock)
                {
                    if (_isPlaying)
                    {
                        _isPlaying = false;
                        notifyStopped = true;
                    }
                    if (_handle != IntPtr.Zero)
                    {
                        try { waveOutReset(_handle); } catch { }
                        while (_active.Count > 0)
                        {
                            var item = _active.Dequeue();
                            if (item.Prepared)
                            {
                                try { waveOutUnprepareHeader(_handle, item.Header, HeaderSize); } catch { }
                                item.Prepared = false;
                            }
                            FreeItem(item);
                        }
                        _lastActivityTick = Stopwatch.GetTimestamp();
                        ArmTimerLocked(IdleCheckIntervalMs);
                    }
                }
                if (notifyStopped)
                {
                    RaisePlayingChanged(false);
                }
            }

            private void RaisePlayingChanged(bool playing)
            {
                var ev = PlayingChanged;
                if (ev != null)
                {
                    try { ev(playing); } catch { }
                }
            }

            private void ArmTimerLocked(int intervalMs)
            {
                if (_disposed || _handle == IntPtr.Zero) return;
                if (_pollTimer == null)
                {
                    _pollTimer = new Timer(OnTimerTick, null, intervalMs, intervalMs);
                }
                else
                {
                    try { _pollTimer.Change(intervalMs, intervalMs); } catch { }
                }
            }

            private void OnTimerTick(object state)
            {
                bool notifyStopped = false;
                lock (_lock)
                {
                    if (_disposed || _handle == IntPtr.Zero)
                    {
                        if (_isPlaying)
                        {
                            _isPlaying = false;
                            notifyStopped = true;
                        }
                        if (_pollTimer != null)
                        {
                            try { _pollTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                        }
                    }
                    else
                    {
                        ReapDoneLocked();
                        if (_active.Count > 0)
                        {
                            _lastActivityTick = Stopwatch.GetTimestamp();
                            return;
                        }
                        if (_isPlaying)
                        {
                            _isPlaying = false;
                            notifyStopped = true;
                            _lastActivityTick = Stopwatch.GetTimestamp();
                            ArmTimerLocked(IdleCheckIntervalMs);
                        }
                        else
                        {
                            double idleMs = (Stopwatch.GetTimestamp() - _lastActivityTick) * 1000.0 / Stopwatch.Frequency;
                            if (idleMs >= IdleCloseMs)
                            {
                                try { waveOutReset(_handle); } catch { }
                                try { waveOutClose(_handle); } catch { }
                                _handle = IntPtr.Zero;
                                if (_pollTimer != null)
                                {
                                    try { _pollTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                                }
                            }
                        }
                    }
                }
                if (notifyStopped)
                {
                    RaisePlayingChanged(false);
                }
            }

            private void EnsureOpenLocked()
            {
                if (_handle != IntPtr.Zero) return;
                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 1,
                    nChannels = 1,
                    nSamplesPerSec = (uint)_sampleRate,
                    nAvgBytesPerSec = (uint)(_sampleRate * 2),
                    nBlockAlign = 2,
                    wBitsPerSample = 16,
                    cbSize = 0
                };
                IntPtr h;
                if (waveOutOpen(out h, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) == 0)
                {
                    _handle = h;
                }
            }

            private void ReapDoneLocked()
            {
                while (_active.Count > 0)
                {
                    var head = _active.Peek();
                    var hdr = (WAVEHDR)Marshal.PtrToStructure(head.Header, typeof(WAVEHDR));
                    if ((hdr.dwFlags & WHDR_DONE) == 0) break;
                    _active.Dequeue();
                    if (head.Prepared && _handle != IntPtr.Zero)
                    {
                        try { waveOutUnprepareHeader(_handle, head.Header, HeaderSize); } catch { }
                        head.Prepared = false;
                    }
                    FreeItem(head);
                }
            }

            private static void FreeItem(OutBuf item)
            {
                if (item.Header != IntPtr.Zero) { Marshal.FreeHGlobal(item.Header); item.Header = IntPtr.Zero; }
                if (item.Data != IntPtr.Zero) { Marshal.FreeHGlobal(item.Data); item.Data = IntPtr.Zero; }
            }

            public void Dispose()
            {
                bool notifyStopped = false;
                lock (_lock)
                {
                    if (_disposed) return;
                    _disposed = true;
                    if (_isPlaying)
                    {
                        _isPlaying = false;
                        notifyStopped = true;
                    }
                    if (_pollTimer != null)
                    {
                        try { _pollTimer.Dispose(); } catch { }
                        _pollTimer = null;
                    }
                    if (_handle != IntPtr.Zero)
                    {
                        try { waveOutReset(_handle); } catch { }
                        while (_active.Count > 0)
                        {
                            var item = _active.Dequeue();
                            if (item.Prepared)
                            {
                                try { waveOutUnprepareHeader(_handle, item.Header, HeaderSize); } catch { }
                                item.Prepared = false;
                            }
                            FreeItem(item);
                        }
                        try { waveOutClose(_handle); } catch { }
                        _handle = IntPtr.Zero;
                    }
                }
                if (notifyStopped)
                {
                    RaisePlayingChanged(false);
                }
            }
        }
    }
}
