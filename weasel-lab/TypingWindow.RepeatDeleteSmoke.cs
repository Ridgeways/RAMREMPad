using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private static async Task VerifyDraftInsertPaint(Action<bool, string> require)
    {
        // An edit in a short viewport forces a synchronous native scroll
        // before RichEdit delivers the corresponding text change.
        using var host = new Form { ShowInTaskbar = false, ClientSize = new Size(600, 170) };
        using var document = new TrialDocumentEditor { Dock = DockStyle.Fill };
        host.Controls.Add(document);
        host.Show();
        document.Focus();
        await Task.Yield();
        const string seed = "一行文字\n`id`\n";
        string body = string.Concat(Enumerable.Repeat("长段落带有行内标记 `item`。\n", 110));
        document.DocumentText = seed;
        document.ClearUndo();
        document.SetSourceSelection(seed.Length, 0);
        document.ScrollToCaret();
        document.Refresh();
        document.ReplaceSourceRange(seed.Length, 0, body);
        document.Update();
        require(document.DocumentText == seed + body && document.GetCharIndexFromPosition(Point.Empty) > seed.Length,
            "长段插入没有越过原视口或文字丢失");
        document.Undo();
        require(document.DocumentText == seed, "长段插入无法撤销");
        document.Redo();
        document.AppendText(body);
        document.Refresh();
        require(document.DocumentText == seed + body + body, "长段重做后追加文字失败");
    }

    // Count actual offscreen renders triggered by a native edit, before
    // sampling the buffer. A plain RichEdit paint will skip WM_PRINTCLIENT.
    private sealed class RepeatPaintProbe : NativeWindow, IDisposable
    {
        internal int Count;
        internal RepeatPaintProbe(Control document) => AssignHandle(document.Handle);
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0318 && m.WParam != IntPtr.Zero) Count++;
            base.WndProc(ref m);
        }
        public void Dispose() => ReleaseHandle();
    }

    private async Task VerifyDraftRepeatDelete(Action<bool, string> require)
    {
        var original = activeDraftTab;
        bool enabled = Enabled;
        const string heading = "# 保持不变的标题\n\n";
        string text = heading + new string('字', 63) + "\n" + new string('文', 62) + "\n\n结尾";
        var page = OpenDraftTab(null, new DraftTextFile(text, DraftUtf8, "\n", null));
        var document = page.Document;
        try
        {
            Enabled = true;
            document.Focus();
            using var probe = new RepeatPaintProbe(document);
            foreach (bool forward in new[] { false, true })
            {
                document.DocumentText = text;
                document.ClearUndo();
                int caret = heading.Length + (forward ? 40 : 85);
                document.SetSourceSelection(caret, 0);
                document.RestoreViewport(Point.Empty);
                await Task.Yield();
                document.Update();
                string expected = text;
                using var reference = document.CaptureWritingFrame();
                int top = document.GetViewport().Y;
                int end = Math.Min(reference.Height, document.GetPositionFromCharIndex(heading.Length).Y - 2);
                int ink = 0;
                for (int i = 0; i < 47; i++)
                {
                    int key = forward ? 46 : 8;
                    IntPtr flags = (IntPtr)(i == 0 ? 1 : 0x40000001);
                    probe.Count = 0;
                    SendDraftSmokeMessage(document.Handle, 0x0100, (IntPtr)key, flags);
                    if (!forward && document.TextLength == expected.Length)
                        SendDraftSmokeMessage(document.Handle, 0x0102, (IntPtr)key, flags);
                    document.Update();
                    expected = expected.Remove(forward ? caret : --caret, 1);
                    require(page.Session.Text == expected && document.SourceSelectionStart == caret &&
                        document.GetViewport().Y == top, $"连续删除在第 {i + 1} 次改变了其他文字、光标或视口");
                    require(probe.Count > 0, "连续删除跳过完整帧，可能露出未渲染的正文");
                    if (i % 5 == 0 || i is >= 19 and <= 25)
                    {
                        using var frame = document.CaptureWritingFrame(fromScrollBuffer: true);
                        for (int y = 1; y < end; y += 2)
                            for (int x = 1; x < frame.Width; x += 2)
                            {
                                var pixel = reference.GetPixel(x, y);
                                if (pixel.ToArgb() != document.BackColor.ToArgb()) ink++;
                                require(pixel == frame.GetPixel(x, y), "连续删除使未编辑的标题区域闪动");
                            }
                        await Task.Yield();
                    }
                }
                require(ink > 0 && document.CanUndo, "连续删除缺少可核对的标题或撤销记录");
                for (int i = 0; i < 47 && document.CanUndo && page.Session.Text != text; i++) document.Undo();
                require(page.Session.Text == text, "连续删除跨行后撤销未能恢复原段");
            }
        }
        finally
        {
            ActivateDraftTab(original);
            page.SavedText = page.Session.Text;
            CloseDraftTab(page);
            Enabled = enabled;
        }
    }
}
