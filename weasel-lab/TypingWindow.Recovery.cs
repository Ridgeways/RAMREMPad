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
    private sealed record ClosedFile(string Path, int Caret, int ScrollX, int ScrollY, bool SourceView,
        string RecoveryId = null, int Selection = 0);
    private sealed record ClosedWindow(ClosedFile[] Files, string ActivePath, int ActiveIndex = -1);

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
        openTabs = OtherDraftWindows.Select(window => window.openTabs).FirstOrDefault(state => state != null)
            ?? new OpenTabSession(Path.Combine(profileDirectory, "open-tabs.json"));
        openTabs.Add(this);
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
        Activated += (_, _) => openTabs.Activate(this);
        Deactivate += (_, _) =>
        {
            SaveDraftsOnLeave();
            openTabs.Flush();
        };
        Shown += (_, _) =>
        {
            if (restoreDrafts)
            {
                var session = DraftReopenFiles ? openTabs.Read() : null;
                RestoreDraftRecovery(session);
                if (session == null) ReopenClosedWindowFiles();
            }
            draftSaveReady = true;
            if (draftTabs.Any(tab => tab.Changed || tab.RecoveryFile != null)) QueueDraftSave();
            // If the process exits while opening these files, the next
            // launch must still have the previous complete inventory.
            if (restoreDrafts)
            {
                if (openTabs.Start() || !DraftReopenFiles) ClearClosedWindowFiles();
            }
            else openTabs.Save();
        };
        FormClosing += (_, e) =>
        {
            if (!e.Cancel && e.CloseReason != CloseReason.UserClosing) CheckpointDrafts();
        };
        FormClosed += (_, e) =>
        {
            draftSaveReady = false;
            timer.Stop();
            bool saved = SaveClosedWindowFiles();
            openTabs.Remove(this, saved);
            if (confirmClose && e.CloseReason == CloseReason.UserClosing)
                foreach (DraftTab tab in draftTabs) RemoveDraftRecovery(tab);
        };
        Disposed += (_, _) =>
        {
            timer.Dispose();
            openTabs.Remove(this, false);
        };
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
        return draftTabs.Where(tab => tab.Path != null).Select(tab => CaptureFilePosition(tab));
    }

    private ClosedFile CaptureFilePosition(DraftTab tab, string recoveryId = null)
    {
        Point scroll = tab == activeDraftTab ? tab.Document.GetViewport() : tab.Viewport;
        return new(tab.Path, tab.Document.SourceSelectionStart, scroll.X, scroll.Y, !tab.Document.IsRendered,
            recoveryId, tab.Document.SourceSelectionLength);
    }

    private bool SaveClosedWindowFiles()
    {
        if (updateCloseApproved && updateReopenFiles == null) return false;
        if (closingFinalTab || !DraftReopenFiles || (updateReopenFiles == null && !draftTabs.Any(tab => tab.Path != null)))
        {
            ClearClosedWindowFiles();
            return true;
        }
        var files = updateReopenFiles ?? OpenFilesForRestart().ToArray();
        try
        {
            CheckDraftRecoveryPath(closedWindowPath);
            var window = new ClosedWindow(files, activeDraftTab.Path);
            WriteDraftAtomically(closedWindowPath, JsonSerializer.SerializeToUtf8Bytes(window), DraftFileDigest(closedWindowPath));
            return true;
        }
        catch (Exception error) when (IsFileError(error)) { return false; }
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
                RestoreFilePosition(tab, file);
                if (string.Equals(path, window.ActivePath, StringComparison.OrdinalIgnoreCase)) selected ??= tab;
            }
            catch (Exception error) when (IsFileError(error)) { skipped++; }
        }
        if (selected != null) ActivateDraftTab(selected);
        if (skipped > 0) SetDraftStatus($"上次打开的文件中有 {skipped} 个已移走或无法读取");
    }

    private void RestoreFilePosition(DraftTab tab, ClosedFile file)
    {
        if (file.SourceView == tab.Document.IsRendered) ToggleDraftView();
        tab.Document.SetSourceSelection(file.Caret, file.Selection);
        tab.Viewport = new Point(Math.Max(0, file.ScrollX), Math.Max(0, file.ScrollY));
        tab.Document.RestoreViewport(tab.Viewport);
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
        openTabs?.Save();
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

    private void ReadDraftRecovery(List<(string File, DraftRecoveryEntry Entry)> pending, ref bool failed)
    {
        if (!Directory.Exists(draftRecoveryDirectory)) return;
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
    }

    private void RestoreDraftRecovery(OpenWindows session)
    {
        var pending = new List<(string File, DraftRecoveryEntry Entry)>();
        bool failed = false;
        ReadDraftRecovery(pending, ref failed);
        int restored = 0;
        if (session != null) RestoreOpenWindows(session, pending, ref restored, ref failed);
        foreach (var (file, entry) in pending.OrderBy(item => item.Entry.Order))
        {
            try
            {
                if (RestoreDraftRecoveryEntry(file, entry, out _) != null) restored++;
            }
            catch (Exception error) when (IsFileError(error)) { failed = true; }
        }
        if (restored > 0) SetDraftStatus(failed ? $"已恢复 {restored} 个草稿，部分记录无法读取" : $"已恢复 {restored} 个未保存草稿");
        else if (failed) SetDraftStatus("无法读取草稿恢复记录");
    }

    private DraftTab RestoreDraftRecoveryEntry(string recoveryFile, DraftRecoveryEntry entry, out DraftTextFile disk)
    {
        disk = null;
        if (entry.Path != null && Path.IsPathFullyQualified(entry.Path))
        {
            try { disk = ReadDraftTextFile(entry.Path); }
            catch (Exception error) when (IsFileError(error) || error is DecoderFallbackException) { }
        }
        if (disk != null && disk.Text == entry.Text)
        {
            // The final save may have reached disk just before the recovery file could be removed.
            File.Delete(recoveryFile);
            return null;
        }

        bool originalMatches = disk != null && SameDigest(entry.Digest, disk.Digest) && !DraftPathInUse(entry.Path, null);
        string recoveredName = originalMatches ? null : entry.RecoveredName;
        if (!originalMatches && entry.Path != null)
            recoveredName = $"{Path.GetFileName(entry.Path)}（恢复）";
        if (entry.Text.Length == 0 && !originalMatches && recoveredName == null)
        {
            File.Delete(recoveryFile);
            return null;
        }

        DraftTab tab = OpenDraftTab(originalMatches ? entry.Path : null,
            originalMatches ? disk : new DraftTextFile("", DraftUtf8, "\n", null), reuseEmptyTab: true);
        tab.RecoveryFile = recoveryFile;
        tab.RecoverySnapshot = entry;
        tab.RecoveredName = recoveredName;
        tab.Document.DocumentText = entry.Text;
        tab.Document.ClearUndo();
        RefreshDraftFileTitle();
        return tab;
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
