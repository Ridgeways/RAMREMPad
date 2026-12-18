using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed class DraftTab(TrialDocumentEditor document, TrialDraftSession session, int number)
    {
        internal TrialDocumentEditor Document { get; } = document;
        internal TrialDraftSession Session { get; } = session;
        internal List<DraftReply> Replies { get; } = new();
        internal bool ExpandedSelection;
        internal DraftProofreadPlan Proofread;
        internal int UntitledNumber { get; } = number;
        internal bool LoadingFile;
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
        internal List<DraftCloudNotice> CloudNotices { get; } = new();
        internal long ReadCloudNotice;
        internal Panel View;
        internal DraftCommandButton SelectButton;
        internal DraftCommandButton CloseButton;

        internal bool Changed => RecoveredName != null || !string.Equals(Document.DocumentText, SavedText, StringComparison.Ordinal);
        internal string Name => Path == null ? RecoveredName ?? (UntitledNumber == 1 ? "未命名" : $"未命名 {UntitledNumber}") : System.IO.Path.GetFileName(Path);
        internal bool EmptyUntitled => Path == null && Document.TextLength == 0 && !Changed;
    }

    private readonly List<DraftTab> draftTabs = new();
    private IReadOnlyList<TypingWindow> draftWindows = Array.Empty<TypingWindow>();
    private Action<TypingWindow> createDraftWindow;
    private IEnumerable<TypingWindow> OtherDraftWindows =>
        draftWindows.Where(window => window != this && !window.IsDisposed && !window.Disposing);

    internal void AttachDraftWindows(IReadOnlyList<TypingWindow> windows, Action<TypingWindow> create)
    {
        draftWindows = windows;
        createDraftWindow = create;
    }

    private void NewDraftWindow()
    {
        FinishDraftComposition();
        createDraftWindow(this);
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

        activeDraftTab = new DraftTab(DraftEditor, draft, 1);
        AddDraftTabButton(activeDraftTab);
        UpdateDraftTabTitle(activeDraftTab);
    }

    private DraftTab OpenDraftTab(string path, DraftTextFile file, bool reuseEmptyTab = false)
    {
        FinishDraftComposition();
        if ((path != null || reuseEmptyTab) && draftTabs.Count == 1 && activeDraftTab.EmptyUntitled && !activeDraftTab.Document.CanUndo)
        {
            LoadDraftTab(activeDraftTab, path, file);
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
        var tab = new DraftTab(document, new TrialDraftSession(), untitledNumber);
        LoadDraftTab(tab, path, file);
        BindDraftEditor(document);
        BindEditorInput(document);
        BindDraftInlineEditor(document);
        BindDraftCharacterCount(document);
        AddDraftTabButton(tab);
        ActivateDraftTab(tab);
        return tab;
    }

    private void LoadDraftTab(DraftTab tab, string path, DraftTextFile file)
    {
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
        FinishDraftComposition();
        CancelComposition();
        DraftTab previous = activeDraftTab;
        SaveDraftsOnLeave();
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
        ApplyDraftReplies();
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
        tab.SelectButton.TabPeer = tab.CloseButton;
        tab.SelectButton.GotFocus += (_, _) => draftTabsFlow.ScrollControlIntoView(tab.View);
        tab.SelectButton.MouseEnter += (_, _) =>
        {
            HideDraftTabPath();
            if (draftTabDrag != null || tab.Path == null) return;
            draftTabPathTarget = tab;
            draftTabPathDelay.Start();
        };
        tab.SelectButton.MouseLeave += (_, _) => { if (draftTabPathTarget == tab) HideDraftTabPath(); };
        BindDraftTabDrag(tab);
        tab.CloseButton.MouseEnter += (_, _) => HideDraftTabPath();
        tab.SelectButton.Click += (_, e) =>
        {
            if (draftTabDrag != null) return;
            // Activation may scroll the strip and put a different HWND under the pointer.
            (Point Screen, int Time)? click = tab != activeDraftTab && e is MouseEventArgs { Button: MouseButtons.Left } mouse
                ? (tab.SelectButton.PointToScreen(mouse.Location), GetMessageTime()) : null;
            ActivateDraftTab(tab);
            draftTabMouseActivation = click;
        };
        tab.CloseButton.Click += (_, e) =>
        {
            if (tab != activeDraftTab) return;
            var first = draftTabMouseActivation;
            draftTabMouseActivation = null;
            if (first.HasValue && e is MouseEventArgs { Button: MouseButtons.Left } mouse &&
                IsDraftTabDoubleClick(first.Value, tab.CloseButton.PointToScreen(mouse.Location), GetMessageTime()))
            {
                editor.Focus();
                return;
            }
            CloseDraftTab(tab);
        };
        tab.View.Controls.Add(tab.CloseButton);
        tab.View.Controls.Add(tab.SelectButton);
        draftTabs.Add(tab);
        draftTabsFlow.Controls.Add(tab.View);
        tab.Document.TextChanged += (_, _) =>
        {
            if (!tab.LoadingFile) QueueDraftSave();
            if (tab == activeDraftTab) RefreshDraftFileTitle();
        };
        UpdateDraftTabTitle(tab);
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
            int label = TextRenderer.MeasureText(tab.SelectButton.Text, tab.SelectButton.Font).Width;
            int width = Math.Clamp(label + DraftPopupPixels(34), DraftPopupPixels(86), DraftPopupPixels(202));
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
        draftFileDialogDepth++;
        try { CloseDraftTabCore(tab); }
        finally { draftFileDialogDepth--; }
    }

    private void CloseDraftTabCore(DraftTab tab)
    {
        HideDraftTabPath();
        DraftTab previous = activeDraftTab;
        if (tab == activeDraftTab || tab.Changed)
        {
            ActivateDraftTab(tab);
            if (!ConfirmCloseDraftDocument())
            {
                ActivateDraftTab(previous);
                return;
            }
        }
        int index = draftTabs.IndexOf(tab);
        if (tab == activeDraftTab)
        {
            if (draftTabs.Count == 1) NewDraftFile();
            else ActivateDraftTab(draftTabs[index == draftTabs.Count - 1 ? index - 1 : index + 1]);
        }
        draftTabs.Remove(tab);
        if (!RemoveDraftRecovery(tab)) SetDraftStatus("无法清理草稿恢复记录");
        if (draftTabs.Any(other => other.RecoveryFile != null)) QueueDraftSave();
        tab.Session.Dispose();
        tab.Replies.Clear();
        tab.View.Dispose();
        tab.Document.Dispose();
        SizeDraftTabs();
        RefreshDraftFileTitle();
    }

    private bool ConfirmCloseDraftTabs()
    {
        FinishDraftComposition();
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
            tab.Replies.Clear();
        }
    }
}
