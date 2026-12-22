using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private readonly List<DraftTaskBox> draftTaskBoxes = new();
    private readonly List<DraftListNumber> draftListNumbers = new();

    private void HideDraftListControls()
    {
        foreach (var box in draftTaskBoxes) box.Hide();
        foreach (var label in draftListNumbers) label.Hide();
    }

    private void PaintDraftListMarkers(TrialDocumentEditor document, IntPtr dc, Rectangle clip)
    {
        if (document != editor || clip.IsEmpty) return;
        // A box or number may cross a strip boundary. Include the line on
        // either side and let the DC clip the paint, including partial rows.
        int pad = document.WritingLineHeight;
        int from = document.GetCharIndexFromPosition(new Point(0, Math.Max(0, clip.Top - pad)));
        int to = document.GetCharIndexFromPosition(new Point(document.NativeTextClientWidth - 1,
            Math.Min(document.ClientSize.Height - 1, clip.Bottom + pad)));
        using var graphics = Graphics.FromHdc(dc);
        graphics.IntersectClip(clip);
        UpdateDraftTaskBoxes(from, to, graphics, clip);
    }

    // Share geometry and drawing between the moving document and its
    // accessible controls. Never move child windows while painting a strip.
    private void UpdateDraftTaskBoxes(int from, int to, Graphics graphics = null, Rectangle clip = default)
    {
        if (!DraftEditor.IsRendered || !DraftEditor.HasListMarkers)
        {
            if (graphics == null && (draftTaskBoxes.Count != 0 || draftListNumbers.Count != 0))
                HideDraftListControls();
            return;
        }
        if (graphics == null) clip = DraftEditor.ClientRectangle;
        float zoom = DraftEditor.ZoomFactor;
        float dpi = DraftEditor.DeviceDpi / 96f * zoom;
        int target = (int)Math.Round(26 * dpi);
        float lineHeight = DraftEditor.Font.GetHeight(DraftEditor.DeviceDpi) * zoom;
        int rowHeight = Math.Max(1, (int)Math.Ceiling(lineHeight));
        int taskGap = (int)Math.Round(4 * dpi);
        int numberGap = (int)Math.Round(8 * dpi);
        int numberTop = (int)Math.Round(3 * dpi);
        int tasks = 0, numbers = 0;
        Font numberFont = null;
        try
        {
            foreach (var marker in DraftEditor.VisibleListMarkers(from, to, rowHeight))
            {
                Point point = marker.Position;
                if (marker.Number != null)
                {
                    Rectangle bounds = new(0, point.Y + numberTop, Math.Max(1, point.X - numberGap), rowHeight);
                    if (!bounds.IntersectsWith(clip)) continue;
                    if (graphics == null) PlaceDraftNumber(numbers++, bounds, marker.Number, zoom);
                    else
                    {
                        numberFont ??= DraftNumberFont(DraftEditor.Font, zoom);
                        DrawDraftNumber(graphics, bounds, marker.Number, numberFont);
                    }
                }
                else
                {
                    int center = DraftEditor.WritingParagraphCenter(marker.StateIndex, point.Y);
                    Rectangle bounds = new(point.X - target - taskGap, center - target / 2, target, target);
                    if (!bounds.IntersectsWith(clip)) continue;
                    if (graphics == null) PlaceDraftTask(tasks++, bounds, marker.StateIndex, marker.Completed);
                    else DrawDraftTask(graphics, bounds, marker.Completed, false);
                }
            }
        }
        finally { numberFont?.Dispose(); }
        if (graphics != null) return;
        for (int i = tasks; i < draftTaskBoxes.Count; i++) draftTaskBoxes[i].Hide();
        for (int i = numbers; i < draftListNumbers.Count; i++) draftListNumbers[i].Hide();
    }

    private void PlaceDraftTask(int index, Rectangle bounds, int stateIndex, bool completed)
    {
        if (index == draftTaskBoxes.Count)
        {
            var created = new DraftTaskBox(draftChrome);
            created.Click += (_, _) => ToggleDraftTask(created);
            draftTaskBoxes.Add(created);
            draftChrome.EditorHost.Controls.Add(created);
        }
        DraftTaskBox box = draftTaskBoxes[index];
        box.StateIndex = stateIndex;
        box.Checked = completed;
        PlaceDraftListControl(box, bounds);
    }

    private void PlaceDraftListControl(Control control, Rectangle bounds)
    {
        bounds.Offset(DraftEditor.Location);
        if (control.Bounds != bounds) control.Bounds = bounds;
        // Adding a visible child puts it behind an existing RichEdit. Visibility
        // alone says nothing about which window gets the click.
        var siblings = draftChrome.EditorHost.Controls;
        if (siblings.GetChildIndex(control) > siblings.GetChildIndex(DraftEditor)) control.BringToFront();
        if (!control.Visible) control.Show();
    }

    private void PlaceDraftNumber(int index, Rectangle bounds, string number, float zoom)
    {
        if (index == draftListNumbers.Count)
        {
            var created = new DraftListNumber { Font = DraftEditor.Font, Visible = false };
            draftListNumbers.Add(created);
            draftChrome.EditorHost.Controls.Add(created);
        }
        DraftListNumber label = draftListNumbers[index];
        label.Font = DraftEditor.Font;
        label.Text = number;
        label.Zoom = zoom;
        PlaceDraftListControl(label, bounds);
        label.Invalidate();
    }

    private static Font DraftNumberFont(Font source, float zoom) =>
        new(source.FontFamily, source.SizeInPoints * zoom, FontStyle.Regular, GraphicsUnit.Point);

    private static void DrawDraftNumber(Graphics graphics, Rectangle bounds, string text, Font font)
    {
        TextRenderer.DrawText(graphics, text, font, bounds, TrialDocumentEditor.SecondaryInk,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.PreserveGraphicsTranslateTransform);
    }

    private sealed class DraftListNumber : Label
    {
        public float Zoom { get; set; } = 1;

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(TrialDocumentEditor.Paper);
            using var font = DraftNumberFont(Font, Zoom);
            DrawDraftNumber(e.Graphics, ClientRectangle, Text, font);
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
        bool previous = writingEditor;
        writingEditor = true;
        try
        {
            DraftEditor.EditKeepingViewport(() =>
            {
                if (!DraftEditor.TryToggleTask(index, out bool completed)) return;
                UpdateDraftDocument(index, 1);
                box.Checked = completed;
            });
        }
        finally { writingEditor = previous; }
    }

    private sealed class DraftTaskBox : CheckBox
    {
        public int StateIndex { get; set; }
        private readonly TrialParagraphChrome chrome;
        private int pressedIndex = -1;
        private bool hovered;

        public DraftTaskBox(TrialParagraphChrome chrome)
        {
            this.chrome = chrome;
            AccessibleName = "待办事项";
            Visible = false;
            AutoCheck = false;
            TabStop = false;
            Cursor = Cursors.Hand;
            BackColor = TrialDocumentEditor.Paper;
            SetStyle(ControlStyles.Selectable, false);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
        protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible)
            {
                hovered = false;
                pressedIndex = -1;
                if (Capture) Capture = false;
            }
            base.OnVisibleChanged(e);
        }

        protected override void WndProc(ref Message message)
        {
            if (chrome.HandleStylePointer(this, ref message, StateIndex)) return;
            // Keep focus and the text caret in the editor. Confirm against the
            // same row and local hit area even if the document scrolled.
            const int down = 0x0201, up = 0x0202, doubleClick = 0x0203, captureChanged = 0x0215;
            if (message.Msg == captureChanged) pressedIndex = -1;
            if (message.Msg is down or doubleClick)
            {
                Capture = true;
                pressedIndex = Capture ? StateIndex : -1;
                return;
            }
            if (message.Msg == up && pressedIndex >= 0)
            {
                bool toggle = Visible && Capture && pressedIndex == StateIndex &&
                    ClientRectangle.Contains(new Point(unchecked((int)message.LParam.ToInt64())));
                pressedIndex = -1;
                Capture = false;
                if (toggle) OnClick(EventArgs.Empty);
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(TrialDocumentEditor.Paper);
            DrawDraftTask(e.Graphics, ClientRectangle, Checked, hovered);
        }
    }

    private static void DrawDraftTask(Graphics graphics, Rectangle bounds, bool completed, bool hover)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float dpi = bounds.Width / 26f;
        float side = 16 * dpi;
        var rect = new RectangleF(bounds.Left + (bounds.Width - side) / 2, bounds.Top + (bounds.Height - side) / 2, side, side);
        using var shape = DraftChromeShape(rect, 4 * dpi);
        using var fill = new SolidBrush(completed ? DraftPalette.Current.LocalSignal :
            hover ? DraftPalette.Current.Selected : TrialDocumentEditor.Hover);
        graphics.FillPath(fill, shape);
        using var border = new Pen(hover ? TrialDocumentEditor.Accent :
            completed ? DraftPalette.Current.LocalSignal : Color.FromArgb(164, TrialDocumentEditor.Accent), 1.15f * dpi);
        graphics.DrawPath(border, shape);
        if (!completed) return;

        using var mark = new Pen(DraftPalette.Current.OnLocalSignal, 1.6f * dpi)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        graphics.DrawLines(mark, new[] { new PointF(rect.Left + 3.8f * dpi, rect.Top + 8.2f * dpi),
            new PointF(rect.Left + 6.8f * dpi, rect.Top + 11.2f * dpi), new PointF(rect.Left + 12.4f * dpi, rect.Top + 5.2f * dpi) });
    }
}
