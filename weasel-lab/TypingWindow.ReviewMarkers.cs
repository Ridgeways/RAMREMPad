using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private readonly List<DraftReviewMarker> draftReviewMarkers = new();

    private void UpdateDraftReviewMarkers(int from, int to)
    {
        var document = DraftEditor;
        var occupied = new List<Rectangle>();
        HashSet<TrialDraftSession.Review> queued = null;
        if (draftReplies.Count > 0)
        {
            queued = new HashSet<TrialDraftSession.Review>();
            foreach (var reply in draftReplies) queued.Add(reply.Review);
        }
        int height = DraftPopupPixels(20);
        int gap = DraftPopupPixels(5);
        int count = 0;
        foreach (var item in draft.Reviews)
        {
            if (item.Stale || item.Length <= 0 || item.End <= from || item.Start > to) continue;
            bool applicable = CanApplyDraftProposal(item);
            if (!applicable && item.Request == null && queued?.Contains(item) != true) continue;

            var size = new Size(DraftPopupPixels(applicable ? 40 : 52), height);
            Rectangle bounds = document.DraftReviewMarkerBounds(item.Start, item.End, from, to, size,
                DraftPopupPixels(17), gap, occupied);
            if (bounds.IsEmpty) continue;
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
                created.BringToFront();
            }
            var marker = draftReviewMarkers[count++];
            marker.Present(document, item, applicable, bounds.Width != size.Width);
            if (applicable)
            {
                string preview = DraftProposalTooltip(item);
                if (draftTools.GetToolTip(marker) != preview) draftTools.SetToolTip(marker, preview);
            }
            else draftTools.SetToolTip(marker, "云端改句中");
            bounds.Offset(document.Left, document.Top);
            if (marker.Bounds != bounds) marker.Bounds = bounds;
            marker.Show();
            marker.Invalidate();
        }
        HideDraftReviewMarkers(count);
    }

    private void HideDraftReviewMarkers(int from = 0)
    {
        for (int i = from; i < draftReviewMarkers.Count; i++)
        {
            var marker = draftReviewMarkers[i];
            marker.Hide();
            marker.Document = null;
            marker.Item = null;
        }
    }

    private sealed class DraftReviewMarker : Button
    {
        private bool applicable;
        private bool compact;
        private bool hovered;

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

        internal void Present(TrialDocumentEditor document, TrialDraftSession.Review item, bool canApply, bool iconOnly)
        {
            Document = document;
            Item = item;
            applicable = canApply;
            compact = iconOnly;
            Enabled = canApply;
            Cursor = canApply ? Cursors.Hand : Cursors.Default;
            AccessibleName = canApply ? "应用云端建议" : "云端改句中";
            Text = canApply ? "应用" : "改句中";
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
            Color ink = applicable ? palette.CloudAccent : palette.SecondaryInk;
            float scale = DeviceDpi / 96f * DraftControlUiScale(this);
            var box = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            if (box.Width <= 0 || box.Height <= 0) return;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var shape = DraftChromeShape(box, Math.Min(5 * scale, box.Width / 2f));
            using var fill = new SolidBrush(applicable && hovered ? palette.CloudSelected : palette.CloudPaper);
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
            if (applicable)
            {
                using var pen = new Pen(ink, 1.4f * unit) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                graphics.DrawLines(pen, new[] { new PointF(x - 3 * unit, y), new PointF(x - unit, y + 2 * unit), new PointF(x + 3 * unit, y - 2 * unit) });
            }
            else
            {
                using var dot = new SolidBrush(ink);
                for (int i = -1; i <= 1; i++) graphics.FillEllipse(dot, x + i * 3 * unit - unit, y - unit, 2 * unit, 2 * unit);
            }
        }
    }
}
