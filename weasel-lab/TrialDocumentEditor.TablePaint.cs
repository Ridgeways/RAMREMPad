using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    private readonly Dictionary<DraftTable, (int Left, int Right, int Em, int[] Edges)> tableWidths = new();

    private bool PreviewBlock(int start, int end, int selected, int length) =>
        editingBlock != start && (length == 0 || selected >= end || selected + length <= start);

    internal int AfterBlockLine(int end)
    {
        if (end < lastDocument.Length) return GetPositionFromSourceIndex(end + 1).Y;
        return TryGetDocumentLineBottom(end, out int bottom)
            ? bottom : GetPositionFromSourceIndex(end).Y + WritingLineHeight;
    }

    private int TableRowBottom(DraftTable table, int index) => index + 1 < table.Rows.Length
        ? GetPositionFromSourceIndex(table.Rows[index + 1].Start).Y : AfterBlockLine(table.End);

    internal string TableCellText(DraftTableCell cell)
    {
        string text = lastDocument[cell.Start..cell.End];
        if (mathSpans.Count == 0) return text.Replace(@"\|", "|");
        // A single cell can mix Markdown escapes and literal TeX norm bars.
        StringBuilder result = null;
        int copied = 0;
        for (int i = text.IndexOf(@"\|", StringComparison.Ordinal); i >= 0;
            i = text.IndexOf(@"\|", i + 2, StringComparison.Ordinal))
        {
            if (InMath(cell.Start + i)) continue;
            (result ??= new StringBuilder(text.Length)).Append(text, copied, i - copied);
            copied = i + 1;
        }
        return result == null ? text : result.Append(text, copied, text.Length - copied).ToString();
    }

    // Share the exact same visibility and boundaries between painting and hit testing.
    // Give short columns a readable minimum, then share extra room by content.
    private int[] PreviewTableEdges(DraftTable table, int selected, int length)
    {
        if (!PreviewBlock(table.Start, table.End, selected, length)) return null;
        int left = EditorMargin(ZoomFactor);
        int right = Math.Max(left, NativeTextClientWidth - left - previewMargin);
        if (right - left < (long)table.Alignment.Length * CodePixels(18)) return null;
        int em = WritingLineHeight;
        if (tableWidths.TryGetValue(table, out var cached) &&
            (cached.Left, cached.Right, cached.Em) == (left, right, em)) return cached.Edges;
        int n = table.Alignment.Length;
        var weights = new double[n];
        double total = 0;
        foreach (var row in table.Rows)
        {
            for (int i = 0; i < row.Cells.Length; i++)
            {
                var cell = row.Cells[i];
                double units = 0;
                for (int p = cell.Start; p < cell.End && units < 64; p++)
                    units += lastDocument[p] < 128 ? 0.5 : 1;
                weights[i] = Math.Max(weights[i], units);
            }
        }
        for (int i = 0; i < n; i++) total += weights[i];
        double width = right - left;
        double baseline = Math.Min(width / n, em * 3.0);
        double extra = Math.Min(width - baseline * n, total * em * 0.65);
        double column = (width - extra) / n;
        var edges = new int[n + 1];
        double x = left;
        for (int i = 0; i < n; i++)
        {
            edges[i] = (int)Math.Round(x);
            x += column + (total > 0 ? extra * weights[i] / total : 0);
        }
        edges[n] = right;
        tableWidths[table] = (left, right, em, edges);
        return edges;
    }

    private void PaintMarkdownBlocks(IntPtr dc, Rectangle dirty)
    {
        if (dirty.Width <= 0 || dirty.Height <= 0 || lastDocument.Length == 0) return;
        int left = EditorMargin(ZoomFactor);
        int right = NativeTextClientWidth - previewMargin - left;
        if (right <= left) return;
        int first = GetCharIndexFromPosition(new Point(left, dirty.Top));
        int last = GetCharIndexFromPosition(new Point(right - 1, dirty.Bottom - 1));
        int selected = SelectionStart, length = SelectionLength;
        var palette = DraftPalette.Current;
        int stroke = Math.Max(1, (int)Math.Round(DeviceDpi * ZoomFactor / 120));
        using var graphics = Graphics.FromHdc(dc);
        graphics.IntersectClip(dirty);
        using var paper = new SolidBrush(BackColor);
        using var border = new SolidBrush(DraftPalette.Blend(BackColor, ForeColor, palette.IsDark ? 0.27 : 0.17));
        using var head = new SolidBrush(DraftPalette.Blend(BackColor, palette.LocalSignal, palette.IsDark ? 0.16 : 0.12));
        Font regular = null, bold = null;
        try
        {
            for (int line = LineStart(lastDocument, first); line <= last && line < lastDocument.Length;)
            {
                if (TableAt(line) is { } table)
                {
                    if (PreviewTableEdges(table, selected, length) is { } edges)
                    {
                        int index = FindRow(table, line);
                        int top = GetPositionFromSourceIndex(table.Rows[index].Start).Y;
                        for (; index < table.Rows.Length && top < dirty.Bottom; index++)
                        {
                            int bottom = TableRowBottom(table, index);
                            if (bottom > dirty.Top && bottom > top) PaintRow(table, index, top, bottom, edges);
                            top = bottom;
                        }
                    }
                    line = table.End + 1;
                    continue;
                }
                int end = LineEnd(lastDocument, line);
                if (imageLines.TryGetValue(line, out var image))
                    PaintImageLine(graphics, paper, image, line, selected, length);
                else if (RuleAt(line, end) && PreviewBlock(line, end, selected, length))
                {
                    int top = GetPositionFromSourceIndex(line).Y;
                    int bottom = AfterBlockLine(end);
                    if (bottom > top)
                    {
                        graphics.FillRectangle(paper, left - stroke, top, right - left + stroke * 2, bottom - top);
                        graphics.FillRectangle(border, left, top + (bottom - top - stroke) / 2, right - left, stroke);
                    }
                }
                line = end + 1;
            }
        }
        finally { regular?.Dispose(); bold?.Dispose(); }

        void PaintRow(DraftTable table, int row, int top, int bottom, int[] edges)
        {
            int height = bottom - top;
            int padding = CodePixels(10);
            graphics.FillRectangle(paper, left - stroke, top, right - left + stroke * 2, height);
            if (row == 0) graphics.FillRectangle(head, left, top, right - left, height);
            graphics.FillRectangle(border, left, top, right - left, stroke);
            if (row == table.Rows.Length - 1)
                graphics.FillRectangle(border, left, bottom - stroke, right - left, stroke);
            foreach (int edge in edges)
                graphics.FillRectangle(border, Math.Min(edge, right - stroke), top, stroke, height);

            var cells = table.Rows[row].Cells;
            for (int c = 0; c < cells.Length; c++)
            {
                var cell = cells[c];
                if (cell.Start == cell.End) continue;
                int width = edges[c + 1] - edges[c];
                int pad = Math.Min(padding, width / 6);
                var box = new Rectangle(edges[c] + pad, top + stroke, width - 2 * pad, height - 2 * stroke);
                if (box.Width <= 0 || box.Height <= 0 || !dirty.IntersectsWith(box)) continue;
                float size = Font.SizeInPoints * ZoomFactor * 0.94f;
                var font = row == 0 ? bold ??= new Font(Font.FontFamily, size, FontStyle.Bold)
                    : regular ??= new Font(Font.FontFamily, size);
                string text = TableCellText(cell);
                var flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.PreserveGraphicsTranslateTransform;
                flags |= table.Alignment[c] switch
                {
                    DraftColumnAlignment.Center => TextFormatFlags.HorizontalCenter,
                    DraftColumnAlignment.Right => TextFormatFlags.Right,
                    _ => TextFormatFlags.Left
                };
                if (box.Height >= 2 * font.Height && text.Length * font.Height > box.Width)
                {
                    flags |= TextFormatFlags.WordBreak;
                    int used = TextRenderer.MeasureText(graphics, text, font, box.Size, flags).Height;
                    if (used < box.Height)
                    {
                        int shift = (box.Height - used) / 2;
                        box.Y += shift;
                        box.Height -= shift;
                    }
                }
                else flags |= TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
                TextRenderer.DrawText(graphics, text, font, box, ForeColor, flags);
            }
        }
    }
}
