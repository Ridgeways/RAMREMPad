using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed record DraftRecoveryEntry(int Order, string Text, string Path, byte[] Digest, string RecoveredName);
    private sealed record ClosedFile(string Path, int Caret, int ScrollX, int ScrollY, bool SourceView);
    private sealed record ClosedWindow(ClosedFile[] Files, string ActivePath);

    private string draftRecoveryDirectory;
    private string closedWindowPath;
    private bool draftRecoveryWriteFailed;

    private void InitializeDraftRecovery(string profileDirectory, bool confirmClose, bool restoreDrafts)
    {
        draftRecoveryDirectory = Path.Combine(profileDirectory, "recovery");
        closedWindowPath = Path.Combine(profileDirectory, "last-window.json");
        const int saveInterval = 3000;
        var timer = new Timer { Interval = saveInterval };
        long deferredUntil = 0;
        timer.Tick += (_, _) =>
        {
            // A long draft can take several display frames to serialize and flush.
            // Catch the first pause, but keep saving even on a continuous scroll.
            if (DraftEditor.WritingWheelActive)
            {
                long now = Environment.TickCount64;
                if (deferredUntil == 0) deferredUntil = now + 1500;
                if (now < deferredUntil)
                {
                    timer.Interval = 100;
                    return;
                }
            }
            deferredUntil = 0;
            timer.Interval = saveInterval;
            AutoSaveDraftFiles();
            CheckpointDrafts();
        };
        Shown += (_, _) =>
        {
            if (restoreDrafts)
            {
                RestoreDraftRecovery();
                ReopenClosedWindowFiles();
            }
            timer.Start();
        };
        FormClosing += (_, e) =>
        {
            if (!e.Cancel && e.CloseReason != CloseReason.UserClosing) CheckpointDrafts();
        };
        FormClosed += (_, e) =>
        {
            timer.Stop();
            SaveClosedWindowFiles();
            if (confirmClose && e.CloseReason == CloseReason.UserClosing)
                foreach (DraftTab tab in draftTabs) RemoveDraftRecovery(tab);
        };
        Disposed += (_, _) => timer.Dispose();
    }

    private void ClearClosedWindowFiles()
    {
        if (closedWindowPath == null) return;
        try
        {
            CheckDraftRecoveryPath(closedWindowPath);
            File.Delete(closedWindowPath);
        }
        catch (Exception error) when (IsFileError(error)) { }
    }

    private IEnumerable<ClosedFile> OpenFilesForRestart()
    {
        return draftTabs.Where(tab => tab.Path != null).Select(tab =>
        {
            Point scroll = tab == activeDraftTab ? tab.Document.GetViewport() : tab.Viewport;
            return new ClosedFile(tab.Path, tab.Document.SourceSelectionStart, scroll.X, scroll.Y, !tab.Document.IsRendered);
        });
    }

    private void SaveClosedWindowFiles()
    {
        if (updateCloseApproved && updateReopenFiles == null) return;
        if (!DraftReopenFiles || (updateReopenFiles == null && !draftTabs.Any(tab => tab.Path != null)))
        {
            ClearClosedWindowFiles();
            return;
        }
        var files = updateReopenFiles ?? OpenFilesForRestart().ToArray();
        try
        {
            CheckDraftRecoveryPath(closedWindowPath);
            var window = new ClosedWindow(files, activeDraftTab.Path);
            WriteDraftAtomically(closedWindowPath, JsonSerializer.SerializeToUtf8Bytes(window), DraftFileDigest(closedWindowPath));
        }
        catch (Exception error) when (IsFileError(error)) { }
    }

    private void ReopenClosedWindowFiles()
    {
        if (!File.Exists(closedWindowPath)) return;
        ClosedWindow window;
        try
        {
            if (!DraftReopenFiles) return;
            CheckDraftRecoveryPath(closedWindowPath);
            window = JsonSerializer.Deserialize<ClosedWindow>(File.ReadAllBytes(closedWindowPath));
            if (window?.Files == null) return;
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException) { return; }
        finally { ClearClosedWindowFiles(); }

        // Recovered edits take precedence over reopening the on-disk copy.
        DraftTab selected = activeDraftTab.Changed ? activeDraftTab : null;
        int skipped = 0;
        foreach (var file in window.Files)
        {
            if (file?.Path == null || !Path.IsPathFullyQualified(file.Path)) continue;
            try
            {
                string path = Path.GetFullPath(file.Path);
                if (DraftPathInUse(path, null)) continue;
                if (!File.Exists(path)) { skipped++; continue; }
                var tab = OpenDraftTab(path, ReadDraftTextFile(path));
                if (file.SourceView == tab.Document.IsRendered) ToggleDraftView();
                tab.Document.SetSourceSelection(file.Caret, 0);
                tab.Viewport = new Point(Math.Max(0, file.ScrollX), Math.Max(0, file.ScrollY));
                tab.Document.RestoreViewport(tab.Viewport);
                if (string.Equals(path, window.ActivePath, StringComparison.OrdinalIgnoreCase)) selected ??= tab;
            }
            catch (Exception error) when (IsFileError(error)) { skipped++; }
        }
        if (selected != null) ActivateDraftTab(selected);
        if (skipped > 0) SetDraftStatus($"上次打开的文件中有 {skipped} 个已移走或无法读取");
    }

    private void CheckpointDrafts()
    {
        if (draftRecoveryDirectory == null) return;
        bool failed = false;
        for (int i = 0; i < draftTabs.Count; i++)
        {
            DraftTab tab = draftTabs[i];
            string text = tab.Session.Text;
            if (tab.RecoveredName == null && text == tab.SavedText)
            {
                failed |= !RemoveDraftRecovery(tab);
                continue;
            }
            var entry = new DraftRecoveryEntry(i, text, tab.Path, tab.Digest, tab.RecoveredName);
            if (entry == tab.RecoverySnapshot) continue;
            try
            {
                Directory.CreateDirectory(draftRecoveryDirectory);
                CheckDraftRecoveryPath(draftRecoveryDirectory);
                tab.RecoveryFile ??= Path.Combine(draftRecoveryDirectory, $"{Guid.NewGuid():N}.json");
                CheckDraftRecoveryPath(tab.RecoveryFile);
                WriteDraftAtomically(tab.RecoveryFile, JsonSerializer.SerializeToUtf8Bytes(entry), DraftFileDigest(tab.RecoveryFile));
                tab.RecoverySnapshot = entry;
            }
            catch (Exception error) when (IsFileError(error)) { failed = true; }
        }
        if (failed && !draftRecoveryWriteFailed) SetDraftStatus("无法更新草稿恢复记录");
        draftRecoveryWriteFailed = failed;
    }

    private bool RemoveDraftRecovery(DraftTab tab)
    {
        if (tab.RecoveryFile == null) return true;
        try
        {
            CheckDraftRecoveryPath(draftRecoveryDirectory);
            File.Delete(tab.RecoveryFile);
            tab.RecoveryFile = null;
            tab.RecoverySnapshot = null;
            return true;
        }
        catch (Exception error) when (IsFileError(error)) { return false; }
    }

    private void RestoreDraftRecovery()
    {
        if (!Directory.Exists(draftRecoveryDirectory)) return;
        var pending = new List<(string File, DraftRecoveryEntry Entry)>();
        bool failed = false;
        try
        {
            CheckDraftRecoveryPath(draftRecoveryDirectory);
            foreach (string path in Directory.EnumerateFiles(draftRecoveryDirectory, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
                try
                {
                    CheckDraftRecoveryPath(path);
                    var entry = JsonSerializer.Deserialize<DraftRecoveryEntry>(File.ReadAllBytes(path));
                    if (entry?.Text == null || entry.Text.Contains('\0')) { failed = true; continue; }
                    pending.Add((path, entry));
                }
                catch (Exception error) when (IsFileError(error) || error is JsonException) { failed = true; }
            }
        }
        catch (Exception error) when (IsFileError(error)) { failed = true; }

        int restored = 0;
        foreach (var (file, entry) in pending.OrderBy(item => item.Entry.Order))
        {
            try
            {
                if (RestoreDraftRecoveryEntry(file, entry)) restored++;
            }
            catch (Exception error) when (IsFileError(error)) { failed = true; }
        }
        if (restored > 0) SetDraftStatus(failed ? $"已恢复 {restored} 个草稿，部分记录无法读取" : $"已恢复 {restored} 个未保存草稿");
        else if (failed) SetDraftStatus("无法读取草稿恢复记录");
    }

    private bool RestoreDraftRecoveryEntry(string recoveryFile, DraftRecoveryEntry entry)
    {
        DraftTextFile disk = null;
        if (entry.Path != null && Path.IsPathFullyQualified(entry.Path))
        {
            try { disk = ReadDraftTextFile(entry.Path); }
            catch (Exception error) when (IsFileError(error) || error is DecoderFallbackException) { }
        }
        if (disk != null && disk.Text == entry.Text)
        {
            // The final save may have reached disk just before the recovery file could be removed.
            File.Delete(recoveryFile);
            return false;
        }

        bool originalMatches = disk != null && SameDigest(entry.Digest, disk.Digest) && DraftTabForPath(entry.Path) == null;
        string recoveredName = originalMatches ? null : entry.RecoveredName;
        if (!originalMatches && entry.Path != null)
            recoveredName = $"{Path.GetFileName(entry.Path)}（恢复）";
        if (entry.Text.Length == 0 && !originalMatches && recoveredName == null)
        {
            File.Delete(recoveryFile);
            return false;
        }

        DraftTab tab = OpenDraftTab(originalMatches ? entry.Path : null,
            originalMatches ? disk : new DraftTextFile("", DraftUtf8, "\n", null), reuseEmptyTab: true);
        tab.RecoveryFile = recoveryFile;
        tab.RecoverySnapshot = entry;
        tab.RecoveredName = recoveredName;
        tab.Document.DocumentText = entry.Text;
        tab.Document.ClearUndo();
        RefreshDraftFileTitle();
        return true;
    }

    private static void CheckDraftRecoveryPath(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("草稿恢复目录不能通过重定向路径读写。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}
