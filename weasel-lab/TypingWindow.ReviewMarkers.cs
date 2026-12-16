using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private readonly List<DraftReviewMarker> draftReviewMarkers = new();
    private Font draftReviewFont;

    private Font ReviewFont(TrialDocumentEditor document)
    {
        // RichEdit zooms before the surrounding window finishes its wheel preview.
        // Use the same font for measuring and drawing throughout that transition.
        float points = document.Font.SizeInPoints * 0.75f * document.ZoomFactor;
        if (draftReviewFont != null && Math.Abs(draftReviewFont.SizeInPoints - points) < 0.01f)
            return draftReviewFont;
        var next = new Font(document.Font.FontFamily, points, FontStyle.Regular, GraphicsUnit.Point);
        foreach (var marker in draftReviewMarkers) marker.Font = next;
        draftReviewFont?.Dispose();
        return draftReviewFont = next;
    }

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

    private bool ReviewIsWaiting(TrialDraftSession.Review item) =>
        item.Request is { IsCancellationRequested: false } || draftReplies.Exists(reply => reply.Review == item);

    private IEnumerable<(int Start, int Length, bool Local)> PendingReviewRanges()
    {
        foreach (var item in draft.Reviews)
        {
            if (item.Automatic || item.Stale || item.Length <= 0) continue;
            if (CanApplyDraftProposal(item) && !item.PreviewHidden)
            {
                foreach (var edit in item.ProposalChanges)
                    if (edit.Length > 0) yield return (item.Start + edit.Offset, edit.Length, item.LocalReview);
            }
            else if (ReviewIsWaiting(item))
                yield return (item.Start, item.Length, item.LocalReview);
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
        float scale = document.DeviceDpi / 96f * document.ZoomFactor;
        int Px(int units) => (int)Math.Round(units * scale);
        var occupied = new List<Rectangle>();
        int gap = Px(4), count = 0;
        bool trayVisible = popup.IsShowing;
        if (trayVisible)
        {
            Rectangle tray = document.RectangleToClient(RectangleToScreen(popup.VisibleBounds));
            occupied.Add(Rectangle.Inflate(tray, gap, gap));
        }
        int arrow = Px(3);
        int width = document.NativeTextClientWidth;
        int height = document.ClientSize.Height;
        foreach (var item in draft.Reviews)
        {
            if (item.Automatic || item.Stale || item.Length <= 0 || item.End < from || item.Start > to) continue;
            if (trayVisible && !CanEditBeforeComposition(item)) continue;
            if (!CanApplyDraftProposal(item))
            {
                if (!ReviewIsWaiting(item)) continue;
                if (item.RequestedSelectionLength > 0 && item.Start == document.SourceSelectionStart &&
                    item.RequestedSelectionLength == document.SourceSelectionLength)
                {
                    var first = document.GetPositionFromSourceIndex(Math.Max(from, item.Start));
                    var last = document.GetPositionFromSourceIndex(Math.Min(to, item.Start + item.RequestedSelectionLength - 1));
                    var after = document.GetPositionFromSourceIndex(item.Start + item.RequestedSelectionLength);
                    int right = after.Y == last.Y && after.X > last.X ? after.X : last.X + document.WritingLineHeight / 2;
                    if (first.Y == last.Y) first.X = last.X = (first.X + right) / 2;
                    else
                    {
                        first.X += document.WritingLineHeight / 2;
                        last.X = right - document.WritingLineHeight / 2;
                    }
                    if (TryBubble(item, first, last, DraftReviewMarker.WaitingText, null)) continue;
                }
                var size = new Size(Px(62), Px(24));
                var bounds = document.DraftReviewMarkerBounds(item.Start, item.End, from, to, size,
                    Px(17), gap, occupied);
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
                var point = new Point(x, start.Y);
                TryBubble(item, point, point, caption, edit);
            }
        }
        HideDraftReviewMarkers(count);

        bool TryBubble(TrialDraftSession.Review item, Point first, Point last, string caption,
            TrialDraftSession.ProposalChange? edit)
        {
            int pad = Px(6);
            int limit = Math.Min(width - 2 * gap, Px(380));
            if (limit <= 2 * pad) return false;
            Size text = edit.HasValue ? TextRenderer.MeasureText(caption, ReviewFont(document),
                new Size(limit - 2 * pad, 0), DraftReviewMarker.CaptionFlags) : new Size(Px(50), Px(21));
            int w = Math.Min(limit, Math.Max(Px(21), text.Width + 2 * pad));
            int h = Math.Min(height / 3, text.Height + Px(3) + arrow);
            if (h <= arrow) return false;
            // The editor host's top padding is available even when the selection
            // starts on the very first line. Keep proposal positioning unchanged.
            int minY = edit.HasValue ? 0 : -Math.Min(document.Top, draftChrome.EditorHost.Padding.Top);
            for (int row = 0; row < 6; row++)
            {
                bool above = row % 2 == 0;
                int distance = row / 2 * (h + gap);
                int inset = edit.HasValue ? Math.Min(gap, document.WritingLineHeight / 7) : 0;
                int y = above ? first.Y + inset - h - distance :
                    last.Y + document.WritingLineHeight - inset + distance;
                int x = above ? first.X : last.X;
                int left = Math.Clamp(x - w / 2, gap, width - w - gap);
                Rectangle bounds = new(left, y, w, h);
                if (y < minY || bounds.Bottom > height || occupied.Exists(other => other.IntersectsWith(bounds))) continue;
                if (draftInlineBar.Visible && bounds.IntersectsWith(document.RectangleToClient(
                    draftInlineBar.RectangleToScreen(draftInlineBar.ClientRectangle)))) continue;
                Place(item, bounds, caption, false, x - left, above, edit);
                return true;
            }
            return false;
        }

        void Place(TrialDraftSession.Review item, Rectangle bounds, string caption, bool compact, int pin, bool above,
            TrialDraftSession.ProposalChange? change = null)
        {
            occupied.Add(bounds);
            var markerFont = ReviewFont(document);
            if (count == draftReviewMarkers.Count)
            {
                var created = new DraftReviewMarker { Font = markerFont };
                created.Click += (_, _) =>
                {
                    if (created.Document == DraftEditor && created.Item is { } target && created.Change is { } edit)
                        ApplyConfirmedDraftProposal(target, edit);
                };
                created.MouseUp += (_, e) =>
                {
                    if (e.Button == MouseButtons.Right && created.ClientRectangle.Contains(e.Location) &&
                        created.Document == DraftEditor && created.Item is { } target && created.Change is { } edit)
                        DismissDraftChange(target, edit);
                };
                draftReviewMarkers.Add(created);
                draftChrome.EditorHost.Controls.Add(created);
            }
            var marker = draftReviewMarkers[count++];
            marker.Change = change;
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
            marker.Change = null;
            marker.Text = marker.AccessibleName = "";
        }
    }

    private sealed class DraftReviewMarker : Button
    {
        internal const string WaitingText = "改句中";
        private Timer pulse;
        private DraftReviewMotion motion;
        private long began;
        private bool applicable;
        private bool bubble;
        private bool compact;
        private bool hovered;
        private int pin, arrow;
        private bool above;
        internal const TextFormatFlags CaptionFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl;

        internal TrialDocumentEditor Document { get; set; }
        internal TrialDraftSession.Review Item { get; set; }
        internal TrialDraftSession.ProposalChange? Change { get; set; }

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
            if (Item != item || applicable) began = Environment.TickCount64;
            Document = document;
            Item = item;
            applicable = Change.HasValue;
            bubble = caption != null;
            compact = iconOnly;
            this.pin = pin;
            this.above = above;
            this.arrow = arrow;
            Enabled = applicable;
            Cursor = applicable ? Cursors.Hand : Cursors.Default;
            AccessibleName = applicable ? "应用此处修改 " + caption : item.LocalReview ? "本机改句中" : "云端改句中";
            Text = caption ?? WaitingText;
            UpdatePulse();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            UpdatePulse();
        }

        private void UpdatePulse()
        {
            if (IsDisposed || Disposing) return;
            if (!Visible || Item == null || applicable ||
                !SystemInformation.IsMenuAnimationEnabled || SystemInformation.HighContrast)
            {
                pulse?.Stop();
                return;
            }
            if (pulse == null)
            {
                pulse = new Timer { Interval = 16 };
                pulse.Tick += (_, _) => Invalidate();
            }
            pulse.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) pulse?.Dispose();
            base.Dispose(disposing);
        }

        private void DrawProgress(Graphics graphics, Rectangle bounds, Color surface)
        {
            if (SystemInformation.HighContrast)
            {
                TextRenderer.DrawText(graphics, compact ? "…" : WaitingText, Font, bounds, SystemColors.HighlightText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                return;
            }
            double phase = pulse?.Enabled == true ? (Environment.TickCount64 - began) * (Math.Tau / 2100) : 4.0;
            (motion ??= new DraftReviewMotion()).Draw(graphics, bounds, surface, compact, Item?.LocalReview == true, phase);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x007B) return; // A right click on a bubble has its own action.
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
            bool local = Item?.LocalReview == true;
            bool contrast = SystemInformation.HighContrast;
            Color signal = local ? palette.Footer.LocalSignal : palette.CloudSignal;
            Color surface = contrast ? SystemColors.Highlight : DraftPalette.Blend(palette.PopupPaper, signal, 0.10);
            float scale = DeviceDpi / 96f * (Document?.ZoomFactor ?? DraftControlUiScale(this));
            var box = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            if (box.Width <= 0 || box.Height <= 0) return;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (bubble)
            {
                int tip = Math.Min(arrow, Width / 5);
                int center = Math.Clamp(pin, 2 * tip, Width - 2 * tip);
                var body = new Rectangle(0, above ? 0 : tip, Width, Height - tip);
                box.Y = body.Y + 0.5f;
                box.Height = body.Height - 1f;
                using var shapePath = DraftChromeShape(box, Math.Min(7 * scale, box.Height / 2));
                Color tint = !applicable ? surface : local ? (hovered ? palette.LocalReviewEmphasis : palette.LocalReviewSelected) :
                    (hovered ? palette.CloudEmphasis : palette.CloudSelected);
                Color ink = contrast ? SystemColors.HighlightText : DraftPalette.Readable(palette.Ink, tint, 4.5);
                using var paper = new SolidBrush(contrast ? SystemColors.Highlight : tint);
                graphics.FillPath(paper, shapePath);
                int edge = above ? body.Bottom - 2 : body.Top + 1;
                var pointer = new Point[] { new(center - tip, edge), new(center, above ? Height - 1 : 0), new(center + tip, edge) };
                graphics.FillPolygon(paper, pointer);
                if (!applicable) DrawProgress(graphics, body, surface);
                else TextRenderer.DrawText(graphics, Text, Font, body, ink, CaptionFlags |
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                return;
            }
            using var shape = DraftChromeShape(box, Math.Min(5 * scale, box.Width / 2f));
            using var fill = new SolidBrush(surface);
            graphics.FillPath(fill, shape);
            DrawProgress(graphics, ClientRectangle, surface);
        }
    }
}
