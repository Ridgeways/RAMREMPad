using System;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TrialParagraphChrome
{
    internal Func<long, bool> CanSweepStyle { get; set; }
    internal event Action<int, int, bool> ApplyStyleSweep;
    private StyleSweep styleSweep;

    // The copy rail stays in place when scrolling recycles the task controls.
    // Keep capture there for both columns. Do not edit or reflow during a drag.
    private sealed class StyleSweep : IDisposable
    {
        internal readonly bool Tasks;
        internal readonly (int Start, int End) Anchor;
        internal readonly Point Press;
        internal readonly Rectangle Button;
        internal readonly Point Viewport;
        internal Point Pointer;
        internal int Last;
        internal bool Held;
        internal readonly Timer Timer = new() { Interval = 270 };

        internal StyleSweep(bool tasks, (int Start, int End) anchor, Point press, Rectangle button, Point viewport)
        {
            Tasks = tasks;
            Anchor = anchor;
            Last = anchor.Start;
            Press = Pointer = press;
            Button = button;
            Viewport = viewport;
        }

        public void Dispose() => Timer.Dispose();
    }

    internal bool HandleStylePointer(Control sender, ref Message message, int taskIndex = -1)
    {
        const int move = 0x200, down = 0x204, up = 0x205, twice = 0x206;
        if (styleSweep != null && message.Msg is 0x001F or 0x0201 or 0x0207 or 0x020A)
        {
            CancelStyleSweep();
            return message.Msg is 0x0201 or 0x0207;
        }
        if (message.Msg is not (move or down or up or twice)) return false;
        if (styleSweep == null && message.Msg is not (down or twice)) return false;
        var point = new Point(unchecked((int)message.LParam.ToInt64()));
        if (sender != left) point = left.PointToClient(sender.PointToScreen(point));
        if (styleSweep == null)
        {
            if (documentEditor is not { IsRendered: true, ReadOnly: false } || ApplyStyleSweep == null ||
                dragParagraphIndex >= 0) return false;
            (int Start, int End) anchor;
            Rectangle bounds;
            if (taskIndex >= 0)
            {
                if ((uint)taskIndex >= (uint)documentEditor.TextLength ||
                    documentEditor.TaskItemAt(taskIndex) is not { } task ||
                    task.Groups["state"].Index != taskIndex) return false;
                anchor = documentEditor.TaskLineRange(task.Index);
                bounds = left.RectangleToClient(sender.RectangleToScreen(sender.ClientRectangle));
            }
            else
            {
                if (left.ShowScrollCue && left.ScrollAmount > 0) return false;
                var hit = FindTarget(RailKind.Left, point);
                if (hit.Action != ActionKind.Copy || CanSweepStyle?.Invoke(hit.Id) != true) return false;
                int index = Array.FindIndex(paragraphs, p => p.Id == hit.Id);
                if (index < 0 || ParagraphY(index) is not int y) return false;
                anchor = paragraphs[index].SourceRange;
                bounds = LeftCopyBounds(y);
            }
            documentEditor.StopWritingMotion();
            left.Capture = true;
            if (!left.Capture) return true;
            styleSweep = new StyleSweep(taskIndex >= 0, anchor, point, bounds, documentEditor.GetViewport());
            styleSweep.Timer.Tick += StyleSweepTick;
            styleSweep.Timer.Start();
            return true;
        }

        var drag = styleSweep;
        if (!left.Capture || message.Msg is down or twice)
        {
            CancelStyleSweep();
            return true;
        }
        drag.Pointer = point;
        if (message.Msg == move)
        {
            if (drag.Held) PreviewStyleSweep(false);
            return true;
        }

        bool apply = drag.Held ? PreviewStyleSweep(false) :
            drag.Button.Contains(point) && drag.Viewport == documentEditor.GetViewport();
        if (CancelStyleSweep() && apply)
            ApplyStyleSweep?.Invoke(drag.Anchor.Start, drag.Last, drag.Tasks);
        return true;
    }

    private void StyleSweepTick(object sender, EventArgs e)
    {
        if (styleSweep is not { } drag || drag.Timer != sender) return;
        if (!left.Capture) { CancelStyleSweep(); return; }
        drag.Held = true;
        drag.Timer.Interval = 30;
        PreviewStyleSweep(true);
    }

    private bool PreviewStyleSweep(bool scroll)
    {
        var drag = styleSweep;
        var editor = documentEditor;
        int height = editor.ClientSize.Height;
        int y = drag.Pointer.Y - editor.Top;
        if (y < 0 || y >= height || Math.Abs(drag.Pointer.X - drag.Press.X) > Px(28))
        {
            drag.Timer.Stop();
            editor.SetParagraphHover(default);
            return false;
        }

        if (drag.Button.Contains(drag.Pointer) && editor.GetViewport() == drag.Viewport)
        {
            drag.Timer.Stop();
            drag.Last = drag.Anchor.Start;
            editor.SetParagraphHover(drag.Anchor);
            return true;
        }

        int edge = Math.Min(Px(28), height / 4);
        int speed = y < edge ? y - edge : Math.Max(0, y - (height - edge));
        if (Math.Abs(drag.Pointer.Y - drag.Press.Y) < SystemInformation.DragSize.Height) speed = 0;
        if (speed == 0) drag.Timer.Stop();
        else if (!scroll) drag.Timer.Start();
        else
        {
            int top = editor.GetViewport().Y;
            editor.ScrollWritingViewport(top + speed);
            if (styleSweep != drag) return false;
            if (editor.GetViewport().Y == top) drag.Timer.Stop();
        }

        if (!drag.Tasks) left.UpdatePointer(drag.Pointer);
        int position = editor.GetCharIndexFromPosition(new Point(0, y));
        var last = drag.Anchor;
        if (drag.Tasks)
            last = editor.TaskLineRange(position);
        else
        {
            // Include all intervening paragraphs, even when the pointer skips
            // icons. The first visible icon may be pinned well below line one.
            for (int i = firstPosition; i < PositionEnd; i++)
            {
                if (ParagraphY(i) is not int center) continue;
                last = paragraphs[i].SourceRange;
                if (Math.Abs(center - drag.Pointer.Y) <= LeftCopyBounds(center).Height / 2 ||
                    last.End >= position) break;
            }
        }
        drag.Last = last.Start;
        editor.SetParagraphHover((Math.Min(drag.Anchor.Start, last.Start), Math.Max(drag.Anchor.End, last.End)));
        return true;
    }

    private bool CancelStyleSweep()
    {
        if (styleSweep is not { } drag) return false;
        styleSweep = null;
        drag.Dispose();
        if (drag.Held) documentEditor.StopWritingMotion();
        documentEditor.SetParagraphHover(default);
        if (left.Capture) left.Capture = false;
        return true;
    }
}
