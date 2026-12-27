using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;

internal sealed record InputApplication(string Program, string Name);

internal static class InputApplications
{
    // Discover known text clients only while the picker is open. No typing
    // history is needed, even for clients minimized to the tray.
    private static readonly HashSet<string> TextClients = new(StringComparer.OrdinalIgnoreCase)
    {
        "Weixin", "WeChat", "WXWork", "QQ", "TIM", "Feishu", "DingTalk", "Telegram", "Discord",
        "ChatGPT", "Codex", "Claude", "msedge", "chrome", "firefox", "brave", "vivaldi", "opera",
        "WINWORD", "wps", "notepad", "notepad++", "Obsidian", "Typora", "MarkText", "Code", "Cursor"
    };

    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "svchost", "TextInputHost", "ctfmon", "SearchHost", "SearchApp", "SearchUI",
        "StartMenuExperienceHost", "ShellExperienceHost", "ApplicationFrameHost", "LockApp",
        "RuntimeBroker", "dllhost", "rundll32", "msiexec", "consent", "LogonUI", "WerFault",
        "SystemSettings", "RAMREM", "RAMREMPad"
    };

    // A label hint for retained files, never proof of an association.
    internal static bool FamiliarName(string name) => TextClients.Contains(name) || name == "微信";

    internal static bool CanLink(string program)
    {
        if (string.IsNullOrWhiteSpace(program) || !Path.IsPathFullyQualified(program) ||
            Path.GetPathRoot(program)?.Length != 3 || program[1] != ':' ||
            !string.Equals(Path.GetExtension(program), ".exe", StringComparison.OrdinalIgnoreCase)) return false;
        string name = Path.GetFileNameWithoutExtension(program);
        return name.Length > 0 && !Hosts.Contains(name) &&
            !name.EndsWith("update", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith("updater", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith("installer", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith("setup", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith("uninstall", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("unins000", StringComparison.OrdinalIgnoreCase);
    }

    // Deliberately skip titles, UI trees and other applications' history.
    private static IEnumerable<string> RunningClients()
    {
        using var self = Process.GetCurrentProcess();
        int session = self.SessionId;
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string path;
                try
                {
                    if (!TextClients.Contains(process.ProcessName) || process.SessionId != session) continue;
                    path = process.MainModule?.FileName;
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
                { continue; }
                if (path != null) yield return path;
            }
        }
    }

    internal static InputApplication[] Discover(IEnumerable<string> running = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Accept(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (!TextClients.Contains(name) || !CanLink(path) || !seen.Add(path)) return false;
            // The desktop app owns the input field. Its bundled CLI runs in
            // resources and can otherwise appear as a second Codex entry.
            if (name.Equals("Codex", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "resources",
                    StringComparison.OrdinalIgnoreCase)) return false;
            return File.Exists(path);
        }
        return (running ?? RunningClients())
            .Where(Accept)
            .Select(path => new InputApplication(path, DisplayName(path)))
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static string DisplayName(string program)
    {
        string name = Path.GetFileNameWithoutExtension(program);
        if (name.Equals("Weixin", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("WeChat", StringComparison.OrdinalIgnoreCase)) return "微信";
        if (CanLink(program))
        {
            try
            {
                var version = FileVersionInfo.GetVersionInfo(program);
                foreach (string candidate in new[] { version.FileDescription, version.ProductName })
                {
                    string label = candidate?.Trim();
                    if (!string.IsNullOrEmpty(label) && !label.Any(char.IsControl) &&
                        !label.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                        !label.Contains("Windows® Operating System", StringComparison.OrdinalIgnoreCase)) return label;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException) { }
        }
        return name;
    }

    internal static string[] Labels(IEnumerable<string> programs, InputApplication[] available = null)
    {
        var paths = programs.ToArray();
        // Discover already read file metadata for the running clients in this menu.
        var names = paths.Select(path => available?.FirstOrDefault(app =>
            string.Equals(app.Program, path, StringComparison.OrdinalIgnoreCase))?.Name ?? DisplayName(path)).ToArray();
        return names.Select((n,i) => names.Count(other => string.Equals(n, other, StringComparison.OrdinalIgnoreCase)) > 1
            ? n + " · " + Path.GetFileName(Path.GetDirectoryName(paths[i])) : n).ToArray();
    }
}
