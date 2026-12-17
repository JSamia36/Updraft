using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Speech.Synthesis;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FreefallWindows
{
    public sealed class VoiceEngine : IDisposable
    {
        public static readonly string[] OpenAiVoices = new[]
        {
            "alloy", "ash", "coral", "echo", "fable", "nova", "onyx", "sage", "shimmer"
        };

        private readonly SpeechSynthesizer _tts;
        private readonly object _ttsLock = new object();
        private readonly PcmVoicePlayer _cloudPlayer = new PcmVoicePlayer();
        private readonly ElevenLabsTts _elevenLabs = new ElevenLabsTts();
        private readonly NeuralTts _neuralTts = new NeuralTts();
        private readonly VoicePack _voicePack = new VoicePack();
        private readonly Queue<string> _cloudQueue = new Queue<string>();
        private readonly object _cloudLock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        private bool _cloudDraining = false;
        private int _cloudGen = 0;
        private HttpWebRequest _activeRequest;
        private string _voiceName = "";
        private int _voiceRate = 1;
        private readonly object _speakingLock = new object();
        private bool _localSpeaking = false;
        private bool _cloudPlaying = false;
        private bool _elevenLabsSpeaking = false;
        private bool _voicePackPlaying = false;
        private bool _neuralPlaying = false;
        private bool _isSpeaking = false;
        private DateTime _lastSpeechEndUtc = DateTime.MinValue;

        public bool TtsEnabled = true;
        public string EngineMode = "neural"; // "neural" | "windows" | "openai" | "elevenlabs"
        public int BrainPort = NeuralTts.DefaultPort;
        public string NeuralVoiceId = NeuralTts.DefaultVoiceId;
        public string OpenAiApiKey = "";
        public string ElevenLabsApiKey = "";
        public string ElevenLabsVoiceId = ElevenLabsTts.DefaultVoiceId;
        public string ElevenLabsModelId = ElevenLabsTts.DefaultModelId;

        public static int BuiltInVoicePackCount
        {
            get { return VoicePack.DefaultPhraseCount; }
        }

        public string TtsProvider
        {
            get { return EngineMode; }
            set { EngineMode = value ?? "neural"; }
        }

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

        public event Action<string> ErrorOccurred;
        public event Action<bool> SpeakingChanged;

        public string VoiceName
        {
            get { return _voiceName; }
            set
            {
                _voiceName = value ?? "";
                ApplyLocalVoiceSettings();
            }
        }

        public int VoiceRate
        {
            get { return _voiceRate; }
            set
            {
                _voiceRate = Math.Max(-10, Math.Min(10, value));
                ApplyLocalVoiceSettings();
            }
        }

        public VoiceEngine()
        {
            try
            {
                _tts = new SpeechSynthesizer();
                _tts.SpeakStarted += OnLocalSpeakStarted;
                _tts.SpeakCompleted += OnLocalSpeakCompleted;
            }
            catch
            {
                _tts = null;
            }
            _cloudPlayer.PlayingChanged += OnCloudPlayingChanged;
            _elevenLabs.PlayingChanged += OnElevenLabsPlayingChanged;
            _elevenLabs.ErrorOccurred += OnElevenLabsError;
            _neuralTts.PlayingChanged += OnNeuralPlayingChanged;
            _neuralTts.ErrorOccurred += OnNeuralError;
            _voicePack.PlayingChanged += OnVoicePackPlayingChanged;
            ApplyLocalVoiceSettings();
        }

        private void OnLocalSpeakStarted(object sender, SpeakStartedEventArgs e)
        {
            SetSpeakingSource(0, true);
        }

        private void OnLocalSpeakCompleted(object sender, SpeakCompletedEventArgs e)
        {
            SetSpeakingSource(0, false);
        }

        private void OnCloudPlayingChanged(bool playing)
        {
            SetSpeakingSource(1, playing);
        }

        private void OnElevenLabsPlayingChanged(bool playing)
        {
            SetSpeakingSource(2, playing);
        }

        private void OnVoicePackPlayingChanged(bool playing)
        {
            SetSpeakingSource(3, playing);
        }

        private void OnNeuralPlayingChanged(bool playing)
        {
            SetSpeakingSource(4, playing);
        }

        private void OnNeuralError(string err)
        {
            if (string.IsNullOrWhiteSpace(err)) return;
            string safe = RedactVoiceError(err);
            var ev = ErrorOccurred;
            if (ev != null)
            {
                try { ev("Neural TTS: " + safe); } catch { }
            }
        }

        private void OnElevenLabsError(string err)
        {
            if (string.IsNullOrWhiteSpace(err)) return;
            string safe = RedactVoiceError(err);
            var ev = ErrorOccurred;
            if (ev != null)
            {
                try { ev("ElevenLabs: " + safe); } catch { }
            }
        }

        private string RedactVoiceError(string err)
        {
            var secrets = new List<string>();
            if (!string.IsNullOrWhiteSpace(ElevenLabsApiKey)) secrets.Add(ElevenLabsApiKey.Trim());
            if (!string.IsNullOrWhiteSpace(OpenAiApiKey)) secrets.Add(OpenAiApiKey.Trim());
            return BrainHost.RedactSecrets(err ?? "", secrets);
        }

        private void SetSpeakingSource(int source, bool active)
        {
            bool changed = false;
            bool nowSpeaking;
            lock (_speakingLock)
            {
                if (source == 0) _localSpeaking = active;
                else if (source == 1) _cloudPlaying = active;
                else if (source == 2) _elevenLabsSpeaking = active;
                else if (source == 3) _voicePackPlaying = active;
                else _neuralPlaying = active;
                nowSpeaking = _localSpeaking || _cloudPlaying || _elevenLabsSpeaking || _voicePackPlaying || _neuralPlaying;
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
                var ev = SpeakingChanged;
                if (ev != null)
                {
                    try { ev(nowSpeaking); } catch { }
                }
            }
        }

        private void ApplyLocalVoiceSettings()
        {
            lock (_ttsLock)
            {
                if (_tts == null) return;
                try { _tts.Rate = Math.Max(-10, Math.Min(10, _voiceRate)); } catch { }
                bool isCloud = string.Equals(EngineMode, "openai", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(EngineMode, "elevenlabs", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(EngineMode, "neural", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(_voiceName) && !isCloud)
                {
                    try { _tts.SelectVoice(_voiceName); } catch { }
                }
            }
        }

        public static string[] ListVoices()
        {
            var names = new List<string>();
            try
            {
                using (var s = new SpeechSynthesizer())
                {
                    foreach (var v in s.GetInstalledVoices())
                    {
                        if (v != null && v.Enabled && v.VoiceInfo != null && !string.IsNullOrWhiteSpace(v.VoiceInfo.Name))
                        {
                            names.Add(v.VoiceInfo.Name);
                        }
                    }
                }
            }
            catch { }
            return names.ToArray();
        }

        public void Speak(string text, bool interrupt = false)
        {
            if (!TtsEnabled || string.IsNullOrWhiteSpace(text)) return;
            string clean = text.Trim();

            string mode = (EngineMode ?? "neural").Trim();
            bool isNeuralMode = string.IsNullOrEmpty(mode) ||
                                string.Equals(mode, "neural", StringComparison.OrdinalIgnoreCase);
            bool isWindowsMode = string.Equals(mode, "windows", StringComparison.OrdinalIgnoreCase);
            bool isElevenDefaultVoice = string.Equals(mode, "elevenlabs", StringComparison.OrdinalIgnoreCase) &&
                                        string.Equals(ElevenLabsTts.NormalizeVoiceId(ElevenLabsVoiceId), ElevenLabsTts.DefaultVoiceId, StringComparison.OrdinalIgnoreCase);

            if (isNeuralMode || isWindowsMode || isElevenDefaultVoice)
            {
                string mp3Path;
                if (_voicePack.TryMatch(clean, out mp3Path))
                {
                    if (interrupt)
                    {
                        _neuralTts.Stop();
                        _elevenLabs.Stop();
                        CancelOpenAiOnly();
                        lock (_ttsLock)
                        {
                            if (_tts != null) { try { _tts.SpeakAsyncCancelAll(); } catch { } }
                        }
                    }
                    _voicePack.Play(mp3Path, interrupt);
                    return;
                }
            }

            if (isNeuralMode)
            {
                if (interrupt)
                {
                    _voicePack.Stop();
                    _elevenLabs.Stop();
                    CancelOpenAiOnly();
                    lock (_ttsLock)
                    {
                        if (_tts != null) { try { _tts.SpeakAsyncCancelAll(); } catch { } }
                    }
                }
                _neuralTts.BrainPort = BrainPort;
                int errNotified = 0;
                Action<string, string> neuralFallback = delegate(string fallbackText, string errMsg)
                {
                    if (Interlocked.Exchange(ref errNotified, 1) == 0)
                    {
                        string safeErr = RedactVoiceError(errMsg);
                        var errEv = ErrorOccurred;
                        if (errEv != null)
                        {
                            try { errEv("Neural voice unavailable (" + safeErr + "); using local Windows voice."); } catch { }
                        }
                    }
                    SpeakLocal(fallbackText, false);
                };

                List<string> sentences = SplitIntoSentences(clean);
                if (sentences.Count >= 2)
                {
                    _neuralTts.SpeakSentences(
                        sentences,
                        BrainPort,
                        NeuralVoiceId,
                        _voiceRate,
                        interrupt,
                        neuralFallback);
                }
                else
                {
                    _neuralTts.Speak(
                        clean,
                        BrainPort,
                        NeuralVoiceId,
                        _voiceRate,
                        interrupt,
                        neuralFallback);
                }
                return;
            }

            if (string.Equals(mode, "elevenlabs", StringComparison.OrdinalIgnoreCase))
            {
                string elKey = !string.IsNullOrWhiteSpace(ElevenLabsApiKey)
                    ? ElevenLabsApiKey.Trim()
                    : (Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY") ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(elKey))
                {
                    if (interrupt)
                    {
                        _voicePack.Stop();
                        _neuralTts.Stop();
                        CancelOpenAiOnly();
                        lock (_ttsLock)
                        {
                            if (_tts != null) { try { _tts.SpeakAsyncCancelAll(); } catch { } }
                        }
                    }
                    int elErrNotified = 0;
                    Action<string, string> elFallback = delegate(string fallbackText, string errMsg)
                    {
                        if (Interlocked.Exchange(ref elErrNotified, 1) == 0)
                        {
                            string safeErr = RedactVoiceError(errMsg);
                            var errEv = ErrorOccurred;
                            if (errEv != null)
                            {
                                try { errEv("ElevenLabs unavailable (" + safeErr + "); using local Windows voice."); } catch { }
                            }
                        }
                        SpeakLocal(fallbackText, false);
                    };

                    List<string> sentences = SplitIntoSentences(clean);
                    if (sentences.Count >= 2)
                    {
                        _elevenLabs.SpeakSentences(
                            sentences,
                            elKey,
                            ElevenLabsVoiceId,
                            ElevenLabsModelId,
                            _voiceRate,
                            interrupt,
                            elFallback);
                    }
                    else
                    {
                        _elevenLabs.Speak(
                            clean,
                            elKey,
                            ElevenLabsVoiceId,
                            ElevenLabsModelId,
                            _voiceRate,
                            interrupt,
                            elFallback);
                    }
                    return;
                }
            }

            bool useOpenAi = string.Equals(mode, "openai", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrWhiteSpace(OpenAiApiKey);
            if (useOpenAi)
            {
                if (interrupt)
                {
                    _voicePack.Stop();
                    _neuralTts.Stop();
                    _elevenLabs.Stop();
                }
                List<string> oaiSentences = SplitIntoSentences(clean);
                if (oaiSentences.Count >= 2)
                {
                    for (int si = 0; si < oaiSentences.Count; si++)
                    {
                        EnqueueOpenAiSpeak(oaiSentences[si], interrupt && si == 0);
                    }
                }
                else
                {
                    EnqueueOpenAiSpeak(clean, interrupt);
                }
                return;
            }
            if (interrupt)
            {
                _voicePack.Stop();
                _neuralTts.Stop();
                _elevenLabs.Stop();
                CancelOpenAiOnly();
            }
            SpeakLocal(clean, interrupt);
        }

        private void CancelOpenAiOnly()
        {
            HttpWebRequest req;
            lock (_cloudLock)
            {
                _cloudGen++;
                _cloudQueue.Clear();
                req = _activeRequest;
                _activeRequest = null;
            }
            if (req != null) { try { req.Abort(); } catch { } }
            _cloudPlayer.Flush();
        }

        private void SpeakLocal(string text, bool interrupt)
        {
            lock (_ttsLock)
            {
                if (_tts == null) return;
                try
                {
                    _tts.Rate = Math.Max(-10, Math.Min(10, _voiceRate));
                    if (interrupt) _tts.SpeakAsyncCancelAll();
                    _tts.SpeakAsync(text);
                }
                catch { }
            }
        }

        private void EnqueueOpenAiSpeak(string text, bool interrupt)
        {
            if (text.Length > 4000) text = text.Substring(0, 4000);
            int gen;
            bool startWorker = false;
            lock (_cloudLock)
            {
                if (interrupt)
                {
                    _cloudGen++;
                    _cloudQueue.Clear();
                    var req = _activeRequest;
                    _activeRequest = null;
                    if (req != null) { try { req.Abort(); } catch { } }
                    _cloudPlayer.Flush();
                }
                _cloudQueue.Enqueue(text);
                gen = _cloudGen;
                if (!_cloudDraining)
                {
                    _cloudDraining = true;
                    startWorker = true;
                }
            }
            if (interrupt)
            {
                lock (_ttsLock)
                {
                    if (_tts != null) { try { _tts.SpeakAsyncCancelAll(); } catch { } }
                }
            }
            if (startWorker)
            {
                Task.Run(() => DrainOpenAiQueue(gen));
            }
        }

        private void DrainOpenAiQueue(int startGen)
        {
            while (true)
            {
                string line;
                int gen;
                lock (_cloudLock)
                {
                    if (_cloudQueue.Count == 0)
                    {
                        _cloudDraining = false;
                        return;
                    }
                    line = _cloudQueue.Dequeue();
                    gen = _cloudGen;
                }

                bool played = false;
                try
                {
                    StreamOpenAiTts(line, gen, ref played);
                }
                catch (Exception ex)
                {
                    bool stillCurrent;
                    lock (_cloudLock) { stillCurrent = (gen == _cloudGen); }
                    if (stillCurrent)
                    {
                        var errEv = ErrorOccurred;
                        if (errEv != null) errEv("Cloud voice failed (" + ex.Message + "); using local Windows voice.");
                        if (!played) SpeakLocal(line, false);
                    }
                }
            }
        }

        private void StreamOpenAiTts(string text, int gen, ref bool played)
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch { }

            string voice = "alloy";
            if (!string.IsNullOrWhiteSpace(_voiceName))
            {
                string candidate = _voiceName.Trim().ToLowerInvariant();
                if (OpenAiVoices.Contains(candidate)) voice = candidate;
            }
            // Map -10..10 rate -> 0.5..2.0 speed (0..1 around 1.0)
            double norm = (_voiceRate + 10.0) / 20.0;
            double speed = Math.Round(Math.Pow(2.0, (norm - 0.5) * 2.0), 2);
            speed = Math.Max(0.25, Math.Min(4.0, speed));

            var bodyObj = new Dictionary<string, object>
            {
                { "model", "gpt-4o-mini-tts" },
                { "input", text },
                { "voice", voice },
                { "response_format", "pcm" },
                { "speed", speed }
            };
            byte[] bodyBytes = Encoding.UTF8.GetBytes(_json.Serialize(bodyObj));

            var req = (HttpWebRequest)WebRequest.Create("https://api.openai.com/v1/audio/speech");
            req.Method = "POST";
            req.Timeout = 20000;
            req.ReadWriteTimeout = 20000;
            req.ContentType = "application/json";
            req.Headers["Authorization"] = "Bearer " + OpenAiApiKey.Trim();
            req.ContentLength = bodyBytes.Length;

            lock (_cloudLock)
            {
                if (gen != _cloudGen) return;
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
                        throw new InvalidOperationException("HTTP " + code);
                    }
                    using (var stream = resp.GetResponseStream())
                    {
                        if (stream == null) return;
                        byte[] readBuf = new byte[4800];
                        var pending = new MemoryStream(9600);
                        int n;
                        while ((n = stream.Read(readBuf, 0, readBuf.Length)) > 0)
                        {
                            lock (_cloudLock)
                            {
                                if (gen != _cloudGen) return;
                            }
                            pending.Write(readBuf, 0, n);
                            if (pending.Length >= 4800)
                            {
                                int even = (int)(pending.Length & ~1L);
                                byte[] all = pending.ToArray();
                                _cloudPlayer.Enqueue(all, 0, even);
                                played = true;
                                pending.SetLength(0);
                                if (all.Length > even) pending.Write(all, even, all.Length - even);
                            }
                        }
                        lock (_cloudLock)
                        {
                            if (gen != _cloudGen) return;
                        }
                        if (pending.Length >= 2)
                        {
                            int even = (int)(pending.Length & ~1L);
                            byte[] tail = pending.ToArray();
                            _cloudPlayer.Enqueue(tail, 0, even);
                            played = true;
                        }
                    }
                }
            }
            finally
            {
                lock (_cloudLock)
                {
                    if (_activeRequest == req) _activeRequest = null;
                }
            }
        }

        public void StopSpeaking()
        {
            _voicePack.Stop();
            _neuralTts.Stop();
            _elevenLabs.Stop();
            CancelOpenAiOnly();
            lock (_ttsLock)
            {
                if (_tts != null) { try { _tts.SpeakAsyncCancelAll(); } catch { } }
            }
            bool changed = false;
            lock (_speakingLock)
            {
                _localSpeaking = false;
                _cloudPlaying = false;
                _elevenLabsSpeaking = false;
                _voicePackPlaying = false;
                _neuralPlaying = false;
                if (_isSpeaking)
                {
                    _isSpeaking = false;
                    _lastSpeechEndUtc = DateTime.UtcNow;
                    changed = true;
                }
            }
            if (changed)
            {
                var ev = SpeakingChanged;
                if (ev != null)
                {
                    try { ev(false); } catch { }
                }
            }
        }

        private static readonly HashSet<string> NonBreakingAbbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc",
            "eg", "ie", "e.g", "i.e", "u.s", "u.s.a", "a.m", "p.m",
            "fig", "no", "vol", "approx", "inc", "ltd", "co", "corp", "dept", "est",
            "jan", "feb", "mar", "apr", "jun", "jul", "aug", "sep", "sept", "oct", "nov", "dec",
            "mon", "tue", "wed", "thu", "fri", "sat", "sun", "v", "ver"
        };

        private const int MinMergedSentenceLength = 24;

        /// <summary>
        /// Splits multi-sentence text on `. ! ?` boundaries while preserving IP addresses
        /// (`65.109.92.5/21`), version numbers (`v0.4.0`), filenames (`home.css:582`),
        /// abbreviations (`e.g.`, `i.e.`, `Dr.`), and numbered list markers (`1.`),
        /// and merges fragments shorter than 24 characters so spoken playback sounds natural.
        /// </summary>
        public static List<string> SplitIntoSentences(string text)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return result;

            // Normalize whitespace cleanly into single spaces.
            var normSb = new StringBuilder(text.Length);
            bool prevSpace = true;
            for (int idx = 0; idx < text.Length; idx++)
            {
                char ch = text[idx];
                if (char.IsWhiteSpace(ch))
                {
                    if (!prevSpace)
                    {
                        normSb.Append(' ');
                        prevSpace = true;
                    }
                }
                else
                {
                    normSb.Append(ch);
                    prevSpace = false;
                }
            }
            string s = normSb.ToString().Trim();
            if (string.IsNullOrEmpty(s)) return result;

            var raw = new List<string>();
            int start = 0;
            int n = s.Length;
            int i = 0;
            while (i < n)
            {
                char c = s[i];
                if (c != '.' && c != '!' && c != '?')
                {
                    i++;
                    continue;
                }

                // Consume repeated sentence-ending punctuation (e.g. "...", "?!", "!!").
                int punctStart = i;
                int punctEnd = i;
                while (punctEnd + 1 < n && (s[punctEnd + 1] == '.' || s[punctEnd + 1] == '!' || s[punctEnd + 1] == '?'))
                {
                    punctEnd++;
                }

                // Consume optional closing quotes or brackets immediately after punctuation.
                int closeEnd = punctEnd;
                while (closeEnd + 1 < n && IsClosingSentencePunct(s[closeEnd + 1]))
                {
                    closeEnd++;
                }

                // Must be followed by end-of-string or whitespace. This protects decimals,
                // IPs (65.109.92.5/21), versions (v0.4.0), filenames (home.css:582), and domains.
                bool followedByBoundary = (closeEnd + 1 >= n) || char.IsWhiteSpace(s[closeEnd + 1]);
                if (!followedByBoundary)
                {
                    i = closeEnd + 1;
                    continue;
                }

                bool isBoundary = true;
                if (c == '.' && punctEnd == punctStart && closeEnd + 1 < n)
                {
                    // Single period followed by space: check abbreviations, initials, and numbered markers.
                    if (IsNonBreakingPeriod(s, punctStart, start))
                    {
                        isBoundary = false;
                    }
                }
                else if (c == '.' && punctEnd > punctStart && closeEnd + 1 < n)
                {
                    // Ellipsis followed by lowercase word continues the same thought.
                    int nextNonSpace = closeEnd + 1;
                    while (nextNonSpace < n && char.IsWhiteSpace(s[nextNonSpace])) nextNonSpace++;
                    if (nextNonSpace < n && char.IsLower(s[nextNonSpace]))
                    {
                        isBoundary = false;
                    }
                }

                if (isBoundary)
                {
                    string piece = s.Substring(start, closeEnd - start + 1).Trim();
                    if (!string.IsNullOrEmpty(piece))
                    {
                        raw.Add(piece);
                    }
                    int nextStart = closeEnd + 1;
                    while (nextStart < n && char.IsWhiteSpace(s[nextStart])) nextStart++;
                    start = nextStart;
                    i = nextStart;
                }
                else
                {
                    i = closeEnd + 1;
                }
            }

            if (start < n)
            {
                string tail = s.Substring(start).Trim();
                if (!string.IsNullOrEmpty(tail))
                {
                    raw.Add(tail);
                }
            }

            if (raw.Count <= 1) return raw;

            // Merge very short fragments (< 24 chars) so audio sounds natural and never choppy.
            string carry = "";
            for (int k = 0; k < raw.Count; k++)
            {
                string piece = string.IsNullOrEmpty(carry) ? raw[k] : (carry + " " + raw[k]);
                if (piece.Length < MinMergedSentenceLength && k < raw.Count - 1)
                {
                    carry = piece;
                }
                else
                {
                    result.Add(piece);
                    carry = "";
                }
            }
            if (!string.IsNullOrEmpty(carry))
            {
                if (result.Count > 0)
                {
                    result[result.Count - 1] = result[result.Count - 1] + " " + carry;
                }
                else
                {
                    result.Add(carry);
                }
            }
            if (result.Count >= 2 && result[result.Count - 1].Length < MinMergedSentenceLength)
            {
                result[result.Count - 2] = result[result.Count - 2] + " " + result[result.Count - 1];
                result.RemoveAt(result.Count - 1);
            }
            return result;
        }

        private static bool IsClosingSentencePunct(char ch)
        {
            return ch == '"' || ch == '\'' || ch == ')' || ch == ']' || ch == '\u201D' || ch == '\u2019';
        }

        private static bool IsNonBreakingPeriod(string s, int dotIdx, int sentenceStart)
        {
            if (dotIdx <= 0) return true;
            int tokStart = dotIdx - 1;
            while (tokStart >= 0 && (char.IsLetterOrDigit(s[tokStart]) || s[tokStart] == '.'))
            {
                tokStart--;
            }
            tokStart++;
            int tokLen = dotIdx - tokStart;
            if (tokLen <= 0) return false;

            string token = s.Substring(tokStart, tokLen);

            // Known abbreviations including dotted forms like "e.g" and "i.e".
            if (NonBreakingAbbreviations.Contains(token))
            {
                return true;
            }

            // Numbered list prefix like "1." or "12." at the start of a sentence.
            bool allDigits = true;
            for (int k = 0; k < token.Length; k++)
            {
                if (!char.IsDigit(token[k]))
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits && token.Length <= 3 && tokStart == sentenceStart)
            {
                return true;
            }

            // Single-letter middle initial (e.g. "J. Smith") when preceded by start/space.
            if (token.Length == 1 && char.IsLetter(token[0]) && (tokStart == 0 || char.IsWhiteSpace(s[tokStart - 1])))
            {
                return true;
            }

            // Dotted multi-letter acronym like "u.s." or "p.m." (alternating single letters and dots).
            if (token.IndexOf('.') >= 0 && token.Length <= 7)
            {
                string[] parts = token.Split('.');
                bool allSingleLetters = parts.Length >= 2;
                for (int k = 0; k < parts.Length; k++)
                {
                    if (parts[k].Length != 1 || !char.IsLetter(parts[k][0]))
                    {
                        allSingleLetters = false;
                        break;
                    }
                }
                if (allSingleLetters) return true;
            }

            return false;
        }

        /// <summary>
        /// Offline self-test verifying sentence splitting preserves IP addresses (`65.109.92.5/21`),
        /// version strings (`v0.4.0`), filenames (`home.css:582`), abbreviations (`e.g.`, `i.e.`),
        /// merges short fragments (&lt; 24 chars), and cleanly splits multi-sentence replies.
        /// </summary>
        public static bool SelfTestStreaming(out string error)
        {
            error = "";

            // 1. IP address + CIDR + filename + abbreviation + version must not falsely split
            string techText = "Your server runs on 65.109.92.5/21 with Updraft v0.4.0 installed. Check e.g. home.css:582 for the flex rule, i.e. the toolbar layout!";
            List<string> techParts = SplitIntoSentences(techText);
            if (techParts.Count != 2 ||
                !techParts[0].Contains("65.109.92.5/21") ||
                !techParts[0].Contains("v0.4.0") ||
                !techParts[1].Contains("e.g. home.css:582") ||
                !techParts[1].Contains("i.e. the toolbar layout!"))
            {
                error = "SplitIntoSentences broke technical tokens (count=" + techParts.Count + ")";
                return false;
            }

            // 2. Short leading and trailing fragments (< 24 chars) must merge cleanly
            string shortFragText = "Sure! I opened the settings panel so you can adjust your voice speed easily. Done.";
            List<string> shortParts = SplitIntoSentences(shortFragText);
            if (shortParts.Count != 1 || !shortParts[0].StartsWith("Sure!", StringComparison.Ordinal) || !shortParts[0].EndsWith("Done.", StringComparison.Ordinal))
            {
                error = "SplitIntoSentences did not merge short fragments (<24 chars) cleanly (count=" + shortParts.Count + ")";
                return false;
            }

            // 3. Multi-sentence reply with 3 substantive sentences splits into 3 clean sentences
            string multiText = "First, I noticed the toolbar wraps on narrow screens. Second, the flex container is missing a gap property in home.css:582. Would you like me to apply that fix right now?";
            List<string> multiParts = SplitIntoSentences(multiText);
            if (multiParts.Count != 3 ||
                !multiParts[0].EndsWith("screens.", StringComparison.Ordinal) ||
                !multiParts[1].Contains("home.css:582.") ||
                !multiParts[2].EndsWith("right now?", StringComparison.Ordinal))
            {
                error = "SplitIntoSentences failed 3-sentence split (count=" + multiParts.Count + ")";
                return false;
            }

            // 4. Empty / whitespace returns 0 sentences
            if (SplitIntoSentences("   \r\n\t ").Count != 0)
            {
                error = "SplitIntoSentences did not return empty list for whitespace";
                return false;
            }

            return true;
        }

        private static readonly Regex WakePrefixStripRegex = new Regex(
            @"^(?:hey|okay|ok|o\.k\.?)[\s,.:;!\-\u2013\u2014]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DefaultWakeWordRegex = new Regex(
            @"^[\s,.:;!\-\u2013\u2014""'(\[]*(?:(?:hey|okay|ok|o\.k\.?)[\s,.:;!\-\u2013\u2014]+)?(?:up[\s-]*draft|free[\s-]*fall)\b[\s,.:;!\-\u2013\u2014]*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly char[] WakeTrimChars = new[]
        {
            ',', '.', ':', ';', '!', '?', '-', '\u2013', '\u2014', '"', '\'', '(', ')', '[', ']'
        };

        /// <summary>
        /// Matches a leading wake phrase such as "Hey Updraft", "OK Updraft", "Updraft",
        /// "Hey Freefall", "OK Freefall", "Okay Freefall", "Freefall", or "Free fall"
        /// (case-insensitive, tolerating punctuation) and outputs the remaining command text
        /// in <paramref name="stripped"/>.
        /// </summary>
        public static bool TryStripWakeWord(string text, string wakeWord, out string stripped)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                stripped = "";
                return false;
            }
            string trimmed = text.Trim();
            Regex rx = ResolveWakeRegex(wakeWord);
            Match m = rx.Match(trimmed);
            if (!m.Success)
            {
                stripped = trimmed;
                return false;
            }
            stripped = trimmed.Substring(m.Length).Trim();
            return true;
        }

        private static Regex ResolveWakeRegex(string wakeWord)
        {
            string raw = (wakeWord ?? "").Trim().Trim(WakeTrimChars).Trim();
            raw = WakePrefixStripRegex.Replace(raw, "").Trim();
            if (string.IsNullOrEmpty(raw))
            {
                return DefaultWakeWordRegex;
            }
            string compact = Regex.Replace(raw, @"[\s-]+", "").ToLowerInvariant();
            if (compact == "updraft" || compact == "freefall")
            {
                return DefaultWakeWordRegex;
            }
            string[] parts = Regex.Split(raw, @"[\s-]+");
            var tokens = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                if (!string.IsNullOrEmpty(parts[i]))
                {
                    tokens.Add(parts[i]);
                }
            }
            if (tokens.Count == 0)
            {
                return DefaultWakeWordRegex;
            }
            var escaped = new string[tokens.Count];
            for (int i = 0; i < tokens.Count; i++)
            {
                escaped[i] = Regex.Escape(tokens[i]);
            }
            string core = string.Join(@"[\s-]+", escaped);
            string lastToken = tokens[tokens.Count - 1];
            string boundary = Regex.IsMatch(lastToken, @"\w$") ? @"\b" : @"(?=$|[\s,.:;!\-\u2013\u2014])";
            string pattern = @"^[\s,.:;!\-\u2013\u2014""'(\[]*(?:(?:hey|okay|ok|o\.k\.?)[\s,.:;!\-\u2013\u2014]+)?(?:"
                + core + ")" + boundary + @"[\s,.:;!\-\u2013\u2014]*";
            return new Regex(pattern, RegexOptions.IgnoreCase);
        }

        public static string[] ListMicrophones()
        {
            return MicRecorder.ListDevices();
        }

        public static Task<Tuple<bool, int, string>> QuickMicCheckAsync(string deviceName, int durationMs = 1500)
        {
            int clampedMs = Math.Max(300, Math.Min(10000, durationMs));
            return Task.Run(delegate
            {
                string[] devices = MicRecorder.ListDevices();
                if (devices == null || devices.Length == 0)
                {
                    return Tuple.Create(false, 0, "No microphone detected on this PC.");
                }
                int chunks = 0;
                try
                {
                    using (var mic = new MicRecorder(deviceName, false))
                    {
                        mic.OnChunk += delegate(byte[] chunk)
                        {
                            if (chunk != null && chunk.Length > 0)
                            {
                                Interlocked.Increment(ref chunks);
                            }
                        };
                        var sw = Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < clampedMs)
                        {
                            int remaining = clampedMs - (int)sw.ElapsedMilliseconds;
                            if (remaining <= 0) break;
                            Thread.Sleep(Math.Min(40, remaining));
                        }
                        mic.Stop();

                        int maxPeak = mic.MaxPeak;
                        int seenChunks = Volatile.Read(ref chunks);
                        double peakDb = maxPeak > 0 ? 20.0 * Math.Log10(maxPeak / 32768.0) : -60.0;
                        bool hasSignal = seenChunks > 0 && maxPeak >= 220;

                        string diag;
                        if (seenChunks == 0)
                        {
                            diag = "Microphone opened, but no audio frames arrived. Check Windows microphone privacy permissions.";
                        }
                        else if (maxPeak < 60)
                        {
                            diag = "No signal detected (peak " + maxPeak + "). Check if the mic is muted or select another device.";
                        }
                        else if (maxPeak < 220)
                        {
                            diag = "Very faint signal (peak " + maxPeak + ", " + Math.Round(peakDb, 1) + " dBFS). Speak closer or raise mic volume.";
                        }
                        else if (maxPeak < 1500)
                        {
                            diag = "Signal detected (quiet — peak " + maxPeak + ", " + Math.Round(peakDb, 1) + " dBFS). Adaptive gain will boost it.";
                        }
                        else if (maxPeak > 30000)
                        {
                            diag = "Strong signal (peak " + maxPeak + ", near clipping). Slightly lower mic volume if audio distorts.";
                        }
                        else
                        {
                            diag = "Good microphone signal (peak " + maxPeak + ", " + Math.Round(peakDb, 1) + " dBFS).";
                        }
                        return Tuple.Create(hasSignal, maxPeak, diag);
                    }
                }
                catch (Exception ex)
                {
                    return Tuple.Create(false, 0, "Could not open microphone: " + ex.Message);
                }
            });
        }

        public static Task<string> TranscribeOfflineAsync(byte[] pcmBytes, int sampleRate)
        {
            return Task.Run(() => TranscribeOffline(pcmBytes, sampleRate));
        }

        public static string TranscribeOffline(byte[] pcmBytes, int sampleRate)
        {
            if (pcmBytes == null || pcmBytes.Length < sampleRate / 4) return "";
            var info = SpeechRecognitionEngine.InstalledRecognizers()
                .FirstOrDefault(r => r.Culture.Name.Equals("en-US", StringComparison.OrdinalIgnoreCase))
                ?? SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault();
            if (info == null)
            {
                throw new InvalidOperationException("No offline Windows speech recognizer installed.");
            }
            using (var wav = BuildWavStream(pcmBytes, sampleRate))
            using (var engine = new SpeechRecognitionEngine(info))
            {
                engine.LoadGrammar(new DictationGrammar());
                engine.SetInputToWaveStream(wav);
                var parts = new List<string>();
                while (true)
                {
                    RecognitionResult res;
                    try
                    {
                        res = engine.Recognize(TimeSpan.FromSeconds(4));
                    }
                    catch (InvalidOperationException)
                    {
                        break;
                    }
                    if (res == null) break;
                    if (!string.IsNullOrWhiteSpace(res.Text)) parts.Add(res.Text.Trim());
                }
                return string.Join(" ", parts).Trim();
            }
        }

        public static MemoryStream BuildWavStream(byte[] pcm, int rate)
        {
            var ms = new MemoryStream(pcm.Length + 44);
            using (var w = new BinaryWriter(ms, Encoding.ASCII, true))
            {
                w.Write(0x46464952); // RIFF
                w.Write(36 + pcm.Length);
                w.Write(0x45564157); // WAVE
                w.Write(0x20746d66); // fmt 
                w.Write(16);
                w.Write((ushort)1); // PCM
                w.Write((ushort)1); // mono
                w.Write(rate);
                w.Write(rate * 2);
                w.Write((ushort)2);
                w.Write((ushort)16);
                w.Write(0x61746164); // data
                w.Write(pcm.Length);
                w.Write(pcm, 0, pcm.Length);
            }
            ms.Position = 0;
            return ms;
        }

        public void Dispose()
        {
            StopSpeaking();
            if (_tts != null)
            {
                try { _tts.SpeakStarted -= OnLocalSpeakStarted; } catch { }
                try { _tts.SpeakCompleted -= OnLocalSpeakCompleted; } catch { }
            }
            try { _cloudPlayer.PlayingChanged -= OnCloudPlayingChanged; } catch { }
            try { _elevenLabs.PlayingChanged -= OnElevenLabsPlayingChanged; } catch { }
            try { _elevenLabs.ErrorOccurred -= OnElevenLabsError; } catch { }
            try { _neuralTts.PlayingChanged -= OnNeuralPlayingChanged; } catch { }
            try { _neuralTts.ErrorOccurred -= OnNeuralError; } catch { }
            try { _voicePack.PlayingChanged -= OnVoicePackPlayingChanged; } catch { }
            _voicePack.Dispose();
            _neuralTts.Dispose();
            _elevenLabs.Dispose();
            _cloudPlayer.Dispose();
            if (_tts != null)
            {
                try { _tts.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// Low-latency winmm waveOut PCM player (24 kHz mono 16-bit signed LE) for Live voice output
    /// and streamed OpenAI TTS. Supports continuous Enqueue and instant Flush.
    /// </summary>
    public sealed class PcmVoicePlayer : IDisposable
    {
        public const int SampleRate = 24000;
        private const uint WHDR_DONE = 1;
        private const uint WAVE_MAPPER = 0xFFFFFFFFU;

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
        private const int IdleCloseMs = 5000;
        private const int IdleCheckIntervalMs = 1000;
        private const int PlaybackPollIntervalMs = 80;
        private readonly object _lock = new object();
        private readonly Queue<OutBuf> _active = new Queue<OutBuf>();
        private IntPtr _handle = IntPtr.Zero;
        private Timer _idleTimer;
        private long _lastActivityTick;
        private bool _isPlaying = false;
        private bool _disposed = false;

        public event Action<bool> PlayingChanged;

        public bool IsPlaying
        {
            get
            {
                lock (_lock)
                {
                    if (_disposed || _handle == IntPtr.Zero) return false;
                    ReapDoneLocked();
                    return _active.Count > 0;
                }
            }
        }

        public void Enqueue(byte[] pcm)
        {
            if (pcm == null || pcm.Length < 2) return;
            Enqueue(pcm, 0, pcm.Length);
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
                    ArmIdleTimerLocked(PlaybackPollIntervalMs);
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
                    ArmIdleTimerLocked(IdleCheckIntervalMs);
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

        private void ArmIdleTimerLocked(int intervalMs)
        {
            if (_disposed || _handle == IntPtr.Zero) return;
            if (_idleTimer == null)
            {
                _idleTimer = new Timer(OnIdleTimerTick, null, intervalMs, intervalMs);
            }
            else
            {
                try { _idleTimer.Change(intervalMs, intervalMs); } catch { }
            }
        }

        private void OnIdleTimerTick(object state)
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
                    if (_idleTimer != null)
                    {
                        try { _idleTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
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
                        ArmIdleTimerLocked(IdleCheckIntervalMs);
                    }
                    else
                    {
                        double idleMs = (Stopwatch.GetTimestamp() - _lastActivityTick) * 1000.0 / Stopwatch.Frequency;
                        if (idleMs >= IdleCloseMs)
                        {
                            try { waveOutReset(_handle); } catch { }
                            try { waveOutClose(_handle); } catch { }
                            _handle = IntPtr.Zero;
                            if (_idleTimer != null)
                            {
                                try { _idleTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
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
                nSamplesPerSec = SampleRate,
                nAvgBytesPerSec = SampleRate * 2,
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
                if (_idleTimer != null)
                {
                    try { _idleTimer.Dispose(); } catch { }
                    _idleTimer = null;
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

    /// <summary>
    /// Low-latency winmm waveIn microphone recorder (24 kHz 16-bit mono PCM).
    /// Uses a continuous re-queued 40 ms ring buffer (no 20 s cap) with live OnChunk and
    /// OnLevelDb events for Live streaming, while keeping Poll()/StopAndGetPcm() compatible
    /// for push-to-talk.
    /// </summary>
    public sealed class MicRecorder : IDisposable
    {
        public const int SampleRate = 24000;
        public const int ChunkMs = 40;
        public const int PreRollChunks = 6; // 6 x 40 ms = 240 ms (~250 ms) rolling pre-roll ring buffer
        public const int WaveformBandCount = 8;
        private const int ChunkBytes = SampleRate * 2 * ChunkMs / 1000; // 1920 bytes (40 ms)
        private const int RingSlots = 16; // 640 ms ring buffer headroom
        private const uint WHDR_DONE = 1;
        private const uint CALLBACK_EVENT = 0x00050000;

        private sealed class Slot
        {
            public IntPtr Header;
            public IntPtr Buffer;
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

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WAVEINCAPS
        {
            public ushort wMid, wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szPname;
            public uint dwFormats;
            public ushort wChannels, wReserved1;
        }

        [DllImport("winmm.dll")] private static extern uint waveInOpen(out IntPtr hwi, uint uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);
        [DllImport("winmm.dll")] private static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveInStart(IntPtr hwi);
        [DllImport("winmm.dll")] private static extern uint waveInReset(IntPtr hwi);
        [DllImport("winmm.dll")] private static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);
        [DllImport("winmm.dll")] private static extern uint waveInClose(IntPtr hwi);
        [DllImport("winmm.dll")] private static extern uint waveInGetNumDevs();
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint waveInGetDevCaps(UIntPtr uDeviceID, out WAVEINCAPS pwic, uint cbwic);

        private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
        private readonly object _lock = new object();
        private readonly List<Slot> _slots = new List<Slot>(RingSlots);
        private readonly Queue<byte[]> _preRoll = new Queue<byte[]>(PreRollChunks + 1);
        private readonly MemoryStream _pcm = new MemoryStream(SampleRate * 2 * 4);
        private readonly AutoResetEvent _wakeEvent = new AutoResetEvent(false);
        private readonly double[] _waveformBands = new double[WaveformBandCount];
        private readonly bool _recordToBuffer;
        private Thread _pumpThread;
        private IntPtr _handle = IntPtr.Zero;
        private int _nextSlot = 0;
        private volatile bool _running = false;
        private bool _disposed = false;

        public event Action<byte[]> OnChunk;
        public event Action<double> OnLevelDb;
        public event Action<double> OnLevel;
        public event Action<double[]> OnBands;

        public int LastPeak { get; private set; }
        public int MaxPeak { get; private set; }
        public double LastRms { get; private set; }
        public double LastLevelDb { get; private set; }
        public double LastLevel { get; private set; }
        public int CapturedMs
        {
            get
            {
                lock (_lock)
                {
                    return (int)(_pcm.Length * 1000 / (SampleRate * 2));
                }
            }
        }

        public static string[] ListDevices()
        {
            uint n = waveInGetNumDevs();
            var list = new List<string>();
            for (uint i = 0; i < n; i++)
            {
                WAVEINCAPS c;
                if (waveInGetDevCaps(new UIntPtr(i), out c, (uint)Marshal.SizeOf(typeof(WAVEINCAPS))) == 0 && !string.IsNullOrWhiteSpace(c.szPname))
                {
                    list.Add(c.szPname);
                }
            }
            return list.ToArray();
        }

        private static uint ResolveDevice(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return uint.MaxValue; // WAVE_MAPPER (default mic)
            string[] all = ListDevices();
            for (int i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i], name, StringComparison.OrdinalIgnoreCase)) return (uint)i;
            }
            return uint.MaxValue;
        }

        public MicRecorder(string deviceName) : this(deviceName, true)
        {
        }

        public MicRecorder(string deviceName, bool recordToBuffer)
        {
            _recordToBuffer = recordToBuffer;
            LastLevelDb = -60.0;
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = 1,
                nSamplesPerSec = SampleRate,
                nAvgBytesPerSec = SampleRate * 2,
                nBlockAlign = 2,
                wBitsPerSample = 16,
                cbSize = 0
            };
            try
            {
                IntPtr evHandle = _wakeEvent.SafeWaitHandle.DangerousGetHandle();
                Check(waveInOpen(out _handle, ResolveDevice(deviceName), ref fmt, evHandle, IntPtr.Zero, CALLBACK_EVENT), "open");
                for (int i = 0; i < RingSlots; i++)
                {
                    var slot = new Slot();
                    _slots.Add(slot);
                    slot.Buffer = Marshal.AllocHGlobal(ChunkBytes);
                    slot.Header = Marshal.AllocHGlobal((int)HeaderSize);
                    Marshal.StructureToPtr(new WAVEHDR { lpData = slot.Buffer, dwBufferLength = ChunkBytes }, slot.Header, false);
                    Check(waveInPrepareHeader(_handle, slot.Header, HeaderSize), "prepare");
                    slot.Prepared = true;
                    Check(waveInAddBuffer(_handle, slot.Header, HeaderSize), "queue");
                }
                _running = true;
                Check(waveInStart(_handle), "start");

                _pumpThread = new Thread(PumpLoop)
                {
                    IsBackground = true,
                    Name = "FreefallMicPump"
                };
                _pumpThread.Start();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static void Check(uint status, string op)
        {
            if (status != 0) throw new InvalidOperationException("Microphone " + op + " failed (code " + status + ")");
        }

        private void PumpLoop()
        {
            while (_running)
            {
                _wakeEvent.WaitOne(40);
                if (!_running) break;
                DrainCompleted(true);
            }
        }

        public void Poll()
        {
            DrainCompleted(_running);
        }

        private void DrainCompleted(bool requeue)
        {
            List<byte[]> emitChunks = null;
            List<double> emitDbs = null;
            List<double> emitLevels = null;
            List<double[]> emitBands = null;
            bool wantBands = (OnBands != null);

            lock (_lock)
            {
                if (_disposed || _handle == IntPtr.Zero || _slots.Count == 0) return;
                int visited = 0;
                while (visited < _slots.Count)
                {
                    var slot = _slots[_nextSlot];
                    var h = (WAVEHDR)Marshal.PtrToStructure(slot.Header, typeof(WAVEHDR));
                    if ((h.dwFlags & WHDR_DONE) == 0) break;
                    visited++;
                    _nextSlot = (_nextSlot + 1) % _slots.Count;

                    int n = (int)(Math.Min(h.dwBytesRecorded, (uint)ChunkBytes) & ~1U);
                    if (n > 0)
                    {
                        var buf = new byte[n];
                        Marshal.Copy(slot.Buffer, buf, 0, n);

                        int peak;
                        double sumSq;
                        ComputeChunkStatsAndBands(buf, 0, n, _waveformBands, out peak, out sumSq);
                        int sampleCount = n / 2;
                        double rms = sampleCount > 0 ? Math.Sqrt(sumSq / sampleCount) : 0.0;
                        double db = rms > 1e-6 ? 20.0 * Math.Log10(rms) : -60.0;
                        if (db < -60.0) db = -60.0;
                        if (db > 0.0) db = 0.0;
                        double normLevel = Math.Max(0.0, Math.Min(1.0, (db + 50.0) / 50.0));

                        LastPeak = peak;
                        if (peak > MaxPeak) MaxPeak = peak;
                        LastRms = rms;
                        LastLevelDb = db;
                        LastLevel = normLevel;

                        _preRoll.Enqueue(buf);
                        while (_preRoll.Count > PreRollChunks)
                        {
                            _preRoll.Dequeue();
                        }

                        if (_recordToBuffer)
                        {
                            _pcm.Write(buf, 0, n);
                        }

                        if (emitChunks == null) emitChunks = new List<byte[]>();
                        if (emitDbs == null) emitDbs = new List<double>();
                        if (emitLevels == null) emitLevels = new List<double>();
                        emitChunks.Add(buf);
                        emitDbs.Add(db);
                        emitLevels.Add(normLevel);
                        if (wantBands)
                        {
                            if (emitBands == null) emitBands = new List<double[]>();
                            var bandSnap = new double[WaveformBandCount];
                            Array.Copy(_waveformBands, bandSnap, WaveformBandCount);
                            emitBands.Add(bandSnap);
                        }
                    }

                    if (requeue && _running && _handle != IntPtr.Zero)
                    {
                        h.dwBytesRecorded = 0;
                        h.dwFlags &= ~WHDR_DONE;
                        Marshal.StructureToPtr(h, slot.Header, false);
                        waveInAddBuffer(_handle, slot.Header, HeaderSize);
                    }
                }
            }

            if (emitChunks != null)
            {
                var chunkEv = OnChunk;
                var dbEv = OnLevelDb;
                var lvEv = OnLevel;
                var bandsEv = OnBands;
                for (int i = 0; i < emitChunks.Count; i++)
                {
                    if (dbEv != null) { try { dbEv(emitDbs[i]); } catch { } }
                    if (lvEv != null) { try { lvEv(emitLevels[i]); } catch { } }
                    if (bandsEv != null && emitBands != null && i < emitBands.Count)
                    {
                        try { bandsEv(emitBands[i]); } catch { }
                    }
                    if (chunkEv != null) { try { chunkEv(emitChunks[i]); } catch { } }
                }
            }
        }

        /// <summary>
        /// Computes an N-band normalized (0..1) sub-window RMS energy profile from 16-bit mono PCM
        /// directly into <paramref name="dest"/> with zero allocations.
        /// </summary>
        public static void ComputeWaveformBands(byte[] pcm, int offset, int length, double[] dest)
        {
            int unusedPeak;
            double unusedSumSq;
            ComputeChunkStatsAndBands(pcm, offset, length, dest, out unusedPeak, out unusedSumSq);
        }

        private static void ComputeChunkStatsAndBands(byte[] pcm, int offset, int length, double[] dest, out int peak, out double totalSumSq)
        {
            peak = 0;
            totalSumSq = 0.0;
            if (dest == null || dest.Length == 0) return;
            int bandCount = dest.Length;
            if (pcm == null || offset < 0 || length < 2 || offset + length > pcm.Length)
            {
                for (int b = 0; b < bandCount; b++) dest[b] = 0.0;
                return;
            }
            int sampleCount = (length & ~1) / 2;
            if (sampleCount <= 0)
            {
                for (int b = 0; b < bandCount; b++) dest[b] = 0.0;
                return;
            }
            for (int b = 0; b < bandCount; b++)
            {
                int start = (b * sampleCount) / bandCount;
                int end = ((b + 1) * sampleCount) / bandCount;
                if (end <= start)
                {
                    dest[b] = 0.0;
                    continue;
                }
                double bandSumSq = 0.0;
                for (int sIdx = start; sIdx < end; sIdx++)
                {
                    int j = offset + (sIdx * 2);
                    short s = (short)(pcm[j] | (pcm[j + 1] << 8));
                    int abs = Math.Abs((int)s);
                    if (abs > peak) peak = abs;
                    double f = s / 32768.0;
                    double sq = f * f;
                    bandSumSq += sq;
                    totalSumSq += sq;
                }
                double bRms = Math.Sqrt(bandSumSq / (end - start));
                double bDb = bRms > 1e-6 ? 20.0 * Math.Log10(bRms) : -60.0;
                if (bDb < -60.0) bDb = -60.0;
                if (bDb > 0.0) bDb = 0.0;
                double bNorm = (bDb + 50.0) / 50.0;
                if (bNorm < 0.0) bNorm = 0.0;
                else if (bNorm > 1.0) bNorm = 1.0;
                dest[b] = bNorm;
            }
        }

        public double[] CopyWaveformBands()
        {
            var copy = new double[WaveformBandCount];
            lock (_lock)
            {
                Array.Copy(_waveformBands, copy, WaveformBandCount);
            }
            return copy;
        }

        public byte[] GetPreRollPcm()
        {
            lock (_lock)
            {
                if (_preRoll.Count == 0) return new byte[0];
                int total = 0;
                foreach (var c in _preRoll)
                {
                    if (c != null) total += c.Length;
                }
                var outBuf = new byte[total];
                int offset = 0;
                foreach (var c in _preRoll)
                {
                    if (c != null && c.Length > 0)
                    {
                        Buffer.BlockCopy(c, 0, outBuf, offset, c.Length);
                        offset += c.Length;
                    }
                }
                return outBuf;
            }
        }

        public void ClearPreRoll()
        {
            lock (_lock)
            {
                _preRoll.Clear();
            }
        }

        public void Stop()
        {
            _running = false;
            try { _wakeEvent.Set(); } catch { }
            var t = _pumpThread;
            _pumpThread = null;
            if (t != null && t.IsAlive && t != Thread.CurrentThread)
            {
                try { t.Join(500); } catch { }
            }
            lock (_lock)
            {
                if (_handle != IntPtr.Zero)
                {
                    try { waveInReset(_handle); } catch { }
                }
            }
            DrainCompleted(false);
        }

        public byte[] StopAndGetPcm()
        {
            try
            {
                Stop();
                lock (_lock)
                {
                    return _pcm.ToArray();
                }
            }
            finally
            {
                Dispose();
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _wakeEvent.Set(); } catch { }
            var t = _pumpThread;
            _pumpThread = null;
            if (t != null && t.IsAlive && t != Thread.CurrentThread)
            {
                try { t.Join(500); } catch { }
            }

            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_handle != IntPtr.Zero)
                {
                    try { waveInReset(_handle); } catch { }
                    foreach (var slot in _slots)
                    {
                        if (slot.Prepared)
                        {
                            try { waveInUnprepareHeader(_handle, slot.Header, HeaderSize); } catch { }
                            slot.Prepared = false;
                        }
                    }
                    try { waveInClose(_handle); } catch { }
                    _handle = IntPtr.Zero;
                }
                foreach (var slot in _slots)
                {
                    if (slot.Header != IntPtr.Zero) Marshal.FreeHGlobal(slot.Header);
                    if (slot.Buffer != IntPtr.Zero) Marshal.FreeHGlobal(slot.Buffer);
                }
                _slots.Clear();
                _preRoll.Clear();
                Array.Clear(_waveformBands, 0, _waveformBands.Length);
                _pcm.Dispose();
                _wakeEvent.Dispose();
            }
        }
    }

    /// <summary>
    /// Continuous low-CPU hands-free voice activity monitor (24 kHz mono PCM16, 40 ms chunks).
    /// Maintains a rolling 250 ms pre-roll ring buffer (6 x 40 ms chunks) so the first syllable
    /// is never clipped, adapts to ambient room/headset noise floor, and suppresses TTS echo.
    /// </summary>
    public sealed class HandsFreeVoiceMonitor : IDisposable
    {
        private const int PreRollChunks = MicRecorder.PreRollChunks; // 6 x 40 ms = 240 ms (~250 ms)
        private const int TriggerFrames = 2;                         // 2 x 40 ms = 80 ms consecutive speech to start
        private const int SilenceEndFrames = 16;                     // 16 x 40 ms = 640 ms (~650 ms) post-speech silence
        private const int MaxUtteranceMs = 18000;                    // 18 s max utterance cap
        private const int MinUtteranceBytes = MicRecorder.SampleRate * 2 * 320 / 1000; // >= 320 ms incl. pre-roll

        private readonly object _stateLock = new object();
        private readonly Queue<byte[]> _preRoll = new Queue<byte[]>(PreRollChunks + 1);
        private readonly List<byte[]> _pendingTrigger = new List<byte[]>(TriggerFrames + 1);
        private readonly MemoryStream _utteranceBuf = new MemoryStream(MicRecorder.SampleRate * 2 * 4);

        private MicRecorder _mic;
        private volatile bool _running = false;
        private volatile bool _speechActive = false;
        private volatile bool _disposed = false;

        private int _consecutiveVoiceFrames = 0;
        private int _silenceFrames = 0;
        private double _noiseFloor = 0.008;
        private long _suppressUntilTick = 0;
        private Point _speechStartCursor = Point.Empty;

        /// <summary>
        /// VAD sensitivity from 1 (strict / noisy room) to 10 (easiest trigger / quiet whisper).
        /// </summary>
        public int Sensitivity = 5;

        /// <summary>
        /// Hard suppression flag (e.g. set true while TTS is actively speaking).
        /// </summary>
        public volatile bool Suppressed;

        public event Action SpeechStarted;
        public event Action<byte[], Point> UtteranceCaptured;
        public event Action SpeechEnded;
        public event Action<double> LevelChanged;
        public event Action<double[]> BandsChanged;

        public bool IsRunning { get { return _running; } }
        public bool IsSpeechActive { get { return _speechActive; } }

        public double[] CopyWaveformBands()
        {
            MicRecorder mic;
            lock (_stateLock)
            {
                mic = _mic;
            }
            if (mic != null)
            {
                return mic.CopyWaveformBands();
            }
            return new double[MicRecorder.WaveformBandCount];
        }

        public void SuppressForMs(int ms)
        {
            if (ms <= 0) return;
            long deltaTicks = (long)(ms * (Stopwatch.Frequency / 1000.0));
            long until = Stopwatch.GetTimestamp() + deltaTicks;
            lock (_stateLock)
            {
                if (until > _suppressUntilTick)
                {
                    _suppressUntilTick = until;
                }
            }
        }

        public void Start(string deviceName)
        {
            if (_disposed) throw new ObjectDisposedException("HandsFreeVoiceMonitor");
            Stop();

            lock (_stateLock)
            {
                ResetVadLocked();
                _noiseFloor = 0.008;
            }

            var mic = new MicRecorder(deviceName, false);
            mic.OnChunk += HandleChunk;
            mic.OnBands += HandleBands;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    mic.OnChunk -= HandleChunk;
                    mic.OnBands -= HandleBands;
                    mic.Dispose();
                    return;
                }
                _mic = mic;
                _running = true;
            }
        }

        private void HandleBands(double[] bands)
        {
            if (!_running || _disposed || bands == null) return;
            var ev = BandsChanged;
            if (ev != null)
            {
                try { ev(bands); } catch { }
            }
        }

        public void Stop()
        {
            MicRecorder toDispose = null;
            bool wasSpeechActive = false;

            lock (_stateLock)
            {
                _running = false;
                toDispose = _mic;
                _mic = null;
                wasSpeechActive = _speechActive;
                ResetVadLocked();
            }

            if (toDispose != null)
            {
                try { toDispose.OnChunk -= HandleChunk; } catch { }
                try { toDispose.OnBands -= HandleBands; } catch { }
                try { toDispose.Stop(); } catch { }
                try { toDispose.Dispose(); } catch { }
            }

            if (wasSpeechActive)
            {
                RaiseSpeechEnded();
            }
        }

        private void ResetVadLocked()
        {
            _speechActive = false;
            _consecutiveVoiceFrames = 0;
            _silenceFrames = 0;
            _preRoll.Clear();
            _pendingTrigger.Clear();
            _utteranceBuf.SetLength(0);
            _speechStartCursor = Point.Empty;
        }

        private static Point GetCurrentCursorPoint()
        {
            Win32.POINT pt;
            if (Win32.GetCursorPos(out pt))
            {
                return new Point(pt.X, pt.Y);
            }
            return Point.Empty;
        }

        private static void ComputeFrameMetrics(byte[] chunk, out double rms, out double normLevel)
        {
            int n = chunk.Length & ~1;
            int samples = n / 2;
            if (samples <= 0)
            {
                rms = 0.0;
                normLevel = 0.0;
                return;
            }
            double sum = 0.0;
            for (int i = 0; i < n; i += 2)
            {
                short s = (short)(chunk[i] | (chunk[i + 1] << 8));
                sum += s;
            }
            double mean = sum / samples;

            double sumSq = 0.0;
            for (int i = 0; i < n; i += 2)
            {
                short s = (short)(chunk[i] | (chunk[i + 1] << 8));
                double f = (s - mean) / 32768.0;
                sumSq += f * f;
            }
            rms = Math.Sqrt(sumSq / samples);
            double db = rms > 1e-6 ? 20.0 * Math.Log10(rms) : -60.0;
            if (db < -60.0) db = -60.0;
            if (db > 0.0) db = 0.0;
            normLevel = Math.Max(0.0, Math.Min(1.0, (db + 50.0) / 50.0));
        }

        private void HandleChunk(byte[] chunk)
        {
            if (!_running || _disposed || chunk == null || chunk.Length < 2) return;

            double rms;
            double normLevel;
            ComputeFrameMetrics(chunk, out rms, out normLevel);

            var levelEv = LevelChanged;
            if (levelEv != null)
            {
                try { levelEv(normLevel); } catch { }
            }

            bool fireSpeechStarted = false;
            bool fireSpeechEnded = false;
            byte[] capturedPcm = null;
            Point capturedCursor = Point.Empty;

            long nowTick = Stopwatch.GetTimestamp();

            lock (_stateLock)
            {
                if (!_running || _disposed) return;

                bool isSuppressed = Suppressed || (nowTick < _suppressUntilTick);
                if (isSuppressed)
                {
                    if (_speechActive)
                    {
                        fireSpeechEnded = true;
                    }
                    ResetVadLocked();
                }
                else
                {
                    int sens = Math.Max(1, Math.Min(10, Sensitivity));
                    double t = (sens - 1) / 9.0; // 0.0 (strict) .. 1.0 (easiest)
                    double startMult = 4.2 - 2.2 * t;
                    double minRms = 0.030 - 0.024 * t;
                    double startThreshold = Math.Max(minRms, _noiseFloor * startMult);
                    double continueThreshold = Math.Max(minRms * 0.65, _noiseFloor * (1.0 + (startMult - 1.0) * 0.55));

                    if (!_speechActive)
                    {
                        if (rms >= startThreshold)
                        {
                            _consecutiveVoiceFrames++;
                            _pendingTrigger.Add(chunk);
                            if (_consecutiveVoiceFrames >= TriggerFrames)
                            {
                                _speechActive = true;
                                _silenceFrames = 0;
                                _speechStartCursor = GetCurrentCursorPoint();
                                _utteranceBuf.SetLength(0);

                                while (_preRoll.Count > 0)
                                {
                                    byte[] pre = _preRoll.Dequeue();
                                    _utteranceBuf.Write(pre, 0, pre.Length);
                                }
                                for (int i = 0; i < _pendingTrigger.Count; i++)
                                {
                                    byte[] trig = _pendingTrigger[i];
                                    _utteranceBuf.Write(trig, 0, trig.Length);
                                }
                                _pendingTrigger.Clear();
                                fireSpeechStarted = true;
                            }
                        }
                        else
                        {
                            if (_pendingTrigger.Count > 0)
                            {
                                for (int i = 0; i < _pendingTrigger.Count; i++)
                                {
                                    EnqueuePreRollLocked(_pendingTrigger[i]);
                                }
                                _pendingTrigger.Clear();
                                _consecutiveVoiceFrames = 0;
                            }
                            EnqueuePreRollLocked(chunk);

                            // Slowly adapt ambient noise floor while idle
                            double updatedFloor = _noiseFloor * 0.96 + rms * 0.04;
                            if (updatedFloor < 0.0015) updatedFloor = 0.0015;
                            else if (updatedFloor > 0.08) updatedFloor = 0.08;
                            _noiseFloor = updatedFloor;
                        }
                    }
                    else
                    {
                        _utteranceBuf.Write(chunk, 0, chunk.Length);
                        if (rms >= continueThreshold)
                        {
                            _silenceFrames = 0;
                        }
                        else
                        {
                            _silenceFrames++;
                        }

                        int capturedMs = (int)(_utteranceBuf.Length * 1000L / (MicRecorder.SampleRate * 2));
                        if (_silenceFrames >= SilenceEndFrames || capturedMs >= MaxUtteranceMs)
                        {
                            if (_utteranceBuf.Length >= MinUtteranceBytes)
                            {
                                capturedPcm = _utteranceBuf.ToArray();
                                capturedCursor = _speechStartCursor;
                            }
                            ResetVadLocked();
                            fireSpeechEnded = true;
                        }
                    }
                }
            }

            if (fireSpeechStarted)
            {
                var startEv = SpeechStarted;
                if (startEv != null)
                {
                    try { startEv(); } catch { }
                }
            }

            if (capturedPcm != null)
            {
                var capEv = UtteranceCaptured;
                if (capEv != null)
                {
                    try { capEv(capturedPcm, capturedCursor); } catch { }
                }
            }

            if (fireSpeechEnded)
            {
                RaiseSpeechEnded();
            }
        }

        private void EnqueuePreRollLocked(byte[] chunk)
        {
            _preRoll.Enqueue(chunk);
            while (_preRoll.Count > PreRollChunks)
            {
                _preRoll.Dequeue();
            }
        }

        private void RaiseSpeechEnded()
        {
            var endEv = SpeechEnded;
            if (endEv != null)
            {
                try { endEv(); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            lock (_stateLock)
            {
                _utteranceBuf.Dispose();
            }
        }
    }

    /// <summary>
    /// Synthesizes soft, short (50-110 ms) 24 kHz mono PCM16 sine-envelope UI sound cues
    /// with zero external WAV assets and plays them non-blocking via PcmVoicePlayer.
    /// Always a safe no-op when disabled or when no audio output device is available.
    /// </summary>
    public sealed class SoundCues : IDisposable
    {
        private const int SampleRate = PcmVoicePlayer.SampleRate;

        private static readonly byte[] ListenStartPcm = BuildTwoTone(523.25, 40, 659.25, 45, 0.14);
        private static readonly byte[] ListenStopPcm = BuildTwoTone(587.33, 35, 440.00, 40, 0.13);
        private static readonly byte[] StepPcm = BuildSingleTone(739.99, 50, 0.11);
        private static readonly byte[] DonePcm = BuildTwoTone(523.25, 45, 783.99, 65, 0.14);
        private static readonly byte[] ErrorPcm = BuildTwoTone(329.63, 45, 261.63, 50, 0.14);

        private readonly object _lock = new object();
        private PcmVoicePlayer _player;
        private volatile bool _disposed;

        public volatile bool Enabled = true;

        public SoundCues(bool enabled = true)
        {
            Enabled = enabled;
        }

        public void PlayListenStart() { PlayAsync(ListenStartPcm); }
        public void PlayListenStop() { PlayAsync(ListenStopPcm); }
        public void PlayStep() { PlayAsync(StepPcm); }
        public void PlayDone() { PlayAsync(DonePcm); }
        public void PlayError() { PlayAsync(ErrorPcm); }

        private void PlayAsync(byte[] pcm)
        {
            if (!Enabled || _disposed || pcm == null || pcm.Length < 2) return;
            try
            {
                ThreadPool.QueueUserWorkItem(delegate(object state)
                {
                    if (!Enabled || _disposed) return;
                    try
                    {
                        PcmVoicePlayer player;
                        lock (_lock)
                        {
                            if (_disposed || !Enabled) return;
                            if (_player == null) _player = new PcmVoicePlayer();
                            player = _player;
                        }
                        player.Enqueue((byte[])state);
                    }
                    catch { }
                }, pcm);
            }
            catch { }
        }

        private static byte[] BuildSingleTone(double freqHz, int durationMs, double gain)
        {
            int count = Math.Max(1, SampleRate * durationMs / 1000);
            byte[] pcm = new byte[count * 2];
            WriteToneSegment(pcm, 0, count, freqHz, gain);
            return pcm;
        }

        private static byte[] BuildTwoTone(double freq1Hz, int ms1, double freq2Hz, int ms2, double gain)
        {
            int c1 = Math.Max(1, SampleRate * ms1 / 1000);
            int c2 = Math.Max(1, SampleRate * ms2 / 1000);
            byte[] pcm = new byte[(c1 + c2) * 2];
            WriteToneSegment(pcm, 0, c1, freq1Hz, gain);
            WriteToneSegment(pcm, c1, c2, freq2Hz, gain * 0.92);
            return pcm;
        }

        private static void WriteToneSegment(byte[] pcm, int startSample, int count, double freqHz, double gain)
        {
            int attack = Math.Max(1, Math.Min(count / 4, SampleRate * 5 / 1000));
            double twoPi = 2.0 * Math.PI;
            for (int i = 0; i < count; i++)
            {
                double t = (double)i / SampleRate;
                double env;
                if (i < attack)
                {
                    env = 0.5 * (1.0 - Math.Cos(Math.PI * i / attack));
                }
                else
                {
                    double rem = (double)(i - attack) / Math.Max(1, count - attack);
                    env = 0.5 * (1.0 + Math.Cos(Math.PI * rem));
                    env *= Math.Exp(-1.6 * rem);
                }

                // Pure sine with faint 2nd harmonic for a warm, glass-drop tone
                double wave = Math.Sin(twoPi * freqHz * t) + 0.10 * Math.Sin(twoPi * (freqHz * 2.0) * t);
                double sample = wave * env * gain * 32767.0;
                if (sample > 32767.0) sample = 32767.0;
                else if (sample < -32768.0) sample = -32768.0;

                short s = (short)Math.Round(sample);
                int idx = (startSample + i) * 2;
                pcm[idx] = (byte)(s & 0xFF);
                pcm[idx + 1] = (byte)((s >> 8) & 0xFF);
            }
        }

        public void Dispose()
        {
            _disposed = true;
            PcmVoicePlayer toDispose = null;
            lock (_lock)
            {
                toDispose = _player;
                _player = null;
            }
            if (toDispose != null)
            {
                try { toDispose.Dispose(); } catch { }
            }
        }
    }
}
