using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private void VerifyDraftBlockRendering(Action<bool, string> require)
    {
        bool enabled = Enabled;
        try
        {
            Enabled = true;
            CheckDraftBlockFrames(require);
        }
        finally { Enabled = enabled; }
    }

    private void CheckDraftBlockFrames(Action<bool, string> require)
    {
        var editor = DraftEditor;
        if (!editor.IsRendered) ToggleDraftView();
        void Click(int px, int py)
        {
            IntPtr point = (IntPtr)((py << 16) | px);
            SendDraftSmokeMessage(editor.Handle, 0x0201, (IntPtr)1, point);
            SendDraftSmokeMessage(editor.Handle, 0x0202, IntPtr.Zero, point);
        }
        const string sample = "示例\n\n| 名称 | 公式 | 数量 |\n| :--- | :---: | ---: |\n" +
            "| 甲 | $a*b*c$ | 12 |\n| 乙 | $x_1^2$ | 5 |\n\n***\n\n下一段";
        editor.DocumentText = sample;
        editor.SetSourceSelection(0, 0);
        editor.RestoreViewport(Point.Empty);
        int header = sample.IndexOf('|');
        int body = sample.IndexOf('甲');
        int rule = sample.IndexOf("***", StringComparison.Ordinal);
        int left = editor.GetPositionFromSourceIndex(0).X;
        int top = editor.GetPositionFromSourceIndex(header).Y;
        int bottom = editor.GetPositionFromSourceIndex(body).Y;
        int y = editor.GetPositionFromSourceIndex(rule).Y;
        int x = editor.ClientSize.Width / 3;
        int paper = editor.BackColor.ToArgb();
        using var grid = editor.CaptureWritingFrame();
        require(grid.GetPixel(x, top + 5).ToArgb() != paper && grid.GetPixel(x, bottom).ToArgb() != paper,
            "表头及其分隔线没有绘制");
        require(Enumerable.Range(y, editor.WritingLineHeight).Any(i => grid.GetPixel(x, i).ToArgb() != paper),
            "星号分隔线没有横跨正文");
        editor.ClearUndo();
        int clickY = bottom + editor.WritingLineHeight / 2;
        Click(left + 20, clickY);
        require(editor.SelectedText == "甲", $"单击表格没有选中对应单元格 · {editor.SelectionStart}/{editor.SelectionLength}");
        require(TryDraftShortcut(Keys.Tab) && editor.SelectedText == "$a*b*c$" &&
            TryDraftShortcut(Keys.Shift | Keys.Tab) && editor.SelectedText == "甲", "表格内跨列定位错误");
        require(TryDraftShortcut(Keys.Escape) && draft.Text == sample && !editor.CanUndo,
            "结束表格源码编辑改动了文档或撤销历史");
        using var restored = editor.CaptureWritingFrame();
        require(restored.GetPixel(x, top + 5) == grid.GetPixel(x, top + 5), "Esc 未恢复表格");
        ToggleDraftView();
        using var raw = editor.CaptureWritingFrame();
        require(raw.GetPixel(x, top + 5).ToArgb() == raw.GetPixel(0, top + 5).ToArgb() &&
            !editor.IsRendered && draft.Text == sample, "源码模式下残留表格或意外修改了原文");
        require(editor.InTable(editor.SelectionStart) && !editor.MoveTableCell(false) &&
            !editor.MoveTableCell(true), "源码视图仍执行表格跳格");
        ToggleDraftView();
        editor.SetSourceSelection(0, header + 2);
        Click(left + 20, clickY);
        require(editor.SelectionLength == 0, "跨表格选区显示源码时，单击仍选中了整格");

        const string mixed = @"甲\|乙 $\|x\|$ 丙\|丁";
        editor.DocumentText = "| 首列 | 次列 |\n| --- | --- |\n| " + mixed + " | 乙 |\n\n";
        editor.SetSourceSelection(0, 0);
        editor.EndBlockEdit();
        require(TryDraftShortcut(Keys.Tab) && editor.SelectedText == "首列" &&
            TryDraftShortcut(Keys.Tab) && editor.SelectedText == "次列", "文首表格首次 Tab 跳过了首格");
        int cell = draft.Text.IndexOf(mixed, StringComparison.Ordinal);
        require(editor.InTable(cell) && editor.TableCellText(new DraftTableCell(cell, cell + mixed.Length)) ==
            @"甲|乙 $\|x\|$ 丙|丁", "单元格中的公式与普通转义竖线未分别处理");

        // Force the narrow-column fallback without resizing the user's window.
        int columns = editor.NativeTextClientWidth / 8 + 2;
        editor.DocumentText = "|" + string.Concat(Enumerable.Repeat(" 甲 |", columns)) +
            "\n|" + string.Concat(Enumerable.Repeat(" --- |", columns));
        editor.SetSourceSelection(0, 0);
        editor.EndBlockEdit();
        editor.RestoreViewport(Point.Empty);
        Click(left + 20, editor.GetPositionFromSourceIndex(0).Y + editor.WritingLineHeight / 2);
        require(editor.InTable(0) && editor.SelectionLength == 0, "窄列回退到源码后，单击仍选中了整格");

        editor.SetSourceSelection(0, 0);
        editor.DocumentText = string.Concat(Enumerable.Repeat(sample + "\n\n", 15));
        editor.RestoreViewport(Point.Empty);
        try
        {
            foreach (int direction in new[] { 1, -1 })
            {
                for (int n = 0; n < 20; n++)
                {
                    editor.ScrollWritingViewport(editor.GetViewport().Y + direction * 19);
                    editor.Update();
                }
                using var cached = editor.CaptureWritingFrame(fromScrollBuffer: true);
                using var full = editor.CaptureWritingFrame();
                int bad = 0, total = 0;
                for (int row = 1; row < full.Height - 1; row += 2)
                for (int col = left; col < full.Width - left; col += 7)
                {
                    if (cached.GetPixel(col, row) != full.GetPixel(col, row)) bad++;
                    total++;
                }
                require(bad < total / 1000, $"滚动表格、分隔线显示错位 · {direction} · {bad}/{total}");
            }
        }
        finally { editor.StopWritingMotion(); }
    }
}
