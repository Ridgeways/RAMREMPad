using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private static string CompactDocumentPath(string path, int width, Font font)
    {
        if (string.IsNullOrEmpty(path)) return "";
        bool Fits(string s) => TextRenderer.MeasureText(s, font).Width <= width;
        if (Fits(path)) return path;
        string root = Path.GetPathRoot(path);
        string suffix = Path.GetFileName(path);
        string prefix = root + "…" + Path.DirectorySeparatorChar;
        string rest = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(rest) && rest.Length > root.Length)
        {
            string longer = Path.Combine(Path.GetFileName(rest), suffix);
            if (!Fits(prefix + longer)) break;
            suffix = longer;
            rest = Path.GetDirectoryName(rest);
        }
        return prefix + suffix;
    }

    private sealed class InputApplicationItem : ToolStripMenuItem
    {
        private readonly TypingWindow owner;
        private readonly string note;
        private readonly Bitmap icon;

        internal InputApplicationItem(TypingWindow owner, string program, string label, DocumentInfo link)
            : base(label)
        {
            this.owner = owner;
            note = link != null ? link.StorageError ? "同步中断  ›" : link.Enabled ? "已关联  ›" : "已暂停  ›" : "";
            Name = "inputApplication";
            AccessibleName = label + (note.Length > 0 ? " · " + note : "");
            AccessibleDescription = program;
            try
            {
                using var source = Icon.ExtractAssociatedIcon(program);
                icon = source?.ToBitmap();
            }
            catch (Exception e) when (e is IOException or ArgumentException or Win32Exception or
                UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException) { }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int Px(int n) => owner.DraftPopupPixels(n);
            var g = e.Graphics;
            if (Selected || Pressed)
                FillDraftPopup(g, Rectangle.Inflate(new Rectangle(Point.Empty, Size), -Px(2), -Px(1)),
                    Px(7), TrialDocumentEditor.Hover);
            int size = Px(17), left = Px(10), right = Math.Min(Width, Owner.ClientSize.Width - Bounds.X) - left;
            var box = new Rectangle(left, (Height - size) / 2, size, size);
            if (icon != null) g.DrawImage(icon, box);
            else g.DrawIcon(SystemIcons.Application, box);
            left = box.Right + Px(9);
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            if (note.Length > 0)
            {
                const TextFormatFlags noteFlags = flags & ~TextFormatFlags.EndEllipsis;
                int width = TextRenderer.MeasureText(g, note, Font, new Size(Px(180), Height), noteFlags).Width + Px(3);
                TextRenderer.DrawText(g, note, Font, new Rectangle(right - width, 0, width, Height),
                    TrialDocumentEditor.SecondaryInk, noteFlags | TextFormatFlags.Right);
                right -= width + Px(10);
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(left, 0, Math.Max(1, right - left), Height),
                TrialDocumentEditor.Ink, flags);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                icon?.Dispose();
                if (HasDropDownItems) DropDown.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private ToolStripMenuItem CreateApplicationMenu()
    {
        var menu = CreateDraftPopupMenu(minimumWidth: () => DraftPopupPixels(265));
        menu.Items.Add("选择程序…");
        var root = new ToolStripMenuItem("关联应用") { Name = "linkApplication", DropDown = menu };
        root.DropDownOpening += (_, _) => PopulateApplicationPicker(menu, this, (program, existing) =>
        {
            if (existing != null) SetDraftStatus("已关联 " + Path.GetFileName(existing.File));
            else Post(() => ShowApplicationDocuments(program));
        });
        root.Disposed += (_, _) => menu.Dispose();
        return root;
    }

    // The file menu has quick actions for existing links. The picker in the
    // document window lists only programs that can start a new association.
    private void PopulateApplicationPicker(ContextMenuStrip menu, Form owner,
        Action<string, DocumentInfo> choose, Func<InputApplication[]> discover = null)
    {
        foreach (var item in menu.Items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        menu.Items.Clear();
        menu.ShowItemToolTips = false;
        try
        {
            var current = SystemInputHost.Current?.Documents(new(DocumentAction.List));
            if (current == null || current.StorageError) throw new IOException();
            var assigned = current.Items.ToDictionary(link => link.Program, StringComparer.OrdinalIgnoreCase);
            var available = discover?.Invoke() ?? InputApplications.Discover();
            bool quickMenu = owner == this;
            var programs = available.Select(a => a.Program).Where(path => !assigned.ContainsKey(path));
            var paths = (quickMenu ? current.Items.Select(e => e.Program).Concat(programs) : programs)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var labels = InputApplications.Labels(paths, available);
            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                assigned.TryGetValue(path, out var link);
                if (quickMenu && i > 0 && i == assigned.Count) menu.Items.Add(new ToolStripSeparator());
                var item = new InputApplicationItem(this, path, labels[i], link);
                if (link == null) item.Click += (_, _) => choose(path, null);
                else item.DropDown = LinkedFileMenu(link);
                menu.Items.Add(item);
            }
            if (paths.Length != 0) menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("选择程序…", null, (_, _) =>
            {
                using var picker = new OpenFileDialog
                {
                    Title = "选择应用", Filter = "应用程序|*.exe", CheckFileExists = true,
                    RestoreDirectory = true, AddToRecent = false
                };
                if (picker.ShowDialog(owner) != DialogResult.OK) return;
                if (!InputApplications.CanLink(picker.FileName))
                {
                    using var warning = CreateDraftMessage("此程序不支持关联。", "关联应用", DraftMessageKind.Notice);
                    warning.ShowDialog(owner);
                    return;
                }
                assigned.TryGetValue(picker.FileName, out var known);
                choose(picker.FileName, known);
            }).Name = "chooseProgram";
        }
        catch (Exception error) when (ApplicationFileError(error))
        {
            menu.Items.Add("暂时无法读取应用关联").Enabled = false;
        }
    }

    private ContextMenuStrip LinkedFileMenu(DocumentInfo link)
    {
        var menu = CreateDraftPopupMenu(minimumWidth: () => DraftPopupPixels(236));
        menu.ShowItemToolTips = false;
        string name = CompactDocumentPath(link.File, DraftPopupPixels(276), Font);
        var open = menu.Items.Add("查看和编辑", null, (_, _) => OpenApplicationDocument(link.File));
        open.Name = "openLinkedFile";
        open.AccessibleDescription = link.File;
        menu.Items.Add(new ToolStripMenuItem(name) { Enabled = false, AccessibleDescription = link.File });
        menu.Items.Add("打开所在文件夹", null, (_, _) =>
            ShowApplicationFolder(this, Path.GetDirectoryName(link.File))).Name = "showLinkedFolder";
        menu.Items.Add(new ToolStripSeparator());
        bool resume = !link.Enabled || link.StorageError;
        menu.Items.Add(resume ? "继续同步" : "暂停同步", null, (_, _) =>
            ChangeApplicationLink(link, resume ? DocumentAction.Resume : DocumentAction.Pause)).Name = "toggleLinkedFile";
        menu.Items.Add("解除关联，保留文件", null, (_, _) =>
            ChangeApplicationLink(link, DocumentAction.Remove)).Name = "unlinkFile";
        return menu;
    }

    private bool ChangeApplicationLink(DocumentInfo info, DocumentAction action, Form owner = null)
    {
        try
        {
            var host = SystemInputHost.Current;
            if (action == DocumentAction.Remove && !info.StorageError) RefreshLinkedPath(info.File, true);
            host.Documents(new(action, info.Id));
            SetDraftStatus(action switch
            {
                DocumentAction.Pause => "已暂停同步",
                DocumentAction.Remove => "已解除关联，文档已保留",
                _ => "已继续同步"
            });
            return true;
        }
        catch (Exception e) when (ApplicationFileError(e))
        {
            using var warning = CreateDraftMessage("请检查文档是否仍在原位置、可读写，或稍后重试。",
                "无法更改关联", DraftMessageKind.Notice);
            warning.ShowDialog(owner ?? this);
            return false;
        }
    }

    // Both entry points have the same checks. An existing file can only be
    // opened, a new file can only be created exclusively, even after a race.
    private DocumentReply LinkApplicationDocument(string program, string name, string file, ApplicationFolder folders, bool exists)
    {
        var opened = DraftTabForPath(file) ?? OtherDraftWindows.Select(w => w.DraftTabForPath(file))
            .FirstOrDefault(t => t != null);
        DraftTextFile snapshot = null;
        if (opened != null)
        {
            if (opened.Changed || !exists || opened.Owner.HasComposition || opened.Owner.applicationHost == null)
                throw new InvalidOperationException("请先保存并完成编辑");
            snapshot = ReadDraftTextFile(file, new FileInfo(file));
            if (!SameDigest(opened.Digest, snapshot.Digest))
                throw new InvalidOperationException("文件已在外部更改，请重新打开");
        }
        if (!exists && string.Equals(Path.GetDirectoryName(file), folders.BuiltIn, StringComparison.OrdinalIgnoreCase))
            ApplicationFolder.Check(folders.BuiltIn, create: true);
        var result = SystemInputHost.Current.Documents(new(DocumentAction.Link, Program: program, File: file, Existing: exists));
        if (opened != null) opened.Owner.BindLinkedFile(opened, snapshot);
        SetDraftStatus("已关联 " + name);
        return result;
    }

    // Preview the suggested link in the current window. Only the explicit
    // confirm action may create the directory, file and application link.
    private Panel CreateLinkPanel(DraftMessageForm dialog, string program, ApplicationFolder folders, string preferredFile,
        bool keepRecording, Action back, Action<InputApplication, string, bool> link, Func<SaveFileDialog, string> pickFile)
    {
        int Px(int units) => DraftPopupPixels(units);
        var palette = DraftPalette.Current;
        var panel = new DocumentPanel { Name = "linkPanel", Dock = DockStyle.Fill, BackColor = palette.Paper };
        string name = InputApplications.DisplayName(program);
        var app = DocumentLabel("program", name, palette.Ink);
        var fileName = DocumentLabel("fileName", "", palette.Ink);
        var path = DocumentLabel("fileDirectory", "", palette.Ink);
        var appLabel = DocumentLabel("", "应用", palette.SecondaryInk);
        var fileLabel = DocumentLabel("", "文档", palette.SecondaryInk);
        var folderLabel = DocumentLabel("", "目录", palette.SecondaryInk);
        var info = DocumentLabel("linkInfo", "", palette.SecondaryInk);
        var scope = DocumentLabel("scope", "所有窗口  ·  本机明文  ·  " +
            RecordingScope(keepRecording), palette.SecondaryInk);
        var browse = DocumentButton("chooseFile", "另选文件…");
        var details = DocumentButton("linkPrivacy", "隐私", DraftSettingsButtonStyle.Subtle);
        var cancel = DocumentButton("back", "取消");
        var confirm = DocumentButton("confirm", "新建并关联", DraftSettingsButtonStyle.Primary);
        var divider = new Panel { BackColor = palette.Rule };
        panel.Controls.AddRange(new Control[] { browse, details, cancel, confirm, appLabel, app, fileLabel,
            fileName, folderLabel, path, scope, info, divider });
        dialog.CancelButton = null;
        dialog.AcceptButton = null;
        app.AccessibleDescription = program;
        panel.SetPath(app);
        string file = null;
        bool exists = false;
        void Arrange()
        {
            int left = Px(18), right = panel.Width - left;
            int x = left + Px(60), w = Math.Max(1, right - x);
            int h = Math.Max(Px(34), Font.Height + Px(10));
            int y = Px(9);
            appLabel.SetBounds(left, y, Px(52), h);
            app.SetBounds(x, y, w, h);
            y += h + Px(4);
            fileLabel.SetBounds(left, y, Px(52), h);
            browse.SetBounds(right - Px(112), y, Px(112), h);
            fileName.SetBounds(x, y, Math.Max(0, w - Px(124)), h);
            y += h + Px(4);
            folderLabel.SetBounds(left, y, Px(52), h);
            path.SetBounds(x, y, w, h);
            if (file != null) path.Text = CompactDocumentPath(Path.GetDirectoryName(file), w - Px(3), Font);
            panel.SetPath(path);
            y += h + Px(6);
            divider.SetBounds(left, y, Math.Max(0, right - left), 1);
            y += Px(6);
            scope.SetBounds(left, y, Math.Max(0, right - left - Px(75)), h);
            details.SetBounds(right - Px(64), y, Px(64), h);
            y = panel.Height - Px(14) - h;
            confirm.SetBounds(right - Px(122), y, Px(122), h);
            cancel.SetBounds(confirm.Left - Px(84), y, Px(76), h);
            info.SetBounds(left, y, Math.Max(0, cancel.Left - left - Px(6)), h);
        }
        void SetFile(string value, bool existingOnly = false)
        {
            file = value;
            exists = file != null && File.Exists(file);
            fileName.Text = file == null ? "未选择" : Path.GetFileName(file);
            fileName.AccessibleDescription = file;
            path.AccessibleDescription = file == null ? "" : Path.GetDirectoryName(file);
            path.Text = file == null ? "默认目录不可用" : "";
            panel.SetPath(fileName);
            info.ForeColor = palette.SecondaryInk;
            bool missing = existingOnly && !exists;
            info.Text = missing ? "文件已移走，请另选文件" :
                file == null ? "" : exists ? "保留原文，从末尾续写" : "新建文档";
            confirm.Text = exists ? "关联并续写" : "新建并关联";
            confirm.Enabled = file != null && !missing;
            Arrange();
        }
        SetFile(preferredFile ?? SuggestedApplicationFile(folders, name), preferredFile != null);
        browse.Click += (_, _) =>
        {
            try
            {
                using var picker = CreateApplicationFilePicker(file, name);
                var picked = pickFile != null ? pickFile(picker) :
                    picker.ShowDialog(dialog) == DialogResult.OK ? picker.FileName : null;
                if (picked != null) SetFile(Path.GetFullPath(picked));
            }
            catch (Exception error) when (ApplicationFileError(error))
            {
                info.ForeColor = palette.DestructiveInk;
                info.Text = "无法读取此位置";
            }
        };
        cancel.Click += (_, _) => back();
        details.Click += (_, _) => ShowApplicationPrivacy(dialog, keepRecording);
        confirm.Click += (_, _) =>
        {
            if (file == null) return;
            try
            {
                if (exists != File.Exists(file)) { SetFile(file, existingOnly: exists); return; }
                link(new(program, name), file, exists);
            }
            catch (Exception error) when (ApplicationFileError(error))
            {
                info.ForeColor = palette.DestructiveInk;
                info.Text = error is InvalidOperationException ? error.Message : "关联失败，请检查文件位置和权限";
            }
        };
        panel.Resize += (_, _) => Arrange();
        return panel;
    }
}
