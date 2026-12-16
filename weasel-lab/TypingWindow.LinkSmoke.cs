using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

public sealed partial class TypingWindow
{
    private void VerifyDraftLinks(Action<bool, string> require)
    {
        const string web = "https://example.invalid/a_(b)?v=1#part";
        const string mail = "mailto:sample@example.invalid";
        const string sample = "[**文字**](" + web + " \"标题\")[邮件](" + mail + ")\n\n" +
            "`[代码](https://example.invalid)`\n\n![图片](https://example.invalid)";
        var document = DraftEditor;
        bool enabled = Enabled;
        string original = document.DocumentText;
        var opener = document.OpenMarkdownLink;
        var opened = new List<string>();
        try
        {
            Enabled = true;
            require(opener != null, "编辑器没有绑定链接打开动作");
            document.OpenMarkdownLink = opened.Add;
            document.DocumentText = sample;
            document.SetSourceSelection(0, 0);
            document.RestoreViewport(Point.Empty);
            Click("文");
            Click("字");
            Click("件");
            require(opened.Count == 3 && opened[0] == web && opened[1] == web && opened[2] == mail &&
                document.SourceSelectionStart == 0 && document.DocumentText == sample, "相邻或嵌套链接的目标错误，或点击移动了光标");
            Click("代码");
            Click("图片");
            Click("件", document.Width / 2);
            require(opened.Count == 3, "代码、图片或行尾空白误打开链接");
            // A synthetic mouse message does not hold the physical mouse button
            // down. Compare drag handoff with the same RichEdit without links.
            var drag = Drag();
            document.OpenMarkdownLink = null;
            var native = Drag();
            document.OpenMarkdownLink = opened.Add;
            require(opened.Count == 3 && drag == native && drag.Start > 0 && !document.Capture,
                "链接拖动误打开或未交还正文原生选区处理");
            ToggleDraftView();
            Click("文");
            require(opened.Count == 3 && document.DocumentText == sample, "源码或非链接区域误打开链接");
            string source = Path.Combine(Path.GetTempPath(), "one.md");
            require(TryExternalDraftLink(web, out _) && TryExternalDraftLink(mail, out _) &&
                !TryExternalDraftLink("file:///sample.exe", out _) && !TryExternalDraftLink("other:example", out _) &&
                DraftLinkFile("./two%20words.md", source) == Path.Combine(Path.GetTempPath(), "two words.md") &&
                DraftLinkFile("sample.exe", source) == null && DraftLinkFile("//example.invalid/a.md", source) == null,
                "链接目标类型过滤错误");
        }
        finally
        {
            if (!document.IsRendered) ToggleDraftView();
            document.OpenMarkdownLink = opener;
            document.DocumentText = original;
            Enabled = enabled;
        }

        Point At(string label)
        {
            Point point = document.GetPositionFromSourceIndex(sample.IndexOf(label, StringComparison.Ordinal));
            point.Offset(2, document.WritingLineHeight / 2);
            return point;
        }
        void Click(string label, int offset = 0)
        {
            Point point = At(label);
            point.Offset(offset, 0);
            Mouse(0x0201, point);
            Mouse(0x0202, point);
        }
        (int Start, int Length) Drag()
        {
            document.SetSourceSelection(0, 0);
            Point from = At("文"), to = At("件");
            Mouse(0x0201, from);
            Mouse(0x0200, to);
            Mouse(0x0202, to);
            return (document.SourceSelectionStart, document.SourceSelectionLength);
        }
        void Mouse(int message, Point point) => SendDraftSmokeMessage(document.Handle, message,
            message == 0x0202 ? IntPtr.Zero : (IntPtr)1, (IntPtr)((point.Y << 16) | point.X));
    }
}
