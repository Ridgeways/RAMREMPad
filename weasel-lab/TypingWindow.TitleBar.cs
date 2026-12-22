using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private const int CaptionHitTestMessage = 0x0084;
    private const int CaptionTransparent = -1, CaptionClient = 1, CaptionDrag = 2, CaptionMinimize = 8, CaptionMaximize = 9, CaptionClose = 20;
    private const int ResizeTop = 12, ResizeTopLeft = 13, ResizeTopRight = 14;
    private const int SystemCommandMessage = 0x0112;
    private const int SystemMinimize = 0xF020, SystemMaximize = 0xF030, SystemRestore = 0xF120;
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out CaptionRectangle value, int size);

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

    protected override void WndProc(ref Message message)
    {
        if (useDraftTitleBar && HandleDraftFrameMessage(ref message)) return;
        base.WndProc(ref message);
    }

    private bool HandleDraftFrameMessage(ref Message message)
    {
        const int getMinMaxInfo = 0x0024;
        const int calculateClient = 0x0083;
        const int size = 0x0005, activate = 0x0006, activateApp = 0x001C;
        const int destroy = 0x0002, enterMenuLoop = 0x0211;
        const int nonClientMove = 0x00A0, nonClientDown = 0x00A1, nonClientUp = 0x00A2, nonClientHover = 0x02A0;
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
        if (message.Msg == calculateClient && message.LParam != IntPtr.Zero && !IsIconic(message.HWnd))
        {
            var outer = Marshal.PtrToStructure<CaptionRectangle>(message.LParam);
            CaptionRectangle client;
            if (IsZoomed(message.HWnd))
            {
                // The custom caption fills the maximized frame without the normal resize border.
                Rectangle work = Rectangle.Intersect(outer.Bounds, Screen.FromRectangle(outer.Bounds).WorkingArea);
                if (work.Width <= 0 || work.Height <= 0) return false;
                base.WndProc(ref message);
                client = new CaptionRectangle { Left = work.Left, Top = work.Top, Right = work.Right, Bottom = work.Bottom };
            }
            else
            {
                // Preserve the native side and bottom borders. Leaving any nonclient
                // space above the custom caption exposes the native caption buttons.
                base.WndProc(ref message);
                client = Marshal.PtrToStructure<CaptionRectangle>(message.LParam);
                client.Top = outer.Top;
            }
            Marshal.StructureToPtr(client, message.LParam, false);
            message.Result = IntPtr.Zero;
            return true;
        }
        if (draftTitleBar?.IsHandleCreated != true || IsDisposed) return false;

        bool overMaximize = message.WParam == new IntPtr(CaptionMaximize);
        switch (message.Msg)
        {
            case activate:
                // WA_ACTIVE can arrive before the shell's SC_RESTORE, or alone.
                // The existing low-priority UI tick yields to queued commands.
                CancelDraftActivation();
                if ((message.WParam.ToInt64() & 0xffff) == 1 && IsIconic(message.HWnd) && timer != null)
                {
                    pendingDraftActivation = message.HWnd;
                    timer.Tick += RestoreActivatedDraft;
                }
                return false;
            case size:
            case destroy:
            case activateApp when message.WParam == IntPtr.Zero:
                // A normal restore, a later minimize or switching away wins.
                CancelDraftActivation();
                return false;
            case SystemCommandMessage when pendingDraftActivation == message.HWnd &&
                IsDraftRestoreCommand(message) && IsIconic(message.HWnd):
                CancelDraftActivation();
                base.WndProc(ref message);
                RememberDraftRestore(message.HWnd);
                return true;
            case SystemCommandMessage:
            case enterMenuLoop:
                restoredDraftActivation = IntPtr.Zero;
                return false;
            case CaptionHitTestMessage:
                int hit = DraftFrameHit(CaptionMessagePoint(message.LParam));
                if (hit == 0) return false;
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
            case nonClientHover when overMaximize:
                // Keep HTMAXBUTTON and mouse tracking for Snap, without a
                // second caption text hint over our own painted button.
                message.Result = IntPtr.Zero;
                return true;
            case nonClientDown when message.WParam == new IntPtr(CaptionDrag):
                // Give up the insertion caret without consuming Windows' drag,
                // double-click, or Snap handling for the caption.
                FocusDraftControl(draftTitleBar);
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

    private int TopResizeHit(Point screenPoint)
    {
        Point point = PointToClient(screenPoint);
        if (point.Y < 0 || point.Y >= LogicalToDeviceUnits(5) || IsZoomed(Handle)) return 0;
        int corner = LogicalToDeviceUnits(12);
        if (point.X < corner) return ResizeTopLeft;
        if (point.X >= ClientSize.Width - corner) return ResizeTopRight;
        return ResizeTop;
    }

    private int DraftFrameHit(Point screen)
    {
        int resize = TopResizeHit(screen);
        if (resize != 0) return resize;
        if (!ClientRectangle.Contains(PointToClient(screen))) return 0;
        Point titlePoint = draftTitleBar.PointToClient(screen);
        // Windows handles caption drags, double-clicks, the system menu and Snap
        // only when the top-level window owns the hit from the first press.
        if (draftTitleBar.IsMaximizePoint(titlePoint)) return CaptionMaximize;
        return draftTitleBar.IsDragPoint(titlePoint) ? CaptionDrag : CaptionClient;
    }

    private bool PassFrameHitToWindow(ref Message message)
    {
        if (message.Msg != CaptionHitTestMessage || draftTitleBar?.IsHandleCreated != true) return false;
        if (DraftFrameHit(CaptionMessagePoint(message.LParam)) is 0 or CaptionClient) return false;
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
                SendDraftSystemCommand(SystemMinimize);
                break;
            case CaptionMaximize:
                SendDraftSystemCommand(IsZoomed(Handle) ? SystemRestore : SystemMaximize);
                break;
            case CaptionClose:
                Close();
                break;
        }
    }

    private void SendDraftSystemCommand(int command) =>
        SendDraftWindowMessage(Handle, SystemCommandMessage, new IntPtr(command), IntPtr.Zero);

    private void VerifyDraftMaximizedFrame(Action<bool, string> require)
    {
        Rectangle work = Screen.FromHandle(Handle).WorkingArea;
        VerifyRestoredFrame();
        VerifyMaximizeHit();
        bool enabled = Enabled;
        try
        {
            Enabled = true;
            VerifyCaptionDoubleClick(true);
            VerifyCaptionDoubleClick(false);
            VerifyRestoredFrame();
            VerifyMinimize(false);
            RunDraftCaptionCommand(CaptionMaximize);
            // GetWindowRect includes Windows' invisible resize margins outside the work area.
            const int extendedFrameBounds = 9;
            int result = DwmGetWindowAttribute(Handle, extendedFrameBounds, out var visible, Marshal.SizeOf<CaptionRectangle>());
            require(IsZoomed(Handle) && GetWindowRect(Handle, out var frame) && frame.Bounds.Contains(work) &&
                (result < 0 || visible.Bounds == work), "最大化窗口外框必须留出系统任务栏");
            require(RectangleToScreen(ClientRectangle) == work &&
                draftTitleBar.RectangleToScreen(draftTitleBar.ClientRectangle).Location == work.Location &&
                draftTitleBar.Height > 0, "最大化后正文和标题栏未对齐工作区");
            VerifyMaximizeHit();
            VerifyMinimize(true);
            RunDraftCaptionCommand(CaptionMaximize);
            require(!IsZoomed(Handle) && !IsIconic(Handle), "自定义标题栏未还原窗口");
            VerifyRestoredFrame();
            VerifyMaximizeHit();
        }
        finally
        {
            Enabled = enabled;
            WindowState = FormWindowState.Normal;
        }

        void VerifyRestoredFrame()
        {
            Point top = draftTitleBar.PointToScreen(Point.Empty);
            require(GetWindowRect(Handle, out var frame) && frame.Top == top.Y,
                "自定义标题栏上方露出了系统标题栏");
            require(TopResizeHit(top) == ResizeTopLeft &&
                TopResizeHit(new Point(top.X + ClientSize.Width - 1, top.Y)) == ResizeTopRight &&
                TopResizeHit(new Point(draftTitleBar.MaximizeScreenCenter.X, top.Y)) == ResizeTop,
                "普通窗口的顶边或顶角无法调整大小");
        }

        void VerifyCaptionDoubleClick(bool maximize)
        {
            const int nonClientDoubleClick = 0x00A3;
            Point screen = draftTitleBar.PointToScreen(new Point(
                draftTitleBar.MinimizeButton.Left * 2 / 3, draftTitleBar.Height / 2));
            IntPtr packed = new IntPtr((screen.Y << 16) | (screen.X & 0xFFFF));
            int Hit(Control control) =>
                SendDraftWindowMessage(control.Handle, CaptionHitTestMessage, IntPtr.Zero, packed).ToInt32();
            require(Hit(draftTitleBar) == CaptionTransparent && Hit(draftTitleBar.Parent) == CaptionTransparent &&
                Hit(this) == CaptionDrag, "标题栏空白处的鼠标事件没有交给主窗口");
            SendDraftWindowMessage(Handle, nonClientDoubleClick, new IntPtr(CaptionDrag), packed);
            require(!IsIconic(Handle) && IsZoomed(Handle) == maximize,
                maximize ? "双击标题栏没有最大化" : "双击标题栏没有还原");
        }

        void VerifyMinimize(bool maximized)
        {
            Button button = draftTitleBar.MinimizeButton;
            // Reproduce the capture that is still held when a mouse click fires.
            button.Capture = true;
            try
            {
                require(button.Capture, "最小化按钮未能获得鼠标捕获");
                button.PerformClick();
                require(IsIconic(Handle) && !button.Capture, "点击最小化后窗口没有收起");
            }
            finally { if (button.Capture) button.Capture = false; }
            RestoreDraftWindowIfMinimized();
            require(!IsIconic(Handle) && IsZoomed(Handle) == maximized, "最小化后没有恢复原窗口状态");
        }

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
            if (!owner.PassFrameHitToWindow(ref message)) base.WndProc(ref message);
        }
    }

    private sealed class DraftTitleBar : Control
    {
        private readonly TypingWindow owner;
        private readonly DraftCaptionButton minimize, maximize, close;

        public DraftTitleBar(TypingWindow owner)
        {
            this.owner = owner;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            minimize = AddButton(CaptionMinimize, "最小化");
            maximize = AddButton(CaptionMaximize, "最大化");
            close = AddButton(CaptionClose, "关闭窗口");
        }

        private DraftCaptionButton AddButton(int command, string name)
        {
            var button = new DraftCaptionButton(owner, command) { AccessibleName = name };
            button.Click += (_, _) =>
            {
                // WinForms raises Click before releasing the mouse. Windows ignores
                // SC_MINIMIZE while a child button still owns that capture.
                if (button.Capture) button.Capture = false;
                owner.RunDraftCaptionCommand(command);
            };
            Controls.Add(button);
            return button;
        }

        internal bool IsDragPoint(Point point) => ClientRectangle.Contains(point) &&
            !close.Bounds.Contains(point) && !maximize.Bounds.Contains(point) && !minimize.Bounds.Contains(point);

        internal bool IsMaximizePoint(Point point) => maximize.Bounds.Contains(point);

        internal Button MinimizeButton => minimize;

        internal Point MaximizeScreenCenter => maximize.PointToScreen(new Point(maximize.Width / 2, maximize.Height / 2));

        internal bool SetMaximizeHover(bool hovered) => maximize.SetHovered(hovered);

        protected override void WndProc(ref Message message)
        {
            if (!owner.PassFrameHitToWindow(ref message)) base.WndProc(ref message);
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
            if (!owner.PassFrameHitToWindow(ref message)) base.WndProc(ref message);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            var palette = DraftPalette.Current;
            bool close = command == CaptionClose;
            Color background = palette.Chrome;
            if (hovered)
                background = close
                    ? DraftPalette.Blend(palette.Chrome, palette.CloudSignal, palette.IsDark ? 0.38 : 0.70)
                    : palette.Hover;
            graphics.Clear(background);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float unit = DeviceDpi / 96f * owner.DraftUiScale;
            using var pen = new Pen(palette.Ink, (close ? 1.4f : 1.15f) * unit);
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
