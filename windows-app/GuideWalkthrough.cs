using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

namespace FreefallWindows
{
    public sealed class GuideStep
    {
        public string SayText = "";
        public readonly List<ScreenMark> Marks = new List<ScreenMark>();
        public Point? FocusPoint;

        public GuideStep CloneSnapshot()
        {
            var copy = new GuideStep
            {
                SayText = SayText ?? "",
                FocusPoint = FocusPoint
            };
            for (int i = 0; i < Marks.Count; i++) copy.Marks.Add(Marks[i]);
            return copy;
        }

        /// <summary>
        /// Computes global screen bounding rectangles for all visual highlights/marks in this step
        /// so floating walkthrough cards can avoid covering what is being explained.
        /// </summary>
        public List<Rectangle> GetHighlightBounds()
        {
            var rects = new List<Rectangle>();
            for (int i = 0; i < Marks.Count; i++)
            {
                ScreenMark m = Marks[i];
                if (m == null) continue;
                Rectangle r = ComputeMarkBounds(m);
                if (!r.IsEmpty && r.Width > 0 && r.Height > 0)
                {
                    rects.Add(r);
                }
            }
            if (FocusPoint.HasValue)
            {
                Point fp = FocusPoint.Value;
                rects.Add(new Rectangle(fp.X - 40, fp.Y - 40, 80, 80));
            }
            return rects;
        }

        private static Rectangle ComputeMarkBounds(ScreenMark m)
        {
            switch (m.Kind)
            {
                case MarkKind.Highlight:
                case MarkKind.Inspect:
                    if (m.Rect.Width > 0 && m.Rect.Height > 0)
                    {
                        return Rectangle.Inflate(m.Rect, 14, 14);
                    }
                    return Rectangle.Empty;

                case MarkKind.Text:
                    if (m.Rect.Width > 0 && m.Rect.Height > 0)
                    {
                        return Rectangle.Inflate(m.Rect, 12, 12);
                    }
                    return new Rectangle(m.P1.X - 80, m.P1.Y - 24, 160, 48);

                case MarkKind.Circle:
                {
                    int rad = Math.Max(16, m.Radius) + 14;
                    return new Rectangle(m.P1.X - rad, m.P1.Y - rad, rad * 2, rad * 2);
                }

                case MarkKind.Arrow:
                {
                    int x0 = Math.Min(m.P1.X, m.P2.X) - 18;
                    int y0 = Math.Min(m.P1.Y, m.P2.Y) - 18;
                    int x1 = Math.Max(m.P1.X, m.P2.X) + 18;
                    int y1 = Math.Max(m.P1.Y, m.P2.Y) + 18;
                    return new Rectangle(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
                }

                case MarkKind.Point:
                case MarkKind.DryRun:
                    return new Rectangle(m.P1.X - 32, m.P1.Y - 32, 64, 64);

                case MarkKind.FreehandPen:
                case MarkKind.FreehandHighlighter:
                {
                    if (m.Points == null || m.Points.Count == 0) return Rectangle.Empty;
                    int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
                    for (int j = 0; j < m.Points.Count; j++)
                    {
                        Point pt = m.Points[j];
                        if (pt.X < minX) minX = pt.X;
                        if (pt.Y < minY) minY = pt.Y;
                        if (pt.X > maxX) maxX = pt.X;
                        if (pt.Y > maxY) maxY = pt.Y;
                    }
                    int pad = Math.Max(16, (int)Math.Ceiling(m.StrokeWidth));
                    return new Rectangle(minX - pad, minY - pad, Math.Max(1, maxX - minX + pad * 2), Math.Max(1, maxY - minY + pad * 2));
                }
            }
            return Rectangle.Empty;
        }
    }

    public sealed class GuideViewSnapshot
    {
        public int Index;
        public int Total;
        public GuideStep Step;
        public string AllStepsText;

        public string StepBadgeText
        {
            get { return Total > 1 ? ((Index + 1).ToString() + "/" + Total.ToString()) : ""; }
        }
    }

    /// <summary>
    /// Buffers streaming Guide mode explanations into clean, focused interactive steps.
    /// Step 1 paints and speaks immediately as it arrives; subsequent steps queue silently
    /// until the user clicks "Next Step", and acknowledging the last step ("Got it")
    /// clears all AI highlights and hides the walkthrough cleanly.
    /// </summary>
    public sealed class GuideWalkthrough
    {
        private readonly object _lock = new object();
        private readonly List<GuideStep> _steps = new List<GuideStep>();
        private int _currentIndex = -1;
        private bool _expectNewStepOnNextMark = false;
        private bool _awaitingClarification = false;
        private bool _clarificationInserted = false;
        private int _clarificationInsertIndex = -1;

        public event Action Dismissed;

        public bool IsActive
        {
            get { lock (_lock) return _currentIndex >= 0 && _currentIndex < _steps.Count; }
        }

        public bool IsAwaitingClarification
        {
            get { lock (_lock) return _awaitingClarification; }
        }

        public int StepCount
        {
            get { lock (_lock) return _steps.Count; }
        }

        public int CurrentIndex
        {
            get { lock (_lock) return _currentIndex; }
        }

        public void BeginNewTurn()
        {
            lock (_lock)
            {
                _steps.Clear();
                _currentIndex = -1;
                _expectNewStepOnNextMark = false;
                _awaitingClarification = false;
                _clarificationInserted = false;
                _clarificationInsertIndex = -1;
            }
        }

        /// <summary>
        /// Arms non-destructive clarification insertion right after the currently viewed step.
        /// The first clarification step becomes active immediately (clearing old overlay marks),
        /// while subsequent clarification steps queue cleanly right behind it without interrupting speech
        /// or piling highlights onto the previous step.
        /// </summary>
        public void ArmClarificationInsert()
        {
            lock (_lock)
            {
                _awaitingClarification = true;
                _clarificationInserted = false;
                _expectNewStepOnNextMark = false;
                if (_currentIndex >= 0 && _currentIndex < _steps.Count)
                {
                    _clarificationInsertIndex = _currentIndex + 1;
                }
                else
                {
                    _clarificationInsertIndex = _steps.Count;
                }
            }
        }

        public void DisarmClarificationInsert()
        {
            lock (_lock)
            {
                _awaitingClarification = false;
                _clarificationInserted = false;
                _clarificationInsertIndex = -1;
                _expectNewStepOnNextMark = false;
            }
        }

        public void Dismiss()
        {
            bool wasActive;
            lock (_lock)
            {
                wasActive = _currentIndex >= 0 && _currentIndex < _steps.Count;
                _steps.Clear();
                _currentIndex = -1;
                _expectNewStepOnNextMark = false;
                _awaitingClarification = false;
                _clarificationInserted = false;
                _clarificationInsertIndex = -1;
            }
            if (wasActive)
            {
                var ev = Dismissed;
                if (ev != null) ev();
            }
        }

        /// <summary>
        /// Single-Esc helper: dismisses the active walkthrough if any and returns true if one was dismissed.
        /// </summary>
        public bool TryDismissIfActive()
        {
            bool wasActive;
            lock (_lock)
            {
                wasActive = _currentIndex >= 0 && _currentIndex < _steps.Count;
                if (!wasActive) return false;
                _steps.Clear();
                _currentIndex = -1;
                _expectNewStepOnNextMark = false;
                _awaitingClarification = false;
                _clarificationInserted = false;
                _clarificationInsertIndex = -1;
            }
            var ev = Dismissed;
            if (ev != null) ev();
            return true;
        }

        /// <summary>
        /// Records an incoming Guide `say` line.
        /// Returns a snapshot to display/update:
        /// - speakNow = true when this text belongs to the currently visible step (e.g. Step 1 or first clarification step).
        /// - speakNow = false when this text queued a later step (only the step counter/button updates).
        /// </summary>
        public GuideViewSnapshot AddSay(string text, out bool speakNow)
        {
            speakNow = false;
            string clean = (text ?? "").Trim();
            if (string.IsNullOrEmpty(clean)) return null;

            lock (_lock)
            {
                if (_awaitingClarification)
                {
                    if (!_clarificationInserted)
                    {
                        int insertAt = Math.Max(0, Math.Min(_steps.Count, _clarificationInsertIndex));
                        _steps.Insert(insertAt, new GuideStep { SayText = clean });
                        _clarificationInsertIndex = insertAt;
                        _clarificationInserted = true;
                        _currentIndex = insertAt;
                        _expectNewStepOnNextMark = false;
                        speakNow = true;
                        return BuildSnapshotLocked();
                    }

                    int curClarIdx = Math.Max(0, Math.Min(_steps.Count - 1, _clarificationInsertIndex));
                    var curClar = _steps[curClarIdx];
                    if (string.IsNullOrEmpty(curClar.SayText))
                    {
                        // Visual mark arrived first for this clarification step -> attach its text.
                        curClar.SayText = clean;
                        _expectNewStepOnNextMark = false;
                        speakNow = (_currentIndex == curClarIdx);
                        return BuildSnapshotLocked();
                    }

                    // Queue subsequent clarification step immediately after the latest inserted clarification step
                    // without switching away from the step the user is currently reading/hearing.
                    int nextAt = Math.Max(0, Math.Min(_steps.Count, curClarIdx + 1));
                    _steps.Insert(nextAt, new GuideStep { SayText = clean });
                    _clarificationInsertIndex = nextAt;
                    _expectNewStepOnNextMark = false;
                    speakNow = false;
                    return BuildSnapshotLocked();
                }

                if (_steps.Count == 0)
                {
                    _steps.Add(new GuideStep { SayText = clean });
                    _currentIndex = 0;
                    _expectNewStepOnNextMark = false;
                    speakNow = true;
                    return BuildSnapshotLocked();
                }

                var last = _steps[_steps.Count - 1];
                if (string.IsNullOrEmpty(last.SayText))
                {
                    // Model emitted visual marks right before the matching `say` for this step.
                    last.SayText = clean;
                    _expectNewStepOnNextMark = false;
                    if (_currentIndex < 0) _currentIndex = _steps.Count - 1;
                    speakNow = (_currentIndex == _steps.Count - 1);
                    return BuildSnapshotLocked();
                }

                // Previous step already has its explanation -> start a new queued step.
                _steps.Add(new GuideStep { SayText = clean });
                _expectNewStepOnNextMark = false;
                if (_currentIndex < 0)
                {
                    _currentIndex = _steps.Count - 1;
                    speakNow = true;
                }
                else
                {
                    // User is still reading an earlier step: keep it visible and update count ("Step 1 of N").
                    speakNow = false;
                }
                return BuildSnapshotLocked();
            }
        }

        /// <summary>
        /// Records an incoming Guide visual mark (`highlight`, `circle`, `arrow`, `point`).
        /// Sets paintLiveNow = true only when the mark belongs to the currently shown step.
        /// </summary>
        public bool AddMark(ScreenMark mark, Point? focusPoint, out bool paintLiveNow)
        {
            bool ignoredReplace;
            return AddMark(mark, focusPoint, out paintLiveNow, out ignoredReplace);
        }

        /// <summary>
        /// Records an incoming Guide visual mark (`highlight`, `circle`, `arrow`, `point`).
        /// Sets replaceExistingMarks = true when this mark begins a newly active step (e.g. a clarification step)
        /// so stale highlights from the prior step are replaced rather than piled underneath.
        /// </summary>
        public bool AddMark(ScreenMark mark, Point? focusPoint, out bool paintLiveNow, out bool replaceExistingMarks)
        {
            paintLiveNow = false;
            replaceExistingMarks = false;
            if (mark == null) return false;
            mark.FromUser = false;

            lock (_lock)
            {
                if (_awaitingClarification)
                {
                    if (!_clarificationInserted)
                    {
                        int insertAt = Math.Max(0, Math.Min(_steps.Count, _clarificationInsertIndex));
                        _steps.Insert(insertAt, new GuideStep());
                        _clarificationInsertIndex = insertAt;
                        _clarificationInserted = true;
                        _currentIndex = insertAt;
                        _expectNewStepOnNextMark = false;
                        replaceExistingMarks = true;
                    }
                    else if (_expectNewStepOnNextMark)
                    {
                        int nextAt = Math.Max(0, Math.Min(_steps.Count, _clarificationInsertIndex + 1));
                        _steps.Insert(nextAt, new GuideStep());
                        _clarificationInsertIndex = nextAt;
                        _expectNewStepOnNextMark = false;
                    }

                    int cIdx = Math.Max(0, Math.Min(_steps.Count - 1, _clarificationInsertIndex));
                    var cTarget = _steps[cIdx];
                    cTarget.Marks.Add(mark);
                    if (focusPoint.HasValue && !cTarget.FocusPoint.HasValue)
                    {
                        cTarget.FocusPoint = focusPoint;
                    }
                    paintLiveNow = (_currentIndex == cIdx);
                    if (paintLiveNow && cTarget.Marks.Count == 1)
                    {
                        replaceExistingMarks = true;
                    }
                    return true;
                }

                if (_steps.Count == 0 || _expectNewStepOnNextMark)
                {
                    _steps.Add(new GuideStep());
                    _expectNewStepOnNextMark = false;
                    if (_currentIndex < 0) _currentIndex = _steps.Count - 1;
                }
                var target = _steps[_steps.Count - 1];
                target.Marks.Add(mark);
                if (focusPoint.HasValue && !target.FocusPoint.HasValue)
                {
                    target.FocusPoint = focusPoint;
                }
                paintLiveNow = (_currentIndex == _steps.Count - 1);
                return true;
            }
        }

        /// <summary>
        /// Handles an incoming `clear` command during Guide mode.
        /// Clears immediately only before any step exists; mid-turn `clear` acts as a step boundary
        /// without erasing the step the user is currently reading.
        /// </summary>
        public bool HandleClear()
        {
            lock (_lock)
            {
                if (_steps.Count == 0)
                {
                    return true; // safe to clear stale AI ink before Step 1 starts
                }
                var last = _steps[_steps.Count - 1];
                if (!string.IsNullOrEmpty(last.SayText) || last.Marks.Count > 0)
                {
                    _expectNewStepOnNextMark = true;
                }
                return false;
            }
        }

        public GuideViewSnapshot NextStep()
        {
            lock (_lock)
            {
                if (_currentIndex >= 0 && _currentIndex + 1 < _steps.Count)
                {
                    _currentIndex++;
                    return BuildSnapshotLocked();
                }
                return null;
            }
        }

        public GuideViewSnapshot PrevStep()
        {
            lock (_lock)
            {
                if (_currentIndex > 0 && _currentIndex < _steps.Count)
                {
                    _currentIndex--;
                    return BuildSnapshotLocked();
                }
                return null;
            }
        }

        public GuideViewSnapshot JumpToStep(int index)
        {
            lock (_lock)
            {
                if (_steps.Count == 0 || index < 0 || index >= _steps.Count) return null;
                _currentIndex = index;
                return BuildSnapshotLocked();
            }
        }

        public GuideViewSnapshot CurrentSnapshot()
        {
            lock (_lock)
            {
                return BuildSnapshotLocked();
            }
        }

        private GuideViewSnapshot BuildSnapshotLocked()
        {
            if (_currentIndex < 0 || _currentIndex >= _steps.Count) return null;
            var sb = new StringBuilder();
            for (int i = 0; i < _steps.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(_steps[i].SayText)) continue;
                if (sb.Length > 0) sb.AppendLine().AppendLine();
                if (_steps.Count > 1) sb.Append((i + 1).ToString()).Append(". ");
                sb.Append(_steps[i].SayText);
            }
            return new GuideViewSnapshot
            {
                Index = _currentIndex,
                Total = _steps.Count,
                Step = _steps[_currentIndex].CloneSnapshot(),
                AllStepsText = sb.ToString()
            };
        }

        /// <summary>
        /// Computes a smart non-overlapping screen location for a floating guide card on `workArea`.
        /// Inflates every avoid rect by 28px and prefers quiet corners (bottom-right, then top-right)
        /// away from highlighted code and the parked Drop cursor so the card never obscures what is explained.
        /// </summary>
        public static Point ComputeSmartCardLocation(Rectangle workArea, Size cardSize, Point? anchorTopLeft, List<Rectangle> avoidRects)
        {
            int margin = 14;
            int cornerPad = 20;
            int avoidInflate = 28;
            int gap = 28;
            int w = Math.Max(1, cardSize.Width);
            int h = Math.Max(1, cardSize.Height);

            int defX = anchorTopLeft.HasValue ? anchorTopLeft.Value.X : (workArea.Right - w - cornerPad);
            int defY = anchorTopLeft.HasValue ? (anchorTopLeft.Value.Y - h - 12) : (workArea.Bottom - h - cornerPad);
            Point defaultPt = ClampCardPoint(defX, defY, w, h, workArea, margin);

            if (avoidRects == null || avoidRects.Count == 0)
            {
                return defaultPt;
            }

            // Filter & generously inflate avoid rects (+28px) that intersect this monitor's work area
            var padded = new List<Rectangle>();
            Rectangle union = Rectangle.Empty;
            for (int i = 0; i < avoidRects.Count; i++)
            {
                Rectangle r = Rectangle.Inflate(avoidRects[i], avoidInflate, avoidInflate);
                if (!r.IntersectsWith(workArea)) continue;
                padded.Add(r);
                union = union.IsEmpty ? r : Rectangle.Union(union, r);
            }

            if (padded.Count == 0)
            {
                return defaultPt;
            }

            if (ComputeTotalOverlapArea(new Rectangle(defaultPt.X, defaultPt.Y, w, h), padded) == 0)
            {
                return defaultPt;
            }

            int uCenterX = union.Left + union.Width / 2;
            int uCenterY = union.Top + union.Height / 2;

            // Ordered by visual quietness: bottom-right -> top-right -> bottom-left -> top-left -> adjacent edges -> centers
            var candidates = new List<Point>
            {
                ClampCardPoint(workArea.Right - w - cornerPad, workArea.Bottom - h - cornerPad, w, h, workArea, margin),
                ClampCardPoint(workArea.Right - w - cornerPad, workArea.Top + cornerPad, w, h, workArea, margin),
                ClampCardPoint(workArea.Left + cornerPad, workArea.Bottom - h - cornerPad, w, h, workArea, margin),
                ClampCardPoint(workArea.Left + cornerPad, workArea.Top + cornerPad, w, h, workArea, margin),
                ClampCardPoint(union.Right + gap, uCenterY - h / 2, w, h, workArea, margin),
                ClampCardPoint(uCenterX - w / 2, union.Bottom + gap, w, h, workArea, margin),
                ClampCardPoint(uCenterX - w / 2, union.Top - h - gap, w, h, workArea, margin),
                ClampCardPoint(union.Left - w - gap, uCenterY - h / 2, w, h, workArea, margin),
                ClampCardPoint(workArea.Left + (workArea.Width - w) / 2, workArea.Bottom - h - cornerPad, w, h, workArea, margin),
                ClampCardPoint(workArea.Left + (workArea.Width - w) / 2, workArea.Top + cornerPad, w, h, workArea, margin)
            };

            Point best = defaultPt;
            long bestOverlap = ComputeTotalOverlapArea(new Rectangle(defaultPt.X, defaultPt.Y, w, h), padded);

            for (int i = 0; i < candidates.Count; i++)
            {
                Point c = candidates[i];
                long overlap = ComputeTotalOverlapArea(new Rectangle(c.X, c.Y, w, h), padded);
                if (overlap == 0)
                {
                    return c;
                }
                if (overlap < bestOverlap)
                {
                    best = c;
                    bestOverlap = overlap;
                }
            }

            return best;
        }

        private static Point ClampCardPoint(int x, int y, int w, int h, Rectangle workArea, int margin)
        {
            int maxX = Math.Max(workArea.Left + margin, workArea.Right - w - margin);
            int maxY = Math.Max(workArea.Top + margin, workArea.Bottom - h - margin);
            int cx = Math.Max(workArea.Left + margin, Math.Min(maxX, x));
            int cy = Math.Max(workArea.Top + margin, Math.Min(maxY, y));
            return new Point(cx, cy);
        }

        private static long ComputeTotalOverlapArea(Rectangle card, List<Rectangle> avoidRects)
        {
            long area = 0;
            for (int i = 0; i < avoidRects.Count; i++)
            {
                Rectangle inter = Rectangle.Intersect(card, avoidRects[i]);
                if (!inter.IsEmpty && inter.Width > 0 && inter.Height > 0)
                {
                    area += (long)inter.Width * inter.Height;
                }
            }
            return area;
        }

        public static bool SelfTest()
        {
            var g = new GuideWalkthrough();
            g.BeginNewTurn();
            if (!g.HandleClear()) return false;

            bool speak1;
            var s1 = g.AddSay("Step one explains the header.", out speak1);
            if (!speak1 || s1 == null || s1.Index != 0 || s1.Total != 1 || s1.StepBadgeText != "") return false;

            bool paint1;
            g.AddMark(new ScreenMark { Kind = MarkKind.Highlight, Rect = new Rectangle(10, 10, 100, 20) }, new Point(60, 20), out paint1);
            if (!paint1) return false;

            bool speak2;
            var s2q = g.AddSay("Step two explains the body.", out speak2);
            if (speak2 || s2q == null || s2q.Index != 0 || s2q.Total != 2 || s2q.StepBadgeText != "1/2") return false;

            bool paint2;
            g.AddMark(new ScreenMark { Kind = MarkKind.Highlight, Rect = new Rectangle(10, 40, 100, 20) }, new Point(60, 50), out paint2);
            if (paint2) return false;

            // Mid-turn clear should NOT wipe currently displayed Step 1
            if (g.HandleClear()) return false;

            var adv = g.NextStep();
            if (adv == null || adv.Index != 1 || adv.Total != 2 || adv.Step.Marks.Count != 1 || adv.StepBadgeText != "2/2") return false;
            if (adv.Step.Marks[0].Rect.Y != 40) return false;

            var back = g.PrevStep();
            if (back == null || back.Index != 0 || back.Step.Marks[0].Rect.Y != 10) return false;

            g.NextStep();
            if (g.NextStep() != null) return false; // Past end signals acknowledge/dismiss

            if (!g.TryDismissIfActive()) return false;
            if (g.TryDismissIfActive()) return false;

            // Verify highlight & circle Drop parking stays strictly OUTSIDE the target mark
            Rectangle work = new Rectangle(0, 0, 1920, 1040);
            Rectangle codeLine = new Rectangle(240, 320, 720, 36);
            Point focusLeft = InputExecutor.ComputeHighlightFocusPoint(codeLine, work, 1.0);
            Rectangle dropFootLeft = new Rectangle(focusLeft.X, focusLeft.Y, 22, 22);
            if (codeLine.Contains(focusLeft) || dropFootLeft.IntersectsWith(codeLine) || focusLeft.X >= codeLine.Left) return false;

            Rectangle flushLeft = new Rectangle(12, 320, 620, 36);
            Point focusRight = InputExecutor.ComputeHighlightFocusPoint(flushLeft, work, 1.0);
            Rectangle dropFootRight = new Rectangle(focusRight.X, focusRight.Y, 22, 22);
            if (flushLeft.Contains(focusRight) || dropFootRight.IntersectsWith(flushLeft) || focusRight.X <= flushLeft.Right) return false;

            Rectangle fullWidth = new Rectangle(12, 320, 1896, 36);
            Point focusAbove = InputExecutor.ComputeHighlightFocusPoint(fullWidth, work, 1.0);
            Rectangle dropFootAbove = new Rectangle(focusAbove.X, focusAbove.Y, 22, 22);
            if (fullWidth.Contains(focusAbove) || dropFootAbove.IntersectsWith(fullWidth) || focusAbove.Y >= fullWidth.Top) return false;

            Rectangle fullWidthTop = new Rectangle(12, 12, 1896, 36);
            Point focusBelow = InputExecutor.ComputeHighlightFocusPoint(fullWidthTop, work, 1.0);
            Rectangle dropFootBelow = new Rectangle(focusBelow.X, focusBelow.Y, 22, 22);
            if (fullWidthTop.Contains(focusBelow) || dropFootBelow.IntersectsWith(fullWidthTop) || focusBelow.Y <= fullWidthTop.Bottom) return false;

            Point circleCenter = new Point(500, 400);
            int circleRad = 32;
            Point circleFocus = InputExecutor.ComputeCircleFocusPoint(circleCenter, circleRad, work, 1.0);
            if (circleFocus.X + 22 > circleCenter.X - circleRad) return false;

            // Verify GuideStep.GetHighlightBounds always includes FocusPoint +/- 40px alongside marks
            var stepWithFocus = new GuideStep { SayText = "Explains loop", FocusPoint = focusLeft };
            stepWithFocus.Marks.Add(new ScreenMark { Kind = MarkKind.Highlight, Rect = codeLine });
            var stepBounds = stepWithFocus.GetHighlightBounds();
            if (stepBounds.Count != 2) return false;

            // Verify smart non-overlapping card placement stays >= 20px away from highlight rects & focus point
            Size card = new Size(466, 250);
            Rectangle topRightHighlight = new Rectangle(1400, 20, 480, 260);
            Point smartPt1 = ComputeSmartCardLocation(work, card, null, new List<Rectangle> { topRightHighlight });
            Rectangle placed1 = new Rectangle(smartPt1.X, smartPt1.Y, card.Width, card.Height);
            if (placed1.IntersectsWith(Rectangle.Inflate(topRightHighlight, 20, 20))) return false;

            Rectangle botRightHighlight = new Rectangle(1400, 740, 480, 260);
            Point smartPt2 = ComputeSmartCardLocation(work, card, null, new List<Rectangle> { botRightHighlight });
            Rectangle placed2 = new Rectangle(smartPt2.X, smartPt2.Y, card.Width, card.Height);
            if (placed2.IntersectsWith(Rectangle.Inflate(botRightHighlight, 20, 20))) return false;

            // Anchor sitting on top of highlighted code must relocate >= 20px away from code and focus point
            Point smartPt3 = ComputeSmartCardLocation(work, card, new Point(260, 420), stepBounds);
            Rectangle placed3 = new Rectangle(smartPt3.X, smartPt3.Y, card.Width, card.Height);
            if (placed3.IntersectsWith(Rectangle.Inflate(codeLine, 20, 20))) return false;
            if (placed3.IntersectsWith(new Rectangle(focusLeft.X - 20, focusLeft.Y - 20, 40, 40))) return false;

            // Verify Drop pill & Tag pill flip completely away from tall highlighted code blocks
            Rectangle tallCode = new Rectangle(240, 240, 720, 220);
            Rectangle dropAnchor = new Rectangle(212, 336, 28, 28);
            Point pillPt = MonitorOverlayWindow.ComputeNonOverlappingPillLocation(
                dropAnchor,
                new Size(120, 26),
                9,
                8,
                1920,
                1080,
                new List<Rectangle> { tallCode },
                true);
            if (new Rectangle(pillPt.X, pillPt.Y, 120, 26).IntersectsWith(tallCode)) return false;

            // Verify calmly parked Done Drop hides status pill when active Highlight is present
            var calmBuddy = new BuddyAnimator();
            calmBuddy.SetState(BuddyState.Done, "Done");
            calmBuddy.ClearBubble();
            if (MonitorOverlayWindow.ShouldShowDropPill(calmBuddy, true)) return false;
            calmBuddy.SetState(BuddyState.Working, "Working");
            if (!MonitorOverlayWindow.ShouldShowDropPill(calmBuddy, true)) return false;

            return !g.IsActive && g.StepCount == 0;
        }
    }
}
