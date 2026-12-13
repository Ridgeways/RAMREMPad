using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private void HandleDraftIndent(bool backwards)
    {
        // ProcessCmdKey must consume Tab even when the input scheme has no
        // binding for it, or WinForms moves focus away from the composition.
        if (lab.Input().Length != 0 || queuedConfirmation.HasValue)
        {
            FlushConfirmation();
            if (lab.Input().Length != 0) SendNavigation(TabKey, backwards ? 1 : 0);
            return;
        }

        var document = DraftEditor;
        string source = draft.Text;
        int start = Math.Min(document.SourceSelectionStart, source.Length);
        int length = Math.Min(document.SourceSelectionLength, source.Length - start);
        if (!source.AsSpan(start, length).Contains('\n') && document.MoveTableCell(backwards)) return;
        if (document.ReadOnly) return;
        if (length == 0 && !backwards)
        {
            InsertCommit("\t");
            return;
        }
        if (length == 0 && start > 0 && source[start - 1] == '\t')
        {
            ReplaceDraftFormatting(start - 1, 1, "", start - 1, 0);
            document.RevealWritingCaret();
            return;
        }

        // The end of a selection is exclusive. A selection ending at the
        // next line's first character must not indent that line.
        int end = start + length;
        int first = DraftInlineLineStart(start);
        if (length == 0 && (first == source.Length || source[first] is not (' ' or '\t'))) return;
        int last = DraftInlineLineEnd(length == 0 ? start : end - 1);
        int newStart = start, newEnd = end;
        var replacement = new StringBuilder(last - first);
        var copied = new List<(int Start, int End, int Destination)>();
        for (int line = first; line <= last;)
        {
            int stop = DraftInlineLineEnd(line);
            int body = line;
            if (backwards)
            {
                if (body < stop && source[body] == '\t') body++;
                else while (body < stop && body - line < 4 && source[body] == ' ') body++;
                newStart -= Math.Clamp(start - line, 0, body - line);
                newEnd -= Math.Clamp(end - line, 0, body - line);
            }
            else if (line < stop)
            {
                replacement.Append('\t');
                if (line < start) newStart++;
                newEnd++;
            }
            AppendDraftInlineSource(replacement, copied, body, stop < last ? stop + 1 : stop);
            line = stop + 1;
        }
        // Reuse the formatting transaction to retain paragraph IDs and input
        // codes, and let RichEdit undo the complete edit in a single step.
        if (replacement.Length == last - first) return;
        FinishDraftSourceEdit(first, last, replacement, copied, newStart, newEnd);
        if (length == 0) document.RevealWritingCaret();
    }

    private void VerifyDraftIndentation(Action<bool, string> require, Func<Keys, bool> press)
    {
        var document = DraftEditor;
        const Keys reverse = Keys.Shift | Keys.Tab;
        document.DocumentText = "甲乙";
        document.SetSourceSelection(1, 0);
        document.ClearUndo();
        require(document.Focus() && press(Keys.Tab) && document.Focused &&
            draft.Text == "甲\t乙" && document.SelectionStart == 2,
            "正文 Tab 未在光标处插入制表符");
        document.Undo();
        require(draft.Text == "甲乙", "单个制表符未能一步撤销");
        document.SetSourceSelection(1, 0);
        require(press(Keys.Tab) && press(reverse) && draft.Text == "甲乙" && document.SelectionStart == 1,
            "Shift+Tab 未恢复制表符前的光标位置");
        document.ClearUndo();
        require(press(reverse) && document.Focused && !document.CanUndo,
            "无缩进时 Shift+Tab 移走了正文焦点或产生了空撤销记录");
        document.DocumentText = "    甲";
        document.SetSourceSelection(0, 0);
        require(press(reverse) && draft.Text == "甲" && document.SelectionStart == 0,
            "光标在行首时不能移除已有缩进");

        const string source = "甲乙\n丙\n\n丁戊\n己";
        const string indented = "\t甲乙\n\t丙\n\n\t丁戊\n己";
        document.DocumentText = source;
        document.SetSourceSelection(1, source.IndexOf('己') - 1);
        draft.RecordCommit(source.IndexOf('丁'), "丁", "dk", TrialDraftSession.Selection.None, "ding");
        require(press(Keys.Tab) && draft.Text == indented && document.SelectionStart == 2 &&
            document.SelectionStart + document.SelectionLength == indented.IndexOf('己') &&
            draft.CodesFor(indented.IndexOf('丁'), 1).Any(), "多行缩进改变了空段、末行、选区或输入键序");
        document.ClearUndo();
        require(press(reverse) && draft.Text == source && document.SelectionStart == 1 &&
            document.SelectionLength == source.IndexOf('己') - 1, "多行反缩进未还原正文和选区");
        document.Undo();
        require(draft.Text == indented, "多行反缩进未能一步撤销");

        document.DocumentText = "    甲\n  乙\n\t丙";
        document.SetSourceSelection(0, draft.Text.Length);
        require(press(reverse) && draft.Text == "甲\n乙\n丙", "空格与制表符混排时未按行移除一级缩进");

        const string table = "| 甲 | 乙 |\n| --- | --- |\n\n";
        document.DocumentText = table;
        document.SetSourceSelection(0, 0);
        require(press(Keys.Tab) && document.SelectedText == "甲" && press(Keys.Tab) &&
            document.SelectedText == "乙" && press(reverse) && document.SelectedText == "甲" &&
            draft.Text == table, "渲染表格跳格时误改了正文");
        ToggleDraftView();
        document.SetSourceSelection(2, 0);
        require(press(Keys.Tab) && draft.Text == table.Insert(2, "\t") &&
            press(reverse) && draft.Text == table, "源码表格未按普通文本处理 Tab");
        ToggleDraftView();
    }
}
