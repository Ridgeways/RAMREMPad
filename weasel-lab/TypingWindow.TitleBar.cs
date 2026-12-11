using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private const int CaptionHitTestMessage = 0x0084;
    private const int CaptionTransparent = -1, CaptionClient = 1, CaptionDrag = 2, CaptionMinimize = 8, CaptionMaximize = 9, CaptionClose = 20;
    private const int NativeCaptionStyle = 0x00C00000;
    private readonly bool useDraftTitleBar;
    private DraftTitleBar draftTitleBar;
    private RowStyle draftTitleRow;
    private bool maximizePressed;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out CaptionRectangle bounds);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref CaptionMouseTracking tracking);

    [StructLayout(LayoutKind.Sequential)]
    private struct CaptionMouseTracking
    {
        public int Size, Flags;
        public IntPtr Window;
        public int HoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CaptionRectangle
    {
        public int Left, Top, Right, Bottom;
        internal Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    private void InitializeDraftTitleBar(TableLayoutPanel layout)
    {
        draftTitleRow = layout.RowStyles[0];
        draftTitleBar = new DraftTitleBar(this) { Dock = DockStyle.Fill, Margin = Padding.Empty };
        layout.Controls.Add(draftTitleBar, 0, 0);
        TextChanged += (_, _) => draftTitleBar.Invalidate();
        Activated += (_, _) => draftTitleBar.Invalidate(true);
        Deactivate += (_, _) => draftTitleBar.Invalidate(true);
        Resize += (_, _) => draftTitleBar.UpdateMaximizeButton();
    }

    private void SizeDraftTitleBar()
    {
        draftTitleRow.Height = DraftPopupPixels(36);
        draftTitleBar.PerformLayout();
        draftTitleBar.Invalidate(true);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            // Keep the sizing frame but remove the native caption and its hidden hit targets.
            if (useDraftTitleBar) parameters.Style &= ~NativeCaptionStyle;
            return parameters;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (useDraftTitleBar && HandleDraftFrameMessage(ref message)) return;
        base.WndProc(ref message);
    }

    private bool HandleDraftFrameMessage(ref Message message)
    {
        const int getMinMaxInfo = 0x0024;
        const int calculateClient = 0x0083;
        const int paintFrame = 0x0085, activateFrame = 0x0086;
        const int nonClientMove = 0x00A0, nonClientDown = 0x00A1, nonClientUp = 0x00A2;
        const int mouseMove = 0x0200, buttonUp = 0x0202, captureChanged = 0x0215, nonClientLeave = 0x02A2;
        if (message.Msg == getMinMaxInfo)
        {
            Screen screen = Screen.FromHandle(message.HWnd);
            Rectangle work = screen.WorkingArea;
            work.Offset(-screen.Bounds.X, -screen.Bounds.Y);
            // WinForms passes these monitor-relative bounds to Windows for the entire frame.
            MaximizedBounds = work;
            return false;
        }
        if (message.Msg == calculateClient && message.LParam != IntPtr.Zero && IsZoomed(message.HWnd))
        {
            var outer = Marshal.PtrToStructure<CaptionRectangle>(message.LParam);
            // The custom caption fills the maximized frame without the normal resize border.
            Rectangle work = Rectangle.Intersect(outer.Bounds, Screen.FromRectangle(outer.Bounds).WorkingArea);
            if (work.Width <= 0 || work.Height <= 0) return false;
            base.WndProc(ref message);
            var client = new CaptionRectangle { Left = work.Left, Top = work.Top, Right = work.Right, Bottom = work.Bottom };
            Marshal.StructureToPtr(client, message.LParam, false);
            message.Result = IntPtr.Zero;
            return true;
        }
        if ((message.Msg == paintFrame || message.Msg == activateFrame) && !IsIconic(message.HWnd))
        {
            // DWM supplies the outer frame. Skip the legacy frame painter that can cover client edges.
            if (message.Msg == activateFrame)
            {
                // Preserve normal activation handling while telling DefWindowProc to skip frame painting.
                IntPtr activationTarget = message.LParam;
                message.LParam = new IntPtr(-1);
                base.WndProc(ref message);
                message.LParam = activationTarget;
            }
            else message.Result = IntPtr.Zero;
            return true;
        }

        if (draftTitleBar?.IsHandleCreated != true || IsDisposed) return false;

        bool overMaximize = message.WParam == new IntPtr(CaptionMaximize);
        switch (message.Msg)
        {
            case CaptionHitTestMessage:
                Point screenPoint = CaptionMessagePoint(message.LParam);
                if (!ClientRectangle.Contains(PointToClient(screenPoint))) return false;
                Point titlePoint = draftTitleBar.PointToClient(screenPoint);
                // Windows 11 requests its Snap Layout menu for the top-level HTMAXBUTTON hit.
                int hit = draftTitleBar.IsMaximizePoint(titlePoint) ? CaptionMaximize :
                    draftTitleBar.IsDragPoint(titlePoint) ? CaptionDrag : CaptionClient;
                message.Result = new IntPtr(hit);
                return true;
            case nonClientMove:
                if (draftTitleBar.SetMaximizeHover(overMaximize) && overMaximize)
                {
                    var tracking = new CaptionMouseTracking
                    {
                        Size = Marshal.SizeOf<CaptionMouseTracking>(), Flags = 0x12, Window = message.HWnd
                    };
                    TrackMouseEvent(ref tracking);
                }
                return false;
            case nonClientDown when overMaximize:
                maximizePressed = true;
                Capture = true;
                return true;
            case mouseMove when maximizePressed:
                draftTitleBar.SetMaximizeHover(IsMaximizeScreenPoint(PointToScreen(CaptionMessagePoint(message.LParam))));
                return false;
            case buttonUp or nonClientUp when maximizePressed:
                Point released = CaptionMessagePoint(message.LParam);
                if (message.Msg == buttonUp) released = PointToScreen(released);
                maximizePressed = false;
                if (Capture) Capture = false;
                if (IsMaximizeScreenPoint(released)) RunDraftCaptionCommand(CaptionMaximize);
                return true;
            case captureChanged:
                maximizePressed = false;
                draftTitleBar.SetMaximizeHover(false);
                return false;
            case nonClientLeave:
                draftTitleBar.SetMaximizeHover(false);
                return false;
            default:
                return false;
        }
    }

    private bool IsMaximizeScreenPoint(Point point) => draftTitleBar?.IsHandleCreated == true &&
        draftTitleBar.IsMaximizePoint(draftTitleBar.PointToClient(point));

    private bool PassMaximizeHitToWindow(ref Message message)
    {
        if (message.Msg != CaptionHitTestMessage || !IsMaximizeScreenPoint(CaptionMessagePoint(message.LParam))) return false;
        message.Result = new IntPtr(CaptionTransparent);
        return true;
    }

    private static Point CaptionMessagePoint(IntPtr parameter)
    {
        int packed = unchecked((int)parameter.ToInt64());
        return new Point(unchecked((short)packed), unchecked((short)(packed >> 16)));
    }

    private void RunDraftCaptionCommand(int button)
    {
        switch (button)
        {
            case CaptionMinimize:
                WindowState = FormWindowState.Minimized;
                break;
            case CaptionMaximize:
                WindowState = IsZoomed(Handle) ? FormWindowState.Normal : FormWindowState.Maximized;
                break;
            case CaptionClose:
                Close();
                break;
        }
    }

    private void VerifyDraftMaximizedFrame(Action<bool, string> require)
    {
        Rectangle work = Screen.FromHandle(Handle).WorkingArea;
        VerifyMaximizeHit();
        RunDraftCaptionCommand(CaptionMaximize);
        try
        {
            require(IsZoomed(Handle) && GetWindowRect(Handle, out var frame) && frame.Bounds == work,
                "最大化窗口外框必须留出系统任务栏");
            require(RectangleToScreen(ClientRectangle) == work &&
                draftTitleBar.RectangleToScreen(draftTitleBar.ClientRectangle).Location == work.Location &&
                draftTitleBar.Height > 0, "最大化后正文和标题栏未对齐工作区");
            VerifyMaximizeHit();
        }
        finally { WindowState = FormWindowState.Normal; }

        void VerifyMaximizeHit()
        {
            Point screen = draftTitleBar.MaximizeScreenCenter;
            var hit = Message.Create(Handle, CaptionHitTestMessage, IntPtr.Zero,
                new IntPtr((screen.Y << 16) | (screen.X & 0xFFFF)));
            WndProc(ref hit);
            require(hit.Result == new IntPtr(CaptionMaximize), "最大化或还原按钮未提供系统分屏命中");
        }
    }

    // Native hit testing can stop at any HWND between the caption glyph and the form.
    private sealed class DraftWindowLayout(TypingWindow owner) : TableLayoutPanel
    {
        protected override void WndProc(ref Message message)
        {
            if (!owner.PassMaximizeHitToWindow(ref message)) base.WndProc(ref message);
        }
    }

    private sealed class DraftTitleBar : Control
    {
        private readonly TypingWindow owner;
        private readonly DraftCaptionButton minimize, maximize, close;

        public DraftTitleBar(TypingWindow owner)
        {
            this.owner = owner;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.StandardDoubleClick, true);
            TabStop = false;
            minimize = AddButton(CaptionMinimize, "最小化");
            maximize = AddButton(CaptionMaximize, "最大化");
            close = AddButton(CaptionClose, "关闭窗口");
        }

        private DraftCaptionButton AddButton(int command, string name)
        {
            var button = new DraftCaptionButton(owner, command) { AccessibleName = name };
            button.Click += (_, _) => owner.RunDraftCaptionCommand(command);
            Controls.Add(button);
            return button;
        }

        internal bool IsDragPoint(Point point) => ClientRectangle.Contains(point) &&
            !close.Bounds.Contains(point) && !maximize.Bounds.Contains(point) && !minimize.Bounds.Contains(point);

        internal bool IsMaximizePoint(Point point) => maximize.Bounds.Contains(point);

        internal Point MaximizeScreenCenter => maximize.PointToScreen(new Point(maximize.Width / 2, maximize.Height / 2));

        internal bool SetMaximizeHover(bool hovered) => maximize.SetHovered(hovered);

        protected override void WndProc(ref Message message)
        {
            if (!owner.PassMaximizeHitToWindow(ref message)) base.WndProc(ref message);
        }

        internal void UpdateMaximizeButton()
        {
            maximize.AccessibleName = owner.WindowState == FormWindowState.Maximized ? "还原" : "最大化";
            maximize.Invalidate();
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (close == null) return;
            int width = owner.DraftPopupPixels(42), right = ClientSize.Width;
            int height = Math.Max(0, ClientSize.Height - 1);
            close.SetBounds(right - width, 0, width, height);
            maximize.SetBounds(right - width * 2, 0, width, height);
            minimize.SetBounds(right - width * 3, 0, width, height);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !IsDragPoint(e.Location)) return;
            if (e.Clicks > 1) owner.RunDraftCaptionCommand(CaptionMaximize);
            else SendCaptionMouseMessage(0x00A1, e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right && IsDragPoint(e.Location)) SendCaptionMouseMessage(0x00A5, e.Location);
        }

        private void SendCaptionMouseMessage(int message, Point location)
        {
            if (Capture) Capture = false;
            Point screen = PointToScreen(location);
            int packed = (screen.Y << 16) | (screen.X & 0xFFFF);
            SendDraftWindowMessage(owner.Handle, message, new IntPtr(CaptionDrag), new IntPtr(packed));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var palette = DraftPalette.Current;
            e.Graphics.Clear(palette.Chrome);
            using (var rule = new Pen(palette.Rule))
                e.Graphics.DrawLine(rule, 0, Height - 1, Width, Height - 1);
            int textX = owner.DraftPopupPixels(13);
            if (owner.ShowIcon && owner.Icon != null)
            {
                int side = owner.DraftPopupPixels(17);
                e.Graphics.DrawIcon(owner.Icon, new Rectangle(textX, (Height - side) / 2, side, side));
                textX += side + owner.DraftPopupPixels(9);
            }
            var bounds = new Rectangle(textX, 0, Math.Max(0, minimize.Left - textX - owner.DraftPopupPixels(12)), Height - 1);
            TextRenderer.DrawText(e.Graphics, owner.Text, Font, bounds, palette.Ink,
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    private sealed class DraftCaptionButton : Button
    {
        private readonly TypingWindow owner;
        private readonly int command;
        private bool hovered;

        internal DraftCaptionButton(TypingWindow owner, int command)
        {
            this.owner = owner;
            this.command = command;
            TabStop = false;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            SetHovered(true);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetHovered(false);
        }

        internal bool SetHovered(bool value)
        {
            if (hovered == value) return false;
            hovered = value;
            Invalidate();
            return true;
        }

        protected override void WndProc(ref Message message)
        {
            if (command != CaptionMaximize || !owner.PassMaximizeHitToWindow(ref message)) base.WndProc(ref message);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            var palette = DraftPalette.Current;
            graphics.Clear(palette.Chrome);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float unit = DeviceDpi / 96f * owner.DraftUiScale;
            bool closeHover = hovered && command == CaptionClose;
            if (hovered)
            {
                using var shape = DraftChromeShape(new RectangleF(unit, unit, Width - 2 * unit, Height - 2 * unit), 6 * unit);
                using var fill = new SolidBrush(closeHover ? palette.DestructiveInk : palette.Hover);
                graphics.FillPath(fill, shape);
            }
            using var pen = new Pen(closeHover ? DraftPalette.Opposite(palette.DestructiveInk) : palette.Ink, 1.15f * unit);
            float x = Width / 2f, y = Height / 2f, half = 4.5f * unit;
            switch (command)
            {
                case CaptionMinimize:
                    graphics.DrawLine(pen, x - half, y + 2 * unit, x + half, y + 2 * unit);
                    break;
                case CaptionMaximize when owner.WindowState == FormWindowState.Maximized:
                    graphics.DrawLines(pen, new[] { new PointF(x - 2 * unit, y - half), new PointF(x + half, y - half),
                        new PointF(x + half, y + 2 * unit) });
                    graphics.DrawRectangle(pen, x - half, y - 2 * unit, 6.5f * unit, 6.5f * unit);
                    break;
                case CaptionMaximize:
                    graphics.DrawRectangle(pen, x - half, y - half, 2 * half, 2 * half);
                    break;
                default:
                    graphics.DrawLine(pen, x - half, y - half, x + half, y + half);
                    graphics.DrawLine(pen, x - half, y + half, x + half, y - half);
                    break;
            }
        }
    }
}
