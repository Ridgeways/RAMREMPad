using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private readonly List<DraftReviewMarker> draftReviewMarkers = new();

    private bool HideProposalHints()
    {
        bool any = false;
        foreach (var marker in draftReviewMarkers)
        {
            if (!marker.Visible || marker.Item?.Proposal == null) continue;
            marker.Item.PreviewHidden = true;
            marker.Hide();
            any = true;
        }
        if (any) QueueDraftChrome();
        return any;
    }

    private IEnumerable<(int Start, int Length)> PendingReviewRanges()
    {
        foreach (var item in draft.Reviews)
        {
            if (item.Automatic || item.Stale || item.Length <= 0) continue;
            if (CanApplyDraftProposal(item) && !item.PreviewHidden)
            {
                foreach (var edit in item.ProposalChanges)
                    if (edit.Length > 0) yield return (item.Start + edit.Offset, edit.Length);
            }
            else if (item.Request != null || draftReplies.Exists(reply => reply.Review == item))
                yield return (item.Start, item.Length);
        }
    }

    private void UpdateDraftReviewMarkers(int from, int to)
    {
        var document = DraftEditor;
        if (document.WritingWheelActive || compositionHidden || draft.Reviews.Count == 0)
        {
            HideDraftReviewMarkers();
            return;
        }
        var occupied = new List<Rectangle>();
        int gap = DraftPopupPixels(4), count = 0;
        bool trayVisible = popup.IsShowing;
        if (trayVisible)
        {
            Rectangle tray = document.RectangleToClient(RectangleToScreen(popup.VisibleBounds));
            occupied.Add(Rectangle.Inflate(tray, gap, gap));
        }
        int arrow = DraftPopupPixels(3);
        int width = document.NativeTextClientWidth;
        int height = document.ClientSize.Height;
        foreach (var item in draft.Reviews)
        {
            if (item.Automatic || item.Stale || item.Length <= 0 || item.End < from || item.Start > to) continue;
            if (trayVisible && !CanEditBeforeComposition(item)) continue;
            if (!CanApplyDraftProposal(item))
            {
                if (item.Request == null && !draftReplies.Exists(reply => reply.Review == item)) continue;
                var size = new Size(DraftPopupPixels(52), DraftPopupPixels(20));
                var bounds = document.DraftReviewMarkerBounds(item.Start, item.End, from, to, size,
                    DraftPopupPixels(17), gap, occupied);
                if (!bounds.IsEmpty) Place(item, bounds, null, bounds.Width != size.Width, 0, false);
                continue;
            }
            if (item.PreviewHidden) continue;
            foreach (var edit in item.ProposalChanges)
            {
                int at = item.Start + edit.Offset;
                if (at > to || at + edit.Length < from) continue;
                int visibleAt = Math.Max(at, from);
                Point start = document.GetPositionFromSourceIndex(visibleAt);
                if (start.Y >= height || start.Y + document.WritingLineHeight <= 0) continue;
                Point end = document.GetPositionFromSourceIndex(at + edit.Length);
                int x = start.X;
                if (edit.Length > 0)
                    x += end.Y == start.Y && end.X > start.X ? (end.X - start.X) / 2 : document.WritingLineHeight / 3;

                string value = edit.Replacement.Replace("\r", "").Replace("\n", "↵").Replace("\t", "⇥");
                string caption = edit.Length == 0 ? "＋" + value : value.Length == 0 ? "删除" : value;
                if (string.IsNullOrWhiteSpace(caption)) caption = "空格";
                int pad = DraftPopupPixels(6);
                int limit = Math.Min(width - 2 * gap, DraftPopupPixels(380));
                if (limit <= 2 * pad) continue;
                Size text = TextRenderer.MeasureText(caption, draftChrome.EditorHost.Font,
                    new Size(limit - 2 * pad, 0), DraftReviewMarker.CaptionFlags);
                int w = Math.Min(limit, Math.Max(DraftPopupPixels(21), text.Width + 2 * pad));
                int h = Math.Min(height / 3, text.Height + DraftPopupPixels(3) + arrow);
                if (h <= arrow) continue;
                int left = Math.Clamp(x - w / 2, gap, width - w - gap);
                // Prefer the space above this exact edit. Use the opposite side
                // or a second row when neighbouring edits would collide.
                for (int row = 0; row < 6; row++)
                {
                    bool above = row % 2 == 0;
                    int distance = row / 2 * (h + gap);
                    int inset = Math.Min(gap, document.WritingLineHeight / 7);
                    int y = above ? start.Y + inset - h - distance :
                        start.Y + document.WritingLineHeight - inset + distance;
                    Rectangle bounds = new(left, y, w, h);
                    if (y < 0 || bounds.Bottom > height || occupied.Exists(other => other.IntersectsWith(bounds))) continue;
                    if (draftInlineBar.Visible && bounds.IntersectsWith(document.RectangleToClient(
                        draftInlineBar.RectangleToScreen(draftInlineBar.ClientRectangle)))) continue;
                    Place(item, bounds, caption, false, x - left, above);
                    break;
                }
            }
        }
        HideDraftReviewMarkers(count);

        void Place(TrialDraftSession.Review item, Rectangle bounds, string caption, bool compact, int pin, bool above)
        {
            occupied.Add(bounds);
            if (count == draftReviewMarkers.Count)
            {
                var created = new DraftReviewMarker();
                created.Click += (_, _) =>
                {
                    if (created.Document == DraftEditor && created.Item is { } target)
                        ApplyConfirmedDraftProposal(target);
                };
                draftReviewMarkers.Add(created);
                draftChrome.EditorHost.Controls.Add(created);
            }
            var marker = draftReviewMarkers[count++];
            marker.Present(document, item, caption, compact, pin, above, arrow);
            bounds.Offset(document.Left, document.Top);
            if (marker.Bounds != bounds) marker.Bounds = bounds;
            if (!marker.Visible)
            {
                marker.BringToFront();
                marker.Show();
            }
            marker.Invalidate();
        }
    }

    private void HideDraftReviewMarkers(int from = 0)
    {
        for (int i = from; i < draftReviewMarkers.Count; i++)
        {
            var marker = draftReviewMarkers[i];
            marker.Hide();
            marker.Document = null;
            marker.Item = null;
            marker.Text = marker.AccessibleName = "";
        }
    }

    private sealed class DraftReviewMarker : Button
    {
        private bool applicable;
        private bool compact;
        private bool hovered;
        private int pin, arrow;
        private bool above;
        internal const TextFormatFlags CaptionFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;

        internal TrialDocumentEditor Document { get; set; }
        internal TrialDraftSession.Review Item { get; set; }

        internal DraftReviewMarker()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseMnemonic = false;
            TabStop = false;
            Visible = false;
            Margin = Padding.Empty;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        internal void Present(TrialDocumentEditor document, TrialDraftSession.Review item, string caption,
            bool iconOnly, int pin, bool above, int arrow)
        {
            Document = document;
            Item = item;
            applicable = caption != null;
            compact = iconOnly;
            this.pin = pin;
            this.above = above;
            this.arrow = arrow;
            Enabled = applicable;
            Cursor = applicable ? Cursors.Hand : Cursors.Default;
            AccessibleName = applicable ? "应用本句建议，当前改动 " + caption : "云端改句中";
            Text = caption ?? "改句中";
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg is 0x020A or 0x020E && Document is { IsHandleCreated: true })
            {
                message.Result = SendDraftWindowMessage(Document.Handle, message.Msg, message.WParam, message.LParam);
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(Parent?.BackColor ?? TrialDocumentEditor.Paper);
            var palette = DraftPalette.Current;
            bool contrast = SystemInformation.HighContrast;
            Color ink = contrast ? SystemColors.WindowText : palette.SecondaryInk;
            float scale = DeviceDpi / 96f * DraftControlUiScale(this);
            var box = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            if (box.Width <= 0 || box.Height <= 0) return;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (applicable)
            {
                int tip = Math.Min(arrow, Width / 5);
                int center = Math.Clamp(pin, 2 * tip, Width - 2 * tip);
                var body = new Rectangle(0, above ? 0 : tip, Width, Height - tip);
                box.Y = body.Y + 0.5f;
                box.Height = body.Height - 1f;
                using var bubble = DraftChromeShape(box, Math.Min(7 * scale, box.Height / 2));
                ink = contrast ? SystemColors.HighlightText : hovered ? palette.CloudEmphasisInk : palette.CloudSelectedInk;
                using var paper = new SolidBrush(contrast ? SystemColors.Highlight :
                    hovered ? palette.CloudEmphasis : palette.CloudSelected);
                graphics.FillPath(paper, bubble);
                int edge = above ? body.Bottom - 2 : body.Top + 1;
                var pointer = new Point[] { new(center - tip, edge), new(center, above ? Height - 1 : 0), new(center + tip, edge) };
                graphics.FillPolygon(paper, pointer);
                TextRenderer.DrawText(graphics, Text, Font, body, ink, CaptionFlags |
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }
            using var shape = DraftChromeShape(box, Math.Min(5 * scale, box.Width / 2f));
            using var fill = new SolidBrush(contrast ? SystemColors.Window : palette.CloudPaper);
            graphics.FillPath(fill, shape);
            if (!compact)
            {
                TextRenderer.DrawText(graphics, Text, Font, ClientRectangle, ink,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter |
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                return;
            }
            float x = Width / 2f, y = Height / 2f;
            float unit = Math.Min(scale, Math.Min(Width, Height) / 11f);
            using var dot = new SolidBrush(ink);
            for (int i = -1; i <= 1; i++) graphics.FillEllipse(dot, x + i * 3 * unit - unit, y - unit, 2 * unit, 2 * unit);
        }
    }
}
