using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed class DraftTab(TrialDocumentEditor document, TrialDraftSession session, int number)
    {
        internal TrialDocumentEditor Document { get; } = document;
        internal TrialDraftSession Session { get; } = session;
        internal List<DraftReply> Replies { get; } = new();
        internal int UntitledNumber { get; } = number;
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
        Color background = DraftPalette.Current.TabStrip;
        draftTabsStrip = new DraftTabStrip { BackColor = background, Margin = Padding.Empty };
        draftTabsFlow = new FlowLayoutPanel
        {
            AutoScroll = true, WrapContents = false, BackColor = background,
            Margin = Padding.Empty, AccessibleName = "文档标签页"
        };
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
        tab.Document.DocumentText = file.Text;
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
        if (tab == null || tab == activeDraftTab) { editor.Focus(); return; }
        ApplyPendingDraftZoom();
        FinishDraftComposition();
        CancelComposition();
        DraftTab previous = activeDraftTab;
        previous.Viewport = previous.Document.GetViewport();
        draftInlineBar.Hide();
        draftInlineSelection = default;
        draftMenu?.Close();
        draftBodyMenu?.Close();
        draftParagraphMenu?.Close();
        HideDraftReviewMarkers();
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

    private void AddDraftTabButton(DraftTab tab)
    {
        tab.View = new Panel { BackColor = DraftPalette.Current.TabStrip, Cursor = Cursors.Hand };
        tab.SelectButton = DraftCommand("", tab.Name);
        tab.SelectButton.Dock = DockStyle.None;
        tab.CloseButton = DraftCommand("×", "关闭 " + tab.Name);
        tab.CloseButton.Dock = DockStyle.None;
        tab.View.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ActivateDraftTab(tab);
        };
        tab.SelectButton.Click += (_, _) => ActivateDraftTab(tab);
        tab.CloseButton.Click += (_, _) =>
        {
            if (tab == activeDraftTab) CloseDraftTab(tab);
        };
        tab.View.Controls.Add(tab.SelectButton);
        tab.View.Controls.Add(tab.CloseButton);
        draftTabs.Add(tab);
        draftTabsFlow.Controls.Add(tab.View);
        tab.Document.TextChanged += (_, _) =>
        {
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
        tab.CloseButton.AccessibleName = "关闭 " + tab.Name;
        draftTools.SetToolTip(tab.SelectButton, tab.Path ?? tab.Name);
        draftTools.SetToolTip(tab.CloseButton, tab.CloseButton.AccessibleName);
        if (resized) SizeDraftTabs();
    }

    private void SizeDraftTabs()
    {
        if (draftTabsStrip == null || sizingDraftTabs) return;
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
        int closeWidth = DraftPopupPixels(22);
        int closeHeight = Math.Min(height, DraftPopupPixels(22));
        int closeInset = DraftPopupPixels(9);
        int closeGap = DraftPopupPixels(10);
        draftTabsFlow.Padding = new Padding(DraftPopupPixels(10), gap, gap, gap);
        int totalWidth = draftTabsFlow.Padding.Horizontal;
        foreach (DraftTab tab in draftTabs)
        {
            int label = TextRenderer.MeasureText(tab.SelectButton.Text, tab.SelectButton.Font).Width;
            int width = Math.Clamp(label + DraftPopupPixels(52), DraftPopupPixels(116), DraftPopupPixels(212));
            tab.View.Margin = new Padding(0, 0, gap, 0);
            tab.View.Size = new Size(width, height);
            int closeLeft = width - closeInset - closeWidth;
            tab.SelectButton.SetBounds(0, 0, closeLeft - closeGap, height);
            tab.CloseButton.SetBounds(closeLeft, (height - closeHeight) / 2, closeWidth, closeHeight);
            totalWidth += width + tab.View.Margin.Horizontal;
        }
        int flowWidth = Math.Min(totalWidth, stripWidth - buttonWidth);
        int stripHeight = height + 2 * gap + (flowWidth < totalWidth ? DraftScrollFrame.HorizontalBarHeight(DeviceDpi) : 0);
        draftTabsViewport.SetBounds(0, 0, flowWidth, stripHeight);
        addDraftTab.SetBounds(flowWidth, gap, buttonWidth, height);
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
