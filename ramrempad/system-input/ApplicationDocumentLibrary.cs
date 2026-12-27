using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    // A disposable view, never a catalogue of the user's past applications.
    // Get file names only, on demand. The editor reads the selected body.
    private sealed record ApplicationEntry(string File, string Application, DocumentInfo Link)
    {
        internal string Directory => Path.GetDirectoryName(File);
        internal string State => Link == null ? "未关联" :
            Link.StorageError ? "同步中断" : Link.Enabled ? "同步中" : "已暂停";
        public override string ToString() => $"{Path.GetFileName(File)}  {Application}  {State}";
    }

    private static List<ApplicationEntry> ApplicationEntries(DocumentInfo[] links, ApplicationFolder folders,
        out bool unreadable)
    {
        var rows = new List<ApplicationEntry>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var labels = InputApplications.Labels(links.Select(link => link.Program));
        for (int i = 0; i < links.Length; ++i)
            if (known.Add(links[i].File)) rows.Add(new(links[i].File, labels[i], links[i]));

        bool Include(string folder, bool optional)
        {
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = false, IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
                };
                var files = Directory.EnumerateFiles(ApplicationFolder.Check(folder), "*", options)
                    .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md" or ".markdown")
                    .OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase);
                foreach (string path in files)
                    if (known.Add(path)) rows.Add(new(path, "—", null));
                return true;
            }
            catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
            { return optional; }
            catch (Exception error) when (IsFileError(error)) { return false; }
        }
        unreadable = folders == null;
        if (folders?.IsCustom == true) unreadable = !Include(folders.PathName, false);
        if (folders != null) unreadable |= !Include(folders.BuiltIn, true);
        return rows;
    }

    private static ProcessStartInfo ApplicationFolderTarget(string folder, bool create)
    {
        return new ProcessStartInfo { FileName = ApplicationFolder.Check(folder, create), UseShellExecute = true, Verb = "open" };
    }

    private void ShowApplicationFolder(Form owner, string folder, bool create = false)
    {
        try { Process.Start(ApplicationFolderTarget(folder, create))?.Dispose(); }
        catch (Exception error) when (ApplicationFileError(error))
        {
            using var warning = CreateDraftMessage("请检查文件夹是否存在，以及你是否有访问权限。\n" + folder,
                "无法打开文件夹", DraftMessageKind.Notice);
            warning.ShowDialog(owner);
        }
    }

    private void OpenApplicationDocument(string file) => OpenDraftPath(file, true);

    private void ShowApplicationDocuments() => ShowApplicationDocuments(null);

    private void ShowApplicationDocuments(string program)
    {
        FinishDraftComposition();
        draftFileDialogDepth++;
        try
        {
            using var dialog = CreateApplicationDocumentsDialog(initialProgram: program);
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Tag is string path)
                OpenApplicationDocument(path);
        }
        catch (Exception error) when (ApplicationFileError(error))
        {
            ShowDraftMessage("暂时无法读取关联设置。", "关联文档");
        }
        finally { draftFileDialogDepth--; }
    }

    private static string ChooseApplicationFolder(Form owner, string current)
    {
        using var picker = new FolderBrowserDialog
        {
            Description = "选择新关联的默认目录", UseDescriptionForTitle = true,
            ShowNewFolderButton = true, AddToRecent = false,
            SelectedPath = Directory.Exists(current) ? current : ""
        };
        return picker.ShowDialog(owner) == DialogResult.OK ? picker.SelectedPath : null;
    }

    // Descriptions belong to accessibility. Only file and program paths may appear on hover.
    private sealed class DocumentPanel : Panel
    {
        private readonly DraftToolTip paths = new() { AutoPopDelay = 4000 };

        internal string PathHint(Control field) => paths.GetToolTip(field);

        internal void SetPath(Label field)
        {
            string path = field.AccessibleDescription;
            SetPathHint(field, path != field.Text ? path : null);
        }

        internal void SetRowPath(ListBox list, string path) => SetPathHint(list, path);

        private void SetPathHint(Control field, string path)
        {
            if (!Path.IsPathFullyQualified(path ?? "")) path = null;
            if (PathHint(field) != (path ?? "")) paths.SetToolTip(field, path);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) paths.Dispose();
            base.Dispose(disposing);
        }
    }

    // Label.AutoEllipsis creates an additional native tooltip when a label is clipped.
    private sealed class DocumentText : Label
    {
        protected override void OnPaint(PaintEventArgs e) =>
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
                TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    private static Label DocumentLabel(string name, string text, Color ink) => new DocumentText
    {
        Name = name, Text = text, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = ink, BackColor = Color.Transparent
    };

    private static DraftSettingsButton DocumentButton(string name, string text,
        DraftSettingsButtonStyle style = DraftSettingsButtonStyle.Outline, bool arrow = false) =>
        new() { Name = name, Text = text, VisualStyle = style, Chevron = arrow, UseMnemonic = false };

    private const string KeepRecordingTitle = "后台持续记录";

    private static string RecordingScope(bool keepRecording) =>
        keepRecording ? "编辑器未打开时也记录" : "仅在编辑器打开时记录";

    private void ShowApplicationPrivacy(Form owner, bool keepRecording)
    {
        string mode = keepRecording
            ? "已开启（默认关闭）。退出编辑器后仍会记录，开机后未打开编辑器也会记录。关闭后仅在编辑器打开时记录。"
            : "已关闭（默认）。退出编辑器就停止记录。开启后，即使退出编辑器或开机后未打开编辑器，也会记录。";
        using var notice = CreateDraftMessage(
            $"「{KeepRecordingTitle}」{mode}最小化不影响记录。\n\n" +
            "只记录已关联应用中 RAMREM 成功上屏的文字和能定位的删改。已暂停的应用不记录，也不采集粘贴内容、收到的消息或未上屏的拼音。\n\n" +
            "自动跳过浏览器和其他应用标明的密码、PIN 和私密输入框。常见浏览器未提供输入框类型时也不记录。\n\n" +
            "普通文本中的验证码、密钥等会尽量过滤。若网站把密码框标成普通文本框，仍可能被记录。输入敏感信息前请暂停同步。\n\n" +
            "文字以明文保存在对应的本机文档中，可用于本机预测。关联文档不自动改句或校对。仅在编辑器中手动使用云端改句或选区校对时，才会发送相关文字。",
            "关联文档隐私", DraftMessageKind.Notice, preferredWidth: 492);
        notice.ShowDialog(owner);
    }

    private DraftMessageForm CreateApplicationDocumentsDialog(Func<Form, string, string> chooseFolder = null,
        string initialProgram = null, Func<InputApplication[]> discover = null, Func<SaveFileDialog, string> pickFile = null)
    {
        int Px(int units) => DraftPopupPixels(units);
        var palette = DraftPalette.Current;
        var work = Screen.FromControl(this).WorkingArea;
        int line = Math.Max(Font.Height + Px(4), Px(21));
        int button = Math.Max(line + Px(10), Px(34));
        int side = Px(18), gap = Px(8), header = line + Px(8), item = line + Px(15);
        int compact = button * 2 + Px(35), formHeight = button * 5 + Px(56);
        int listBase = button * 3 + Px(10) + Px(6) + gap * 3 + header + Px(14) + Px(5) - 1;
        int height = Math.Min(listBase + item * 4, work.Height - Px(64));
        var dialog = CreateDraftToolDialog("关联文档", new Size(Math.Min(Px(660), work.Width - Px(32)), height),
            palette.Ink, palette.Paper, minimum: new Size(Px(568), compact + Px(34)));
        int frame = dialog.Height - height;
        dialog.KeyPreview = true;
        var panel = new DocumentPanel { Name = "library", Dock = DockStyle.Fill, BackColor = palette.Paper };
        dialog.Controls.Add(panel);
        var picker = CreateDraftPopupMenu(minimumWidth: () => Px(224));
        picker.Name = "programs";
        dialog.Disposed += (_, _) => picker.Dispose();

        var associate = DocumentButton("associate", "关联应用", DraftSettingsButtonStyle.Primary, arrow: true);
        var browse = DocumentButton("browse", "打开文档…");
        var host = SystemInputHost.Current;
        var background = new DraftModelSwitch
        {
            Name = "background", Text = KeepRecordingTitle, AccessibleName = KeepRecordingTitle,
            AccessibleDescription = "默认关闭。开启后，即使没有打开编辑器也会记录。已暂停的应用除外。",
            Checked = host.RecordInBackground, Cursor = Cursors.Hand
        };
        var refresh = DocumentButton("refresh", "刷新", DraftSettingsButtonStyle.Subtle);
        var details = DocumentButton("privacy", "隐私", DraftSettingsButtonStyle.Subtle);
        var summary = DocumentLabel("summary", "", palette.SecondaryInk);
        var directory = DocumentLabel("directory", "", palette.Ink);
        var directoryTitle = DocumentLabel("directoryTitle", "默认目录", palette.SecondaryInk);
        var folder = DocumentButton("folder", "打开", DraftSettingsButtonStyle.Subtle);
        var change = DocumentButton("change", "更改…", DraftSettingsButtonStyle.Subtle);
        var reset = DocumentButton("reset", "还原", DraftSettingsButtonStyle.Subtle);
        folder.AccessibleName = "打开默认目录";
        change.AccessibleName = "更改默认目录";
        reset.AccessibleName = "还原默认目录";
        var rule = new Panel { BackColor = palette.Rule };
        var headings = new Panel { Name = "headings", BackColor = palette.Chrome };
        var fileTitle = DocumentLabel("", "文档", palette.SecondaryInk);
        var folderTitle = DocumentLabel("folderTitle", "位置", palette.SecondaryInk);
        var appTitle = DocumentLabel("", "应用", palette.SecondaryInk);
        var stateTitle = DocumentLabel("", "状态", palette.SecondaryInk);
        headings.Controls.AddRange(new Control[] { fileTitle, folderTitle, appTitle, stateTitle });
        var list = new ListBox
        {
            Name = "files", AccessibleName = "关联和保留的文档", IntegralHeight = false,
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = item, BorderStyle = BorderStyle.None,
            BackColor = palette.Paper, ForeColor = palette.Ink
        };
        var fileRule = new Panel { BackColor = palette.Rule };
        var location = DocumentButton("location", "打开所在文件夹");
        var copy = DocumentButton("copy", "复制路径", DraftSettingsButtonStyle.Subtle);
        var toggle = DocumentButton("toggle", "暂停同步");
        var unlink = DocumentButton("unlink", "解除关联", DraftSettingsButtonStyle.Subtle);
        var restore = DocumentButton("restore", "自动关联");
        var reuse = DocumentButton("reuse", "关联此文档", arrow: true);
        var edit = DocumentButton("edit", "查看和编辑", DraftSettingsButtonStyle.Primary);
        panel.Controls.AddRange(new Control[] { associate, browse, refresh, background, details, folder, change, reset, list,
            edit, location, copy, toggle, unlink, restore, reuse, summary, directory, directoryTitle, rule, headings, fileRule });
        for (int i = 0; i < panel.Controls.Count; i++) panel.Controls[i].TabIndex = i;
        bool savedBackground = background.Checked;
        background.CheckedChanged += (_, _) =>
        {
            if (background.Checked == savedBackground) return;
            try
            {
                host.RecordInBackground = background.Checked;
                savedBackground = background.Checked;
            }
            catch (Exception error) when (ApplicationFileError(error))
            {
                background.Checked = savedBackground;
                using var warning = CreateDraftMessage("无法保存记录设置，已保留原设置。请检查配置目录权限。",
                    "无法保存设置", DraftMessageKind.Notice);
                warning.ShowDialog(dialog);
            }
        };
        // Only this open dialog knows which exact program was just detached.
        // Closing it discards this information, including custom file names.
        var detached = new Dictionary<string, InputApplication>(StringComparer.OrdinalIgnoreCase);
        bool canRestore = false;
        string restoreName = null;
        ApplicationFolder folders = null;
        Panel linking = null;
        bool showFolders = false;
        DraftSettingsButton trigger = associate;
        int previousHeight = 0;
        int ListHeight(int count) => count == 0 ? compact : listBase + Math.Min(count, 7) * item;
        int MinimumHeight() => ListHeight(Math.Min(2, list.Items.Count));
        ApplicationEntry Selected() => list.SelectedItem as ApplicationEntry;
        int RightOf(Control control, int left, int y, int width)
        {
            control.SetBounds(left, y, Px(width), button);
            return control.Right + gap;
        }
        int LeftOf(Control control, int right, int y, int width)
        {
            control.SetBounds(right - Px(width), y, Px(width), button);
            return control.Left - gap;
        }
        void Arrange()
        {
            int right = panel.Width - side, width = right - side, y = Px(10);
            int start = RightOf(browse, RightOf(associate, side, y, 115), y, 108);
            start = RightOf(refresh, start, y, 50);
            int end = LeftOf(details, right, y, 50);
            int switchWidth = Math.Min(end - start, background.GetPreferredSize(Size.Empty).Width);
            background.SetBounds(end - switchWidth, y, switchWidth, button);
            y += button + gap;
            rule.SetBounds(side, y, width, 1);
            y += Px(6);
            directoryTitle.SetBounds(side, y, Px(72), button);
            end = LeftOf(folder, LeftOf(change, right, y, 66), y, 54);
            if (folders is { IsCustom: true } or { Invalid: true }) end = LeftOf(reset, end, y, 54);
            int statusWidth = summary.Text.Length == 0 ? 0 : Math.Min(Px(156),
                TextRenderer.MeasureText(summary.Text, Font).Width + Px(4));
            summary.SetBounds(end - statusWidth, y, statusWidth, button);
            if (statusWidth > 0) end = summary.Left - gap;
            directory.SetBounds(directoryTitle.Right + Px(3), y, Math.Max(1, end - directoryTitle.Right - gap), button);
            directory.Text = folders == null ? "不可用" : CompactDocumentPath(folders.PathName, directory.Width - Px(4), Font);
            panel.SetPath(directory);
            y += button + gap;
            headings.SetBounds(side, y, width, header);
            int state = width - Px(94), app = width * (showFolders ? 58 : 51) / 100;
            int column = showFolders ? width * 33 / 100 : app;
            fileTitle.SetBounds(Px(10), 0, column - Px(18), header);
            folderTitle.SetBounds(column, 0, Math.Max(1, app - column - gap), header);
            appTitle.SetBounds(app, 0, state - app - gap, header);
            stateTitle.SetBounds(state, 0, width - state, header);
            y += header;
            int bottom = panel.Height - Px(14) - button;
            int rows = Math.Max(1, (bottom - gap - y) / item);
            list.SetBounds(side, y, width, rows * item);
            fileRule.SetBounds(side, bottom - gap, width, 1);
            int x = RightOf(copy, RightOf(location, side, bottom, 126), bottom, 80);
            RightOf(unlink, RightOf(toggle, x, bottom, 87), bottom, 80);
            int limit = LeftOf(edit, right, bottom, 108);
            if (canRestore)
            {
                int widthAvailable = Math.Max(1, limit - x - Px(68) - gap);
                restore.SetBounds(x, bottom, Math.Min(Px(150), widthAvailable), button);
                RightOf(reuse, restore.Right + gap, bottom, 68);
                bool Fits(string title) => TextRenderer.MeasureText(title, Font, Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width <= restore.Width - Px(24);
                restore.Text = restoreName == null ? "自动关联" :
                    Fits("重新关联 " + restoreName) ? "重新关联 " + restoreName :
                    Fits("关联 " + restoreName) ? "关联 " + restoreName : "自动关联";
            }
            else RightOf(reuse, x, bottom, 132);
            list.Invalidate();
        }
        void SizeForPage(int desired, int minimum)
        {
            int max = work.Height - Px(16);
            dialog.MinimumSize = new Size(dialog.MinimumSize.Width, Math.Min(max, minimum + frame));
            dialog.Height = Math.Min(max, desired + frame);
            dialog.Invalidate(dialog.Heading);
            if (dialog.Visible && dialog.Bottom > work.Bottom - gap)
                dialog.Top = Math.Max(work.Top + gap, work.Bottom - gap - dialog.Height);
            Arrange();
        }
        summary.TextChanged += (_, _) => Arrange();
        panel.Resize += (_, _) => Arrange();
        list.Resize += (_, _) => list.Invalidate();
        list.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= list.Items.Count) return;
            var row = (ApplicationEntry)list.Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            bool contrast = SystemInformation.HighContrast;
            Color bg = contrast ? selected ? SystemColors.Highlight : SystemColors.Window :
                selected ? palette.Selected : palette.Paper;
            Color ink = contrast ? selected ? SystemColors.HighlightText : SystemColors.WindowText :
                selected ? palette.SelectedInk : palette.Ink;
            using var surface = new SolidBrush(bg);
            e.Graphics.FillRectangle(surface, e.Bounds);
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            void Cell(Label label, string value, Color color)
            {
                var rect = new Rectangle(label.Left, e.Bounds.Top, label.Width, e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, value, list.Font, rect, color, flags | TextFormatFlags.EndEllipsis);
            }
            Color secondary = contrast ? ink : palette.SecondaryInk;
            Cell(fileTitle, Path.GetFileName(row.File), ink);
            if (showFolders)
            {
                var folderName = Path.GetFileName(row.Directory);
                Cell(folderTitle, InDefaultFolder(row) ? "默认目录" :
                    string.IsNullOrEmpty(folderName) ? row.Directory : folderName, secondary);
            }
            Cell(appTitle, row.Application, ink);
            Cell(stateTitle, row.State, contrast ? ink : row.Link?.StorageError == true ?
                palette.DestructiveInk : row.Link?.Enabled == true ? palette.Accent : secondary);
            e.DrawFocusRectangle();
        };

        bool InDefaultFolder(ApplicationEntry row) =>
            string.Equals(row.Directory, folders?.PathName, StringComparison.OrdinalIgnoreCase);
        list.MouseMove += (_, e) =>
        {
            int index = list.IndexFromPoint(e.Location);
            var hover = index < 0 ? null : (ApplicationEntry)list.Items[index];
            string path = e.X < appTitle.Left ? hover?.File : e.X < stateTitle.Left ? hover?.Link?.Program : null;
            panel.SetRowPath(list, path);
        };
        void SelectFile()
        {
            var row = Selected();
            var link = row?.Link;
            summary.Text = "";
            list.AccessibleDescription = row?.File;
            edit.Enabled = edit.Visible = location.Visible = copy.Visible = row != null;
            toggle.Visible = unlink.Visible = link != null;
            reuse.Visible = row != null && link == null && associate.Enabled;
            canRestore = row != null && link == null && associate.Enabled &&
                (detached.ContainsKey(row.File) || Path.GetExtension(row.File).Equals(".txt", StringComparison.OrdinalIgnoreCase));
            restore.Visible = canRestore;
            reuse.Text = canRestore ? "另选" : "关联此文档";
            reuse.AccessibleName = "为此文档选择应用";
            if (canRestore)
            {
                bool known = detached.TryGetValue(row.File, out var last);
                string name = last?.Name ?? Path.GetFileNameWithoutExtension(row.File);
                restoreName = known || InputApplications.FamiliarName(name) ? name : null;
                restore.AccessibleDescription = known ? $"重新关联 {last.Program}，保留原文并续写" :
                    $"匹配运行中的「{name}」，保留原文并续写";
            }
            Arrange();
            toggle.Text = link?.StorageError == true ? "重试同步" : link?.Enabled == true ? "暂停同步" : "继续同步";
            if (linking == null) dialog.AcceptButton = row != null ? edit : associate;
        }

        void RefreshFiles(string preferred = null, DocumentReply result = null)
        {
            int priorCount = list.Items.Count;
            var entries = Array.Empty<DocumentInfo>();
            bool unavailable = false;
            string builtIn = null;
            try
            {
                result ??= SystemInputHost.Current?.Documents(new(DocumentAction.List));
                unavailable = result == null || result.StorageError;
                if (result != null)
                {
                    builtIn = result.Folder;
                    entries = result.Items;
                }
            }
            catch (Exception error) when (ApplicationFileError(error)) { unavailable = true; }
            if (builtIn == null && draftPreferencesPath != null)
                builtIn = new ApplicationDocumentFiles(Path.GetDirectoryName(draftPreferencesPath)).Folder;
            folders = null;
            try { if (builtIn != null) folders = ApplicationFolder.Read(builtIn); }
            catch (Exception error) when (IsFileError(error)) { }
            var rows = ApplicationEntries(entries, folders, out bool unreadable);
            foreach (string file in detached.Keys)
                if (!rows.Exists(row => string.Equals(row.File, file, StringComparison.OrdinalIgnoreCase)) && File.Exists(file))
                    rows.Add(new(file, "—", null));
            associate.Enabled = !unavailable && folders != null;
            change.Enabled = folder.Enabled = folders != null;
            reset.Visible = folders is { IsCustom: true } or { Invalid: true };
            panel.SetRowPath(list, null);
            directory.AccessibleDescription = folders?.PathName;
            bool populated = rows.Count != 0;
            folderTitle.Visible = showFolders = rows.Exists(row => !InDefaultFolder(row));
            headings.Visible = list.Visible = fileRule.Visible = populated;
            associate.Selected = false;
            int index = rows.FindIndex(row => string.Equals(row.File, preferred, StringComparison.OrdinalIgnoreCase));
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                list.Items.AddRange(rows.ToArray());
                if (populated) list.SelectedIndex = Math.Max(0, index);
            }
            finally { list.EndUpdate(); }
            SelectFile();
            summary.Text = unavailable ? "关联暂不可用" : folders?.Invalid == true ? "请更改或还原目录" :
                unreadable ? "目录不可用" : "";
            if (priorCount == 0 || priorCount != rows.Count)
                SizeForPage(dialog.UserResized && priorCount > 0 && populated ?
                    dialog.Height - frame : ListHeight(rows.Count), MinimumHeight());
            else Arrange();
        }

        void Open(string file)
        {
            if (file == null) return;
            dialog.Tag = file;
            dialog.DialogResult = DialogResult.OK;
        }
        void Change(bool remove)
        {
            if (Selected() is not { Link: { } link } selected) return;
            var action = remove ? DocumentAction.Remove :
                link.Enabled && !link.StorageError ? DocumentAction.Pause : DocumentAction.Resume;
            if (!ChangeApplicationLink(link, action, dialog)) return;
            if (remove) detached[link.File] = new(link.Program, selected.Application);
            RefreshFiles(link.File);
            if (remove) summary.Text = "已解除，文件已保留";
        }
        void Back()
        {
            if (linking == null || initialProgram != null)
            {
                dialog.DialogResult = DialogResult.Cancel;
                return;
            }
            linking.Dispose();
            linking = null;
            dialog.Text = "关联文档";
            panel.Show();
            SizeForPage(previousHeight, MinimumHeight());
            SelectFile();
            trigger.Focus();
        }
        void Link(InputApplication app, string file, bool exists)
        {
            var result = LinkApplicationDocument(app.Program, app.Name, file, folders, exists);
            if (initialProgram != null)
            {
                dialog.DialogResult = DialogResult.OK;
                return;
            }
            if (linking != null) Back();
            RefreshFiles(file, result);
            list.Focus();
        }
        void Choose(string program, DocumentInfo existing, string preferredFile = null)
        {
            if (existing != null)
            {
                RefreshFiles(existing.File);
                list.Focus();
                return;
            }
            if (folders == null || linking != null) return;
            previousHeight = dialog.Height - frame;
            try
            {
                preferredFile ??= detached.FirstOrDefault(pair =>
                    string.Equals(pair.Value.Program, program, StringComparison.OrdinalIgnoreCase)).Key;
                linking = CreateLinkPanel(dialog, program, folders, preferredFile, background.Checked,
                    Back, Link, pickFile);
                panel.Hide();
                dialog.Text = "关联应用";
                SizeForPage(formHeight, formHeight);
                dialog.Controls.Add(linking);
                linking.BringToFront();
                linking.Controls["chooseFile"].Focus();
            }
            catch (Exception error) when (ApplicationFileError(error))
            {
                linking?.Dispose();
                linking = null;
                panel.Show();
                dialog.Text = "关联文档";
                summary.Text = "无法读取保存位置";
            }
        }
        // Keep the document window alive while choosing an application.
        // Do not open the editor's File menu or enumerate processes on refresh.
        void PickProgram(DraftSettingsButton button, string file = null, InputApplication[] candidates = null)
        {
            if (picker.Visible) { picker.Close(); return; }
            trigger = button;
            PopulateApplicationPicker(picker, dialog, (program, existing) => Choose(program, existing, file),
                candidates == null ? discover : () => candidates);
            button.Selected = true;
            picker.Show(button, new Point(0, button.Height + Px(2)));
        }
        void Restore()
        {
            if (Selected() is not { Link: null } row || !canRestore) return;
            try
            {
                if (!File.Exists(row.File)) { summary.Text = "找不到原文档"; return; }
                if (!detached.TryGetValue(row.File, out var app))
                {
                    // Compare the exact generated name before filtering assigned
                    // programs. Two installations must not become one apparent match.
                    var available = discover?.Invoke() ?? InputApplications.Discover();
                    var matches = available.Where(a => string.Equals(ApplicationFileName(a.Name),
                        Path.GetFileName(row.File), StringComparison.OrdinalIgnoreCase))
                        .DistinctBy(a => a.Program, StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                    if (matches.Length != 1)
                    {
                        summary.Text = matches.Length == 0 ? "未找到同名应用" : "有多个同名应用";
                        PickProgram(reuse, row.File, available);
                        return;
                    }
                    app = matches[0];
                }
                else if (!File.Exists(app.Program))
                {
                    summary.Text = "找不到原应用，请另选";
                    return;
                }
                Link(app, row.File, exists: true);
            }
            catch (Exception error) when (ApplicationFileError(error))
            {
                summary.Text = error is InvalidOperationException ? error.Message : "请检查原文件和权限";
            }
        }
        associate.Tag = reuse.Tag = picker;
        restore.Click += (_, _) => Restore();
        associate.Click += (_, _) => PickProgram(associate);
        reuse.Click += (_, _) => PickProgram(reuse, Selected()?.File);
        picker.Closed += (_, _) => trigger.Selected = false;
        list.SelectedIndexChanged += (_, _) => SelectFile();
        list.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && list.IndexFromPoint(e.Location) >= 0) Open(Selected()?.File);
        };
        edit.Click += (_, _) => Open(Selected()?.File);
        toggle.Click += (_, _) => Change(false);
        unlink.Click += (_, _) => Change(true);
        location.Click += (_, _) =>
        {
            if (Selected() is { } row) ShowApplicationFolder(dialog, row.Directory);
        };
        folder.Click += (_, _) => ShowApplicationFolder(dialog, folders.PathName, create: !folders.IsCustom);
        copy.Click += (_, _) =>
        {
            if (Selected() is not { } row) return;
            try
            {
                draftClipboard(row.File);
                summary.Text = "已复制完整路径";
            }
            catch (System.Runtime.InteropServices.ExternalException) { summary.Text = "剪贴板正忙"; }
        };
        void SaveFolder(string selected)
        {
            try
            {
                folders.Save(selected);
                RefreshFiles(Selected()?.File);
            }
            catch (Exception error) when (ApplicationFileError(error))
            {
                using var warning = CreateDraftMessage("无法保存该位置，请检查目录权限或刷新后重试。",
                    "无法更改默认目录", DraftMessageKind.Notice);
                warning.ShowDialog(dialog);
            }
        }
        change.Click += (_, _) =>
        {
            string chosen = (chooseFolder ?? ChooseApplicationFolder)(dialog, folders.PathName);
            if (chosen != null) SaveFolder(chosen);
        };
        reset.Click += (_, _) => SaveFolder(null);
        browse.Click += (_, _) =>
        {
            using var open = new OpenFileDialog
            {
                Title = "打开文档", Filter = "文本和 Markdown 文档|*.txt;*.md;*.markdown",
                CheckFileExists = true, RestoreDirectory = true, AddToRecent = false
            };
            if (open.ShowDialog(dialog) == DialogResult.OK) Open(open.FileName);
        };
        details.Click += (_, _) => ShowApplicationPrivacy(dialog, background.Checked);
        refresh.Click += (_, _) => RefreshFiles(Selected()?.File);
        dialog.KeyDown += (_, e) =>
        {
            if (picker.Visible) return;
            if (e.KeyData == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                Back();
            }
            else if (linking == null && e.KeyData == Keys.F5)
            {
                e.SuppressKeyPress = true;
                RefreshFiles(Selected()?.File);
            }
        };
        if (initialProgram == null) RefreshFiles(activeDraftTab?.Path);
        else
        {
            var current = SystemInputHost.Current.Documents(new(DocumentAction.List));
            folders = ApplicationFolder.Read(current.Folder);
            Choose(initialProgram, null);
        }
        dialog.Shown += (_, _) =>
        {
            Arrange();
            if (linking != null) linking.Controls["chooseFile"].Focus();
            else if (list.Visible) list.Focus();
            else associate.Focus();
        };
        return dialog;
    }
}
