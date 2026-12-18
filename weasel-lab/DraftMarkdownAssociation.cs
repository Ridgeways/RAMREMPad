using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

internal static class DraftMarkdownAssociation
{
    private const string DocumentClass = @"Software\Classes\RAMREMPad.Markdown";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr first, IntPtr second);

    internal static void MigrateLegacyName()
    {
        try
        {
            const uint associationsChanged = 0x08000000;
            if (RenameIfLegacy(Registry.CurrentUser))
                SHChangeNotify(associationsChanged, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException or IOException)
        {
            // A locked or removed file association must not prevent opening the editor.
        }
    }

    internal static bool RenameIfLegacy(RegistryKey user)
    {
        // Only the explicit registration script may create the class or change its open command.
        using var key = user.OpenSubKey(DocumentClass, writable: true);
        if (key == null || key.GetValue("FriendlyTypeName") != null ||
            key.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not "RAMREMPad Markdown 文档" ||
            key.GetValueKind("") != RegistryValueKind.String)
            return false;

        key.SetValue("", "Markdown文档", RegistryValueKind.String);
        return true;
    }
}
