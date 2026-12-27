using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

public sealed partial class TrialDocumentEditor
{
    private int writingDocumentBottom = -1;
    private int? manualTailClearance;
    private Timer writingWheelTimer;
    private int writingWheelTarget, writingWheelLast;
    private double writingWheelRemainder;
    private long writingWheelInput, writingWheelFrame;
    private const int WheelIdle = 180;
    private const int FrameTimeout = 32;
    private readonly WheelTravel wheelTravel = new();
    private WritingFrameClock writingFrames;
    private bool writingFrameDeferred;
    private readonly Dictionary<int, Point> writingLabelPositions = new();
    private readonly Dictionary<int, int> paragraphCenterOffsets = new();
    internal bool WritingWheelActive => writingWheelTimer?.Enabled == true;
    internal event Action WritingMotionChanged;

    internal event Action WritingViewportScrolled;

    // DwmFlush blocks until composition advances. Never wait on the input thread.
    // A single pending message lets a late frame catch up without replaying old ticks.
    private sealed class WritingFrameClock(IntPtr window)
    {
        internal const int MessageId = 0x8000 + 0x126;
        private static int generation;
        private readonly int id = Interlocked.Increment(ref generation);
        private volatile bool stopped;
        private int pending;

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        internal void Start() => ThreadPool.QueueUserWorkItem(static clock => clock.Run(), this, preferLocal: false);
        internal void Stop() => stopped = true;

        internal bool Take(IntPtr token) => token == (IntPtr)id && Interlocked.Exchange(ref pending, 0) != 0;

        private void Run()
        {
            int immediate = 0;
            while (!stopped)
            {
                long start = Stopwatch.GetTimestamp();
                bool synced = DwmFlush() >= 0;
                // Some remote desktops acknowledge the flush without waiting.
                immediate = Stopwatch.GetElapsedTime(start).TotalMilliseconds < 0.5 ? immediate + 1 : 0;
                if (!synced || immediate >= 3) Thread.Sleep(8);
                if (!stopped && Interlocked.Exchange(ref pending, 1) == 0 &&
                    !PostMessage(window, MessageId, (IntPtr)id, IntPtr.Zero)) break;
            }
        }
    }

    internal int WritingLineHeight => Math.Max(1, (int)Math.Ceiling(Font.GetHeight(DeviceDpi) * ZoomFactor));
    internal int WritingTailHeight => ClientSize.Height * 7 / 10;
    private int WritingCaretClearance => ClientSize.Height * 2 / 5;
    internal int WritingContinueHeight => Math.Min(3 * WritingLineHeight / 2, ClientSize.Height / 9);

    // Snapshot the viewport once per batch. Paragraphs and list markers stay
    // at the same document coordinates throughout a scroll.
    internal Point WritingLabelPosition(int offset, Point? viewport)
    {
        if (viewport is not Point origin) return GetPositionFromSourceIndex(offset);
        if (!writingLabelPositions.TryGetValue(offset, out Point position))
        {
            if (writingLabelPositions.Count >= 512) writingLabelPositions.Clear();
            position = GetPositionFromSourceIndex(offset);
            position.Offset(origin);
            writingLabelPositions.Add(offset, position);
        }
        position.Offset(-origin.X, -origin.Y);
        return position;
    }

    // RichEdit lays out headings, fallback fonts and zoomed text at different
    // heights. Cache only the offset within the first line, never a screen Y.
    internal int WritingParagraphCenter(int offset, int top)
    {
        if (paragraphCenterOffsets.TryGetValue(offset, out int center)) return top + center;
        int line = offset, y = top;
        if (IsRendered && CodeBlockAt(offset) is { Language.Length: 0 } block &&
            block.Start == offset && block.BodyStart < block.BodyEnd)
        {
            // An unlabelled opening fence is just padding.
            line = block.BodyStart;
            y = GetPositionFromSourceIndex(line).Y;
        }
        if (!TryGetDocumentLineBottom(line, out int bottom) || bottom <= y)
            return y + WritingLineHeight / 2;
        center = y - top + (bottom - y + 1) / 2;
        if (paragraphCenterOffsets.Count >= 512) paragraphCenterOffsets.Clear();
        paragraphCenterOffsets.Add(offset, center);
        return top + center;
    }

    internal int WritingParagraphTailCenter(int last, Point? viewport)
    {
        // The closing fence is only padding in the rendered view.
        if (IsRendered && CodeBlockAt(last) is { IsClosed: true } block && block.BodyEnd > block.BodyStart)
            last = block.BodyEnd - 1;
        int top = WritingLabelPosition(last, viewport).Y;
        return WritingParagraphCenter(last, top);
    }

    internal int WritingScrollMaximum => WritingScrollForClearance(WritingTailHeight);

    private int WritingScrollForClearance(int clearance)
    {
        if (!IsHandleCreated || TextLength == 0 || ClientSize.Height == 0) return 0;
        if (writingDocumentBottom < 0)
        {
            if (!TryGetDocumentLineBottom(TextLength, out int bottom)) return GetViewport().Y;
            writingDocumentBottom = Math.Max(0, GetViewport().Y + bottom);
        }
        // Include the full input row even when it is a new, empty paragraph.
        return Math.Max(0, writingDocumentBottom + clearance - ClientSize.Height);
    }

    protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
    {
        if (!IsHandleCreated || formatting || changingZoom || ClientSize.Height == 0 || (width == Width && height == Height))
        {
            base.SetBoundsCore(x, y, width, height, specified);
            return;
        }

        Point before = GetViewport();
        int oldMaximum = WritingScrollMaximum;
        int distanceFromEnd = Math.Max(0, oldMaximum - before.Y);
        int oldTail = WritingTailHeight;
        bool viewingTail = before.Y > 0 && oldMaximum > 0 && distanceFromEnd <= oldTail;
        base.SetBoundsCore(x, y, width, height, specified);
        if (ClientSize.Width == 0 || ClientSize.Height == 0) return;

        // RichEdit scrolls in pixels and may keep an offset beyond the new end after reflow.
        // Settle the viewport during resize, while preserving the user's position within the tail.
        Point resized = GetViewport();
        if (viewingTail && oldTail > 0)
        {
            int distance = (int)Math.Round((double)distanceFromEnd * WritingTailHeight / oldTail);
            resized.Y = Math.Max(0, WritingScrollMaximum - distance);
            if (manualTailClearance is int gap)
                manualTailClearance = (int)Math.Round((double)gap * WritingTailHeight / oldTail);
        }
        RestoreViewport(resized);
    }

    internal void ScrollWritingViewport(int y)
    {
        Point before = GetViewport();
        BeginWritingMotion(before.Y, y);
        MoveWritingViewport(before, writingWheelTarget);
    }

    private void MoveWritingViewport(Point before, int y)
    {
        if (y == before.Y) return;
        // EM_SETSCROLLPOS can move the old pixels on screen before RichEdit
        // paints the newly exposed lines. Change the position off screen and
        // let WM_PAINT present text, selection and decorations together.
        IntPtr window = IsHandleCreated && Visible && !formatting ? Handle : IntPtr.Zero;
        Point after;
        if (window != IntPtr.Zero) SendMessage(window, SetRedraw, IntPtr.Zero, IntPtr.Zero);
        try { after = SetWritingViewport(new Point(before.X, y), before); }
        finally
        {
            if (window != IntPtr.Zero && IsHandleCreated && Handle == window)
            {
                SendMessage(window, SetRedraw, new IntPtr(1), IntPtr.Zero);
                Invalidate();
            }
        }
        writingWheelLast = after.Y;
        if (after.Y == before.Y) return;
        // A user can also choose to keep the last row closer to the bottom.
        // Forget that choice when scrolling the row completely out of view.
        int gap = after.Y + ClientSize.Height - writingDocumentBottom;
        manualTailClearance = gap >= 0 && gap < WritingCaretClearance ? gap : null;
        WritingViewportScrolled?.Invoke();
    }

    [DllImport("user32.dll")]
    private static extern int GetMessageTime();

    private void BeginWritingMotion(int from, int to, double notches = 0, bool continuing = false)
    {
        if (writingWheelTimer == null)
        {
            // Only a watchdog and a delayed return of the floating selection bar.
            writingWheelTimer = new Timer { Interval = 40 };
            writingWheelTimer.Tick += (_, _) =>
            {
                if (writingFrames == null || Stopwatch.GetElapsedTime(writingWheelFrame).TotalMilliseconds >= FrameTimeout)
                    AdvanceWritingWheel();
            };
        }
        long now = Stopwatch.GetTimestamp();
        int target = Math.Clamp(to, 0, WritingScrollMaximum);
        if (notches == 0 || target == from || writingWheelLast != from) wheelTravel.Reset();
        if (notches > 0 && target != from)
        {
            wheelTravel.Add(Milliseconds(now), target - (continuing ? writingWheelTarget : from),
                notches, unchecked(Environment.TickCount - GetMessageTime()));
        }
        writingWheelTarget = target;
        writingWheelLast = from;
        writingWheelInput = now;
        if (notches == 0 || target == from) StopWritingFrames();
        else if (writingFrames == null)
        {
            writingFrames = new WritingFrameClock(Handle);
            writingFrames.Start();
        }
        if (WritingWheelActive) return;
        // Reuse only a clean, current idle frame. A pending paint can include
        // a selection, a changed theme, or a newly formatted paragraph.
        if (motionViewport is Point cached && (cached.Y != from || GetUpdateRect(Handle, out _, false)))
            motionViewport = null;
        writingWheelTimer.Start();
        ClearPaintedCaret();
        // Remove the floating selection bar before RichEdit copies any pixels.
        WritingMotionChanged?.Invoke();
    }

    internal void StopWritingMotion()
    {
        writingWheelRemainder = 0;
        wheelTravel.Reset();
        if (!WritingWheelActive) return;
        FinishWritingMotion();
    }

    internal void FinishWritingDrag()
    {
        if (!WritingWheelActive || writingFrames != null || !IsHandleCreated || !Visible) return;
        Update();
        FinishWritingMotion(settled: true);
    }

    private void FinishWritingMotion(bool settled = false)
    {
        StopWritingFrames();
        writingWheelTimer.Stop();
        writingLabelPositions.Clear();
        // The last scroll frame already includes all the text and decorations.
        // Keep it across a pause between notches. A native repaint, editing,
        // switching tabs or changing selection will invalidate it.
        bool keepFrame = settled && motionViewport.HasValue && IsHandleCreated && Visible &&
            Focused && SelectionLength == 0 && !GetUpdateRect(Handle, out _, false);
        if (!keepFrame)
        {
            motionViewport = null;
            motionTop = 0;
            if (!hasEmoji && !HasBlockPreview) ReleaseMotionFrame();
            if (IsHandleCreated && Visible && Focused) Invalidate();
        }
        if (keepFrame && Focused) PaintEditorCaret();
        WritingMotionChanged?.Invoke();
    }

    private void StopWritingFrames()
    {
        CancelDeferredFrame();
        writingFrames?.Stop();
        writingFrames = null;
    }

    [DllImport("user32.dll")]
    private static extern uint GetQueueStatus(uint flags);

    private void DispatchWritingFrame(IntPtr token)
    {
        if (writingFrames?.Take(token) != true) return;
        if (writingFrameDeferred)
        {
            // Continuous input can keep the queue from going idle. Once a
            // new wheel packet has been handled, present it on the next tick
            // instead of waiting for the low priority watchdog timer.
            if (writingWheelInput > writingWheelFrame) AdvanceWritingWheel();
            return;
        }
        // Posted frame messages are dispatched ahead of hardware input.
        // When painting takes longer than a refresh, don't let the next
        // posted frame repeatedly overtake a queued wheel or key event.
        const uint keyboardAndMouse = 0x0007; // QS_KEY | QS_MOUSE
        if ((GetQueueStatus(keyboardAndMouse) >> 16) != 0)
        {
            writingFrameDeferred = true;
            Application.Idle += AfterWritingInput;
            return;
        }
        AdvanceWritingWheel();
    }

    private void AfterWritingInput(object sender, EventArgs e)
    {
        if (!writingFrameDeferred) return;
        AdvanceWritingWheel();
    }

    private void CancelDeferredFrame()
    {
        if (!writingFrameDeferred) return;
        writingFrameDeferred = false;
        Application.Idle -= AfterWritingInput;
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        StopCaretBlink();
        StopWritingMotion();
        ReleaseMotionFrame();
        base.OnHandleDestroyed(e);
    }

    private static double Milliseconds(long stamp) => stamp * (1000.0 / Stopwatch.Frequency);

    // Distribute each packet over time. In a steady stream one packet ramps
    // down as the next ramps up, so the sum has constant velocity. Never
    // extrapolate past the distance requested by the user.
    private sealed class WheelTravel
    {
        private readonly record struct Step(double Start, int Pixels, double Width, double Ramp, double Tap = 0);
        private readonly List<Step> steps = new(16);
        private const double MaxInterval = 320, ForgetAfter = 460;
        private const double NormalWidth = 80, NormalRamp = 48;
        private const double TapDuration = 196, FadeToTap = 230, SeparateInterval = 270;
        private const double MaxNotchDuration = 252, MinRamp = 16;
        private int direction;
        private double groupStart, groupSize, lastInput, period, burstPeriod;
        private bool lastWasSingle;
        private bool precision;

        internal void Reset()
        {
            steps.Clear();
            direction = 0;
            period = burstPeriod = 0;
            precision = lastWasSingle = false;
        }

        internal void Add(double now, int pixels, double notches, int queued = 0)
        {
            if (pixels == 0) return;
            // A paint can delay input, but GetMessageTime can tick in 15–16 ms
            // increments. Discount half a tick at that boundary, even when the
            // previous notch just settled. Never backdate a new gesture.
            if (notches >= 1 && queued is > 8 and <= 40 && direction == Math.Sign(pixels) &&
                now - lastInput < SeparateInterval)
                now -= queued - 8;
            now = Math.Max(now, lastInput);
            SettleIsolatedNotch(now);
            double gap = now - lastInput;
            bool reversed = direction != 0 && direction != Math.Sign(pixels) && steps.Count > 0;
            if (direction != Math.Sign(pixels) || gap > ForgetAfter)
            {
                Reset();
                direction = Math.Sign(pixels);
                groupStart = now;
                groupSize = 0;
            }
            else if (gap >= 55)
            {
                // Only a compact group of whole notches followed by a real
                // gap can establish a long period. A sustained stream is
                // never a burst, however far it has travelled.
                double span = lastInput - groupStart;
                bool compact = !precision && groupSize >= 3 && span <= 110 && span <= groupSize * 13;
                if (compact && now - groupStart <= ForgetAfter)
                {
                    double sample = Math.Min(now - groupStart, MaxInterval);
                    burstPeriod = burstPeriod > 0 && Math.Abs(sample - burstPeriod) < burstPeriod * 0.45
                        ? burstPeriod + 0.16 * (sample - burstPeriod) : sample;
                }
                else burstPeriod = 0;
                groupStart = now;
                groupSize = 0;
                precision = false;
            }
            lastInput = now;
            groupSize += notches;
            precision |= notches < 1;
            // Estimate ordinary cadence independently of how packets are
            // grouped. A shorter interval needn't start a new gesture.
            bool single = notches == 1 && !precision && burstPeriod == 0;
            bool first = single && (!lastWasSingle || gap >= SeparateInterval);
            bool regular = single && !first && period > 0 &&
                Math.Abs(period - gap) <= Math.Clamp(period * 0.15, 18, 36);
            double start = now;
            if (single && !first)
            {
                // A paint can delay the dispatch of one notch but not the next.
                // Pull nearby arrivals towards the established cadence, by less
                // than a frame. Do not predict any unreceived input.
                if (regular && steps.Count > 0)
                    start += 0.7 * Math.Clamp(steps[^1].Start + period - now, -10, 10);
                // Long pauses carry progressively less timing information.
                // Don't transfer a slow cadence into a new high-speed stream.
                double history = regular ? 1 :
                    Math.Clamp((SeparateInterval - period) / 85, 0, 1) * Math.Min(1, gap / 40);
                period = period == 0 ? gap : gap + 0.88 * history * (period - gap);
            }
            else period = 0;
            lastWasSingle = single;
            double width = NormalWidth, ramp = NormalRamp, tap = 0;
            if (precision) width = ramp = 36;
            else if (reversed) width = ramp = 48;
            else if (burstPeriod > 0)
            {
                // If the next group becomes a continuous stream, shed the
                // extra delay gradually. A sudden cut releases a speed spike.
                double continuous = Math.Max(0, now - groupStart - 110);
                width = Math.Max(NormalWidth, burstPeriod - 0.15 * continuous);
                ramp = Math.Min(width, 62 + 0.16 * width);
            }
            else if (notches >= 3)
            {
                // Size the first large packet by its own distance only.
                // Increasing the window with every tick stores up a surge.
                width = Math.Min(200, 64 + 12 * notches);
                ramp = 72;
            }
            else if (first) tap = 1;
            else if (period > 40)
            {
                // A third evenly spaced notch confirms a continuous slow roll.
                // Allow a short overlap even at 240 ms instead of finishing
                // early and accelerating from rest on every notch.
                double duration = regular ? 272 : MaxNotchDuration;
                double maxWidth = duration - MinRamp;
                width = Math.Clamp(period, NormalWidth, maxWidth);
                ramp = Math.Min(Math.Max(56, 190 - width), Math.Min(width, 1.2 * period));
                ramp = Math.Min(ramp, Math.Max(36, 240 - width));
                // Slightly delay early packets and shorten late ones, keeping
                // the distance of every notch and the response to a stop.
                double adjustment = Math.Clamp((period - gap) * (regular ? 0.2 : 0.45), -16, 16);
                // Leave room for the next notch when the user varies the
                // spacing. Shortening both ramps used to create a second stop.
                width = Math.Clamp(width + adjustment, Math.Min(112, period + 24), maxWidth);
                ramp = Math.Clamp(ramp + adjustment, MinRamp, duration - width);
                // Fade back to separate taps. Shorten the remaining slow
                // component too, so just a few pixels never trail far behind.
                double fade = regular ? 250 : FadeToTap;
                double pause = Math.Clamp((gap - fade) / (SeparateInterval - fade), 0, 1);
                tap = pause * pause;
                width -= tap * pause * Math.Max(0, width + ramp - TapDuration);
            }
            steps.Add(new Step(start, pixels, width, ramp, tap));
        }

        // The first tick after a burst might be an ordinary click. If no
        // second tick arrives, match the distance at the end of the grace
        // period and keep that decision even when another group starts.
        private void SettleIsolatedNotch(double now)
        {
            const double grace = 26;
            if (groupSize != 1 || steps.Count == 0 || now - groupStart <= grace) return;
            var step = steps[^1];
            if (burstPeriod == 0 || step.Start != groupStart || step.Width <= 160) return;
            double shift = grace * (1 - Math.Sqrt(NormalWidth * NormalRamp / (step.Width * step.Ramp)));
            steps[^1] = new Step(step.Start + shift, step.Pixels, NormalWidth, NormalRamp);
        }

        internal int Position(double now, int target)
        {
            SettleIsolatedNotch(now);
            double remaining = 0;
            int keep = 0;
            for (int i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                double t = Math.Max(0, now - step.Start);
                double w = step.Width, r = step.Ramp;
                double left = w + r - t;
                if (left <= 0 && (step.Tap == 0 || t >= TapDuration)) continue;
                steps[keep++] = step;
                // Integral of a trapezoidal velocity curve, normalised to one.
                double fraction = left <= 0 ? 0 : t < r ? 1 - t * t / (2 * w * r) :
                    t < w ? 1 - (t - r / 2) / w : left * left / (2 * w * r);
                if (step.Tap > 0)
                {
                    // Keep half travel at ~64 ms, but let the final few pixels
                    // bridge more of the gap before a second slow notch.
                    double u = Math.Min(1, t / TapDuration);
                    u += 0.3 * u * (1 - u);
                    double tail = (1 - u) * (1 - u) * (1 - u) * (1 + 3 * u);
                    fraction += (tail - fraction) * step.Tap;
                }
                remaining += step.Pixels * fraction;
            }
            if (keep < steps.Count) steps.RemoveRange(keep, steps.Count - keep);
            int pending = (int)Math.Round(remaining);
            // The frame clock stops on the last visible pixel. A subpixel
            // residue must not make the next gesture look like a reversal.
            if (pending == 0) steps.Clear();
            return target - pending;
        }
    }

    internal static void VerifyWheelTravel(Action<bool, string> require)
    {
        // Replay both forms of the same input without depending on display
        // timing, thread scheduling, or the user's configured lines per notch.
        foreach (var (interval, count, spacing, distance) in new[]
            { (120, 1, 1, 120), (200, 1, 1, 120), (225, 1, 1, -120), (240, 1, 1, 120),
              (310, 1, 1, 1200), (310, 10, 6, -120), (120, 5, 2, 120) })
        {
            var path = new WheelTravel();
            int target = 0, previous = 0;
            for (int t = 0; t < interval * 7; t++)
            {
                int phase = t % interval;
                if (phase < count * spacing && phase % spacing == 0)
                {
                    path.Add(t, distance, Math.Abs(distance) / 120.0);
                    target += distance;
                }
                if (t % 33 != 0) continue;
                int position = path.Position(t, target);
                double expected = distance * count * 33.0 / interval;
                if (t >= interval * 3)
                    require(Math.Abs(position - previous - expected) <= 1.1, "等速滚轮在分组之间出现停顿或加速");
                previous = position;
            }
            require(path.Position(interval * 7 + 500, target) == target, "滚轮停下后累计距离不符");
        }
        // A dense stream used to accumulate delay for the first few ticks
        // and then run much faster than the input to catch up.
        foreach (int tick in new[] { 8, 13, 17 })
        {
            var dense = new WheelTravel();
            int target = 0, previous = 0;
            double expected = 120.0 * 33 / tick;
            for (int t = 0; t < 660; t++)
            {
                if (t % tick == 0)
                {
                    dense.Add(t, 120, 1);
                    target += 120;
                }
                if (t % 33 != 0) continue;
                int delta = dense.Position(t, target) - previous;
                require(delta >= 0 && delta <= expected * 1.1 && (t < 165 || delta >= expected * 0.9),
                    "持续滚动时速度偏离输入节奏");
                previous += delta;
            }
            require(dense.Position(850, target) == target, "持续滚动后仍有积压位移");
            dense.Add(880, 120, 1);
            require(dense.Position(950, target + 120) > target + 50 && dense.Position(1030, target + 120) == target + 120,
                "正常滚动继承了高速滚动的延迟");
        }
        // Simulate a regular device whose messages occasionally wait for a
        // paint. A small delay can cross a tick boundary and a larger one
        // can stay inside it. Test both fast and reading-speed input.
        foreach (int interval in new[] { 17, 120, 200, 240 })
        {
            var path = new WheelTravel();
            (int Wait, int Queued)[] delays = { (0, 0), (8, 16), (5, 0), (3, 15),
                (6, 16), (11, 0), (4, 0), (2, 0) };
            int total = 0, previous = 0;
            double expected = 120.0 * 33 / interval;
            for (int t = 0; t < interval * 24; t++)
            {
                var delay = delays[t / interval % delays.Length];
                if (t % interval == delay.Wait)
                {
                    path.Add(t, 120, 1, delay.Queued);
                    total += 120;
                }
                if (t % 33 != 0) continue;
                int y = path.Position(t + 10, total);
                if (t >= 4 * interval + 130)
                    require(Math.Abs(y - previous - expected) <= 2 + expected * 0.08,
                        "滚轮跨越消息时钟刻度时忽快忽慢");
                previous = y;
            }
            require(path.Position(interval * 24 + 300, total) == 24 * 120, "滚轮消息排队后位移不符");
        }
        var slow = new WheelTravel();
        slow.Add(0, 120, 1);
        require(slow.Position(75, 120) is > 45 and < 90 && slow.Position(110, 120) < 120,
            "普通滚动首格过早停下或起步过慢");
        slow.Add(120, 120, 1);
        require(slow.Position(230, 240) >= 190 && slow.Position(310, 240) == 240, "普通滚动连续输入后拖尾过长");

        int lastDistance = 0;
        for (int gap = 160; gap <= 280; gap++)
        {
            var pair = new WheelTravel();
            pair.Add(0, 120, 1);
            require(pair.Position(128, 120) is >= 110 and < 120, "普通滚轮首格收尾过早或拖尾过长");
            pair.Add(gap, 120, 1);
            int distance = pair.Position(gap + 64, 240) - 120;
            require(gap == 160 || Math.Abs(distance - lastDistance) <= 2, "慢滚间隔相近时响应突变");
            lastDistance = distance;
            require(pair.Position(gap + 252, 240) == 240, "慢滚结束后仍有位移积压");
        }
        var paused = new WheelTravel();
        paused.Add(0, 120, 1);
        require(paused.Position(150, 120) is >= 116 and < 120 && paused.Position(180, 120) == 120,
            "单格没有平缓收尾或响应过长");
        paused.Add(400, -120, 1);
        var fresh = new WheelTravel();
        fresh.Add(400, -120, 1);
        require(paused.Position(448, 0) == fresh.Position(448, 0), "停止后反向滚动仍受上次残余位移影响");

        foreach (var (shortGap, longGap, minimum, maximum) in new[] { (64, 96, 40, 59), (190, 210, 14, 24) })
        {
            var alternating = new WheelTravel();
            int cycle = shortGap + longGap;
            int total = 0, last = 0;
            for (int t = 0; t < cycle * 10; t++)
            {
                if (t % cycle == 0 || t % cycle == longGap)
                {
                    alternating.Add(t, 120, 1);
                    total += 120;
                }
                if (t % 33 != 0) continue;
                int current = alternating.Position(t, total);
                if (t >= cycle * 2 + 80)
                    require(current - last >= minimum && current - last <= maximum, "普通滚轮间隔交替时出现顿挫");
                last = current;
            }
            require(alternating.Position(cycle * 10 + 250, total) == total, "交替滚动后累计距离不符");
        }

        var transition = new WheelTravel();
        transition.Add(0, 1200, 10);
        transition.Add(310, 120, 1);
        int middle = transition.Position(386, 1320);
        transition.Add(390, 120, 1);
        require(transition.Position(390, 1440) >= middle && transition.Position(560, 1440) == 1440,
            "从分组滚动恢复到普通滚动时出现回退或停顿");
        var single = new WheelTravel();
        single.Add(0, 120, 1);
        int at = single.Position(24, 120);
        require(at > 0 && at < 120, "单格滚轮未及时响应");
        single.Add(24, -120, 1);
        require(single.Position(40, at - 120) < at && single.Position(124, at - 120) == at - 120,
            "反向滚动未及时中断旧方向的位移");
    }

    private void AdvanceWritingWheel()
    {
        CancelDeferredFrame();
        Point before = GetViewport();
        if (!Visible || !IsHandleCreated || before.Y != writingWheelLast)
        {
            StopWritingMotion();
            return;
        }
        long now = Stopwatch.GetTimestamp();
        writingWheelFrame = now;
        double idle = Stopwatch.GetElapsedTime(writingWheelInput, now).TotalMilliseconds;
        if (writingFrames != null)
        {
            // Sample just ahead so an isolated notch already moves on this
            // paint, before the next composition tick.
            int y = Math.Clamp(wheelTravel.Position(Milliseconds(now) + 10, writingWheelTarget),
                Math.Min(before.Y, writingWheelTarget), Math.Max(before.Y, writingWheelTarget));
            if (before.Y != y)
            {
                MoveWritingViewport(before, y);
                Update();
            }
            if (y == writingWheelTarget) StopWritingFrames();
        }
        if (writingFrames == null && idle >= WheelIdle && (SelectionLength == 0 || idle >= 220))
        {
            Update();
            FinishWritingMotion(settled: true);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible)
        {
            StopWritingMotion();
            ReleaseMotionFrame();
            ClearImageBitmaps();
        }
        base.OnVisibleChanged(e);
    }

    internal bool ScrollWritingWheel(Message message)
    {
        if (message.Msg != 0x020A || (message.WParam.ToInt64() & 0x000C) != 0) return false;
        int delta = unchecked((short)(message.WParam.ToInt64() >> 16));
        int notch = SystemInformation.MouseWheelScrollDelta;
        int lines = SystemInformation.MouseWheelScrollLines;
        int pixels = lines < 0 ? Math.Max(1, ClientSize.Height - WritingLineHeight) : lines * WritingLineHeight;
        if (delta != 0 && pixels != 0)
        {
            Point before = GetViewport();
            double distance = writingWheelRemainder - (double)delta * pixels / notch;
            int offset = (int)distance;
            writingWheelRemainder = distance - offset;
            if (offset == 0) return true;
            bool dragging = (message.WParam.ToInt64() & 0x0001) != 0;
            bool direct = dragging || !SystemInformation.IsMenuAnimationEnabled;
            bool continuing = !direct && before.Y == writingWheelLast && writingFrames != null &&
                Math.Sign(writingWheelTarget - before.Y) == Math.Sign(offset);
            int goal = (continuing ? writingWheelTarget : before.Y) + offset;
            BeginWritingMotion(before.Y, goal, direct ? 0 : Math.Abs((double)delta) / notch, continuing);
            if (direct) MoveWritingViewport(before, writingWheelTarget);
            // If the compositor stalls, incoming packets can still get through
            // while the lower priority WM_TIMER waits. Present one current
            // sample rather than storing the entire pause as a single jump.
            else if (!continuing || Stopwatch.GetElapsedTime(writingWheelFrame).TotalMilliseconds >= FrameTimeout)
                AdvanceWritingWheel();
        }
        int coordinates = unchecked((int)message.LParam.ToInt64());
        Point client = PointToClient(new Point((short)coordinates, (short)(coordinates >> 16)));
        OnMouseWheel(new HandledMouseEventArgs(MouseButtons.None, 0, client.X, client.Y, delta, true));
        return true;
    }

    internal bool TryGetCompositionCaret(out Rectangle caret)
    {
        // A rendered line can be taller than Font.GetHeight (headings,
        // paragraph spacing, fallback fonts). Place the popup outside the
        // actual insertion line, including at a fractional zoom.
        caret = EditorCaretBounds();
        if (caret.Height > 0 && caret.Left < NativeTextClientWidth) return true;
        if (TryGetWritingCaretBounds(out caret) && caret.Right > 0 && caret.Left < NativeTextClientWidth &&
            caret.Bottom > 0 && caret.Top < ClientSize.Height) return true;

        caret = Rectangle.Empty;
        return false;
    }

    internal void RevealWritingCaret()
    {
        if (!IsHandleCreated || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        bool atEnd = SelectionLength == 0 && SelectionStart == TextLength;
        if (atEnd)
        {
            int target = WritingScrollForClearance(manualTailClearance ?? WritingCaretClearance);
            if (writingDocumentBottom >= 0 || TextLength == 0)
            {
                // Only advance once the text has used up the extra room. Never
                // pull a manually positioned viewport back to the default.
                Point current = GetViewport();
                if (target > current.Y) RestoreViewport(new Point(current.X, target));
                return;
            }
        }
        else manualTailClearance = null;

        if (!TryGetWritingCaretBounds(out Rectangle caret)) return;
        if (caret.Top < 0 || caret.Bottom > ClientSize.Height)
        {
            ScrollToCaret();
            TryGetWritingCaretBounds(out caret);
        }

        int clearSpace = atEnd ? manualTailClearance ?? WritingCaretClearance
            : Math.Min(caret.Height * 3, ClientSize.Height / 3);
        int needed = caret.Bottom + clearSpace - ClientSize.Height;
        if (needed > 0)
        {
            Point current = GetViewport();
            RestoreViewport(new Point(current.X, current.Y + needed));
        }
    }

    private bool TryGetWritingCaretBounds(out Rectangle caret)
    {
        caret = Rectangle.Empty;
        if (!IsHandleCreated || ClientSize.Width <= 0 || ClientSize.Height <= 0) return false;

        int index = SelectionStart;
        if (SelectionLength > 0 && !HasBackwardSelection()) index += SelectionLength;
        int height = WritingLineHeight;
        Point location = GetPositionFromSourceIndex(index);

        // At a soft wrap, RichEdit's caret can still be at the end of the preceding row.
        if (Focused && GetCaretPos(out Point native) && native != Point.Empty &&
            Math.Abs((long)native.Y - location.Y) <= height * 2) location = native;
        if (location == Point.Empty && TextLength != 0) return false;

        caret = new Rectangle(location, new Size(1, height));
        return true;
    }
}
