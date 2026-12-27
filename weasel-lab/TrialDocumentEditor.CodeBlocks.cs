using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    private const int CodeInsetTwips = 225;
    private const int CopyPixels = 0x00CC0020;
    private List<DraftCodeBlock> codeBlocks = new();
    private bool mayHaveInlineCode;
    private const string CodeFont = "Consolas";
    private int CodeTextHeight => (int)Math.Round(TextHeight * 0.94);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int operation);

    [DllImport("msimg32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TransparentBlt(IntPtr destination, int x, int y, int width, int height,
        IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, int transparentColor);

    private DraftCodeBlock? CodeBlockAt(int position)
    {
        int index = DraftCodeBlock.Find(codeBlocks, position);
        if (index >= 0) return codeBlocks[index];
        if (codeBlocks.Count > 0 && codeBlocks[^1] is { IsClosed: false } last && last.End == position) return last;
        return null;
    }

    internal bool IsCodeBlockPosition(int position) => CodeBlockAt(position) != null;

    internal bool ProtectFromSpellingRepair(int position)
    {
        if (IsLiteralPosition(position)) return true;
        int start = LineStart(lastDocument, position);
        int end = LineEnd(lastDocument, position);
        // An unfinished formula with spaces next to its delimiters may not
        // be recognized by the renderer yet. Leave its identifiers alone.
        if (lastDocument.AsSpan(start, position - start).Contains('$') &&
            lastDocument.AsSpan(position, end - position).Contains('$')) return true;
        return InInlineCodeOrLink(position, start, end);
    }

    internal bool UseWordNavigation(int position) => InTable(position) || IsCodeMathOrLink(position);

    internal bool IsCodeMathOrLink(int position) => IsCodeBlockPosition(position) || InMath(position) ||
        InInlineCodeOrLink(position, LineStart(lastDocument, position), LineEnd(lastDocument, position));

    private bool InInlineCodeOrLink(int position, int start, int end)
    {
        if (lastDocument.AsSpan(start, end - start).IndexOfAny('`', '[') < 0) return false;
        foreach (var run in NestedInlineRuns(MaskMath(lastDocument[start..end], start), 0))
            if ((run.Kind is "code" or "link") && position >= start + run.Start && position < start + run.End) return true;
        return false;
    }

    internal bool IsCodeBodyPosition(int position) => CodeBlockAt(position) is { } block &&
        position >= block.BodyStart && (position < block.BodyEnd || !block.IsClosed && position == block.BodyEnd);

    private bool CodeStructureChanged(IReadOnlyList<DraftCodeBlock> previous, int changeStart, int previousEnd, int delta)
    {
        if (previous.Count != codeBlocks.Count) return true;
        for (int index = 0; index < previous.Count; index++)
        {
            var prior = previous[index];
            var current = codeBlocks[index];
            if (prior.IsClosed != current.IsClosed || prior.Marker != current.Marker || prior.FenceLength != current.FenceLength ||
                prior.Language != current.Language || Shift(prior.Start) != current.Start ||
                (prior.IsClosed && Shift(prior.BodyEnd) != current.BodyEnd)) return true;
        }
        return false;

        int Shift(int position) => position < changeStart ? position : position >= previousEnd ? position + delta : -1;
    }

    private void FormatCodeBlock(string document, DraftCodeBlock block)
    {
        int openingEnd = block.BodyStart > block.Start && document[block.BodyStart - 1] == '\n' ? block.BodyStart - 1 : block.BodyStart;
        HideMarkdown(block.Start, openingEnd - block.Start);
        if (block.IsClosed) HideMarkdown(block.BodyEnd, block.End - block.BodyEnd);
        if (block.BodyStart >= block.BodyEnd) return;

        var palette = DraftPalette.Current;
        Select(block.BodyStart, block.BodyEnd - block.BodyStart);
        SetFormat(FormatSelection, FaceMask | SizeMask | AutomaticColor | AutomaticBackground, 0,
            CodeTextHeight, foreground: palette.CodeInk, background: palette.CodeBlockPaper, face: CodeFont);
        foreach (var token in DraftCodeSyntax.Runs(block.Language, document, block.BodyStart, block.BodyEnd))
        {
            Select(token.Start, token.Length);
            SetFormat(FormatSelection, AutomaticColor, 0, foreground: token.Color);
        }
    }

    private void PaintCodeBlocks(IntPtr dc, Rectangle dirty)
    {
        int nativeWidth = NativeTextClientWidth;
        int height = ClientSize.Height;
        int margin = EditorMargin(ZoomFactor);
        int right = nativeWidth - margin - previewMargin;
        if (height <= 0 || right <= margin) return;
        var viewport = Rectangle.Intersect(new Rectangle(margin, 0, right - margin, height), dirty);
        if (viewport.Width <= 0 || viewport.Height <= 0) return;

        int first = GetCharIndexFromPosition(new Point(margin, viewport.Top));
        int last = GetCharIndexFromPosition(new Point(right - 1, viewport.Bottom - 1));
        int index = Math.Max(0, DraftCodeBlock.FirstEndingAfter(codeBlocks, first) - 1);
        if (codeBlocks[index].Start > last) return;
        IntPtr document = OpenTextDocument();
        if (document == IntPtr.Zero) return;
        try
        {
            using var graphics = dc == IntPtr.Zero ? Graphics.FromHwnd(Handle) : Graphics.FromHdc(dc);
            var open = TextDocumentMethod<OpenTextRange>(document, TextDocumentRangeSlot);
            using var fill = new SolidBrush(DraftPalette.Current.CodeBlockPaper);
            using var edge = new Pen(DraftPalette.Blend(DraftPalette.Current.CodeBlockPaper, ForeColor, 0.12));
            float labelSize = Math.Max(8f, Font.SizeInPoints * ZoomFactor * 0.66f);
            using var label = new Font("Consolas", labelSize);
            for (; index < codeBlocks.Count && codeBlocks[index].Start <= last; index++)
            {
                var block = codeBlocks[index];
                int openingBreak = block.BodyStart > block.Start && lastDocument[block.BodyStart - 1] == '\n'
                    ? block.BodyStart - 1 : block.BodyStart;
                if (!TryLineEdge(openingBreak, bottom: false, out int top)) continue;
                if (!(block.End < lastDocument.Length && TryLineEdge(block.End + 1, bottom: false, out int bottom)) &&
                    !TryLineEdge(block.End, bottom: true, out bottom)) continue;
                if (bottom <= top) continue;

                var bounds = Rectangle.FromLTRB(margin, top, right, bottom);
                var visible = Rectangle.Intersect(bounds, viewport);
                if (visible.Width <= 0 || visible.Height <= 0) continue;
                PaintPaperSurface(graphics, bounds, visible, fill, CodePixels(6), edge);

                if (block.Language.Length == 0 || block.BodyStart <= openingBreak ||
                    !TryLineEdge(block.BodyStart, bottom: false, out int bodyTop) || bodyTop <= top) continue;
                int inset = (int)Math.Round(CodeInsetTwips * DeviceDpi * ZoomFactor / 1440);
                var labelBounds = new Rectangle(margin + inset, top, Math.Max(0, right - margin - inset * 2), bodyTop - top);
                if (!viewport.IntersectsWith(labelBounds)) continue;
                var state = graphics.Save();
                try
                {
                    graphics.SetClip(viewport, CombineMode.Intersect);
                    TextRenderer.DrawText(graphics, block.Language, label, labelBounds, DraftPalette.Current.SecondaryInk,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping);
                }
                finally { graphics.Restore(state); }
            }

            bool TryLineEdge(int position, bool bottom, out int y)
            {
                y = 0;
                if (open(document, position, position, out var range) < 0 || range == IntPtr.Zero) return false;
                try
                {
                    const int client = 256, allowOffClient = 512, start = 32, lower = 8;
                    var getPoint = TextDocumentMethod<GetRangePoint>(range, TextRangePointSlot);
                    return getPoint(range, client | allowOffClient | start | (bottom ? lower : 0), out _, out y) >= 0;
                }
                finally { Marshal.Release(range); }
            }
        }
        finally { Marshal.Release(document); }
    }

    private void PaintInlineCode(IntPtr dc, Rectangle dirty)
    {
        int left = EditorMargin(ZoomFactor);
        int right = NativeTextClientWidth - left - previewMargin;
        Rectangle viewport = Rectangle.Intersect(Rectangle.FromLTRB(Math.Max(0, left - CodePixels(5)), 0, right,
            ClientSize.Height), dirty);
        if (viewport.Width <= 0 || viewport.Height <= 0) return;

        int first = GetCharIndexFromPosition(new Point(left, viewport.Top));
        int last = GetCharIndexFromPosition(new Point(right - 1, viewport.Bottom - 1));
        int firstRow = GetLineFromCharIndex(first);
        int lastRow = GetLineFromCharIndex(last);
        if (firstRow < 0 || lastRow < firstRow) return;
        int firstLine = LineStart(lastDocument, first);
        IntPtr document = IntPtr.Zero;
        Graphics graphics = null;
        using var fill = new SolidBrush(DraftPalette.Current.CodePaper);
        try
        {
            for (int offset = firstLine; offset <= last && offset < lastDocument.Length;)
            {
                if (CodeBlockAt(offset) is { } block)
                {
                    offset = block.End + 1;
                    continue;
                }
                int end = LineEnd(lastDocument, offset);
                if (TableAt(offset) == null && lastDocument.AsSpan(offset, end - offset).Contains('`'))
                {
                    foreach (var run in NestedInlineRuns(MaskMath(lastDocument[offset..end], offset), 0))
                    {
                        if (run.Kind != "code") continue;
                        int start = offset + run.BodyStart;
                        int stop = offset + run.BodyEnd;
                        int fromRow = Math.Max(firstRow, GetLineFromCharIndex(start));
                        int lastRunRow = GetLineFromCharIndex(stop - 1);
                        int toRow = Math.Min(lastRow, lastRunRow);
                        if (fromRow > toRow) continue;
                        if (document == IntPtr.Zero)
                        {
                            document = OpenTextDocument();
                            if (document == IntPtr.Zero) return;
                            graphics = dc == IntPtr.Zero ? Graphics.FromHwnd(Handle) : Graphics.FromHdc(dc);
                        }
                        var open = TextDocumentMethod<OpenTextRange>(document, TextDocumentRangeSlot);
                        for (int row = fromRow; row <= toRow; row++)
                        {
                            int next = row == lastRunRow ? stop : GetFirstCharIndexFromLine(row + 1);
                            int begin = Math.Max(start, GetFirstCharIndexFromLine(row));
                            int rowEnd = Math.Min(stop, next);
                            if (begin >= rowEnd || open(document, begin, rowEnd, out IntPtr range) < 0 || range == IntPtr.Zero) continue;
                            Rectangle cell;
                            try { cell = EmojiBounds(range); }
                            finally { Marshal.Release(range); }
                            if (cell.IsEmpty) continue;

                            int vertical = Math.Max(0, (cell.Height - (int)Math.Ceiling(CodeTextHeight * DeviceDpi * ZoomFactor / 1440 * 1.30)) / 2);
                            Rectangle badge = Rectangle.Inflate(cell, CodePixels(4), -vertical);
                            Rectangle visible = Rectangle.Intersect(viewport, badge);
                            if (visible.Width > 0 && visible.Height > 0)
                                PaintPaperSurface(graphics, badge, visible, fill, CodePixels(5));
                        }
                    }
                }
                offset = end + 1;
            }
        }
        finally
        {
            graphics?.Dispose();
            if (document != IntPtr.Zero) Marshal.Release(document);
        }
    }

    private int CodePixels(int size) => Math.Max(2, (int)Math.Round(size * DeviceDpi * ZoomFactor / 96));

    private void PaintPaperSurface(Graphics graphics, Rectangle bounds, Rectangle visible, Brush fill, int radius, Pen edge = null)
    {
        // Keep the native glyphs and native selection colors. Only the editor-paper pixels are transparent.
        using var frame = new Bitmap(visible.Width, visible.Height, PixelFormat.Format32bppRgb);
        using var saved = Graphics.FromImage(frame);
        IntPtr savedDc = saved.GetHdc();
        try
        {
            IntPtr dc = graphics.GetHdc();
            try
            {
                if (!BitBlt(savedDc, 0, 0, visible.Width, visible.Height, dc, visible.X, visible.Y, CopyPixels)) return;
            }
            finally { graphics.ReleaseHdc(dc); }

            var state = graphics.Save();
            try
            {
                graphics.SetClip(visible, CombineMode.Intersect);
                int corner = Math.Min(radius * 2, Math.Min(bounds.Width - 1, bounds.Height - 1));
                if (corner > 0)
                {
                    using var shape = new GraphicsPath();
                    shape.AddArc(bounds.Left, bounds.Top, corner, corner, 180, 90);
                    shape.AddArc(bounds.Right - 1 - corner, bounds.Top, corner, corner, 270, 90);
                    shape.AddArc(bounds.Right - 1 - corner, bounds.Bottom - 1 - corner, corner, corner, 0, 90);
                    shape.AddArc(bounds.Left, bounds.Bottom - 1 - corner, corner, corner, 90, 90);
                    shape.CloseFigure();
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.FillPath(fill, shape);
                    if (edge != null) graphics.DrawPath(edge, shape);
                }
                else graphics.FillRectangle(fill, visible);
            }
            finally { graphics.Restore(state); }

            dc = graphics.GetHdc();
            try
            {
                int paper = GetPixel(dc, 0, visible.Top);
                TransparentBlt(dc, visible.X, visible.Y, visible.Width, visible.Height, savedDc, 0, 0,
                    visible.Width, visible.Height, paper >= 0 && visible.X > 0 ? paper : ColorTranslator.ToWin32(BackColor));
            }
            finally { graphics.ReleaseHdc(dc); }
        }
        finally { saved.ReleaseHdc(savedDc); }
    }

    internal Bitmap CaptureWritingFrame(bool fromScrollBuffer = false)
    {
        var image = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppRgb);
        using var graphics = Graphics.FromImage(image);
        if (fromScrollBuffer)
        {
            IntPtr dc = graphics.GetHdc();
            try { PresentMotionFrame(dc); }
            finally { graphics.ReleaseHdc(dc); }
        }
        else DrawWritingFrame(graphics);
        return image;
    }

    private void DrawWritingFrame(Graphics graphics, IntPtr window = default)
    {
        if (!IsHandleCreated || Disposing || exiting) return;
        if (window == IntPtr.Zero) window = Handle;
        graphics.Clear(BackColor);
        IntPtr dc = graphics.GetHdc();
        try { SendMessage(window, 0x0318, dc, new IntPtr(4)); } // WM_PRINTCLIENT / PRF_CLIENT
        finally { graphics.ReleaseHdc(dc); }
    }
}
