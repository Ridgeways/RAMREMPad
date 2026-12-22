using System;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private bool TryDraftListDeletion(bool backward)
    {
        if (!DraftEditor.IsRendered) return false;
        string source = draft.Text;
        int start = DraftEditor.SourceSelectionStart;
        int end = start + DraftEditor.SourceSelectionLength;
        if (start == end && DraftEditor.TaskMarkerAtCaret(backward) is { } task)
        {
            ExitDraftTask(task.Start, task.Length, task.Visible);
            return true;
        }
        var item = OrderedItemAt(start);

        if (start < end)
        {
            int selectionStart = start;
            int selectionEnd = end;
            // A selection can start or end on a hidden list prefix.
            if (item.Item != null && start < item.BodyStart)
            {
                start = item.LineStart;
                end = Math.Max(end, item.BodyStart);
            }
            var tail = OrderedItemAt(end);
            if (tail.Item != null && start < tail.LineStart && end <= tail.BodyStart)
            {
                int firstLine = start == 0 ? 0 : source.LastIndexOf('\n', start - 1) + 1;
                if (!source.AsSpan(firstLine, start - firstLine).IsWhiteSpace()) end = tail.BodyStart;
                else if (tail.BodyStart < tail.LineEnd) end = tail.LineStart;
            }
            if (start == selectionStart && end == selectionEnd) return false;
        }
        else if (backward)
        {
            if (item.Item == null || start > item.BodyStart) return false;
            start = item.LineStart;
            end = item.BodyStart;
            if (start > 0 && OrderedItemAt(start - 1).Item != null)
                start--;
        }
        else
        {
            if (item.Item != null && start < item.BodyStart)
            {
                start = item.BodyStart;
                DraftEditor.SetSourceSelection(start, 0);
            }
            if (start == source.Length || source[start] != '\n') return false;
            int lineStart = start == 0 ? 0 : source.LastIndexOf('\n', start - 1) + 1;
            if (source.AsSpan(lineStart, start - lineStart).IsWhiteSpace()) return false;
            var next = OrderedItemAt(start + 1);
            if (next.Item == null) return false;
            end = next.BodyStart;
        }

        ReplaceDraftFormatting(start, end - start, "", start, 0);
        return true;

        (System.Text.RegularExpressions.Match Item, int LineStart, int LineEnd, int BodyStart) OrderedItemAt(int position) =>
            DraftEditor.IsLiteralPosition(position) ? default : TrialDocumentEditor.OrderedItemAt(source, position);
    }

    private void ExitDraftTask(int start, int length, int visible = 0, bool soft = false)
    {
        // A soft exit keeps the single LF that precedes the empty marker.
        string gap = !soft && start > 0 && DraftEditor.TaskItemAt(start - 1) != null ? "\n" : "";
        int body = start + length;
        visible = Math.Max(body, visible);
        ReplaceDraftFormatting(start, visible - start, gap + draft.Text[body..visible],
            start + gap.Length + Math.Clamp(DraftEditor.SourceSelectionStart - body, 0, visible - body), 0);
    }

    private bool TryDraftTaskBreak(bool soft)
    {
        var document = DraftEditor;
        string source = draft.Text;
        int caret = document.SourceSelectionStart;
        int selected = document.SourceSelectionLength;
        if (document.IsLiteralPosition(caret) || document.TaskItemAt(caret) is not { } item) return false;
        int end = source.IndexOf('\n', caret);
        if (end < 0) end = source.Length;
        if (caret + selected > end) return false;
        int body = item.Index + item.Length;
        if (caret < body)
        {
            // Undo may select the entire restored, hidden marker of an empty item.
            if (!document.IsRendered || selected != 0 &&
                (caret != item.Index || caret + selected != body || end != body)) return false;
            selected = 0;
            caret = body;
            document.SetSourceSelection(caret, 0);
        }

        if (source.AsSpan(body, end - body).IsWhiteSpace())
        {
            ExitDraftTask(item.Index, end - item.Index, soft: soft);
            return true;
        }

        // One task per logical paragraph stays independently copyable. Existing
        // tight lists retain their spacing, bullet, and optional indentation.
        var paragraph = draft.AtCaret(item.Index);
        bool compact = soft || (paragraph != null && (item.Index > paragraph.Start || HasFollowingListItem(paragraph)));
        string marker = source[item.Index..(item.Groups["state"].Index - 1)] + "[ ] ";
        string gap = compact ? "\n" : "\n\n";
        // A soft break already supplies one LF on either side of the caret.
        // Keep the next task or an unrelated paragraph intact.
        if (selected == 0 && caret == end && document.IsIntraParagraphBreak(caret) &&
            document.TaskItemAt(caret + 1)?.Index == item.Index)
        {
            caret++;
            document.SetSourceSelection(caret, 0);
        }
        if (caret > body && source[caret - 1] == '\n') gap = gap[1..];
        else if (!compact && selected == 0 && source.AsSpan(caret).SequenceEqual("\n\n"))
        {
            document.SetSourceSelection(source.Length, 0);
            gap = "";
        }
        InsertCommit(gap + marker);
        return true;
    }

    private void VerifyDraftTaskBreaks(Action<bool, string> require)
    {
        var document = DraftEditor;
        void AtEnd(string text)
        {
            document.DocumentText = text;
            document.SetSourceSelection(text.Length, 0);
            document.ClearUndo();
        }
        void Delete(Keys key) => SendDraftSmokeMessage(document.Handle, 0x0100, (IntPtr)key, IntPtr.Zero);
        const string first = "- [x] 甲";
        foreach (var exit in new[] { Keys.Enter, Keys.Back, Keys.Delete })
        {
            AtEnd(first);
            require(TryDraftShortcut(Keys.Enter) && draft.Text == first + "\n\n- [ ] " &&
                draft.Paragraphs.Count == 2 && document.SourceSelectionStart == draft.Text.Length,
                "已勾选的独立待办回车未另起未勾选段落");
            if (exit == Keys.Enter) TryDraftShortcut(exit); else Delete(exit);
            require(draft.Text == first + "\n\n" && document.SourceSelectionStart == draft.Text.Length,
                "退出空待办改变了上段内容或段距");
            InsertCommit("乙");
            require(draft.Text == first + "\n\n乙", "退出待办后无法正常输入");
        }

        AtEnd(first);
        int x = document.GetPositionFromSourceIndex(first.Length - 1).X;
        const Keys softBreak = Keys.Shift | Keys.Enter;
        require(TryDraftShortcut(softBreak) && draft.Text == first + "\n- [ ] " &&
            draft.Paragraphs.Count == 1 && document.SourceSelectionStart == draft.Text.Length,
            "段内换行没有新建未勾选待办");
        require(TryDraftShortcut(softBreak) && draft.Text == first + "\n" &&
            document.GetPositionFromSourceIndex(draft.Text.Length).X == x,
            "空待办再次段内换行未回到普通续行");
        document.Undo();
        require(draft.Text == first + "\n- [ ] ", "撤销段内退出未恢复待办");
        TryDraftShortcut(softBreak);
        InsertCommit("乙");
        require(draft.Text == first + "\n乙" && draft.Paragraphs.Count == 1 &&
            document.GetPositionFromSourceIndex(first.Length + 1).X == x, "待办续行与首行不对齐");
        TryDraftShortcut(Keys.Enter);
        require(draft.Text == first + "\n乙\n\n- [ ] ", "续行末尾回车未继续待办");
        document.Undo();
        require(draft.Text == first + "\n乙", "撤销未一次移除分段和待办标记");

        foreach (int side in new[] { 0, 1 })
        {
            AtEnd(first + "\n乙");
            document.SetSourceSelection(first.Length + side, 0);
            TryDraftShortcut(Keys.Enter);
            require(draft.Text == first + "\n\n- [ ] 乙", "待办续行前后回车多留了换行");
        }
        foreach (string trailing in new[] { "\n", "\n\n" })
        {
            AtEnd(first + trailing);
            document.SetSourceSelection(first.Length, 0);
            TryDraftShortcut(Keys.Enter);
            require(draft.Text == first + "\n\n- [ ] ", "续写待办未复用文末已有换行");
        }

        AtEnd("  * [X] 甲");
        TryDraftShortcut(Keys.Shift | Keys.Enter);
        require(draft.Text == "  * [X] 甲\n  * [ ] " && draft.Paragraphs.Count == 1,
            "段内新待办未保留原有缩进和项目符号");
        InsertCommit("乙");
        TryDraftShortcut(Keys.Enter);
        require(draft.Text.EndsWith("乙\n  * [ ] ") && draft.Paragraphs.Count == 1, "连续清单被拆成多个逻辑段");
        TryDraftShortcut(Keys.Enter);
        require(draft.Text.EndsWith("乙\n\n"), "退出连续清单时段距不正确");

        AtEnd("前\n\n- [ ] **甲**");
        document.SetSourceSelection(draft.Text.IndexOf('甲'), 0);
        Delete(Keys.Back);
        require(draft.Text == "前\n\n**甲**", "取消待办误删相邻的行内标记");
        document.Undo();
        require(draft.Text == "前\n\n- [ ] **甲**", "撤销未还原待办");
        AtEnd(first);
        document.ToggleRendering();
        try
        {
            document.SetSourceSelection(2, 0);
            require(!TryDraftTaskBreak(false) && document.SourceSelectionStart == 2, "编辑源码标记时误续写待办");
        }
        finally { document.ToggleRendering(); }
        AtEnd(first + "\n乙");
        document.SetSourceSelection(first.Length - 1, 3);
        require(!TryDraftTaskBreak(false) && document.SourceSelectionLength == 3, "跨行选区被待办续写覆盖");
        AtEnd(first + "\n\n乙");
        require(!TryDraftTaskBreak(false), "待办格式越过空行");
        AtEnd(first + "\n1. 乙");
        require(!TryDraftTaskBreak(true), "待办覆盖了其他列表");
        AtEnd("~~~\n- [ ] 甲\n~~~");
        document.SetSourceSelection(draft.Text.IndexOf('甲') + 1, 0);
        require(!TryDraftTaskBreak(false), "代码块里的标记被当作待办");
    }

    private bool TryDraftOrderedBreak(bool soft)
    {
        string source = draft.Text;
        int caret = DraftEditor.SourceSelectionStart;
        int selected = DraftEditor.SourceSelectionLength;
        if (DraftEditor.IsLiteralPosition(caret)) return false;
        var (item, start, end, body) = TrialDocumentEditor.OrderedItemAt(source, caret);
        if (item == null || caret + selected > end) return false;
        if (caret < body)
        {
            if (!DraftEditor.IsRendered || selected != 0) return false;
            DraftEditor.SetSourceSelection(body, 0);
        }

        if (soft)
        {
            int indent = Math.Max(item.Length, item.Groups["separator"].Index - item.Index + 2);
            InsertCommit("\n" + new string(' ', indent));
            return true;
        }

        if (start == item.Index && source.AsSpan(body, end - body).IsWhiteSpace())
        {
            // A trailing empty item becomes a regular blank paragraph.
            string separator = start > 0 && (start < 2 || source[start - 2] != '\n') ? "\n" : "";
            ReplaceDraftFormatting(start, end - start, separator, start + separator.Length, 0);
            return true;
        }

        int number = DraftEditor.OrderedNumber(source, item);
        if (number >= 999_999_999) return false;
        string next = "\n" + item.Groups["indent"].Value + (number + 1).ToString(CultureInfo.InvariantCulture) +
            item.Groups["separator"].Value + " ";
        InsertCommit(next);
        return true;
    }

    private void VerifyDraftOrderedList(Action<bool, string> require)
    {
        DraftEditor.DocumentText = "正文\n\n1. 第一项";
        int plainX = DraftEditor.GetPositionFromSourceIndex(0).X;
        int indentX = DraftEditor.GetPositionFromSourceIndex(7).X;
        require(indentX > plainX, "有序列表正文缺少缩进");
        DraftEditor.SetSourceSelection(draft.Text.Length, 0);
        require(TryDraftShortcut(Keys.Enter) && draft.Text == "正文\n\n1. 第一项\n2. ",
            $"有序列表回车未续号 · {draft.Text.Replace('\n', '|')}");
        InsertCommit("第二项");
        require(TryDraftShortcut(Keys.Shift | Keys.Enter) && draft.Text.EndsWith("第二项\n   "),
            $"列表内换行未保留正文缩进 · {draft.Text.Replace('\n', '|')}");
        InsertCommit("续行");
        require(DraftEditor.GetPositionFromSourceIndex(draft.Text.Length - 2).X == indentX, "列表续行与正文未对齐");
        require(TryDraftShortcut(Keys.Enter) && draft.Text.EndsWith("续行\n3. "), "列表续行之后没有生成下一项");
        require(TryDraftShortcut(Keys.Enter) && draft.Text.EndsWith("续行\n\n"), "空列表项回车没有退出列表");
        DraftEditor.DocumentText = "1. 第一项\n1. 第二项\n1. 第三项";
        require(DraftEditor.VisibleOrderedLabels(0, draft.Text.Length).Select(item => item.Number).SequenceEqual(new[] { "1.", "2.", "3." }),
            "源码使用同一个序号时，渲染没有连续编号");

        const string numbered = "1. 甲\n2. 乙\n3. 丙";
        DraftEditor.DocumentText = numbered;
        DraftEditor.ClearUndo();
        DraftEditor.SetSourceSelection(numbered.IndexOf('丙'), 0);
        SendDelete(Keys.Back);
        require(draft.Text == "1. 甲\n2. 乙丙", "在列表项开头退格时留下了编号");
        DraftEditor.Undo();
        require(draft.Text == numbered, "撤销没有一次还原列表项和编号");

        DraftEditor.SetSourceSelection(numbered.IndexOf('\n'), 0);
        SendDelete(Keys.Delete);
        require(draft.Text == "1. 甲乙\n3. 丙" &&
            DraftEditor.VisibleOrderedLabels(0, draft.Text.Length).Select(item => item.Number).SequenceEqual(new[] { "1.", "2." }),
            "列表项末尾按 Delete 后留下了编号或没有重新编号");

        DraftEditor.DocumentText = numbered;
        int start = numbered.IndexOf('\n');
        DraftEditor.SetSourceSelection(start, numbered.IndexOf("3.", StringComparison.Ordinal) - start);
        SendDelete(Keys.Delete);
        require(draft.Text == "1. 甲丙", "跨列表项删除选区后留下了下一项编号");

        DraftEditor.DocumentText = numbered;
        DraftEditor.SetSourceSelection(0, numbered.IndexOf('乙'));
        SendDelete(Keys.Delete);
        require(draft.Text == "2. 乙\n3. 丙", "删除完整列表项时误删了剩余列表的编号");

        DraftEditor.DocumentText = "正文\n\n1. 甲\n   续行\n2. 版本 3.4";
        DraftEditor.SetSourceSelection(draft.Text.IndexOf("续行", StringComparison.Ordinal), 0);
        SendDelete(Keys.Back);
        require(draft.Text == "正文\n\n1. 甲续行\n2. 版本 3.4", "合并列表续行时未正确处理缩进或正文数字");

        DraftEditor.DocumentText = numbered;
        DraftEditor.SetSourceSelection(numbered.IndexOf('甲'), 0);
        SendDelete(Keys.Back);
        require(draft.Text == "甲\n2. 乙\n3. 丙", "列表第一项退格没有移除编号或误删正文");

        DraftEditor.DocumentText = numbered;
        TryDraftShortcut(Keys.Control | Keys.E);
        DraftEditor.SetSourceSelection(numbered.IndexOf('\n'), 0);
        SendDelete(Keys.Delete);
        require(draft.Text == "1. 甲2. 乙\n3. 丙", "源码视图的原字符删除被渲染列表逻辑拦截");
        TryDraftShortcut(Keys.Control | Keys.E);

        void SendDelete(Keys key) => SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)key, IntPtr.Zero);
    }
}
