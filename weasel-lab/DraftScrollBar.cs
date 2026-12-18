using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// Tall, narrow controls can exceed the shared WinForms buffer on every
// frame. Hold one surface per rail and only resize it with the control.
internal sealed class DraftRailBuffer : IDisposable
{
    private BufferedGraphicsContext context;
    private BufferedGraphics surface;

    internal void Draw(Graphics target, Size size, Action<Graphics> paint)
    {
        if (size.Width <= 0 || size.Height <= 0) return;
        if (surface == null || context.MaximumBuffer != size)
        {
            Dispose();
            context = new BufferedGraphicsContext { MaximumBuffer = size };
            surface = context.Allocate(target, new Rectangle(Point.Empty, size));
        }
        Graphics graphics = surface.Graphics;
        var state = graphics.Save();
        try { paint(graphics); }
        finally { graphics.Restore(state); }
        surface.Render(target);
    }

    public void Dispose()
    {
        surface?.Dispose();
        surface = null;
        context?.Dispose();
        context = null;
    }
}

internal class DraftScrollBar : ScrollBar
{
    private readonly DraftRailBuffer buffer = new();
    private readonly Timer pageRepeat = new();
    private int dragOffset = -1;
    internal bool DraggingThumb => dragOffset >= 0 && Capture;
    internal float TrackCenterFromRight { get; set; }
    private int pageDirection;
    private bool hovered;

    internal DraftScrollBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.UserMouse | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        pageRepeat.Tick += (_, _) =>
        {
            pageRepeat.Interval = 65;
            if (!PageAt(Axis(PointToClient(MousePosition)))) pageRepeat.Stop();
        };
    }

    protected virtual bool Horizontal => false;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            if (!Horizontal) parameters.Style |= 1; // SBS_VERT
            return parameters;
        }
    }

    private int Scale(int units) => Math.Max(1, LogicalToDeviceUnits(units));
    internal int LogicalStep => Scale(24);
    private int Axis(Point point) => Horizontal ? point.X : point.Y;
    private int Length(Rectangle bounds) => Horizontal ? bounds.Width : bounds.Height;
    private int LastValue => Math.Max(Minimum, Maximum - LargeChange + 1);
    private Rectangle Track
    {
        get
        {
            int inset = Math.Min(Scale(2), Length(ClientRectangle) / 4);
            return Rectangle.Inflate(ClientRectangle, Horizontal ? -inset : 0, Horizontal ? 0 : -inset);
        }
    }

    // Keep fractional travel for drawing. On a long document a full wheel
    // frame often moves the thumb less than one pixel.
    internal Rectangle ThumbBounds => Rectangle.Round(ThumbGeometry);

    private RectangleF ThumbGeometry
    {
        get
        {
            Rectangle track = Track;
            int length = Length(track);
            int thumb = (int)Math.Round(length * (double)LargeChange / (Maximum - Minimum + 1d));
            thumb = Math.Clamp(thumb, Math.Min(Scale(28), length), length);
            int range = LastValue - Minimum;
            float offset = range > 0 ? (length - thumb) * ((Value - Minimum) / (float)range) : 0;
            return Horizontal ? new RectangleF(track.Left + offset, track.Top, thumb, track.Height)
                : new RectangleF(track.Left, track.Top + offset, track.Width, thumb);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        buffer.Draw(e.Graphics, ClientSize, DrawScrollBar);
    }

    private void DrawScrollBar(Graphics graphics)
    {
        bool highContrast = SystemInformation.HighContrast;
        graphics.Clear(highContrast ? SystemColors.Window : BackColor);
        if (LastValue <= Minimum) return;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        bool dragging = dragOffset >= 0;
        bool engaged = hovered || Capture;
        var palette = DraftPalette.Current;
        if (engaged && !highContrast)
            DrawPill(Track, Scale(7), DraftPalette.Blend(BackColor, palette.LocalSignal, 0.15));
        Color color = highContrast ? engaged ? SystemColors.Highlight : SystemColors.WindowText
            : DraftPalette.Blend(BackColor, palette.Accent, dragging ? 0.78 : engaged ? 0.59 : 0.34);
        DrawPill(ThumbGeometry, Scale(engaged || highContrast ? 7 : 5), color);

        void DrawPill(RectangleF bounds, int width, Color ink)
        {
            float length = Horizontal ? bounds.Width : bounds.Height;
            if (length == 0) return;
            float stroke = Math.Min(width, length);
            float centerX = bounds.Left + bounds.Width / 2f;
            if (!Horizontal && TrackCenterFromRight > 0)
            {
                // The whole width stays clickable. In a tight pane limit the stroke
                // to the available pixels instead of shifting it away from the button.
                centerX = Math.Max(bounds.Left, bounds.Right - TrackCenterFromRight);
                stroke = Math.Min(stroke, 2 * (centerX - bounds.Left) + 1);
            }
            float radius = stroke / 2;
            float centerY = bounds.Top + bounds.Height / 2f;
            if (length < stroke + 1)
            {
                using var brush = new SolidBrush(ink);
                graphics.FillEllipse(brush, centerX - radius, centerY - radius, stroke, stroke);
                return;
            }
            using var pen = new Pen(ink, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (Horizontal) graphics.DrawLine(pen, bounds.Left + radius, centerY, bounds.Right - radius, centerY);
            else graphics.DrawLine(pen, centerX, bounds.Top + radius, centerX, bounds.Bottom - radius);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || LastValue <= Minimum) return;
        Rectangle thumb = ThumbBounds;
        Capture = true;
        int location = Axis(e.Location);
        int start = Axis(thumb.Location);
        if (thumb.Contains(e.Location)) dragOffset = location - start;
        else
        {
            pageDirection = location < start ? -1 : 1;
            if (PageAt(location))
            {
                pageRepeat.Interval = 450;
                pageRepeat.Start();
            }
        }
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragOffset < 0 || !Capture) return;
        Rectangle track = Track;
        int travel = Length(track) - Length(ThumbBounds);
        if (travel <= 0) return;
        double fraction = Math.Clamp((Axis(e.Location) - Axis(track.Location) - dragOffset) / (double)travel, 0, 1);
        Value = Minimum + (int)Math.Round(fraction * (LastValue - Minimum));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture) return;
        dragOffset = -1;
        pageRepeat.Stop();
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        hovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hovered = false;
        Invalidate();
    }

    protected override void OnValueChanged(EventArgs e)
    {
        base.OnValueChanged(e);
        Invalidate();
    }

    protected override void WndProc(ref Message message)
    {
        // Updating the native range must not repaint its arrows and track over the thumb.
        if (message.Msg == 0x00E9) message.WParam = IntPtr.Zero; // SBM_SETSCROLLINFO
        base.WndProc(ref message);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (Capture) Capture = false;
            pageRepeat.Dispose();
            buffer.Dispose();
        }
        base.Dispose(disposing);
    }

    private bool PageAt(int location)
    {
        Rectangle thumb = ThumbBounds;
        int start = Axis(thumb.Location);
        if (pageDirection < 0 ? location >= start : location < start + Length(thumb)) return false;
        int next = (int)Math.Clamp(Value + (long)pageDirection * LargeChange, Minimum, LastValue);
        if (next == Value) return false;
        Value = next;
        return true;
    }
}

internal sealed class DraftHorizontalScrollBar : DraftScrollBar
{
    protected override bool Horizontal => true;
}
