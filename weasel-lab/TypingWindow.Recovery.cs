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
    private Timer draftSaveTimer;
    private bool draftSaveReady;
    private DraftSaveSchedule draftSaveSchedule;

    // One schedule drives both destinations. An edit moves the idle deadline
    // but never the limit measured from the first uncheckpointed edit.
    private struct DraftSaveSchedule
    {
        internal const int Idle = 2_000, MinimumInterval = 5_000, Limit = 15_000;
        private long due, limit, nextWrite;
        internal bool Pending => limit != 0;

        // Return true when new input pulls a pending failure retry forward.
        internal bool Edited(long now)
        {
            long previous = due;
            if (!Pending) limit = now + Limit;
            due = Math.Min(now + Idle, limit);
            return due < previous;
        }

        internal void Retry(long now) => due = limit = now + Limit;

        internal void ClearPending() => due = limit = 0;

        // A short pause should not cause a burst of full-file writes. Share
        // this deadline between the original and recovery files.
        internal void Written(long now) => nextWrite = now + MinimumInterval;

        internal int Remaining(long now, bool scrolling)
        {
            long earliest = Math.Max(due, nextWrite);
            if (now < earliest) return (int)(earliest - now);
            // Allow a short pause for wheel motion without exceeding the limit.
            long latest = Math.Min(limit, due + 1_500);
            return scrolling && now < latest ? (int)Math.Min(100, latest - now) : 0;
        }
    }

    private void QueueDraftSave()
    {
        if (!draftSaveReady) return;
        long now = Environment.TickCount64;
        bool earlier = draftSaveSchedule.Edited(now);
        // A pending tick will recheck the deadlines. Avoid resetting a timer
        // for every keystroke, especially at the continuous typing limit.
        if (draftSaveTimer.Enabled && !earlier) return;
        draftSaveTimer.Interval = Math.Max(1, draftSaveSchedule.Remaining(now, false));
        draftSaveTimer.Start();
    }

    private void SaveDraftsOnLeave()
    {
        if (!draftSaveReady || !draftSaveSchedule.Pending || draftFileDialogDepth != 0 ||
            showingDraftSettings || updateCloseApproved) return;
        FlushScheduledDrafts();
    }

    private void ClearScheduledDraftSave()
    {
        draftSaveTimer.Stop();
        draftSaveSchedule.ClearPending();
    }

    private void FlushScheduledDrafts()
    {
        ClearScheduledDraftSave();
        bool retry = !AutoSaveDraftFiles();
        CheckpointDrafts();
        if (retry || draftRecoveryWriteFailed)
        {
            draftSaveSchedule.Retry(Environment.TickCount64);
            draftSaveTimer.Interval = DraftSaveSchedule.Limit;
            draftSaveTimer.Start();
        }
    }

    private void InitializeDraftRecovery(string profileDirectory, bool confirmClose, bool restoreDrafts)
    {
        draftRecoveryDirectory = Path.Combine(profileDirectory, "recovery");
        closedWindowPath = Path.Combine(profileDirectory, "last-window.json");
        var timer = draftSaveTimer = new Timer();
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!draftSaveReady || !draftSaveSchedule.Pending) return;
            int wait = draftSaveSchedule.Remaining(Environment.TickCount64, DraftEditor.WritingWheelActive);
            if (wait == 0) { FlushScheduledDrafts(); return; }
            timer.Interval = wait;
            timer.Start();
        };
        Deactivate += (_, _) => SaveDraftsOnLeave();
        Shown += (_, _) =>
        {
            if (restoreDrafts)
            {
                RestoreDraftRecovery();
                ReopenClosedWindowFiles();
            }
            draftSaveReady = true;
            if (draftTabs.Any(tab => tab.Changed || tab.RecoveryFile != null)) QueueDraftSave();
        };
        FormClosing += (_, e) =>
        {
            if (!e.Cancel && e.CloseReason != CloseReason.UserClosing) CheckpointDrafts();
        };
        FormClosed += (_, e) =>
        {
            draftSaveReady = false;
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
                draftSaveSchedule.Written(Environment.TickCount64);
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
