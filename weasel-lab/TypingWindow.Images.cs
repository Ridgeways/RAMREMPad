using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private DraftImageLibrary draftImages;
    private Func<IDataObject> draftPasteData = Clipboard.GetDataObject;

    private void InitializeDraftImages(string profileDirectory)
    {
        draftImages = OtherDraftWindows.Select(window => window.draftImages).FirstOrDefault(store => store != null)
            ?? new DraftImageLibrary(profileDirectory);
        foreach (var tab in draftTabs) tab.Document.ImageLibrary = draftImages;
        var timer = new Timer { Interval = 60 * 60 * 1000 };
        timer.Tick += (_, _) => CleanDraftImages(DateTimeOffset.UtcNow);
        Shown += (_, _) =>
        {
            // Recovery has already rebuilt the windows and their tab inventories.
            if (OtherDraftWindows.All(window => window.draftImages != draftImages))
                CleanDraftImages(DateTimeOffset.UtcNow);
            timer.Start();
        };
        FormClosed += (_, _) =>
        {
            timer.Stop();
            foreach (var tab in draftTabs) ReleaseDraftImages(tab);
        };
        Disposed += (_, _) => timer.Dispose();
    }

    private void CleanDraftImages(DateTimeOffset now)
    {
        if (draftImages?.NeedsCleanup != true) return;
        try
        {
            var pending = new List<(string File, DraftRecoveryEntry Entry)>();
            bool failed = false;
            CheckDraftRecoveryPath(draftRecoveryDirectory);
            ReadDraftRecovery(pending, ref failed);
            if (failed) return;
            var keep = new HashSet<string>();
            foreach (var (_, entry) in pending) keep.UnionWith(draftImages.References(entry.Text));
            foreach (var window in OtherDraftWindows.Append(this).Where(w => w.draftImages == draftImages))
            {
                foreach (var tab in window.draftTabs)
                {
                    keep.UnionWith(draftImages.References(tab.Session.Text));
                    keep.UnionWith(tab.Document.ImageHistory);
                }
            }
            draftImages.Clean(keep, now);
        }
        catch (Exception ex) when (DraftImageLibrary.IsImageError(ex)) { /* Keep files on uncertain state. */ }
    }

    private void ReleaseDraftImages(DraftTab tab)
    {
        if (draftImages?.NeedsCleanup != true) return;
        try { draftImages.Retain(tab.Document.ImageHistory, DateTimeOffset.UtcNow); }
        catch (Exception ex) when (DraftImageLibrary.IsImageError(ex)) { }
    }

    private void RegisterDraftImages(string path, string text)
    {
        try { draftImages?.Track(path, text); }
        catch (Exception ex) when (DraftImageLibrary.IsImageError(ex))
        {
            SetDraftStatus("无法更新本机图片索引");
        }
    }

    private static bool HasPasteImage(IDataObject data) => data != null &&
        (data.GetDataPresent("PNG", false) || data.GetDataPresent("image/png", false) ||
         data.GetDataPresent(DataFormats.Bitmap) ||
         data.GetDataPresent(DataFormats.FileDrop, false) && ImageFiles(data).Length != 0);

    private static string[] ImageFiles(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop, false) is not string[] paths || paths.Length == 0 ||
            paths.Any(path => !Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) ||
                Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff")))
            return Array.Empty<string>();
        return paths;
    }

    private static Bitmap ClipboardBitmap(IDataObject data)
    {
        foreach (string format in new[] { "PNG", "image/png" })
        {
            if (!data.GetDataPresent(format, false)) continue;
            object raw = data.GetData(format, false);
            if (raw is Stream stream) return DraftImageLibrary.Decode(stream);
            if (raw is byte[] bytes)
            {
                using var buffer = new MemoryStream(bytes, writable: false);
                return DraftImageLibrary.Decode(buffer);
            }
        }
        return data.GetData(DataFormats.Bitmap) is Image image ? DraftImageLibrary.Rasterize(image) : null;
    }

    private bool TryPasteDraftImages()
    {
        if (draftImages == null || DraftEditor.ReadOnly) return false;
        try
        {
            var data = draftPasteData();
            if (!HasPasteImage(data)) return false;
            if (HasComposition || queuedConfirmation.HasValue)
            {
                SetDraftStatus("请先确认正在输入的文字");
                return true;
            }
            var links = new List<string>();
            string[] paths = data.GetDataPresent(DataFormats.FileDrop, false) ? ImageFiles(data) : Array.Empty<string>();
            if (paths.Length != 0)
            {
                foreach (string path in paths)
                {
                    using var stream = File.OpenRead(path);
                    using var copy = DraftImageLibrary.Decode(stream);
                    links.Add(DraftImageText.Markdown(draftImages.Save(copy)));
                }
            }
            else
            {
                using var bitmap = ClipboardBitmap(data);
                if (bitmap == null) return false;
                links.Add(DraftImageText.Markdown(draftImages.Save(bitmap)));
            }
            int start = DraftEditor.SourceSelectionStart, length = DraftEditor.SourceSelectionLength;
            int end = start + length;
            string before = start > 0 && draft.Text[start - 1] != '\n' ? "\n" : "";
            string after = end < draft.Text.Length && draft.Text[end] == '\n' ? "" : "\n";
            string inserted = before + string.Join("\n", links) + after;
            ReplaceDraftFormatting(start, length, inserted, start + inserted.Length + (after.Length == 0 ? 1 : 0), 0);
            DraftEditor.RevealWritingCaret();
            CheckpointDrafts();
        }
        catch (Exception ex) when (DraftImageLibrary.IsImageError(ex))
        {
            SetDraftStatus("无法粘贴图片，请检查图片格式、大小和本机目录权限");
        }
        return true;
    }
}
