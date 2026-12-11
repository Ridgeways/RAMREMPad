using System;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    private int writingDocumentBottom = -1;
    private int writingWheelDelta;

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
        if (!IsHandleCreated || formatting || ClientSize.Height == 0 || (width == Width && height == Height))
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
        RestoreViewport(new Point(before.X, y));
        if (GetViewport().Y != before.Y) WritingViewportScrolled?.Invoke();
    }

    private bool ScrollWritingWheel(Message message)
    {
        if (message.Msg != 0x020A || (message.WParam.ToInt64() & 0x000C) != 0) return false;
        int delta = unchecked((short)(message.WParam.ToInt64() >> 16));
        writingWheelDelta += delta;
        int notch = SystemInformation.MouseWheelScrollDelta;
        int steps = writingWheelDelta / notch;
        writingWheelDelta %= notch;
        int lines = SystemInformation.MouseWheelScrollLines;
        int pixels = lines < 0 ? Math.Max(1, ClientSize.Height - WritingLineHeight) : lines * WritingLineHeight;
        if (steps != 0 && pixels != 0) ScrollWritingViewport(GetViewport().Y - steps * pixels);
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
