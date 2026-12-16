using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private void VerifyDraftParagraphClicks(Action<bool, string> require)
    {
        bool enabled = Enabled;
        double opacity = Opacity;
        try
        {
            // WinForms suppresses click events on fully transparent windows.
            // Make this isolated test window hit-testable for the native mouse messages.
            Enabled = true;
            Opacity = 1;
            require(SetKeyboardState(new byte[256]), "无法初始化段号鼠标测试");
            string body = string.Join("\n", Enumerable.Repeat("正文", 80)) + "\n\n乙\n\n丙\n\n丁";
            DraftEditor.DocumentText = body;
            DraftEditor.SetSourceSelection(0, 1);
            DraftEditor.RestoreViewport(Point.Empty);
            long[] ids = draft.Paragraphs.Select(p => p.Id).ToArray();
            UpdateDraftRails(bodyScrolled: false);
            Click(0);
            Click(2);
            Click(2);
            require(draft.Selected.SetEquals(new[] { ids[0], ids[2] }), "左键未追加或重复单击取消了勾选");
            Click(1);
            require(draft.Selected.SetEquals(ids[..3]), "段号单击未立即追加");
            UpdateDraftRails(bodyScrolled: false);
            Click(1, 0x0203);
            require(draft.Selected.SetEquals(new[] { ids[0], ids[2] }) && DraftEditor.GetViewport().Y > 0 &&
                DraftEditor.GetPositionFromSourceIndex(draft.Paragraphs[1].Start).Y < DraftEditor.ClientSize.Height &&
                DraftEditor.SourceSelectionStart == 0 && DraftEditor.SourceSelectionLength == 1,
                "双击段号未定位到屏外段落，或破坏多选、正文选区");
            Click(0, 0x0204);
            require(draft.Selected.SetEquals(new[] { ids[2] }), "右键未单独取消该段");
            Click(0, 0x0206);
            require(draft.Selected.SetEquals(new[] { ids[2] }), "双击右键误清空勾选");
            Click(3, modifiers: Keys.Shift);
            require(draft.Selected.SetEquals(ids[2..]), "双击或右键改变了 Shift 连选起点");
            Click(0);
            Click(2, modifiers: Keys.Control);
            require(draft.Selected.SetEquals(new[] { ids[0], ids[2], ids[3] }), "Ctrl 单击取消了勾选");
            Sweep(1, 3, right: true);
            require(draft.Selected.SetEquals(new[] { ids[0] }), "右键划过漏取消、反向重选或误清空范围外的勾选");
            Click(3, modifiers: Keys.Control | Keys.Shift);
            require(draft.Selected.SetEquals(new[] { ids[0], ids[2], ids[3] }), "右键划过改变了连选起点或连选丢失已有勾选");
            Click(1, 0x0204);
            require(draft.Selected.Count == 0, "右键单击未勾选段号没有清空勾选");
            Click(1);
            Click(2, 0x0203);
            require(draft.Selected.SetEquals(ids[1..3]), "相邻段号误判为双击");
            Sweep(2, 0, right: false);
            require(draft.Selected.SetEquals(ids[..3]) && draft.Text == body && DraftEditor.SourceSelectionStart == 0 &&
                DraftEditor.SourceSelectionLength == 1, "左键从勾选段划过时取消了勾选或影响了正文选区");
        }
        finally
        {
            draftChrome.ClearRightHover();
            draft.Selected.Clear();
            Opacity = opacity;
            Enabled = enabled;
        }

        void Click(int index, int down = 0x0201, Keys modifiers = Keys.None)
        {
            var (rail, point) = draftChrome.TopChipAt(index);
            IntPtr at = (IntPtr)((point.Y << 16) | point.X);
            bool right = down is 0x0204 or 0x0206;
            var keys = new byte[256];
            if ((modifiers & Keys.Shift) != 0) keys[(int)Keys.ShiftKey] = 0x80;
            if ((modifiers & Keys.Control) != 0) keys[(int)Keys.ControlKey] = 0x80;
            require(SetKeyboardState(keys), "无法设置段号测试修饰键");
            try
            {
                SendDraftSmokeMessage(rail.Handle, down, (IntPtr)(right ? 2 : 1), at);
                SendDraftSmokeMessage(rail.Handle, right ? 0x0205 : 0x0202, IntPtr.Zero, at);
            }
            finally { SetKeyboardState(new byte[256]); }
        }

        void Sweep(int start, int end, bool right)
        {
            var (rail, origin) = draftChrome.TopChipAt(start);
            Point last = draftChrome.TopChipAt(end).Center;
            IntPtr firstAt = (IntPtr)((origin.Y << 16) | origin.X);
            IntPtr lastAt = (IntPtr)((last.Y << 16) | last.X);
            IntPtr button = (IntPtr)(right ? 2 : 1);
            SendDraftSmokeMessage(rail.Handle, right ? 0x0204 : 0x0201, button, firstAt);
            SendDraftSmokeMessage(rail.Handle, 0x0200, button, lastAt);
            SendDraftSmokeMessage(rail.Handle, 0x0200, button, firstAt);
            SendDraftSmokeMessage(rail.Handle, right ? 0x0205 : 0x0202, IntPtr.Zero, firstAt);
        }
    }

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
