using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

public sealed record TrialParagraphVisual(long Id, string Preview, int? EditorY, bool ReviewReady = false);

public sealed class TrialParagraphChrome : UserControl
{
    private static Color Paper => TrialDocumentEditor.Paper;
    private static Color SourcePaper => TrialDocumentEditor.SourcePaper;
    private static Color Toolbar => TrialDocumentEditor.Chrome;
    private static Color Rule => TrialDocumentEditor.Rule;
    private static Color Border => DraftPalette.Current.Border;
    private static Color Ink => TrialDocumentEditor.Ink;
    private static Color QuietInk => TrialDocumentEditor.SecondaryInk;
    private static Color Accent => TrialDocumentEditor.Accent;
    private static Color AccentWash => TrialDocumentEditor.Hover;
    private static Color QuietIcon => DraftPalette.Current.QuietIcon;
    private static Color CopiedInk => DraftPalette.Current.CopiedInk;
    private static Color CopiedPaper => DraftPalette.Current.CopiedPaper;

    private enum RailKind { Top, Left, Right }
    private enum ActionKind { None, Toggle, Copy, ParagraphMenu, Navigate, CopySelection, ScrollBack, ScrollForward }
    private readonly record struct Target(ActionKind Action, long Id = 0);
    private readonly record struct TopStrip(int Start, int Count, int Step, int LeftArrow, int RightArrow);

    private readonly Rail top;
    private readonly Rail left;
    private readonly Rail right;
    private readonly Panel toolbarRule;
    private readonly DraftScrollBar documentScrollbar;
    private readonly Timer copyFlash = new Timer { Interval = 1250 };
    private TrialParagraphVisual[] paragraphs = Array.Empty<TrialParagraphVisual>();
    private (int Line, int EditorY)[] sourceLines = Array.Empty<(int, int)>();
    private bool sourceLinesVisible;
    private HashSet<long> selected = new HashSet<long>();
    private long? active;
    private int firstTopItem;
    private int firstRightItem;
    private int rightAnchor = -1;
    private int rightWheelDelta;
    private Target copied;
    private TrialDocumentEditor documentEditor;
    private Control navigationPane;
    private Panel navigationCommandHost;
    private NavigationDivider navigationDivider;
    private Control tabStrip;
    private double uiScale = 1;
    private double? navigationFraction;
    private bool arrangingEditor;
    private bool updatingDocumentScrollbar;
    private Rectangle editorCutout;
    private Size clippedEditorSize;
    private Rectangle pendingBodyRepaint;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr window, ref NativeRectangle rectangle, IntPtr region, uint flags);

    public Control EditorHost { get; }
    public Control FileCommandsHost { get; }
    public Control ViewCommandsHost { get; }
    public event Action<long> CopyParagraph;
    public event Action<long, Point> ShowParagraphMenu;
    public event Action<long, bool, bool> SelectParagraphs;
    public event Action<long> NavigateParagraph;
    public event Action CopySelectedParagraphs;
    internal event Action NavigationFractionChanged;

    internal double UiScale
    {
        get => uiScale;
        set
        {
            if (uiScale == value) return;
            uiScale = value;
            documentScrollbar.Width = Math.Max(1, Px(15));
            PerformLayout();
            top.RefreshTargets();
            left.RefreshTargets();
            right.RefreshTargets();
            navigationDivider?.Invalidate();
        }
    }

    internal double? NavigationFraction
    {
        get => navigationFraction;
        set
        {
            double? fraction = value is > 0 and < 1 ? value : null;
            if (navigationFraction == fraction) return;
            navigationFraction = fraction;
            PerformLayout();
        }
    }

    public TrialParagraphChrome()
    {
        BackColor = Paper;
        TabStop = false;
        top = new Rail(this, RailKind.Top, "段落多选与复制") { BackColor = Toolbar };
        left = new Rail(this, RailKind.Left, "段落菜单和复制");
        right = new Rail(this, RailKind.Right, "预览和定位段落");
        EditorHost = new Panel { BackColor = Paper, Margin = Padding.Empty, AccessibleName = "笔记正文" };
        documentScrollbar = new DraftScrollBar
        {
            Dock = DockStyle.Right, Width = Math.Max(1, Px(15)), BackColor = Paper,
            Visible = false, AccessibleName = "正文滚动条"
        };
        documentScrollbar.ValueChanged += (_, _) =>
        {
            if (!updatingDocumentScrollbar && documentEditor != null)
                documentEditor.ScrollWritingViewport(documentScrollbar.Value);
        };
        EditorHost.Controls.Add(documentScrollbar);
        FileCommandsHost = new Panel { BackColor = Toolbar, Margin = Padding.Empty };
        ViewCommandsHost = new Panel { BackColor = Toolbar, Margin = Padding.Empty };
        toolbarRule = new Panel { BackColor = Rule, TabStop = false, Enabled = false };
        Controls.AddRange(new[] { EditorHost, FileCommandsHost, ViewCommandsHost, top, left, right, toolbarRule });
        right.BringToFront();
        copyFlash.Tick += (_, _) => ClearCopyFeedback();
    }

    internal void HostDocument(TrialDocumentEditor editor)
    {
        if (documentEditor != null) documentEditor.NativeTextClientWidthChanged -= PositionRightRail;
        if (documentEditor != editor)
        {
            firstRightItem = rightWheelDelta = 0;
            rightAnchor = -1;
        }
        documentEditor = editor;
        editor.NativeTextClientWidthChanged += PositionRightRail;
        EditorHost.Controls.Add(editor);
        editor.BringToFront();
        PerformLayout();
    }

    internal void UpdateDocumentScrollbar()
    {
        if (documentEditor == null) return;
        int maximum = documentEditor.WritingScrollMaximum;
        int page = Math.Max(1, documentEditor.ClientSize.Height);
        updatingDocumentScrollbar = true;
        try
        {
            int rangeEnd = maximum + page - 1;
            if (documentScrollbar.Maximum != rangeEnd || documentScrollbar.LargeChange != page)
            {
                documentScrollbar.Maximum = rangeEnd;
                documentScrollbar.LargeChange = page;
                documentScrollbar.Invalidate();
            }
            documentScrollbar.SmallChange = documentEditor.WritingLineHeight;
            documentScrollbar.Value = Math.Clamp(documentEditor.GetViewport().Y, 0, maximum);
            bool visible = maximum > 0;
            if (documentScrollbar.Visible != visible)
            {
                documentScrollbar.Visible = visible;
                PositionRightRail();
            }
        }
        finally { updatingDocumentScrollbar = false; }
    }

    internal void HostNavigation(Control pane, Control command)
    {
        navigationPane = pane;
        navigationCommandHost = new Panel { BackColor = Toolbar, Margin = Padding.Empty };
        navigationCommandHost.Controls.Add(command);
        Controls.Add(pane);
        Controls.Add(navigationCommandHost);
        navigationDivider = new NavigationDivider(this);
        Controls.Add(navigationDivider);
        pane.VisibleChanged += (_, _) => PerformLayout();
        PerformLayout();
    }

    internal void HostTabStrip(Control strip)
    {
        tabStrip = strip;
        Controls.Add(strip);
        strip.SizeChanged += (_, _) => PerformLayout();
        PerformLayout();
    }

    internal void ApplyCurrentTheme()
    {
        Color background = sourceLinesVisible ? SourcePaper : Paper;
        BackColor = EditorHost.BackColor = left.BackColor = right.BackColor = documentScrollbar.BackColor = background;
        top.BackColor = FileCommandsHost.BackColor = ViewCommandsHost.BackColor = Toolbar;
        if (navigationCommandHost != null) navigationCommandHost.BackColor = Toolbar;
        toolbarRule.BackColor = Rule;
        Invalidate(true);
    }

    public void NotifyCopied(long? paragraphId)
    {
        copied = paragraphId is long id ? new Target(ActionKind.Copy, id) : new Target(ActionKind.CopySelection);
        copyFlash.Stop();
        copyFlash.Start();
        top.Invalidate();
        left.Invalidate();
    }

    public void ClearCopyFeedback()
    {
        copyFlash.Stop();
        copied = default;
        top.Invalidate();
        left.Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (documentEditor != null) documentEditor.NativeTextClientWidthChanged -= PositionRightRail;
            copyFlash.Dispose();
        }
        base.Dispose(disposing);
    }

    internal static string BuildPreview(ReadOnlySpan<char> source)
    {
        const int limit = 38;
        var result = new StringBuilder(limit + 2);
        int count = 0;
        bool space = false;
        foreach (Rune rune in source.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune)) { space = count != 0; continue; }
            if (count + (space ? 1 : 0) >= limit) { result.Append('…'); break; }
            if (space) { result.Append(' '); count++; }
            if (rune.IsBmp) result.Append((char)rune.Value);
            else result.Append(rune.ToString());
            count++;
            space = false;
        }
        return result.ToString();
    }

    public void UpdateParagraphs(IReadOnlyList<TrialParagraphVisual> items, long? activeId, IReadOnlySet<long> selectedIds,
        bool bodyScrolled = false)
    {
        bool activeChanged = active != activeId;
        bool selectionChanged = !selected.SetEquals(selectedIds);
        bool paragraphsChanged = !paragraphs.SequenceEqual(items);
        if (!activeChanged && !selectionChanged && !paragraphsChanged && !bodyScrolled &&
            (rightAnchor >= 0 || items.Count == 0)) return;
        long? viewedId = rightAnchor >= 0 && rightAnchor < paragraphs.Length ? paragraphs[rightAnchor].Id : null;

        if (paragraphsChanged) paragraphs = items.ToArray();
        if (selectionChanged) selected = new HashSet<long>(selectedIds);
        active = activeId;
        if (activeChanged) RevealActiveItem();
        else ClampTopOffset();
        FollowRightParagraph(viewedId, activeChanged, bodyScrolled);

        top.RefreshTargets();
        left.RefreshTargets();
        right.RefreshTargets();
    }

    public void SetSourceLines(bool visible, IReadOnlyList<(int Line, int EditorY)> lines)
    {
        bool layoutChanged = sourceLinesVisible != visible;
        if (!layoutChanged && (!visible || sourceLines.SequenceEqual(lines))) return;

        sourceLinesVisible = visible;
        sourceLines = visible ? lines.ToArray() : Array.Empty<(int, int)>();
        if (layoutChanged)
        {
            Color background = visible ? SourcePaper : Paper;
            BackColor = EditorHost.BackColor = left.BackColor = right.BackColor = documentScrollbar.BackColor = background;
            PerformLayout();
        }
        left.Invalidate();
    }

    private int Px(int value) => (int)Math.Round(value * uiScale * DeviceDpi / 96.0);
    private int ParagraphRailWidth => Px(48);
    private int ParagraphActionsWidth => Math.Min(left.Width, ParagraphRailWidth);
    private int ParagraphMenuWidth => Math.Min(ParagraphActionsWidth / 2, Px(21));
    private int DividerWidth => Math.Min(Px(8), ClientSize.Width);

    private int ClampNavigationWidth(int width)
    {
        int available = ClientSize.Width - DividerWidth;
        int max = Math.Min(available * 2 / 3, Math.Max(available / 4, available - Px(315)));
        return Math.Clamp(width, Math.Min(max, Px(135)), max);
    }

    private void ResizeNavigation(int width)
    {
        int available = ClientSize.Width - DividerWidth;
        int clamped = ClampNavigationWidth(width);
        if (available == 0 || clamped == navigationPane.Width) return;
        NavigationFraction = clamped / (double)available;
    }

    private int RightRailLeft(int railWidth)
    {
        int editorLeft = EditorHost.Left + (documentEditor?.Left ?? 0);
        int clientWidth = documentEditor?.NativeTextClientWidth ?? EditorHost.ClientSize.Width;
        return editorLeft + Math.Max(0, clientWidth - railWidth);
    }

    private void PositionRightRail() => ArrangeEditorBody(EditorHost.Bounds, right.Width);

    private void ArrangeEditorBody(Rectangle bounds, int previewWidth)
    {
        if (arrangingEditor) return;
        Rectangle previousEditor = EditorHost.Bounds;
        Rectangle previousRail = right.Bounds;
        arrangingEditor = true;
        try
        {
            documentEditor?.ReservePreviewMargin(previewWidth);
            EditorHost.Bounds = bounds;
            right.SetBounds(RightRailLeft(previewWidth), bounds.Top, previewWidth, bounds.Height);
            ClipEditorAroundPreview();
        }
        finally { arrangingEditor = false; }

        if (previousEditor != bounds || previousRail != right.Bounds)
            QueueBodyRepaint(Rectangle.Union(previousEditor, bounds));
    }

    private void ClipEditorAroundPreview()
    {
        Rectangle cutout = right.Bounds;
        cutout.Offset(-EditorHost.Left, -EditorHost.Top);
        cutout.Intersect(EditorHost.ClientRectangle);
        if (cutout == editorCutout && clippedEditorSize == EditorHost.ClientSize) return;
        editorCutout = cutout;
        clippedEditorSize = EditorHost.ClientSize;

        // Let Win32 clip the RichEdit HWND and its own drawing around the preview while retaining
        // the native scrollbar and its hit area in the narrow strip on the right.
        Region clip = null;
        if (cutout.Width > 0 && cutout.Height > 0)
        {
            clip = new Region(EditorHost.ClientRectangle);
            clip.Exclude(cutout);
        }
        EditorHost.Region = clip;
    }

    private void QueueBodyRepaint(Rectangle dirty)
    {
        if (!IsHandleCreated || !Visible || dirty.Width == 0 || dirty.Height == 0) return;
        bool queued = !pendingBodyRepaint.IsEmpty;
        pendingBodyRepaint = queued ? Rectangle.Union(pendingBodyRepaint, dirty) : dirty;
        if (!queued) BeginInvoke((Action)RepaintEditorBody);
    }

    private void RepaintEditorBody()
    {
        Rectangle dirty = pendingBodyRepaint;
        pendingBodyRepaint = Rectangle.Empty;
        if (!IsHandleCreated || !Visible || dirty.IsEmpty) return;
        var bounds = new NativeRectangle { Left = dirty.Left, Top = dirty.Top, Right = dirty.Right, Bottom = dirty.Bottom };
        // Resize operations can carry pixels forward from the old line layout. Erase once all
        // body bounds have settled, including the exposed parent, preview and native editor.
        const uint invalidate = 0x0001, erase = 0x0004, allChildren = 0x0080, frame = 0x0400;
        RedrawWindow(Handle, ref bounds, IntPtr.Zero, invalidate | erase | allChildren | frame);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (right == null || EditorHost == null) return;
        int width = ClientSize.Width, height = ClientSize.Height;
        int topHeight = Math.Min(height, Px(44));
        int ruleHeight = Math.Min(topHeight, Px(1));
        int commandHeight = topHeight - ruleHeight;
        int fileWidth = Math.Min(width, Px(108));
        int navigationWidth = navigationCommandHost == null ? 0 : Math.Min(width - fileWidth, Px(54));
        int commandLeft = fileWidth + navigationWidth;
        int viewWidth = Math.Min(width - commandLeft, Px(144));
        FileCommandsHost.SetBounds(0, 0, fileWidth, commandHeight);
        if (navigationCommandHost != null)
        {
            int verticalPadding = Math.Min(commandHeight / 2, Px(5));
            navigationCommandHost.Padding = new Padding(0, verticalPadding, 0, verticalPadding);
            navigationCommandHost.SetBounds(fileWidth, 0, navigationWidth, commandHeight);
        }
        ViewCommandsHost.SetBounds(width - viewWidth, 0, viewWidth, commandHeight);
        top.SetBounds(commandLeft, 0, width - commandLeft - viewWidth, commandHeight);
        toolbarRule.SetBounds(0, commandHeight, width, ruleHeight);

        tabStrip?.SetBounds(0, topHeight, width, tabStrip.Height);
        int bodyTop = Math.Min(height, topHeight + (tabStrip?.Height ?? 0));
        int bodyHeight = height - bodyTop;
        bool navigationVisible = navigationPane?.Visible == true;
        int dividerWidth = navigationVisible ? DividerWidth : 0;
        int paneWidth = navigationVisible ? ClampNavigationWidth(navigationFraction is double fraction
            ? (int)Math.Round((width - dividerWidth) * fraction)
            : Math.Min(Px(224), (width - dividerWidth) / 3)) : 0;
        int documentStart = paneWidth + dividerWidth;
        int documentWidth = width - documentStart;
        int leftWidth = Math.Min(documentWidth / 3, ParagraphRailWidth + (sourceLinesVisible ? Px(40) : 0));
        bool compact = documentWidth < Px(315);
        int rightWidth = Math.Min(documentWidth / 8, Px(compact ? 16 : 32));
        int inset = Math.Min(documentWidth / 8, Px(compact ? 6 : 14));
        int editorLeft = documentStart + leftWidth + inset;
        int editorWidth = Math.Max(0, width - editorLeft - inset);
        navigationPane?.SetBounds(0, bodyTop, paneWidth, bodyHeight);
        if (navigationDivider != null)
        {
            navigationDivider.SetBounds(paneWidth, bodyTop, dividerWidth, bodyHeight);
            navigationDivider.Visible = navigationVisible;
        }
        left.SetBounds(editorLeft - leftWidth, bodyTop, leftWidth, bodyHeight);
        ArrangeEditorBody(new Rectangle(editorLeft, bodyTop, editorWidth, bodyHeight), rightWidth);
        if (Visible && FindForm()?.WindowState != FormWindowState.Minimized)
        {
            ClampTopOffset();
            ClampRightOffset();
        }
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        documentScrollbar.Width = Math.Max(1, Px(15));
        PerformLayout();
    }

    private TopStrip MeasureTop()
    {
        int step = Px(32);
        int first = Px(46);
        int rightPadding = Px(8);
        int available = Math.Max(0, top.Width - first - rightPadding);
        if (paragraphs.Length <= available / step)
            return new TopStrip(first, available / step, step, -1, -1);

        int arrow = Px(22);
        int count = Math.Max(0, (available - 2 * arrow) / step);
        return new TopStrip(first + arrow, count, step, first, top.Width - rightPadding - arrow);
    }

    private void ClampTopOffset()
    {
        int count = MeasureTop().Count;
        firstTopItem = Math.Clamp(firstTopItem, 0, Math.Max(0, paragraphs.Length - count));
    }

    private void RevealActiveItem()
    {
        ClampTopOffset();
        int count = MeasureTop().Count;
        if (!active.HasValue || count == 0) return;
        int index = Array.FindIndex(paragraphs, item => item.Id == active.Value);
        if (index < 0) return;
        if (index < firstTopItem) firstTopItem = index;
        else if (index >= firstTopItem + count) firstTopItem = index - count + 1;
        top.Invalidate();
    }

    private void ScrollTop(int direction)
    {
        firstTopItem += direction * Math.Max(1, MeasureTop().Count / 2);
        ClampTopOffset();
        top.RefreshTargets();
    }

    private Rectangle TopCopyBounds() => new Rectangle(Px(5), Px(7), Px(30), Px(28));

    private Rectangle LeftCopyBounds(int y) => new Rectangle(ParagraphMenuWidth, y + Px(2),
        ParagraphActionsWidth - ParagraphMenuWidth, Px(22));

    private Rectangle ParagraphMenuBounds(int y) => new Rectangle(0, y + Px(2), ParagraphMenuWidth, Px(22));

    private int RightTrackTop => Math.Max(Px(12), EditorHost.Padding.Top);
    private int RightStep => Px(14);
    private int RightCapacity => Math.Max(0, (right.Height - RightTrackTop - Px(8)) / RightStep);

    private void ClampRightOffset() =>
        firstRightItem = Math.Clamp(firstRightItem, 0, Math.Max(0, paragraphs.Length - RightCapacity));

    private void FollowRightParagraph(long? viewedId, bool activeChanged, bool bodyScrolled)
    {
        int caret = active is long id ? Array.FindIndex(paragraphs, item => item.Id == id) : -1;
        int viewed = viewedId is long previous ? Array.FindIndex(paragraphs, item => item.Id == previous) : -1;
        int next = viewed;
        if (activeChanged && caret >= 0) next = caret;
        else if (viewed < 0 || (bodyScrolled && !paragraphs[viewed].EditorY.HasValue))
        {
            int firstVisible = Array.FindIndex(paragraphs, item => item.EditorY.HasValue);
            if (firstVisible >= 0) next = caret >= 0 && paragraphs[caret].EditorY.HasValue ? caret : firstVisible;
            else if (next < 0) next = caret;
        }
        if (next != rightAnchor || viewed < 0) RevealRightParagraph(next);
        ClampRightOffset();
    }

    private void RevealRightParagraph(int index)
    {
        rightAnchor = index;
        int capacity = RightCapacity;
        if (index >= 0 && capacity > 0 && (index < firstRightItem || index >= firstRightItem + capacity))
            firstRightItem = index - capacity / 2;
        ClampRightOffset();
    }

    internal bool ScrollRightWheelAt(Point screen, int delta) =>
        right.Visible && right.ClientRectangle.Contains(right.PointToClient(screen)) && ScrollRightWheel(delta);

    internal void ClearRightHover()
    {
        if (!right.IsDisposed) right.ClearHover();
    }

    private bool ScrollRightWheel(int delta)
    {
        int capacity = RightCapacity;
        if (delta == 0 || capacity == 0 || paragraphs.Length <= capacity) return false;
        rightWheelDelta += delta;
        int steps = rightWheelDelta / SystemInformation.MouseWheelScrollDelta;
        rightWheelDelta %= SystemInformation.MouseWheelScrollDelta;
        if (steps != 0)
        {
            firstRightItem -= steps * Math.Min(3, capacity);
            ClampRightOffset();
            right.RefreshTargets();
        }
        return true;
    }

    internal void VerifyRightOverview(Action<bool, string> require)
    {
        TrialParagraphVisual[] previous = paragraphs;
        int offset = firstRightItem, anchor = rightAnchor, wheel = rightWheelDelta;
        int topOffset = firstTopItem;
        long? previousActive = active;
        try
        {
            paragraphs = Enumerable.Range(1, 2500).Select(id => new TrialParagraphVisual(id, "段落", null)).ToArray();
            int count = RightCapacity;
            require(count >= 3 && count < paragraphs.Length, "长文导航没有独立的可滚动区域");
            firstRightItem = rightWheelDelta = 0;
            int notch = SystemInformation.MouseWheelScrollDelta;
            require(ScrollRightWheel(-notch / 2) && firstRightItem == 0 &&
                ScrollRightWheel(-notch / 2) && firstRightItem == 3, "导航未响应高精度滚轮");
            for (int i = 0; i < count; i++)
            {
                var point = new Point(right.Width / 2, RightTrackTop + i * RightStep + RightStep / 2);
                Target target = FindTarget(RailKind.Right, point);
                require(target == new Target(ActionKind.Navigate, i + 4), "导航标记未逐段命中");
            }
            RevealRightParagraph(paragraphs.Length - 1);
            require(firstRightItem + count == paragraphs.Length, "导航无法定位文末");

            int caret = paragraphs.Length * 2 / 3;
            active = paragraphs[caret].Id;
            paragraphs[caret] = paragraphs[caret] with { EditorY = RightTrackTop };
            RevealRightParagraph(caret);
            ScrollRightWheel(-notch);
            int browsingOffset = firstRightItem;
            firstTopItem = 0;
            PerformLayout();
            require(firstTopItem == 0 && firstRightItem == browsingOffset, "重排窗口时导航跳回了光标");

            TrialParagraphVisual[] transient = paragraphs.ToArray();
            transient[caret] = transient[caret] with { EditorY = null, ReviewReady = true };
            transient[24] = transient[24] with { EditorY = 0 };
            UpdateParagraphs(transient, active, selected);
            require(rightAnchor == caret && firstRightItem == browsingOffset, "光标未动却被临时正文坐标重置了导航");
            UpdateParagraphs(transient, active, selected, bodyScrolled: true);
            require(rightAnchor == 24, "正文实际滚动后，导航没有跟随可见段落");
            UpdateParagraphs(transient, transient[caret - 1].Id, selected);
            require(rightAnchor == caret - 1, "光标换段后，导航没有跟随新段落");

            firstRightItem = 0;
            paragraphs[0] = paragraphs[0] with { EditorY = RightTrackTop };
            active = paragraphs[0].Id;
            Rectangle menuBounds = ParagraphMenuBounds(RightTrackTop);
            Rectangle copyBounds = LeftCopyBounds(RightTrackTop);
            var menuPoint = new Point(menuBounds.Left + menuBounds.Width / 2, menuBounds.Top + menuBounds.Height / 2);
            var copyPoint = new Point(copyBounds.Left + copyBounds.Width / 2, menuPoint.Y);
            require(menuPoint.X < copyPoint.X && FindTarget(RailKind.Left, menuPoint) == new Target(ActionKind.ParagraphMenu, active.Value) &&
                FindTarget(RailKind.Left, copyPoint) == new Target(ActionKind.Copy, active.Value),
                "左侧段落工具未按菜单在左、复制在右排列");
            require(FindTarget(RailKind.Right, new Point(right.Width / 2, RightTrackTop + RightStep / 2)) ==
                new Target(ActionKind.Navigate, active.Value), "段落复制改动影响了右侧预览导航");
        }
        finally
        {
            paragraphs = previous;
            firstRightItem = offset;
            firstTopItem = topOffset;
            rightAnchor = anchor;
            rightWheelDelta = wheel;
            active = previousActive;
            top.RefreshTargets();
            left.RefreshTargets();
            right.RefreshTargets();
        }
    }

    private Target FindTarget(RailKind kind, Point point)
    {
        if (kind == RailKind.Top)
        {
            if (paragraphs.Length > 0 && TopCopyBounds().Contains(point)) return new Target(ActionKind.CopySelection);
            TopStrip strip = MeasureTop();
            if (point.Y < Px(6) || point.Y >= Px(37)) return default;
            if (strip.LeftArrow >= 0 && point.X >= strip.LeftArrow && point.X < strip.Start && firstTopItem > 0)
                return new Target(ActionKind.ScrollBack);
            if (strip.RightArrow >= 0 && point.X >= strip.RightArrow && point.X < strip.RightArrow + Px(22) && firstTopItem + strip.Count < paragraphs.Length)
                return new Target(ActionKind.ScrollForward);
            int offset = point.X - strip.Start;
            if (offset >= 0 && offset < strip.Count * strip.Step && firstTopItem + offset / strip.Step < paragraphs.Length)
                return new Target(ActionKind.Toggle, paragraphs[firstTopItem + offset / strip.Step].Id);
        }
        else if (kind == RailKind.Left)
        {
            foreach (TrialParagraphVisual paragraph in paragraphs)
            {
                if (paragraph.EditorY is not int y || y < -Px(12)) continue;
                if (LeftCopyBounds(y).Contains(point)) return new Target(ActionKind.Copy, paragraph.Id);
                if (paragraph.Id == active && ParagraphMenuBounds(y).Contains(point))
                    return new Target(ActionKind.ParagraphMenu, paragraph.Id);
            }
        }
        else if (right.ClientRectangle.Contains(point))
        {
            int offset = point.Y - RightTrackTop;
            if (offset >= 0)
            {
                int row = offset / RightStep;
                int index = firstRightItem + row;
                if (row < RightCapacity && index < paragraphs.Length) return new Target(ActionKind.Navigate, paragraphs[index].Id);
            }
        }
        return default;
    }

    private void Activate(Target target, Keys modifiers)
    {
        switch (target.Action)
        {
            case ActionKind.Toggle:
                SelectParagraphs?.Invoke(target.Id, (modifiers & Keys.Shift) != 0, (modifiers & Keys.Control) != 0);
                break;
            case ActionKind.Copy: CopyParagraph?.Invoke(target.Id); break;
            case ActionKind.ParagraphMenu: OpenParagraphMenu(target.Id); break;
            case ActionKind.Navigate:
                int index = Array.FindIndex(paragraphs, item => item.Id == target.Id);
                RevealRightParagraph(index);
                right.Invalidate();
                NavigateParagraph?.Invoke(target.Id);
                break;
            case ActionKind.CopySelection: if (selected.Count > 0) CopySelectedParagraphs?.Invoke(); break;
            case ActionKind.ScrollBack: ScrollTop(-1); break;
            case ActionKind.ScrollForward: ScrollTop(1); break;
        }
    }

    private void OpenParagraphMenu(long id)
    {
        int index = Array.FindIndex(paragraphs, paragraph => paragraph.Id == id);
        if (index < 0 || paragraphs[index].EditorY is not int y) return;
        Rectangle handle = LeftCopyBounds(y);
        var anchor = new Point(handle.Right + Px(3), Math.Max(0, handle.Top));
        ShowParagraphMenu?.Invoke(id, left.PointToScreen(anchor));
    }

    private string ParagraphPreview(Target target)
    {
        int index = Array.FindIndex(paragraphs, paragraph => paragraph.Id == target.Id);
        if (index < 0) return null;
        TrialParagraphVisual item = paragraphs[index];
        string title = $"第 {index + 1} 段";
        if (target.Action == ActionKind.Toggle && selected.Contains(item.Id)) title += " · 已选";
        if (target.Action == ActionKind.Navigate && item.ReviewReady) title += " · 云端结果";
        return string.IsNullOrEmpty(item.Preview) ? title : title + Environment.NewLine + item.Preview;
    }

    private void PaintRail(Graphics graphics, Rail rail)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        switch (rail.Kind)
        {
            case RailKind.Top: PaintTop(graphics, rail); break;
            case RailKind.Left: PaintLeft(graphics, rail); break;
            case RailKind.Right: PaintRight(graphics, rail); break;
        }
    }

    private void PaintTop(Graphics graphics, Rail rail)
    {
        if (paragraphs.Length == 0) return;
        using var rule = new Pen(Border, Px(1));
        graphics.DrawLine(rule, Px(40), Px(13), Px(40), Px(29));
        Rectangle copy = TopCopyBounds();
        bool copiedSelection = copied.Action == ActionKind.CopySelection;
        if (copiedSelection || selected.Count > 0 || rail.Hover.Action == ActionKind.CopySelection)
            DrawRounded(graphics, copy, copiedSelection ? CopiedPaper : AccentWash, Color.Transparent, Px(7));
        if (copiedSelection) DrawCenteredCheck(graphics, copy, CopiedInk);
        else DrawCopy(graphics, copy, selected.Count > 0 ? Accent : QuietIcon, selectionMark: true);

        TopStrip strip = MeasureTop();
        if (strip.LeftArrow >= 0)
        {
            if (firstTopItem > 0) DrawArrow(graphics, strip.LeftArrow, false, rail.Hover.Action == ActionKind.ScrollBack);
            if (firstTopItem + strip.Count < paragraphs.Length) DrawArrow(graphics, strip.RightArrow, true, rail.Hover.Action == ActionKind.ScrollForward);
        }

        for (int offset = 0; offset < strip.Count && firstTopItem + offset < paragraphs.Length; offset++)
        {
            int index = firstTopItem + offset;
            TrialParagraphVisual item = paragraphs[index];
            var bounds = new Rectangle(strip.Start + offset * strip.Step + Px(3), Px(8), Px(26), Px(26));
            bool hovered = rail.Hover == new Target(ActionKind.Toggle, item.Id);
            bool current = item.Id == active;
            bool checkedItem = selected.Contains(item.Id);
            Color background = checkedItem ? DraftPalette.Current.LocalSignal : hovered ? AccentWash : Color.Transparent;
            Color border = current ? Accent : checkedItem ? Color.Transparent : Border;
            DrawRounded(graphics, bounds, background, border, Px(7), current ? Px(1) + 0.45f : Px(1));
            if (checkedItem) DrawCenteredCheck(graphics, bounds, DraftPalette.Current.OnLocalSignal);
            else TextRenderer.DrawText(graphics, (index + 1).ToString(), rail.Font, bounds, current ? Accent : QuietInk,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
    }

    private void PaintLeft(Graphics graphics, Rail rail)
    {
        foreach (TrialParagraphVisual item in paragraphs)
        {
            if (item.EditorY is not int y || y < -Px(12) || y >= rail.Height) continue;
            var bounds = LeftCopyBounds(y);
            var target = new Target(ActionKind.Copy, item.Id);
            bool hovered = rail.Hover == target;
            if (copied == target)
            {
                DrawRounded(graphics, bounds, CopiedPaper, Color.Transparent, Px(6));
                DrawCenteredCheck(graphics, bounds, CopiedInk);
            }
            else
            {
                if (hovered) DrawRounded(graphics, bounds, AccentWash, Color.Transparent, Px(6));
                DrawCopy(graphics, bounds, hovered || item.Id == active ? Accent : QuietIcon);
            }
            if (item.Id == active) DrawParagraphMenuHandle(graphics, ParagraphMenuBounds(y),
                rail.Hover == new Target(ActionKind.ParagraphMenu, item.Id));
        }

        if (!sourceLinesVisible) return;
        int numberWidth = rail.Width - ParagraphRailWidth - Px(6);
        if (numberWidth <= 0) return;
        int numberHeight = Px(26);
        using var numberInk = new SolidBrush(QuietInk);
        using var numberLayout = new StringFormat
        {
            Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap
        };
        foreach (var (line, y) in sourceLines)
        {
            if (y + numberHeight <= 0 || y >= rail.Height) continue;
            var bounds = new Rectangle(ParagraphRailWidth, y, numberWidth, numberHeight);
            graphics.DrawString(line.ToString(), rail.Font, numberInk, bounds, numberLayout);
        }
    }

    private void PaintRight(Graphics graphics, Rail rail)
    {
        int end = Math.Min(paragraphs.Length, firstRightItem + RightCapacity);
        if (end <= firstRightItem) return;
        using var normal = new Pen(Color.FromArgb(57, Ink), Px(1) + 0.55f);
        using var faded = new Pen(Color.FromArgb(32, Ink), normal.Width);
        var palette = DraftPalette.Current;
        using var highlighted = new Pen(DraftPalette.Blend(rail.BackColor, palette.Accent, 0.84), normal.Width);
        using var hover = new Pen(DraftPalette.Blend(rail.BackColor, palette.Accent, 0.49), normal.Width);
        using var reviewMark = new SolidBrush(DraftPalette.Blend(rail.BackColor, palette.CloudSignal, palette.IsDark ? 0.53 : 0.85));
        normal.StartCap = normal.EndCap = faded.StartCap = faded.EndCap =
            highlighted.StartCap = highlighted.EndCap = hover.StartCap = hover.EndCap = LineCap.Round;
        int hovered = rail.Hover.Action == ActionKind.Navigate
            ? Array.FindIndex(paragraphs, firstRightItem, end - firstRightItem, item => item.Id == rail.Hover.Id) : -1;
        float rightEdge = rail.Width - Px(7);
        float widthScale = Math.Clamp((rightEdge - Px(4)) / Px(26), 0f, 1f);
        float dotSize = Math.Max(2.5f, Px(3));
        for (int index = firstRightItem; index < end; index++)
        {
            bool edge = (firstRightItem > 0 && index == firstRightItem) || (end < paragraphs.Length && index == end - 1);
            int length = index == rightAnchor ? 26 : (rightAnchor < 0 ? 4 : Math.Abs(index - rightAnchor)) switch
            {
                1 => 21,
                2 => 16,
                3 => 12,
                _ => 8
            };
            float y = RightTrackTop + RightStep * (index - firstRightItem + 0.5f);
            var pen = index == rightAnchor ? highlighted : index == hovered ? hover : edge ? faded : normal;
            graphics.DrawLine(pen, rightEdge - Px(length) * widthScale, y, rightEdge, y);
            if (paragraphs[index].ReviewReady)
                graphics.FillEllipse(reviewMark, rightEdge + Px(2), y - dotSize / 2f, dotSize, dotSize);
        }
    }

    private void DrawCopy(Graphics graphics, Rectangle box, Color color, bool selectionMark = false)
    {
        float stroke = Px(1) + 0.2f;
        using var pen = new Pen(color, stroke) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        int x = box.X + box.Width / 2 - Px(7), y = box.Y + box.Height / 2 - Px(7);
        graphics.DrawLines(pen, new[] { new Point(x + Px(2), y + Px(10)), new Point(x, y + Px(10)),
            new Point(x, y), new Point(x + Px(10), y), new Point(x + Px(10), y + Px(2)) });
        var front = new Rectangle(x + Px(4), y + Px(4), Px(10), Px(10));
        DrawRounded(graphics, front, Color.Transparent, color, Px(2), stroke);
        if (selectionMark)
            graphics.DrawLines(pen, new[]
            {
                new PointF(front.X + front.Width * 0.24f, front.Y + front.Height * 0.52f),
                new PointF(front.X + front.Width * 0.44f, front.Y + front.Height * 0.72f),
                new PointF(front.X + front.Width * 0.77f, front.Y + front.Height * 0.34f)
            });
    }

    private void DrawParagraphMenuHandle(Graphics graphics, Rectangle box, bool hovered)
    {
        if (hovered) DrawRounded(graphics, box, AccentWash, Color.Transparent, Px(6));
        using var pen = new Pen(hovered ? Accent : QuietIcon, Px(1) + 0.2f)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        int x = box.X + box.Width / 2, y = box.Y + box.Height / 2;
        graphics.DrawLines(pen, new[] { new Point(x - Px(4), y - Px(2)),
            new Point(x, y + Px(2)), new Point(x + Px(4), y - Px(2)) });
    }

    private void DrawArrow(Graphics graphics, int x, bool next, bool hovered)
    {
        if (hovered) DrawRounded(graphics, new Rectangle(x, Px(9), Px(22), Px(24)), AccentWash, Color.Transparent, Px(6));
        using var pen = new Pen(hovered ? Accent : QuietInk, Px(1) + 0.35f)
            { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        int center = x + Px(11), point = center + Px(next ? 2 : -2), sides = center + Px(next ? -2 : 2);
        graphics.DrawLines(pen, new[] { new Point(sides, Px(17)), new Point(point, Px(21)), new Point(sides, Px(25)) });
    }

    private void DrawCheck(Graphics graphics, Rectangle bounds, Color color)
    {
        using var pen = new Pen(color, Px(2)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        int x = bounds.X, y = bounds.Y;
        graphics.DrawLines(pen, new[] { new Point(x + Px(4), y + Px(9)), new Point(x + Px(7), y + Px(12)), new Point(x + Px(13), y + Px(5)) });
    }

    private void DrawCenteredCheck(Graphics graphics, Rectangle bounds, Color color) => DrawCheck(graphics,
        new Rectangle(bounds.X + (bounds.Width - Px(16)) / 2, bounds.Y + (bounds.Height - Px(16)) / 2, Px(16), Px(16)), color);

    private static void DrawRounded(Graphics graphics, Rectangle rectangle, Color fill, Color stroke, int radius, float width = 1)
    {
        if (rectangle.Width < 1 || rectangle.Height < 1) return;
        int diameter = Math.Min(radius * 2, Math.Min(rectangle.Width, rectangle.Height));
        using var path = new GraphicsPath();
        path.AddArc(rectangle.Left, rectangle.Top, diameter, diameter, 180, 90);
        path.AddArc(rectangle.Right - diameter, rectangle.Top, diameter, diameter, 270, 90);
        path.AddArc(rectangle.Right - diameter, rectangle.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rectangle.Left, rectangle.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        if (fill.A > 0)
        {
            using var brush = new SolidBrush(fill);
            graphics.FillPath(brush, path);
        }
        if (stroke.A > 0)
        {
            using var pen = new Pen(stroke, width);
            graphics.DrawPath(pen, path);
        }
    }

    private sealed class NavigationDivider : Control
    {
        private readonly TrialParagraphChrome owner;
        private bool hovered;
        private bool dragging;
        private int grabOffset;
        private double? fractionAtDragStart;

        public NavigationDivider(TrialParagraphChrome owner)
        {
            this.owner = owner;
            Cursor = Cursors.VSplit;
            AccessibleName = "调整目录宽度";
            AccessibleRole = AccessibleRole.Grip;
            TabStop = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Toolbar);
            bool active = Capture || hovered || Focused;
            int width = Math.Max(1, owner.Px(active ? 2 : 1));
            using var ink = new SolidBrush(active ? Accent : Rule);
            e.Graphics.FillRectangle(ink, (Width - width) / 2, 0, width, Height);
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

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            grabOffset = e.X;
            fractionAtDragStart = owner.NavigationFraction;
            dragging = true;
            Capture = true;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging && Capture) owner.ResizeNavigation(Left + e.X - grabOffset);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) Capture = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture || !dragging) return;
            dragging = false;
            if (fractionAtDragStart != owner.NavigationFraction) owner.NavigationFractionChanged?.Invoke();
            fractionAtDragStart = owner.NavigationFraction;
            Invalidate();
        }

        protected override bool IsInputKey(Keys keyData) =>
            (keyData & Keys.KeyCode) is Keys.Left or Keys.Right || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode is not (Keys.Left or Keys.Right) || e.Modifiers != Keys.None) return;
            double? before = owner.NavigationFraction;
            owner.ResizeNavigation(Left + owner.Px(e.KeyCode == Keys.Left ? -16 : 16));
            if (before != owner.NavigationFraction) owner.NavigationFractionChanged?.Invoke();
            e.Handled = true;
        }
    }

    private sealed class Rail : Control
    {
        private readonly TrialParagraphChrome owner;
        private readonly ToolTip tooltip = new ToolTip { ShowAlways = true, OwnerDraw = true };
        private readonly Timer hoverDelay = new Timer { Interval = 250 };
        private Point lastMouse;
        private Keys clickModifiers;
        public RailKind Kind { get; }
        public Target Hover { get; private set; }

        public Rail(TrialParagraphChrome owner, RailKind kind, string name)
        {
            this.owner = owner;
            Kind = kind;
            BackColor = Paper;
            AccessibleName = name;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            hoverDelay.Tick += (_, _) => ShowHint();
            tooltip.Popup += (_, e) => e.ToolTipSize = new Size(owner.Px(246), owner.Px(72));
            tooltip.Draw += (_, e) => DrawHint(e);
        }

        public void RefreshTargets()
        {
            if (Hover.Action != ActionKind.None) SetHover(owner.FindTarget(Kind, lastMouse));
            Invalidate();
        }

        internal void ClearHover() => SetHover(default);

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            owner.PaintRail(e.Graphics, this);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            lastMouse = e.Location;
            SetHover(owner.FindTarget(Kind, lastMouse));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) clickModifiers = ModifierKeys;
            base.OnMouseDown(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetHover(default);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (Kind == RailKind.Top && e.Delta != 0) owner.ScrollTop(e.Delta > 0 ? -1 : 1);
            else if (Kind == RailKind.Right && owner.ScrollRightWheel(e.Delta))
            {
                if (e is HandledMouseEventArgs handled) handled.Handled = true;
            }
            else base.OnMouseWheel(e);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
            Target target = owner.FindTarget(Kind, e.Location);
            hoverDelay.Stop();
            tooltip.Hide(this);
            if (e.Button == MouseButtons.Left) owner.Activate(target, clickModifiers);
            else if (target.Action is ActionKind.Copy or ActionKind.ParagraphMenu) owner.OpenParagraphMenu(target.Id);
        }

        private void SetHover(Target target)
        {
            if (Hover == target) return;
            Hover = target;
            hoverDelay.Stop();
            tooltip.Hide(this);
            Cursor = target.Action == ActionKind.None || (target.Action == ActionKind.CopySelection && owner.selected.Count == 0)
                ? Cursors.Default : Cursors.Hand;
            if (target.Action is ActionKind.Navigate or ActionKind.Toggle) hoverDelay.Start();
            Invalidate();
        }

        private void ShowHint()
        {
            hoverDelay.Stop();
            if (Kind == RailKind.Right && (!Visible || Form.ActiveForm != owner.FindForm())) return;
            string hint = owner.ParagraphPreview(Hover);
            if (string.IsNullOrEmpty(hint) || !ClientRectangle.Contains(PointToClient(MousePosition))) return;
            int x = Kind == RailKind.Right ? -owner.Px(252) : lastMouse.X + owner.Px(8);
            tooltip.Show(hint, this, new Point(x, lastMouse.Y + owner.Px(16)), 4200);
        }

        private void DrawHint(DrawToolTipEventArgs e)
        {
            e.Graphics.Clear(Paper);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            DrawRounded(e.Graphics, Rectangle.Inflate(e.Bounds, -1, -1), DraftPalette.Current.PopupPaper, Border, owner.Px(8));
            int split = e.ToolTipText.IndexOf('\n');
            string title = split < 0 ? e.ToolTipText : e.ToolTipText[..split].TrimEnd('\r');
            string body = split < 0 ? "" : e.ToolTipText[(split + 1)..];
            var titleArea = new RectangleF(owner.Px(11), owner.Px(6), e.Bounds.Width - owner.Px(22), owner.Px(20));
            using var titleInk = new SolidBrush(Accent);
            using var titleFormat = new StringFormat { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
            e.Graphics.DrawString(title, Font, titleInk, titleArea, titleFormat);
            var bodyArea = new RectangleF(titleArea.X, owner.Px(28), titleArea.Width,
                Math.Min(owner.Px(39), (float)Math.Ceiling(Font.GetHeight(e.Graphics) * 2)));
            using var bodyInk = new SolidBrush(Ink);
            using var bodyFormat = new StringFormat { FormatFlags = StringFormatFlags.LineLimit, Trimming = StringTrimming.EllipsisCharacter };
            e.Graphics.DrawString(body, Font, bodyInk, bodyArea, bodyFormat);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                hoverDelay.Dispose();
                tooltip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
