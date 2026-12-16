using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    private readonly record struct TextLink(int Start, int End, string Address);
    private readonly List<TextLink> lineLinks = new();
    private int linkLineStart = -1, linkLineEnd;
    private bool mayHaveLinks;
    private (TextLink Link, Message Down, Rectangle Area)? pressedLink;
    internal Action<string> OpenMarkdownLink { get; set; }

    private void ReadLineLinks(int hit)
    {
        if (linkLineStart >= 0 && hit >= linkLineStart && hit <= linkLineEnd) return;
        lineLinks.Clear();
        int start = linkLineStart = LineStart(lastDocument, hit);
        int end = linkLineEnd = LineEnd(lastDocument, start);
        if (IsCodeBlockPosition(start) || InTable(start) ||
            !lastDocument.AsSpan(start, end - start).Contains("](", StringComparison.Ordinal)) return;

        // Share the renderer's boundaries, including nested emphasis, inline code and math.
        foreach (var run in NestedInlineRuns(MaskMath(lastDocument[start..end], start), 0))
        {
            if (run.Kind != "link" || (run.Start > 0 && lastDocument[start + run.Start - 1] == '!')) continue;
            var target = lastDocument.AsSpan(start + run.BodyEnd + 2, run.End - run.BodyEnd - 3).Trim();
            int close = target.IndexOf('>');
            int title = target.IndexOfAny(' ', '\t');
            if (target.StartsWith("<") && close > 0)
                target = target[1..close];
            else if (title > 0)
            {
                var suffix = target[title..].TrimStart();
                if (suffix.Length >= 2 && (suffix[0], suffix[^1]) is ('"', '"') or ('\'', '\'') or ('(', ')'))
                    target = target[..title];
            }
            if (!target.IsEmpty) lineLinks.Add(new TextLink(start + run.BodyStart, start + run.BodyEnd, target.ToString()));
        }
    }

    private TextLink? LinkAt(Point point)
    {
        if (!IsRendered || !mayHaveLinks || formatting || OpenMarkdownLink == null ||
            !ClientRectangle.Contains(point)) return null;
        int hit = GetCharIndexFromPosition(point);
        if (hit < 0 || hit > lastDocument.Length) return null;
        ReadLineLinks(hit);
        if (lineLinks.Count == 0) return null;

        // RichEdit snaps blank space to the closest insertion point. Only accept
        // the visible part of a label on this visual row, never its hidden URL.
        int row = GetLineFromCharIndex(hit);
        int first = GetFirstCharIndexFromLine(row), next = GetFirstCharIndexFromLine(row + 1);
        foreach (var link in lineLinks)
        {
            int start = Math.Max(first, link.Start);
            int end = next < 0 ? link.End : Math.Min(next, link.End);
            if (start >= end) continue;
            Point origin = GetPositionFromSourceIndex(start);
            if (point.X < origin.X || point.Y < origin.Y) continue;
            IntPtr document = OpenTextDocument();
            if (document == IntPtr.Zero) return null;
            try
            {
                var open = TextDocumentMethod<OpenTextRange>(document, TextDocumentRangeSlot);
                if (open(document, end - 1, end, out var range) < 0 || range == IntPtr.Zero) continue;
                try
                {
                    // A closing emphasis marker may have zero width. Its insertion
                    // point is already the right edge of the last visible glyph.
                    Rectangle tail = EmojiBounds(range);
                    if (!tail.IsEmpty)
                    {
                        if (point.X < tail.Right && point.Y < tail.Bottom) return link;
                    }
                    else if (point.X < GetPositionFromSourceIndex(end).X &&
                        TryGetDocumentLineBottom(start, out int bottom) && point.Y < bottom) return link;
                }
                finally { Marshal.Release(range); }
            }
            finally { Marshal.Release(document); }
        }
        return null;
    }

    private bool HandleLinkMouse(ref Message message)
    {
        const int setCursor = 0x0020, move = 0x0200, down = 0x0201, up = 0x0202, captureChanged = 0x0215;
        if (message.Msg == captureChanged) pressedLink = null;
        if (message.Msg == setCursor && (message.LParam.ToInt64() & 0xffff) == 1 &&
            ModifierKeys is Keys.None or Keys.Control && LinkAt(PointToClient(Cursor.Position)) != null)
        {
            Cursor.Current = Cursors.Hand;
            message.Result = new IntPtr(1);
            return true;
        }
        if (message.Msg is not (down or move or up)) return false;
        Point point = new Point(unchecked((int)message.LParam.ToInt64()));
        if (message.Msg == down && ModifierKeys is Keys.None or Keys.Control && LinkAt(point) is TextLink link)
        {
            StopWritingMotion();
            Size drag = SystemInformation.DragSize;
            Capture = true;
            if (!Capture) return false;
            pressedLink = (link, message, new Rectangle(point.X - drag.Width / 2, point.Y - drag.Height / 2,
                drag.Width, drag.Height));
            return true;
        }
        if (pressedLink is not { } press) return false;
        if (message.Msg == move && press.Area.Contains(point)) return true;
        pressedLink = null;
        Capture = false;
        if (!press.Area.Contains(point))
        {
            // Let RichEdit start a normal selection from the original press.
            var original = press.Down;
            base.WndProc(ref original);
            return false;
        }
        if (message.Msg == up && ModifierKeys is Keys.None or Keys.Control && LinkAt(point) == press.Link)
            OpenMarkdownLink?.Invoke(press.Link.Address);
        return true;
    }
}
