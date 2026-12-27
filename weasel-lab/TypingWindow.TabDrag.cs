using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private DraftTabDrag draftTabDrag;

    private static void BindDraftTabDrag(DraftTab tab)
    {
        var button = tab.SelectButton;
        Point? press = null;
        button.MouseDown += (_, e) =>
        {
            tab.Owner.HideDraftTabPath();
            press = e.Button == MouseButtons.Left && (tab.Owner.draftTabs.Count > 1 || tab.Owner.createDraftWindow != null)
                ? e.Location : null;
        };
        button.MouseUp += (_, _) => press = null;
        button.MouseCaptureChanged += (_, _) => { if (!button.Capture) press = null; };
        button.MouseMove += (_, e) =>
        {
            var owner = tab.Owner;
            if (press is not Point origin || !button.Capture || owner.draftTabDrag != null ||
                (Math.Abs(e.X - origin.X) * 2 < SystemInformation.DragSize.Width &&
                 Math.Abs(e.Y - origin.Y) * 2 < SystemInformation.DragSize.Height)) return;
            press = null;
            owner.HideDraftTabPath();
            owner.draftTabMouseActivation = null;
            var drag = new DraftTabDrag(owner, tab, origin.X);
            owner.draftTabDrag = drag;
            owner.draftTabsStrip.Controls.Add(drag);
            drag.BringToFront();
            // Take capture away from the button so releasing over a label or ×
            // cannot dispatch the original click, even after scrolling the strip.
            drag.Capture = true;
            drag.Track(drag.PointToClient(button.PointToScreen(e.Location)));
        };
    }

    private void EndDraftTabDrag(bool drop = false)
    {
        if (draftTabDrag is not { } drag) return;
        draftTabDrag = null;
        Point? detach = drop && drag.Target < 0 && createDraftWindow != null ? drag.DropLocation : null;
        var receiver = detach is { } screen ? DraftTabReceiver(screen) : null;
        int slot = drag.ReceiverSlot(receiver);
        drag.Dispose();
        if (draftTabsFlow.IsDisposed || Disposing) return;
        if (!drop || drag.Target < 0)
        {
            draftTabsFlow.AutoScrollPosition = new Point(drag.InitialScroll, 0);
            if (detach is { } point)
            {
                if (receiver == null) DetachDraftTab(drag.Tab, point);
                else if (slot >= 0 && slot <= receiver.draftTabs.Count)
                    MoveDraftTabTo(drag.Tab, receiver, slot, false);
            }
            return;
        }
        int from = draftTabs.IndexOf(drag.Tab);
        if (from < 0 || drag.Target >= draftTabs.Count) return;
        if (from != drag.Target)
        {
            // Keep the active editor and its live input unchanged while sorting.
            draftTabs.RemoveAt(from);
            draftTabs.Insert(drag.Target, drag.Tab);
            if (draftTabs.Exists(tab => tab.RecoveryFile != null)) QueueDraftSave();
            draftTabsFlow.SuspendLayout();
            try
            {
                draftTabsFlow.Controls.SetChildIndex(drag.Tab.View, drag.Target);
                SizeDraftTabs();
            }
            finally { draftTabsFlow.ResumeLayout(true); }
            openTabs?.Save();
        }
        draftTabsFlow.ScrollControlIntoView(drag.Tab.View);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);

    // Use the topmost window both during the drag and at release. A strip
    // behind another window must never advertise or accept a drop.
    private TypingWindow DraftTabReceiver(Point point)
    {
        var other = Control.FromChildHandle(WindowFromPoint(point))?.FindForm() as TypingWindow;
        return other != null && other != this && other.draftWindows == draftWindows &&
            other.Enabled && other.Visible && !other.Disposing && other.WindowState != FormWindowState.Minimized &&
            other.draftTabsStrip is { Visible: true, Enabled: true } strip &&
            strip.ClientRectangle.Contains(strip.PointToClient(point)) ? other : null;
    }

    private int DraftDropNumber(DraftTab tab)
    {
        int number = tab.UntitledNumber;
        if (tab.Path == null && tab.RecoveredName == null)
            while (draftTabs.Exists(other => other.Path == null && other.UntitledNumber == number)) number++;
        return number;
    }

    private void DetachDraftTab(DraftTab tab, Point point)
    {
        int index = draftTabs.IndexOf(tab);
        if (index < 0) return;
        if (draftTabs.Count == 1)
        {
            tab.Document.StopWritingMotion();
            var reading = DraftReadingPosition.Capture(tab.Document);
            // With only one tab this is already the requested independent window.
            WindowState = FormWindowState.Normal;
            Bounds = DraftWindowAtDrop(point, Size, DeviceDpi);
            editor.Focus();
            RestoreMovedDraftPosition(tab, reading);
            return;
        }

        // Fully construct the new window before taking anything out of this one.
        TypingWindow destination;
        try { destination = createDraftWindow(this, point); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception || IsFileError(error))
        {
            SetDraftStatus("无法新建窗口，标签页已保留");
            return;
        }

        MoveDraftTabTo(tab, destination, 0, true);
    }

    private void MoveDraftTabTo(DraftTab tab, TypingWindow destination, int target, bool newWindow)
    {
        int index = draftTabs.IndexOf(tab);
        if (index < 0 || destination == this || destination.IsDisposed) return;
        var prior = destination.activeDraftTab;
        bool last = draftTabs.Count == 1;
        bool wasActive = tab == activeDraftTab;
        tab.Document.StopWritingMotion();
        var reading = wasActive ? DraftReadingPosition.Capture(tab.Document) : null;
        int number = tab.UntitledNumber;
        try
        {
            if (last)
            {
                tab.Viewport = tab.Document.GetViewport();
                SwitchDraftInput(null);
                tab.Document.Hide();
            }
            else if (wasActive) ActivateDraftTab(draftTabs[index == draftTabs.Count - 1 ? index - 1 : index + 1]);
            draftTabs.RemoveAt(index);
            tab.MoveTo(destination);
            if (!newWindow) tab.UntitledNumber = destination.DraftDropNumber(tab);
            destination.draftTabs.Insert(target, tab);
            destination.draftTabsFlow.Controls.Add(tab.View);
            destination.draftTabsFlow.Controls.SetChildIndex(tab.View, target);
            destination.ActivateDraftTab(tab);
        }
        catch
        {
            // Never dispose a transferred editor along with a failed destination.
            if (destination.activeDraftTab == tab) destination.ActivateDraftTab(prior);
            destination.draftTabs.Remove(tab);
            tab.UntitledNumber = number;
            tab.MoveTo(this);
            if (!draftTabs.Contains(tab)) draftTabs.Insert(index, tab);
            draftTabsFlow.Controls.Add(tab.View);
            draftTabsFlow.Controls.SetChildIndex(tab.View, index);
            draftChrome.EditorHost.Controls.Add(tab.Document);
            if (last)
            {
                if (tab.Pending != null) SwitchDraftInput(tab);
                tab.Document.Show();
                tab.Document.RestoreViewport(tab.Viewport);
                RefreshComposition();
            }
            else if (wasActive) ActivateDraftTab(tab);
            if (newWindow) destination.Close();
            else destination.SizeDraftTabs();
            SizeDraftTabs();
            SetDraftStatus("无法移出标签页，已恢复原位置");
            openTabs?.Save();
            return;
        }

        // Only the new window's empty placeholder is closed. Keep the original
        // RichEdit handle, undo stack, file encoding and recovery identity together.
        if (newWindow) destination.CloseDraftTabCore(prior);
        else destination.SizeDraftTabs();
        if (!last)
        {
            SizeDraftTabs();
            RefreshDraftFileTitle();
            if (draftTabs.Exists(other => other.RecoveryFile != null)) QueueDraftSave();
        }
        if (tab.Changed || tab.RecoveryFile != null) destination.QueueDraftSave();
        if (last) Close();
        destination.Activate();
        destination.editor.Focus();
        destination.RestoreMovedDraftPosition(tab, reading);
        destination.openTabs?.Save();
    }

    private void RestoreMovedDraftPosition(DraftTab tab, DraftReadingPosition? reading)
    {
        if (reading == null) return;
        var document = tab.Document;
        reading.Value.Restore(document);
        // Shown can resize the writing surface again after the toolbars and
        // paragraph rails are laid out. Do not reposition after an edit or switch.
        string content = tab.Session.Text;
        Post(() =>
        {
            if (tab != activeDraftTab || !tab.Active || !ReferenceEquals(content, tab.Session.Text) ||
                document.WritingWheelActive) return;
            document.Update();
            reading.Value.Restore(document);
        });
    }

    // Preview the new order on one buffered surface. The actual tab positions
    // stay stable for hit testing, even when neighbouring names have different widths.
    private sealed class DraftTabDrag : Control
    {
        private readonly TypingWindow owner;
        private readonly int grabX;
        private readonly int source;
        private readonly Timer scroll = new() { Interval = 16 };
        private Point pointer;
        private int step;
        private DragPreview preview;
        private DraftTabDropMark dropMark;
        internal Point DropLocation => PointToScreen(pointer);
        internal DraftTab Tab { get; }
        internal int InitialScroll { get; }
        internal int Target { get; private set; }

        // Track also runs on button-up. Commit the gap shown under that final
        // position only if the same unoccluded window can still accept it.
        internal int ReceiverSlot(TypingWindow receiver) =>
            receiver != null && dropMark is { IsDisposed: false } && dropMark.Parent == receiver.draftTabsStrip
                ? dropMark.Slot : -1;

        internal DraftTabDrag(TypingWindow window, DraftTab tab, int grab)
        {
            owner = window;
            Tab = tab;
            grabX = grab;
            source = Target = owner.draftTabs.IndexOf(tab);
            InitialScroll = -owner.draftTabsFlow.AutoScrollPosition.X;
            SetStyle(ControlStyles.Selectable, false);
            DoubleBuffered = true;
            TabStop = false;
            BackColor = owner.draftTabsFlow.BackColor;
            Bounds = new Rectangle(owner.draftTabsViewport.Location,
                new Size(owner.draftTabsFlow.ClientSize.Width, tab.View.Height));
            scroll.Tick += (_, _) =>
            {
                var flow = owner.draftTabsFlow;
                int before = -flow.AutoScrollPosition.X;
                flow.AutoScrollPosition = new Point(Math.Max(0, before + step), 0);
                if (-flow.AutoScrollPosition.X == before) scroll.Stop();
                else Track(pointer);
            };
        }

        internal void Track(Point point)
        {
            pointer = point;
            Rectangle strip = owner.draftTabsStrip.ClientRectangle;
            // A little slop keeps edge scrolling and small vertical slips in the tab row.
            strip.Inflate(owner.DraftPopupPixels(8), owner.DraftPopupPixels(8));
            bool inside = strip.Contains(Left + point.X, Top + point.Y);
            Cursor = inside || owner.createDraftWindow != null ? Tab.SelectButton.Cursor : Cursors.No;
            bool wasInside = Target >= 0;
            Target = inside ? source : -1;
            if (inside)
            {
                preview?.Hide();
                MarkReceiver(null, default);
            }
            else if (owner.createDraftWindow != null)
            {
                var screen = DropLocation;
                var receiver = owner.DraftTabReceiver(screen);
                MarkReceiver(receiver, screen);
                if (receiver != null) preview?.Hide();
                else
                {
                    preview ??= new DragPreview(Tab);
                    preview.Location = screen - new Size(grabX, Height / 2);
                    if (!preview.Visible) preview.Show(owner);
                }
            }
            var tabs = owner.draftTabs;
            int left = point.X - grabX, right = left + Tab.View.Width;
            if (inside)
            {
                while (Target > 0 && left < Middle(tabs[Target - 1])) Target--;
                while (Target >= source && Target < tabs.Count - 1 && right > Middle(tabs[Target + 1])) Target++;
            }
            int edge = Math.Min(owner.DraftPopupPixels(28), Width / 3);
            int speed = owner.DraftPopupPixels(12);
            step = !inside ? 0 : point.X < edge && tabs[0].View.Left < 0 ? -speed :
                point.X >= Width - edge && tabs[^1].View.Right > Width ? speed : 0;
            scroll.Enabled = step != 0;
            if (inside || wasInside) Invalidate();

            static int Middle(DraftTab tab) => tab.View.Left + tab.View.Width / 2;
        }

        private void MarkReceiver(TypingWindow receiver, Point screen)
        {
            if (dropMark != null && (dropMark.IsDisposed || dropMark.Parent != receiver?.draftTabsStrip))
            {
                dropMark.Dispose();
                dropMark = null;
            }
            if (receiver == null) return;
            dropMark ??= new DraftTabDropMark(receiver, Tab, grabX);
            dropMark.Position(receiver.draftTabsStrip.PointToClient(screen).X);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Track(e.Location);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && owner.draftTabDrag == this) owner.EndDraftTabDrag();
        }

        protected override void WndProc(ref Message m)
        {
            // Commit before WinForms releases capture on WM_LBUTTONUP.
            if (m.Msg == 0x0202 && owner.draftTabDrag == this)
            {
                Track(CaptionMessagePoint(m.LParam));
                bool reorder = Target >= 0;
                owner.EndDraftTabDrag(drop: true);
                if (reorder) owner.editor.Focus();
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var tabs = owner.draftTabs;
            int slot = Target < 0 ? source : Target;
            for (int i = 0; i < tabs.Count; i++)
            {
                var tab = tabs[i];
                if (tab == Tab) continue;
                int x = tab.View.Left;
                if (i >= slot && i < source) x += Tab.View.Width;
                if (i <= slot && i > source) x -= Tab.View.Width;
                if (x < Width && x + tab.View.Width > 0) PaintTab(e.Graphics, tab, x, false);
            }
            if (Target >= 0)
                PaintTab(e.Graphics, Tab, Math.Clamp(pointer.X - grabX, 0, Math.Max(0, Width - Tab.View.Width)), true);
        }

        private static void PaintTab(Graphics g, DraftTab tab, int x, bool lifted)
        {
            var state = g.Save();
            g.TranslateTransform(x, 0);
            tab.SelectButton.PaintFace(g, lifted);
            if (tab.CloseButton.Visible)
            {
                g.TranslateTransform(tab.CloseButton.Left, tab.CloseButton.Top);
                g.SetClip(tab.CloseButton.ClientRectangle);
                tab.CloseButton.PaintFace(g, lifted);
            }
            g.Restore(state);
        }

        // The live tab has capture. This lightweight copy can follow it outside the
        // window without changing focus, becoming an Alt+Tab target or catching a drop.
        private sealed class DragPreview : Form
        {
            private readonly DraftTab tab;

            internal DragPreview(DraftTab tab)
            {
                this.tab = tab;
                AutoScaleMode = AutoScaleMode.None;
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
                BackColor = tab.View.BackColor;
                ClientSize = tab.View.Size;
                DoubleBuffered = true;
                Opacity = 0.94;
                var padding = tab.SelectButton.Padding;
                var face = Rectangle.FromLTRB(padding.Left, padding.Top, Width - padding.Right, Height - padding.Bottom);
                using var path = DraftChromeShape(face, tab.Owner.DraftPopupPixels(6));
                Region = new Region(path);
            }

            protected override bool ShowWithoutActivation => true;
            protected override CreateParams CreateParams
            {
                get
                {
                    var style = base.CreateParams;
                    style.ExStyle |= 0x08000000 | 0x80 | 0x20; // NOACTIVATE | TOOLWINDOW | TRANSPARENT
                    return style;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0084) { m.Result = (IntPtr)(-1); return; } // WM_NCHITTEST, HTTRANSPARENT
                base.WndProc(ref m);
            }

            protected override void OnPaint(PaintEventArgs e) => PaintTab(e.Graphics, tab, 0, true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                scroll.Dispose();
                dropMark?.Dispose();
                preview?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
