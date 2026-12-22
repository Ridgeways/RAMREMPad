using System;
using System.Drawing;

public sealed partial class TrialDocumentEditor
{
    private bool hasQuotes;

    // The input can be either one line or the remaining document. Consume at
    // most one separator, leaving any further indentation inside the quote.
    internal static int QuotePrefixLength(ReadOnlySpan<char> line, bool allowEmpty = false)
    {
        int i = 0;
        while (i < 3 && i < line.Length && line[i] == ' ') i++;
        if (i == line.Length || line[i] != '>') return 0;
        i++;
        // Keep a lone '>' editable. Both "> text" and ">text" start quotes.
        if (i == line.Length || line[i] is '\r' or '\n') return allowEmpty ? i : 0;
        return line[i] is ' ' or '\t' ? i + 1 : i;
    }

    // A bare marker inside a quote separates its paragraphs. Outside a
    // quoted passage it stays visible until space or content follows.
    internal static int QuotePrefixAt(string source, int start, string maskedLine = null)
    {
        var line = maskedLine == null ? source.AsSpan(start) : maskedLine.AsSpan();
        int length = QuotePrefixLength(line, true);
        if (!BareMarker(line, length)) return length;
        int end = start + length;
        return start > 0 && end < source.Length && QuotePrefixLength(source.AsSpan(end + 1), true) > 0 &&
            QuotePrefixLength(source.AsSpan(LineStart(source, start - 1)), true) > 0 ? length : 0;
    }

    private static bool BareMarker(ReadOnlySpan<char> line) => BareMarker(line, QuotePrefixLength(line, true));

    private static bool BareMarker(ReadOnlySpan<char> line, int length) =>
        length > 0 && line[length - 1] == '>' && (line.Length == length || line[length] is '\r' or '\n');

    internal (int Start, int Length, string Text, int Caret)? QuoteBackspace()
    {
        if (!IsRendered || SelectionLength != 0) return null;
        string source = lastDocument;
        int caret = SelectionStart;
        if (caret > 0 && source[caret - 1] is not ('\n' or ' ' or '\t') &&
            Array.IndexOf(MarkdownMarkers, source[caret - 1]) < 0) return null;
        int start = LineStart(source, caret);
        int prefix = QuotePrefixAt(source, start);
        if (prefix == 0 || IsLiteralPosition(start)) return null;

        int body = start + prefix;
        int visible = FirstBodyCharacter(start, prefix);
        if (caret > visible) return null;

        int marker = source.IndexOf('>', start, prefix);
        // Typing '>' immediately before an existing space leaves it on
        // the right of the caret. Keep it as well as the original indent.
        int end = caret == marker + 1 ? caret : body;
        string keep = source[start..visible].Remove(marker - start, end - marker);
        return (start, visible - start, keep, marker + Math.Max(0, caret - body));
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
        bool Quoted(int line) => QuotePrefixAt(source, line) > 0 && !IsLiteralPosition(line);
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
