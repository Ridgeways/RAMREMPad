using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class DraftScrollFrame : Panel
{
    private const int HorizontalBar = 0;
    private const int VerticalBar = 1;
    private readonly Control content;
    private readonly DraftScrollBar horizontalBar;
    private readonly DraftScrollBar verticalBar;
    private readonly Panel corner;
    private readonly ScrollObserver observer;
    private bool syncing;

    internal DraftScrollFrame(Control content, bool horizontal = false, bool vertical = true)
    {
        this.content = content;
        content.Dock = DockStyle.Fill;
        content.Margin = Padding.Empty;
        Controls.Add(content);
        if (horizontal) horizontalBar = AddBar(new DraftHorizontalScrollBar(), HorizontalBar, "横向滚动");
        if (vertical) verticalBar = AddBar(new DraftScrollBar(), VerticalBar, "纵向滚动");
        if (horizontal && vertical)
        {
            corner = new Panel { Visible = false, TabStop = false };
            Controls.Add(corner);
            corner.BringToFront();
        }
        observer = new ScrollObserver(RefreshScrollbars);
        content.HandleCreated += (_, _) => ObserveContent();
        content.HandleDestroyed += (_, _) => observer.Detach();
        if (content is RichTextBox rich) rich.VScroll += (_, _) => RefreshScrollbars();
        content.BackColorChanged += (_, _) => RefreshScrollbars();
        Resize += (_, _) => RefreshScrollbars();
        if (content.IsHandleCreated) ObserveContent();
    }

    internal static int HorizontalBarHeight(int dpi) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)
            ? GetSystemMetricsForDpi(3, (uint)dpi) // SM_CYHSCROLL
            : SystemInformation.HorizontalScrollBarHeight;

    private DraftScrollBar AddBar(DraftScrollBar bar, int axis, string label)
    {
        bar.AccessibleName = label;
        bar.Visible = false;
        Controls.Add(bar);
        bar.BringToFront();
        bar.ValueChanged += (_, _) =>
        {
            if (syncing) return;
            if (content is ScrollableControl scrollable)
            {
                Point offset = scrollable.AutoScrollPosition;
                scrollable.AutoScrollPosition = axis == HorizontalBar
                    ? new Point(bar.Value, -offset.Y)
                    : new Point(-offset.X, bar.Value);
            }
            else if (content is ListBox list) list.TopIndex = bar.Value;
            else if (content is RichTextBox rich && axis == VerticalBar && rich.IsHandleCreated)
            {
                // RichEdit can scale its scrollbar range for long documents. Convert
                // its page units to client pixels without moving the selection.
                int y = (int)Math.Round((bar.Value - bar.Minimum) * (double)rich.ClientSize.Height /
                    Math.Max(1, bar.LargeChange));
                var position = new Point(0, y);
                const int EmSetScrollPos = 0x04DE;
                SendMessage(rich.Handle, EmSetScrollPos, IntPtr.Zero, ref position);
            }
            RefreshScrollbars();
        };
        return bar;
    }

    private void ObserveContent()
    {
        observer.AssignHandle(content.Handle);
        RefreshScrollbars();
    }

    // The original viewport still owns wheel scrolling, keyboard navigation, and scroll ranges.
    // The replacement controls cover its native scrollbar rectangles and use those same ranges.
    private void RefreshScrollbars()
    {
        if (syncing || IsDisposed || !content.IsHandleCreated) return;
        syncing = true;
        try
        {
            bool horizontal = SyncBar(horizontalBar, HorizontalBar, -6); // OBJID_HSCROLL
            bool vertical = SyncBar(verticalBar, VerticalBar, -5); // OBJID_VSCROLL
            if (corner != null)
            {
                corner.Visible = horizontal && vertical;
                if (corner.Visible)
                {
                    corner.BackColor = content.BackColor;
                    corner.SetBounds(horizontalBar.Right, horizontalBar.Top, verticalBar.Width, horizontalBar.Height);
                }
            }
        }
        finally { syncing = false; }
    }

    private bool SyncBar(DraftScrollBar bar, int axis, int objectId)
    {
        if (bar == null) return false;
        var rectangle = new ScrollBarInfo { Size = Marshal.SizeOf<ScrollBarInfo>() };
        var range = new ScrollInfo { Size = Marshal.SizeOf<ScrollInfo>(), Mask = 7 }; // SIF_RANGE | SIF_PAGE | SIF_POS
        const int invisible = 0x00008000, offscreen = 0x00010000;
        if (!GetScrollBarInfo(content.Handle, objectId, ref rectangle) ||
            (rectangle.State & (invisible | offscreen)) != 0 ||
            !GetScrollInfo(content.Handle, axis, ref range))
        {
            bar.Hide();
            return false;
        }
        int page = Math.Max(1, range.Page);
        int end = Math.Max(range.Minimum, range.Maximum - page + 1);
        Rectangle bounds = RectangleToClient(Rectangle.FromLTRB(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom));
        if (end <= range.Minimum || bounds.IsEmpty)
        {
            bar.Hide();
            return false;
        }
        bar.Bounds = bounds;
        bar.BackColor = content.BackColor;
        bool rangeChanged = bar.Minimum != range.Minimum || bar.Maximum != range.Maximum || bar.LargeChange != page;
        if (rangeChanged)
        {
            bar.Minimum = range.Minimum;
            bar.Maximum = range.Maximum;
            bar.LargeChange = page;
            bar.Invalidate();
        }
        bar.SmallChange = content is ListBox ? 1 : bar.LogicalStep;
        bar.Value = Math.Clamp(range.Position, range.Minimum, end);
        bar.Show();
        return true;
    }

    private sealed class ScrollObserver(Action refresh) : NativeWindow
    {
        internal void Detach()
        {
            if (Handle != IntPtr.Zero) ReleaseHandle();
        }

        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            switch (message.Msg)
            {
                case 0x0005: // WM_SIZE
                case 0x000F: // WM_PAINT
                case 0x0047: // WM_WINDOWPOSCHANGED
                case 0x007D: // WM_STYLECHANGED
                case 0x0085: // WM_NCPAINT
                case 0x0114: // WM_HSCROLL
                case 0x0115: // WM_VSCROLL
                case 0x020A: // WM_MOUSEWHEEL
                case 0x020E: // WM_MOUSEHWHEEL
                    refresh();
                    break;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScrollBarInfo
    {
        internal int Size, Left, Top, Right, Bottom, LineButton, ThumbTop, ThumbBottom, Reserved;
        internal int State, FirstArrow, FirstPage, Thumb, SecondPage, SecondArrow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScrollInfo
    {
        internal int Size, Mask, Minimum, Maximum, Page, Position, TrackPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool GetScrollBarInfo(IntPtr handle, int objectId, ref ScrollBarInfo info);

    [DllImport("user32.dll")]
    private static extern bool GetScrollInfo(IntPtr handle, int bar, ref ScrollInfo info);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, ref Point position);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int metric, uint dpi);
}
