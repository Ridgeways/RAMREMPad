using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers.Binary;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Keep in sync with protocol.h. A single negotiated extension can carry the
// text next to a collapsed caret. No selection, window title or file path.
internal enum SystemInputCommand { Key = 1, Poll, Cancel, Toggle, Finish, Check, Settings, Pick }
internal readonly record struct SystemInputEvent(long Client, ulong Context, SystemInputCommand Command,
    int Key, int Modifiers, Rectangle Caret, Func<bool> IsCurrent, InputSurroundings Nearby = null,
    bool ClientPopup = false);
internal readonly record struct SystemInputReply(bool Handled, bool Composing, bool English, string Commit,
    bool RequestSurroundings = false, CandidatePopup.SearchFrame Frame = null);

internal sealed class InputSurroundings
{
    internal const int BeforeLimit = 64, AfterLimit = 16;
    internal const int WireSize = 4 + 2 * (BeforeLimit + AfterLimit);
    internal const int Modifier = 0x100;
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);
    internal readonly string Before, After;

    private InputSurroundings(string before, string after) => (Before, After) = (before, after);

    internal static InputSurroundings Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length != WireSize) return null;
        int left = BinaryPrimitives.ReadUInt16LittleEndian(data);
        int right = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if (left > BeforeLimit || right > AfterLimit || left + right == 0) return null;
        try
        {
            string before = Utf16.GetString(data.Slice(4, left * 2));
            string after = Utf16.GetString(data.Slice(4 + BeforeLimit * 2, right * 2));
            return Valid(before) && Valid(after) ? new(before, after) : null;
        }
        catch (DecoderFallbackException) { return null; }

        static bool Valid(string part)
        {
            foreach (char c in part)
                if (char.IsControl(c) || c is '\u2028' or '\u2029' or '\ufffc') return false;
            return true;
        }
    }
}

internal sealed class SystemInputPipe : IDisposable
{
    internal const int Magic = 0x31505252;
    private readonly CancellationTokenSource shutdown = new();
    private readonly SynchronizationContext ui;
    private readonly TypingWindow.SystemComposition engine;
    private readonly Func<uint, nint, bool> focused;
    private readonly bool isolatedProbe;
    private readonly Action<Point> openSettings;
    private long next;
    private long lastInput;
    internal bool RecentInput => Environment.TickCount64 - Interlocked.Read(ref lastInput) < 650;
    internal string Name { get; } = "RAMREMPad.Input." + Guid.NewGuid().ToString("N");

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint process);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        internal uint Size, Flags;
        internal nint Active, Focus, Capture, Menu, Move, Caret;
        internal int X, Y, Right, Bottom;
    }

    private static bool InForeground(uint pid, nint focus)
    {
        if (pid == Environment.ProcessId || pid == 0 || focus == 0) return false;
        uint thread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        if (thread == 0 || GetWindowThreadProcessId(focus, out uint focusPid) == 0 || focusPid != pid) return false;
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref info) && info.Focus == focus;
    }

    internal SystemInputPipe(TypingWindow.SystemComposition engine, Func<uint, nint, bool> validate = null, Action<Point> settings = null)
    {
        this.engine = engine;
        focused = validate ?? InForeground;
        isolatedProbe = validate != null;
        openSettings = settings;
        ui = SynchronizationContext.Current ?? throw new InvalidOperationException("缺少输入线程。");
        var first = CreateServer();
        _ = AcceptAsync(first, shutdown.Token);
    }

    private NamedPipeServerStream CreateServer() => new(Name, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 8192);

    internal void StartSearch()
    {
        try
        {
            var search = new SearchInputPipe();
            _ = AcceptAsync(search.Listen(true), shutdown.Token, search);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or UnauthorizedAccessException
            or IOException or System.Security.SecurityException or EntryPointNotFoundException)
        {
            // An unavailable shell endpoint must not disable regular desktop typing.
            System.Diagnostics.Trace.WriteLine("RAMREM Search: " + e.HResult);
        }
    }

    private async Task AcceptAsync(NamedPipeServerStream listener, CancellationToken stop, SearchInputPipe search = null)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await listener.WaitForConnectionAsync(stop).ConfigureAwait(false);
                var connected = listener;
                listener = search?.Listen(false) ?? CreateServer();
                _ = ServeAsync(connected, Interlocked.Increment(ref next), stop, search);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or
            System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
        finally { listener.Dispose(); }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, long id, CancellationToken stop, SearchInputPipe search)
    {
        using var connection = pipe;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint process)) return;
            if (search != null && !search.Accepts(pipe.SafePipeHandle, process)) return;
            var buffer = new byte[56];
            (nint Window, ulong Context) grant = default;
            (nint Window, ulong Context, Rectangle Caret) searchAnchor = default;
            while (!stop.IsCancellationRequested)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await pipe.ReadExactlyAsync(buffer, timeout.Token).ConfigureAwait(false);
                timeout.CancelAfter(1200);
                if (Read(0) != Magic) break;
                int seq = Read(4);
                var command = (SystemInputCommand)Read(8);
                if (command is SystemInputCommand.Key or SystemInputCommand.Check or SystemInputCommand.Poll)
                    Interlocked.Exchange(ref lastInput, Environment.TickCount64);
                int key = Read(12), mods = Read(16);
                uint stamp = unchecked((uint)Read(20));
                var caret = new Rectangle(Read(24), Read(28), Read(32), Read(36));
                nint hwnd = (nint)BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(40));
                ulong context = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(48));
                const int clientPopupFlag = 0x200;
                bool clientPopup = (mods & clientPopupFlag) != 0;
                if (clientPopup && search == null && !isolatedProbe) break;
                mods &= ~clientPopupFlag;
                bool withText = (mods & InputSurroundings.Modifier) != 0;
                // Search can compose and commit, but never send surrounding text
                // or invoke the focus-independent settings control operation.
                if ((search != null || clientPopup) && (withText || command == SystemInputCommand.Settings)) break;
                if (withText)
                {
                    if (grant == default || grant != (hwnd, context) || command != SystemInputCommand.Key ||
                        mods != InputSurroundings.Modifier || key is < 'a' or > 'z') break;
                    mods = 0;
                }
                if (command is not (SystemInputCommand.Check or SystemInputCommand.Poll)) grant = default;
                // The Windows language indicator can own focus on right click.
                // This control request carries no text, key, or document handle.
                if (command == SystemInputCommand.Settings && key == 0 && mods == 0 && hwnd == 0 && context == 0 &&
                    openSettings != null && unchecked((uint)Environment.TickCount - stamp) < 420)
                {
                    // Sample before acknowledging, not after UI setup or a
                    // mouse move. Existing installed TSF clients send no HWND.
                    var anchor = System.Windows.Forms.Cursor.Position;
                    var ack = new byte[16];
                    BinaryPrimitives.WriteInt32LittleEndian(ack, Magic);
                    BinaryPrimitives.WriteInt32LittleEndian(ack.AsSpan(4), seq);
                    BinaryPrimitives.WriteInt32LittleEndian(ack.AsSpan(8), 1);
                    await pipe.WriteAsync(ack, timeout.Token).ConfigureAwait(false);
                    ui.Post(_ => { if (!stop.IsCancellationRequested) openSettings(anchor); }, null);
                    continue;
                }
                if (command == SystemInputCommand.Pick && (!clientPopup || key <= 0 || mods != 0 ||
                    caret.X is < 0 or >= 4096 || caret.Y is < 0 or >= 4096)) break;
                if (command != SystemInputCommand.Pick && (command is < SystemInputCommand.Key or > SystemInputCommand.Check) ||
                    (mods & ~(command == SystemInputCommand.Toggle ? 8 : 5)) != 0 || context == 0 || caret.Width is < 0 or > 32768 ||
                    caret.Height is < 0 or > 32768 || Math.Abs((long)caret.X) > 1000000 || Math.Abs((long)caret.Y) > 1000000 ||
                    command == SystemInputCommand.Key && key is not (>= 32 and <= 126 or 0xff08 or 0xff09 or 0xff0d or
                        0xff1b or >= 0xff50 and <= 0xff57 or 0xffff)) break;

                bool Current() => !timeout.IsCancellationRequested &&
                    unchecked((uint)Environment.TickCount - stamp) < 420 && focused(process, hwnd);
                InputSurroundings nearby = null;
                if (withText)
                {
                    var block = new byte[InputSurroundings.WireSize];
                    try
                    {
                        await pipe.ReadExactlyAsync(block, timeout.Token).ConfigureAwait(false);
                        if (Current()) nearby = InputSurroundings.Decode(block);
                    }
                    finally { Array.Clear(block); }
                }
                var done = new TaskCompletionSource<SystemInputReply>(TaskCreationOptions.RunContinuationsAsynchronously);
                ui.Post(async _ =>
                {
                    try
                    {
                        if (command != SystemInputCommand.Cancel && !Current())
                        {
                            engine.Disconnect(id);
                            done.TrySetResult(default);
                            return;
                        }
                        var position = caret;
                        if (clientPopup && command is (SystemInputCommand.Key or SystemInputCommand.Poll))
                        {
                            searchAnchor = (hwnd, context, caret);
                            position = SearchInputPipe.SearchCaret(caret, hwnd);
                        }
                        else if (clientPopup && command == SystemInputCommand.Check)
                        {
                            // The panel can finish moving after the last key.
                            // Check carries no caret. Never reuse Pick's local coordinates.
                            position = searchAnchor.Window == hwnd && searchAnchor.Context == context
                                ? SearchInputPipe.SearchCaret(searchAnchor.Caret, hwnd) : Rectangle.Empty;
                        }
                        else if (command == SystemInputCommand.Cancel) searchAnchor = default;
                        var message = new SystemInputEvent(id, context, command, key, mods, position, Current, nearby, clientPopup);
                        var result = await engine.HandleAsync(message);
                        done.TrySetResult(result);
                    }
                    catch (Exception e) { done.TrySetException(e); }
                }, null);
                var reply = await done.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                using var frame = reply.Frame;
                string text = reply.Commit ?? "";
                if (text.Length > 4096) break;
                var response = new byte[16 + text.Length * 2];
                int flags = (reply.Handled ? 1 : 0) | (reply.Composing ? 2 : 0) | (reply.English ? 4 : 0);
                if (frame != null) flags |= 16;
                if (search != null || clientPopup || !reply.Composing || text.Length != 0 || !reply.RequestSurroundings) grant = default;
                else if (command == SystemInputCommand.Key || grant == (hwnd, context))
                {
                    flags |= 8;
                    grant = (hwnd, context);
                }
                BinaryPrimitives.WriteInt32LittleEndian(response, Magic);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(4), seq);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(8), flags);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(12), text.Length);
                Encoding.Unicode.GetBytes(text.AsSpan(), response.AsSpan(16));
                await pipe.WriteAsync(response, timeout.Token).ConfigureAwait(false);
                if (frame != null)
                    await pipe.WriteAsync(frame.Buffer.AsMemory(0, frame.Length), timeout.Token).ConfigureAwait(false);
                int Read(int offset) => BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException or UnauthorizedAccessException) { }
        finally
        {
            if (!stop.IsCancellationRequested) ui.Post(_ => engine.Disconnect(id), null);
        }
    }

    public void Dispose()
    {
        shutdown.Cancel();
        shutdown.Dispose();
    }
}
