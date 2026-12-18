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

// Keep in sync with protocol.h. Never send document text, file paths, window
// titles, keyboard state snapshots or selected text through this channel.
internal enum SystemInputCommand { Key = 1, Poll, Cancel, Toggle, Finish, Check, Settings }
internal readonly record struct SystemInputEvent(long Client, ulong Context, SystemInputCommand Command,
    int Key, int Modifiers, Rectangle Caret, Func<bool> IsCurrent);
internal readonly record struct SystemInputReply(bool Handled, bool Composing, bool English, string Commit);

internal sealed class SystemInputPipe : IDisposable
{
    internal const int Magic = 0x31505252;
    private readonly CancellationTokenSource shutdown = new();
    private readonly SynchronizationContext ui;
    private readonly TypingWindow.SystemComposition engine;
    private readonly Func<uint, nint, bool> focused;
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
        openSettings = settings;
        ui = SynchronizationContext.Current ?? throw new InvalidOperationException("缺少输入线程。");
        var first = CreateServer();
        _ = AcceptAsync(first, shutdown.Token);
    }

    private NamedPipeServerStream CreateServer() => new(Name, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 8192);

    private async Task AcceptAsync(NamedPipeServerStream listener, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await listener.WaitForConnectionAsync(stop).ConfigureAwait(false);
                var connected = listener;
                listener = CreateServer();
                _ = ServeAsync(connected, Interlocked.Increment(ref next), stop);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally { listener.Dispose(); }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, long id, CancellationToken stop)
    {
        using var connection = pipe;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint process)) return;
            var buffer = new byte[56];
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
                if (command is < SystemInputCommand.Key or > SystemInputCommand.Check ||
                    (mods & ~(command == SystemInputCommand.Toggle ? 8 : 5)) != 0 || context == 0 || caret.Width is < 0 or > 32768 ||
                    caret.Height is < 0 or > 32768 || Math.Abs((long)caret.X) > 1000000 || Math.Abs((long)caret.Y) > 1000000 ||
                    command == SystemInputCommand.Key && key is not (>= 32 and <= 126 or 0xff08 or 0xff09 or 0xff0d or
                        0xff1b or >= 0xff50 and <= 0xff57 or 0xffff)) break;

                bool Current() => !timeout.IsCancellationRequested &&
                    unchecked((uint)Environment.TickCount - stamp) < 420 && focused(process, hwnd);
                var message = new SystemInputEvent(id, context, command, key, mods, caret, Current);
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
                        var result = await engine.HandleAsync(message);
                        done.TrySetResult(result);
                    }
                    catch (Exception e) { done.TrySetException(e); }
                }, null);
                var reply = await done.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                string text = reply.Commit ?? "";
                if (text.Length > 4096) break;
                var response = new byte[16 + text.Length * 2];
                int flags = (reply.Handled ? 1 : 0) | (reply.Composing ? 2 : 0) | (reply.English ? 4 : 0);
                BinaryPrimitives.WriteInt32LittleEndian(response, Magic);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(4), seq);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(8), flags);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(12), text.Length);
                Encoding.Unicode.GetBytes(text.AsSpan(), response.AsSpan(16));
                await pipe.WriteAsync(response, timeout.Token).ConfigureAwait(false);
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
