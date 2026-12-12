using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    private int writingDocumentBottom = -1;
    private Timer writingWheelTimer;
    private int writingWheelTarget, writingWheelLast;
    private double writingWheelRemainder;
    private long writingWheelInput, writingWheelFrame;
    private const int WheelDuration = 160;
    internal bool WritingWheelActive => writingWheelTimer?.Enabled == true;
    internal event Action WritingMotionChanged;

    internal event Action WritingViewportScrolled;

    internal int WritingLineHeight => Math.Max(1, (int)Math.Ceiling(Font.GetHeight(DeviceDpi) * ZoomFactor));
    internal int WritingTailHeight => ClientSize.Height / 3;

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
        if (after.Y != before.Y) WritingViewportScrolled?.Invoke();
    }

    private void BeginWritingMotion(int from, int to)
    {
        if (writingWheelTimer == null)
        {
            writingWheelTimer = new Timer { Interval = 12 };
            writingWheelTimer.Tick += (_, _) => AdvanceWritingWheel();
        }
        writingWheelTarget = Math.Clamp(to, 0, WritingScrollMaximum);
        writingWheelLast = from;
        writingWheelInput = Stopwatch.GetTimestamp();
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
        writingWheelTimer.Stop();
        ReleaseMotionFrame();
        WritingMotionChanged?.Invoke();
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
        double elapsed = first ? 6 : Stopwatch.GetElapsedTime(writingWheelFrame, now).TotalMilliseconds;
        writingWheelFrame = now;
        double remaining = idle >= WheelDuration ? 0 : Math.Exp(-elapsed / 38);
        int y = writingWheelTarget + (int)Math.Round((before.Y - writingWheelTarget) * remaining);
        if (before.Y != y) MoveWritingViewport(before, y);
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

    private bool ScrollWritingWheel(Message message)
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
            // A precision wheel already supplies intermediate positions. Only ease whole detents.
            bool animate = delta % notch == 0 && SystemInformation.IsMenuAnimationEnabled &&
                (MouseButtons & MouseButtons.Left) == 0;
            bool continuing = animate && WritingWheelActive && before.Y == writingWheelLast &&
                Math.Sign(writingWheelTarget - before.Y) == Math.Sign(offset);
            int goal = (continuing ? writingWheelTarget : before.Y) + offset;
            BeginWritingMotion(before.Y, goal);
            if (!animate) MoveWritingViewport(before, writingWheelTarget);
            else if (!continuing) AdvanceWritingWheel(first: true);
            else if (Stopwatch.GetElapsedTime(writingWheelFrame).TotalMilliseconds >= 24)
                AdvanceWritingWheel(); // Pending input can starve low-priority WM_TIMER messages.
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
