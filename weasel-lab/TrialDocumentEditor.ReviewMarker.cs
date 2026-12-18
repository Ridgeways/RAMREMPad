using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

public sealed partial class TrialDocumentEditor
{
    internal int ReviewAreaWidth => NativeTextClientWidth - previewMargin;

    internal Rectangle DraftReviewMarkerBounds(int start, int end, int firstVisible, int lastVisible,
        Size labelSize, int iconSize, int gap, IReadOnlyList<Rectangle> occupied)
    {
        string text = lastDocument;
        if (start < 0 || end <= start || end > text.Length || start > lastVisible || end <= firstVisible)
            return Rectangle.Empty;

        int railLeft = ReviewAreaWidth;
        int textRight = railLeft - EditorMargin(ZoomFactor);
        int lineHeight = (int)Math.Ceiling(Font.GetHeight(DeviceDpi) * ZoomFactor);
        int viewportHeight = ClientSize.Height;
        if (textRight <= 0 || lineHeight <= 0 || viewportHeight <= 0) return Rectangle.Empty;

        int last = end - 1;
        int row = GetLineFromCharIndex(last);
        Point anchor = GetPositionFromSourceIndex(last);
        int rowLimit = GetFirstCharIndexFromLine(row + 1);
        if (rowLimit < 0) rowLimit = text.Length;
        while (rowLimit > end && char.IsWhiteSpace(text[rowLimit - 1])) rowLimit--;
        int tail = end;
        // The review excludes the punctuation that remains in the note.
        while (tail < rowLimit && char.IsPunctuation(text[tail])) tail++;

        if (tail == rowLimit && IsRowVisible(anchor.Y))
        {
            Point afterTail = GetPositionFromSourceIndex(tail);
            int tailX = afterTail.Y == anchor.Y && afterTail.X > anchor.X ? afterTail.X : FinalGlyphRight(tail, anchor.Y);
            if (tailX > anchor.X)
            {
                var label = At(tailX + gap, anchor.Y, labelSize);
                if (label.Right <= railLeft && IsFree(label)) return label;
            }
        }

        int anchorIndex = last;
        if (!IsRowVisible(anchor.Y))
        {
            int visibleStart = Math.Max(start, firstVisible);
            int visibleEnd = Math.Min(last, lastVisible);
            if (visibleStart > visibleEnd) return Rectangle.Empty;
            anchorIndex = visibleStart;
            anchor = GetPositionFromSourceIndex(visibleStart);
            if (!IsRowVisible(anchor.Y)) return Rectangle.Empty;
        }

        // The existing RichEdit inset is outside both document text and the navigation rail.
        Rectangle rightBadge = Gutter(textRight, railLeft);
        if (!rightBadge.IsEmpty) return rightBadge;
        return HasPlainLeftMargin(anchorIndex) ? Gutter(0, EditorMargin(ZoomFactor)) : Rectangle.Empty;

        bool IsRowVisible(int y) => y < viewportHeight && y + lineHeight > 0;

        Rectangle At(int x, int y, Size size) => new(x, y + Math.Max(0, (lineHeight - size.Height) / 2),
            size.Width, size.Height);

        bool IsFree(Rectangle bounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Left < 0 || bounds.Top < 0 || bounds.Bottom > viewportHeight)
                return false;
            foreach (Rectangle other in occupied)
                if (bounds.IntersectsWith(other)) return false;
            return true;
        }

        Rectangle Gutter(int left, int right)
        {
            int iconWidth = Math.Min(iconSize, right - left - 2);
            if (iconWidth < 8) return Rectangle.Empty;
            var icon = At(right - iconWidth - 1, anchor.Y, new Size(iconWidth, iconSize));
            while (icon.Left > left)
            {
                if (IsFree(icon)) return icon;
                icon.X--;
            }
            return Rectangle.Empty;
        }

        bool HasPlainLeftMargin(int index)
        {
            if (!IsRendered) return true;
            int sourceLine = LineStart(text, index);
            int length = LineEnd(text, sourceLine) - sourceLine;
            return !IsCodeBlockPosition(sourceLine) && !TaskPrefix.Match(text, sourceLine, length).Success &&
                !Bullet.Match(text, sourceLine, length).Success && OrderedItemAt(text, sourceLine).Item == null;
        }

        int FinalGlyphRight(int position, int y)
        {
            int glyph = position - 1;
            if (glyph < 0) return 0;
            if (glyph > 0 && char.IsLowSurrogate(text[glyph]) && char.IsHighSurrogate(text[glyph - 1])) glyph--;
            IntPtr document = OpenTextDocument();
            if (document == IntPtr.Zero) return 0;
            try
            {
                var open = TextDocumentMethod<OpenTextRange>(document, TextDocumentRangeSlot);
                if (open(document, glyph, position, out var range) < 0 || range == IntPtr.Zero) return 0;
                try
                {
                    Rectangle glyphBounds = EmojiBounds(range);
                    return glyphBounds.Top < y + lineHeight && glyphBounds.Bottom > y ? glyphBounds.Right : 0;
                }
                finally { Marshal.Release(range); }
            }
            finally { Marshal.Release(document); }
        }
    }
}
