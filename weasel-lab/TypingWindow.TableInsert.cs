using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private void QueueDraftTablePicker(int position, Point anchor)
    {
        // Let the old menu release mouse capture and finish its focus change.
        var session = draft;
        string source = draft.Text;
        Post(() =>
        {
            if (draft != session || draft.Text != source || DraftEditor.ReadOnly) return;
            draftInlineBar.Hide();
            draftParagraphMenu?.Dispose();
            var picker = new DraftTablePicker(this, (columns, rows) =>
            {
                if (draft == session && draft.Text == source && !DraftEditor.ReadOnly)
                    InsertDraftTable(position, columns, rows);
            });
            draftParagraphMenu = picker;
            picker.Closed += (_, _) =>
            {
                if (draftParagraphMenu == picker) draftParagraphMenu = null;
                Post(picker.Dispose);
                if (ContainsFocus) DraftEditor.Focus();
            };
            picker.Show(anchor);
        });
    }

    private sealed class DraftTablePicker : ToolStripDropDown
    {
        private const int MaxColumns = 10, MaxRows = 8;
        private readonly Action<int, int> insert;
        private readonly GridSurface surface = new();
        private readonly int cell, inset;
        private readonly Rectangle grid;
        private int columns, rows;
        private bool pressed;

        private sealed class GridSurface : Control
        {
            internal GridSurface() => DoubleBuffered = true;
        }

        internal DraftTablePicker(TypingWindow window, Action<int, int> insert)
        {
            this.insert = insert;
            int Px(int units) => window.DraftPopupPixels(units);
            cell = Px(26);
            inset = Math.Max(1, Px(2));
            grid = new Rectangle(Px(12), Px(40), MaxColumns * cell, MaxRows * cell);
            AccessibleName = "插入表格";
            Font = window.Font;
            BackColor = DraftPopupPaper;
            Renderer = new DraftPopupRenderer(window);
            Padding = new Padding(Px(1));
            ShowItemToolTips = false;
            surface.Size = new Size(grid.Right + grid.Left, grid.Bottom + Px(36));
            surface.BackColor = DraftPopupPaper;
            surface.Font = window.Font;
            surface.AccessibleRole = AccessibleRole.Table;
            surface.AccessibleDescription = "首行为表头，方向键选择，回车插入，Esc 取消";
            surface.Paint += PaintGrid;
            surface.MouseMove += (_, e) => PointAt(e.Location);
            surface.MouseDown += (_, e) => pressed = e.Button == MouseButtons.Left && PointAt(e.Location);
            surface.MouseUp += (_, e) =>
            {
                if (!pressed || e.Button != MouseButtons.Left) return;
                pressed = false;
                if (PointAt(e.Location)) Confirm();
            };
            Items.Add(new ToolStripControlHost(surface)
            {
                AutoSize = false, Size = surface.Size, Padding = Padding.Empty, Margin = Padding.Empty
            });
            window.StyleDraftDropDown(this);
            Choose(3, 3);
        }

        private bool PointAt(Point at)
        {
            if (!grid.Contains(at)) return false;
            Choose((at.X - grid.X) / cell + 1, (at.Y - grid.Y) / cell + 1);
            return true;
        }

        private void Choose(int width, int height)
        {
            width = Math.Clamp(width, 1, MaxColumns);
            height = Math.Clamp(height, 1, MaxRows);
            if (width == columns && height == rows) return;
            columns = width;
            rows = height;
            surface.AccessibleName = $"{columns} 列 × {rows} 行";
            surface.Invalidate();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.Left: Choose(columns - 1, rows); break;
                case Keys.Right: Choose(columns + 1, rows); break;
                case Keys.Up: Choose(columns, rows - 1); break;
                case Keys.Down: Choose(columns, rows + 1); break;
                case Keys.Enter: case Keys.Space: Confirm(); break;
                case Keys.Escape: Close(ToolStripDropDownCloseReason.Keyboard); break;
                default: return base.ProcessCmdKey(ref msg, keyData);
            }
            return true;
        }

        private void Confirm()
        {
            Close(ToolStripDropDownCloseReason.ItemClicked);
            insert(columns, rows);
        }

        private void PaintGrid(object sender, PaintEventArgs e)
        {
            var palette = DraftPalette.Current;
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
            var title = new Rectangle(grid.Left + inset, 0, grid.Width - 2 * inset, grid.Top);
            TextRenderer.DrawText(e.Graphics, AccessibleName, surface.Font, title, palette.Ink, flags);
            TextRenderer.DrawText(e.Graphics, surface.AccessibleName, surface.Font, title, palette.Accent,
                flags | TextFormatFlags.Right);
            var hint = new Rectangle(title.Left, grid.Bottom, title.Width, surface.Height - grid.Bottom);
            TextRenderer.DrawText(e.Graphics, "首行为表头 · 方向键选择，回车插入", surface.Font, hint,
                palette.SecondaryInk, flags | TextFormatFlags.EndEllipsis);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(palette.Selected);
            using var active = new Pen(palette.Accent);
            using var edge = new Pen(palette.Border);
            for (int y = 0; y < MaxRows; y++)
            for (int x = 0; x < MaxColumns; x++)
            {
                var bounds = new Rectangle(grid.Left + x * cell, grid.Top + y * cell, cell, cell);
                bounds.Inflate(-inset, -inset);
                using var path = DraftPopupFrame(bounds, inset * 2);
                bool selected = x < columns && y < rows;
                if (selected) e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(selected ? active : edge, path);
            }
        }
    }

    private void InsertDraftTable(int position, int columns, int rows)
    {
        // Insert at a boundary, never replace the current selection. Reuse any
        // blank lines already present and leave a way out below the last row.
        string source = draft.Text;
        int offset = draft.AtCaret(position)?.End ?? DraftInlineLineStart(position);
        var text = new StringBuilder();
        if (offset == source.Length && draft.CodeBlocks.Count > 0 && draft.CodeBlocks[^1] is { IsClosed: false } block)
        {
            if (!source.EndsWith('\n')) text.Append('\n');
            text.Append(block.Marker, block.FenceLength).Append("\n\n");
        }
        else if (offset > 0 && !source.AsSpan(0, offset).EndsWith("\n\n"))
            text.Append(source[offset - 1] == '\n' ? "\n" : "\n\n");

        int firstHeader = offset + text.Length + 2;
        text.Append('|');
        for (int column = 1; column <= columns; column++) text.Append(" 表头 ").Append(column).Append(" |");
        text.Append("\n|");
        for (int column = 0; column < columns; column++) text.Append(" --- |");
        for (int row = 1; row < rows; row++)
        {
            text.Append("\n|");
            for (int column = 0; column < columns; column++) text.Append("  |");
        }
        if (!source.AsSpan(offset).StartsWith("\n\n"))
            text.Append(offset < source.Length && source[offset] == '\n' ? "\n" : "\n\n");
        ReplaceDraftFormatting(offset, 0, text.ToString(), firstHeader, "表头 1".Length);
        DraftEditor.RevealWritingCaret();
    }

    private void VerifyDraftTableInsert(Action<bool, string> require)
    {
        DraftEditor.DocumentText = "";
        DraftEditor.ClearUndo();
        require(DraftEditor.RequestContextMenu(null) && draftBodyMenu.Items.OfType<ToolStripMenuItem>()
            .Any(item => item.Text == "插入表格" && item.Enabled), "空文档没有可用的表格入口");
        draftBodyMenu.Close();
        using var picker = new DraftTablePicker(this, (columns, rows) => InsertDraftTable(0, columns, rows));
        void Key(Keys key)
        {
            var message = Message.Create(picker.Handle, 0x0100, (IntPtr)key, IntPtr.Zero);
            require(picker.PreProcessMessage(ref message), "插入表格面板未处理按键 " + key);
        }
        Point anchor = DraftEditor.PointToScreen(new Point(16, 16));
        picker.Show(anchor);
        Key(Keys.Escape);
        require(!picker.Visible && draft.Text.Length == 0, "取消插入表格时改写了正文");
        picker.Show(anchor);
        Key(Keys.Left);
        Key(Keys.Up);
        require(draft.Text.Length == 0, "选择表格尺寸时提前改写了正文");
        Key(Keys.Enter);
        const string table = "| 表头 1 | 表头 2 |\n| --- | --- |\n|  |  |\n\n";
        require(draft.Text == table && DraftEditor.SourceSelectionStart == 2 &&
            DraftEditor.SourceSelectionLength == "表头 1".Length, "表格行列数、末尾空行或首个表头选区不符");
        DraftEditor.Undo();
        require(draft.Text.Length == 0, "空文档插入表格后无法一步撤销");

        const string source = "甲\n乙\n\n丙";
        DraftEditor.DocumentText = source;
        ShowDraftParagraphMenu(draft.Paragraphs[0].Id, anchor);
        var card = ((ToolStripControlHost)draftParagraphMenu.Items[0]).Control;
        require(card.Controls.OfType<Button>().Any(button => button.Text == "插入表格"), "段落菜单缺少表格入口");
        draftParagraphMenu.Close();
        DraftEditor.SetSourceSelection(0, source.Length);
        DraftEditor.ClearUndo();
        InsertDraftTable(1, 2, 2);
        require(draft.Text == "甲\n乙\n\n" + table + "丙" && DraftEditor.SourceSelectionStart == 7,
            "插入表格覆盖了原选区或改变了段落间距");
        DraftEditor.Undo();
        require(draft.Text == source, "段落下插入表格后未能一步撤销");
        DraftEditor.DocumentText = "~~~~\n甲";
        DraftEditor.ClearUndo();
        InsertDraftTable(0, 1, 1);
        require(draft.Text == "~~~~\n甲\n~~~~\n\n| 表头 1 |\n| --- |\n\n", "表格落入未闭合代码块");
        DraftEditor.Undo();
        require(draft.Text == "~~~~\n甲", "撤销表格时残留了补入的围栏");
    }
}
