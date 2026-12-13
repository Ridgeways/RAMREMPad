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
