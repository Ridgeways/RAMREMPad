using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

public sealed partial class TypingWindow
{
    private static bool TryExternalDraftLink(string address, out Uri target) =>
        Uri.TryCreate(address, UriKind.Absolute, out target) && target.Scheme is "https" or "http" or "mailto";

    private static string DraftLinkFile(string address, string sourcePath)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var target))
        {
            // A drive-letter path used directly as a base treats %20 as literal
            // file-name text. Resolve relative Markdown URLs against a file URI.
            if (!Uri.TryCreate(sourcePath, UriKind.Absolute, out var source) || !source.IsFile ||
                !Uri.TryCreate(new Uri(source.AbsoluteUri), address, out target)) return null;
        }
        if (!target.IsFile || target.IsUnc || target.Host.Length != 0 || target.LocalPath.StartsWith('\\') ||
            !IsDraftFileDropPath(target.LocalPath)) return null;
        return target.LocalPath;
    }

    private void OpenDraftLink(string address)
    {
        if (!TryExternalDraftLink(address, out var target))
        {
            // Local text links belong to the editor. Never pass document-supplied
            // files, shell commands or arbitrary URI handlers to the OS.
            if (DraftLinkFile(address, activeDraftTab.Path) is string path) OpenDraftPath(path);
            else SetDraftStatus("无法打开此链接，请检查地址或切换源码查看");
            return;
        }
        try
        {
            using var handler = Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            SetDraftStatus("无法打开链接，请检查系统默认应用");
        }
    }
}
