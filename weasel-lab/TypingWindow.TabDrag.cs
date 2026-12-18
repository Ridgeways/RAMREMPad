using System;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private DraftTabDrag draftTabDrag;

    private void BindDraftTabDrag(DraftTab tab)
    {
        var button = tab.SelectButton;
        Point? press = null;
        button.MouseDown += (_, e) =>
        {
            HideDraftTabPath();
            press = e.Button == MouseButtons.Left && draftTabs.Count > 1 ? e.Location : null;
        };
        button.MouseUp += (_, _) => press = null;
        button.MouseCaptureChanged += (_, _) => { if (!button.Capture) press = null; };
        button.MouseMove += (_, e) =>
        {
            if (press is not Point origin || !button.Capture || draftTabDrag != null ||
                Math.Abs(e.X - origin.X) * 2 < SystemInformation.DragSize.Width) return;
            press = null;
            HideDraftTabPath();
            draftTabMouseActivation = null;
            var drag = new DraftTabDrag(this, tab, origin.X);
            draftTabDrag = drag;
            draftTabsStrip.Controls.Add(drag);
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
        drag.Dispose();
        if (draftTabsFlow.IsDisposed || Disposing) return;
        if (!drop || drag.Target < 0)
        {
            draftTabsFlow.AutoScrollPosition = new Point(drag.InitialScroll, 0);
            return;
        }
        int from = draftTabs.IndexOf(drag.Tab);
        if (from < 0 || drag.Target >= draftTabs.Count) return;
        if (from != drag.Target)
        {
            // Move the existing document and its view together. Switching tabs
            // here would commit the editor's unfinished composition.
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
        }
        draftTabsFlow.ScrollControlIntoView(drag.Tab.View);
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
        internal DraftTab Tab { get; }
        internal int InitialScroll { get; }
        internal int Target { get; private set; }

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
            bool inside = point.Y >= -Height && point.Y < 2 * Height;
            Cursor = inside ? Tab.SelectButton.Cursor : Cursors.No;
            Target = inside ? source : -1;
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
            Invalidate();

            static int Middle(DraftTab tab) => tab.View.Left + tab.View.Width / 2;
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
                owner.EndDraftTabDrag(drop: true);
                owner.editor.Focus();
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
                if (x < Width && x + tab.View.Width > 0) PaintTab(tab, x, false);
            }
            int dragged = Target < 0 ? Tab.View.Left : Math.Clamp(pointer.X - grabX, 0, Math.Max(0, Width - Tab.View.Width));
            PaintTab(Tab, dragged, Target >= 0);

            void PaintTab(DraftTab tab, int x, bool lifted)
            {
                var g = e.Graphics;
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
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) scroll.Dispose();
            base.Dispose(disposing);
        }
    }
}
