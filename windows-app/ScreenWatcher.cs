using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace FreefallWindows
{
    public enum WatchMode
    {
        UntilSettled,
        UntilChanged
    }

    /// <summary>
    /// Lightweight background screen region monitor for Watch &amp; Notify.
    /// Polls every 1500 ms with a tiny 24x24 grayscale signature (&lt; 0.1% CPU, zero LLM calls)
    /// and notifies when a render/build settles or when a region changes.
    /// </summary>
    public sealed class ScreenWatcher : IDisposable
    {
        public const int SampleSize = 24;
        public const int DefaultPollIntervalMs = 1500;
        public const double DefaultSettleSeconds = 4.5;
        public const double DefaultAlreadyQuietSeconds = 8.0;
        public const double ChangeTriggerThreshold = 0.025;
        public const double ActivityDiffThreshold = 0.015;
        private const int PixelDiffDeltaThreshold = 14;

        public sealed class WatchEvalResult
        {
            public bool Triggered;
            public double DiffRatio;
            public string Reason = "";
            public string Status = "";
        }

        /// <summary>
        /// Deterministic state machine used both by the live background watcher and SelfTest.
        /// </summary>
        public sealed class WatchStateMachine
        {
            private readonly WatchMode _mode;
            private readonly string _label;
            private readonly double _settleSeconds;
            private readonly double _alreadyQuietSeconds;
            private byte[] _baselineSig;
            private byte[] _prevSig;
            private bool _sawActivity;
            private double _lastChangeElapsedSec;
            private bool _triggered;

            public bool SawActivity { get { return _sawActivity; } }
            public bool Triggered { get { return _triggered; } }

            public WatchStateMachine(
                WatchMode mode,
                string label,
                double settleSeconds = DefaultSettleSeconds,
                double alreadyQuietSeconds = DefaultAlreadyQuietSeconds)
            {
                _mode = mode;
                _label = string.IsNullOrWhiteSpace(label) ? "screen region" : label.Trim();
                _settleSeconds = Math.Max(1.0, settleSeconds);
                _alreadyQuietSeconds = Math.Max(_settleSeconds, alreadyQuietSeconds);
            }

            public WatchEvalResult Step(byte[] signature, double elapsedSec)
            {
                var res = new WatchEvalResult();
                if (_triggered || signature == null || signature.Length == 0)
                {
                    return res;
                }

                if (_prevSig == null)
                {
                    _baselineSig = signature;
                    _prevSig = signature;
                    _lastChangeElapsedSec = elapsedSec;
                    res.DiffRatio = 0.0;
                    res.Status = string.Format(
                        CultureInfo.InvariantCulture,
                        "Watching {0} ({1})...",
                        _label,
                        _mode == WatchMode.UntilChanged ? "waiting for change" : "waiting to settle");
                    return res;
                }

                double stepDiff = ComputeDiffRatio(_prevSig, signature);
                double baseDiff = ComputeDiffRatio(_baselineSig, signature);
                _prevSig = signature;

                if (_mode == WatchMode.UntilChanged)
                {
                    double effDiff = Math.Max(stepDiff, baseDiff);
                    res.DiffRatio = effDiff;
                    if (effDiff >= ChangeTriggerThreshold)
                    {
                        _triggered = true;
                        res.Triggered = true;
                        res.Reason = string.Format(
                            CultureInfo.InvariantCulture,
                            "Region changed ({0:0.0}% pixels changed)",
                            effDiff * 100.0);
                        res.Status = _label + " changed!";
                    }
                    else
                    {
                        res.Status = string.Format(
                            CultureInfo.InvariantCulture,
                            "Watching {0} ({1:0}s)...",
                            _label,
                            Math.Max(0.0, elapsedSec));
                    }
                    return res;
                }

                // UntilSettled mode: wait for activity to stop for settleSeconds, or if already quiet
                // for alreadyQuietSeconds report ready.
                res.DiffRatio = stepDiff;
                if (stepDiff >= ActivityDiffThreshold)
                {
                    _sawActivity = true;
                    _lastChangeElapsedSec = elapsedSec;
                    res.Status = string.Format(
                        CultureInfo.InvariantCulture,
                        "Watching {0} \u00B7 active ({1:0.0}% change, {2:0}s)",
                        _label,
                        stepDiff * 100.0,
                        Math.Max(0.0, elapsedSec));
                    return res;
                }

                double quietSec = Math.Max(0.0, elapsedSec - _lastChangeElapsedSec);
                if (_sawActivity && quietSec >= _settleSeconds)
                {
                    _triggered = true;
                    res.Triggered = true;
                    res.Reason = string.Format(
                        CultureInfo.InvariantCulture,
                        "Activity finished and settled for {0:0.0}s",
                        quietSec);
                    res.Status = _label + " finished!";
                }
                else if (!_sawActivity && elapsedSec >= _alreadyQuietSeconds)
                {
                    _triggered = true;
                    res.Triggered = true;
                    res.Reason = string.Format(
                        CultureInfo.InvariantCulture,
                        "Region stayed quiet for {0:0.0}s (ready)",
                        elapsedSec);
                    res.Status = _label + " is ready!";
                }
                else if (_sawActivity)
                {
                    res.Status = string.Format(
                        CultureInfo.InvariantCulture,
                        "Watching {0} \u00B7 settling ({1:0.0}s / {2:0.0}s)",
                        _label,
                        quietSec,
                        _settleSeconds);
                }
                else
                {
                    res.Status = string.Format(
                        CultureInfo.InvariantCulture,
                        "Watching {0} ({1:0}s)...",
                        _label,
                        Math.Max(0.0, elapsedSec));
                }
                return res;
            }
        }

        private readonly object _lock = new object();
        private readonly Stopwatch _clock = new Stopwatch();
        private CancellationTokenSource _cts;
        private bool _isWatching;
        private string _watchLabel = "";
        private Rectangle _watchedRect = Rectangle.Empty;
        private WatchMode _mode = WatchMode.UntilSettled;
        private double _settleSeconds = DefaultSettleSeconds;
        private int _pollIntervalMs = DefaultPollIntervalMs;
        private bool _disposed;

        public bool IsWatching
        {
            get { lock (_lock) { return _isWatching; } }
        }

        public string WatchLabel
        {
            get { lock (_lock) { return _watchLabel; } }
        }

        public Rectangle WatchedRect
        {
            get { lock (_lock) { return _watchedRect; } }
        }

        public WatchMode Mode
        {
            get { lock (_lock) { return _mode; } }
        }

        public double SettleSeconds
        {
            get { lock (_lock) { return _settleSeconds; } }
            set { lock (_lock) { _settleSeconds = Math.Max(1.0, Math.Min(120.0, value)); } }
        }

        public int PollIntervalMs
        {
            get { lock (_lock) { return _pollIntervalMs; } }
            set { lock (_lock) { _pollIntervalMs = Math.Max(250, Math.Min(10000, value)); } }
        }

        public TimeSpan Elapsed
        {
            get
            {
                lock (_lock)
                {
                    return _isWatching ? _clock.Elapsed : TimeSpan.Zero;
                }
            }
        }

        public event Action<string, string> WatchTriggered;
        public event Action<string> WatchStatusChanged;

        public void StartWatch(Rectangle region, string label, WatchMode mode = WatchMode.UntilSettled)
        {
            double settle;
            lock (_lock) { settle = _settleSeconds; }
            StartWatch(region, label, mode, settle);
        }

        public void StartWatch(Rectangle region, string label, WatchMode mode, double settleSeconds)
        {
            if (region.Width < 4 || region.Height < 4)
            {
                throw new ArgumentException("Watched region must be at least 4x4 pixels.", "region");
            }

            CancellationTokenSource newCts;
            string cleanLabel = string.IsNullOrWhiteSpace(label) ? "screen region" : label.Trim();
            double clampedSettle = Math.Max(1.0, Math.Min(120.0, settleSeconds));
            int pollMs;

            lock (_lock)
            {
                if (_disposed) return;
                StopWatchLocked();

                _watchedRect = region;
                _watchLabel = cleanLabel;
                _mode = mode;
                _settleSeconds = clampedSettle;
                pollMs = _pollIntervalMs;
                _isWatching = true;
                _clock.Restart();
                newCts = new CancellationTokenSource();
                _cts = newCts;
            }

            EmitStatus(string.Format(CultureInfo.InvariantCulture, "Watching {0}...", cleanLabel));

            CancellationToken ct = newCts.Token;
            Task.Run(() => WatchLoopAsync(region, cleanLabel, mode, clampedSettle, pollMs, newCts, ct));
        }

        public void StopWatch()
        {
            bool wasWatching;
            lock (_lock)
            {
                wasWatching = _isWatching;
                StopWatchLocked();
            }
            if (wasWatching)
            {
                EmitStatus("Watch stopped");
            }
        }

        private void StopWatchLocked()
        {
            _isWatching = false;
            _clock.Stop();
            if (_cts != null)
            {
                try { _cts.Cancel(); } catch { }
                try { _cts.Dispose(); } catch { }
                _cts = null;
            }
        }

        private async Task WatchLoopAsync(
            Rectangle region,
            string label,
            WatchMode mode,
            double settleSeconds,
            int pollIntervalMs,
            CancellationTokenSource ownerCts,
            CancellationToken ct)
        {
            var machine = new WatchStateMachine(mode, label, settleSeconds, DefaultAlreadyQuietSeconds);
            var loopClock = Stopwatch.StartNew();

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    byte[] sig = CaptureRegionSignature(region);
                    if (sig != null)
                    {
                        WatchEvalResult eval = machine.Step(sig, loopClock.Elapsed.TotalSeconds);
                        if (!string.IsNullOrEmpty(eval.Status))
                        {
                            EmitStatus(eval.Status);
                        }
                        if (eval.Triggered)
                        {
                            lock (_lock)
                            {
                                if (_cts == ownerCts)
                                {
                                    _isWatching = false;
                                    _clock.Stop();
                                }
                            }
                            EmitTriggered(label, eval.Reason);
                            return;
                        }
                    }
                }
                catch { }

                try
                {
                    await Task.Delay(pollIntervalMs, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    return;
                }
            }
        }

        private void EmitStatus(string status)
        {
            var ev = WatchStatusChanged;
            if (ev == null) return;
            try { ev(status); } catch { }
        }

        private void EmitTriggered(string label, string reason)
        {
            var ev = WatchTriggered;
            if (ev == null) return;
            try { ev(label, reason); } catch { }
        }

        public static byte[] CaptureRegionSignature(Rectangle globalRect)
        {
            Rectangle vScreen = Win32.VirtualScreenBounds();
            Rectangle clamped = Rectangle.Intersect(globalRect, vScreen);
            if (clamped.Width < 2 || clamped.Height < 2) return null;

            using (var raw = new Bitmap(clamped.Width, clamped.Height, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(raw))
                {
                    g.CopyFromScreen(clamped.X, clamped.Y, 0, 0, clamped.Size, CopyPixelOperation.SourceCopy);
                }
                return ComputeSignature(raw);
            }
        }

        /// <summary>
        /// Computes a compact 24x24 grayscale luminance signature (576 bytes) for fast diffing.
        /// </summary>
        public static byte[] ComputeSignature(Bitmap src)
        {
            if (src == null || src.Width <= 0 || src.Height <= 0) return null;
            byte[] sig = new byte[SampleSize * SampleSize];

            using (var small = new Bitmap(SampleSize, SampleSize, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.Low;
                    g.CompositingQuality = CompositingQuality.HighSpeed;
                    g.DrawImage(src, 0, 0, SampleSize, SampleSize);
                }

                BitmapData data = small.LockBits(
                    new Rectangle(0, 0, SampleSize, SampleSize),
                    ImageLockMode.ReadOnly,
                    PixelFormat.Format24bppRgb);
                try
                {
                    int stride = Math.Abs(data.Stride);
                    byte[] row = new byte[stride];
                    int idx = 0;
                    for (int y = 0; y < SampleSize; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, stride);
                        for (int x = 0; x < SampleSize; x++)
                        {
                            int o = x * 3;
                            // BGR24 luminance
                            sig[idx++] = (byte)((row[o] * 11 + row[o + 1] * 59 + row[o + 2] * 30) / 100);
                        }
                    }
                }
                finally
                {
                    small.UnlockBits(data);
                }
            }

            return sig;
        }

        /// <summary>
        /// Returns fraction [0.0 .. 1.0] of sampled cells whose grayscale value changed noticeably.
        /// Returns 0.0 for identical bitmaps and &gt; 0.5 for inverted bitmaps.
        /// </summary>
        public static double ComputeDiffRatio(byte[] sigA, byte[] sigB)
        {
            if (sigA == null || sigB == null || sigA.Length == 0 || sigA.Length != sigB.Length)
            {
                return 1.0;
            }
            int changed = 0;
            for (int i = 0; i < sigA.Length; i++)
            {
                int delta = sigA[i] - sigB[i];
                if (delta < 0) delta = -delta;
                if (delta >= PixelDiffDeltaThreshold)
                {
                    changed++;
                }
            }
            return (double)changed / sigA.Length;
        }

        public static bool SelfTest(out string error)
        {
            error = null;
            try
            {
                // 1. Verify signature diffing on identical and inverted bitmaps (no UI).
                byte[] sigA;
                byte[] sigA2;
                byte[] sigInv;
                byte[] sigPartial;

                using (var bmpA = new Bitmap(48, 48, PixelFormat.Format24bppRgb))
                using (var bmpA2 = new Bitmap(48, 48, PixelFormat.Format24bppRgb))
                using (var bmpInv = new Bitmap(48, 48, PixelFormat.Format24bppRgb))
                using (var bmpPartial = new Bitmap(48, 48, PixelFormat.Format24bppRgb))
                {
                    for (int y = 0; y < 48; y++)
                    {
                        for (int x = 0; x < 48; x++)
                        {
                            int v = ((x + y) % 2 == 0) ? 24 : 230;
                            Color c = Color.FromArgb(v, v, v);
                            Color inv = Color.FromArgb(255 - v, 255 - v, 255 - v);
                            bmpA.SetPixel(x, y, c);
                            bmpA2.SetPixel(x, y, c);
                            bmpInv.SetPixel(x, y, inv);
                            // Modify a 12x12 corner (~6.25% area) for partial change test
                            bmpPartial.SetPixel(x, y, (x < 12 && y < 12) ? Color.White : c);
                        }
                    }

                    sigA = ComputeSignature(bmpA);
                    sigA2 = ComputeSignature(bmpA2);
                    sigInv = ComputeSignature(bmpInv);
                    sigPartial = ComputeSignature(bmpPartial);
                }

                double sameDiff = ComputeDiffRatio(sigA, sigA2);
                if (sameDiff != 0.0)
                {
                    error = "Expected 0.0 diff on identical bitmaps, got " + sameDiff.ToString(CultureInfo.InvariantCulture);
                    return false;
                }

                double invDiff = ComputeDiffRatio(sigA, sigInv);
                if (invDiff <= 0.5)
                {
                    error = "Expected > 0.5 diff on inverted bitmaps, got " + invDiff.ToString(CultureInfo.InvariantCulture);
                    return false;
                }

                // 2. Verify UntilSettled state machine (activity -> quiet for 4.5s -> trigger).
                var settleMachine = new WatchStateMachine(WatchMode.UntilSettled, "Render", 4.5, 8.0);
                if (settleMachine.Step(sigA, 0.0).Triggered) { error = "UntilSettled triggered on baseline"; return false; }
                if (settleMachine.Step(sigInv, 1.5).Triggered) { error = "UntilSettled triggered during activity"; return false; }
                if (!settleMachine.SawActivity) { error = "UntilSettled did not detect activity"; return false; }
                if (settleMachine.Step(sigInv, 4.5).Triggered) { error = "UntilSettled triggered too early (3.0s quiet)"; return false; }
                WatchEvalResult settled = settleMachine.Step(sigInv, 6.1);
                if (!settled.Triggered) { error = "UntilSettled failed to trigger after 4.6s quiet"; return false; }

                // 3. Verify UntilSettled already-quiet path (8.0s with no activity -> ready).
                var quietMachine = new WatchStateMachine(WatchMode.UntilSettled, "Build", 4.5, 8.0);
                quietMachine.Step(sigA, 0.0);
                if (quietMachine.Step(sigA2, 6.0).Triggered) { error = "Already-quiet path triggered before 8s"; return false; }
                if (!quietMachine.Step(sigA2, 8.2).Triggered) { error = "Already-quiet path failed to trigger at 8.2s"; return false; }

                // 4. Verify UntilChanged state machine (fires immediately on diff >= 0.025).
                var changeMachine = new WatchStateMachine(WatchMode.UntilChanged, "Alert");
                changeMachine.Step(sigA, 0.0);
                if (changeMachine.Step(sigA2, 1.5).Triggered) { error = "UntilChanged falsely triggered on identical frame"; return false; }
                WatchEvalResult changed = changeMachine.Step(sigPartial, 3.0);
                if (!changed.Triggered || changed.DiffRatio < ChangeTriggerThreshold)
                {
                    error = "UntilChanged failed to trigger on partial change";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                StopWatchLocked();
            }
        }
    }
}
