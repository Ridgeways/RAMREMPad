using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;

// SearchHost runs at low integrity without access to the editor's HKCU
// configuration. Keep its restricted endpoint separate from all desktop,
// editor and model channels. No files or registry ACLs are changed.
internal sealed class SearchInputPipe
{
    private const string Family = "MicrosoftWindows.Client.CBS_cw5n1h2txyewy";
    private readonly uint session;
    private readonly string path;
    private readonly string security;

    internal SearchInputPipe()
    {
        using var process = Process.GetCurrentProcess();
        session = (uint)process.SessionId;
        path = @"\\.\pipe\RAMREMPad.Search." + session.ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var identity = WindowsIdentity.GetCurrent();
        string logon = LogonSid(identity);
        int hr = DeriveAppContainerSidFromAppContainerName(Family, out var sid);
        if (hr < 0) throw new Win32Exception(hr);
        try
        {
            // AppContainer access requires both the logon and package ACE.
            // The package cannot create new server instances (bit 0x04).
            var package = new SecurityIdentifier(sid);
            security = $"O:{identity.User.Value}D:P(A;;GA;;;{logon})(A;;0x120083;;;{package.Value})S:(ML;;NW;;;LW)";
        }
        finally { FreeSid(sid); }
    }

    // WindowsIdentity.Groups omits the SE_GROUP_LOGON_ID entry. Ask for the
    // single TOKEN_GROUPS entry directly and keep the SID inside its buffer.
    private static string LogonSid(WindowsIdentity identity)
    {
        const int tokenLogonSid = 28;
        int size = 3 * IntPtr.Size + SecurityIdentifier.MaxBinaryLength;
        nint buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(identity.AccessToken, tokenLogonSid, buffer, size, out int length))
                throw new Win32Exception();
            if (length < 3 * IntPtr.Size || Marshal.ReadInt32(buffer) != 1) throw new UnauthorizedAccessException();
            var sid = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            if (sid < buffer + 3 * IntPtr.Size || sid > buffer + length - 8) throw new UnauthorizedAccessException();
            return new SecurityIdentifier(sid).Value;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal NamedPipeServerStream Listen(bool first)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(security, 1, out var descriptor, IntPtr.Zero))
            throw new Win32Exception();
        try
        {
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            const uint duplex = 3, overlapped = 0x40000000, firstInstance = 0x80000, rejectRemote = 8;
            var handle = CreateNamedPipeW(path, duplex | overlapped | (first ? firstInstance : 0), rejectRemote,
                255, 4096, 8192, 0, ref attributes);
            try
            {
                if (handle.IsInvalid) throw new Win32Exception();
                return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
            }
            catch { handle.Dispose(); throw; }
        }
        finally { LocalFree(descriptor); }
    }

    internal bool Accepts(SafePipeHandle pipe, uint pid) =>
        GetNamedPipeClientSessionId(pipe, out uint value) && value == session && IsSearchProcess(pid);

    // Start and taskbar search reuse the same SearchHost window. Its bottom
    // edge moves between the work-area edge and the display edge. TSF can
    // still describe the previous input row after that move.
    internal static Rectangle SearchCaret(Rectangle caret, Rectangle focus, Rectangle monitor, Rectangle work, int dpi)
    {
        if (work.IsEmpty || work.Bottom >= monitor.Bottom || focus.Width <= 0 || focus.Height <= 0 ||
            focus.Right <= monitor.Left || focus.Left >= monitor.Right) return caret;
        int Dip(int value) => (value * dpi + 48) / 96;
        if (focus.Top >= work.Bottom && focus.Bottom <= monitor.Bottom)
            return focus.Contains(caret) ? caret :
                new Rectangle(Math.Clamp(caret.X, focus.Left, focus.Right - 1), focus.Top, 1, focus.Height);

        // Only adjust a docked search panel, never an unrelated floating
        // edit, an auto-hidden taskbar, or a window mid-animation.
        if (focus.Top < monitor.Top || focus.Top >= work.Bottom - Dip(96) || focus.Width < Dip(192))
            return caret;
        if (Math.Abs(focus.Bottom - monitor.Bottom) <= 1)
        {
            if (caret.Top >= work.Bottom && focus.Contains(caret)) return caret;
            // SearchHost includes the taskbar edit in the bottom strip.
            return new Rectangle(focus.Left + Dip(48), work.Bottom, 1, monitor.Bottom - work.Bottom);
        }
        if (Math.Abs(focus.Bottom - work.Bottom) <= 1)
        {
            // Preserve the real insertion point in Start's header. Only
            // project into the search box if TSF still points outside it.
            if (focus.Contains(caret) && caret.Top >= focus.Top + Dip(12) &&
                caret.Bottom <= focus.Top + Dip(68)) return caret;
            return new Rectangle(focus.Left + Dip(88), focus.Top + Dip(22), 1, Dip(30));
        }
        return caret;
    }

    internal static Rectangle SearchCaret(Rectangle caret, nint window)
    {
        if (!GetWindowRect(window, out var bounds)) return caret;
        var screen = Screen.FromHandle(window);
        var focus = Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
        int dpi = (int)GetDpiForWindow(window);
        return SearchCaret(caret, focus, screen.Bounds, screen.WorkingArea, dpi > 0 ? dpi : 96);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowBounds { internal int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out WindowBounds bounds);

    internal static bool IsSearchProcess(uint pid)
    {
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid) return false;
        var name = new StringBuilder(512);
        uint size = (uint)name.Capacity;
        if (GetPackageFamilyName(process, ref size, name) != 0 ||
            !Family.Equals(name.ToString(), StringComparison.OrdinalIgnoreCase)) return false;
        name.Clear();
        size = (uint)name.Capacity;
        return QueryFullProcessImageNameW(process, 0, name, ref size) &&
            "SearchHost.exe".Equals(Path.GetFileName(name.ToString()), StringComparison.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { internal int Size; internal nint Descriptor; internal int Inherit; }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [DllImport("advapi32.dll")] private static extern nint FreeSid(nint sid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, nint buffer,
        int size, out int length);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint pointer);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision,
        out nint descriptor, nint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint instances,
        uint outBuffer, uint inBuffer, uint timeout, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint size, StringBuilder family);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder name, ref uint size);
}
