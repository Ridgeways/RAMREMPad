using System;
using System.ComponentModel;
using System.IO;
using System.Linq;

// Application input is another source of edits in a regular DraftTab. There
// is no second editor or file format. The resident never activates a window.
public sealed partial class TypingWindow
{
    private sealed record LinkedFile(DocumentInfo Info, string DiskText);
    private SystemInputHost applicationHost;

    private static bool ApplicationFileError(Exception e) => IsFileError(e) ||
        e is InvalidOperationException or OperationCanceledException or TimeoutException or Win32Exception;

    private void AttachApplicationFiles(SystemInputHost host)
    {
        if (applicationHost == host) return;
        Activated -= OnLinkedTabActivated;
        if (applicationHost != null) applicationHost.DocumentChanged -= ApplicationLinksChanged;
        applicationHost = host;
        if (host != null)
        {
            host.DocumentChanged += ApplicationLinksChanged;
            if (host.HasActiveApplicationFiles) Activated += OnLinkedTabActivated;
        }
    }

    private void ApplicationLinksChanged(Guid id)
    {
        Activated -= OnLinkedTabActivated;
        if (applicationHost?.HasActiveApplicationFiles == true) Activated += OnLinkedTabActivated;
        ApplicationFilesChanged(id);
    }

    private void OnLinkedTabActivated(object sender, EventArgs args)
    {
        // The foreground input service owns pending edits. Catch up once on
        // returning to this tab instead of repainting on every external commit.
        if (activeDraftTab?.Link?.Info.Enabled == true) ApplicationFilesChanged(Guid.Empty);
    }

    private void BindLinkedFile(DraftTab tab, DraftTextFile opened)
    {
        tab.Link = null;
        if (tab.Path == null || applicationHost?.HasApplicationFiles != true) return;
        try
        {
            var info = applicationHost.FindApplicationFile(tab.Path);
            if (info == null) return;
            tab.SkipAutoReview = true;
            if (!info.Enabled)
            {
                tab.Link = new(info, null);
                return;
            }
            // Reuse the editor's read and digest when the resident confirms
            // the same file version. If a save raced opening, refresh below.
            tab.Link = new(info with { Version = 0, Size = opened.Size, Stamp = opened.Stamp },
                opened.Stamp == 0 ? null : opened.Text);
            RefreshLinkedTab(tab, false);
        }
        catch (Exception e) when (ApplicationFileError(e))
        {
            SetDraftAutoSaveIssue(tab, "应用同步暂不可用");
        }
    }

    private void ApplicationFilesChanged(Guid id)
    {
        if (IsDisposed || Disposing || applicationHost == null) return;
        foreach (var tab in draftTabs.ToArray())
        {
            if (tab.Link is not { } current || !tab.Open || id != Guid.Empty && id != current.Info.Id) continue;
            if (id == Guid.Empty && (!tab.Active || !Visible ||
                WindowState == System.Windows.Forms.FormWindowState.Minimized)) continue;
            try
            {
                if (id != Guid.Empty)
                {
                    var info = applicationHost.FindApplicationFile(tab.Path);
                    if (info == null)
                    {
                        tab.Link = null;
                        SetDraftAutoSaveIssue(tab, null);
                        continue;
                    }
                    if (!info.Enabled)
                    {
                        // Pause has flushed once. Reconcile that last save
                        // without querying the resident again on activation.
                        tab.Link = new(info, null);
                        if (current.Info.Enabled && !tab.Composing)
                            ApplyLinkedSnapshot(tab, current, new(new[] { info }, ""), false);
                        continue;
                    }
                    if (!current.Info.Enabled) tab.Link = new(info with { Version = 0 }, null);
                }
                if (!tab.Composing) RefreshLinkedTab(tab, false);
            }
            catch (Exception error) when (ApplicationFileError(error))
            {
                SetDraftAutoSaveIssue(tab, "应用同步暂不可用");
            }
        }
    }

    private void RefreshLinkedPath(string path, bool flush)
    {
        foreach (var window in OtherDraftWindows.Prepend(this))
            if (window.DraftTabForPath(path) is { Link: not null } tab) window.RefreshLinkedTab(tab, flush);
    }

    private void RefreshLinkedTab(DraftTab tab, bool flush)
    {
        if (tab.Link is not { Info.Enabled: true } previous || !flush && tab.Composing) return;
        DocumentReply snapshot;
        try
        {
            snapshot = applicationHost.Documents(new(flush ? DocumentAction.Flush : DocumentAction.Read,
                previous.Info.Id, Version: previous.Info.Version));
        }
        catch (Exception e) when (!IsFileError(e) && ApplicationFileError(e))
        {
            throw new IOException("应用同步暂不可用。", e);
        }
        ApplyLinkedSnapshot(tab, previous, snapshot, flush);
    }

    private void ApplyLinkedSnapshot(DraftTab tab, LinkedFile previous, DocumentReply snapshot, bool flush)
    {
        var info = snapshot.Items.Single();
        if (info.StorageError)
        {
            SetDraftAutoSaveIssue(tab, "同步中断，请检查文件后继续同步");
            if (flush) throw new IOException("应用文档不可写。");
            return;
        }
        if (snapshot.Text == null) return;
        string disk = previous.DiskText;
        byte[] digest = tab.Digest;
        if (disk == null || previous.Info.Stamp != info.Stamp || previous.Info.Size != info.Size)
        {
            var file = ReadDraftTextFile(tab.Path);
            var stat = new FileInfo(tab.Path);
            if (stat.Length != info.Size || stat.LastWriteTimeUtc.Ticks != info.Stamp)
                throw new IOException("同步中的文件已经变化。");
            disk = file.Text;
            RegisterDraftImages(tab.Path, disk);
            digest = file.Digest;
            tab.Encoding = file.Encoding;
            tab.NewLine = file.NewLine;
        }
        string incoming = snapshot.ApplyTo(disk);
        string local = tab.Session.Text;
        if (!MergeApplicationText(tab.SavedText, local, incoming, out var merged))
        {
            SetDraftAutoSaveIssue(tab, "同一处文字已被修改，请另存为");
            if (flush) throw new IOException("同步修改重叠。");
            return;
        }
        bool changed = local != merged;
        if (changed) ApplyApplicationText(tab, local, merged);
        tab.Digest = digest;
        tab.SavedText = incoming;
        tab.Link = new(info, info.Enabled ? disk : null);
        SetDraftAutoSaveIssue(tab, null);
        if (tab.View != null && changed)
        {
            UpdateDraftTabTitle(tab);
            if (tab.Active)
            {
                RefreshDraftFileTitle();
                RefreshDraftCharacterCount();
                QueueDraftChrome();
            }
        }
    }

    // A user editing an earlier word and the IME editing the last clause
    // must not lose either edit. Treat simultaneous appends as local first.
    private static bool MergeApplicationText(string original, string local, string incoming, out string result)
    {
        result = local;
        if (incoming == original || incoming == local) return true;
        if (local == original) { result = incoming; return true; }
        var a = ApplicationChange(original, local);
        var b = ApplicationChange(original, incoming);
        if (a.End <= b.Start)
            result = string.Concat(local.AsSpan(0, b.Start + a.Delta), incoming.AsSpan(b.Start));
        else if (b.End <= a.Start)
            result = string.Concat(incoming.AsSpan(0, a.Start + b.Delta), local.AsSpan(a.Start));
        else return false;
        return true;
    }

    private static (int Start, int End, int Delta) ApplicationChange(string a, string b)
    {
        int pos = 0;
        while (pos < a.Length && pos < b.Length && a[pos] == b[pos]) pos++;
        if (pos > 0 && char.IsHighSurrogate(a[pos - 1])) pos--;
        int tail = 0;
        while (tail < a.Length - pos && tail < b.Length - pos && a[^(1 + tail)] == b[^(1 + tail)]) tail++;
        if (tail > 0 && char.IsLowSurrogate(a[^tail])) tail--;
        return (pos, a.Length - tail, b.Length - a.Length);
    }

    private void ApplyApplicationText(DraftTab tab, string before, string after)
    {
        var (start, end, delta) = ApplicationChange(before, after);
        var document = tab.Document;
        int caret = document.SourceSelectionStart, length = document.SourceSelectionLength;
        int Map(int at) => at <= start ? at : at >= end ? at + delta : Math.Min(at, end + delta);
        var viewport = document.GetViewport();
        bool writing = writingEditor;
        writingEditor = tab.LoadingFile = true;
        try
        {
            document.ReplaceSourceRange(start, end - start, after[start..(end + delta)]);
            tab.Session.Update(document.DocumentText, start, end - start);
            document.SetSourceSelection(Map(caret), Map(caret + length) - Map(caret));
            document.RestoreViewport(viewport);
            if (tab.Active) PruneDraftReplies();
        }
        finally { tab.LoadingFile = false; writingEditor = writing; }
    }

    private void LinkedFileSaved(DraftTab tab)
    {
        if (tab.Link is not { } current) return;
        if (!string.Equals(tab.Path, current.Info.File, StringComparison.OrdinalIgnoreCase))
        {
            tab.Link = null; // Save As created an independent copy.
            return;
        }
        if (!current.Info.Enabled) return;
        try
        {
            var result = applicationHost.Documents(new(DocumentAction.Saved, current.Info.Id));
            var info = result.Items.Single();
            tab.Link = new(info with { Version = result.Trim == 0 && result.Text == "" ? info.Version : 0 }, tab.SavedText);
        }
        catch (Exception e) when (ApplicationFileError(e))
        {
            SetDraftAutoSaveIssue(tab, "文件已保存，应用同步中断");
        }
    }
}
