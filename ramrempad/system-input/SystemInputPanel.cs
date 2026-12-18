using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    // A transient surface belonging to RAMREM. It never has an editor owner,
    // a resize frame, a taskbar button or a second notification icon.
    private sealed class SystemInputPanel : Form
    {
        private Point anchor;
        private readonly Timer activation = new() { Interval = 25 };
        private IntPtr previousForeground, returnWindow;
        private uint returnProcess;
        private Action<bool> completed;
        private int generation;
        private bool opening, waitForRelease;
        private Size measuredSize;
        private int measuredDpi;
        private int Px(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

        internal string InputRevision { get; }

        internal SystemInputPanel(Point anchor, Font font, string inputRevision)
        {
            this.anchor = anchor;
            InputRevision = inputRevision;
            Text = AccessibleName = "RAMREM 设置";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = ShowIcon = MinimizeBox = MaximizeBox = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = ResizeRedraw = true;
            Font = font;
            ForeColor = TrialDocumentEditor.Ink;
            BackColor = TrialDocumentEditor.Paper;
            Padding = new Padding(2);
            activation.Tick += (_, _) => CheckActivation();
            // Create the HWND on the indicator monitor before measuring rows.
            Bounds = new Rectangle(anchor, new Size(1, 1));
            _ = Handle;
            Place(Px(276));
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            measuredSize = Size.Empty;
            // This is a menu surface. Suppress DWM's window transition only
            // for this HWND, leaving the editor and system settings alone.
            const int noTransitions = 3; // DWMWA_TRANSITIONS_FORCEDISABLED
            int disable = 1;
            DwmSetWindowAttribute(Handle, noTransitions, ref disable, sizeof(int));
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                // Composite the entire control tree. DoubleBuffered only
                // buffers the form itself, leaving child windows to flash.
                p.ExStyle |= 0x80 | 0x02000000; // WS_EX_TOOLWINDOW | WS_EX_COMPOSITED
                return p;
            }
        }

        internal static Rectangle Placement(Rectangle work, Point click, Size wanted, int gap)
        {
            int w = Math.Clamp(wanted.Width, 1, Math.Max(1, work.Width - 2 * gap));
            int h = Math.Clamp(wanted.Height, 1, Math.Max(1, work.Height - 2 * gap));
            int left = work.Left + gap, top = work.Top + gap;
            int right = Math.Max(left, work.Right - gap - w), bottom = Math.Max(top, work.Bottom - gap - h);
            int x = Math.Clamp(click.X - w / 2, left, right);
            int y = Math.Clamp(click.Y - h - gap, top, bottom);
            // Use the actual work area, including left, right, and top taskbars
            // and displays with negative origins. Never cover the indicator.
            if (click.Y >= work.Bottom) y = bottom;
            else if (click.Y < work.Top) y = top;
            else if (click.X < work.Left || click.X >= work.Right)
            {
                x = click.X < work.Left ? left : right;
                y = Math.Clamp(click.Y - h / 2, top, bottom);
            }
            else if (click.Y - h - gap < top && click.Y + gap <= bottom)
                y = click.Y + gap;
            return new Rectangle(x, y, w, h);
        }

        private void Place(int height)
        {
            var size = Size;
            Bounds = Placement(Screen.FromPoint(anchor).WorkingArea, anchor, new Size(Px(360), height), Px(6));
            if (size != Size || Region == null) ShapeDraftPopup(this, Px(7));
        }

        internal void Prepare()
        {
            // Build child HWNDs off screen. Do not Show or activate the form
            // until a real request arrives from the language indicator.
            static void CreateHandles(Control parent)
            {
                foreach (Control child in parent.Controls)
                {
                    _ = child.Handle;
                    if (child.HasChildren) CreateHandles(child);
                }
            }
            CreateHandles(this);
            PerformLayout();
        }

        // WinForms relays VisibleChanged to every nested table. On a clean
        // re-open their bounds are already correct. Keep the first layout
        // and all later edits, DPI changes and resizes fully dynamic.
        private void ShowPanel()
        {
            bool reuse = measuredSize == Size && measuredDpi == DeviceDpi;
            if (reuse) HoldLayout(this, true);
            try { Show(); }
            finally { if (reuse) HoldLayout(this, false); }
            measuredSize = Size;
            measuredDpi = DeviceDpi;

            static void HoldLayout(Control parent, bool hold)
            {
                if (!parent.HasChildren) return;
                if (hold) parent.SuspendLayout();
                foreach (Control child in parent.Controls) HoldLayout(child, hold);
                if (!hold) parent.ResumeLayout(false);
            }
        }

        internal void Open(Point click, Action<bool> finished)
        {
            if (Visible && !CanDismiss) return;
            generation++;
            if (Visible && Math.Abs(click.X - anchor.X) < Px(24) && Math.Abs(click.Y - anchor.Y) < Px(24))
                return; // Repeated requests on the same indicator do not toggle or rebuild it.

            opening = true;
            try
            {
                anchor = click;
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Place(Height);
                if (Visible) return;
                DialogResult = DialogResult.None;
                completed = finished;
                returnWindow = GetForegroundWindow();
                GetWindowThreadProcessId(returnWindow, out returnProcess);
                ShowPanel();
                if (!Visible) return;
                if (GetForegroundWindow() != Handle) SetForegroundWindow(Handle);
                // Show has already invalidated the exposed windows. Flush
                // pending paint as one frame without invalidating them twice.
                RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x180); // ALLCHILDREN | UPDATENOW
                previousForeground = GetForegroundWindow();
                if (previousForeground != Handle)
                {
                    waitForRelease = MouseState() < 0;
                    activation.Start();
                }
            }
            finally { opening = false; }
        }

        // Explicit Cancel/Save can activate the popup itself. Return focus
        // only to the still-visible original window, never after a click
        // elsewhere, a process change, a minimize, or a hidden desktop.
        internal void Finish(bool saved)
        {
            if (completed == null) return;
            DialogResult = saved ? DialogResult.OK : DialogResult.Cancel;
            if (GetForegroundWindow() == Handle && returnWindow != IntPtr.Zero &&
                returnProcess != 0 && returnProcess != Environment.ProcessId &&
                IsWindowVisible(returnWindow) && !IsIconic(returnWindow) && IsWindowEnabled(returnWindow) &&
                GetWindowThreadProcessId(returnWindow, out uint current) != 0 && current == returnProcess)
                SetForegroundWindow(returnWindow);
            Hide();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            PerformLayout();
            if (Controls.Find("inputScroll", true) is [Panel scroll] && scroll.Controls.Count > 0)
            {
                int content = scroll.Controls[0].Height;
                if (scroll.ClientSize.Height > 0 && content > 0)
                    Place(Height + content - scroll.ClientSize.Height + Px(7));
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 4 || Height < 4) return;
            using var frame = DraftPopupFrame(new Rectangle(0, 0, Width - 1, Height - 1), Px(7));
            using var pen = new Pen(SystemInformation.HighContrast ? ForeColor : DraftPalette.Current.Border);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(pen, frame);
        }

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);

        internal bool CanDismiss => !IsDisposed && IsHandleCreated &&
            IsWindowEnabled(Handle) && Controls.Count != 0 && Controls[0].Enabled;

        private bool IsPanelWindow(IntPtr window) =>
            window == Handle || window != IntPtr.Zero && GetAncestor(window, 3 /* GA_ROOTOWNER */) == Handle;

        // Only mouse buttons while visible and awaiting activation. Never
        // hook a mouse, capture another application's clicks or sample text.
        private int MouseState()
        {
            int primary = GetAsyncKeyState(1) | GetAsyncKeyState(4);
            int secondary = GetAsyncKeyState(2);
            Point point = Cursor.Position;
            // The shell may send the command before the opening right
            // button is released. That event belongs to the indicator.
            return Math.Abs(point.X - anchor.X) < Px(24) && Math.Abs(point.Y - anchor.Y) < Px(24)
                ? primary : primary | secondary;
        }

        private void CheckActivation()
        {
            if (!Visible || !IsHandleCreated || DialogResult != DialogResult.None)
            {
                activation.Stop();
                return;
            }
            var active = GetForegroundWindow();
            if (active == Handle)
            {
                activation.Stop();
                return;
            }
            int mouse = MouseState();
            bool pressed = !waitForRelease && (mouse & 0x8001) != 0;
            waitForRelease &= mouse < 0;
            if (!CanDismiss || IsPanelWindow(active)) return;
            bool changed = active != IntPtr.Zero && previousForeground != IntPtr.Zero && active != previousForeground;
            if (active != IntPtr.Zero) previousForeground = active;
            // Show Desktop can cover the panel without hiding or minimizing
            // its HWND. Do not leave a live dialog behind the desktop.
            var hit = WindowFromPoint(new Point(Left + Width / 2, Top + Height / 2));
            if (changed || (pressed && !Bounds.Contains(Cursor.Position)) ||
                (hit != IntPtr.Zero && GetAncestor(hit, 2 /* GA_ROOT */) != Handle && !IsPanelWindow(hit)))
                Hide();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible || completed == null) return;
            generation++;
            activation.Stop();
            var finish = completed;
            completed = null;
            returnWindow = IntPtr.Zero;
            if (DialogResult == DialogResult.None) DialogResult = DialogResult.Cancel;
            finish(DialogResult == DialogResult.OK);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (completed != null && WindowState == FormWindowState.Minimized && CanDismiss) Hide();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            // File selection temporarily deactivates the panel. Ignore old
            // messages from the previous presentation of this same HWND.
            if (opening || completed == null || !CanDismiss) return;
            int version = generation;
            BeginInvoke(() =>
            {
                if (generation != version || !Visible || !CanDismiss ||
                    DialogResult != DialogResult.None || IsPanelWindow(GetForegroundWindow())) return;
                Hide();
            });
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (e.Cancel || e.CloseReason != CloseReason.UserClosing || completed == null) return;
            e.Cancel = true;
            Finish(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                completed = null;
                activation.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
