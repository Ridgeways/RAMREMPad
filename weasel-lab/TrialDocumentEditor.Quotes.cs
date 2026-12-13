using System;
using System.Drawing;

public sealed partial class TrialDocumentEditor
{
    private bool hasQuotes;

    // The input can be either one line or the remaining document. Consume at
    // most one separator, leaving any further indentation inside the quote.
    internal static int QuotePrefixLength(ReadOnlySpan<char> line)
    {
        int i = 0;
        while (i < 3 && i < line.Length && line[i] == ' ') i++;
        if (i == line.Length || line[i] != '>') return 0;
        i++;
        return i < line.Length && line[i] is ' ' or '\t' ? i + 1 : i;
    }

    private void PaintQuotes(IntPtr dc, Rectangle dirty)
    {
        int x = EditorMargin(ZoomFactor);
        var clip = Rectangle.Intersect(dirty, new Rectangle(x, 0, CodePixels(3), ClientSize.Height));
        string source = lastDocument;
        if (clip.Width <= 0 || clip.Height <= 0 || source.Length == 0) return;

        int first = GetCharIndexFromPosition(new Point(x, clip.Top));
        int last = GetCharIndexFromPosition(new Point(x, clip.Bottom - 1));
        int start = LineStart(source, first);
        bool Quoted(int line) => QuotePrefixLength(source.AsSpan(line)) > 0 && !IsLiteralPosition(line);
        Graphics graphics = null;
        var palette = DraftPalette.Current;
        using var brush = new SolidBrush(DraftPalette.Blend(palette.Paper, palette.Accent, 0.46));
        try
        {
            // Consecutive source lines share one rule. Use native line edges so
            // soft wraps and partially exposed strips meet at the same pixel.
            while (start <= last && start < source.Length)
            {
                int end = LineEnd(source, start);
                if (Quoted(start))
                {
                    bool continued = start > 0 && Quoted(LineStart(source, start - 1));
                    while (end + 1 <= last && Quoted(end + 1)) end = LineEnd(source, end + 1);
                    int inset = CodePixels(3);
                    int top = GetPositionFromSourceIndex(start).Y + (continued ? 0 : inset);
                    int bottom;
                    if (end < source.Length) bottom = GetPositionFromSourceIndex(end + 1).Y;
                    else if (!TryGetDocumentLineBottom(end, out bottom))
                        bottom = GetPositionFromSourceIndex(end).Y + WritingLineHeight;
                    if (end == source.Length || !Quoted(end + 1)) bottom -= inset;
                    top = Math.Max(clip.Top, top);
                    bottom = Math.Min(clip.Bottom, bottom);
                    if (top < bottom)
                    {
                        graphics ??= dc == IntPtr.Zero ? Graphics.FromHwnd(Handle) : Graphics.FromHdc(dc);
                        graphics.FillRectangle(brush, clip.Left, top, clip.Width, bottom - top);
                    }
                }
                start = end + 1;
            }
        }
        finally { graphics?.Dispose(); }
    }
}
