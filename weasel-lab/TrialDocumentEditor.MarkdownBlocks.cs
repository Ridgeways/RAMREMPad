using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    private List<DraftMathSpan> mathSpans = new();
    private List<DraftTable> tables = new();
    private int editingBlock = -1;
    private bool hadBlockSelection;
    private bool hasRules;
    private bool HasBlockPreview => IsRendered && (hasRules || tables.Count != 0 || imageLines.Count != 0);

    private int FirstMathAfter(int position)
    {
        int low = 0, high = mathSpans.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (mathSpans[mid].End <= position) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    internal bool InMath(int position)
    {
        int i = FirstMathAfter(position);
        return i < mathSpans.Count && mathSpans[i].Start <= position;
    }

    // Keep every UTF-16 offset intact so the inline parser and selection
    // commands can still operate on the same line outside the delimiters.
    internal string MaskMath(string line, int offset)
    {
        int index = FirstMathAfter(offset);
        int end = offset + line.Length;
        if (index == mathSpans.Count || mathSpans[index].Start >= end) return line;
        char[] masked = line.ToCharArray();
        while (index < mathSpans.Count && mathSpans[index].Start < end)
        {
            var span = mathSpans[index++];
            int start = Math.Max(offset, span.Start);
            Array.Fill(masked, '\ufffc', start - offset, Math.Min(span.End, end) - start);
        }
        return new string(masked);
    }

    private DraftTable TableAt(int position)
    {
        int low = 0, high = tables.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (tables[mid].End < position) low = mid + 1;
            else high = mid;
        }
        return low < tables.Count && tables[low].Start <= position ? tables[low] : null;
    }

    internal bool InTable(int position) => TableAt(position) != null;

    internal bool IsLiteralPosition(int position) =>
        IsCodeBlockPosition(position) || InMath(position) || InTable(position) ||
        (imageLines.Count != 0 && (uint)position <= (uint)lastDocument.Length &&
            imageLines.ContainsKey(LineStart(lastDocument, position)));

    // Inserting or removing a closing delimiter can change the interpretation
    // of earlier lines as well. Invalidate the old and new spans together.
    private (int start, int end) ExpandBlockEdit((int start, int end) lines,
        List<DraftMathSpan> oldMath, List<DraftTable> oldTables, int start, int oldEnd, int delta)
    {
        if (oldMath.Count + mathSpans.Count + tables.Count + oldTables.Count == 0) return lines;
        int first = lines.start, last = lines.end;
        foreach (var span in oldMath)
            if (span.End >= start && span.Start <= oldEnd) Include(span.Start, span.End + delta);
        foreach (var span in mathSpans)
            if (span.End >= start && span.Start <= oldEnd + delta) Include(span.Start, span.End);
        // A change in the table count already forces a full refresh. For an
        // ordinary cell edit the native paragraph spacing outside the changed
        // lines stays the same, even if column widths need to be recomputed.
        for (int i = 0; i < tables.Count; i++)
        {
            var before = oldTables[i];
            var after = tables[i];
            if (before.Start == after.Start && start >= before.Start && oldEnd <= before.End &&
                after.End == before.End + delta &&
                ((start > before.SeparatorEnd && after.SeparatorEnd == before.SeparatorEnd) ||
                 (oldEnd < before.SeparatorStart && after.SeparatorStart == before.SeparatorStart + delta)))
                continue;
            if (before.End >= start && before.Start <= oldEnd) Include(before.Start, before.End + delta);
            if (after.End >= start && after.Start <= oldEnd + delta) Include(after.Start, after.End);
        }
        return (first, last);

        void Include(int a, int b)
        {
            if (a < first) first = LineStart(lastDocument, a);
            if (b > last) last = LineEnd(lastDocument, b);
        }
    }

    private static bool IsRule(ReadOnlySpan<char> line)
    {
        int i = 0;
        while (i < line.Length && i < 3 && line[i] == ' ') i++;
        if (line.Length - i < 3 || line[i] is not ('*' or '-' or '_')) return false;
        char marker = line[i];
        int count = 0;
        for (; i < line.Length; i++)
            if (line[i] == marker) count++;
            else if (line[i] is not (' ' or '\t')) return false;
        return count >= 3;
    }

    private bool RuleAt(int line, int end) => hasRules &&
        IsRule(lastDocument.AsSpan(line, end - line)) && !IsLiteralPosition(line);

    private void UpdateBlockEditing()
    {
        if (replacingDocument || (!hasRules && tables.Count == 0 && imageLines.Count == 0)) return;
        bool selected = SelectionLength != 0;
        bool selectionChanged = selected || hadBlockSelection;
        hadBlockSelection = selected;
        if (!IsRendered) return;
        int caret = SelectionStart;
        int next = TableAt(caret)?.Start ?? -1;
        if (next < 0 && hasRules && caret <= lastDocument.Length)
        {
            int line = LineStart(lastDocument, caret);
            int end = LineEnd(lastDocument, line);
            if ((selected || (caret > line && caret < end)) && RuleAt(line, end)) next = line;
        }
        if (caret == 0 && lastCaret == 0 && !selected && editingBlock < 0) next = -1;
        if (next == editingBlock && !selectionChanged) return;
        editingBlock = next;
        // RichEdit only invalidates the changed selection. A selection crossing
        // a block boundary changes whether the complete block is painted.
        Invalidate();
    }

    internal bool EndBlockEdit()
    {
        if (!HasBlockPreview || editingBlock < 0) return false;
        if (SelectionLength > 0) SetSourceSelection(SelectionStart + SelectionLength, 0);
        editingBlock = -1;
        motionViewport = null;
        Invalidate();
        return true;
    }

    internal bool MoveTableCell(bool backwards)
    {
        if (!IsRendered) return false;
        int caret = SelectionStart;
        if (TableAt(caret) is not { } table) return false;
        if (!backwards && caret == table.Start && SelectionLength == 0)
        {
            SelectTableCell(table, 0, 0);
            RevealWritingCaret();
            return true;
        }
        var rows = table.Rows;
        int row = FindRow(table, caret);
        int column = 0;
        var cells = rows[row].Cells;
        while (column + 1 < cells.Length && caret > cells[column].End) column++;
        if (backwards)
        {
            if (--column < 0 && --row >= 0) column = rows[row].Cells.Length - 1;
        }
        else if (++column >= cells.Length)
        {
            row++;
            column = 0;
        }
        if (row >= 0 && row < rows.Length) SelectTableCell(table, row, column);
        else
        {
            int edge = backwards ? table.Start : table.End;
            int target = edge;
            if (backwards)
                while (target > 0 && lastDocument[target - 1] == '\n') target--;
            else
                while (target < lastDocument.Length && lastDocument[target] == '\n') target++;
            SetSourceSelection(target, 0);
            EndBlockEdit();
        }
        RevealWritingCaret();
        return true;
    }

    private static int FindRow(DraftTable table, int position)
    {
        int low = 0, high = table.Rows.Length;
        while (low + 1 < high)
        {
            int mid = (low + high) / 2;
            if (table.Rows[mid].Start <= position) low = mid;
            else high = mid;
        }
        return low;
    }

    private void SelectTableCell(DraftTable table, int row, int column)
    {
        var cells = table.Rows[row].Cells;
        editingBlock = table.Start;
        if (column >= cells.Length) SetSourceSelection(table.Rows[row].End, 0);
        else
        {
            var cell = cells[column];
            SetSourceSelection(cell.Start, cell.End - cell.Start);
        }
        motionViewport = null;
        Invalidate();
    }

    private bool BeginBlockEdit(Point point)
    {
        if (lastDocument.Length == 0 || TextLength != lastDocument.Length || !ClientRectangle.Contains(point)) return false;
        int hit = GetCharIndexFromPosition(point);
        int line = LineStart(lastDocument, hit);
        int end = LineEnd(lastDocument, line);
        if (imageLines.ContainsKey(line) && point.Y >= GetPositionFromSourceIndex(line).Y && point.Y < AfterBlockLine(end))
        {
            StopWritingMotion();
            Focus();
            SetSourceSelection(line, end - line);
            Invalidate();
            return true;
        }
        DraftTable table = TableAt(hit);
        int row = 0, column = 0;
        if (table != null)
        {
            // If the source is visible, leave caret placement to RichEdit.
            int[] edges = PreviewTableEdges(table, SelectionStart, SelectionLength);
            if (edges == null || point.X < edges[0] || point.X >= edges[^1]) return false;
            row = FindRow(table, hit);
            if (point.Y < GetPositionFromSourceIndex(table.Rows[row].Start).Y ||
                point.Y >= TableRowBottom(table, row)) return false;
            while (column < edges.Length - 2 && point.X >= edges[column + 1]) column++;
        }
        else if (!RuleAt(line, end) || !PreviewBlock(line, end, SelectionStart, SelectionLength) ||
            point.Y < GetPositionFromSourceIndex(line).Y || point.Y >= AfterBlockLine(end)) return false;
        StopWritingMotion();
        Focus();
        OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, point.X, point.Y, 0));
        if (table == null)
        {
            editingBlock = line;
            SetSourceSelection(line, end - line);
        }
        else SelectTableCell(table, row, column);
        return true;
    }
}
