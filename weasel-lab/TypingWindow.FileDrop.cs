using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private void RegisterDraftFileDropTargets(Control control)
    {
        if (control is RichTextBox or DraftFileDropOverlay) return;
        if (!control.AllowDrop)
        {
            control.AllowDrop = true;
            control.DragEnter += UpdateDraftFileDropEffect;
            control.DragOver += UpdateDraftFileDropEffect;
            control.DragLeave += LeaveDraftFileDrop;
            control.DragDrop += OpenDroppedDraftFiles;
            control.ControlAdded += (_, e) => RegisterDraftFileDropTargets(e.Control);
        }

        foreach (Control child in control.Controls) RegisterDraftFileDropTargets(child);
    }

    private static string[] DraftFileDropPaths(DragEventArgs e) =>
        e.Data?.GetData(DataFormats.FileDrop, autoConvert: false) is string[] paths ? paths : Array.Empty<string>();

    private static bool IsDraftFileDropPath(string path)
    {
        ReadOnlySpan<char> extension = Path.GetExtension(path.AsSpan());
        return extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateDraftFileDropEffect(object sender, DragEventArgs e)
    {
        string[] paths = DraftFileDropPaths(e);
        bool canOpen = (e.AllowedEffect & DragDropEffects.Copy) != 0 && paths.Any(IsDraftFileDropPath);
        e.Effect = canOpen ? DragDropEffects.Copy : DragDropEffects.None;
        if (paths.Length == 0) HideDraftFileDropOverlay();
        else ShowDraftFileDropOverlay(canOpen);
    }

    private void OpenDroppedDraftFiles(object sender, DragEventArgs e)
    {
        HideDraftFileDropOverlay();
        e.Effect = DragDropEffects.None;
        if ((e.AllowedEffect & DragDropEffects.Copy) == 0) return;

        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in DraftFileDropPaths(e))
        {
            if (!IsDraftFileDropPath(path)) continue;
            string fullPath;
            try { fullPath = Path.GetFullPath(path); }
            catch (Exception error) when (IsFileError(error)) { continue; }
            if (!Directory.Exists(fullPath) && seen.Add(fullPath)) paths.Add(fullPath);
        }

        if (paths.Count == 0) return;
        e.Effect = DragDropEffects.Copy;
        BeginInvoke((Action)(() =>
        {
            foreach (string path in paths) OpenDraftPath(path);
        }));
    }

}
