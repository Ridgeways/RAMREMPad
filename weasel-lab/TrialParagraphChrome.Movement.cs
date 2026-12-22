using System;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TrialParagraphChrome
{
    internal event Action<long, int> MoveParagraph;
    private int dragParagraphIndex = -1, paragraphDestination = -1;
    private bool paragraphDragging;
    private Point paragraphPress, paragraphPointer;
    private Timer paragraphDragScroll;

    internal (Control Rail, Point Menu, Point Copy) ParagraphToolsAt(int index)
    {
        int y = ParagraphY(index) ?? throw new InvalidOperationException("段落工具不在可见范围内");
        var copy = LeftCopyBounds(y);
        return (left, new Point(ParagraphMenuWidth / 2, y), new Point(copy.Left + copy.Width / 2, y));
    }

    private void ArmParagraphDrag(long id, Point at)
    {
        if (documentEditor == null || documentEditor.ReadOnly || paragraphs.Length < 2) return;
        dragParagraphIndex = Array.FindIndex(paragraphs, p => p.Id == id);
        paragraphPress = at;
    }

    private bool TrackParagraphDrag(Point at)
    {
        if (dragParagraphIndex < 0 || !left.Capture) return false;
        if (!paragraphDragging)
        {
            if (Math.Abs(at.Y - paragraphPress.Y) < SystemInformation.DragSize.Height) return false;
            documentEditor.StopWritingMotion();
            paragraphDragging = true;
            left.ClearHover();
            left.Cursor = Cursors.Hand;
            documentEditor.SetParagraphHover(paragraphs[dragParagraphIndex].SourceRange);
            if (paragraphDragScroll == null)
            {
                paragraphDragScroll = new Timer { Interval = 24 };
                paragraphDragScroll.Tick += (_, _) => UpdateParagraphDrop(scroll: true);
            }
        }
        paragraphPointer = at;
        UpdateParagraphDrop(scroll: false);
        return true;
    }

    private void UpdateParagraphDrop(bool scroll)
    {
        if (!paragraphDragging) return;
        var editor = documentEditor;
        int y = paragraphPointer.Y - editor.Top;
        int height = editor.ClientSize.Height;
        paragraphDestination = -1;
        if (paragraphPointer.X < 0 || paragraphPointer.X > left.Width + editor.NativeTextClientWidth ||
            y < 0 || y >= height || height < Px(24))
        {
            paragraphDragScroll.Stop();
            editor.SetParagraphDropLine(null);
            return;
        }

        int edge = Math.Min(Px(32), height / 4);
        int distance = y < edge ? y - edge : Math.Max(0, y - (height - edge));
        if (distance == 0) paragraphDragScroll.Stop();
        else if (!scroll) paragraphDragScroll.Start();
        else
        {
            int top = editor.GetViewport().Y;
            editor.ScrollWritingViewport(top + distance);
            if (editor.GetViewport().Y == top) paragraphDragScroll.Stop();
        }

        // Measure the paragraph's actual visible lines, not its pinned copy icon.
        int character = editor.GetCharIndexFromPosition(new Point(editor.NativeTextClientWidth / 2, y));
        int low = 0, high = paragraphs.Length;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (paragraphs[mid].SourceRange.End < character) low = mid + 1;
            else high = mid;
        }
        int slot = low;
        int Top(int i) => editor.GetPositionFromSourceIndex(paragraphs[i].SourceRange.Start).Y;
        int Bottom(int i) => editor.AfterBlockLine(paragraphs[i].SourceRange.End);
        if (slot < paragraphs.Length && y >= (Math.Max(0, Top(slot)) + Math.Min(height, Bottom(slot))) / 2)
            slot++;
        int target = slot <= dragParagraphIndex ? slot : slot - 1;
        if (target == dragParagraphIndex)
        {
            editor.SetParagraphDropLine(null);
            return;
        }
        int line = slot == 0 ? Top(0) : slot == paragraphs.Length ? Bottom(slot - 1) :
            (Bottom(slot - 1) + Top(slot)) / 2;
        paragraphDestination = target;
        editor.SetParagraphDropLine(line);
    }

    private void FinishParagraphDrag(Point at)
    {
        if (dragParagraphIndex < 0) return;
        if (dragParagraphIndex >= paragraphs.Length)
        {
            CancelParagraphDrag();
            return;
        }
        if (paragraphDragging && at != paragraphPointer) TrackParagraphDrag(at);
        long id = paragraphs[dragParagraphIndex].Id;
        int to = paragraphDestination;
        CancelParagraphDrag();
        if (to >= 0) MoveParagraph?.Invoke(id, to);
    }

    private void CancelDragOnEdit(object sender, EventArgs e) => CancelParagraphDrag();

    internal bool CancelParagraphDrag()
    {
        if (CancelStyleSweep()) return true;
        if (dragParagraphIndex < 0) return false;
        dragParagraphIndex = paragraphDestination = -1;
        if (!paragraphDragging) return false;
        paragraphDragging = false;
        paragraphDragScroll.Stop();
        documentEditor.SetParagraphDropLine(null);
        documentEditor.SetParagraphHover(default);
        documentEditor.StopWritingMotion();
        left.Cursor = Cursors.Default;
        left.Capture = false;
        return true;
    }
}
