using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;

public sealed partial class TypingWindow
{
    private void VerifyDraftQuotes(Action<bool, string> require)
    {
        if (!DraftEditor.IsRendered) ToggleDraftView();
        const string sample = "正文\n\n> Quote *emphasis*\n>\n>下一行\n\n正文";
        DraftEditor.DocumentText = sample;
        int body = sample.IndexOf("Quote", StringComparison.Ordinal);
        int next = sample.IndexOf("下一行", StringComparison.Ordinal);
        DraftEditor.SetSourceSelection(body, 1);
        using var normal = DraftEditor.SelectionFont;
        DraftEditor.SetSourceSelection(sample.IndexOf("emphasis", StringComparison.Ordinal), 1);
        using var emphasis = DraftEditor.SelectionFont;
        require(normal?.Italic == false && emphasis?.Italic == true, "引用应为正体，并保留行内强调");
        DraftEditor.SetSourceSelection(0, 0);
        DraftEditor.RestoreViewport(Point.Empty);
        int left = DraftEditor.GetPositionFromSourceIndex(0).X;
        Point text = DraftEditor.GetPositionFromSourceIndex(body);
        Point following = DraftEditor.GetPositionFromSourceIndex(next);
        require(text.X > left && following.X == text.X &&
            DraftEditor.GetPositionFromSourceIndex(sample.Length - 2).X == left, "引用缩进与正文不符");
        int firstY = text.Y + DraftEditor.WritingLineHeight / 2;
        int lastY = following.Y + DraftEditor.WritingLineHeight / 2;
        using var image = DraftEditor.CaptureWritingFrame();
        int rule = image.GetPixel(left, firstY).ToArgb();
        require(rule != DraftEditor.BackColor.ToArgb() &&
            Enumerable.Range(firstY, lastY - firstY + 1).All(y => image.GetPixel(left, y).ToArgb() == rule),
            "相邻引用之间的竖线不连续");
        ToggleDraftView();
        require(DraftEditor.DocumentText == sample && DraftEditor.GetPositionFromSourceIndex(body - 2).X ==
            DraftEditor.GetPositionFromSourceIndex(0).X, "源码视图保留了引用缩进或改变了原文");
        ToggleDraftView();
        DraftEditor.DocumentText = "> 引用\n\n- [ ] 项目\n\n结尾";
        require(DraftEditor.HasListMarkers, "待办绘制没有启用");
        DraftEditor.DocumentText = "> 引用\n\n正文\n\n结尾";
        require(!DraftEditor.HasListMarkers && DraftEditor.GetPositionFromSourceIndex(2).X > left,
            "替换文档时丢失了相同首行的缩进，或仍在绘制已移除的待办");
        float zoom = DraftEditor.ZoomFactor;
        try
        {
            DraftEditor.SetDraftUiZoom(zoom * 1.1f);
            DraftEditor.DocumentText = "正文\n\n> " + new string('文', 140);
            DraftEditor.RestoreViewport(Point.Empty);
            Point start = DraftEditor.GetPositionFromSourceIndex(6);
            Point end = DraftEditor.GetPositionFromSourceIndex(DraftEditor.TextLength - 1);
            using var wrapped = DraftEditor.CaptureWritingFrame();
            int margin = DraftEditor.GetPositionFromSourceIndex(0).X;
            require(end.Y > start.Y && end.Y + 10 < wrapped.Height &&
                Enumerable.Range(start.Y + 10, end.Y - start.Y + 1).All(y => wrapped.GetPixel(margin, y).ToArgb() == rule),
                "缩放后文末引用的自动换行处出现断线");
        }
        finally { DraftEditor.SetDraftUiZoom(zoom); }
        DraftEditor.DocumentText = string.Concat(Enumerable.Repeat("正文\n\n> 引用一\n> 引用二\n\n", 40));
        DraftEditor.RestoreViewport(Point.Empty);
        try
        {
            foreach (int direction in new[] { 1, -1 })
            {
                for (int i = 0; i < 12; i++)
                {
                    DraftEditor.ScrollWritingViewport(DraftEditor.GetViewport().Y + direction * 13);
                    DraftEditor.Update();
                }
                using var cached = DraftEditor.CaptureWritingFrame(fromScrollBuffer: true);
                using var full = DraftEditor.CaptureWritingFrame();
                int lines = 0, differences = 0;
                for (int y = 1; y < full.Height - 1; y++)
                {
                    if (full.GetPixel(left, y).ToArgb() == rule) lines++;
                    if (cached.GetPixel(left, y).ToArgb() != full.GetPixel(left, y).ToArgb()) differences++;
                }
                require(lines > 0 && differences <= 2, $"滚动时引用竖线错位 · {lines}/{differences}");
            }
        }
        finally { DraftEditor.StopWritingMotion(); }
    }

    private void VerifyDraftExtensionRoundTrip(Action<bool, string> require)
    {
        const string source = "| 列一 | 列二 |\n| :--- | ---: |\n| A\\|B | $x_1^2$ |\n\n" +
            "$$\n\\sum_{i=1}^n x_i = a*b*c\n$$\n\n正文";
        string path = Path.Combine(Path.GetTempPath(), $"RAMREMPad-{Guid.NewGuid():N}.md");
        DraftTab original = activeDraftTab;
        var encoding = new UTF8Encoding(true);
        try
        {
            File.WriteAllText(path, source.Replace("\n", "\r\n"), encoding);
            OpenDraftPath(path);
            require(activeDraftTab != original && draft.Text == source && !activeDraftTab.Changed,
                "打开含表格和公式的文档时改变了原文");
            ToggleDraftView();
            ToggleDraftView();
            require(draft.Text == source && !activeDraftTab.Changed, "切换视图改动了表格或公式源码");
            DraftEditor.ReplaceSourceRange(source.Length, 0, "。");
            require(SaveDraftFile() && File.ReadAllBytes(path).SequenceEqual(
                encoding.GetPreamble().Concat(encoding.GetBytes((source + "。").Replace("\n", "\r\n")))),
                "编辑正文并保存时未保留表格、公式、编码或换行");
        }
        finally
        {
            if (activeDraftTab != original && activeDraftTab.Path == path)
            {
                activeDraftTab.SavedText = activeDraftTab.Document.DocumentText;
                CloseDraftTab(activeDraftTab);
            }
            File.Delete(path);
        }
    }
}
