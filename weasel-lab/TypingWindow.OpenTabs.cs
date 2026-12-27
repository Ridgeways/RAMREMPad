using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    // One live inventory for all windows. The normal "last window" record
    // remains independent and an interrupted startup can reread the inventory.
    private sealed record OpenWindows(ClosedWindow[] Windows, int ActiveWindow);
    private OpenTabSession openTabs;

    private sealed class OpenTabSession
    {
        private readonly string path;
        private readonly List<TypingWindow> windows = new();
        private readonly Timer timer = new() { Interval = 600 };
        private TypingWindow active;
        private bool ready, saving, failed;
        private byte[] written;

        internal OpenTabSession(string path)
        {
            this.path = path;
            timer.Tick += (_, _) => Save();
        }

        internal void Add(TypingWindow window)
        {
            windows.Add(window);
            active ??= window;
        }

        internal bool Start()
        {
            ready = true;
            Save();
            return written != null;
        }

        internal void Activate(TypingWindow window)
        {
            if (window == active || !windows.Contains(window)) return;
            active = window;
            Queue();
        }

        internal void Remove(TypingWindow window, bool closedNormally)
        {
            if (!windows.Remove(window)) return;
            if (windows.Count == 0)
            {
                ready = false;
                timer.Dispose();
                if (closedNormally) Clear();
                active = null;
                return;
            }
            if (active == window) active = windows[^1];
            if (!window.updateCloseApproved) Save();
        }

        internal OpenWindows Read()
        {
            if (!File.Exists(path)) return null;
            try
            {
                CheckDraftRecoveryPath(path);
                var state = JsonSerializer.Deserialize<OpenWindows>(File.ReadAllBytes(path));
                return state?.Windows == null ? null : state;
            }
            catch (Exception error) when (IsFileError(error) || error is JsonException) { return null; }
        }

        internal void Clear()
        {
            written = null;
            try
            {
                CheckDraftRecoveryPath(path);
                File.Delete(path);
            }
            catch (Exception error) when (IsFileError(error)) { ReportFailure(); }
        }

        // Position events can arrive at the display refresh rate. Start the
        // clock once so long stretches of typing or scrolling still checkpoint.
        internal void Queue()
        {
            if (ready && !saving && active.DraftReopenFiles && !timer.Enabled) timer.Start();
        }

        internal void Flush()
        {
            if (ready && timer.Enabled) Save();
        }

        internal void Save()
        {
            if (!ready || saving) return;
            timer.Stop();
            if (!active.DraftReopenFiles)
            {
                if (written != null || File.Exists(path)) Clear();
                return;
            }
            saving = true;
            try
            {
                var groups = new List<ClosedWindow>();
                int focused = 0;
                foreach (var window in windows)
                {
                    if (window.IsDisposed || window.Disposing) continue;
                    var files = new List<ClosedFile>();
                    int selected = -1;
                    foreach (var tab in window.draftTabs)
                    {
                        if (tab.Path == null && tab.RecoveryFile == null) continue;
                        if (tab == window.activeDraftTab) selected = files.Count;
                        files.Add(window.CaptureFilePosition(tab, Path.GetFileName(tab.RecoveryFile)));
                    }
                    if (files.Count == 0) continue;
                    if (window == active) focused = groups.Count;
                    groups.Add(new(files.ToArray(), null, selected));
                }
                // An empty inventory supersedes a previously closed secondary
                // window. Never resurrect explicitly closed tabs after a crash.
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new OpenWindows(groups.ToArray(), focused));
                if (written != null && bytes.AsSpan().SequenceEqual(written) && File.Exists(path)) return;
                CheckDraftRecoveryPath(path);
                WriteDraftAtomically(path, bytes, DraftFileDigest(path));
                written = bytes;
                failed = false;
            }
            catch (Exception error) when (IsFileError(error)) { ReportFailure(); }
            finally { saving = false; }
        }

        private void ReportFailure()
        {
            if (!failed && active is { IsDisposed: false }) active.SetDraftStatus("无法保存标签页恢复记录");
            failed = true;
        }
    }

    private void RestoreOpenWindows(OpenWindows state, List<(string File, DraftRecoveryEntry Entry)> pending,
        ref int restored, ref bool failed)
    {
        TypingWindow focused = null;
        bool first = true;
        int skipped = 0;
        for (int i = 0; i < state.Windows.Length; i++)
        {
            var group = state.Windows[i];
            if (group?.Files == null) continue;
            TypingWindow owner = null;
            DraftTab selected = null;
            for (int j = 0; j < group.Files.Length; j++)
            {
                var file = group.Files[j];
                if (file == null) continue;
                // Match only the recovery entries validated in our profile.
                // A draft can have landed just before the inventory was updated.
                int index = file.RecoveryId == null ? -1 : pending.FindIndex(item =>
                    string.Equals(Path.GetFileName(item.File), file.RecoveryId, StringComparison.OrdinalIgnoreCase));
                if (index < 0 && file.Path != null)
                    index = pending.FindIndex(item => string.Equals(item.Entry.Path, file.Path, StringComparison.OrdinalIgnoreCase));
                try
                {
                    string path = file.Path != null && Path.IsPathFullyQualified(file.Path) ? Path.GetFullPath(file.Path) : null;
                    if (path != null && DraftPathInUse(path, null)) continue;
                    if (index < 0 && (path == null || !File.Exists(path))) { skipped++; continue; }
                    // Don't create an extra window if its only file cannot be read.
                    DraftTextFile disk = index < 0 ? ReadDraftTextFile(path) : null;
                    owner ??= first || createDraftWindow == null ? this : createDraftWindow(this, null);
                    first = false;
                    DraftTab tab = null;
                    if (index >= 0)
                    {
                        var item = pending[index];
                        tab = owner.RestoreDraftRecoveryEntry(item.File, item.Entry, out disk);
                        if (tab != null) restored++;
                        if (!string.Equals(item.Entry.Path, path, StringComparison.OrdinalIgnoreCase)) disk = null;
                        pending.RemoveAt(index);
                    }
                    if (tab == null)
                    {
                        if (path == null || !File.Exists(path)) { skipped++; continue; }
                        tab = owner.OpenDraftTab(path, disk ?? ReadDraftTextFile(path));
                    }
                    owner.RestoreFilePosition(tab, file);
                    if (j == group.ActiveIndex) selected = tab;
                    // A changed original and the user's unsaved edits must
                    // remain separately accessible, with neither overwritten.
                    if (tab.Path == null && path != null && disk != null) owner.OpenDraftTab(path, disk);
                }
                catch (Exception error) when (IsFileError(error))
                {
                    skipped++;
                    if (index >= 0) failed = true;
                }
            }
            if (selected != null) owner.ActivateDraftTab(selected);
            if (i == state.ActiveWindow) focused = owner;
        }
        if (focused != null)
        {
            openTabs.Activate(focused);
            if (!focused.ContainsFocus && OtherDraftWindows.Any()) focused.Activate();
        }
        if (skipped > 0) SetDraftStatus($"上次打开的文件中有 {skipped} 个已移走或无法读取");
    }
}
