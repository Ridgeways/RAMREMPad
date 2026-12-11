using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private DraftFileDropOverlay draftFileDropOverlay;
    private Timer draftFileDropExitTimer;

    private void InitializeDraftFileDropOverlay()
    {
        draftFileDropExitTimer = new Timer { Interval = 45 };
        draftFileDropExitTimer.Tick += (_, _) => HideDraftFileDropOverlay();
        SizeChanged += (_, _) => PositionDraftFileDropOverlay();
        Disposed += (_, _) => draftFileDropExitTimer.Dispose();
    }

    private void ShowDraftFileDropOverlay(bool canOpen)
    {
        draftFileDropExitTimer.Stop();
        if (draftFileDropOverlay == null)
        {
            draftFileDropOverlay = new DraftFileDropOverlay { Visible = false, Enabled = false, TabStop = false };
            Controls.Add(draftFileDropOverlay);
        }

        draftFileDropOverlay.SetCanOpen(canOpen);
        if (draftFileDropOverlay.Visible) return;
        PositionDraftFileDropOverlay();
        draftFileDropOverlay.BringToFront();
        draftFileDropOverlay.Show();
    }

    private void PositionDraftFileDropOverlay()
    {
        if (draftFileDropOverlay == null) return;
        int width = Math.Min(DraftPopupPixels(328), Math.Max(1, ClientSize.Width - DraftPopupPixels(28)));
        int height = Math.Min(DraftPopupPixels(172), Math.Max(1, ClientSize.Height - DraftPopupPixels(28)));
        draftFileDropOverlay.OverlayScale = DraftUiScale;
        draftFileDropOverlay.SetBounds((ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
    }

    private void LeaveDraftFileDrop(object sender, EventArgs e)
    {
        // A drop moving between child controls raises Leave before Enter on the next control.
        if (draftFileDropOverlay?.Visible == true) draftFileDropExitTimer.Start();
    }

    private void HideDraftFileDropOverlay()
    {
        draftFileDropExitTimer.Stop();
        draftFileDropOverlay?.Hide();
    }

    private sealed class DraftFileDropOverlay : Control
    {
        private bool canOpen;
        internal float OverlayScale { get; set; } = 1f;
        internal string Title => canOpen ? "松开打开文件" : "不支持此文件格式";

        internal DraftFileDropOverlay()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        internal void SetCanOpen(bool value)
        {
            if (canOpen == value) return;
            canOpen = value;
            Invalidate();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width < 2 || Height < 2) return;
            using GraphicsPath rounded = DropOutline(new RectangleF(0, 0, Width, Height), Px(17));
            Region = new Region(rounded);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            DraftPalette theme = DraftPalette.Current;
            graphics.Clear(theme.PopupPaper);

            Color marker = canOpen ? theme.Accent : theme.DestructiveInk;
            float edge = Px(1);
            using var border = new Pen(theme.Border, edge);
            using GraphicsPath outline = DropOutline(new RectangleF(edge / 2, edge / 2, Width - edge, Height - edge), Px(17));
            graphics.DrawPath(border, outline);

            int inset = Px(11);
            var innerBounds = new RectangleF(inset, inset, Math.Max(1, Width - 2 * inset), Math.Max(1, Height - 2 * inset));
            using GraphicsPath inner = DropOutline(innerBounds, Px(12));
            using var wash = new SolidBrush(theme.StylePaper);
            using var dash = new Pen(theme.NavigationMark, edge) { DashPattern = new[] { 4f, 3f }, DashCap = DashCap.Round };
            graphics.FillPath(wash, inner);
            graphics.DrawPath(dash, inner);

            float icon = Px(37);
            float left = (Width - icon) / 2f;
            float top = Height / 2f - Px(55);
            using var pen = new Pen(marker, Px(2)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            graphics.DrawLines(pen, new[] { new PointF(left + Px(3), top + Px(23)), new PointF(left + Px(3), top + Px(32)),
                new PointF(left + Px(34), top + Px(32)), new PointF(left + Px(34), top + Px(23)) });
            float center = Width / 2f;
            graphics.DrawLine(pen, center, top + Px(5), center, top + Px(23));
            graphics.DrawLines(pen, new[] { new PointF(center - Px(6), top + Px(17)), new PointF(center, top + Px(23)),
                new PointF(center + Px(6), top + Px(17)) });

            const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            using var titleFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.44f, FontStyle.Bold);
            TextRenderer.DrawText(graphics, Title, titleFont, new Rectangle(0, Height / 2 - Px(13), Width, Px(30)), theme.Ink, flags);
            TextRenderer.DrawText(graphics, ".md · .markdown · .txt", Font, new Rectangle(0, Height / 2 + Px(19), Width, Px(22)),
                theme.SecondaryInk, flags);
        }

        private int Px(int value) => (int)Math.Round(value * OverlayScale * DeviceDpi / 96);

        private static GraphicsPath DropOutline(RectangleF bounds, int radius)
        {
            float diameter = Math.Max(1, Math.Min(2 * radius, Math.Min(bounds.Width, bounds.Height)));
            var rounded = new GraphicsPath();
            rounded.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            rounded.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            rounded.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            rounded.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            rounded.CloseFigure();
            return rounded;
        }
    }
}
