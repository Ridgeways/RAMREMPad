using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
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
            // The first paragraph spans several screens. Hover is transient,
            // so move off the chips before sampling the persistent selection.
            draftChrome.ClearRightHover();
            UpdateDraftRails(bodyScrolled: false);
            DraftEditor.ScrollWritingViewport(DraftEditor.ClientSize.Height);
            DraftEditor.Update();
            int midX = DraftEditor.ClientSize.Width / 2, midY = DraftEditor.ClientSize.Height / 2;
            using (var frame = DraftEditor.CaptureWritingFrame(fromScrollBuffer: true))
                require(frame.GetPixel(midX, midY).ToArgb() == DraftEditor.CheckedParagraphPaper.ToArgb(),
                    "长段首行滚出屏幕后失去多选底色");
            DraftEditor.RestoreViewport(Point.Empty);
            UpdateDraftRails(bodyScrolled: false);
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
            draftChrome.ClearRightHover();
            UpdateDraftRails(bodyScrolled: false);
            using (var frame = DraftEditor.CaptureWritingFrame())
                require(frame.GetPixel(midX, midY).ToArgb() == DraftEditor.BackColor.ToArgb(),
                    "取消勾选后正文残留多选底色");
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

    private void VerifyParagraphMovement(Action<bool, string> require, Func<string> readClipboard)
    {
        bool enabled = Enabled;
        double opacity = Opacity;
        try
        {
            Enabled = true;
            Opacity = 1;
            const string before = "甲乙\n\n- [x] 丙丁\n续行\n\n\n戊己\n\n庚辛";
            const string after = "甲乙\n\n戊己\n\n\n- [x] 丙丁\n续行\n\n庚辛";
            DraftEditor.DocumentText = before;
            DraftEditor.Focus();
            DraftEditor.SetSourceSelection(before.IndexOf('丁'), 0);
            DraftEditor.RestoreViewport(Point.Empty);
            long[] ids = draft.Paragraphs.Select(p => p.Id).ToArray();
            draft.Selected.Clear();
            draft.Selected.Add(ids[1]);
            var marker = new TrialDraftSession.Review { Start = before.IndexOf('丙'), Length = 2, Proposal = "丙定" };
            draft.Reviews.Add(marker);
            draft.RecordCommit(marker.Start, "丙丁", "bkdk", TrialDraftSession.Selection.Number, "bing ding");
            DraftEditor.ClearUndo();
            string clipboard = readClipboard();
            Drag(1, 2, true, cancel: true);
            require(draft.Text == before && !DraftEditor.CanUndo, "取消拖动改写了正文");
            Drag(1, 2, true);
            require(draft.Text == after && DraftEditor.SourceSelectionStart == after.IndexOf('丁') &&
                draft.Paragraphs[2].Id == ids[1] && draft.Selected.SetEquals(new[] { ids[1] }) &&
                readClipboard() == clipboard, "拖动没有移动整段，或改变了选中状态、光标、剪贴板");
            require(marker.Start == after.IndexOf('丙') && marker.Proposal == "丙定" &&
                draft.CodesFor(marker.Start, 2).Length == 2, "拖动丢失了改句建议或读音记录");
            DraftEditor.Undo();
            require(draft.Text == before && draft.Paragraphs.Select(p => p.Id).SequenceEqual(ids) &&
                marker.Start == before.IndexOf('丙') && draft.Selected.Contains(ids[1]), "撤销拖段没有一次还原顺序和标记");
            DraftEditor.Redo();
            require(draft.Text == after && draft.Paragraphs[2].Id == ids[1], "重做拖段丢失了原段落");
            DraftEditor.SetSourceSelection(after.IndexOf('丁'), 0);
            Drag(2, 0, false);
            require(draft.Text.StartsWith("- [x] 丙丁\n续行\n\n甲乙") && draft.Paragraphs[0].Id == ids[1],
                "向上拖至文首失败");
            DraftEditor.SetSourceSelection(draft.Text.IndexOf('丙'), 0);
            Drag(0, 3, true);
            require(draft.Text.EndsWith("庚辛\n\n- [x] 丙丁\n续行") && draft.Paragraphs[3].Id == ids[1],
                "向下拖至文尾失败");

            DraftEditor.DocumentText = "甲\n\n乙\n\n丙\n\n丁";
            DraftEditor.ClearUndo();
            var originalIds = draft.Paragraphs.Select(p => p.Id).ToArray();
            draft.Selected.Clear();
            draft.Selected.Add(originalIds[0]);
            for (int step = 0; step < 2; step++)
            {
                DraftEditor.SetSourceSelection(0, 0);
                Drag(0, 2, true);
            }
            require(draft.Text == "丙\n\n甲\n\n乙\n\n丁", "连续拖动顺序错误");
            DraftEditor.Undo();
            DraftEditor.Undo();
            require(draft.Text == "甲\n\n乙\n\n丙\n\n丁" && draft.Paragraphs.Select(p => p.Id).SequenceEqual(originalIds) &&
                draft.Selected.SetEquals(originalIds[..1]), "连续撤销移动时勾选与原段落分离");
            DraftEditor.Redo();
            DraftEditor.Redo();
            require(draft.Text == "丙\n\n甲\n\n乙\n\n丁" && draft.Paragraphs[1].Id == originalIds[0] &&
                draft.Selected.SetEquals(originalIds[..1]), "连续重做移动时勾选与原段落分离");

            DraftEditor.DocumentText = "甲乙\n\n丙丁";
            DraftEditor.SetSourceSelection(4, 0);
            UpdateDraftRails(false);
            var (rail, menu, copy) = draftChrome.ParagraphToolsAt(0);
            Send(rail, 0x204, 2, copy);
            Send(rail, 0x205, 0, copy);
            require(draft.Text == "- [ ] 甲乙\n\n丙丁" && DraftEditor.SourceSelectionStart == draft.Text.IndexOf('丙'),
                "右键复制图标未切换对应段落，或移走了编辑光标");
            UpdateDraftRails(false);
            var tools = draftChrome.ParagraphToolsAt(1);
            Send(rail, 0x201, 1, tools.Menu);
            Send(rail, 0x202, 0, tools.Menu);
            require(draftParagraphMenu?.Visible == true, "拖动手势抢占了段落菜单的普通单击");
            draftParagraphMenu.Close();
            DraftEditor.DocumentText = string.Join("\n\n", Enumerable.Repeat("甲乙丙", 120));
            DraftEditor.SetSourceSelection(0, 0);
            DraftEditor.RestoreViewport(new Point(0, DraftEditor.ClientSize.Height * 2));
            Point scrolled = DraftEditor.GetViewport();
            int visible = DraftEditor.GetCharIndexFromPosition(new Point(32, DraftEditor.ClientSize.Height / 2));
            // The midpoint may hit a gap rather than an editable character.
            int index = FirstParagraphEndingAtOrAfter(draft.Paragraphs, visible);
            require(scrolled.Y > 0 && index > 0 && index < draft.Paragraphs.Count, "未定位到屏幕中部段落");
            require(TryDraftQuickParagraphStyle(draft.Paragraphs[index].Id), "右键快捷切换未执行");
            require(DraftEditor.GetViewport() == scrolled && DraftEditor.SourceSelectionStart == 0,
                $"右键快捷切换改变了视口 {scrolled} → {DraftEditor.GetViewport()} 或光标 {DraftEditor.SourceSelectionStart}");

            string longNote = "前\n\n**甲**" + new string('乙', 7200) + "\n续行\n\n后";
            var document = DraftEditor;
            document.DocumentText = longNote;
            long paragraphId = draft.Paragraphs[1].Id;
            foreach (int caret in new[] { 0, longNote.Length / 3, longNote.Length })
            {
                document.SetSourceSelection(caret, 0);
                document.RestoreViewport(new Point(0, document.ClientSize.Height * 2));
                foreach (int delta in new[] { DefaultQuickParagraphStyle.Length, -DefaultQuickParagraphStyle.Length })
                {
                    int anchor = document.GetCharIndexFromPosition(new Point(document.ClientSize.Width / 2, 0));
                    int top = document.GetPositionFromSourceIndex(anchor).Y;
                    int scrolls = 0;
                    void Scrolled(object sender, EventArgs args) => scrolls++;
                    document.VScroll += Scrolled;
                    try { require(TryDraftQuickParagraphStyle(paragraphId), "长段右键格式未执行"); }
                    finally { document.VScroll -= Scrolled; }
                    require(scrolls <= 1 && document.GetPositionFromSourceIndex(anchor + delta).Y == top &&
                        document.SourceSelectionStart == caret + (caret > 0 && delta > 0 ? delta : 0),
                        "长段切换待办期间显示了临时滚动位置，或丢失原有阅读位置");
                }
                require(draft.Text == longNote, "切换待办后长段内容改变");
            }

            string oldStyle = quickParagraphStyle;
            try
            {
                quickParagraphStyle = "## ";
                require(TryDraftQuickParagraphStyle(paragraphId) && document.WritingScrollMaximum > document.ClientSize.Height &&
                    TryDraftQuickParagraphStyle(paragraphId) && draft.Text == longNote,
                    "多行长段切标题时错误隐藏了加粗标记之后的正文");
            }
            finally { quickParagraphStyle = oldStyle; }
        }
        finally
        {
            draftChrome.CancelParagraphDrag();
            draft.Selected.Clear();
            Opacity = opacity;
            Enabled = enabled;
        }

        void Drag(int from, int target, bool below, bool cancel = false)
        {
            UpdateDraftRails(false);
            var (rail, origin, _) = draftChrome.ParagraphToolsAt(from);
            var paragraph = draft.Paragraphs[target];
            int y = below ? DraftEditor.AfterBlockLine(paragraph.End) - 2 :
                DraftEditor.GetPositionFromSourceIndex(paragraph.Start).Y + 2;
            Point at = new(origin.X, y + DraftEditor.Top);
            Send(rail, 0x201, 1, origin);
            Send(rail, 0x200, 1, at);
            using (var frame = DraftEditor.CaptureWritingFrame())
                require(Enumerable.Range(0, frame.Height).Any(row =>
                    frame.GetPixel(frame.Width / 2, row).ToArgb() == DraftPalette.Current.LocalSignal.ToArgb()),
                    "拖动段落未显示插入线");
            if (cancel)
            {
                var message = Message.Create(editor.Handle, 0x100, (IntPtr)Keys.Escape, IntPtr.Zero);
                require(draftWindowInput.PreFilterMessage(ref message), "Esc 未取消段落拖动");
            }
            Send(rail, 0x202, 0, at);
            require(draftParagraphMenu?.Visible != true, "拖动结束误打开段落菜单");
        }
        static void Send(Control rail, int code, int button, Point p) =>
            SendDraftSmokeMessage(rail.Handle, code, (IntPtr)button, (IntPtr)((p.Y << 16) | p.X));
    }

    private async Task VerifyDraftStyleSweep(Action<bool, string> require, Func<Func<bool>, Task> waitUntil)
    {
        bool enabled = Enabled;
        double opacity = Opacity;
        string style = quickParagraphStyle;
        var document = DraftEditor;
        try
        {
            Enabled = true;
            Opacity = 1;
            document.Focus();
            quickParagraphStyle = DefaultQuickParagraphStyle;
            const string notes = "- [x] 甲\n+ [X] **乙**\n续行\n- [ ] 丙\n\n末段";
            Set(notes);
            var (rail, _, _) = draftChrome.ParagraphToolsAt(0);
            var second = draftTaskBoxes[1];
            var center = new Point(second.Width / 2, second.Height / 2);
            void Box(int index, int msg, int button) => Send(draftTaskBoxes[index], msg, button, center);
            Box(1, 0x201, 1);
            Box(1, 0x202, 0);
            require(draft.Text == notes.Replace("[X]", "[ ]"), "左键单击方框没有切换完成状态");
            document.Undo();
            RefreshTools();
            quickParagraphStyle = "> ";
            Box(1, 0x204, 2);
            Send(rail, 0x205, 0, rail.PointToClient(second.PointToScreen(center)));
            require(draft.Text == "- [x] 甲\n\n**乙**\n续行\n- [ ] 丙\n\n末段" &&
                document.GetPositionFromSourceIndex(draft.Text.IndexOf('乙')).X ==
                document.GetPositionFromSourceIndex(draft.Text.IndexOf('末')).X,
                "右键方框影响相邻项、续行、加粗或继承了上一条待办的缩进");
            document.Undo();
            require(draft.Text == notes, "撤销后没有还原待办原标记");
            quickParagraphStyle = DefaultQuickParagraphStyle;
            RefreshTools();
            Box(2, 0x204, 2);
            await waitUntil(() => document.ParagraphHoverVisible);
            Point to = rail.PointToClient(draftTaskBoxes[0].PointToScreen(center));
            Send(rail, 0x200, 2, to);
            require(draft.Text == notes, "右键划过期间提前修改了正文");
            Send(rail, 0x205, 0, to);
            require(draft.Text == "甲\n**乙**\n续行\n丙\n\n末段", "上划清除待办遗漏了中间项或多加了空段");
            document.Undo();
            require(draft.Text == notes, "划过多个方框无法一次撤销");

            const string mixed = "甲\n续行\n\n+ [X] 乙\n\n**丙**\n\n末段";
            Set(mixed);
            var ids = draft.Paragraphs.Select(p => p.Id).ToArray();
            draft.Selected.Add(ids[1]);
            int offset = mixed.IndexOf('乙');
            document.SetSourceSelection(offset, 1);
            var suggestion = new TrialDraftSession.Review { Start = offset, Length = 1, Proposal = "一" };
            draft.Reviews.Add(suggestion);
            draft.RecordCommit(offset, "乙", "yi", TrialDraftSession.Selection.Number, "yi");
            Point first = draftChrome.ParagraphToolsAt(0).Copy;
            Point last = draftChrome.ParagraphToolsAt(2).Copy;
            Send(rail, 0x204, 2, first);
            await waitUntil(() => document.ParagraphHoverVisible);
            Send(rail, 0x200, 2, last);
            var escape = Message.Create(document.Handle, 0x100, (IntPtr)Keys.Escape, IntPtr.Zero);
            require(draftWindowInput.PreFilterMessage(ref escape), "Esc 没有取消批量切换格式");
            Send(rail, 0x205, 0, last);
            require(!rail.Capture && draft.Text == mixed && !document.CanUndo, "取消后仍产生编辑记录");

            Send(rail, 0x204, 2, first);
            Send(rail, 0x205, 0, last);
            require(!document.CanUndo && draft.Text == mixed, "未长按便划出图标不应更改格式");

            Send(rail, 0x204, 2, first);
            await waitUntil(() => document.ParagraphHoverVisible);
            Send(rail, 0x200, 2, draftChrome.ParagraphToolsAt(3).Copy);
            Send(rail, 0x200, 2, last);
            Send(rail, 0x205, 0, last);
            const string added = "- [ ] 甲\n续行\n\n+ [X] 乙\n\n- [ ] **丙**\n\n末段";
            Check(added);
            require(document.SelectedText == "乙", "批量格式替换了原文字选区");
            document.Undo();
            Check(mixed);
            document.Redo();
            Check(added);
            ApplyDraftStyleSweep(draft.Paragraphs[2].Start, 0, false);
            Check("甲\n续行\n\n乙\n\n**丙**\n\n末段");
            document.Undo();
            Check(added);

            void Check(string expected)
            {
                int at = expected.IndexOf('乙');
                require(draft.Text == expected && document.DocumentText == expected &&
                    draft.Paragraphs.Select(p => p.Id).SequenceEqual(ids) && draft.Selected.SetEquals(new[] { ids[1] }) &&
                    suggestion.Start == at && !suggestion.Stale && draft.CodesFor(at, 1).Length == 1,
                    "批量操作或撤销、重做丢失原标记、多选状态、拼音记录或建议");
            }

            const string literal = "甲\n\n~~~\n- [ ] 乙\n~~~\n\n丙";
            Set(literal);
            quickParagraphStyle = "> ";
            ApplyDraftStyleSweep(0, draft.Paragraphs[^1].Start, false);
            require(draft.Text == "> 甲\n\n~~~\n- [ ] 乙\n~~~\n\n> 丙", "批量快捷格式未避开代码块");
            document.Undo();
            require(draft.Text == literal, "撤销批量引用改动了代码块");

            const string protectedItems = "- [ ] 甲\n\n~~~\n- [x] 乙\n~~~\n\n$$\n- [X] 丙\n$$\n\n- [x] 丁";
            Set(protectedItems);
            ApplyDraftStyleSweep(0, draft.Paragraphs[^1].Start, true);
            require(draft.Text == "甲\n\n~~~\n- [x] 乙\n~~~\n\n$$\n- [X] 丙\n$$\n\n丁",
                "划过方框改变了代码块或公式内的文本");
            document.Undo();
            require(draft.Text == protectedItems, "撤销划过方框未恢复各项的完成状态");
        }
        finally
        {
            draftChrome.CancelParagraphDrag();
            quickParagraphStyle = style;
            draft.Selected.Clear();
            Opacity = opacity;
            Enabled = enabled;
        }

        void Set(string text)
        {
            document.DocumentText = text;
            document.SetSourceSelection(text.Length, 0);
            document.RestoreViewport(Point.Empty);
            document.ClearUndo();
            RefreshTools();
        }
        void RefreshTools()
        {
            UpdateDraftRails(false);
            UpdateDraftTaskBoxes(0, draft.Text.Length);
        }
        static void Send(Control target, int message, int button, Point point) =>
            SendDraftSmokeMessage(target.Handle, message, (IntPtr)button, (IntPtr)((point.Y << 16) | (point.X & 0xffff)));
    }

    private void VerifyInlineEditing(Action<bool, string> require)
    {
        bool enabled = Enabled;
        try
        {
            Enabled = true;
            require(editor.Focus(), "无法聚焦行内编辑验收窗口");
            DraftEditor.DocumentText = "*甲乙*";
            require(DraftEditor.SourceSelectionStart == 0 && VisibleAt(0), "文件首个标记未随初始光标展开");
            SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Delete, (IntPtr)0x01530001);
            require(draft.Text == "甲乙*", "刚打开文件时 Delete 跳过了首个标记");
            foreach (var marker in new[] { "*", "**", "***", "_", "__", "~~", "==", "\u0060" })
            {
                const string leading = "前 ";
                string source = leading + marker + "甲乙" + marker + " 后";
                int at = source.Length - 2;
                DraftEditor.DocumentText = source;
                DraftEditor.ClearUndo();
                DraftEditor.SetSourceSelection(source.Length, 0);
                require(!VisibleAt(leading.Length), "光标远离后标记仍可见 " + marker);
                DraftEditor.SetSourceSelection(at, 0);
                require(VisibleAt(leading.Length) && VisibleAt(at - 1) && !DraftEditor.CanUndo &&
                    DraftEditor.SourceSelectionStart == at, "未显示光标边缘的标记或产生了额外撤销 " + marker);
                SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Back, (IntPtr)0x000E0001);
                require(draft.Text == source.Remove(at - 1, 1) && DraftEditor.SourceSelectionStart == at - 1,
                    "退格没有只删除闭合标记 " + marker);
                DraftEditor.Undo();
                require(draft.Text == source, "行内标记无法一次撤销");
                DraftEditor.SetSourceSelection(leading.Length, 0);
                SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Delete, (IntPtr)0x01530001);
                require(draft.Text == source.Remove(leading.Length, 1), "Delete 跳过了开头标记 " + marker);
            }
            const string clickSample = "甲 *乙丙* 丁\n\n戊";
            DraftEditor.DocumentText = clickSample;
            DraftEditor.SetSourceSelection(clickSample.Length, 0);
            Point hit = DraftEditor.GetPositionFromSourceIndex(clickSample.IndexOf(" 丁", StringComparison.Ordinal));
            IntPtr location = (IntPtr)(((hit.Y + DraftEditor.WritingLineHeight / 2) << 16) | (hit.X + 2));
            SendDraftSmokeMessage(editor.Handle, 0x201, (IntPtr)1, location);
            SendDraftSmokeMessage(editor.Handle, 0x202, IntPtr.Zero, location);
            SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Back, (IntPtr)0x000E0001);
            require(draft.Text == "甲 *乙丙 丁\n\n戊", "鼠标点击格式末尾后退格误删了正文");
            const string note = "- [ ] **甲 *乙* 丙** 和 *丁*";
            DraftEditor.DocumentText = note;
            DraftEditor.SetSourceSelection(note.IndexOf('乙'), 0);
            require(!VisibleAt(0) && VisibleAt(6) && VisibleAt(note.IndexOf('乙') - 1) &&
                !VisibleAt(note.IndexOf('丁') - 1), "嵌套标记与待办前缀或相邻格式混淆");
            DraftEditor.SetSourceSelection(note.IndexOf('乙'), 1);
            require(!VisibleAt(6) && DraftEditor.SelectedText == "乙", "选择正文时没有收起标记");
            DraftEditor.DocumentText = "";
            SendDraftSmokeMessage(editor.Handle, 0x0102, (IntPtr)'*', IntPtr.Zero);
            InsertCommit("甲乙");
            SendDraftSmokeMessage(editor.Handle, 0x0102, (IntPtr)'*', IntPtr.Zero);
            require(draft.Text == "*甲乙*" && VisibleAt(3), "刚输入的闭合星号不可编辑");
            SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Back, (IntPtr)0x000E0001);
            require(draft.Text == "*甲乙", "输入成对星号后退格删除了正文");
        }
        finally { Enabled = enabled; }

        bool VisibleAt(int index) => DraftEditor.GetPositionFromSourceIndex(index).X <
            DraftEditor.GetPositionFromSourceIndex(index + 1).X;
    }

    private void VerifyParagraphActions(Action<bool, string> require, Func<string> readClipboard)
    {
        string oldStyle = quickParagraphStyle;
        bool oldSkip = skipSingleTaskMarker;
        try
        {
            skipSingleTaskMarker = true;
            const string source = "- [ ] **甲**\n续行\n\n乙\n\n+ [X] 丙\n\n- [x] 丁\n- [ ] 戊";
            DraftEditor.DocumentText = source;
            var ids = draft.Paragraphs.Select(item => item.Id).ToArray();
            draft.Selected.Clear();
            draft.Selected.UnionWith(Enumerable.Reverse(ids));
            DraftEditor.SetSourceSelection(6, 0);
            require(TryDraftShortcut(Keys.Control | Keys.Shift | Keys.C) && readClipboard() == "**甲**\r\n续行",
                "快捷复制待办时丢失了行内格式或续行");
            CopyDraftParagraph(ids[2]);
            require(readClipboard() == "丙", "单段复制未过滤完成标记");
            CopyDraftSelection();
            require(readClipboard() == "**甲**\r\n续行\r\n\r\n乙\r\n\r\n丙\r\n\r\n- [x] 丁\r\n- [ ] 戊" &&
                draft.Text == source && draft.Selected.SetEquals(ids), "多选复制误改格式、文档或复制顺序");
            TryDraftShortcut(Keys.Control | Keys.E);
            CopyDraftSelection();
            require(readClipboard() == source.Replace("\n", "\r\n"), "源码多选未保留待办标记");
            TryDraftShortcut(Keys.Control | Keys.E);
            skipSingleTaskMarker = false;
            CopyDraftSelection();
            require(readClipboard() == source.Replace("\n", "\r\n"), "关闭选项后仍过滤了待办标记");

            DraftEditor.DocumentText = "甲\n乙\n\n丙";
            DraftEditor.SetSourceSelection(5, 1);
            long first = draft.Paragraphs[0].Id;
            quickParagraphStyle = DefaultQuickParagraphStyle;
            bool selectedTarget = false;
            void CheckRange(object sender, EventArgs args)
            {
                if (DraftEditor.SourceSelectionStart == 0 && DraftEditor.SourceSelectionLength > 1) selectedTarget = true;
            }
            DraftEditor.SelectionChanged += CheckRange;
            try
            {
                require(draftChrome.TryQuickParagraphStyle(first) && draft.Text == "- [ ] 甲\n乙\n\n丙" &&
                    DraftEditor.SelectedText == "丙" && draftChrome.TryQuickParagraphStyle(first) &&
                    draft.Text == "甲\n乙\n\n丙" && DraftEditor.SelectedText == "丙", "快捷待办破坏了续行或其他段落的选区");
                require(!selectedTarget, "切换快捷格式时短暂选中了目标整段");
            }
            finally { DraftEditor.SelectionChanged -= CheckRange; }
            foreach (var style in QuickParagraphStyles)
            {
                quickParagraphStyle = style.Marker;
                DraftEditor.DocumentText = "甲乙";
                long id = draft.Paragraphs[0].Id;
                bool handled = draftChrome.TryQuickParagraphStyle(id);
                if (style.Marker.Length == 0) require(!handled && draft.Text == "甲乙", "选择菜单仍改动正文");
                else require(handled && DraftParagraphStyle(draft.Paragraphs[0]) == style.Marker &&
                    draftChrome.TryQuickParagraphStyle(id) && draft.Text == "甲乙", "快捷格式未切回正文 · " + style.Label);
            }
        }
        finally
        {
            draft.Selected.Clear();
            quickParagraphStyle = oldStyle;
            skipSingleTaskMarker = oldSkip;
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
