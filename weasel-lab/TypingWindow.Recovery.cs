using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed record DraftRecoveryEntry(int Order, string Text, string Path, byte[] Digest, string RecoveredName);

    private string draftRecoveryDirectory;
    private bool draftRecoveryWriteFailed;

    private void InitializeDraftRecovery(string profileDirectory, bool confirmClose, bool restoreDrafts)
    {
        draftRecoveryDirectory = Path.Combine(profileDirectory, "recovery");
        var timer = new Timer { Interval = 3000 };
        timer.Tick += (_, _) =>
        {
            AutoSaveDraftFiles();
            CheckpointDrafts();
        };
        Shown += (_, _) =>
        {
            if (restoreDrafts) RestoreDraftRecovery();
            timer.Start();
        };
        FormClosing += (_, e) =>
        {
            if (!e.Cancel && e.CloseReason != CloseReason.UserClosing) CheckpointDrafts();
        };
        FormClosed += (_, e) =>
        {
            timer.Stop();
            if (confirmClose && e.CloseReason == CloseReason.UserClosing)
                foreach (DraftTab tab in draftTabs) RemoveDraftRecovery(tab);
        };
        Disposed += (_, _) => timer.Dispose();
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
