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
    private enum ActionKind
    {
        None, Toggle, Copy, ParagraphMenu, Navigate, CopySelection, ScrollBack, ScrollForward, ScrollToFirst, ScrollToLast
    }
    private readonly record struct Target(ActionKind Action, long Id = 0);
    private readonly record struct TopStrip(int Start, int Count, int Step, int LeftArrow, int RightArrow,
        bool ShowEnds, int LastStart);

    private readonly Rail top;
    private readonly Rail left;
    private readonly Rail right;
    private readonly ParagraphPeek paragraphPeek;
    private readonly Panel toolbarRule;
    private readonly DraftScrollBar documentScrollbar;
    private readonly Timer copyFlash = new Timer { Interval = 1250 };
    private TrialParagraphVisual[] paragraphs = Array.Empty<TrialParagraphVisual>();
    private int firstPosition;
    private List<int?> visiblePositions;
    private int PositionEnd => visiblePositions == null ? paragraphs.Length : firstPosition + visiblePositions.Count;
    private int? ParagraphY(int index) => visiblePositions == null ? paragraphs[index].EditorY :
        index >= firstPosition && index < PositionEnd ? visiblePositions[index - firstPosition] : null;
    private (int Line, int EditorY)[] sourceLines = Array.Empty<(int, int)>();
    private bool sourceLinesVisible;
    private HashSet<long> selected = new HashSet<long>();
    private long? active;
    private int firstTopItem;
    private int rightAnchor = -1;
    private int rightWheelDelta;
    private int preciseRightRow = -1;
    private int preciseRightIndex = -1;
    private bool[] rightReviewRows = Array.Empty<bool>();
    private bool rightReviewRowsDirty = true;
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
        paragraphPeek = new ParagraphPeek(this);
        Controls.Add(paragraphPeek);
        right.SizeChanged += (_, _) => ResetRightPrecision();
        copyFlash.Tick += (_, _) => ClearCopyFeedback();
    }

    internal void HostDocument(TrialDocumentEditor editor)
    {
        if (documentEditor != null) documentEditor.NativeTextClientWidthChanged -= PositionRightRail;
        if (documentEditor != editor)
        {
            ClearRightHover();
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

    internal static string BuildPreview(ReadOnlySpan<char> source, int limit = 38)
    {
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
        var snapshot = items.ToArray();
        int caret = activeId is long id ? Array.FindIndex(snapshot, item => item.Id == id) : -1;
        ApplyParagraphs(snapshot, 0, null, activeId, caret, selectedIds, bodyScrolled);
    }

    // GetDraftChromeMetadata publishes a new immutable snapshot whenever text or review ranges change.
    // Keep the viewport separate so a scroll only needs coordinates for the paragraphs on screen.
    internal void UpdateViewport(TrialParagraphVisual[] metadata, int first, List<int?> positions,
        int caret, IReadOnlySet<long> selectedIds, bool bodyScrolled)
    {
        long? activeId = caret >= 0 ? metadata[caret].Id : null;
        ApplyParagraphs(metadata, first, positions, activeId, caret, selectedIds, bodyScrolled);
    }

    private void ApplyParagraphs(TrialParagraphVisual[] metadata, int first, List<int?> positions,
        long? activeId, int caret, IReadOnlySet<long> selectedIds, bool bodyScrolled)
    {
        bool activeChanged = active != activeId;
        bool selectionChanged = !selected.SetEquals(selectedIds);
        bool metadataChanged = !ReferenceEquals(paragraphs, metadata);
        bool positionsChanged = metadataChanged || firstPosition != first || visiblePositions == null ||
            positions == null || !visiblePositions.SequenceEqual(positions);
        if (!activeChanged && !selectionChanged && !positionsChanged && !bodyScrolled &&
            (rightAnchor >= 0 || metadata.Length == 0)) return;

        int previousRow = RightRowForIndex(rightAnchor);
        int viewed = rightAnchor;
        firstPosition = first;
        visiblePositions = positions;
        if (metadataChanged)
        {
            if (viewed >= 0 && viewed < paragraphs.Length)
            {
                long previousId = paragraphs[viewed].Id;
                viewed = Array.FindIndex(metadata, item => item.Id == previousId);
            }
            else viewed = -1;
            bool countChanged = paragraphs.Length != metadata.Length;
            paragraphs = metadata;
            rightReviewRowsDirty = true;
            if (countChanged)
            {
                ResetRightPrecision();
                ArrangeTopCommands(ClientSize.Width, top.Height);
            }
        }
        if (selectionChanged) selected = new HashSet<long>(selectedIds);
        active = activeId;
        if (activeChanged) RevealActiveItem(caret);
        else if (metadataChanged) ClampTopOffset();
        FollowRightParagraph(viewed, caret, activeChanged, bodyScrolled);

        if (metadataChanged || activeChanged || selectionChanged) top.RefreshTargets();
        if (positionsChanged || activeChanged) left.RefreshTargets();
        if (metadataChanged) right.RefreshTargets();
        else if (previousRow != RightRowForIndex(rightAnchor)) right.Invalidate();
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

    // A synchronous redraw of the full layout already covers these old and new bounds.
    internal void CancelPendingBodyRepaint() => pendingBodyRepaint = Rectangle.Empty;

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
        ArrangeTopCommands(width, commandHeight);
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
            right.RefreshTargets();
        }
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        documentScrollbar.Width = Math.Max(1, Px(15));
        PerformLayout();
    }

    private void ArrangeTopCommands(int width, int height)
    {
        int fileWidth = Math.Min(width, Px(108));
        int navigationWidth = navigationCommandHost == null ? 0 : Math.Min(width - fileWidth, Px(54));
        int commandLeft = fileWidth + navigationWidth;
        int remaining = width - commandLeft;
        int chips = Math.Min(3, paragraphs.Length);
        int railWidth = chips == 0 ? 0 : Px(46) + chips * Px(32) + Px(8);
        if (paragraphs.Length > chips) railWidth += 2 * Px(22);
        int viewWidth = remaining >= railWidth + Px(144) ? Px(144) : 0;

        FileCommandsHost.SetBounds(0, 0, fileWidth, height);
        if (navigationCommandHost != null)
        {
            int verticalPadding = Math.Min(height / 2, Px(5));
            navigationCommandHost.Padding = new Padding(0, verticalPadding, 0, verticalPadding);
            navigationCommandHost.SetBounds(fileWidth, 0, navigationWidth, height);
        }
        ViewCommandsHost.SetBounds(width - viewWidth, 0, viewWidth, height);
        ViewCommandsHost.Visible = viewWidth > 0;
        top.SetBounds(commandLeft, 0, remaining - viewWidth, height);
    }

    private TopStrip MeasureTop() => MeasureTop(firstTopItem);

    private TopStrip MeasureTop(int offset)
    {
        int step = Px(32), first = Px(46), rightPadding = Px(8), arrow = Px(22);
        int available = Math.Max(0, top.Width - first - rightPadding);
        int fullCount = available / step;
        if (paragraphs.Length <= fullCount || available < 2 * arrow + step)
            return new TopStrip(first, fullCount, step, -1, -1, false, Math.Max(0, paragraphs.Length - fullCount));

        // Only offer direct jumps when there are enough hidden items to make paging worthwhile.
        bool showEnds = available >= 4 * arrow + 2 * step &&
            paragraphs.Length > fullCount + Math.Max(1, fullCount / 2);
        int side = showEnds ? 2 * arrow : arrow;
        int lastStart = paragraphs.Length - (available - side) / step;
        int left = offset > 0 ? side : 0;
        int right = offset < lastStart ? side : 0;
        int count = (available - left - right) / step;
        return new TopStrip(first + left, count, step, left == 0 ? -1 : first + left - arrow,
            right == 0 ? -1 : top.Width - rightPadding - right, showEnds, lastStart);
    }

    private void ClampTopOffset() => firstTopItem = Math.Clamp(firstTopItem, 0, MeasureTop().LastStart);

    private void RevealActiveItem(int index)
    {
        ClampTopOffset();
        TopStrip strip = MeasureTop();
        if (!active.HasValue || strip.Count == 0) return;
        if (index < 0) return;
        if (index < firstTopItem) firstTopItem = index;
        else if (index >= firstTopItem + strip.Count)
        {
            int offset = Math.Min(strip.LastStart, index - strip.Count + 1);
            firstTopItem = Math.Clamp(index - MeasureTop(offset).Count + 1, offset, strip.LastStart);
        }
        top.Invalidate();
    }

    private void ScrollTop(int direction) =>
        SetTopOffset(firstTopItem + direction * Math.Max(1, MeasureTop().Count / 2));

    private void SetTopOffset(int offset)
    {
        firstTopItem = offset;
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
    private int RightItemCount => Math.Min(RightCapacity, paragraphs.Length);

    private int RightRowAt(Point point)
    {
        int offset = point.Y - RightTrackTop;
        if (offset < 0 || !right.ClientRectangle.Contains(point)) return -1;
        int row = offset / RightStep;
        return row < RightItemCount ? row : -1;
    }

    private int RightBucketStart(int row) => (int)((long)row * paragraphs.Length / RightItemCount);

    private int RightRowForIndex(int index) => index < 0 || RightItemCount == 0
        ? -1 : (int)(((long)(index + 1) * RightItemCount - 1) / paragraphs.Length);

    private int RightTargetIndex(int row)
    {
        if (row < 0 || row >= RightItemCount) return -1;
        if (row == preciseRightRow && preciseRightIndex >= 0) return preciseRightIndex;
        if (row == 0) return 0;
        if (row == RightItemCount - 1) return paragraphs.Length - 1;
        return (RightBucketStart(row) + RightBucketStart(row + 1) - 1) / 2;
    }

    private void FollowRightParagraph(int viewed, int caret, bool activeChanged, bool bodyScrolled)
    {
        int next = viewed;
        if (activeChanged && caret >= 0) next = caret;
        else if (viewed < 0 || (bodyScrolled && !ParagraphY(viewed).HasValue))
        {
            int firstVisible = firstPosition;
            while (firstVisible < PositionEnd && !ParagraphY(firstVisible).HasValue) firstVisible++;
            if (firstVisible < PositionEnd) next = caret >= 0 && ParagraphY(caret).HasValue ? caret : firstVisible;
            else if (next < 0) next = caret;
        }
        rightAnchor = next;
    }

    internal bool ScrollRightWheelAt(Point screen, int delta) => ScrollRightWheel(delta, right.PointToClient(screen));

    internal void ClearRightHover()
    {
        if (!right.IsDisposed) right.ClearHover();
        if (!top.IsDisposed) top.ClearHover();
        ResetRightPrecision();
    }

    private void ResetRightPrecision()
    {
        rightWheelDelta = 0;
        preciseRightRow = preciseRightIndex = -1;
    }

    private bool ScrollRightWheel(int delta, Point point)
    {
        int row = RightRowAt(point);
        if (delta == 0 || row < 0 || !right.Visible || paragraphs.Length < 2) return false;
        if (preciseRightRow != row)
        {
            preciseRightIndex = RightTargetIndex(row);
            preciseRightRow = row;
        }
        rightWheelDelta += delta;
        int steps = rightWheelDelta / SystemInformation.MouseWheelScrollDelta;
        rightWheelDelta %= SystemInformation.MouseWheelScrollDelta;
        if (steps != 0)
            preciseRightIndex = Math.Clamp(preciseRightIndex - steps, 0, paragraphs.Length - 1);
        right.UpdatePointer(point);
        return true;
    }

    internal void VerifyRightOverview(Action<bool, string> require)
    {
        TrialParagraphVisual[] previous = paragraphs;
        int previousFirst = firstPosition;
        var previousPositions = visiblePositions;
        int anchor = rightAnchor;
        int topOffset = firstTopItem;
        long? previousActive = active;
        try
        {
            firstPosition = 0;
            visiblePositions = null;
            paragraphs = Enumerable.Range(1, 2500).Select(id => new TrialParagraphVisual(id, "段落", null)).ToArray();
            int count = RightCapacity;
            require(count >= 3 && count < paragraphs.Length, "长文导航没有独立的可滚动区域");
            ResetRightPrecision();
            int notch = SystemInformation.MouseWheelScrollDelta;
            var first = new Point(right.Width / 2, RightTrackTop + RightStep / 2);
            require(ScrollRightWheel(-notch / 2, first) && RightTargetIndex(0) == 0 &&
                ScrollRightWheel(-notch / 2, first) && RightTargetIndex(0) == 1, "导航未逐段响应高精度滚轮");
            ResetRightPrecision();
            for (int i = 0; i < count; i++)
            {
                var point = new Point(right.Width / 2, RightTrackTop + i * RightStep + RightStep / 2);
                Target target = FindTarget(RailKind.Right, point);
                require(target.Action == ActionKind.Navigate && target.Id > RightBucketStart(i) &&
                    target.Id <= RightBucketStart(i + 1), "导航标记未命中文档对应区段");
            }
            require(RightTargetIndex(0) == 0 && RightTargetIndex(count - 1) == paragraphs.Length - 1,
                "导航没有覆盖全文首尾");

            int caret = paragraphs.Length * 2 / 3;
            active = paragraphs[caret].Id;
            paragraphs[caret] = paragraphs[caret] with { EditorY = RightTrackTop };
            rightAnchor = caret;
            firstTopItem = 0;
            PerformLayout();
            require(firstTopItem == 0 && rightAnchor == caret, "重排窗口时丢失了当前定位");

            TrialParagraphVisual[] transient = paragraphs.ToArray();
            transient[caret] = transient[caret] with { EditorY = null, ReviewReady = true };
            transient[24] = transient[24] with { EditorY = 0 };
            UpdateParagraphs(transient, active, selected);
            require(rightAnchor == caret, "光标未动却被临时正文坐标重置了导航");
            UpdateParagraphs(transient, active, selected, bodyScrolled: true);
            require(rightAnchor == 24, "正文实际滚动后，导航没有跟随可见段落");
            UpdateParagraphs(transient, transient[caret - 1].Id, selected);
            require(rightAnchor == caret - 1, "光标换段后，导航没有跟随新段落");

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

            int savedOffset = firstTopItem;
            UpdateViewport(transient, 24, new List<int?> { RightTrackTop }, 0, selected, true);
            require(rightAnchor == 24 && FindTarget(RailKind.Left, copyPoint) == new Target(ActionKind.Copy, transient[24].Id),
                "滚动后段落复制位置与导航标记不一致");
            UpdateViewport(transient, 25, new List<int?> { RightTrackTop }, 0, selected, true);
            require(firstTopItem == savedOffset && rightAnchor == 25 && !ParagraphY(24).HasValue &&
                FindTarget(RailKind.Left, copyPoint) == new Target(ActionKind.Copy, transient[25].Id),
                "同一文档连续滚动时残留了旧段落的操作位置");
        }
        finally
        {
            paragraphs = previous;
            firstPosition = previousFirst;
            visiblePositions = previousPositions;
            rightReviewRowsDirty = true;
            ArrangeTopCommands(ClientSize.Width, top.Height);
            firstTopItem = topOffset;
            rightAnchor = anchor;
            ClearRightHover();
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
            int arrow = Px(22);
            if (strip.LeftArrow >= 0 && firstTopItem > 0)
            {
                if (point.X >= strip.LeftArrow && point.X < strip.Start) return new Target(ActionKind.ScrollBack);
                if (strip.ShowEnds && point.X >= strip.LeftArrow - arrow && point.X < strip.LeftArrow)
                    return new Target(ActionKind.ScrollToFirst);
            }
            if (strip.RightArrow >= 0 && firstTopItem + strip.Count < paragraphs.Length)
            {
                int next = strip.RightArrow + arrow;
                if (point.X >= strip.RightArrow && point.X < next) return new Target(ActionKind.ScrollForward);
                if (strip.ShowEnds && point.X >= next && point.X < next + arrow)
                    return new Target(ActionKind.ScrollToLast);
            }
            int offset = point.X - strip.Start;
            if (offset >= 0 && offset < strip.Count * strip.Step && firstTopItem + offset / strip.Step < paragraphs.Length)
                return new Target(ActionKind.Toggle, paragraphs[firstTopItem + offset / strip.Step].Id);
        }
        else if (kind == RailKind.Left)
        {
            for (int index = firstPosition; index < PositionEnd; index++)
            {
                if (ParagraphY(index) is not int y || y < -Px(12)) continue;
                TrialParagraphVisual paragraph = paragraphs[index];
                if (LeftCopyBounds(y).Contains(point)) return new Target(ActionKind.Copy, paragraph.Id);
                if (paragraph.Id == active && ParagraphMenuBounds(y).Contains(point))
                    return new Target(ActionKind.ParagraphMenu, paragraph.Id);
            }
        }
        else
        {
            int index = RightTargetIndex(RightRowAt(point));
            if (index >= 0) return new Target(ActionKind.Navigate, paragraphs[index].Id);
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
                if (index < 0) break;
                rightAnchor = index;
                right.Invalidate();
                NavigateParagraph?.Invoke(target.Id);
                break;
            case ActionKind.CopySelection: if (selected.Count > 0) CopySelectedParagraphs?.Invoke(); break;
            case ActionKind.ScrollBack: ScrollTop(-1); break;
            case ActionKind.ScrollForward: ScrollTop(1); break;
            case ActionKind.ScrollToFirst: SetTopOffset(0); break;
            case ActionKind.ScrollToLast: SetTopOffset(paragraphs.Length); break;
        }
    }

    private void OpenParagraphMenu(long id)
    {
        int index = Array.FindIndex(paragraphs, firstPosition, PositionEnd - firstPosition, paragraph => paragraph.Id == id);
        if (index < 0 || ParagraphY(index) is not int y) return;
        Rectangle handle = LeftCopyBounds(y);
        var anchor = new Point(handle.Right + Px(3), Math.Max(0, handle.Top));
        ShowParagraphMenu?.Invoke(id, left.PointToScreen(anchor));
    }

    private void ShowParagraphPeek(Rail rail, Point point, Target target)
    {
        int row = rail.Kind == RailKind.Right ? RightRowAt(point) : -1;
        int index = row >= 0 ? RightTargetIndex(row) : Array.FindIndex(paragraphs, item => item.Id == target.Id);
        int gap = Px(8), inset = Px(6);
        Rectangle area = Rectangle.Inflate(EditorHost.Bounds, -inset, -inset);
        int width = Math.Min(Px(306), rail.Kind == RailKind.Right ? rail.Left - gap - area.Left : area.Width);
        if (index < 0 || !Visible || width < Px(125) || area.Height < Px(58))
        {
            HideParagraphPeek(rail);
            return;
        }

        TrialParagraphVisual item = paragraphs[index];
        string title = $"第 {index + 1} 段";
        if (target.Action == ActionKind.Toggle && selected.Contains(item.Id)) title += " · 已选";
        if (target.Action == ActionKind.Navigate && item.ReviewReady) title += " · 云端结果";
        int height = string.IsNullOrEmpty(item.Preview) ? Px(35) : Math.Min(Px(85), area.Height);
        int x = rail.Kind == RailKind.Right ? rail.Left - gap - width : rail.Left + point.X - Px(12);
        float rowCenter = rail.Top + RightTrackTop + RightStep * (row + 0.5f);
        int y = row >= 0 ? (int)Math.Round(rowCenter - height / 2f) : area.Top;
        var bounds = new Rectangle(Math.Clamp(x, area.Left, area.Right - width),
            Math.Clamp(y, area.Top, area.Bottom - height), width, height);
        paragraphPeek.SetPreview(rail, bounds, title, item.Preview);
    }

    private void HideParagraphPeek(Rail rail)
    {
        if (paragraphPeek != null && paragraphPeek.Source == rail) paragraphPeek.Hide();
    }

    private sealed class ParagraphPeek : Control
    {
        private readonly TrialParagraphChrome owner;
        private string title = "", preview = "";
        internal Rail Source { get; private set; }

        internal ParagraphPeek(TrialParagraphChrome owner)
        {
            this.owner = owner;
            Visible = false;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
        }

        internal void SetPreview(Rail source, Rectangle bounds, string title, string preview)
        {
            bool needsRegion = Size != bounds.Size || Region == null;
            bool needsPaint = this.title != title || this.preview != preview;
            Source = source;
            this.title = title;
            this.preview = preview;
            Bounds = bounds;
            if (needsRegion)
            {
                using var outline = DraftPopupOutline(ClientRectangle);
                var previous = Region;
                Region = new Region(outline);
                previous?.Dispose();
            }
            if (!Visible)
            {
                BringToFront();
                Show();
            }
            if (needsPaint) Invalidate();
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0084) // WM_NCHITTEST
            {
                message.Result = new IntPtr(-1); // HTTRANSPARENT
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            var palette = DraftPalette.Current;
            graphics.Clear(palette.PopupPaper);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var frame = DraftPopupOutline(new Rectangle(0, 0, Width - 1, Height - 1));
            using var edge = new Pen(palette.Border);
            graphics.DrawPath(edge, frame);
            int inset = owner.Px(12);
            int width = Math.Max(0, Width - 2 * inset);
            using var heading = new Font(Font, FontStyle.Bold);
            const TextFormatFlags shared = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            TextRenderer.DrawText(graphics, title, heading, new Rectangle(inset, owner.Px(8), width, owner.Px(19)),
                palette.Ink, shared | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(graphics, preview, Font,
                new Rectangle(inset, owner.Px(30), width, Math.Max(0, Height - owner.Px(40))),
                palette.SecondaryInk, shared | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
        }

        private GraphicsPath DraftPopupOutline(Rectangle bounds)
        {
            int diameter = Math.Max(1, Math.Min(owner.Px(20), Math.Min(bounds.Width, bounds.Height)));
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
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
        if (strip.LeftArrow >= 0 || strip.RightArrow >= 0)
        {
            int arrow = Px(22);
            if (firstTopItem > 0)
            {
                DrawArrow(graphics, strip.LeftArrow, false, rail.Hover.Action == ActionKind.ScrollBack);
                if (strip.ShowEnds)
                    DrawArrow(graphics, strip.LeftArrow - arrow, false, rail.Hover.Action == ActionKind.ScrollToFirst, endpoint: true);
            }
            if (firstTopItem + strip.Count < paragraphs.Length)
            {
                DrawArrow(graphics, strip.RightArrow, true, rail.Hover.Action == ActionKind.ScrollForward);
                if (strip.ShowEnds)
                    DrawArrow(graphics, strip.RightArrow + arrow, true, rail.Hover.Action == ActionKind.ScrollToLast, endpoint: true);
            }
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
        for (int index = firstPosition; index < PositionEnd; index++)
        {
            if (ParagraphY(index) is not int y || y < -Px(12) || y >= rail.Height) continue;
            TrialParagraphVisual item = paragraphs[index];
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
        int count = RightItemCount;
        if (count == 0) return;
        using var normal = new Pen(Color.FromArgb(57, Ink), Px(1) + 0.55f);
        var palette = DraftPalette.Current;
        using var highlighted = new Pen(DraftPalette.Blend(rail.BackColor, palette.Accent, 0.84), normal.Width);
        using var hover = new Pen(palette.Ink, normal.Width);
        using var reviewMark = new SolidBrush(DraftPalette.Blend(rail.BackColor, palette.CloudSignal, palette.IsDark ? 0.53 : 0.85));
        normal.StartCap = normal.EndCap = highlighted.StartCap = highlighted.EndCap =
            hover.StartCap = hover.EndCap = LineCap.Round;
        int activeRow = RightRowForIndex(rightAnchor);
        if (rightReviewRowsDirty || rightReviewRows.Length != count)
        {
            if (rightReviewRows.Length != count) rightReviewRows = new bool[count];
            else Array.Clear(rightReviewRows);
            for (int i = 0; i < paragraphs.Length; i++)
                if (paragraphs[i].ReviewReady) rightReviewRows[RightRowForIndex(i)] = true;
            rightReviewRowsDirty = false;
        }
        float rightEdge = rail.Width - Px(7);
        float widthScale = Math.Clamp((rightEdge - Px(4)) / Px(26), 0f, 1f);
        float dotSize = Math.Max(2.5f, Px(3));
        for (int row = 0; row < count; row++)
        {
            float length = Math.Max(row == activeRow ? Px(19) : Px(8), Px(8) + Px(18) * rail.RightFocusAt(row));
            float y = RightTrackTop + RightStep * (row + 0.5f);
            var pen = row == rail.FocusedRightRow ? hover : row == activeRow ? highlighted : normal;
            graphics.DrawLine(pen, rightEdge - length * widthScale, y, rightEdge, y);
            if (rightReviewRows[row])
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

    private void DrawArrow(Graphics graphics, int x, bool next, bool hovered, bool endpoint = false)
    {
        if (hovered) DrawRounded(graphics, new Rectangle(x, Px(9), Px(22), Px(24)), AccentWash, Color.Transparent, Px(6));
        using var pen = new Pen(hovered ? Accent : QuietInk, Px(1) + 0.35f)
            { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        int direction = next ? 1 : -1;
        int center = x + Px(11);
        int chevron = endpoint ? center - direction * Px(2) : center;
        int point = chevron + direction * Px(2), sides = chevron - direction * Px(2);
        graphics.DrawLines(pen, new[] { new Point(sides, Px(17)), new Point(point, Px(21)), new Point(sides, Px(25)) });
        if (endpoint)
        {
            int stop = center + direction * Px(4);
            graphics.DrawLine(pen, stop, Px(17), stop, Px(25));
        }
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
        private readonly Timer hoverDelay = new Timer { Interval = 175 };
        private readonly Timer motion = new Timer { Interval = 15 };
        private float[] rightFocus = Array.Empty<float>();
        private long lastFrame;
        private Point lastMouse;
        private Keys clickModifiers;
        public RailKind Kind { get; }
        public Target Hover { get; private set; }
        internal int FocusedRightRow { get; private set; } = -1;

        public Rail(TrialParagraphChrome owner, RailKind kind, string name)
        {
            this.owner = owner;
            Kind = kind;
            BackColor = Paper;
            AccessibleName = name;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            hoverDelay.Tick += (_, _) =>
            {
                hoverDelay.Stop();
                if (Hover.Action == ActionKind.Toggle) owner.ShowParagraphPeek(this, lastMouse, Hover);
            };
            motion.Tick += (_, _) => AnimateOverview();
        }

        public void RefreshTargets()
        {
            if (Hover.Action != ActionKind.None)
            {
                UpdatePointer(lastMouse);
                if (Kind == RailKind.Right && Hover.Action == ActionKind.Navigate)
                    owner.ShowParagraphPeek(this, lastMouse, Hover);
            }
            Invalidate();
        }

        internal void ClearHover()
        {
            if (Kind == RailKind.Right)
            {
                owner.ResetRightPrecision();
                SetRightFocus(-1);
            }
            SetHover(default);
        }

        internal void UpdatePointer(Point point)
        {
            lastMouse = point;
            if (Kind == RailKind.Right)
            {
                int row = owner.RightRowAt(point);
                if (owner.preciseRightRow != row) owner.ResetRightPrecision();
                SetRightFocus(row);
            }
            SetHover(owner.FindTarget(Kind, point));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            owner.PaintRail(e.Graphics, this);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            UpdatePointer(e.Location);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) clickModifiers = ModifierKeys;
            base.OnMouseDown(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            ClearHover();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (Kind == RailKind.Top && e.Delta != 0) owner.ScrollTop(e.Delta > 0 ? -1 : 1);
            else if (Kind == RailKind.Right && owner.ScrollRightWheel(e.Delta, e.Location))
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
            ClearHover();
            if (e.Button == MouseButtons.Left) owner.Activate(target, clickModifiers);
            else if (target.Action is ActionKind.Copy or ActionKind.ParagraphMenu) owner.OpenParagraphMenu(target.Id);
        }

        private void SetHover(Target target)
        {
            if (Hover == target) return;
            Hover = target;
            hoverDelay.Stop();
            Cursor = target.Action == ActionKind.None || (target.Action == ActionKind.CopySelection && owner.selected.Count == 0)
                ? Cursors.Default : Cursors.Hand;
            if (target.Action == ActionKind.Navigate) owner.ShowParagraphPeek(this, lastMouse, target);
            else
            {
                owner.HideParagraphPeek(this);
                if (target.Action == ActionKind.Toggle) hoverDelay.Start();
            }
            Invalidate();
        }

        internal float RightFocusAt(int row) => row < rightFocus.Length ? rightFocus[row] : 0;

        private void SetRightFocus(int row)
        {
            if (row == FocusedRightRow && rightFocus.Length == owner.RightItemCount) return;
            FocusedRightRow = row;
            if (rightFocus.Length != owner.RightItemCount) Array.Resize(ref rightFocus, owner.RightItemCount);
            if (!SystemInformation.IsMenuAnimationEnabled)
            {
                for (int i = 0; i < rightFocus.Length; i++) rightFocus[i] = FocusTarget(i);
                Invalidate();
                return;
            }
            if (row >= 0) rightFocus[row] = Math.Max(0.68f, rightFocus[row]);
            if (!motion.Enabled)
            {
                lastFrame = Environment.TickCount64;
                motion.Start();
            }
            Invalidate();
        }

        private float FocusTarget(int row)
        {
            if (FocusedRightRow < 0) return 0;
            return Math.Abs(row - FocusedRightRow) switch { 0 => 1f, 1 => 0.58f, 2 => 0.27f, 3 => 0.10f, _ => 0f };
        }

        private void AnimateOverview()
        {
            long now = Environment.TickCount64;
            double elapsed = Math.Clamp(now - lastFrame, 1L, 70L);
            lastFrame = now;
            float expand = (float)(1 - Math.Exp(-elapsed / 28));
            float shrink = (float)(1 - Math.Exp(-elapsed / 66));
            bool remaining = false;
            for (int i = 0; i < rightFocus.Length; i++)
            {
                float target = FocusTarget(i);
                float difference = target - rightFocus[i];
                if (Math.Abs(difference) < 0.015f) rightFocus[i] = target;
                else
                {
                    rightFocus[i] += difference * (difference > 0 ? expand : shrink);
                    remaining = true;
                }
            }
            if (!remaining) motion.Stop();
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                hoverDelay.Dispose();
                motion.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
