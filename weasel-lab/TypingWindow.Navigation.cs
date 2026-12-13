using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private const int DraftSearchPreviewLimit = 400;
    private Panel draftNavigation;
    private TableLayoutPanel draftNavigationRows;
    private Panel draftSearchRow;
    private Panel draftSearchSurface;
    private TextBox draftSearch;
    private Label draftSearchHint;
    private Label draftNavigationStatus;
    private ListBox draftNavigationList;
    private DraftCommandButton draftNavigationButton;
    private DraftCommandButton draftSearchPrevious;
    private DraftCommandButton draftSearchNext;
    private string draftNavigationSource;
    private string draftNavigationQuery;
    private bool draftNavigationRendered;

    private sealed record DraftNavigationItem(int Position, int Length, int Depth, string Label)
    {
        public override string ToString() => Label;
    }

    private void InitializeDraftNavigation()
    {
        draftNavigation = new Panel { Visible = false, AccessibleName = "文档目录与搜索", Padding = new Padding(10, 12, 11, 7) };
        draftNavigationButton = DraftCommand("目录", "显示或关闭文档目录");
        draftNavigationButton.Click += (_, _) =>
        {
            bool show = !draftNavigation.Visible || draftSearch.TextLength != 0;
            if (show) draftSearch.Clear();
            SetDraftNavigationVisible(show, focusSearch: false);
        };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
        draftNavigationRows = layout;
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        draftNavigation.Controls.Add(layout);

        var searchRow = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        draftSearchRow = searchRow;
        draftSearchSurface = new Panel { Margin = Padding.Empty };
        draftSearchSurface.Paint += (_, e) =>
        {
            var area = draftSearchSurface.ClientRectangle;
            if (area.Width < 3 || area.Height < 3) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var outline = DraftChromeShape(new RectangleF(0.5f, 0.5f, area.Width - 1, area.Height - 1), DraftPopupPixels(7));
            using var fill = new SolidBrush(DraftPalette.Current.Paper);
            using var pen = new Pen(draftSearch.Focused ? DraftPalette.Current.Accent : DraftPalette.Current.Rule);
            e.Graphics.FillPath(fill, outline);
            e.Graphics.DrawPath(pen, outline);
        };
        draftSearch = new TextBox
        {
            BorderStyle = BorderStyle.None, Margin = Padding.Empty,
            AccessibleName = "查找正文", ImeMode = ImeMode.On
        };
        BindDraftEditMenu(draftSearch);
        draftSearchHint = new Label
        {
            Text = "查找正文", TextAlign = ContentAlignment.MiddleLeft, BackColor = Color.Transparent,
            Cursor = Cursors.IBeam, AutoEllipsis = true
        };
        draftSearchSurface.Controls.AddRange(new Control[] { draftSearch, draftSearchHint });
        draftSearchHint.BringToFront();
        draftSearchHint.Click += (_, _) => FocusDraftSearch();
        draftSearchSurface.Click += (_, _) => FocusDraftSearch();
        draftSearch.TextChanged += (_, _) =>
        {
            UpdateSearchHint();
            searchRow.PerformLayout();
            RefreshDraftNavigation();
        };
        draftSearch.GotFocus += (_, _) => UpdateSearchHint();
        draftSearch.LostFocus += (_, _) => UpdateSearchHint();
        draftSearchPrevious = DraftCommand("↑", "上一个匹配项");
        draftSearchNext = DraftCommand("↓", "下一个匹配项");
        draftSearchPrevious.Dock = draftSearchNext.Dock = DockStyle.None;
        draftSearchPrevious.Click += (_, _) => FindDraftMatch(backward: true);
        draftSearchNext.Click += (_, _) => FindDraftMatch(backward: false);
        searchRow.Controls.AddRange(new Control[] { draftSearchSurface, draftSearchPrevious, draftSearchNext });
        searchRow.Layout += (_, _) =>
        {
            int buttonWidth = DraftPopupPixels(25);
            int height = Math.Min(DraftPopupPixels(34), searchRow.Height);
            int y = (searchRow.Height - height) / 2;
            bool showArrows = draftSearch.TextLength != 0 && searchRow.Width >= DraftPopupPixels(142);
            draftSearchPrevious.Visible = draftSearchNext.Visible = showArrows;
            int fieldWidth = Math.Max(0, searchRow.Width - (showArrows ? 2 * buttonWidth + DraftPopupPixels(4) : 0));
            draftSearchSurface.SetBounds(0, y, fieldWidth, height);
            if (showArrows)
            {
                draftSearchPrevious.SetBounds(searchRow.Width - 2 * buttonWidth, y, buttonWidth, height);
                draftSearchNext.SetBounds(searchRow.Width - buttonWidth, y, buttonWidth, height);
            }
            int inset = DraftPopupPixels(8);
            int inputHeight = Math.Min(height, draftSearch.PreferredHeight);
            int inputWidth = Math.Max(0, fieldWidth - 2 * inset);
            draftSearch.SetBounds(inset, (height - inputHeight) / 2, inputWidth, inputHeight);
            draftSearchHint.SetBounds(inset, 0, inputWidth, height);
        };
        layout.Controls.Add(searchRow, 0, 0);

        draftNavigationStatus = new Label
        {
            Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(3, 6, 0, 1)
        };
        layout.Controls.Add(draftNavigationStatus, 0, 1);
        draftNavigationList = new ListBox
        {
            Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed,
            IntegralHeight = false, ItemHeight = 32,
            AccessibleName = "目录标题或搜索结果"
        };
        draftNavigationList.DrawItem += DrawDraftNavigationItem;
        draftNavigationList.MouseClick += (_, e) =>
        {
            int index = draftNavigationList.IndexFromPoint(e.Location);
            if (e.Button == MouseButtons.Left && index >= 0) OpenDraftNavigationItem(index);
        };
        draftNavigationList.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || draftNavigationList.SelectedIndex < 0) return;
            e.SuppressKeyPress = true;
            OpenDraftNavigationItem(draftNavigationList.SelectedIndex);
        };
        var listViewport = new DraftScrollFrame(draftNavigationList)
        {
            Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0)
        };
        layout.Controls.Add(listViewport, 0, 2);

        draftChrome.HostNavigation(draftNavigation, draftNavigationButton);
        draftChrome.NavigationFractionChanged += QueueDraftLayoutSave;
        ApplyDraftNavigationTheme();
        UpdateSearchHint();
        Shown += (_, _) => SizeDraftNavigation();
        DpiChanged += (_, _) => Post(SizeDraftNavigation);

        void UpdateSearchHint()
        {
            bool show = !draftSearch.Focused && draftSearch.TextLength == 0;
            draftSearchHint.Visible = show;
            draftSearch.Visible = !show;
            draftSearchSurface.Invalidate();
        }
    }

    private void SizeDraftNavigation()
    {
        if (draftNavigation == null) return;
        draftNavigation.Padding = new Padding(DraftPopupPixels(10), DraftPopupPixels(12), DraftPopupPixels(11), DraftPopupPixels(7));
        draftNavigationRows.RowStyles[0].Height = DraftPopupPixels(36);
        draftNavigationStatus.Margin = new Padding(DraftPopupPixels(3), DraftPopupPixels(6), 0, DraftPopupPixels(1));
        draftNavigationList.Parent.Margin = new Padding(0, DraftPopupPixels(6), 0, 0);
        draftNavigationList.ItemHeight = Math.Clamp(DraftPopupPixels(32), 1, 255);
        draftSearchRow.PerformLayout();
    }

    private void ApplyDraftNavigationTheme()
    {
        if (draftNavigation == null) return;
        DraftPalette palette = DraftPalette.Current;
        draftNavigation.BackColor = draftNavigationList.BackColor = palette.Sidebar;
        draftSearch.BackColor = palette.Paper;
        draftNavigationList.ForeColor = draftSearch.ForeColor = palette.Ink;
        draftNavigationStatus.ForeColor = draftSearchHint.ForeColor = palette.SecondaryInk;
        draftNavigation.Invalidate(true);
    }

    private bool TryDraftNavigationShortcut(Keys key)
    {
        if (draftNavigation == null) return false;
        if (key == (Keys.Control | Keys.F))
        {
            SetDraftNavigationVisible(true, focusSearch: true);
            return true;
        }
        if (!draftNavigation.Visible) return false;
        if (key == Keys.Escape && draftNavigation.ContainsFocus)
        {
            SetDraftNavigationVisible(false, focusSearch: false);
            return true;
        }
        if (draftSearch.TextLength == 0) return false;
        if (key is Keys.F3 or (Keys.Shift | Keys.F3) ||
            draftSearch.Focused && (key is Keys.Enter or (Keys.Shift | Keys.Enter)))
        {
            FindDraftMatch(backward: (key & Keys.Shift) != 0);
            return true;
        }
        return false;
    }

    private void SetDraftNavigationVisible(bool visible, bool focusSearch)
    {
        if (visible)
        {
            FinishDraftComposition();
            if (focusSearch)
            {
                int length = DraftEditor.SourceSelectionLength;
                if (length is > 0 and <= 100)
                {
                    string selection = draft.Text.Substring(DraftEditor.SourceSelectionStart, length);
                    if (!selection.Contains('\n')) draftSearch.Text = selection;
                }
            }
        }
        draftNavigation.Visible = visible;
        draftNavigationButton.Selected = visible;
        if (!visible)
        {
            DraftEditor.Focus();
            return;
        }
        RefreshDraftNavigation();
        if (focusSearch)
        {
            FocusDraftSearch();
            draftSearch.SelectAll();
        }
        else DraftEditor.Focus();
    }

    private void FocusDraftSearch()
    {
        draftSearch.Visible = true;
        draftSearch.Focus();
    }

    private void RefreshDraftNavigation()
    {
        if (draftNavigation?.Visible != true) return;
        string source = draft.Text;
        string query = draftSearch.Text;
        bool rendered = DraftEditor.IsRendered;
        if (ReferenceEquals(draftNavigationSource, source) && draftNavigationQuery == query && draftNavigationRendered == rendered) return;
        draftNavigationSource = source;
        draftNavigationQuery = query;
        draftNavigationRendered = rendered;

        draftNavigationList.BeginUpdate();
        try
        {
            draftNavigationList.Items.Clear();
            if (query.Length == 0)
            {
                AddDraftHeadings(source);
                draftNavigationStatus.Text = draftNavigationList.Items.Count == 0 ? "暂无标题" : "";
                draftSearchPrevious.Enabled = draftSearchNext.Enabled = false;
                return;
            }
            int matches = 0;
            for (int offset = 0; offset <= source.Length - query.Length;)
            {
                int match = source.IndexOf(query, offset, StringComparison.OrdinalIgnoreCase);
                if (match < 0) break;
                if (++matches <= DraftSearchPreviewLimit)
                {
                    int from = Math.Max(0, match - 9);
                    int lineStart = match == 0 ? -1 : source.LastIndexOf('\n', match - 1);
                    int lineEnd = source.IndexOf('\n', match + query.Length);
                    int bodyStart = lineStart + 1;
                    if (rendered && match - bodyStart < 96 && !DraftEditor.IsLiteralPosition(bodyStart))
                    {
                        int prefixEnd = Math.Min(lineEnd < 0 ? source.Length : lineEnd, bodyStart + 97);
                        int markerEnd = bodyStart + DraftInlineBody(source[bodyStart..prefixEnd]).Start;
                        if (markerEnd <= match) bodyStart = markerEnd;
                    }
                    from = Math.Max(from, bodyStart);
                    if (char.IsLowSurrogate(source[from])) from++;
                    int to = Math.Min(lineEnd < 0 ? source.Length : lineEnd, from + 78);
                    if (to < source.Length && char.IsLowSurrogate(source[to])) to--;
                    var snippet = TrialParagraphChrome.BuildPreview(source.AsSpan(from, to - from));
                    if (from > bodyStart) snippet = "…" + snippet;
                    draftNavigationList.Items.Add(new DraftNavigationItem(match, query.Length, 0, snippet));
                }
                offset = match + query.Length;
            }
            draftSearchPrevious.Enabled = draftSearchNext.Enabled = matches > 0;
            draftNavigationStatus.Text = matches switch
            {
                0 => "无匹配结果",
                > DraftSearchPreviewLimit => $"{matches:N0} 处匹配 · 显示前 {DraftSearchPreviewLimit} 条",
                _ => $"{matches:N0} 处匹配"
            };
        }
        finally
        {
            draftNavigationStatus.Visible = draftNavigationStatus.Text.Length != 0;
            draftNavigationList.EndUpdate();
        }
    }

    private void AddDraftHeadings(string source)
    {
        for (int offset = 0; offset < source.Length;)
        {
            int block = DraftCodeBlock.Find(draft.CodeBlocks, offset);
            if (block >= 0)
            {
                offset = draft.CodeBlocks[block].End + 1;
                continue;
            }
            int stop = source.IndexOf('\n', offset);
            if (stop < 0) stop = source.Length;
            ReadOnlySpan<char> line = source.AsSpan(offset, stop - offset);
            int indent = 0;
            while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
            if (indent < 4 && indent < line.Length && line[indent] == '#' && !DraftEditor.IsLiteralPosition(offset))
            {
                var prefix = TrialDocumentEditor.GetHeadingPrefix(line.ToString());
                if (prefix.Success)
                {
                    ReadOnlySpan<char> title = line[prefix.Length..].TrimEnd();
                    int trailing = title.Length;
                    while (trailing > 0 && title[trailing - 1] == '#') trailing--;
                    if (trailing > 0 && trailing < title.Length && char.IsWhiteSpace(title[trailing - 1]))
                        title = title[..trailing].TrimEnd();
                    draftNavigationList.Items.Add(new DraftNavigationItem(offset + prefix.Length, 0,
                        prefix.Groups["level"].Length - 1, TrialParagraphChrome.BuildPreview(title)));
                }
            }
            offset = stop + 1;
        }
    }

    private void FindDraftMatch(bool backward)
    {
        RefreshDraftNavigation();
        string source = draft.Text, query = draftSearch.Text;
        if (source.Length == 0 || query.Length == 0) return;
        int start = DraftEditor.SourceSelectionStart;
        int match;
        if (backward)
        {
            match = start == 0 ? -1 : source.LastIndexOf(query, start - 1, StringComparison.OrdinalIgnoreCase);
            if (match < 0) match = source.LastIndexOf(query, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            match = source.IndexOf(query, start + DraftEditor.SourceSelectionLength, StringComparison.OrdinalIgnoreCase);
            if (match < 0) match = source.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        }
        if (match < 0) return;

        draftNavigationList.SelectedIndex = -1;
        for (int i = 0; i < draftNavigationList.Items.Count; i++)
        {
            if (draftNavigationList.Items[i] is not DraftNavigationItem entry || entry.Position != match) continue;
            draftNavigationList.SelectedIndex = i;
            break;
        }
        JumpToDraftNavigationItem(match, query.Length, focusEditor: false);
    }

    private void OpenDraftNavigationItem(int index)
    {
        RefreshDraftNavigation();
        if (index >= 0 && index < draftNavigationList.Items.Count && draftNavigationList.Items[index] is DraftNavigationItem entry)
            JumpToDraftNavigationItem(entry.Position, entry.Length, focusEditor: entry.Length == 0);
    }

    private void JumpToDraftNavigationItem(int position, int length, bool focusEditor)
    {
        LeaveEditorPosition();
        DraftEditor.SetSourceSelection(position, length);
        DraftEditor.ScrollToCaret();
        if (focusEditor) DraftEditor.Focus();
        QueueDraftChrome();
    }

    private void VerifyDraftNavigation(Action<bool, string> require)
    {
        const string note = "# 目录首项\n索引示例\n\n```md\n# 示例代码\n```\n\n## 目录次项\n示例索引";
        DraftEditor.DocumentText = note;
        require(!draftNavigation.Visible, "文档导航默认展开");
        Size original = ClientSize;
        double? savedFraction = draftChrome.NavigationFraction;
        try
        {
            ClientSize = new Size(DraftPopupPixels(1600), original.Height);
            require(draftChrome.EditorHost.Right >= draftChrome.ClientSize.Width - DraftPopupPixels(14),
                "宽窗口正文右侧仍留有额外空白");
            var shortcut = Message.Create(DraftEditor.Handle, 0x0100, (IntPtr)Keys.F, IntPtr.Zero);
            require(ProcessCmdKey(ref shortcut, Keys.Control | Keys.F) && draftNavigation.Visible,
                "Ctrl+F 未打开查找面板");
            Control commandHost = draftNavigationButton.Parent;
            Control fileHost = draftChrome.FileCommandsHost;
            require(draftNavigationButton.Selected && commandHost.BackColor == fileHost.BackColor &&
                commandHost.Left == fileHost.Right && commandHost.Top == fileHost.Top && commandHost.Height == fileHost.Height,
                "目录按钮背景未与工具栏齐平或未显示选中状态");
            int defaultPaneWidth = draftNavigation.Width;
            int defaultEditorWidth = draftChrome.EditorHost.Width;
            Size wide = ClientSize;
            draftChrome.NavigationFraction = 0.6;
            int widerPane = draftNavigation.Width;
            require(widerPane > defaultPaneWidth && draftChrome.EditorHost.Width < defaultEditorWidth,
                "目录比例没有同时调整左右版面");
            ClientSize = new Size(MinimumSize.Width, original.Height);
            require(draftChrome.EditorHost.Width > 0 && draftChrome.NavigationFraction == 0.6,
                "窗口变窄时丢失了用户选择的目录比例");
            ClientSize = wide;
            SetDraftNavigationVisible(false, focusSearch: false);
            SetDraftNavigationVisible(true, focusSearch: false);
            require(draftNavigation.Width == widerPane, "重新展开目录后没有恢复上次的宽度比例");
            require(draftNavigationList.Items.Count == 2, "Markdown 目录未识别标题或包含了代码示例");
            OpenDraftNavigationItem(1);
            require(DraftEditor.SourceSelectionStart == note.IndexOf("目录次项", StringComparison.Ordinal),
                "点击标题未跳到正文");

            draftSearch.Text = "索引";
            require(draftNavigationList.Items.Count == 2, "正文查找遗漏匹配项");
            DraftEditor.SetSourceSelection(0, 0);
            IntPtr handle = DraftEditor.Handle;
            FindDraftMatch(backward: false);
            require(DraftEditor.SourceSelectionStart == note.IndexOf("索引", StringComparison.Ordinal) &&
                DraftEditor.SourceSelectionLength == 2 && DraftEditor.Handle == handle, "下一处匹配未正确选中文字或重建了编辑器");
            FindDraftMatch(backward: true);
            require(DraftEditor.SourceSelectionStart == note.LastIndexOf("索引", StringComparison.Ordinal),
                "上一处匹配未循环到末尾");
            DraftEditor.DocumentText = "# 新文档\n没有上个文档的关键词";
            RefreshDraftNavigation();
            require(draftNavigationList.Items.Count == 0, "文档变更后保留了旧搜索结果");
        }
        finally
        {
            draftSearch.Clear();
            SetDraftNavigationVisible(false, focusSearch: false);
            draftChrome.NavigationFraction = savedFraction;
            ClientSize = original;
        }
    }

    private void DrawDraftNavigationItem(object _, DrawItemEventArgs e)
    {
        if (e.Index < 0 || draftNavigationList.Items[e.Index] is not DraftNavigationItem item) return;
        DraftPalette palette = DraftPalette.Current;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using var background = new SolidBrush(palette.Chrome);
        e.Graphics.FillRectangle(background, e.Bounds);
        if (selected)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var highlight = Rectangle.Inflate(e.Bounds, -1, -2);
            using var shape = DraftChromeShape(highlight, DraftPopupPixels(6));
            using var fill = new SolidBrush(palette.Selected);
            e.Graphics.FillPath(fill, shape);
        }
        int left = e.Bounds.Left + DraftPopupPixels(8 + Math.Min(4, item.Depth) * 10);
        var textBounds = Rectangle.FromLTRB(left, e.Bounds.Top, e.Bounds.Right - DraftPopupPixels(7), e.Bounds.Bottom);
        if (textBounds.Width > 0)
            TextRenderer.DrawText(e.Graphics, item.Label, draftNavigationList.Font, textBounds, selected ? palette.SelectedInk : palette.Ink,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
    }
}
