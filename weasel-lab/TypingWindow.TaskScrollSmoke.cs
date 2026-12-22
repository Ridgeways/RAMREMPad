using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private async Task VerifyDraftTaskScrolling(Action<bool, string> require, Func<Func<bool>, Task> wait)
    {
        DraftTab original = activeDraftTab;
        bool enabled = Enabled;
        int originalZoom = draftZoomPercent;
        string text = string.Concat(Enumerable.Repeat("- [ ] 任务一\n- [x] 任务二\n1. 步骤一\n1. 步骤二\n\n", 64));
        DraftTab sample = OpenDraftTab(null, new DraftTextFile(text, DraftUtf8, "\n", null));
        try
        {
            Enabled = true;
            await wait(() => !draftChromePending && draftListNumbers.Any(n => n.Visible));
            DraftTaskBox box = draftTaskBoxes.First(b => b.Visible);
            DraftListNumber number = draftListNumbers.First(n => n.Visible);
            require(draftTaskBoxes.Where(b => b.Visible).All(OnTop) && OnTop(number),
                "首次显示待办或列表时正文挡住了可点击区域");
            ActivateDraftTab(original);
            await wait(() => !draftChromePending);
            ActivateDraftTab(sample);
            await wait(() => !draftChromePending);
            require(OnTop(box) && OnTop(number) && number.Text == "1." && box.StateIndex == 3 && !box.Checked,
                "切回标签后正文遮挡了待办框或列表序号");
            ClickTask(box, releaseInside: true);
            string marked = "- [x]" + text[5..];
            require(draft.Text == marked, "切回标签后勾选待办改变了错误的行");
            await wait(() => !draftChromePending);

            DraftScrollBar bar = draftChrome.EditorHost.Controls.OfType<DraftScrollBar>().Single();
            int start = bar.ThumbBounds.Top + bar.ThumbBounds.Height / 2;
            int previous = DraftEditor.GetViewport().Y;
            bool down = false, up = false, hidden = false;
            float cue = 0;
            void Presented(int y)
            {
                down |= y > previous;
                up |= y < previous;
                previous = y;
                cue = Math.Max(cue, draftChrome.WritingScrollCueAmount);
                hidden |= !draftTaskBoxes.Any(b => b.Visible) && !draftListNumbers.Any(n => n.Visible);
            }
            void Mouse(int message, int y) => SendDraftSmokeMessage(bar.Handle, message,
                message == 0x0202 ? IntPtr.Zero : (IntPtr)1, (IntPtr)((y << 16) | 1));

            sample.Document.WritingFramePresented += Presented;
            try
            {
                Mouse(0x0201, start);
                require(bar.Capture, "待办长文滚动条未捕获滑块");
                for (int i = 1; i <= 16; i++)
                {
                    Mouse(0x0200, start + Math.Min(i, 16 - i) * bar.ClientSize.Height / 12);
                    await Task.Delay(12);
                }
            }
            finally
            {
                Mouse(0x0202, start);
                sample.Document.WritingFramePresented -= Presented;
            }
            require(down && up && hidden, "待办长文拖动时没有双向呈现正文或残留了浮动控件");
            require(!SystemInformation.IsMenuAnimationEnabled || cue > 0, "连续拖动待办长文未触发复制动效");
            await wait(() => !DraftEditor.WritingWheelActive && !draftChromePending && box.Visible && number.Visible);
            require(OnTop(box) && OnTop(number) && box.Checked && box.StateIndex == 3 &&
                DraftEditor.GetViewport().Y == 0 && bar.Value == 0 && draft.Text == marked,
                "拖动返回顶部后待办状态、序号或正文位置不一致");

            // Check the actual cached pixels, including newly exposed pieces
            // of checkmarks and numbers at the two edges of a moving frame.
            int gutter = Math.Max(box.Right, number.Right) - DraftEditor.Left;
            int step = Math.Max(3, DraftEditor.WritingLineHeight / 3);
            foreach (int direction in new[] { 1, -1 })
            {
                for (int i = 0; i < 15; i++)
                {
                    DraftEditor.ScrollWritingViewport(DraftEditor.GetViewport().Y + direction * step);
                    DraftEditor.Update();
                }
                using Bitmap actual = DraftEditor.CaptureWritingFrame(fromScrollBuffer: true);
                using Bitmap expected = DraftEditor.CaptureWritingFrame();
                int ink = 0, differences = 0;
                for (int y = 1; y < actual.Height - 1; y += 2)
                    for (int x = 1; x < gutter; x += 2)
                    {
                        var pixel = expected.GetPixel(x, y);
                        if (pixel.ToArgb() != DraftEditor.BackColor.ToArgb()) ink++;
                        if (actual.GetPixel(x, y) != pixel) differences++;
                    }
                require(ink > 0 && differences <= ink / 20,
                    $"滚动缓存与完整绘制的待办和编号不一致 · 方向 {direction} · 差异 {differences}/{ink}");
            }
            DraftEditor.StopWritingMotion();

            const string styled = "- [ ] **甲乙** 丙\n\n另一段 *丁戊*";
            DraftEditor.DocumentText = styled;
            DraftEditor.ClearUndo();
            int selected = styled.IndexOf('丁');
            DraftEditor.SetSourceSelection(selected, 1);
            await wait(() => !draftChromePending && box.Visible && box.StateIndex == 3);
            var viewport = DraftEditor.GetViewport();
            int selectionChanges = 0;
            void SelectionChanged(object sender, EventArgs e) => selectionChanges++;
            DraftEditor.SelectionChanged += SelectionChanged;
            try
            {
                ClickTask(box, releaseInside: true);
                await wait(() => !draftChromePending);
                require(box.Checked && draft.Text == "- [x]" + styled[5..] && selectionChanges == 0 &&
                    DraftEditor.SourceSelectionStart == selected && DraftEditor.SourceSelectionLength == 1 &&
                    DraftEditor.GetViewport() == viewport, "勾选待办时移动了正文选区、视口或破坏了相邻的加粗标记");
                ClickTask(box, releaseInside: true);
                await wait(() => !draftChromePending);
                require(!box.Checked && draft.Text == styled && selectionChanges == 0, "取消待办时正文或选区未原样保留");
            }
            finally { DraftEditor.SelectionChanged -= SelectionChanged; }
            DraftEditor.Undo();
            require(draft.Text == "- [x]" + styled[5..], "取消待办没有独立撤销");
            DraftEditor.Redo();
            require(draft.Text == styled, "待办重做改变了正文");

            foreach (int percent in new[] { DraftZoomMinimum, DraftZoomDefault, DraftZoomMaximum })
            {
                SetDraftUiZoom(percent, persist: false);
                string tail = percent == DraftZoomDefault ? "- [ ] 单行" : "- [ ] 第一行\n- [ ] 末行";
                DraftEditor.DocumentText = tail;
                DraftEditor.SetSourceSelection(tail.Length, 0);
                int last = tail.LastIndexOf('[') + 1;
                await wait(() => !draftChromePending && draftTaskBoxes.Any(b => b.Visible && b.StateIndex == last));
                var target = draftTaskBoxes.Single(b => b.Visible && b.StateIndex == last);
                var bounds = target.Bounds;
                var body = DraftEditor.GetPositionFromSourceIndex(last + 3);
                require(OnTop(target) && bounds.Left >= DraftEditor.Left && bounds.Right < DraftEditor.Left + body.X,
                    "缩放后末行的待办框被遮挡、裁切或侵入正文");
                for (int i = 0; i < 5; i++)
                {
                    SendDraftSmokeMessage(target.Handle, 0x0200, IntPtr.Zero, Center(target));
                    QueueDraftChrome();
                    await wait(() => !draftChromePending);
                    require(OnTop(target) && target.Bounds == bounds, "悬停刷新时待办框移动或被遮挡");
                }
                ClickTask(target, releaseInside: false);
                require(draft.Text == tail, "拖出待办框再松开仍然勾选了任务");
                ClickTask(target, releaseInside: true);
                require(draft.Text == tail[..last] + "x" + tail[(last + 1)..], "单行或末行的待办无法原位勾选");
                VerifyListSelectionGaps(require);
            }
        }
        finally
        {
            SetDraftUiZoom(originalZoom, persist: false);
            Enabled = enabled;
            ActivateDraftTab(original);
            sample.SavedText = sample.Document.DocumentText;
            CloseDraftTab(sample);
        }

        bool OnTop(Control marker) => marker.Visible && draftChrome.EditorHost.GetChildAtPoint(
            new Point(marker.Left + marker.Width / 2, marker.Top + marker.Height / 2),
            GetChildAtPointSkip.Invisible) == marker;

        static IntPtr Center(Control marker) => (IntPtr)(((marker.Height / 2) << 16) | (marker.Width / 2));
        void ClickTask(DraftTaskBox task, bool releaseInside)
        {
            SendDraftSmokeMessage(task.Handle, 0x0201, (IntPtr)1, Center(task));
            require(task.Capture, "鼠标按下时待办框没有捕获鼠标");
            SendDraftSmokeMessage(task.Handle, 0x0202, IntPtr.Zero, releaseInside ? Center(task) : (IntPtr)task.Width);
            require(!task.Capture, "鼠标松开后待办框仍占用鼠标");
        }
    }

    private void VerifyListSelectionGaps(Action<bool, string> require)
    {
        var document = DraftEditor;
        const string first = "- [ ] 第一项";
        const string last = "- [x] 第二项";
        const string sample = first + "\n\n" + last;
        document.DocumentText = sample;
        document.SetSourceSelection(0, sample.Length);
        document.RestoreViewport(Point.Empty);
        int gap = first.Length + 1;
        Point marker = document.GetPositionFromSourceIndex(gap);
        Point next = document.GetPositionFromSourceIndex(gap + 1 + 6);
        require(marker.X == document.GetPositionFromSourceIndex(6).X && marker.X == next.X,
            "两行待办之间的选区没有与正文对齐");
        using (var frame = document.CaptureWritingFrame())
        {
            int y = (marker.Y + next.Y) / 2;
            int paper = document.BackColor.ToArgb();
            require(frame.GetPixel(marker.X + 1, y).ToArgb() != paper &&
                frame.GetPixel(marker.X - 2, y).ToArgb() == paper, "空行选区未从待办正文左侧开始绘制");
        }

        document.ReplaceSourceRange(gap + 1, 6, "");
        require(X(gap) == X(gap + 1) && X(gap) < marker.X, "取消下一段的缩进后分隔行仍保留缩进");
        document.Undo();
        require(document.DocumentText == sample && X(gap) == marker.X, "撤销待办格式后分隔行未还原");
        foreach (string prefix in new[] { "1. ", "1234. ", "> ", "- " })
        {
            string pair = prefix + "甲\n\n\n" + prefix + "乙";
            document.DocumentText = pair;
            document.SetSourceSelection(0, pair.Length);
            int x = X(prefix.Length);
            require(X(prefix.Length + 2) == x && X(prefix.Length + 3) == x && X(pair.Length - 1) == x,
                "列表或引用之间连续空行的选区未与正文对齐");
        }
        document.DocumentText = "1. 甲\n    \n乙";
        require(X(5) == X(document.TextLength - 1), "包含空格的分隔行误用上方编号的缩进");

        int X(int index) => document.GetPositionFromSourceIndex(index).X;
    }
}
