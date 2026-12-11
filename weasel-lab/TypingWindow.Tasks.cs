using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private readonly List<DraftTaskBox> draftTaskBoxes = new();
    private readonly List<DraftListNumber> draftListNumbers = new();

    private void UpdateDraftTaskBoxes(int from, int to)
    {
        float dpi = DraftEditor.DeviceDpi / 96f * DraftUiScale;
        int width = (int)Math.Round(22 * dpi);
        int height = (int)Math.Round(24 * dpi);
        float lineHeight = DraftEditor.Font.GetHeight(DraftEditor.DeviceDpi) * DraftEditor.ZoomFactor;
        int center = (int)Math.Round((lineHeight - height) / 2 + 4 * dpi);
        int count = 0;
        foreach (var task in DraftEditor.VisibleTasks(from, to))
        {
            if (count == draftTaskBoxes.Count)
            {
                var created = new DraftTaskBox();
                created.Click += (_, _) => ToggleDraftTask(created);
                draftTaskBoxes.Add(created);
                draftChrome.EditorHost.Controls.Add(created);
                created.BringToFront();
            }
            DraftTaskBox box = draftTaskBoxes[count++];
            box.StateIndex = task.StateIndex;
            box.Checked = task.Completed;
            int x = DraftEditor.Left + Math.Max(0, task.Position.X - width - (int)Math.Round(dpi));
            int y = DraftEditor.Top + task.Position.Y + center;
            box.SetBounds(x, y, width, height);
            box.Show();
        }
        for (int i = count; i < draftTaskBoxes.Count; i++) draftTaskBoxes[i].Hide();
        UpdateDraftListNumbers(from, to, dpi, lineHeight);
    }

    private void UpdateDraftListNumbers(int from, int to, float dpi, float lineHeight)
    {
        int count = 0;
        int gap = (int)Math.Round(8 * dpi);
        foreach (var item in DraftEditor.VisibleOrderedLabels(from, to))
        {
            if (count == draftListNumbers.Count)
            {
                var created = new DraftListNumber { Font = DraftEditor.Font };
                draftListNumbers.Add(created);
                draftChrome.EditorHost.Controls.Add(created);
                created.BringToFront();
            }
            DraftListNumber label = draftListNumbers[count++];
            label.Text = item.Number;
            label.Zoom = DraftEditor.ZoomFactor;
            label.SetBounds(DraftEditor.Left, DraftEditor.Top + item.Position.Y + (int)Math.Round(3 * dpi),
                Math.Max(1, item.Position.X - gap), (int)Math.Ceiling(lineHeight));
            label.Show();
            label.Invalidate();
        }
        for (int i = count; i < draftListNumbers.Count; i++) draftListNumbers[i].Hide();
    }

    private sealed class DraftListNumber : Label
    {
        public float Zoom { get; set; } = 1;

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(TrialDocumentEditor.Paper);
            using var font = new Font(Font.FontFamily, Font.SizeInPoints * Zoom, FontStyle.Regular, GraphicsUnit.Point);
            TextRenderer.DrawText(e.Graphics, Text, font, ClientRectangle, TrialDocumentEditor.SecondaryInk,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        protected override void WndProc(ref Message message)
        {
            const int NonClientHitTest = 0x0084;
            if (message.Msg == NonClientHitTest) { message.Result = new IntPtr(-1); return; }
            base.WndProc(ref message);
        }
    }

    private void ToggleDraftTask(DraftTaskBox box)
    {
        int index = box.StateIndex;
        var (start, length) = DraftEditor.TaskPrefixForState(index);
        if (length == 0) return;
        bool completed = draft.Text[index] != ' ';
        // RichEdit snaps selections inside hidden text to the edges of the run.
        string prefix = draft.Text[start..index] + (completed ? " " : "x") + draft.Text[(index + 1)..(start + length)];
        Point viewport = DraftEditor.GetViewport();
        ReplaceDraftFormatting(start, length, prefix, DraftEditor.SourceSelectionStart, DraftEditor.SourceSelectionLength);
        DraftEditor.RestoreViewport(viewport);
        box.Checked = !completed;
    }

    private sealed class DraftTaskBox : CheckBox
    {
        public int StateIndex { get; set; }

        public DraftTaskBox()
        {
            AccessibleName = "待办事项";
            AutoCheck = false;
            TabStop = false;
            Cursor = Cursors.Hand;
            BackColor = TrialDocumentEditor.Paper;
            SetStyle(ControlStyles.Selectable, false);
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }
        protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            graphics.Clear(TrialDocumentEditor.Paper);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float dpi = DeviceDpi / 96f * DraftControlUiScale(this);
            float side = 14 * dpi;
            var rect = new RectangleF((Width - side) / 2, (Height - side) / 2, side, side);
            using var shape = DraftChromeShape(rect, 3 * dpi);
            bool hover = ClientRectangle.Contains(PointToClient(MousePosition));
            if (Checked || hover)
            {
                using var fill = new SolidBrush(Checked ? DraftPalette.Current.LocalSignal : TrialDocumentEditor.Hover);
                graphics.FillPath(fill, shape);
            }
            using var border = new Pen(hover || Checked ? TrialDocumentEditor.Accent : TrialDocumentEditor.SecondaryInk, 1.25f * dpi);
            graphics.DrawPath(border, shape);
            if (!Checked) return;

            using var mark = new Pen(DraftPalette.Current.OnLocalSignal, 1.6f * dpi)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            graphics.DrawLines(mark, new[] { new PointF(rect.Left + 3.3f * dpi, rect.Top + 7.2f * dpi),
                new PointF(rect.Left + 6 * dpi, rect.Top + 10 * dpi), new PointF(rect.Left + 11 * dpi, rect.Top + 4.3f * dpi) });
        }
    }
}
