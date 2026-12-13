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
        string text = string.Concat(Enumerable.Repeat("- [ ] 任务一\n- [x] 任务二\n1. 步骤一\n1. 步骤二\n\n", 64));
        DraftTab sample = OpenDraftTab(null, new DraftTextFile(text, DraftUtf8, "\n", null));
        try
        {
            Enabled = true;
            await wait(() => !draftChromePending && draftListNumbers.Any(n => n.Visible));
            DraftTaskBox box = draftTaskBoxes.First(b => b.Visible);
            DraftListNumber number = draftListNumbers.First(n => n.Visible);
            ActivateDraftTab(original);
            await wait(() => !draftChromePending);
            ActivateDraftTab(sample);
            await wait(() => !draftChromePending);
            require(OnTop(box) && OnTop(number) && number.Text == "1." && box.StateIndex == 3 && !box.Checked,
                "切回标签后正文遮挡了待办框或列表序号");
            ToggleDraftTask(box);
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
        }
        finally
        {
            Enabled = enabled;
            ActivateDraftTab(original);
            sample.SavedText = sample.Document.DocumentText;
            CloseDraftTab(sample);
        }

        bool OnTop(Control marker) => marker.Visible && draftChrome.EditorHost.GetChildAtPoint(
            new Point(marker.Left + marker.Width / 2, marker.Top + marker.Height / 2),
            GetChildAtPointSkip.Invisible) == marker;
    }
}
