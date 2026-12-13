using System;
using System.Drawing;

public sealed partial class TypingWindow
{
    private void VerifyDraftMathRendering(Action<bool, string> require)
    {
        if (!DraftEditor.IsRendered) ToggleDraftView();
        var editor = DraftEditor;
        foreach (var (open, close) in new[] { ("$", "$"), (@"\(", @"\)") })
        {
            string formula = open + "a*b*c + x_y + _k_" + close;
            string source = "*m* " + formula + " *n*";
            int start = source.IndexOf(open, StringComparison.Ordinal);
            int middle = source.IndexOf('b');
            editor.DocumentText = source;
            editor.RestoreViewport(Point.Empty);
            CheckVisible(source, start, start + formula.Length);
            require(IsItalic(source.IndexOf('m')) && IsItalic(source.IndexOf('n')),
                "公式左右的行内强调没有生效");
            require(!IsItalic(middle) && !IsItalic(source.IndexOf('k')) &&
                editor.SourceForCopy(start, formula.Length) == formula, "行内公式被解释为强调或复制时改变了源码");

            editor.ClearUndo();
            editor.ReplaceSourceRange(start + formula.Length - close.Length, close.Length, "");
            require(IsItalic(middle), "去掉行内公式结束符后未恢复 Markdown 强调");
            editor.Undo();
            require(editor.DocumentText == source && !IsItalic(middle), "撤销后行内公式未恢复");
        }

        foreach (var (open, close) in new[] { ("$$", "$$"), (@"\[", @"\]") })
        {
            string formula = open + "\n> p\n- [ ] q\\\n***\n***r***\n" + close;
            string source = "A\n\n" + formula + "\n\nZ";
            int start = source.IndexOf(open, StringComparison.Ordinal);
            int quote = source.IndexOf('>');
            int emphasis = source.IndexOf('r');
            editor.DocumentText = source;
            CheckDisplay();
            editor.ClearUndo();
            editor.ReplaceSourceRange(start + formula.Length - close.Length, close.Length, "");
            require(editor.HasListMarkers && IsItalic(emphasis), "删除公式结束符后未恢复待办和强调");
            editor.Undo();
            CheckDisplay();

            void CheckDisplay()
            {
                require(editor.DocumentText == source && editor.SourceForCopy(start, formula.Length) == formula,
                    "多行公式复制或撤销时丢失了定界符或行尾反斜杠");
                editor.SetSourceSelection(0, 1);
                Color normal = editor.SelectionColor;
                editor.SetSourceSelection(quote + 2, 1);
                require(editor.SelectionColor.ToArgb() == normal.ToArgb(), "多行公式里的大于号触发了引用配色");
                editor.SetSourceSelection(0, 0);
                editor.RestoreViewport(Point.Empty);
                CheckVisible(source, start, start + formula.Length);
                require(editor.GetPositionFromSourceIndex(quote).X == editor.GetPositionFromSourceIndex(0).X &&
                    !editor.HasListMarkers && !IsItalic(emphasis), "多行公式被解释为引用、待办或强调");
            }
        }

        bool IsItalic(int index)
        {
            editor.SetSourceSelection(index, 1);
            using var font = editor.SelectionFont;
            require(font != null, "无法读取公式测试字符的字体");
            return font.Italic;
        }

        void CheckVisible(string source, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                if (char.IsWhiteSpace(source[i])) continue;
                Point left = editor.GetPositionFromSourceIndex(i);
                Point right = editor.GetPositionFromSourceIndex(i + 1);
                require(right.Y > left.Y || right.X > left.X, $"公式字符被隐藏 · 位置 {i}");
            }
        }
    }
}
