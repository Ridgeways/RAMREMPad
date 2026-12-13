using System;
using System.Buffers;
using System.Collections.Generic;

internal enum DraftColumnAlignment { Left, Center, Right }
internal readonly record struct DraftTableCell(int Start, int End);
internal sealed record DraftTableRow(int Start, int End, DraftTableCell[] Cells);

// Absolute UTF-16 offsets in the source. Row and separator ends exclude line breaks.
internal sealed class DraftTable
{
    internal int Start => Rows[0].Start;
    internal int End => Rows.Length == 1 ? SeparatorEnd : Rows[^1].End;
    internal int SeparatorStart { get; private init; }
    internal int SeparatorEnd { get; private init; }
    internal DraftTableRow[] Rows { get; private init; }
    internal DraftColumnAlignment[] Alignment { get; private init; }

    private static readonly SearchValues<char> SeparatorChars = SearchValues.Create("-:| \t");

    internal static List<DraftTable> Parse(string document, IReadOnlyList<DraftCodeBlock> codeBlocks,
        IReadOnlyList<DraftMathSpan> math)
    {
        var tables = new List<DraftTable>();
        if (!document.Contains('|')) return tables;

        int codeIndex = 0, mathIndex = 0;
        for (int cursor = 0; cursor < document.Length;)
        {
            int headerStart = cursor;
            int headerEnd = LineEnd(document, cursor, out cursor);
            if (cursor == document.Length) break;
            int separatorStart = cursor;
            int separatorEnd = LineEnd(document, separatorStart, out int bodyStart);
            var line = document.AsSpan(separatorStart, separatorEnd - separatorStart);
            // Test the delimiter first. Ordinary prose never needs to be split into cells.
            if (!line.Contains('-') || line.IndexOfAnyExcept(SeparatorChars) >= 0 ||
                !InProse(headerStart, separatorEnd)) continue;
            var header = ReadRow(document, headerStart, headerEnd, math, mathIndex, allowBare: line.Contains('|'));
            if (header == null) continue;
            var separator = ReadRow(document, separatorStart, separatorEnd, Array.Empty<DraftMathSpan>(), 0, allowBare: true);
            if (separator == null || header.Cells.Length != separator.Cells.Length) continue;
            var alignment = ReadAlignment(document, separator.Cells);
            if (alignment == null) continue;

            var rows = new List<DraftTableRow> { header };
            cursor = bodyStart;
            while (cursor < document.Length)
            {
                int end = LineEnd(document, cursor, out int next);
                if (!InProse(cursor, end)) break;
                // A bare paragraph or a wider row may start a different block. Never
                // hide its text in a cell outside this table's column range.
                var row = ReadRow(document, cursor, end, math, mathIndex, allowBare: false);
                if (row == null || row.Cells.Length > alignment.Length) break;
                rows.Add(row);
                cursor = next;
            }
            tables.Add(new DraftTable
            {
                SeparatorStart = separatorStart, SeparatorEnd = separatorEnd,
                Rows = rows.ToArray(), Alignment = alignment
            });
        }
        return tables;

        bool InProse(int start, int end)
        {
            while (codeIndex < codeBlocks.Count && codeBlocks[codeIndex].End <= start) codeIndex++;
            while (mathIndex < math.Count && math[mathIndex].End <= start) mathIndex++;
            return (codeIndex == codeBlocks.Count || codeBlocks[codeIndex].Start >= end) &&
                (mathIndex == math.Count || math[mathIndex].Start >= start);
        }
    }

    private static int LineEnd(string document, int start, out int next)
    {
        int newline = document.IndexOf('\n', start);
        int end = newline < 0 ? document.Length : newline;
        next = newline < 0 ? end : end + 1;
        return end > start && document[end - 1] == '\r' ? end - 1 : end;
    }

    private static DraftColumnAlignment[] ReadAlignment(string document, DraftTableCell[] cells)
    {
        var alignment = new DraftColumnAlignment[cells.Length];
        for (int i = 0; i < cells.Length; i++)
        {
            var cell = cells[i];
            var token = document.AsSpan(cell.Start, cell.End - cell.Start);
            bool left = !token.IsEmpty && token[0] == ':';
            if (left) token = token[1..];
            bool right = !token.IsEmpty && token[^1] == ':';
            if (right) token = token[..^1];
            if (token.IsEmpty || token.IndexOfAnyExcept('-') >= 0) return null;
            alignment[i] = !right ? DraftColumnAlignment.Left :
                left ? DraftColumnAlignment.Center : DraftColumnAlignment.Right;
        }
        return alignment;
    }

    private static DraftTableRow ReadRow(string source, int start, int end,
        IReadOnlyList<DraftMathSpan> math, int mathIndex, bool allowBare)
    {
        int first = start, last = end;
        while (first < last && source[first] == ' ') first++;
        while (last > first && source[last - 1] is ' ' or '\t') last--;
        if (first == last || first - start >= 4 || source[first] == '\t') return null;
        if (!allowBare && !source.AsSpan(first, last - first).Contains('|')) return null;
        bool hasPipe = source[first] == '|';
        if (hasPipe && ++first == last) return null;
        var cells = new List<DraftTableCell>();
        for (int i = first; i < last;)
        {
            if (mathIndex < math.Count && math[mathIndex].Start == i)
            {
                i = math[mathIndex++].End;
                if (i > end) return null;
                continue;
            }
            if (source[i] == '\\') { i += 2; continue; }
            if (source[i] == '`')
            {
                i = DraftMath.SkipCode(source.AsSpan(0, last), i);
                continue;
            }
            if (source[i] == '|')
            {
                hasPipe = true;
                cells.Add(Cell(source, first, i));
                first = i + 1;
            }
            i++;
        }
        if (!hasPipe && !allowBare) return null;
        if (first < last) cells.Add(Cell(source, first, last));
        return new DraftTableRow(start, end, cells.ToArray());
    }

    private static DraftTableCell Cell(string source, int start, int end)
    {
        int left = start, right = end;
        while (left < right && source[left] is ' ' or '\t') left++;
        if (left == end)
        {
            int middle = start + (end - start) / 2;
            return new DraftTableCell(middle, middle);
        }
        while (source[right - 1] is ' ' or '\t') right--;
        return new DraftTableCell(left, right);
    }

    internal static void Verify(Action<bool, string> require)
    {
        static List<DraftTable> Tables(string text)
        {
            var code = DraftCodeBlock.Parse(text);
            return Parse(text, code, DraftMath.Parse(text, code));
        }

        const string source = "🙂\r\n  | 甲 | 乙 | 丙 |\r\n| :-- | :-: | --: |\r\n一 |    | 三\r\n|四|五|\r\n后文";
        var tables = Tables(source);
        require(tables.Count == 1 && tables[0].Rows.Length == 3, "表格缺列或相邻正文的范围不正确");
        var table = tables[0];
        require(table.Start == source.IndexOf("  |", StringComparison.Ordinal) &&
            source[table.Start..table.Rows[0].End] == "  | 甲 | 乙 | 丙 |" &&
            source[table.SeparatorStart..table.SeparatorEnd] == "| :-- | :-: | --: |" &&
            source[table.Rows[2].Start..table.End] == "|四|五|" && table.Rows[2].Cells.Length == 2 &&
            table.Alignment is [DraftColumnAlignment.Left, DraftColumnAlignment.Center, DraftColumnAlignment.Right],
            "表格的行边界、列对齐或源码偏移不正确");
        int middle = source.IndexOf("    ", StringComparison.Ordinal) + 2;
        require(table.Rows[1].Cells[1] == new DraftTableCell(middle, middle), "空单元格未落在空白中间");

        const string inline = "甲 | 乙\n--- | ---\n左\\|右 | `a|b`\n$|x|$ | \\(a|b\\)\n``a`|b`` | 尾\n甲\\\\|乙";
        var rows = Tables(inline)[0].Rows;
        string Text(DraftTableCell cell) => inline[cell.Start..cell.End];
        require(rows.Length == 5 && Text(rows[1].Cells[0]) == @"左\|右" && Text(rows[1].Cells[1]) == "`a|b`" &&
            Text(rows[2].Cells[0]) == "$|x|$" && Text(rows[2].Cells[1]) == @"\(a|b\)" &&
            Text(rows[3].Cells[0]) == "``a`|b``" && Text(rows[4].Cells[0]) == @"甲\\", "转义、行内代码或公式里的管道误分列");

        tables = Tables("| 甲 |\n---\n\n乙\n| - |\n| 丙 |\n甲|乙|丙\n后文");
        require(tables.Count == 2 && tables[0].Rows.Length == 1 && tables[0].End == tables[0].SeparatorEnd &&
            tables[1].Rows.Length == 2 && tables[1].Alignment.Length == 1, "单列或仅表头的表格越界");
        require(Tables("~~~\n甲|乙\n-|-\n~~~\n$$\n甲|乙\n-|-\n$$\n甲|乙\n-|:-:\n").Count == 1 &&
            Tables("甲\n---\n\n甲|乙\n-||-\n\n甲|乙\n--|:").Count == 0 &&
            Tables("甲\n---").Count == 0, "代码块、数学块或无效的分隔行被识别为表格");
    }
}
