using System;
using System.Drawing;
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
        drag.Dispose();
        if (draftTabsFlow.IsDisposed || Disposing) return;
        if (!drop || drag.Target < 0)
        {
            draftTabsFlow.AutoScrollPosition = new Point(drag.InitialScroll, 0);
            if (detach is { } point) DetachDraftTab(drag.Tab, point);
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

    private void DetachDraftTab(DraftTab tab, Point point)
    {
        int index = draftTabs.IndexOf(tab);
        if (index < 0) return;
        tab.Document.StopWritingMotion();
        var reading = DraftReadingPosition.Capture(tab.Document);
        if (draftTabs.Count == 1)
        {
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

        var empty = destination.activeDraftTab;
        bool wasActive = tab == activeDraftTab;
        if (wasActive) FlushConfirmation();
        bool carryInput = wasActive && HasComposition;
        try
        {
            if (wasActive) ActivateDraftTab(draftTabs[index == draftTabs.Count - 1 ? index - 1 : index + 1], movingComposition: carryInput);
            draftTabs.RemoveAt(index);
            tab.MoveTo(destination);
            destination.draftTabs.Add(tab);
            destination.draftTabsFlow.Controls.Add(tab.View);
            destination.ActivateDraftTab(tab, movingComposition: carryInput);
        }
        catch
        {
            // Never dispose a transferred editor along with a failed destination.
            if (destination.activeDraftTab == tab) destination.ActivateDraftTab(empty);
            destination.draftTabs.Remove(tab);
            tab.MoveTo(this);
            if (!draftTabs.Contains(tab)) draftTabs.Insert(index, tab);
            draftTabsFlow.Controls.Add(tab.View);
            draftTabsFlow.Controls.SetChildIndex(tab.View, index);
            draftChrome.EditorHost.Controls.Add(tab.Document);
            if (wasActive) ActivateDraftTab(tab, movingComposition: carryInput);
            destination.Close();
            SizeDraftTabs();
            SetDraftStatus("无法移出标签页，已恢复原位置");
            return;
        }

        // Only the new window's empty placeholder is closed. Keep the original
        // RichEdit handle, undo stack, file encoding and recovery identity together.
        if (carryInput) MoveDraftCompositionTo(destination);
        destination.CloseDraftTabCore(empty);
        SizeDraftTabs();
        RefreshDraftFileTitle();
        if (draftTabs.Exists(other => other.RecoveryFile != null)) QueueDraftSave();
        if (tab.Changed || tab.RecoveryFile != null) destination.QueueDraftSave();
        destination.Activate();
        destination.editor.Focus();
        destination.RestoreMovedDraftPosition(tab, reading);
    }

    private void MoveDraftCompositionTo(TypingWindow destination)
    {
        // Both windows run on the same UI thread. Hand off the live session only
        // after the editor has moved. Replaying keystrokes would lose choices,
        // caret and page, and could teach the dictionary a second time.
        bool refining = requestPending || draftCandidateRequest != null;
        CancelDraftCandidateRequest();
        (lab, destination.lab) = (destination.lab, lab);
        (englishSeparator, destination.englishSeparator) = (destination.englishSeparator, englishSeparator);
        (draftInputOptions, destination.draftInputOptions) = (destination.draftInputOptions, draftInputOptions);
        foreach (var other in draftTabs) other.Session.Learning?.AttachInputSession(lab);
        destination.draft.Learning?.AttachInputSession(MixedComposition ? inputSegments[0].Session : destination.lab);
        destination.inputSegments.AddRange(inputSegments);
        destination.segmentIndex = segmentIndex;
        destination.enteringEnglish = enteringEnglish;
        destination.segmentRevision++;
        destination.selectedPreeditPrefix = selectedPreeditPrefix;
        destination.syllableTab = syllableTab;
        destination.draftShowAllCandidates = draftShowAllCandidates;
        destination.modelSuspended = modelSuspended;
        destination.correction = correction;
        destination.checkedMode = checkedMode;
        destination.checkedMs = checkedMs;
        inputSegments.Clear();
        segmentIndex = 0;
        enteringEnglish = false;
        segmentRevision++;
        modelSuspended = false;
        InvalidateRanking();
        RefreshComposition();
        destination.RefreshComposition();
        if (refining && !destination.modelSuspended) destination.EnqueueRefinement();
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
        internal Point DropLocation => PointToScreen(pointer);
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
            Rectangle strip = owner.draftTabsStrip.ClientRectangle;
            // A little slop keeps edge scrolling and small vertical slips in the tab row.
            strip.Inflate(owner.DraftPopupPixels(8), owner.DraftPopupPixels(8));
            bool inside = strip.Contains(Left + point.X, Top + point.Y);
            Cursor = inside || owner.createDraftWindow != null ? Tab.SelectButton.Cursor : Cursors.No;
            Target = inside ? source : -1;
            if (inside) preview?.Hide();
            else if (owner.createDraftWindow != null)
            {
                preview ??= new DragPreview(Tab);
                preview.Location = DropLocation - new Size(grabX, Height / 2);
                if (!preview.Visible) preview.Show(owner);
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

            protected override void OnPaint(PaintEventArgs e) => PaintTab(e.Graphics, tab, 0, true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                scroll.Dispose();
                preview?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
