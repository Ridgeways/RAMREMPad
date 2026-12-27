using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private ContextMenuStrip draftFileMenu;
    private DraftCommandButton draftFileButton;
    private DraftCommandButton draftRenderButton;
    private DraftCommandButton draftSourceButton;
    private DraftCommandButton draftLanguageButton;
    private DraftModelSwitch draftCloudSwitch;
    private DraftCommandButton draftStatus;
    private DraftCommandButton draftScrollToEnd;
    private TableLayoutPanel draftViewStrip;
    private TableLayoutPanel draftFooterBar;
    private Panel draftFooterRule;
    private RowStyle draftFooterRow;
    private Timer draftNoticeTimer;
    private string draftNotice;
    private string draftModelActivity;
    private readonly List<DraftCloudNotice> draftCloudNotices = new();
    private long draftCloudNoticeSequence;
    private long readDraftCloudNotice;

    private sealed record DraftCloudNotice(long Sequence, string Summary, string Detail, bool NoChange = false);

    private void InitializeDraftHeader()
    {
        draftFileButton = DraftCommand("文件", "新建、打开和保存笔记", DraftCommandIcon.File, dropDown: true);
        draftFileButton.Click += (_, _) => ShowDraftFileMenu();
        draftChrome.FileCommandsHost.Controls.Add(draftFileButton);

        var views = new TableLayoutPanel
        {
            ColumnCount = 2, Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(2),
            BackColor = DraftPalette.Current.Segment
        };
        views.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        views.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        draftRenderButton = DraftCommand("渲染", "切换到渲染视图（Ctrl+E）");
        draftSourceButton = DraftCommand("源码", "切换到源码视图（Ctrl+E）");
        draftRenderButton.Click += (_, _) => SelectDraftView(rendered: true);
        draftSourceButton.Click += (_, _) => SelectDraftView(rendered: false);
        views.Controls.Add(draftRenderButton, 0, 0);
        views.Controls.Add(draftSourceButton, 1, 0);
        draftChrome.ViewCommandsHost.Controls.Add(views);
        draftViewStrip = views;
        Shown += (_, _) =>
        {
            SizeDraftChrome();
            ApplyDraftCaptionColors(Handle);
        };
        DpiChanged += (_, _) => Post(SizeDraftChrome);
    }

    private void SelectDraftView(bool rendered)
    {
        FlushConfirmation();
        if (DraftEditor.IsRendered != rendered)
        {
            if (!HasComposition) ToggleDraftView();
            else SetDraftStatus("上屏后可切换视图");
        }
        editor.Focus();
    }

    private Control DraftStatusBar()
    {
        var footer = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = TrialDocumentEditor.Chrome };
        var bar = new DraftFooterBar
        {
            Dock = DockStyle.Fill, ColumnCount = 7, Padding = new Padding(12, 3, 6, 2), Margin = Padding.Empty
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 53));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));

        draftLanguageButton = DraftCommand("中文", "切换中英文（单按 Shift）");
        draftLanguageButton.Footer = true;
        draftLanguageButton.Margin = new Padding(0, 0, 5, 0);
        draftLanguageButton.Click += (_, _) => { ToggleDraftInputMode(); editor.Focus(); };
        bar.Controls.Add(draftLanguageButton, 0, 0);

        enableModel.Text = "本地预测";
        enableModel.AccessibleName = enableModel.Text;
        if (enableModel is DraftModelSwitch localSwitch) localSwitch.Footer = true;
        enableModel.AutoCheck = false;
        enableModel.Click += (_, _) =>
        {
            if (!enableModel.Checked && optionalDraftModel && draftCandidateDecoder == null)
            {
                EditDraftModelSettings(candidate: true, enableAfterSave: true);
                return;
            }
            enableModel.Checked = !enableModel.Checked;
            editor.Focus();
        };
        enableModel.Dock = DockStyle.Fill;
        enableModel.Margin = new Padding(3, 0, 12, 0);
        enableModel.Cursor = Cursors.Hand;
        bar.Controls.Add(enableModel, 1, 0);

        status.AutoEllipsis = false;
        status.ForeColor = TrialDocumentEditor.SecondaryInk;
        status.Margin = new Padding(4, 0, 12, 0);
        bar.Controls.Add(status, 2, 0);
        bar.Controls.Add(CreateDraftCharacterCount(), 3, 0);

        draftCloudSwitch = new DraftModelSwitch
        {
            Text = DraftReviewSwitchLabel, AccessibleName = DraftReviewSwitchLabel, AutoCheck = false,
            AutoSize = true, Dock = DockStyle.Fill, Cursor = Cursors.Hand, Footer = true
        };
        draftCloudSwitch.Click += (_, _) => ToggleDraftCloud();
        bar.Controls.Add(draftCloudSwitch, 4, 0);

        draftStatus = new DraftCommandButton
        {
            AccessibleName = "改句与校对", AccessibleRole = AccessibleRole.ButtonDropDown,
            Dock = DockStyle.Fill, Margin = Padding.Empty, QuietCloud = true, Footer = true, Visible = false
        };
        draftStatus.Click += (_, _) => ShowDraftReviewMenu();
        bar.Controls.Add(draftStatus, 5, 0);

        draftScrollToEnd = new DraftCommandButton
        {
            IconKind = DraftCommandIcon.ScrollToEnd, AccessibleName = "到文末",
            Dock = DockStyle.Fill, Margin = Padding.Empty, Visible = false, Footer = true
        };
        draftScrollToEnd.Click += (_, _) =>
        {
            TrialDocumentEditor document = DraftEditor;
            document.Focus();
            document.ScrollWritingViewport(document.WritingScrollMaximum);
            UpdateDraftScrollToEnd();
        };
        bar.Controls.Add(draftScrollToEnd, 6, 0);

        draftFooterBar = bar;
        ApplyDraftCloudShortcuts(draftCloudReviewShortcut, draftCloudUndoShortcut, draftCloudApplyShortcut);
        bar.SizeChanged += (_, _) => SizeDraftFooterContent();
        draftCharacterCount.TextChanged += (_, _) => SizeDraftFooterContent();
        draftStatus.TextChanged += (_, _) => SizeDraftFooterContent();
        footer.Controls.Add(bar);
        draftFooterRule = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = TrialDocumentEditor.Rule };
        footer.Controls.Add(draftFooterRule);
        draftNoticeTimer = new Timer { Interval = 4800 };
        draftNoticeTimer.Tick += (_, _) => ClearDraftNotice();
        SetDraftStatus();
        return footer;
    }

    // A manually configured loopback decoder belongs next to local prediction.
    private void PositionDraftReviewSwitch()
    {
        var bar = draftFooterBar;
        if (bar == null) return;
        int middle = draftCloudSwitch.Cloud ? 2 : 3;
        if (bar.GetColumn(status) == middle) return;
        bar.SuspendLayout();
        try
        {
            bar.SetColumn(draftCloudSwitch, draftCloudSwitch.Cloud ? 4 : 2);
            bar.SetColumn(status, middle);
            bar.SetColumn(draftCharacterCount, middle + 1);
            for (int column = 2; column <= 3; column++)
            {
                bar.ColumnStyles[column].SizeType = column == middle ? SizeType.Percent : SizeType.AutoSize;
                bar.ColumnStyles[column].Width = column == middle ? 100 : 0;
            }
        }
        finally { bar.ResumeLayout(true); }
    }

    private void SizeDraftChrome()
    {
        int Px(int units) => DraftPopupPixels(units);
        SizeDraftTitleBar();
        draftChrome.EditorHost.Padding = new Padding(0, Px(37), 0, 0);
        draftChrome.FileCommandsHost.Padding = new Padding(Px(13), Px(6), Px(8), Px(6));
        draftChrome.ViewCommandsHost.Padding = new Padding(Px(2), Px(7), Px(14), Px(7));
        draftViewStrip.Padding = new Padding(Px(2));
        draftFooterRow.Height = Px(34);
        SizeDraftFooterContent();
    }

    // The count, switches and jump button are separate child windows. Compose
    // just this row so moving a switch never exposes the old count underneath.
    private sealed class DraftFooterBar : TableLayoutPanel
    {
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

    private float draftFooterScale = 1f;

    private void SizeDraftFooterContent(bool? showEnd = null)
    {
        if (draftFooterBar == null || draftFooterBar.ClientSize.Width <= 0) return;
        draftFooterBar.SuspendLayout();
        try
        {
            LayoutDraftFooter(showEnd ?? draftScrollToEnd.Visible);
            if (showEnd is bool show) draftScrollToEnd.Visible = show;
        }
        finally { draftFooterBar.ResumeLayout(true); }
    }

    private void LayoutDraftFooter(bool showEnd)
    {
        // Preserve both labels. Drop the transient notice and then the count if space runs out.
        bool compact = draftFooterBar.ClientSize.Width < DraftPopupPixels(590);
        draftFooterScale = compact ? Math.Min(1f, DraftUiScale) : DraftUiScale;
        int Px(int n) => (int)Math.Round(n * DeviceDpi / 96f * draftFooterScale);
        draftFooterBar.Font = compact && DraftUiScale > 1 && draftBaseUiFont != null ? draftBaseUiFont : Font;
        draftFooterBar.Padding = new Padding(Px(compact ? 4 : 12), Px(3), Px(compact ? 3 : 6), Px(2));
        draftFooterBar.ColumnStyles[0].Width = Px(compact ? 50 : 55);
        draftLanguageButton.Margin = new Padding(0, 0, compact ? 0 : Px(5), 0);
        var switchMargin = new Padding(Px(3), 0, compact ? 0 : Px(5), 0);
        enableModel.Margin = draftCloudSwitch.Margin = switchMargin;
        draftScrollToEnd.Margin = new Padding(Px(4), 0, 0, 0);
        draftCharacterCount.Margin = new Padding(Px(6), 0, Px(6), 0);
        status.Margin = compact ? Padding.Empty : new Padding(Px(4), 0, Px(12), 0);
        status.Dock = DockStyle.None;
        status.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        status.Height = draftFooterBar.Font.Height + 1;
        int details = draftStatus.Text.Length == 0 ? 0 : Math.Min(Measure(draftStatus.Text) + Px(12), Px(116));
        int jumpWidth = Px(30);
        // Reserve the same visual axis even when the button disappears at the end.
        draftChrome.AlignDocumentScrollbar(draftFooterBar.Padding.Right + jumpWidth / 2f);
        int navigation = showEnd ? jumpWidth + draftScrollToEnd.Margin.Left : 0;
        int remaining = draftFooterBar.ClientSize.Width - draftFooterBar.Padding.Horizontal -
            (int)draftFooterBar.ColumnStyles[0].Width - navigation - details - 2 * switchMargin.Horizontal -
            enableModel.GetPreferredSize(Size.Empty).Width - draftCloudSwitch.GetPreferredSize(Size.Empty).Width;
        int count = draftCharacterCount.GetPreferredSize(Size.Empty).Width + draftCharacterCount.Margin.Horizontal;
        draftFooterBar.ColumnStyles[5].Width = details;
        draftFooterBar.ColumnStyles[6].Width = navigation;
        bool showCount = remaining >= count + status.Margin.Horizontal;
        draftCharacterCount.Visible = showCount;
        status.Visible = remaining - (showCount ? count : 0) >= Px(86) + status.Margin.Horizontal;

        int Measure(string text) => TextRenderer.MeasureText(text, draftFooterBar.Font).Width;
    }

    private void UpdateDraftScrollToEnd()
    {
        if (draftScrollToEnd == null) return;
        TrialDocumentEditor document = DraftEditor;
        Size viewport = document.ClientSize;
        // The scroll range includes blank writing space below the final line.
        // Keep the shortcut until the line itself is fully visible.
        bool show = viewport.Width > 0 && viewport.Height > 0 &&
            document.WritingScrollMaximum - document.GetViewport().Y > document.WritingTailHeight;
        if (draftScrollToEnd.Visible == show) return;
        SizeDraftFooterContent(show);
        // A stream of wheel messages can delay WM_PAINT until motion ends.
        // Present the row now, only on crossing the last-line boundary.
        draftFooterBar.Refresh();
    }

    private DraftCommandButton DraftCommand(string text, string accessibleName, DraftCommandIcon icon = DraftCommandIcon.None,
        bool dropDown = false) => new()
    {
        Text = text, AccessibleName = accessibleName, Dock = DockStyle.Fill, Margin = Padding.Empty,
        IconKind = icon, DropDownIndicator = dropDown
    };

    private void ShowDraftFileMenu()
    {
        if (draftFileMenu?.Visible == true)
        {
            draftFileMenu.Close();
            return;
        }
        if (draftFileMenu == null)
        {
            draftFileMenu = CreateDraftPopupMenu();
            AddFileCommand("新建标签页", "Ctrl+T", NewDraftFile);
            if (createDraftWindow != null) AddFileCommand("新建窗口", "Ctrl+N", () => Post(NewDraftWindow));
            AddFileCommand("打开…", "Ctrl+O", OpenDraftFile);
            AddFileCommand("保存", "Ctrl+S", () => SaveDraftFile());
            AddFileCommand("另存为…", "Ctrl+Shift+S", () => SaveDraftFileAs());
            AddFileCommand("关闭标签页", "Ctrl+W", () => CloseDraftTab(activeDraftTab));
            draftFileMenu.Items.Add(new ToolStripSeparator());
            AddFileCommand("关联文档…", "", () => Post(ShowApplicationDocuments));
            if (SystemInputHost.Current != null) draftFileMenu.Items.Add(CreateApplicationMenu());
            draftFileMenu.Items.Add(new ToolStripSeparator());
            AddFileCommand("设置…", "Ctrl+,", ShowDraftSettings);
            AddFileCommand("模型设置…", "", () => ShowDraftModelSettings());
            AddFileCommand("云端用量", "", () => Post(ShowDraftCloudUsageFromFileMenu));
            draftFileMenu.Items.Add(new ToolStripSeparator());
            AddFileCommand("检查更新", "", () => Post(CheckDraftUpdates));
        }
        draftFileMenu.Items[draftFileMenu.Items.Count - 1].Text = availableUpdate == null
            ? "检查更新" : $"检查更新  ·  v{availableUpdate}";
        draftFileMenu.Show(draftFileButton, new Point(0, draftFileButton.Height));

        void AddFileCommand(string text, string shortcut, Action run)
        {
            var entry = new ToolStripMenuItem(text) { ShortcutKeyDisplayString = shortcut };
            entry.Click += (_, _) => { run(); if (ContainsFocus) editor.Focus(); };
            draftFileMenu.Items.Add(entry);
        }
    }

    private void SetDraftStatus(string message = null)
    {
        if (draftStatus == null) return;
        draftRenderButton.Selected = DraftEditor.IsRendered;
        draftSourceButton.Selected = !DraftEditor.IsRendered;
        UpdateDraftCloudFooter();
        if (!string.IsNullOrEmpty(message))
        {
            draftNotice = message;
            draftNoticeTimer.Stop();
            draftNoticeTimer.Start();
        }
        UpdateDraftFooter();
    }

    private void SetDraftReviewNotice(string message, DraftTab tab = null)
    {
        if (tab == null || tab == activeDraftTab) SetDraftStatus(message);
    }

    private void ShowDraftReviewMiss(DraftTab tab, bool selection, bool repair)
    {
        // The general status line disappears in compact windows. Use the
        // existing review menu and keep at most one miss per tab, without text.
        tab.CloudNotices.RemoveAll(item => item.NoChange);
        string summary = repair ? "未能修复" : selection ? "选区未改" : "本句未改";
        string detail = repair ? "没有找到能与输入键序核对的修复建议。" :
            selection ? "没有找到可用的选区改法，已保留原文。" : "没有找到可用的改法，已保留原句。";
        tab.CloudNotices.Add(new DraftCloudNotice(++draftCloudNoticeSequence, summary, detail, NoChange: true));
        if (tab == activeDraftTab) UpdateDraftCloudFooter();
    }

    private void SetDraftCloudStatus(string message, string summary = "消息", DraftTab tab = null)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            var notices = tab?.CloudNotices ?? draftCloudNotices;
            notices.Add(new DraftCloudNotice(++draftCloudNoticeSequence, summary, message));
        }
        UpdateDraftCloudFooter();
    }

    private DraftCloudNotice LatestDraftCloudNotice(bool unread = false)
    {
        var general = draftCloudNotices.LastOrDefault();
        var tab = activeDraftTab?.CloudNotices.LastOrDefault();
        if (unread && general != null && general.Sequence <= readDraftCloudNotice) general = null;
        if (unread && tab != null && tab.Sequence <= activeDraftTab.ReadCloudNotice) tab = null;
        return (general?.Sequence ?? 0) > (tab?.Sequence ?? 0) ? general : tab;
    }

    private void UpdateDraftCloudFooter()
    {
        if (draftStatus == null) return;
        draftCloudSwitch.Checked = draftDecoder != null;
        int suggestions = draft.Reviews.Count(CanApplyDraftProposal);
        var latest = LatestDraftCloudNotice(unread: true);
        string summary = activeDraftTab?.Proofread is { } plan ? $"校对 {plan.Position}/{plan.Batches.Count}" : suggestions > 0
            ? (latest?.NoChange == true ? "未改 · " : "") + $"{suggestions} 条建议"
            : latest?.Summary ?? "";
        draftStatus.Selected = summary.Length > 0;
        if (draftStatus.Text != summary) draftStatus.Text = summary;
        draftStatus.AccessibleName = summary;
        draftStatus.Visible = summary.Length > 0;
    }

    private void UpdateDraftFooter()
    {
        if (draftLanguageButton == null) return;
        bool capitals = DraftCapsLockActive;
        bool english = lab.GetOption("ascii_mode");
        string inputMode = capitals ? "大写" : english ? "英文" : "中文";
        if (draftLanguageButton.Text != inputMode)
        {
            draftLanguageButton.Text = inputMode;
            draftLanguageButton.AccessibleName = capitals ? "大写锁定已开启" : "切换中英文（单按 Shift）";
        }
        draftLanguageButton.Selected = capitals || english;
        string message = draftNotice ?? (DraftAutoSaveEnabled || activeDraftTab?.ApplicationFile == true
            ? activeDraftTab?.AutoSaveIssue : null) ?? draftModelActivity ??
            (availableUpdate == null ? "" : $"发现新版 {availableUpdate}，请在「文件」中检查更新");
        status.ForeColor = DraftPalette.Current.SecondaryInk;
        if (status.Text == message) return;
        status.Text = message;
    }

    private void ClearDraftNotice()
    {
        draftNoticeTimer?.Stop();
        draftNotice = null;
        UpdateDraftFooter();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private void InitializeDraftFirstPaint()
    {
        // Size the real window (including maximized layouts) without presenting
        // an unpainted client area. Painting still works if DWM declines the cloak.
        const int cloak = 13; // DWMWA_CLOAK
        IntPtr held = IntPtr.Zero;
        Load += (_, _) =>
        {
            int hide = 1;
            if (OperatingSystem.IsWindowsVersionAtLeast(6, 2) &&
                DwmSetWindowAttribute(Handle, cloak, ref hide, sizeof(int)) == 0) held = Handle;
        };
        Shown += (_, _) =>
        {
            // Shown runs before queued WM_PAINTs. Finish the entire child tree
            // before recovery or opening a command-line file can block the UI.
            try
            {
                RedrawDraftSurface(Handle);
            }
            finally
            {
                int show = 0;
                if (held != IntPtr.Zero && IsHandleCreated && held == Handle)
                    DwmSetWindowAttribute(held, cloak, ref show, sizeof(int));
                held = IntPtr.Zero;
            }
        };
    }

    private static void ApplyDraftCaptionColors(IntPtr window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || SystemInformation.HighContrast) return;
        const int darkMode = 20, captionColor = 35, textColor = 36;
        int dark = DraftPalette.Current.IsDark ? 1 : 0;
        int background = ColorTranslator.ToWin32(TrialDocumentEditor.Chrome);
        int text = ColorTranslator.ToWin32(TrialDocumentEditor.Ink);
        DwmSetWindowAttribute(window, darkMode, ref dark, sizeof(int));
        DwmSetWindowAttribute(window, captionColor, ref background, sizeof(int));
        DwmSetWindowAttribute(window, textColor, ref text, sizeof(int));
    }

    private static Color CloseButtonFill(bool pressed)
    {
        if (SystemInformation.HighContrast) return SystemColors.Highlight;
        var palette = DraftPalette.Current;
        if (palette.IsDark)
            return pressed ? palette.CloudSignal : DraftPalette.Blend(palette.CloudSignal, Color.White, 0.10);
        return pressed ? DraftPalette.Blend(palette.CloudEmphasis, palette.CloudSignal, 0.18) : palette.CloudEmphasis;
    }

    private static Color CloseButtonInk => SystemInformation.HighContrast
        ? SystemColors.HighlightText : DraftPalette.Current.InkOnSignal(CloseButtonFill(false));

    private enum DraftCommandIcon { None, File, ScrollToEnd, TabClose }

    private sealed class DraftCommandButton : DraftPopupButton
    {
        private bool hovered;
        private bool selected;
        private bool dropDownIndicator;
        public DraftCommandIcon IconKind { get; init; }
        public int TabCloseSpace { get; set; }
        internal DraftCommandButton TabPeer { get; set; }
        internal bool HasTabFocus => Focused || TabPeer?.Focused == true;
        public bool Cloud { get; init; }
        public bool QuietCloud { get; init; }
        public bool Footer { get; set; }
        public bool DropDownIndicator
        {
            get => dropDownIndicator;
            set { if (dropDownIndicator == value) return; dropDownIndicator = value; Invalidate(); }
        }
        public bool Selected
        {
            get => selected;
            set { if (selected == value) return; selected = value; Invalidate(); }
        }

        public DraftCommandButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); TabPeer?.Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); TabPeer?.Invalidate(); }
        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible) hovered = false;
            base.OnVisibleChanged(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent?.BackColor ?? TrialDocumentEditor.Chrome);
            PaintFace(e.Graphics);
        }

        internal void PaintFace(Graphics graphics, bool dragging = false)
        {
            var palette = Footer ? DraftPalette.Current.Footer : DraftPalette.Current;
            Color accent = Cloud && !QuietCloud ? palette.CloudFocus : palette.Accent;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float dpi = DeviceDpi / 96f * DraftControlUiScale(this);
            bool tabClose = IconKind == DraftCommandIcon.TabClose;
            bool closeHot = tabClose && hovered && !dragging;
            int contentWidth = Width - Padding.Horizontal;
            int labelWidth = contentWidth - (selected ? TabCloseSpace : 0);
            var bounds = new RectangleF(Padding.Left + dpi, Padding.Top + dpi,
                contentWidth - 2 * dpi, Height - Padding.Vertical - 2 * dpi);
            if (tabClose)
            {
                // Continue the active tab's outline. Clip the left corners off the
                // button so its warning fill meets the label along a straight edge.
                bounds.X = -6 * dpi;
                bounds.Width = Width - dpi - bounds.X;
            }
            else if (TabCloseSpace > 0 && !selected && !dragging)
            {
                // Leave the hit area intact, but keep both sides of the focus
                // stroke inside the control's clip, including at fractional DPI.
                bounds.X = dpi;
                bounds.Width = Width - 2 * dpi;
            }
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            bool scrollToEnd = IconKind == DraftCommandIcon.ScrollToEnd;
            if (scrollToEnd)
            {
                float size = Math.Min(22 * dpi, Math.Min(bounds.Width, bounds.Height));
                bounds = new RectangleF((Width - size) / 2, (Height - size) / 2, size, size);
            }
            if (tabClose || scrollToEnd || selected && !QuietCloud || hovered || HasTabFocus || dragging)
            {
                using var shape = DraftChromeShape(bounds, 6 * dpi);
                Color background = closeHot ? CloseButtonFill(Capture && (MouseButtons & MouseButtons.Left) != 0) :
                    tabClose ? palette.Selected :
                    QuietCloud || dragging && !selected ? palette.PopupPaper :
                    Cloud ? (selected ? palette.CloudSelected : palette.CloudPaper) :
                    (selected ? palette.Selected : palette.Hover);
                if (scrollToEnd && !hovered && !Focused) background = palette.Segment;
                using var fill = new SolidBrush(background);
                graphics.FillPath(fill, shape);
                if (selected && !QuietCloud)
                {
                    using var marker = new Pen(Cloud ? palette.CloudSignal : palette.LocalSignal, 2 * dpi)
                        { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    float halfLength = Math.Min(8 * dpi, bounds.Width / 4);
                    float y = bounds.Bottom - 2 * dpi;
                    float center = Padding.Left + labelWidth / 2f;
                    graphics.DrawLine(marker, center - halfLength, y, center + halfLength, y);
                }
                // The close button overlaps the label's right edge. Both paint
                // their portion of the same outline, without an internal seam.
                if (dragging || HasTabFocus && (TabPeer != null || ShowFocusCues))
                {
                    using var outline = new Pen(accent, dpi);
                    graphics.DrawPath(outline, shape);
                }
            }

            Color ink = selected && !QuietCloud ? (Cloud ? palette.CloudSelectedInk : palette.SelectedInk)
                : hovered || selected || Focused ? palette.Ink : palette.SecondaryInk;
            if (tabClose)
            {
                // Use the same typeface and stroke weight as the file name.
                ink = closeHot ? CloseButtonInk : palette.SecondaryInk;
            }
            if (scrollToEnd)
            {
                DrawChevron(graphics, ink, Width / 2f, Height / 2f - 2.25f * dpi, 4.5f * dpi, dpi);
                return;
            }

            using var brush = new SolidBrush(ink);
            var label = tabClose ? new RectangleF(0, 0, Width, Height) :
                new RectangleF(Padding.Left + 5 * dpi, Padding.Top, labelWidth - 10 * dpi, Height - Padding.Vertical);
            if (TabCloseSpace > 0 && !selected && !dragging) label.X = (Width - label.Width) / 2;
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };
            if (IconKind == DraftCommandIcon.File)
            {
                float left = 8 * dpi;
                DrawFileIcon(graphics, ink, left, (Height - 16 * dpi) / 2, dpi);
                label = new RectangleF(29 * dpi, 0, Width - (DropDownIndicator ? 46 : 33) * dpi, Height);
                format.Alignment = StringAlignment.Near;
            }
            if (label.Width > 0) graphics.DrawString(Text, Font, brush, label, format);
            if (DropDownIndicator)
                DrawChevron(graphics, ink, Width - 11 * dpi, Height / 2f - dpi, 3 * dpi, dpi);
        }

        private static void DrawChevron(Graphics graphics, Color ink, float x, float y, float halfWidth, float dpi)
        {
            using var pen = new Pen(ink, 1.25f * dpi)
                { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            graphics.DrawLines(pen, new[] { new PointF(x - halfWidth, y), new PointF(x, y + halfWidth), new PointF(x + halfWidth, y) });
        }

        private static void DrawFileIcon(Graphics graphics, Color ink, float x, float y, float dpi)
        {
            using var pen = new Pen(ink, 1.35f * dpi) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            PointF At(float dx, float dy) => new PointF(x + dx * dpi, y + dy * dpi);
            graphics.DrawPolygon(pen, new[] { At(1, 13), At(1, 3), At(6, 3), At(8, 5), At(15, 5), At(15, 13) });
        }
    }

    private sealed class DraftModelSwitch : CheckBox
    {
        private bool cloud;
        public bool Footer { get; set; }
        public bool Cloud
        {
            get => cloud;
            set { if (cloud != value) { cloud = value; Invalidate(); } }
        }

        public DraftModelSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            float scale = DeviceDpi / 96f * DraftControlUiScale(this);
            return new Size(TextRenderer.MeasureText(Text, Font).Width + (int)Math.Ceiling(32 * scale),
                (int)Math.Ceiling(27 * scale));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            var palette = Footer ? DraftPalette.Current.Footer : DraftPalette.Current;
            bool highContrast = SystemInformation.HighContrast;
            Color background = highContrast ? SystemColors.Window : Parent?.BackColor ?? palette.Chrome;
            Color accent = highContrast ? SystemColors.Highlight : Cloud ? palette.CloudFocus : palette.Accent;
            Color signal = highContrast ? SystemColors.Highlight : Cloud ? palette.CloudSignal : palette.LocalSignal;
            Color outline = highContrast ? SystemColors.WindowText : palette.QuietIcon;
            Color ink = highContrast ? SystemColors.WindowText : palette.SecondaryInk;
            if (!Enabled) outline = ink = highContrast ? SystemColors.GrayText : palette.QuietIcon;
            bool active = Enabled && Checked;
            Color trackColor = active ? signal : highContrast ? SystemColors.Window : palette.ToggleOff;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(background);
            float dpi = DeviceDpi / 96f * DraftControlUiScale(this);
            var track = new RectangleF(3 * dpi, (Height - 12 * dpi) / 2, 24 * dpi, 12 * dpi);
            using var shape = DraftChromeShape(track, 6 * dpi);
            using var fill = new SolidBrush(trackColor);
            graphics.FillPath(fill, shape);
            if (!active)
            {
                using var border = new Pen(Enabled || highContrast ? outline : palette.Border, 0.8f * dpi);
                graphics.DrawPath(border, shape);
            }
            var knob = new RectangleF(track.X + (Checked ? 14 : 2) * dpi, track.Y + 2 * dpi, 8 * dpi, 8 * dpi);
            using var thumb = new SolidBrush(highContrast ? active ? SystemColors.HighlightText : outline :
                Enabled ? Color.White : background);
            graphics.FillEllipse(thumb, knob);
            if (!highContrast && (!active || DraftPalette.Opposite(trackColor) == Color.Black))
            {
                using var edge = new Pen(!Enabled ? palette.Border : active ? Color.FromArgb(112, Color.Black) : outline,
                    0.75f * dpi);
                graphics.DrawEllipse(edge, knob);
            }
            if (Focused && ShowFocusCues)
            {
                track.Inflate(2 * dpi, 2 * dpi);
                using var focusShape = DraftChromeShape(track, 8 * dpi);
                using var focusPen = new Pen(highContrast ? outline : accent, dpi);
                graphics.DrawPath(focusPen, focusShape);
            }
            int textStart = (int)Math.Ceiling(32 * dpi);
            if (Width > textStart && Text.Length > 0)
                TextRenderer.DrawText(graphics, Text, Font, new Rectangle(textStart, 0, Width - textStart, Height), ink,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    private static float DraftControlUiScale(Control control) => control.FindForm() switch
    {
        TypingWindow window when control is DraftModelSwitch { Footer: true } or DraftCommandButton { Footer: true } =>
            window.draftFooterScale,
        TypingWindow window => window.DraftUiScale,
        { Owner: TypingWindow owner } => owner.DraftUiScale,
        _ => 1f
    };

    private static GraphicsPath DraftChromeShape(RectangleF bounds, float radius)
    {
        float diameter = Math.Min(2 * radius, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
