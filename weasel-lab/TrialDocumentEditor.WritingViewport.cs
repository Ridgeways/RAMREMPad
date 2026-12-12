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
    private Timer writingWheelTimer;
    private int writingWheelTarget, writingWheelLast;
    private double writingWheelRemainder;
    private double writingWheelPosition, writingWheelVelocity;
    private long writingWheelInput, writingWheelFrame;
    private const int WheelDuration = 180;
    private enum WheelMode { Direct, Precision, Smooth }
    private WheelMode writingWheelMode;
    private WritingFrameClock writingFrames;
    private readonly Dictionary<int, int> writingLabelRows = new();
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
    internal int WritingTailHeight => ClientSize.Height / 3;

    // A paragraph stays on the same document row throughout a scroll. Avoid
    // asking RichEdit to resolve every visible paragraph again on each frame.
    internal int WritingLabelY(int offset)
    {
        if (!WritingWheelActive) return GetPositionFromSourceIndex(offset).Y;
        int top = GetViewport().Y;
        if (!writingLabelRows.TryGetValue(offset, out int y))
        {
            if (writingLabelRows.Count >= 512) writingLabelRows.Clear();
            y = top + GetPositionFromSourceIndex(offset).Y;
            writingLabelRows.Add(offset, y);
        }
        return y - top;
    }

    internal int WritingScrollMaximum
    {
        get
        {
            if (!IsHandleCreated || TextLength == 0 || ClientSize.Height == 0) return 0;
            if (writingDocumentBottom < 0)
            {
                if (!TryGetDocumentLineBottom(TextLength, out int bottom)) return GetViewport().Y;
                writingDocumentBottom = Math.Max(0, GetViewport().Y + bottom);
            }
            // The scrollbar extends past the real line boxes. RichEdit paints only the document itself.
            return Math.Max(0, writingDocumentBottom + WritingTailHeight - ClientSize.Height);
        }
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
        bool viewingTail = oldMaximum > 0 && distanceFromEnd <= WritingTailHeight;
        base.SetBoundsCore(x, y, width, height, specified);
        if (ClientSize.Width == 0 || ClientSize.Height == 0) return;

        // RichEdit scrolls in pixels and may keep an offset beyond the new end after reflow.
        // Settle the viewport during resize, while preserving the user's position within the tail.
        Point resized = GetViewport();
        RestoreViewport(viewingTail
            ? new Point(resized.X, Math.Max(0, WritingScrollMaximum - distanceFromEnd))
            : resized);
    }

    internal void ScrollWritingViewport(int y)
    {
        Point before = GetViewport();
        BeginWritingMotion(before.Y, y, WheelMode.Direct);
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
        if (after.Y != before.Y) WritingViewportScrolled?.Invoke();
    }

    private void BeginWritingMotion(int from, int to, WheelMode mode, bool continuing = false)
    {
        if (writingWheelTimer == null)
        {
            // Only a watchdog and a delayed return of the floating selection bar.
            writingWheelTimer = new Timer { Interval = 40 };
            writingWheelTimer.Tick += (_, _) =>
            {
                if (writingFrames == null || Stopwatch.GetElapsedTime(writingWheelFrame).TotalMilliseconds >= 32)
                    AdvanceWritingWheel();
            };
        }
        long now = Stopwatch.GetTimestamp();
        if (continuing && mode == WheelMode.Smooth) IntegrateWritingWheel(now);
        else
        {
            writingWheelPosition = from;
            writingWheelVelocity = 0;
            writingWheelFrame = now;
        }
        writingWheelTarget = Math.Clamp(to, 0, WritingScrollMaximum);
        writingWheelLast = from;
        writingWheelInput = now;
        writingWheelMode = mode;
        if (mode == WheelMode.Direct || writingWheelTarget == from) StopWritingFrames();
        else if (writingFrames == null)
        {
            writingFrames = new WritingFrameClock(Handle);
            writingFrames.Start();
        }
        if (WritingWheelActive) return;
        writingWheelTimer.Start();
        // Remove the floating selection bar before RichEdit copies any pixels.
        WritingMotionChanged?.Invoke();
    }

    internal void StopWritingMotion()
    {
        writingWheelRemainder = 0;
        if (!WritingWheelActive) return;
        FinishWritingMotion();
    }

    private void FinishWritingMotion()
    {
        StopWritingFrames();
        writingWheelTimer.Stop();
        writingLabelRows.Clear();
        ReleaseMotionFrame();
        WritingMotionChanged?.Invoke();
    }

    private void StopWritingFrames()
    {
        writingFrames?.Stop();
        writingFrames = null;
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        StopWritingMotion();
        base.OnHandleDestroyed(e);
    }

    // Exact solution of a critically damped spring, in pixels and milliseconds.
    // A new notch changes the destination without a discontinuity in velocity.
    private void IntegrateWritingWheel(long now, bool first = false)
    {
        const double decayTime = 19;
        double dt = first ? 6 : Stopwatch.GetElapsedTime(writingWheelFrame, now).TotalMilliseconds;
        writingWheelFrame = now;
        double distance = writingWheelPosition - writingWheelTarget;
        double slope = writingWheelVelocity + distance / decayTime;
        double decay = Math.Exp(-dt / decayTime);
        writingWheelPosition = writingWheelTarget + (distance + slope * dt) * decay;
        writingWheelVelocity = (writingWheelVelocity - slope * dt / decayTime) * decay;
    }

    private void AdvanceWritingWheel(bool first = false)
    {
        Point before = GetViewport();
        if (!Visible || !IsHandleCreated || before.Y != writingWheelLast)
        {
            StopWritingMotion();
            return;
        }
        long now = Stopwatch.GetTimestamp();
        double idle = Stopwatch.GetElapsedTime(writingWheelInput, now).TotalMilliseconds;
        if (writingFrames != null)
        {
            int y = writingWheelTarget;
            if (writingWheelMode == WheelMode.Smooth && idle < WheelDuration)
            {
                IntegrateWritingWheel(now, first);
                y = (int)Math.Round(writingWheelPosition);
            }
            if (before.Y != y)
            {
                MoveWritingViewport(before, y);
                Update();
            }
            if (writingWheelMode == WheelMode.Precision ? idle >= 24 : y == writingWheelTarget)
                StopWritingFrames();
        }
        if (idle >= WheelDuration && (SelectionLength == 0 || idle >= 220))
        {
            Update();
            FinishWritingMotion();
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible)
        {
            StopWritingMotion();
            ReleaseMotionFrame();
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
            // Precision devices supply their own trajectory. Sum their sub-frame
            // deltas without easing or adding momentum after the last sample.
            bool dragging = (message.WParam.ToInt64() & 0x0001) != 0;
            bool tracking = writingFrames != null && before.Y == writingWheelLast;
            // A precise gesture can occasionally produce an exact multiple of 120.
            bool precise = delta % notch != 0 || (tracking && writingWheelMode == WheelMode.Precision);
            WheelMode mode = dragging ? WheelMode.Direct : precise ? WheelMode.Precision :
                SystemInformation.IsMenuAnimationEnabled ? WheelMode.Smooth : WheelMode.Direct;
            bool continuing = tracking && mode != WheelMode.Direct &&
                (writingWheelMode == WheelMode.Precision || Math.Sign(writingWheelTarget - before.Y) == Math.Sign(offset));
            int goal = (continuing ? writingWheelTarget : before.Y) + offset;
            BeginWritingMotion(before.Y, goal, mode, continuing);
            if (mode == WheelMode.Direct) MoveWritingViewport(before, writingWheelTarget);
            else if (!continuing) AdvanceWritingWheel(first: true);
        }
        int coordinates = unchecked((int)message.LParam.ToInt64());
        Point client = PointToClient(new Point((short)coordinates, (short)(coordinates >> 16)));
        OnMouseWheel(new HandledMouseEventArgs(MouseButtons.None, 0, client.X, client.Y, delta, true));
        return true;
    }

    internal bool TryGetCompositionCaret(out Rectangle caret)
    {
        if (TryGetWritingCaretBounds(out caret) && caret.Right > 0 && caret.Left < NativeTextClientWidth &&
            caret.Bottom > 0 && caret.Top < ClientSize.Height) return true;

        caret = Rectangle.Empty;
        return false;
    }

    internal void RevealWritingCaret()
    {
        if (!TryGetWritingCaretBounds(out Rectangle caret)) return;
        if (caret.Top < 0 || caret.Bottom > ClientSize.Height)
        {
            ScrollToCaret();
            TryGetWritingCaretBounds(out caret);
        }

        int clearSpace = SelectionLength == 0 && SelectionStart == TextLength ? WritingTailHeight
            : Math.Min(caret.Height * 3, WritingTailHeight);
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
