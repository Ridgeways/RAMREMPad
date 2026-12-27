using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed class DraftTab(TypingWindow owner, TrialDocumentEditor document, TrialDraftSession session, int number)
    {
        // The live editor and its session survive a move. Event handlers resolve
        // the current window at dispatch time so closing the old window is safe.
        internal TypingWindow Owner { get; private set; } = owner;
        internal bool Open => !Document.IsDisposed && !Owner.IsDisposed && !Owner.Disposing;
        internal bool Active => Open && Owner.activeDraftTab == this;

        internal void MoveTo(TypingWindow window)
        {
            window.draftCloudNoticeSequence = Math.Max(window.draftCloudNoticeSequence, Owner.draftCloudNoticeSequence);
            window.draftProposalSequence = Math.Max(window.draftProposalSequence, Owner.draftProposalSequence);
            Document.RequestContextMenu = window.DraftEditor.RequestContextMenu;
            Session.Learning?.AttachInputSession(Pending?.Primary ?? window.lab);
            Owner = window;
        }

        internal TrialDocumentEditor Document { get; } = document;
        internal TrialDraftSession Session { get; } = session;
        internal List<DraftReply> Replies { get; } = new();
        internal bool ExpandedSelection;
        internal DraftProofreadPlan Proofread;
        internal int UntitledNumber = number;
        internal bool LoadingFile;
        internal LinkedFile Link;
        internal bool ApplicationFile => Link != null;
        // Remain private after unlinking, without keeping a history of paths.
        internal bool SkipAutoReview;
        internal string Path;
        internal string SavedText = "";
        internal Encoding Encoding = DraftUtf8;
        internal string NewLine = "\n";
        internal byte[] Digest;
        internal string RecoveryFile;
        internal DraftRecoveryEntry RecoverySnapshot;
        internal string RecoveredName;
        internal string AutoSaveIssue;
        internal Point Viewport;
        internal TabInput Pending;
        internal bool Composing => Pending != null || Active && Owner.HasComposition;
        internal List<DraftCloudNotice> CloudNotices { get; } = new();
        internal long ReadCloudNotice;
        internal Panel View;
        internal DraftCommandButton SelectButton;
        internal DraftCommandButton CloseButton;

        internal bool Changed => RecoveredName != null || !string.Equals(Document.DocumentText, SavedText, StringComparison.Ordinal);
        internal string Name => NameWithNumber(UntitledNumber);
        internal string NameWithNumber(int number) => Path == null ? RecoveredName ??
            (number == 1 ? "未命名" : $"未命名 {number}") : System.IO.Path.GetFileName(Path);
        internal bool EmptyUntitled => Path == null && Document.TextLength == 0 && !Changed && !Composing;
    }

    private readonly List<DraftTab> draftTabs = new();
    private IReadOnlyList<TypingWindow> draftWindows = Array.Empty<TypingWindow>();
    private Func<TypingWindow, Point?, TypingWindow> createDraftWindow;
    private IEnumerable<TypingWindow> OtherDraftWindows =>
        draftWindows.Where(window => window != this && !window.IsDisposed && !window.Disposing);

    internal void AttachDraftWindows(IReadOnlyList<TypingWindow> windows, Func<TypingWindow, Point?, TypingWindow> create)
    {
        draftWindows = windows;
        createDraftWindow = create;
    }

    private void NewDraftWindow()
    {
        FlushConfirmation();
        createDraftWindow(this, null);
    }

    // Park a live session only when a page has unfinished input. Ordinary
    // document switches reuse the idle session, even with many open files.
    private sealed record TabInput(RimeLab Current, InputSegment[] Segments, int Index, bool English,
        string Prefix, SyllableTabState Position, bool Expanded, bool Long, bool Suspended, string Correction,
        string Mode, double? Milliseconds, bool Refining) : IDisposable
    {
        internal RimeLab Primary => Segments.Length == 0 ? Current : Segments[0].Session;

        public void Dispose()
        {
            if (Segments.Length == 0) Current.Dispose();
            else foreach (var part in Segments) part.Session.Dispose();
        }
    }

    private bool HasDraftInput => HasComposition || draftTabs.Exists(page => page.Pending != null);

    private bool SwitchDraftInput(DraftTab next)
    {
        FlushConfirmation();
        var saved = next?.Pending;
        bool keep = HasComposition;
        var replacement = saved?.Current ?? (keep ? NewInputSession() : lab);
        if (keep)
            activeDraftTab.Pending = new(lab, inputSegments.ToArray(), segmentIndex, enteringEnglish, selectedPreeditPrefix,
                syllableTab, draftShowAllCandidates, draftLongComposition, modelSuspended, correction, checkedMode, checkedMs,
                requestPending || draftCandidateRequest != null);
        popup.Hide();
        CancelDraftCandidateRequest();
        InvalidateRanking();
        draftCandidateKeys = "";
        draftCompositionId = null;
        draftCompositionScope = default;
        draftSubmittedSyllables = 0;
        // GotFocus resumes a composition hidden by F6 when the new editor
        // actually receives focus. An inactive window must keep its popup hidden.
        if (next != null) next.Pending = null;
        var idle = lab;
        lab = replacement;
        inputSegments.Clear();
        if (saved != null) inputSegments.AddRange(saved.Segments);
        segmentRevision++;
        segmentIndex = saved?.Index ?? 0;
        enteringEnglish = saved?.English ?? false;
        selectedPreeditPrefix = saved?.Prefix ?? "";
        syllableTab = saved?.Position ?? SyllableTabState.None;
        draftShowAllCandidates = saved?.Expanded ?? false;
        draftLongComposition = saved?.Long ?? false;
        modelSuspended = saved?.Suspended ?? false;
        correction = saved?.Correction;
        checkedMode = saved?.Mode;
        checkedMs = saved?.Milliseconds;
        if (idle != replacement)
        {
            foreach (var page in draftTabs)
                page.Session.Learning?.AttachInputSession(page.Pending?.Primary ?? saved?.Primary ?? lab);
            if (!keep) idle.Dispose();
        }
        return saved?.Refining == true && !modelSuspended;
    }

    private DraftTab activeDraftTab;
    private Panel draftTabsStrip;
    private DraftScrollFrame draftTabsViewport;
    private FlowLayoutPanel draftTabsFlow;
    private DraftCommandButton addDraftTab;
    private bool sizingDraftTabs;
    private (Point Screen, int Time)? draftTabMouseActivation;
    private DraftToolTip draftTabPathTip;
    private Timer draftTabPathDelay;
    private DraftTab draftTabPathTarget;

    [DllImport("user32.dll")]
    private static extern int GetMessageTime();

    private sealed class DraftTabStrip : Panel
    {
        // Compose the tab panels and their buttons together while their sizes change.
        // Limit this to the strip so native text scrolling stays independent.
        protected override CreateParams CreateParams
        {
            get
            {
                const int WsExComposited = 0x02000000;
                var parameters = base.CreateParams;
                parameters.ExStyle |= WsExComposited;
                return parameters;
            }
        }
    }

    // The held tab follows the pointer. Only its gap in the row snaps to
    // a slot. Keep the actual controls still for hit testing and cancellation.
    private sealed class DraftTabDropMark : Control
    {
        private readonly TypingWindow window;
        private readonly string title;
        private readonly int tabWidth;
        private readonly double grip;
        private readonly Timer slide = new() { Interval = 15 };
        private const int SlideMs = 90;
        private long slideStart;
        private double fromSlot, fromOffset;
        private int rowOffset;
        internal int Slot { get; private set; } = -1;
        internal Rectangle Landing { get; private set; }
        internal Rectangle Held { get; private set; }

        internal DraftTabDropMark(TypingWindow window, DraftTab incoming, int grabX)
        {
            this.window = window;
            int number = window.DraftDropNumber(incoming);
            title = number == incoming.UntitledNumber ? incoming.SelectButton.Text :
                incoming.NameWithNumber(number) + (incoming.Changed ? " •" : "");
            Font = window.activeDraftTab.SelectButton.Font;
            tabWidth = window.DraftTabWidth(title, Font);
            var padding = incoming.SelectButton.Padding;
            grip = Math.Clamp((double)(grabX - padding.Left) /
                Math.Max(1, incoming.View.Width - padding.Horizontal), 0, 1);
            SetStyle(ControlStyles.Selectable, false);
            DoubleBuffered = true;
            TabStop = false;
            Enabled = false;
            var theme = DraftPalette.Current;
            BackColor = SystemInformation.HighContrast ? SystemColors.Window :
                DraftPalette.Blend(theme.TabStrip, theme.LocalSignal, theme.IsDark ? 0.10 : 0.12);
            slide.Tick += (_, _) =>
            {
                if (Environment.TickCount64 - slideStart >= SlideMs) slide.Stop();
                Invalidate();
            };
        }

        // Animate only the space made by neighbours. Reversing direction
        // starts at the current visual position, never the previous goal.
        private (double slot, double offset) CurrentGap()
        {
            if (!slide.Enabled) return (Slot, rowOffset);
            double remaining = Math.Max(0, 1 - (Environment.TickCount64 - slideStart) / (double)SlideMs);
            double weight = remaining * remaining;
            return (Slot + (fromSlot - Slot) * weight, rowOffset + (fromOffset - rowOffset) * weight);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) slide.Dispose();
            base.Dispose(disposing);
        }

        internal void Position(int pointerX)
        {
            var tabs = window.draftTabs;
            var size = new Size(window.draftTabsStrip.Width, tabs[0].View.Height);
            int gap = window.DraftPopupPixels(4);
            int limit = size.Width - window.addDraftTab.Width;
            int width = Math.Min(tabWidth, Math.Max(1, limit - 2 * gap));
            int end = LeftOf(tabs[^1]) + LabelWidth(tabs[^1]) + gap;
            int maxLeft = Math.Max(gap, Math.Min(end, limit - width - gap));
            int minLeft = Math.Clamp(LeftOf(tabs[0]), gap, maxLeft);
            int left = pointerX - (int)Math.Round(grip * width);
            // In the receiver the live row has no placeholder. The leading
            // edge crosses the same neighbour midpoints in both directions.
            int index = 0;
            while (index < tabs.Count && left >= LeftOf(tabs[index]) + (LabelWidth(tabs[index]) + gap) / 2)
                index++;
            if (pointerX >= end) index = tabs.Count;
            int x = index < tabs.Count ? LeftOf(tabs[index]) : end;
            var landing = new Rectangle(Math.Clamp(x, gap, maxLeft), gap, width, Math.Max(1, size.Height - 2 * gap));
            var held = new Rectangle(Math.Clamp(left, minLeft, maxLeft), gap, width, landing.Height);
            int offset = landing.Left - x;
            bool reorder = Slot != index || Size != size || Landing != landing || rowOffset != offset;
            if (!reorder && Held == held) return;
            if (reorder)
            {
                if (Slot >= 0 && size == Size && !SystemInformation.HighContrast && SystemInformation.IsMenuAnimationEnabled)
                {
                    (fromSlot, fromOffset) = CurrentGap();
                    slideStart = Environment.TickCount64;
                    slide.Start();
                }
                else slide.Stop();
            }
            var previous = Held;
            rowOffset = offset;
            Slot = index;
            Landing = landing;
            Held = held;
            Size = size;
            if (Parent == null)
            {
                window.HideDraftTabPath();
                window.draftTabsStrip.Controls.Add(this);
                BringToFront();
            }
            if (reorder || slide.Enabled) Invalidate();
            else Invalidate(Rectangle.Union(previous, held));
        }

        private static int LeftOf(DraftTab tab) => tab.View.Left + tab.SelectButton.Padding.Left;
        private static int LabelWidth(DraftTab tab) => tab.View.Width - tab.SelectButton.Padding.Horizontal;

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var theme = DraftPalette.Current;
            bool contrast = SystemInformation.HighContrast;
            var tabs = window.draftTabs;
            int gap = window.DraftPopupPixels(4);
            int limit = Width - window.addDraftTab.Width;
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
            using var ink = new SolidBrush(contrast ? SystemColors.WindowText : theme.SecondaryInk);
            var (slot, offset) = CurrentGap();
            for (int i = 0; i < tabs.Count; i++)
            {
                var tab = tabs[i];
                double shift = Math.Clamp(i + 1 - slot, 0, 1) * (Held.Width + gap);
                int x = LeftOf(tab) + (int)Math.Round(offset + shift);
                if (x >= limit) break;
                Label(tab.SelectButton.Text, x, LabelWidth(tab));
            }

            // Follow the receiver's DPI, corner radius and active-tab underline.
            float unit = window.DeviceDpi / 96f * window.DraftUiScale;
            var face = RectangleF.Inflate(Held, -unit, -unit);
            if (face.Width <= 0 || face.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var shape = DraftChromeShape(face, 6 * unit);
            using var fill = new SolidBrush(contrast ? SystemColors.Highlight :
                DraftPalette.Blend(theme.Selected, theme.LocalSignal, theme.IsDark ? 0.24 : 0.18));
            g.FillPath(fill, shape);
            ink.Color = contrast ? SystemColors.HighlightText : theme.SelectedInk;
            Label(title, Held.Left, Held.Width);
            float center = Held.Left + Held.Width / 2f, y = face.Bottom - 2 * unit;
            using var pen = new Pen(contrast ? SystemColors.HighlightText : theme.LocalSignal, 2 * unit)
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
            float half = Math.Min(8 * unit, face.Width / 4);
            g.DrawLine(pen, center - half, y, center + half, y);
            int plus = Math.Min(limit, LeftOf(tabs[^1]) + LabelWidth(tabs[^1]) + Held.Width + 3 * gap + (int)Math.Round(offset));
            if (plus < e.ClipRectangle.Right)
            {
                g.TranslateTransform(plus, 0);
                window.addDraftTab.PaintFace(g);
            }

            void Label(string text, int left, int width)
            {
                if (left >= e.ClipRectangle.Right || left + width <= e.ClipRectangle.Left) return;
                int visibleLeft = Math.Max(0, left);
                int visibleWidth = Math.Min(left + width, limit) - visibleLeft;
                if (visibleWidth < width && visibleWidth < window.DraftPopupPixels(48)) return;
                var bounds = new RectangleF(visibleLeft + gap, 0, visibleWidth - gap * 2, Height);
                if (bounds.Width > 0) g.DrawString(text, Font, ink, bounds, format);
            }
        }
    }

    private void InitializeDraftTabs()
    {
        draftTabPathTip = new DraftToolTip { AutoPopDelay = 4000 };
        draftTabPathDelay = new Timer { Interval = 600 };
        draftTabPathDelay.Tick += (_, _) =>
        {
            draftTabPathDelay.Stop();
            var tab = draftTabPathTarget;
            if (tab?.Path == null || !tab.SelectButton.Visible || !ContainsFocus) return;
            var button = tab.SelectButton;
            draftTabPathTip.Show(tab.Path, button, button.Padding.Left, button.Height + DraftPopupPixels(2),
                draftTabPathTip.AutoPopDelay);
        };
        Deactivate += (_, _) =>
        {
            EndDraftTabDrag();
            draftTabMouseActivation = null;
            HideDraftTabPath();
        };
        Disposed += (_, _) =>
        {
            draftTabPathDelay.Dispose();
            draftTabPathTip.Dispose();
        };
        Color background = DraftPalette.Current.TabStrip;
        draftTabsStrip = new DraftTabStrip { BackColor = background, Margin = Padding.Empty };
        draftTabsFlow = new FlowLayoutPanel
        {
            AutoScroll = true, WrapContents = false, BackColor = background,
            Margin = Padding.Empty, AccessibleName = "文档标签页"
        };
        draftTabsFlow.Scroll += (_, _) => HideDraftTabPath();
        addDraftTab = DraftCommand("＋", "新建标签页（Ctrl+T）");
        addDraftTab.Dock = DockStyle.None;
        addDraftTab.Click += (_, _) => NewDraftFile();
        draftTabsViewport = new DraftScrollFrame(draftTabsFlow, horizontal: true, vertical: false);
        draftTabsStrip.Controls.Add(draftTabsViewport);
        draftTabsStrip.Controls.Add(addDraftTab);
        draftChrome.HostTabStrip(draftTabsStrip);
        draftTabsStrip.Resize += (_, _) => SizeDraftTabs();
        DpiChanged += (_, _) => SizeDraftTabs();

        AddDraftTabButton(activeDraftTab);
        UpdateDraftTabTitle(activeDraftTab);
    }

    private DraftTab OpenDraftTab(string path, DraftTextFile file, bool reuseEmptyTab = false)
    {
        FlushConfirmation();
        if ((path != null || reuseEmptyTab) && draftTabs.Count == 1 && activeDraftTab.EmptyUntitled && !activeDraftTab.Document.CanUndo)
        {
            LoadDraftTab(activeDraftTab, path, file);
            openTabs?.Save();
            return activeDraftTab;
        }

        var document = new TrialDocumentEditor
        {
            Dock = DockStyle.Fill, Font = DraftEditor.Font, Margin = DraftEditor.Margin, ImeMode = ImeMode.Disable,
            BackColor = TrialDocumentEditor.Paper, ForeColor = TrialDocumentEditor.Ink, AccessibleName = "笔记正文",
            RequestContextMenu = DraftEditor.RequestContextMenu, Visible = false
        };
        int untitledNumber = 1;
        if (path == null)
        {
            var usedNumbers = draftTabs.Where(tab => tab.Path == null).Select(tab => tab.UntitledNumber).ToHashSet();
            while (usedNumbers.Contains(untitledNumber)) untitledNumber++;
        }
        var tab = new DraftTab(this, document, new TrialDraftSession(), untitledNumber);
        LoadDraftTab(tab, path, file);
        BindDraftEditor(tab);
        BindEditorInput(tab);
        BindDraftInlineEditor(tab);
        BindDraftCharacterCount(tab);
        AddDraftTabButton(tab);
        ActivateDraftTab(tab);
        return tab;
    }

    private void LoadDraftTab(DraftTab tab, string path, DraftTextFile file)
    {
        tab.Document.ImageLibrary = draftImages;
        RegisterDraftImages(path, file.Text);
        tab.Path = path;
        tab.Encoding = file.Encoding;
        tab.NewLine = file.NewLine;
        tab.Digest = file.Digest;
        // A reused empty tab already has a TextChanged handler.
        tab.LoadingFile = true;
        try { tab.Document.DocumentText = file.Text; }
        finally { tab.LoadingFile = false; }
        tab.Session.Update(tab.Document.DocumentText);
        tab.SavedText = tab.Document.DocumentText;
        tab.Document.ClearUndo();
        tab.Document.SetSourceSelection(0, 0);
        tab.SkipAutoReview = false;
        if (applicationHost?.HasApplicationFiles == true || tab.ApplicationFile) BindLinkedFile(tab, file);
        if (tab == activeDraftTab)
        {
            RefreshDraftFileTitle();
            SetDraftStatus();
            QueueDraftChrome();
        }
    }

    private void ActivateDraftTab(DraftTab tab)
    {
        EndDraftTabDrag();
        draftTabMouseActivation = null;
        HideDraftTabPath();
        if (tab == null || tab == activeDraftTab) { editor.Focus(); return; }
        ApplyPendingDraftZoom();
        FlushConfirmation();
        DraftTab previous = activeDraftTab;
        SaveDraftsOnLeave();
        bool resumePrediction = SwitchDraftInput(tab);
        previous.Viewport = previous.Document.GetViewport();
        draftInlineBar.Hide();
        draftInlineSelection = default;
        draftMenu?.Close();
        draftBodyMenu?.Close();
        draftParagraphMenu?.Close();
        HideDraftReviewMarkers();
        HideDraftListControls();
        draftChrome.ClearCopyFeedback();
        ClearDraftNotice();
        previous.Document.Hide();

        activeDraftTab = tab;
        editor = tab.Document;
        draft = tab.Session;
        popup.SetEditor(tab.Document);
        draftChrome.HostDocument(tab.Document);
        tab.Document.SetDraftUiZoom(DraftUiScale);
        tab.Document.Show();
        tab.Document.BringToFront();
        tab.Document.ApplyCurrentTheme();
        if (tab.ApplicationFile) OnLinkedTabActivated(this, EventArgs.Empty);
        BackColor = tab.Document.BackColor;
        draftChrome.SetSourceLines(!tab.Document.IsRendered, Array.Empty<(int Line, int EditorY)>());

        UpdateDraftTabTitle(previous);
        RefreshDraftFileTitle();
        RefreshDraftCharacterCount();
        SetDraftStatus();
        editor.Focus();
        tab.Document.RestoreViewport(tab.Viewport);
        draftTabsFlow.ScrollControlIntoView(tab.View);
        QueueDraftChrome();
        RefreshComposition();
        if (resumePrediction) EnqueueRefinement();
        ApplyDraftReplies();
        openTabs?.Save();
    }

    private void HideDraftTabPath()
    {
        if (draftTabPathTarget == null) return;
        draftTabPathDelay.Stop();
        var button = draftTabPathTarget.SelectButton;
        draftTabPathTarget = null;
        if (button.IsHandleCreated) draftTabPathTip.Hide(button);
    }

    private static bool IsDraftTabDoubleClick((Point Screen, int Time) first, Point second, int time)
    {
        // Message timestamps wrap. Use time on the input queue even if a large file slowed the switch.
        Size size = SystemInformation.DoubleClickSize;
        return unchecked((uint)(time - first.Time)) <= SystemInformation.DoubleClickTime &&
            Math.Abs(first.Screen.X - second.X) * 2 <= size.Width &&
            Math.Abs(first.Screen.Y - second.Y) * 2 <= size.Height;
    }

    private void AddDraftTabButton(DraftTab tab)
    {
        tab.View = new Panel { BackColor = DraftPalette.Current.TabStrip, Cursor = Cursors.Hand };
        tab.SelectButton = new DraftCommandButton { Dock = DockStyle.Fill, Margin = Padding.Empty };
        tab.CloseButton = new DraftCommandButton
        {
            Text = "×", IconKind = DraftCommandIcon.TabClose, Margin = Padding.Empty,
            TabStop = false, TabPeer = tab.SelectButton
        };
        BindDraftTabButtons(tab);
        draftTabs.Add(tab);
        draftTabsFlow.Controls.Add(tab.View);
        UpdateDraftTabTitle(tab);
    }

    private static void BindDraftTabButtons(DraftTab tab)
    {
        tab.SelectButton.TabPeer = tab.CloseButton;
        tab.SelectButton.GotFocus += (_, _) => tab.Owner.draftTabsFlow.ScrollControlIntoView(tab.View);
        tab.SelectButton.MouseEnter += (_, _) =>
        {
            tab.Owner.HideDraftTabPath();
            if (tab.Owner.draftTabDrag != null || tab.Path == null) return;
            tab.Owner.draftTabPathTarget = tab;
            tab.Owner.draftTabPathDelay.Start();
        };
        tab.SelectButton.MouseLeave += (_, _) => { if (tab.Owner.draftTabPathTarget == tab) tab.Owner.HideDraftTabPath(); };
        BindDraftTabDrag(tab);
        tab.CloseButton.MouseEnter += (_, _) => tab.Owner.HideDraftTabPath();
        tab.SelectButton.Click += (_, e) =>
        {
            if (tab.Owner.draftTabDrag != null) return;
            // Activation may scroll the strip and put a different HWND under the pointer.
            (Point Screen, int Time)? click = tab != tab.Owner.activeDraftTab && e is MouseEventArgs { Button: MouseButtons.Left } mouse
                ? (tab.SelectButton.PointToScreen(mouse.Location), GetMessageTime()) : null;
            tab.Owner.ActivateDraftTab(tab);
            tab.Owner.draftTabMouseActivation = click;
        };
        tab.CloseButton.Click += (_, e) =>
        {
            if (tab != tab.Owner.activeDraftTab) return;
            var first = tab.Owner.draftTabMouseActivation;
            tab.Owner.draftTabMouseActivation = null;
            if (first.HasValue && e is MouseEventArgs { Button: MouseButtons.Left } mouse &&
                IsDraftTabDoubleClick(first.Value, tab.CloseButton.PointToScreen(mouse.Location), GetMessageTime()))
            {
                tab.Owner.editor.Focus();
                return;
            }
            tab.Owner.CloseDraftTab(tab);
        };
        tab.View.Controls.Add(tab.CloseButton);
        tab.View.Controls.Add(tab.SelectButton);
        tab.Document.TextChanged += (_, _) =>
        {
            if (!tab.LoadingFile) tab.Owner.QueueDraftSave();
            if (tab == tab.Owner.activeDraftTab) tab.Owner.RefreshDraftFileTitle();
        };
    }

    private void UpdateDraftTabTitle(DraftTab tab)
    {
        if (tab?.SelectButton == null) return;
        string label = tab.Changed ? tab.Name + " •" : tab.Name;
        bool resized = tab.SelectButton.Text != label;
        bool active = tab == activeDraftTab;
        tab.SelectButton.Text = label;
        tab.SelectButton.Selected = active;
        tab.CloseButton.Visible = active;
        tab.SelectButton.AccessibleName = label;
        if (tab == draftTabPathTarget && tab.SelectButton.AccessibleDescription != tab.Path) HideDraftTabPath();
        tab.SelectButton.AccessibleDescription = tab.Path;
        tab.CloseButton.AccessibleName = "关闭 " + tab.Name;
        if (resized) SizeDraftTabs();
    }

    private void SizeDraftTabs()
    {
        if (draftTabsStrip == null || sizingDraftTabs) return;
        EndDraftTabDrag();
        HideDraftTabPath();
        sizingDraftTabs = true;
        draftTabsFlow.SuspendLayout();
        try { ArrangeDraftTabs(); }
        finally
        {
            draftTabsFlow.ResumeLayout(true);
            sizingDraftTabs = false;
        }
    }

    private int DraftTabWidth(string text, Font font) => Math.Clamp(TextRenderer.MeasureText(text, font).Width +
        DraftPopupPixels(34), DraftPopupPixels(86), DraftPopupPixels(202));

    private void ArrangeDraftTabs()
    {
        int height = DraftPopupPixels(27);
        int gap = DraftPopupPixels(4);
        int stripWidth = draftTabsStrip.ClientSize.Width;
        int buttonWidth = Math.Min(DraftPopupPixels(34), stripWidth);
        int closeWidth = height;
        // Give every pixel of the row to a button. Keep the spacing inside its
        // painted content, splitting the gap between adjacent hit targets.
        int rowHeight = height + gap * 2;
        int totalWidth = 0;
        for (int i = 0; i < draftTabs.Count; i++)
        {
            DraftTab tab = draftTabs[i];
            tab.View.TabIndex = i;
            int width = DraftTabWidth(tab.SelectButton.Text, tab.SelectButton.Font);
            int left = i == 0 ? DraftPopupPixels(10) : gap / 2;
            int right = i == draftTabs.Count - 1 ? 2 * gap : gap - gap / 2;
            tab.View.Margin = Padding.Empty;
            tab.View.Size = new Size(left + width + right, rowHeight);
            tab.SelectButton.Padding = new Padding(left, gap, right, gap);
            tab.SelectButton.TabCloseSpace = closeWidth - DraftPopupPixels(5);
            tab.CloseButton.SetBounds(left + width - closeWidth, gap, closeWidth, height);
            totalWidth += tab.View.Width;
        }
        int flowWidth = Math.Min(totalWidth, stripWidth - buttonWidth);
        int stripHeight = rowHeight + (flowWidth < totalWidth ? DraftScrollFrame.HorizontalBarHeight(DeviceDpi) : 0);
        draftTabsViewport.SetBounds(0, 0, flowWidth, stripHeight);
        addDraftTab.Padding = new Padding(0, gap, 0, gap);
        addDraftTab.SetBounds(flowWidth, 0, buttonWidth, rowHeight);
        draftTabsStrip.Height = stripHeight;
    }

    private void ApplyDraftTabTheme()
    {
        if (draftTabsStrip == null) return;
        Color background = DraftPalette.Current.TabStrip;
        draftTabsStrip.BackColor = draftTabsFlow.BackColor = background;
        foreach (DraftTab tab in draftTabs) tab.View.BackColor = background;
    }

    private bool TryDraftTabShortcut(Keys keys)
    {
        switch (keys)
        {
            case Keys.Control | Keys.N when createDraftWindow != null: NewDraftWindow(); return true;
            case Keys.Control | Keys.T: NewDraftFile(); return true;
            case Keys.Control | Keys.W: CloseDraftTab(activeDraftTab); return true;
            case Keys.Control | Keys.Tab: MoveDraftTab(1); return true;
            case Keys.Control | Keys.Shift | Keys.Tab: MoveDraftTab(-1); return true;
            default: return false;
        }
    }

    private void MoveDraftTab(int step)
    {
        if (draftTabs.Count < 2) return;
        int index = (draftTabs.IndexOf(activeDraftTab) + step + draftTabs.Count) % draftTabs.Count;
        ActivateDraftTab(draftTabs[index]);
    }

    private void CloseDraftTab(DraftTab tab)
    {
        if (tab == null || !draftTabs.Contains(tab)) return;
        if (draftTabs.Count == 1)
        {
            closingFinalTab = true;
            try { Close(); }
            finally { closingFinalTab = false; }
            return;
        }
        draftFileDialogDepth++;
        try { CloseDraftTabCore(tab); }
        finally { draftFileDialogDepth--; }
    }

    private void CloseDraftTabCore(DraftTab tab)
    {
        if (draftTabs.Count <= 1) return;
        HideDraftTabPath();
        DraftTab previous = activeDraftTab;
        if (tab == activeDraftTab || tab.Changed || tab.Composing)
        {
            ActivateDraftTab(tab);
            if (!ConfirmCloseDraftDocument())
            {
                if (!tab.Composing) ActivateDraftTab(previous);
                return;
            }
        }
        int index = draftTabs.IndexOf(tab);
        if (tab == activeDraftTab)
        {
            ActivateDraftTab(draftTabs[index == draftTabs.Count - 1 ? index - 1 : index + 1]);
        }
        draftTabs.Remove(tab);
        ReleaseDraftImages(tab);
        if (!RemoveDraftRecovery(tab)) SetDraftStatus("无法清理草稿恢复记录");
        if (draftTabs.Any(other => other.RecoveryFile != null)) QueueDraftSave();
        tab.Session.Dispose();
        tab.Pending?.Dispose();
        tab.Replies.Clear();
        tab.View.Dispose();
        tab.Document.Dispose();
        SizeDraftTabs();
        RefreshDraftFileTitle();
        openTabs?.Save();
    }

    private bool closingFinalTab;

    private bool ConfirmCloseDraftTabs()
    {
        FlushConfirmation();
        if (draftTabs.Find(page => page.Composing) is { } unfinished)
        {
            ActivateDraftTab(unfinished);
            SetDraftStatus("还有未确认的输入");
            return false;
        }
        DraftTab previous = activeDraftTab;
        foreach (DraftTab tab in draftTabs.Where(tab => tab.Changed))
        {
            ActivateDraftTab(tab);
            if (ConfirmCloseDraftDocument()) continue;
            ActivateDraftTab(previous);
            return false;
        }
        if (activeDraftTab != previous) ActivateDraftTab(previous);
        return true;
    }

    private void DisposeDraftTabs()
    {
        foreach (DraftTab tab in draftTabs)
        {
            tab.Session.Dispose();
            tab.Pending?.Dispose();
            tab.Pending = null;
            tab.Replies.Clear();
        }
    }
}
