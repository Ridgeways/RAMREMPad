using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

[Flags]
public enum TrialReviewSources : byte { None = 0, Local = 1, Cloud = 2 }

public sealed record TrialParagraphVisual(long Id, string Preview, int? EditorY, TrialReviewSources ReviewSources = TrialReviewSources.None)
{
    internal (int Start, int End) SourceRange { get; init; }
}

public sealed partial class TrialParagraphChrome : UserControl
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
    private readonly record struct Target(ActionKind Action, long Id = 0, (int Start, int End) SourceRange = default)
    {
        internal static Target Chip(TrialParagraphVisual item) => new(ActionKind.Toggle, item.Id, item.SourceRange);
    }
    private readonly record struct TopStrip(int Start, int Count, int Step, int LeftArrow, int RightArrow,
        bool ShowEnds, int LastStart);

    private readonly Rail top;
    private readonly Rail left;
    private readonly Rail right;
    private readonly ParagraphPeek paragraphPeek;
    private readonly Panel toolbarRule;
    private readonly DraftScrollBar documentScrollbar;
    private long lastThumbPaint;
    internal float WritingScrollCueAmount => left.ShowScrollCue ? left.ScrollAmount : 0;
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
    private long? topJump;
    private int jumpCaret;
    private int firstTopItem;
    private int rightAnchor = -1;
    private int rightWheelDelta;
    private int preciseRightRow = -1;
    private int preciseRightIndex = -1;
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
    internal Control NavigationDividerControl => navigationDivider;
    public event Action<long> CopyParagraph;
    public event Action<long, Point> ShowParagraphMenu;
    internal Func<long, bool> TryQuickParagraphStyle { get; set; }
    public event Action<long, bool> SelectParagraphs;
    internal Func<long, Action> CaptureParagraphSelection { get; set; }
    internal event Action<long> UncheckOrClearParagraphs;
    internal event Action<int, int, bool> SweepParagraphs;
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
            Dock = DockStyle.Right, BackColor = Paper,
            Visible = false, AccessibleName = "正文滚动条"
        };
        documentScrollbar.ValueChanged += (_, _) =>
        {
            if (updatingDocumentScrollbar || documentEditor == null) return;
            documentEditor.ScrollWritingViewport(documentScrollbar.Value);
            if (!documentScrollbar.DraggingThumb) return;
            if (lastThumbPaint == 0) left.ClearHover();
            // WM_PAINT may collapse many thumb positions into a single jump.
            // Sample the actual displacement even when a paint is coalesced.
            long now = Stopwatch.GetTimestamp();
            left.SampleScroll(documentEditor.GetViewport().Y, now);
            if (Stopwatch.GetElapsedTime(lastThumbPaint, now).TotalMilliseconds >= 6)
            {
                lastThumbPaint = now;
                documentEditor.Update();
            }
        };
        documentScrollbar.MouseCaptureChanged += (_, _) =>
        {
            if (documentScrollbar.Capture || lastThumbPaint == 0) return;
            lastThumbPaint = 0;
            documentEditor?.FinishWritingDrag();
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
        DetachDocument();
        if (documentEditor != editor)
        {
            ClearRightHover();
            left.ClearHover();
            active = topJump = null;
            firstTopItem = 0;
            rightAnchor = -1;
        }
        documentEditor = editor;
        editor.NativeTextClientWidthChanged += PositionRightRail;
        documentEditor.TextChanged += CancelDragOnEdit;
        editor.WritingFramePresented += PresentWritingRails;
        editor.WritingMotionChanged += left.OnWritingMotionChanged;
        EditorHost.Controls.Add(editor);
        editor.BringToFront();
        PerformLayout();
    }

    private void DetachDocument()
    {
        if (documentEditor == null) return;
        CancelParagraphDrag();
        documentEditor.TextChanged -= CancelDragOnEdit;
        documentEditor.NativeTextClientWidthChanged -= PositionRightRail;
        documentEditor.WritingFramePresented -= PresentWritingRails;
        documentEditor.WritingMotionChanged -= left.OnWritingMotionChanged;
        left.ResetScroll();
    }

    private void PresentWritingRails(int y)
    {
        left.SampleScroll(y, Stopwatch.GetTimestamp());
        left.Update();
        right.PresentOverview();
        // The deferred layout pass still owns range/visibility changes. Only
        // move the thumb here, against the frame that just finished painting.
        if (!documentScrollbar.Visible || updatingDocumentScrollbar) return;
        updatingDocumentScrollbar = true;
        try
        {
            documentScrollbar.Value = Math.Clamp(y, 0, Math.Max(0, documentScrollbar.Maximum - documentScrollbar.LargeChange + 1));
            documentScrollbar.Update();
        }
        finally { updatingDocumentScrollbar = false; }
    }

    internal void AlignDocumentScrollbar(float centerFromRight)
    {
        if (documentScrollbar.TrackCenterFromRight == centerFromRight) return;
        documentScrollbar.TrackCenterFromRight = centerFromRight;
        documentScrollbar.Invalidate();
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
                EditorHost.SuspendLayout();
                try
                {
                    documentScrollbar.Visible = visible;
                    PerformLayout();
                }
                finally { EditorHost.ResumeLayout(true); }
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
            DetachDocument();
            copyFlash.Dispose();
            paragraphDragScroll?.Dispose();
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
        bool resumeEditing = topJump.HasValue && documentEditor?.SourceSelectionStart != jumpCaret;
        bool selectionChanged = !selected.SetEquals(selectedIds);
        bool metadataChanged = !ReferenceEquals(paragraphs, metadata);
        bool positionsChanged = metadataChanged || firstPosition != first || visiblePositions == null ||
            positions == null || !visiblePositions.SequenceEqual(positions);
        if (!activeChanged && !resumeEditing && !selectionChanged && !positionsChanged && !bodyScrolled &&
            (rightAnchor >= 0 || metadata.Length == 0)) return;

        int previousRow = RightRowForIndex(rightAnchor);
        int viewed = rightAnchor;
        firstPosition = first;
        visiblePositions = positions;
        if (metadataChanged)
        {
            top.ResetChipGesture();
            left.ResetFocus();
            if (viewed >= 0 && viewed < paragraphs.Length)
            {
                long previousId = paragraphs[viewed].Id;
                viewed = Array.FindIndex(metadata, item => item.Id == previousId);
            }
            else viewed = -1;
            bool countChanged = paragraphs.Length != metadata.Length;
            paragraphs = metadata;
            ResetRightPrecision();
            if (topJump is long jump && !Array.Exists(metadata, item => item.Id == jump)) topJump = null;
            if (countChanged)
            {
                ArrangeTopCommands(ClientSize.Width, top.Height);
            }
        }
        if (selectionChanged) selected = new HashSet<long>(selectedIds);
        if (metadataChanged || selectionChanged) documentEditor?.SetCheckedParagraphs(paragraphs, selected);
        active = activeId;
        if (activeChanged || resumeEditing)
        {
            topJump = null;
            RevealActiveItem(caret);
        }
        else if (metadataChanged) ClampTopOffset();
        FollowRightParagraph(viewed, caret, activeChanged, bodyScrolled);

        if (metadataChanged || activeChanged || resumeEditing || selectionChanged) top.RefreshTargets();
        if (positionsChanged || activeChanged) left.RefreshTargets();
        int nextRow = RightRowForIndex(rightAnchor);
        if (metadataChanged || previousRow != nextRow)
        {
            right.MoveIndicator(previousRow, nextRow, bodyScrolled && !metadataChanged);
            if (metadataChanged) right.RefreshTargets();
        }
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
        // Give the bar the outer margin all the way to the client edge. Grow its
        // host by the same amount so the editor and paragraph rail stay put.
        int editorWidth = Math.Max(0, width - editorLeft - (documentScrollbar.Visible ? 0 : inset));
        documentScrollbar.Width = Math.Max(1, Px(15)) + inset;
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
            if (top.Hover.Action != ActionKind.None) top.RefreshTargets();
            right.RefreshTargets();
        }
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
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
        topJump = null;
        firstTopItem = offset;
        ClampTopOffset();
        top.RefreshTargets();
    }

    // Browsing the overview must not move the insertion point or change the copy selection.
    private void ShowTopJump(int index)
    {
        topJump = paragraphs[index].Id;
        jumpCaret = documentEditor?.SourceSelectionStart ?? -1;
        firstTopItem = index - MeasureTop(1).Count / 2;
        ClampTopOffset();
        top.RefreshTargets();
    }

    private Rectangle TopCopyBounds() => new Rectangle(Px(5), Px(7), Px(30), Px(28));

    private Rectangle TopChipBounds(TopStrip strip, int column) =>
        new(strip.Start + column * strip.Step + Px(3), Px(8), Px(26), Px(26));

    private bool InsideTopChip(Point point)
    {
        var strip = MeasureTop();
        return TopChipBounds(strip, (point.X - strip.Start) / strip.Step).Contains(point);
    }

    private Rectangle LeftCopyBounds(int center) => new Rectangle(ParagraphMenuWidth, center - Px(22) / 2,
        ParagraphActionsWidth - ParagraphMenuWidth, Px(22));

    private Rectangle ParagraphMenuBounds(int center) => new Rectangle(0, center - Px(22) / 2, ParagraphMenuWidth, Px(22));

    private Rectangle LeftViewport => documentEditor == null ? left.ClientRectangle :
        new Rectangle(0, documentEditor.Top, left.Width, documentEditor.ClientSize.Height);

    internal int PinnedParagraphCenter => LeftViewport.Top + Px(16);

    // Publish one center for painting, hover, copy, and the active paragraph menu.
    // The last line carries the tools off screen before the next paragraph arrives.
    internal void PinParagraphTools(List<int?> positions, int? lastCenter)
    {
        if (positions.Count == 0 || positions[0] is not int firstCenter) return;
        int center = PinnedParagraphCenter;
        if (lastCenter is int last) center = Math.Min(center, last);
        if (positions.Count > 1 && positions[1] is int next)
            center = Math.Min(center, next - LeftCopyBounds(0).Height - Px(3));
        positions[0] = Math.Max(firstCenter, center);
    }

    private int CopyFocusAt(Point point)
    {
        // Let the wave travel through the gaps. Only the real button is clickable.
        Rectangle viewport = LeftViewport;
        if (!viewport.Contains(point) || point.X < ParagraphMenuWidth || point.X >= ParagraphActionsWidth)
            return -1;
        int nearest = -1, distance = Px(48);
        for (int index = firstPosition; index < PositionEnd; index++)
        {
            if (ParagraphY(index) is not int y) continue;
            Rectangle bounds = LeftCopyBounds(y);
            if (!bounds.IntersectsWith(viewport)) continue;
            int dy = Math.Abs(point.Y - (bounds.Top + bounds.Height / 2));
            if (dy >= distance) continue;
            distance = dy;
            nearest = index;
        }
        return nearest;
    }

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

    private int RightTargetIndex(int row)
    {
        if (row < 0 || row >= RightItemCount) return -1;
        if (row == preciseRightRow && preciseRightIndex >= 0) return preciseRightIndex;
        return RightRows[row].Target;
    }

    private void FollowRightParagraph(int viewed, int caret, bool activeChanged, bool bodyScrolled)
    {
        int next = viewed;
        if (activeChanged && caret >= 0) next = caret;
        else if (viewed < 0 || bodyScrolled)
        {
            // Follow the same edge in both directions. Waiting for the old
            // anchor to disappear on an upward scroll skips a whole viewport.
            int firstVisible = firstPosition;
            while (firstVisible < PositionEnd && !ParagraphY(firstVisible).HasValue) firstVisible++;
            if (firstVisible < PositionEnd) next = !bodyScrolled && caret >= 0 && ParagraphY(caret).HasValue ? caret : firstVisible;
            else if (next < 0) next = caret;
        }
        rightAnchor = next;
    }

    internal bool ScrollRightWheelAt(Point screen, int delta) => ScrollRightWheel(delta, right.PointToClient(screen));

    internal void ClearRightHover()
    {
        if (!right.IsDisposed) right.ClearHover();
        if (!top.IsDisposed)
        {
            top.ResetChipGesture();
            top.ClearHover();
        }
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

    internal (Control Rail, Point Center) TopChipAt(int index)
    {
        var strip = MeasureTop();
        return (top, new Point(strip.Start + (index - firstTopItem) * strip.Step + strip.Step / 2, Px(21)));
    }

    internal void VerifyTopHover(int index, Action<bool, string> require)
    {
        var editor = documentEditor;
        var viewport = editor.GetViewport();
        int start = editor.SourceSelectionStart, length = editor.SourceSelectionLength;
        var marked = selected.ToArray();
        int Sample(Bitmap image, int position) => image.GetPixel(image.Width / 2,
            editor.GetPositionFromSourceIndex(position).Y + editor.WritingLineHeight / 2).ToArgb();
        var range = paragraphs[index].SourceRange;
        int next = paragraphs[index + 1].SourceRange.Start;
        int blue = editor.ParagraphHoverPaper.ToArgb();
        Color ChipPaper()
        {
            using var image = new Bitmap(top.Width, top.Height);
            using var graphics = Graphics.FromImage(image);
            PaintTop(graphics, top);
            Point point = TopChipAt(index + 1).Center;
            return image.GetPixel(point.X, point.Y - Px(8));
        }
        Color checkedFill = ChipPaper();
        using var before = editor.CaptureWritingFrame();
        try
        {
            top.UpdatePointer(TopChipAt(index).Center);
            using var shown = editor.CaptureWritingFrame();
            require(Sample(shown, range.Start) == blue && Sample(shown, range.End - 1) == blue &&
                Sample(shown, next) == Sample(before, next), "悬停段号未准确覆盖多行逻辑段");
            top.UpdatePointer(TopChipAt(index + 1).Center);
            using var moved = editor.CaptureWritingFrame();
            require(Sample(moved, range.Start) == Sample(before, range.Start) && Sample(moved, next) == blue,
                "划过相邻段号时正文提示没有同步移动");
            if (marked.Contains(paragraphs[index + 1].Id))
                require(ChipPaper() != checkedFill, "已选段号没有独立的悬停反馈");
        }
        finally { top.ClearHover(); }
        using var after = editor.CaptureWritingFrame();
        if (marked.Contains(paragraphs[index + 1].Id))
            require(Sample(before, next) == editor.CheckedParagraphPaper.ToArgb() &&
                ChipPaper() == checkedFill && editor.ParagraphHoverPaper != AccentWash && Sample(before, next) != blue &&
                Sample(after, next) == Sample(before, next),
                "多选段落在正文中未保留浅色底，或悬停覆盖后未恢复");
        require(Sample(after, next) == Sample(before, next) && editor.GetViewport() == viewport &&
            editor.SourceSelectionStart == start && editor.SourceSelectionLength == length && selected.SetEquals(marked),
            "移开段号后残留底色，或悬停改变了选区、标记或滚动位置");
    }

    internal void VerifyRightOverview(Action<bool, string> require)
    {
        TrialParagraphVisual[] previous = paragraphs;
        int previousFirst = firstPosition;
        var previousPositions = visiblePositions;
        int anchor = rightAnchor;
        int topOffset = firstTopItem;
        long? previousActive = active;
        long? previousJump = topJump;
        int previousJumpCaret = jumpCaret;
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
                require(target.Action == ActionKind.Navigate && target.Id > i * paragraphs.Length / count &&
                    target.Id <= (i + 1) * paragraphs.Length / count, "无改句时导航标记未命中等分区段");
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
            transient[caret] = transient[caret] with { EditorY = null, ReviewSources = TrialReviewSources.Cloud };
            transient[24] = transient[24] with { EditorY = 0 };
            transient[0] = transient[0] with { ReviewSources = TrialReviewSources.Local };
            int early = RightRows[1].Start;
            transient[early] = transient[early] with { ReviewSources = TrialReviewSources.Cloud };
            transient[^1] = transient[^1] with { ReviewSources = TrialReviewSources.Local | TrialReviewSources.Cloud };
            UpdateParagraphs(transient, active, selected);
            require(RightRows[0].Sources == TrialReviewSources.Local &&
                RightRows[RightRowForIndex(early)].Sources == TrialReviewSources.Cloud &&
                RightRows[^1].Sources == (TrialReviewSources.Local | TrialReviewSources.Cloud),
                "段落导航没有保留本机、云端或混合来源标记");
            var tail = transient.ToArray();
            for (int i = 2; i <= 5; i++)
                tail[^i] = tail[^i] with { ReviewSources = TrialReviewSources.Cloud };
            tail[^1] = tail[^1] with { ReviewSources = TrialReviewSources.None };
            UpdateParagraphs(tail, active, selected);
            var mapped = RightRows;
            if (count >= 10)
            {
                for (int i = tail.Length - 5; i < tail.Length - 1; i++)
                {
                    int row = RightRowForIndex(i);
                    require(mapped[row].Marked == 1 && RightTargetIndex(row) == i &&
                        FindTarget(RailKind.Right, new Point(right.Width / 2, RightTrackTop + row * RightStep + RightStep / 2)).Id == tail[i].Id,
                        "文末相邻改句没有独立标记或点击跳到了未改段");
                }
                require(RightTargetIndex(count - 1) == tail.Length - 1, "密集改句遮挡文末");
            }
            ShowTopJump(tail.Length - 3);
            require(topJump == tail[^3].Id && FindTarget(RailKind.Top, TopChipAt(tail.Length - 3).Center).Id == topJump &&
                active == tail[caret].Id, "右栏定位未带动顶部段号，或改动了编辑段");
            var dense = BuildOverview(tail, 4);
            require(dense.Sum(group => group.Marked) == 7 && dense.Any(group => group.Marked > 1) &&
                dense.All(group => group.Marked == 0 || tail[group.Target].ReviewSources != TrialReviewSources.None),
                "小窗口的合并刻度丢失改句段或指向无改句段");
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

            // Replay viewport samples without a mouse event or a real-time wait.
            left.ResetScroll();
            int line = documentEditor.WritingLineHeight;
            long frame = Stopwatch.Frequency / 120;
            left.SampleScroll(0, frame);
            left.SampleScroll(line * 80, frame * 2);
            require(left.ScrollAmount == 0, "单次跳转误触发了复制图标动效");
            for (int i = 1; i <= 16; i++) left.SampleScroll(line * (80 + i), frame * (2 + i));
            bool animate = SystemInformation.IsMenuAnimationEnabled;
            require(animate ? left.ScrollAmount > 0.9f && left.ScrollDirection > 0 : left.ScrollAmount == 0,
                "复制图标未按系统动画设置响应正文快滚");
            require(FindTarget(RailKind.Left, copyPoint) == new Target(ActionKind.Copy, transient[25].Id),
                "滚动动效改变了复制按钮命中的段落");
            left.SampleScroll(line * 95, frame * 19);
            require(!animate || left.ScrollDirection < left.TailDirection, "飘带转向时没有缓动");
            for (int i = 2; i <= 16; i++) left.SampleScroll(line * (96 - i), frame * (18 + i));
            require(!animate || left.ScrollDirection < 0 && left.TailDirection < 0, "复制图标没有跟随正文反向");
            left.ResetScroll();
            require(left.ScrollAmount == 0 && left.ScrollDirection == 0 && left.TailDirection == 0,
                "停止滚动后复制图标没有还原");
            // Three lines per 100 ms is a normal wheel cadence, well below a fling.
            left.SampleScroll(0, frame);
            for (int i = 1; i <= 108; i++)
            {
                left.SampleScroll(line * i / 4, frame * (i + 1));
                if (i >= 36) require(!animate || left.ScrollAmount > 0.95f, "连续滚动时飘带反复隐现");
            }
            left.UpdatePointer(copyPoint);
            require(!left.ShowScrollCue && left.Hover == new Target(ActionKind.Copy, transient[25].Id),
                "移到左栏时没有恢复当前段落的复制按钮");
            left.ClearHover();
            left.ResetScroll();
            int topEdge = LeftViewport.Top;
            var tailPositions = new List<int?> { topEdge - line * 3, topEdge + line };
            PinParagraphTools(tailPositions, topEdge - Px(5));
            UpdateViewport(transient, 25, tailPositions, 0, selected, true);
            require(FindTarget(RailKind.Left, new Point(copyPoint.X, topEdge - 1)) == default &&
                FindTarget(RailKind.Left, new Point(copyPoint.X, topEdge + 1)) == new Target(ActionKind.Copy, transient[25].Id),
                "段尾移出正文时，复制按钮可见部分与点击范围不一致");
            var leaving = new List<int?> { topEdge - line * 4 };
            PinParagraphTools(leaving, topEdge - Px(30));
            UpdateViewport(transient, 25, leaving, 0, selected, true);
            require(rightAnchor == 25 && FindTarget(RailKind.Left, copyPoint) == default,
                "段尾移出正文后仍有复制按钮，或丢失了当前段落的导航位置");
            UpdateViewport(transient, 24, new List<int?> { topEdge, topEdge + line }, 0, selected, true);
            require(rightAnchor == 24, "上滚时导航未跟随新进入视口的首段");
        }
        finally
        {
            left.ResetScroll();
            paragraphs = previous;
            firstPosition = previousFirst;
            visiblePositions = previousPositions;
            ArrangeTopCommands(ClientSize.Width, top.Height);
            firstTopItem = topOffset;
            rightAnchor = anchor;
            ClearRightHover();
            active = previousActive;
            topJump = previousJump;
            jumpCaret = previousJumpCaret;
            top.RefreshTargets();
            left.RefreshTargets();
            right.RefreshTargets();
        }
    }

    internal bool ParagraphToolsAt(int index, long id, int center)
    {
        if (ParagraphY(index) != center) return false;
        var copy = LeftCopyBounds(center);
        var point = new Point(copy.Left + copy.Width / 2, center);
        if (copy.Top + copy.Height / 2 != center || FindTarget(RailKind.Left, point) != new Target(ActionKind.Copy, id))
            return false;
        return active != id || FindTarget(RailKind.Left, new Point(ParagraphMenuWidth / 2, center)) ==
            new Target(ActionKind.ParagraphMenu, id);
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
                return Target.Chip(paragraphs[firstTopItem + offset / strip.Step]);
        }
        else if (kind == RailKind.Left)
        {
            if (!LeftViewport.Contains(point)) return default;
            for (int index = firstPosition; index < PositionEnd; index++)
            {
                if (ParagraphY(index) is not int y) continue;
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

    private void Activate(Target target, Keys modifiers, bool fromOverview = false)
    {
        switch (target.Action)
        {
            case ActionKind.Toggle:
                SelectParagraphs?.Invoke(target.Id, (modifiers & Keys.Shift) != 0);
                break;
            case ActionKind.Copy: CopyParagraph?.Invoke(target.Id); break;
            case ActionKind.ParagraphMenu: OpenParagraphMenu(target.Id); break;
            case ActionKind.Navigate:
                int index = Array.FindIndex(paragraphs, item => item.Id == target.Id);
                if (index < 0) break;
                NavigateParagraph?.Invoke(target.Id);
                rightAnchor = index;
                if (fromOverview) ShowTopJump(index);
                right.Invalidate();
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
        // A visible paragraph already provides its own preview. Never cover it with the popup.
        if (target.Action == ActionKind.Toggle && documentEditor?.ParagraphHoverVisible == true)
        {
            HideParagraphPeek(rail);
            return;
        }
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
        if (row >= 0)
        {
            var group = RightRows[RightRowForIndex(index)];
            if (group.End - group.Start > 1) title += $" · {group.Start + 1}–{group.End} 段";
            if (group.Marked > 1) title += $" · {group.Marked} 段改句";
        }
        if (target.Action == ActionKind.Toggle && selected.Contains(item.Id)) title += " · 已选";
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

        var palette = DraftPalette.Current;
        using var localMark = ReviewBrush(rail, palette.Footer.LocalSignal);
        using var cloudMark = ReviewBrush(rail, palette.CloudSignal);
        for (int offset = 0; offset < strip.Count && firstTopItem + offset < paragraphs.Length; offset++)
        {
            int index = firstTopItem + offset;
            TrialParagraphVisual item = paragraphs[index];
            var bounds = TopChipBounds(strip, offset);
            bool hovered = rail.Hover == Target.Chip(item);
            bool current = item.Id == active;
            bool viewed = item.Id == topJump;
            bool checkedItem = selected.Contains(item.Id);
            Color background = checkedItem
                ? hovered ? DraftPalette.Blend(palette.LocalSignal, DraftPalette.Opposite(palette.Paper), palette.IsDark ? 0.33 : 0.18) : palette.LocalSignal
                : viewed || (hovered && selected.Count > 0) ? palette.Selected :
                    hovered ? AccentWash : Color.Transparent;
            Color border = current || (checkedItem && hovered) ? Accent :
                viewed && checkedItem ? Ink : checkedItem ? Color.Transparent : Border;
            DrawRounded(graphics, bounds, background, border, Px(7), current ? Px(1) + 0.45f : Px(1));
            if (checkedItem) DrawCenteredCheck(graphics, bounds, hovered ? palette.InkOnSignal(background) : palette.OnLocalSignal);
            else TextRenderer.DrawText(graphics, (index + 1).ToString(), rail.Font, bounds, current || viewed ? Ink : QuietInk,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            if (item.ReviewSources != TrialReviewSources.None)
                DrawReviewDot(graphics, bounds.Left + bounds.Width / 2f, Px(38), item.ReviewSources, localMark, cloudMark);
        }
    }

    private void PaintLeft(Graphics graphics, Rail rail)
    {
        Rectangle viewport = LeftViewport;
        graphics.IntersectClip(viewport);
        // Let the eye rest on a screen-space reference during continuous travel.
        // A pointer entering this column always reveals the real copy targets.
        float flow = rail.ShowScrollCue && viewport.Height >= Px(86) ? rail.ScrollAmount : 0;
        if (flow < 1) PaintCopyButtons(graphics, rail, viewport, flow);
        if (flow > 0) PaintScrollCopy(graphics, rail, viewport, flow);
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

    private static SolidBrush ReviewBrush(Rail rail, Color signal) =>
        new(DraftPalette.Blend(rail.BackColor, signal, DraftPalette.Current.IsDark ? 0.53 : 0.85));

    private void DrawReviewDot(Graphics graphics, float centerX, float centerY, TrialReviewSources sources,
        Brush localMark, Brush cloudMark)
    {
        float size = Math.Max(2.5f, Px(3));
        float x = centerX - size / 2, y = centerY - size / 2;
        if (sources == (TrialReviewSources.Local | TrialReviewSources.Cloud))
        {
            graphics.FillPie(localMark, x, y, size, size, 90, 180);
            graphics.FillPie(cloudMark, x, y, size, size, -90, 180);
        }
        else graphics.FillEllipse(sources == TrialReviewSources.Local ? localMark : cloudMark, x, y, size, size);
    }

    private void PaintRight(Graphics graphics, Rail rail)
    {
        int count = RightItemCount;
        if (count == 0) return;
        using var normal = new Pen(Color.FromArgb(57, Ink), Px(1) + 0.55f);
        var palette = DraftPalette.Current;
        Color activeInk = DraftPalette.Blend(rail.BackColor, palette.Accent, 0.84);
        using var highlighted = new Pen(activeInk, normal.Width);
        using var hover = new Pen(palette.Ink, normal.Width);
        using var localMark = ReviewBrush(rail, palette.Footer.LocalSignal);
        using var cloudMark = ReviewBrush(rail, palette.CloudSignal);
        normal.StartCap = normal.EndCap = highlighted.StartCap = highlighted.EndCap =
            hover.StartCap = hover.EndCap = LineCap.Round;
        int activeRow = RightRowForIndex(rightAnchor);
        var rows = RightRows;
        float rightEdge = rail.Width - Px(7);
        float widthScale = Math.Clamp((rightEdge - Px(4)) / Px(26), 0f, 1f);
        for (int row = 0; row < count; row++)
        {
            float emphasis = rail.IndicatorAt(row, activeRow);
            float length = Px(8) + Math.Max(Px(11) * emphasis, Px(18) * rail.FocusAt(row));
            float y = RightTrackTop + RightStep * (row + 0.5f);
            if (emphasis > 0)
                highlighted.Color = emphasis >= 1 ? activeInk :
                    DraftPalette.Blend(DraftPalette.Blend(rail.BackColor, Ink, 0.22), activeInk, emphasis);
            var pen = row == rail.FocusedRow ? hover : emphasis > 0 ? highlighted : normal;
            graphics.DrawLine(pen, rightEdge - length * widthScale, y, rightEdge, y);
            var sources = rows[row].Sources;
            if (sources == TrialReviewSources.None) continue;
            float x = rightEdge + Px(4);
            float delta = rows[row].Marked > 1 ? RightStep * 0.18f : 0;
            DrawReviewDot(graphics, x, y - delta, sources, localMark, cloudMark);
            if (delta > 0) DrawReviewDot(graphics, x, y + delta, sources, localMark, cloudMark);
        }
    }

    private readonly DraftScrollRibbon scrollRibbon = new();

    private (long Id, int Y)? NearestCopy()
    {
        Rectangle viewport = LeftViewport;
        int middle = viewport.Top + viewport.Height / 2;
        int nearest = Math.Min(viewport.Height / 3, Px(34));
        (long, int)? page = null;
        for (int index = firstPosition; index < PositionEnd; index++)
        {
            if (ParagraphY(index) is not int y) continue;
            Rectangle box = LeftCopyBounds(y);
            int center = box.Top + box.Height / 2;
            int distance = Math.Abs(center - middle);
            if (distance >= nearest) continue;
            nearest = distance;
            page = (paragraphs[index].Id, center);
        }
        return page;
    }

    private void PaintScrollCopy(Graphics graphics, Rail rail, Rectangle viewport, float flow)
    {
        float size = Math.Min(Px(40), ParagraphActionsWidth * 0.88f);
        Rectangle column = LeftCopyBounds(0);
        float center = (column.Left + column.Width / 2) * (1 - flow) + ParagraphActionsWidth * 0.58f * flow;
        float middle = viewport.Top + viewport.Height * 0.5f +
            size * (0.04f + rail.ScrollSpeed * 0.09f) * rail.TailDirection;
        Color from = rail.BackColor;
        if (rail.TransitionPage is { } page)
        {
            middle = page.Y + (middle - page.Y) * flow;
            from = page.Id == active ? Accent : QuietIcon;
        }
        scrollRibbon.Draw(graphics, viewport, center, middle, size, flow, rail.ScrollSpeed, rail.ScrollPhase);
        var palette = DraftPalette.Current;
        var state = graphics.Save();
        graphics.TranslateTransform(center, middle);
        float scale = 1 + (0.33f + 0.09f * rail.ScrollSpeed) * flow;
        graphics.ScaleTransform(scale, scale);
        // This is the same double-page glyph used by the real buttons.
        DrawCopy(graphics, Rectangle.Empty, DraftPalette.Blend(from, palette.LocalSignal, flow),
            backPage: DraftPalette.Blend(from, palette.CloudSignal, flow));
        graphics.Restore(state);
    }

    private void PaintCopyButtons(Graphics graphics, Rail rail, Rectangle viewport, float fade)
    {
        for (int index = firstPosition; index < PositionEnd; index++)
        {
            if (ParagraphY(index) is not int y) continue;
            TrialParagraphVisual item = paragraphs[index];
            if (fade > 0 && item.Id == rail.TransitionPage?.Id) continue;
            var bounds = LeftCopyBounds(y);
            if (!bounds.IntersectsWith(viewport)) continue;
            var target = new Target(ActionKind.Copy, item.Id);
            bool hovered = rail.Hover == target;
            if (copied == target && fade == 0)
            {
                DrawRounded(graphics, bounds, CopiedPaper, Color.Transparent, Px(6));
                DrawCenteredCheck(graphics, bounds, CopiedInk);
            }
            else
            {
                float lift = rail.FocusAt(index) * (1 - fade);
                float shift = Px(3) * lift;
                if (hovered)
                {
                    var highlight = bounds;
                    int inset = (int)Math.Round(shift * 2);
                    highlight.X += inset;
                    highlight.Width -= inset;
                    DrawRounded(graphics, highlight, AccentWash, Color.Transparent, Px(6));
                }
                Color color = hovered || item.Id == active ? Accent : QuietIcon;
                if (fade > 0) color = DraftPalette.Blend(color, rail.BackColor, fade);
                GraphicsState state = null;
                if (lift > 0)
                {
                    // Move only the ink. The paragraph baseline and click target stay fixed.
                    float cx = bounds.Left + bounds.Width / 2f, cy = bounds.Top + bounds.Height / 2f;
                    state = graphics.Save();
                    graphics.TranslateTransform(cx + shift, cy);
                    graphics.ScaleTransform(1 + 0.14f * lift, 1 + 0.14f * lift);
                    graphics.TranslateTransform(-cx, -cy);
                    color = DraftPalette.Blend(color, Accent, lift);
                }
                DrawCopy(graphics, bounds, color);
                if (state != null) graphics.Restore(state);
            }
            if (item.Id == active) DrawParagraphMenuHandle(graphics, ParagraphMenuBounds(y),
                rail.Hover == new Target(ActionKind.ParagraphMenu, item.Id), fade);
        }
    }

    private void DrawCopy(Graphics graphics, Rectangle box, Color color, bool selectionMark = false, Color? backPage = null)
    {
        float stroke = Px(1) + 0.2f;
        using var pen = new Pen(backPage ?? color, stroke) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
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

    private void DrawParagraphMenuHandle(Graphics graphics, Rectangle box, bool hovered, float fade)
    {
        if (hovered) DrawRounded(graphics, box, AccentWash, Color.Transparent, Px(6));
        Color ink = hovered ? Accent : QuietIcon;
        using var pen = new Pen(fade > 0 ? DraftPalette.Blend(ink, left.BackColor, fade) : ink, Px(1) + 0.2f)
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
        private float[] focus = Array.Empty<float>();
        private int focusStart;
        private bool trackingPointer;
        private long lastFrame;
        private long scrollSample;
        private int scrollY;
        private double recentLines;
        private double ribbonLinesPerSecond;
        private double idleMilliseconds;
        private bool scrolling;
        private float scrollProgress;
        internal bool ShowScrollCue => !trackingPointer && owner.styleSweep == null;
        internal (long Id, int Y)? TransitionPage { get; private set; }
        internal float ScrollAmount => scrollProgress * scrollProgress * (3 - 2 * scrollProgress);
        internal float ScrollSpeed { get; private set; }
        internal double ScrollPhase { get; private set; }
        internal float ScrollDirection { get; private set; }
        internal float TailDirection { get; private set; }
        private int outgoingRow = -1;
        private float outgoingWeight;
        private Point lastMouse;
        private Target pressedTarget;
        private Action restoreBeforeClick;
        private Keys clickModifiers;
        private readonly Timer sweepTimer;
        private int sweepIndex = -1;
        private bool sweeping, sweepSelect, rightClick;
        private Point sweepPoint;
        private readonly DraftRailBuffer buffer = new();
        public RailKind Kind { get; }
        public Target Hover { get; private set; }
        internal int FocusedRow { get; private set; } = -1;

        public Rail(TrialParagraphChrome owner, RailKind kind, string name)
        {
            this.owner = owner;
            Kind = kind;
            BackColor = Paper;
            AccessibleName = name;
            TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            if (kind == RailKind.Top)
            {
                SetStyle(ControlStyles.StandardDoubleClick, true);
                sweepTimer = new Timer();
                sweepTimer.Tick += (_, _) =>
                {
                    if (!Capture) { EndSweep(); return; }
                    ContinueSweep(sweepPoint, tick: true);
                };
            }
            hoverDelay.Tick += (_, _) =>
            {
                hoverDelay.Stop();
                if (sweepIndex < 0 && Hover.Action == ActionKind.Toggle) owner.ShowParagraphPeek(this, lastMouse, Hover);
            };
            motion.Tick += (_, _) =>
            {
                // During a scroll RefreshTargets already advances the left wave
                // on the text frame. Let the timer finish the decay after it stops.
                if (owner.documentEditor?.WritingWheelActive == true &&
                    Stopwatch.GetElapsedTime(lastFrame).TotalMilliseconds < (ScrollAmount > 0 ? 32 : motion.Interval)) return;
                if (ScrollAmount > 0) AdvanceScroll(0, Stopwatch.GetTimestamp());
                AnimateOverview();
            };
        }

        internal void OnWritingMotionChanged()
        {
            if (!owner.documentEditor.Visible) ResetScroll();
            else if (owner.documentEditor.WritingWheelActive)
            {
                // Ignore any jump between gestures. The rail timer can finish
                // its fade independently of the editor releasing its buffer.
                if (scrollProgress == 0) ResetScroll();
                scrollY = owner.documentEditor.GetViewport().Y;
                scrollSample = Stopwatch.GetTimestamp();
            }
        }

        internal void ResetScroll()
        {
            scrollSample = 0;
            idleMilliseconds = recentLines = ribbonLinesPerSecond = 0;
            scrolling = false;
            ScrollDirection = TailDirection = ScrollSpeed = 0;
            ScrollPhase = 0;
            TransitionPage = null;
            if (scrollProgress > 0) Invalidate();
            scrollProgress = 0;
        }

        internal void MoveIndicator(int from, int to, bool animate)
        {
            // Fade between the two painted rows even when a frame spans multiple marks.
            bool fade = animate && from >= 0 && to >= 0 && from != to && SystemInformation.IsMenuAnimationEnabled;
            outgoingWeight = fade ? Math.Max(0.5f, 1 - outgoingWeight) : 0;
            outgoingRow = fade ? from : -1;
            if (fade) StartMotion();
            Invalidate();
        }

        internal float IndicatorAt(int row, int current) =>
            row == current ? 1 - outgoingWeight : row == outgoingRow ? outgoingWeight : 0;

        internal void PresentOverview()
        {
            if (motion.Enabled) AnimateOverview();
            Update();
        }

        internal void SampleScroll(int y, long now)
        {
            int delta = y - scrollY;
            scrollY = y;
            if (scrollSample == 0) scrollSample = now;
            else if (delta != 0)
            {
                if (!SystemInformation.IsMenuAnimationEnabled)
                {
                    ResetScroll();
                    return;
                }
                bool showing = scrollProgress > 0;
                AdvanceScroll(delta, now);
                if (scrollProgress > 0) StartMotion();
                if (showing || scrollProgress > 0) Invalidate();
            }
        }

        private void AdvanceScroll(int pixels, long now)
        {
            double ms = Math.Max(0.01, Stopwatch.GetElapsedTime(scrollSample, now).TotalMilliseconds);
            scrollSample = now;
            // Integrate travel in line heights. Two ordinary notches should
            // engage the cue, but a single jump cannot. Separate thresholds
            // keep it steady in the trough between successive wheel notches.
            double decay = Math.Exp(-ms / 120);
            double lines = pixels == 0 ? 0 : Math.Abs((double)pixels) / owner.documentEditor.WritingLineHeight;
            recentLines = Math.Min(7, recentLines * decay + Math.Min(lines, 2.4) * (1 - decay) * 120 / ms);
            idleMilliseconds = pixels == 0 ? idleMilliseconds + ms : 0;
            if (idleMilliseconds >= 55) recentLines = 0;
            bool next = recentLines >= (scrolling ? 1.4 : 2.85);
            // Pick one real page at each end of the transition. Re-evaluating
            // the nearest page every frame would pull the cue along with text.
            if (next != scrolling && (scrollProgress == 0 || scrollProgress == 1))
                TransitionPage = owner.NearestCopy();
            scrolling = next;
            if (pixels != 0)
            {
                int sign = Math.Sign(pixels);
                ScrollDirection = ScrollAmount == 0 ? sign :
                    ScrollDirection + (sign - ScrollDirection) * (float)(1 - Math.Exp(-ms / 22));
                TailDirection = ScrollAmount == 0 ? sign :
                    TailDirection + (sign - TailDirection) * (float)(1 - Math.Exp(-ms / 52));
            }
            float speed = (float)Math.Clamp((recentLines - 3) / 3.8, 0, 1);
            ScrollSpeed += (speed - ScrollSpeed) * (float)(1 - Math.Exp(-ms / 105));
            // The cue's activation score saturates early. Use actual viewport
            // travel for rotation, filtering wheel pulses independently of frame rate.
            double rate = Math.Min(150, lines * 1000 / ms);
            ribbonLinesPerSecond += (rate - ribbonLinesPerSecond) * (1 - Math.Exp(-ms / 75));
            if (scrolling)
            {
                double turnsPerSecond = 0.22 + 0.008 * ribbonLinesPerSecond;
                ScrollPhase = (ScrollPhase + Math.Min(ms, 35) / 1000 * Math.Tau * turnsPerSecond *
                    ScrollDirection) % Math.Tau;
            }
            scrollProgress = Math.Clamp(scrollProgress + (float)(ms / (scrolling ? 74 : -78)), 0, 1);
            if (scrollProgress == 0 || scrollProgress == 1) TransitionPage = null;
        }

        public void RefreshTargets()
        {
            if (Hover.Action != ActionKind.None || (Kind == RailKind.Left && trackingPointer))
            {
                UpdatePointer(lastMouse);
                if (Kind == RailKind.Right && Hover.Action == ActionKind.Navigate)
                    owner.ShowParagraphPeek(this, lastMouse, Hover);
            }
            if (Kind == RailKind.Left && motion.Enabled) AnimateOverview();
            else Invalidate();
        }

        internal void ClearHover()
        {
            if (trackingPointer && ScrollAmount > 0) Invalidate();
            trackingPointer = false;
            if (Kind == RailKind.Right) owner.ResetRightPrecision();
            if (Kind != RailKind.Top) SetFocusRow(-1);
            SetHover(default);
        }

        internal void UpdatePointer(Point point)
        {
            if (!trackingPointer && ScrollAmount > 0) Invalidate();
            lastMouse = point;
            trackingPointer = true;
            if (Kind == RailKind.Right)
            {
                int row = owner.RightRowAt(point);
                if (owner.preciseRightRow != row) owner.ResetRightPrecision();
                SetFocusRow(row);
            }
            else if (Kind == RailKind.Left) SetFocusRow(owner.CopyFocusAt(point));
            SetHover(owner.FindTarget(Kind, point));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            buffer.Draw(e.Graphics, ClientSize, DrawRail);
            base.OnPaint(e);
        }

        private void DrawRail(Graphics graphics)
        {
            graphics.Clear(BackColor);
            owner.PaintRail(graphics, this);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Kind == RailKind.Left && owner.TrackParagraphDrag(e.Location))
            {
                pressedTarget = default;
                return;
            }
            UpdatePointer(e.Location);
            if (sweepIndex >= 0 && Capture) ContinueSweep(e.Location, tick: false);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) clickModifiers = ModifierKeys;
            if (Kind == RailKind.Top)
            {
                EndSweep();
                var start = owner.FindTarget(Kind, e.Location);
                bool plain = e.Button == MouseButtons.Left && clickModifiers == Keys.None;
                // A second right press on the same chip must not clear the rest
                // just because the first press unchecked it. Exclude gaps too.
                rightClick = e.Button == MouseButtons.Right && start.Action == ActionKind.Toggle &&
                    (e.Clicks != 2 || start != pressedTarget) && owner.InsideTopChip(e.Location);
                if (!plain || e.Clicks != 2 || start != pressedTarget || start.Action != ActionKind.Toggle)
                    restoreBeforeClick = null;
                pressedTarget = start;
                if (start.Action == ActionKind.Toggle && (plain || e.Button == MouseButtons.Right))
                {
                    hoverDelay.Stop();
                    owner.HideParagraphPeek(this);
                    // A held second press is still a jump, never a new sweep.
                    if (restoreBeforeClick == null)
                    {
                        sweepPoint = e.Location;
                        sweepIndex = Array.FindIndex(owner.paragraphs, p => p.Id == start.Id);
                        sweepSelect = e.Button == MouseButtons.Left;
                        sweepTimer.Interval = 270;
                        sweepTimer.Start();
                    }
                }
            }
            if (Kind == RailKind.Left)
            {
                // Never treat a press on the direction cue as a copy action.
                pressedTarget = ShowScrollCue && ScrollAmount > 0 ? default : owner.FindTarget(Kind, e.Location);
                if (e.Button == MouseButtons.Left && clickModifiers == Keys.None && pressedTarget.Action == ActionKind.ParagraphMenu)
                    owner.ArmParagraphDrag(pressedTarget.Id, e.Location);
                UpdatePointer(e.Location);
            }
            base.OnMouseDown(e);
        }

        private void ContinueSweep(Point point, bool tick)
        {
            sweepPoint = point;
            if (point.Y < 0 || point.Y >= Height || sweepIndex < 0) return;
            var strip = owner.MeasureTop();
            if (strip.Count == 0) return;
            int column = (point.X - strip.Start) / strip.Step;
            int direction = point.X < strip.Start ? -1 : column >= strip.Count ? 1 : 0;
            if (!sweeping && direction != 0) return;
            if (tick && direction != 0)
            {
                owner.SetTopOffset(owner.firstTopItem + direction);
                strip = owner.MeasureTop();
            }
            int next = Math.Min(owner.paragraphs.Length - 1,
                owner.firstTopItem + Math.Clamp((point.X - strip.Start) / strip.Step, 0, strip.Count - 1));
            if (next == sweepIndex && (sweeping || !tick)) return;
            // Interpolate skipped cells. Reversing the drag applies the same operation.
            sweeping = true;
            sweepTimer.Interval = 90;
            int previous = sweepIndex;
            sweepIndex = next;
            // Sweeping over an unchecked chip can never clear other chips.
            owner.SweepParagraphs?.Invoke(previous, next, sweepSelect);
        }

        internal void ResetChipGesture()
        {
            restoreBeforeClick = null;
            pressedTarget = default;
            EndSweep();
        }

        private void EndSweep()
        {
            sweepTimer?.Stop();
            sweepIndex = -1;
            sweeping = false;
            rightClick = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture) EndSweep();
            if (!Capture && Kind == RailKind.Left) owner.CancelParagraphDrag();
            base.OnMouseCaptureChanged(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (Kind == RailKind.Left && e.Button == MouseButtons.Left) owner.FinishParagraphDrag(e.Location);
            if (e.Button is MouseButtons.Left or MouseButtons.Right) EndSweep();
            base.OnMouseUp(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            ClearHover();
        }

        protected override void WndProc(ref Message message)
        {
            if (Kind == RailKind.Left && owner.HandleStylePointer(this, ref message)) return;
            // Keep the same wheel trajectory when the pointer crosses the copy column.
            if (message.Msg == 0x020A && Kind == RailKind.Left &&
                owner.documentEditor?.ScrollWritingWheel(message) == true) return;
            base.WndProc(ref message);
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
            HandleClick(e);
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (Kind == RailKind.Top && pressedTarget.Action == ActionKind.Toggle) HandleClick(e);
        }

        private void HandleClick(MouseEventArgs e)
        {
            if (Kind == RailKind.Left && owner.paragraphDragging) return;
            if (sweeping || (sweepIndex >= 0 && owner.FindTarget(Kind, e.Location).Action != ActionKind.Toggle)) return;
            if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
            Target target = owner.FindTarget(Kind, e.Location);
            if (Kind == RailKind.Top && target.Action == ActionKind.Toggle)
            {
                if (target != pressedTarget) return;
                if (e.Button == MouseButtons.Right)
                {
                    if (rightClick && owner.InsideTopChip(e.Location))
                        owner.UncheckOrClearParagraphs?.Invoke(target.Id);
                    return;
                }
                // Only the same chip may complete the first click. Windows
                // detects double-clicks across the whole rail, including its gaps.
                if (e.Clicks == 2 && restoreBeforeClick is Action restore)
                {
                    restoreBeforeClick = null;
                    restore();
                    owner.Activate(new Target(ActionKind.Navigate, target.Id), Keys.None);
                    return;
                }
                if (clickModifiers == Keys.None) restoreBeforeClick = owner.CaptureParagraphSelection?.Invoke(target.Id);
            }
            else if (Kind == RailKind.Left)
            {
                if (target != pressedTarget) return;
            }
            else if (target.Action != ActionKind.Toggle) ClearHover();
            if (e.Button == MouseButtons.Left) owner.Activate(target, clickModifiers, Kind == RailKind.Right);
            else if (target.Action == ActionKind.ParagraphMenu ||
                target.Action == ActionKind.Copy && owner.TryQuickParagraphStyle?.Invoke(target.Id) != true)
                owner.OpenParagraphMenu(target.Id);
        }

        private void SetHover(Target target)
        {
            if (Hover == target) return;
            Hover = target;
            if (Kind == RailKind.Top) owner.documentEditor?.SetParagraphHover(target.SourceRange);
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

        internal float FocusAt(int row) => (uint)(row - focusStart) < (uint)focus.Length ? focus[row - focusStart] : 0;

        internal void ResetFocus()
        {
            if (ScrollAmount == 0) motion.Stop();
            FocusedRow = -1;
            focus = Array.Empty<float>();
        }

        private void SetFocusRow(int row)
        {
            if (row < 0 && FocusedRow < 0 && !motion.Enabled) return;
            int start = Kind == RailKind.Left ? owner.firstPosition : 0;
            int count = Kind == RailKind.Left ? owner.PositionEnd - start : owner.RightItemCount;
            if (row == FocusedRow && start == focusStart && count == focus.Length) return;
            // Preserve the trailing edge by paragraph, even when the viewport
            // crosses a paragraph boundary under a stationary pointer.
            if (start != focusStart || count != focus.Length)
            {
                int first = Math.Max(start, focusStart);
                int end = Math.Min(start + count, focusStart + focus.Length);
                var visible = new float[count];
                if (end > first) Array.Copy(focus, first - focusStart, visible, first - start, end - first);
                focus = visible;
                focusStart = start;
            }
            FocusedRow = row;
            if (!SystemInformation.IsMenuAnimationEnabled)
            {
                for (int i = 0; i < focus.Length; i++) focus[i] = FocusTarget(focusStart + i);
                Invalidate();
                return;
            }
            if (row >= 0) focus[row - focusStart] = Math.Max(0.68f, FocusAt(row));
            StartMotion();
            Invalidate();
        }

        private void StartMotion()
        {
            if (motion.Enabled) return;
            lastFrame = Stopwatch.GetTimestamp();
            motion.Start();
        }

        private float FocusTarget(int row)
        {
            if (FocusedRow < 0) return 0;
            return Math.Abs(row - FocusedRow) switch { 0 => 1f, 1 => 0.58f, 2 => 0.27f, 3 => 0.10f, _ => 0f };
        }

        private void AnimateOverview()
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = Math.Min(Stopwatch.GetElapsedTime(lastFrame, now).TotalMilliseconds, 70);
            lastFrame = now;
            float expand = (float)(1 - Math.Exp(-elapsed / 28));
            float shrink = (float)(1 - Math.Exp(-elapsed / 66));
            outgoingWeight *= 1 - expand;
            if (outgoingWeight < 0.015f) outgoingWeight = 0;
            bool remaining = false;
            for (int i = 0; i < focus.Length; i++)
            {
                float target = FocusTarget(focusStart + i);
                float difference = target - focus[i];
                if (Math.Abs(difference) < 0.015f) focus[i] = target;
                else
                {
                    focus[i] += difference * (difference > 0 ? expand : shrink);
                    remaining = true;
                }
            }
            if (!remaining && ScrollAmount == 0 && outgoingWeight == 0) motion.Stop();
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                sweepTimer?.Dispose();
                hoverDelay.Dispose();
                motion.Dispose();
                buffer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
