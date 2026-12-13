using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private void VerifyDraftParagraphStyles(Action<bool, string> require)
    {
        const string body = "甲乙丙";
        var markers = Enumerable.Range(1, 6).Select(level => new string('#', level) + " ")
            .Concat(new[] { "> ", "- ", "1. ", "- [ ] ", DraftCodeMarker });
        foreach (string marker in markers)
        {
            DraftEditor.DocumentText = body;
            DraftEditor.SetSourceSelection(1, 1);
            long id = draft.Paragraphs.Single().Id;
            ApplyDraftBlock(id, marker);
            string expected = marker == DraftCodeMarker ? $"{marker}\n{body}\n{marker}" : marker + body;
            require(draft.Text == expected && DraftParagraphStyle(draft.Paragraphs.Single()) == marker &&
                DraftEditor.SourceSelectionStart == expected.IndexOf('乙') && DraftEditor.SourceSelectionLength == 1,
                $"应用段落样式 {marker} 后样式识别或选区不符");
            DraftEditor.ClearUndo();
            ApplyDraftBlock(id, marker);
            require(draft.Text == body && DraftEditor.SourceSelectionStart == 1 && DraftEditor.SourceSelectionLength == 1,
                $"再次选择段落样式 {marker} 未还原正文或丢失选区");
            DraftEditor.Undo();
            require(draft.Text == expected, $"取消段落样式 {marker} 后未能一步撤销");
        }

        DraftEditor.DocumentText = "前段\n\n甲乙\n+ [X] 丙丁\n\n后段";
        var ids = draft.Paragraphs.Select(p => p.Id).ToArray();
        draft.Selected.Add(ids[1]);
        draft.RecordCommit(draft.Text.IndexOf('丁'), "丁", "dk", TrialDraftSession.Selection.None, "ding");
        DraftEditor.SetSourceSelection(draft.Text.IndexOf('丁'), 0);
        ApplyDraftBlock(ids[1], "- [ ] ");
        require(draft.Text == "前段\n\n- [ ] 甲乙\n+ [X] 丙丁\n\n后段" &&
            DraftEditor.SourceSelectionStart == draft.Text.IndexOf('丁') && draft.Selected.Contains(ids[1]) &&
            draft.Paragraphs.Select(p => p.Id).SequenceEqual(ids), "添加待办时更改了勾选状态、光标或相邻段落");
        ApplyDraftBlock(ids[1], "- [ ] ");
        require(draft.Text == "前段\n\n甲乙\n丙丁\n\n后段" &&
            draft.CodesFor(0, draft.Text.Length).Single().Start == draft.Text.IndexOf('丁'),
            "移除多行待办时丢失了正文或输入键序");
        draft.Selected.Clear();

        foreach (var (text, marker) in new[] { ("* 甲", "- "), ("3) 甲", "1. "), ("+ [X] 甲", "- [ ] "), (">甲", "> ") })
        {
            DraftEditor.DocumentText = text;
            ApplyDraftBlock(draft.Paragraphs.Single().Id, marker);
            require(draft.Text == "甲", $"未识别段落标记 {text}");
        }

        DraftEditor.DocumentText = "# 甲\n- 乙\n+ [X] 丙";
        ApplyDraftBlock(draft.Paragraphs.Single().Id, "# ");
        require(draft.Text == "甲\n- 乙\n+ [X] 丙", "取消标题时误删了同一段落里的项目或待办标记");
        DraftEditor.DocumentText = "甲\n    乙";
        ApplyDraftBlock(draft.Paragraphs.Single().Id, "> ");
        ApplyDraftBlock(draft.Paragraphs.Single().Id, "> ");
        require(draft.Text == "甲\n    乙", "取消引用时误删了正文缩进");

        DraftEditor.DocumentText = "## 甲乙";
        ApplyDraftBlock(draft.Paragraphs.Single().Id, DraftCodeMarker);
        require(draft.Text == $"{DraftCodeMarker}\n甲乙\n{DraftCodeMarker}", "标题转代码块时残留标题标记");
        ShowDraftParagraphMenu(draft.Paragraphs.Single().Id, DraftEditor.PointToScreen(new Point(16, 16)));
        var controls = ((ToolStripControlHost)draftParagraphMenu.Items[0]).Control.Controls;
        controls.OfType<Button>().Single(button => button.Text == "引用").PerformClick();
        require(draft.Text == "> 甲乙", "代码块菜单未能直接切换为引用");
        DraftEditor.DocumentText = "~~~text\n# 字面\n\n- [X] 尾\n~~~";
        ApplyDraftBlock(draft.Paragraphs.Single().Id, DraftCodeMarker);
        require(draft.Text == "# 字面\n\n- [X] 尾", "取消代码块时更改了代码里的标记或空行");
    }
}
