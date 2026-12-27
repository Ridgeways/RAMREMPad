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
internal enum SystemInputCommand { Key = 1, Poll, Cancel, Toggle, Finish, Check, Settings, Pick, Applied, Deleted }
internal readonly record struct SystemInputEvent(long Client, ulong Context, SystemInputCommand Command,
    int Key, int Modifiers, Rectangle Caret, Func<bool> IsCurrent, InputSurroundings Nearby = null,
    bool ClientPopup = false, bool Linked = false, bool ApplicationUi = false);
internal readonly record struct SystemInputReply(bool Handled, bool Composing, bool English, string Commit,
    bool RequestSurroundings = false, CandidatePopup.SearchFrame Frame = null, bool Raw = false,
    bool Private = false, byte[] CandidatePage = null);

internal sealed class InputSurroundings
{
    internal const int BeforeLimit = 64, AfterLimit = 16;
    internal const int WireSize = 4 + 2 * (BeforeLimit + AfterLimit);
    internal const int Modifier = 0x100;
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);
    internal readonly string Before, After;

    private InputSurroundings(string before, string after) => (Before, After) = (before, after);

    internal static InputSurroundings FromDocument(ReadOnlySpan<char> text, int at, int removed)
    {
        int left = Math.Max(0, at - TypingWindow.DraftContextCharacters), end = at + removed;
        int right = Math.Min(text.Length, end + AfterLimit);
        // The user can edit an associated note in RAMREMPad. Its stored
        // history can therefore contain images even though TSF ignores paste.
        if (DraftImageText.MayContainImage(text))
        {
            string source = text.ToString();
            DraftImageText.Clip(source, ref left, ref at, true);
            DraftImageText.Clip(source, ref end, ref right, false);
        }
        if (left < at && char.IsLowSurrogate(text[left])) left++;
        for (int i = end; i < right; i++)
            if (char.IsControl(text[i]) || text[i] is '\u2028' or '\u2029' or '\ufffc') { right = i; break; }
        if (right > end && right < text.Length && char.IsLowSurrogate(text[right])) right--;
        return at == left && right == end ? null : new(text[left..at].ToString(), text[end..right].ToString());
    }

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
            return Valid(before) && Valid(after) && !DraftImageText.ContainsImageFragment(before + after)
                ? new(before, after) : null;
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
    private ApplicationDocuments documents;
    private volatile Routes routes;
    private event Action<Routes> linksChanged;
    private const int NormalIdleMs = 10_000, LinkedIdleMs = 300_000;

    // Only configuration commands publish a new route. A client retains
    // the token, not the store or any document buffers, between packets.
    private sealed class Routes(ApplicationDocuments store)
    {
        internal readonly object Token = new();
        internal readonly ApplicationDocuments Store = store;
        internal readonly bool Active = store.HasEnabled;
    }

    internal void SetDocuments(ApplicationDocuments value)
    {
        if (value == documents) return;
        if (documents != null) documents.RoutesChanged -= PublishRoutes;
        documents = value;
        if (documents != null) documents.RoutesChanged += PublishRoutes;
        PublishRoutes();
    }

    private void PublishRoutes()
    {
        routes = documents?.HasLinks == true ? new(documents) : null;
        linksChanged?.Invoke(routes);
    }


    private sealed class DocumentClient(string program)
    {
        internal readonly string Program = program;
        internal object Token;
        internal ApplicationDocuments.Cursor Cursor;
        internal bool Offered, RequestContext, Associated;
        internal ApplicationDocuments.Target Target;
        internal (int Key, nint Window, ulong Context, string Text,
            bool Raw, long Since) Pending;

        // An idle pipe may receive no more packets after unlinking. Shorten
        // its existing read timeout without interrupting a commit in flight.
        private SystemInputPipe owner;
        private CancellationTokenSource idle;

        internal void BeginWait(SystemInputPipe server, CancellationTokenSource timeout)
        {
            if (owner == null)
            {
                owner = server;
                owner.linksChanged += RecheckWait;
            }
            lock (this)
            {
                if (server.routes?.Token == Token)
                {
                    idle = timeout;
                    timeout.CancelAfter(LinkedIdleMs);
                }
                else timeout.CancelAfter(NormalIdleMs);
            }
        }

        private void RecheckWait(Routes current)
        {
            if (current?.Active == true && current.Store.IsEnabled(Program)) return;
            lock (this)
            {
                idle?.CancelAfter(NormalIdleMs);
                idle = null;
            }
        }

        internal void EndWait()
        {
            lock (this) idle = null;
        }

        internal void Detach()
        {
            if (owner == null) return;
            owner.linksChanged -= RecheckWait;
            EndWait();
            owner = null;
        }

        internal void Select(Routes route)
        {
            Token = route.Token;
            // Resolve both matches and misses once per configuration.
            Cursor = route.Store.Bind(Program, Cursor, out Associated);
            if (Cursor == null)
            {
                Detach();
                Offered = RequestContext = false;
                Target = default;
            }
        }

        internal void Reply(SystemInputCommand command,
            SystemInputReply reply, int offset, int seq, nint hwnd, ulong context, string text, ref int flags)
        {
            const int linked = 32, reset = 64, acceptsInlinePosition = 128;
            if (command == SystemInputCommand.Check)
            {
                if (Offered) flags |= linked | acceptsInlinePosition;
                return;
            }
            Offered = Target.Valid && !reply.Private;
            if (command != SystemInputCommand.Poll)
                RequestContext = Offered && reply.RequestSurroundings;
            if (!Offered) return;
            flags |= linked | acceptsInlinePosition;
            if (offset >= 0 && Target.Run == 0 && !Target.Suppressed) flags |= reset;
            if (text.Length != 0 && reply.Handled)
                Pending = (seq, hwnd, context, text, reply.Raw, Environment.TickCount64);
        }
    }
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

    internal SystemInputPipe(TypingWindow.SystemComposition engine, Func<uint, nint, bool> validate = null,
        Action<Point> settings = null, ApplicationDocuments documents = null)
    {
        this.engine = engine;
        SetDocuments(documents);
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

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
        [Out] char[] name, ref int size);

    private string ProgramFor(uint pid)
    {
        // The PID comes from the pipe. No module enumeration or process memory access.
        using var client = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (client.IsInvalid) return null;
        for (int capacity = 512; capacity <= 32768; capacity *= 8)
        {
            int size = capacity;
            var path = new char[capacity];
            if (QueryFullProcessImageNameW(client, 0, path, ref size)) return new string(path, 0, size);
            if (Marshal.GetLastWin32Error() != 122) break;
        }
        return null;
    }

    // Exactly one UI request is in flight on each pipe. The next header
    // is read only after the reply has been sent. A timeout retires the
    // whole connection, so a late UI callback cannot see a newer key.
    private sealed class Dispatch
    {
        private readonly SystemInputPipe server;
        private readonly long id;
        private readonly uint process;
        private readonly CancellationToken timeout;
        private readonly SendOrPostCallback handle;
        internal readonly Func<bool> Current;
        internal uint Stamp;
        internal nint Window;
        private SystemInputEvent message;
        private (nint Window, ulong Context, Rectangle Caret) searchAnchor;

        internal Dispatch(SystemInputPipe server, long id, uint process, CancellationToken timeout)
        {
            this.server = server;
            this.id = id;
            this.process = process;
            this.timeout = timeout;
            handle = Handle;
            Current = IsCurrent;
        }

        private bool IsCurrent() => !timeout.IsCancellationRequested &&
            unchecked((uint)Environment.TickCount - Stamp) < 420 && server.focused(process, Window);

        internal Task<SystemInputReply> Send(SystemInputEvent packet)
        {
            message = packet;
            var done = new TaskCompletionSource<SystemInputReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.ui.Post(handle, done);
            return done.Task.WaitAsync(timeout);
        }

        private async void Handle(object state)
        {
            var done = (TaskCompletionSource<SystemInputReply>)state;
            var e = message;
            message = default;
            try
            {
                if (e.Command != SystemInputCommand.Cancel && !IsCurrent())
                {
                    server.engine.Disconnect(id);
                    done.TrySetResult(default);
                    return;
                }
                if (e.ClientPopup && e.Command is (SystemInputCommand.Key or SystemInputCommand.Poll))
                {
                    searchAnchor = (Window, e.Context, e.Caret);
                    e = e with { Caret = SearchInputPipe.SearchCaret(e.Caret, Window) };
                }
                else if (e.ClientPopup && e.Command == SystemInputCommand.Check)
                {
                    // Check carries no caret. Never reuse Pick's local coordinates.
                    e = e with { Caret = searchAnchor.Window == Window && searchAnchor.Context == e.Context
                        ? SearchInputPipe.SearchCaret(searchAnchor.Caret, Window) : Rectangle.Empty };
                }
                else if (e.Command == SystemInputCommand.Cancel) searchAnchor = default;
                var reply = await server.engine.HandleAsync(e);
                done.TrySetResult(reply);
            }
            catch (Exception error) { done.TrySetException(error); }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, long id, CancellationToken stop, SearchInputPipe search)
    {
        using var connection = pipe;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        DocumentClient client = null;
        try
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint process)) return;
            if (search != null && !search.Accepts(pipe.SafePipeHandle, process)) return;
            var buffer = new byte[56];
            (nint Window, ulong Context) grant = default;
            var dispatch = new Dispatch(this, id, process, timeout.Token);
            while (!stop.IsCancellationRequested)
            {
                if (client?.Offered == true) client.BeginWait(this, timeout);
                else timeout.CancelAfter(NormalIdleMs);
                await pipe.ReadExactlyAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (client?.Offered == true) client.EndWait();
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
                const int candidatePageFlag = 0x1000;
                bool applicationUi = (mods & candidatePageFlag) != 0;
                if (applicationUi && (clientPopup || command is not (SystemInputCommand.Key or SystemInputCommand.Poll or
                    SystemInputCommand.Check or SystemInputCommand.Finish or SystemInputCommand.Toggle))) break;
                mods &= ~candidatePageFlag;
                bool withText = (mods & InputSurroundings.Modifier) != 0;
                if (applicationUi && withText) break;
                const int documentFlag = 0x400, inlinePosition = 0x800;
                bool documentPosition = client != null && (mods & (documentFlag | inlinePosition)) != 0;
                int offset = -1, length = 0;
                // Drain the final negotiated packet even if the user unlinked
                // while the client was inserting text. Never misalign the pipe.
                if (client != null && (documentPosition || command is SystemInputCommand.Applied or SystemInputCommand.Deleted))
                {
                    if (!client.Offered || clientPopup || search != null || withText) break;
                    if (command is SystemInputCommand.Applied or SystemInputCommand.Deleted)
                    {
                        if (mods != 0 || context == 0 || hwnd == 0 ||
                            unchecked((uint)Environment.TickCount - stamp) > 1000) break;
                        var owner = routes?.Store;
                        if (command == SystemInputCommand.Applied)
                        {
                            var pending = client.Pending;
                            if (pending.Text == null || pending.Key != key || pending.Window != hwnd ||
                                pending.Context != context || Environment.TickCount64 - pending.Since > 1500) break;
                            owner?.Applied(client.Target, client.Cursor, hwnd, context, key, pending.Text, pending.Raw);
                        }
                        else if (owner != null && focused(process, hwnd))
                            owner.Deleted(client.Cursor, hwnd, context, key, new(caret.X, caret.Y));
                        client.Pending = default;
                        continue;
                    }
                    if (command is not (SystemInputCommand.Key or SystemInputCommand.Finish or
                        SystemInputCommand.Toggle or SystemInputCommand.Poll)) break;
                    if ((mods & inlinePosition) != 0)
                    {
                        if ((mods & documentFlag) != 0) break;
                        offset = (key >>> 16) - 1;
                        length = mods >>> 16;
                        key &= 0xffff;
                        mods &= 0xffff;
                    }
                    else
                    {
                        await pipe.ReadExactlyAsync(buffer.AsMemory(0, 8), timeout.Token).ConfigureAwait(false);
                        offset = Read(0);
                        length = Read(4);
                    }
                    mods &= ~(documentFlag | inlinePosition);
                    if (!new ApplicationDocuments.Position(offset, length).Valid) break;
                }
                if (client?.Pending.Text != null) client.Pending = default;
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

                dispatch.Stamp = stamp;
                dispatch.Window = hwnd;
                InputSurroundings nearby = null;
                if (withText)
                {
                    var block = new byte[InputSurroundings.WireSize];
                    try
                    {
                        await pipe.ReadExactlyAsync(block, timeout.Token).ConfigureAwait(false);
                        if (dispatch.Current()) nearby = InputSurroundings.Decode(block);
                    }
                    finally { Array.Clear(block); }
                }
                bool linked = false, associated = false;
                var route = routes;
                // With every link paused, only a request for field context
                // needs the privacy policy. Normal typing needs no path lookup.
                if (route != null && (route.Active || withText || client != null) &&
                    search == null && !clientPopup && command != SystemInputCommand.Check)
                {
                    client ??= new(ProgramFor(process));
                    if (client.Token != route.Token) client.Select(route);
                    if (client.Cursor != null)
                    {
                        bool need = documentPosition && client.RequestContext && command == SystemInputCommand.Key &&
                            key is >= 'a' and <= 'z';
                        client.Target = route.Store.Prepare(client.Program, client.Cursor, hwnd, context,
                            new(offset, length), need, out associated);
                        linked = client.Target.Valid;
                        if (associated) nearby = need ? client.Target.Nearby : null;
                    }
                    else if (client.Associated)
                    {
                        associated = true;
                        nearby = null;
                    }
                }
                else if (client != null && route == null)
                {
                    client.Detach();
                    client = null;
                }
                var reply = await dispatch.Send(new(id, context, command, key, mods, caret,
                    dispatch.Current, nearby, clientPopup, linked, applicationUi))
                    .ConfigureAwait(false);
                using var frame = reply.Frame;
                string text = reply.Commit ?? "";
                if (text.Length > 4096) break;
                // The header is no longer needed. For short commits and the
                // usual empty reply, reuse its storage and send only valid bytes.
                var page = applicationUi && reply.Composing ? reply.CandidatePage : null;
                int size = 16 + text.Length * 2 + (page?.Length ?? 0);
                var response = size <= buffer.Length ? buffer : new byte[size];
                int flags = (reply.Handled ? 1 : 0) | (reply.Composing ? 2 : 0) | (reply.English ? 4 : 0);
                if (frame != null) flags |= 16;
                if (page != null) flags |= 0x100;
                if (client?.Cursor != null)
                    client.Reply(command, reply, offset, seq, hwnd, context, text, ref flags);
                if (associated || search != null || clientPopup || applicationUi || !reply.Composing ||
                    text.Length != 0 || !reply.RequestSurroundings) grant = default;
                else if (command == SystemInputCommand.Key || grant == (hwnd, context))
                {
                    // A pause must not turn into permission to read the host.
                    // Recheck in case the policy changed during dispatch.
                    var current = routes;
                    if (current != null)
                    {
                        client ??= new(ProgramFor(process));
                        if (client.Token != current.Token) client.Select(current);
                    }
                    if (current != null && client.Associated) grant = default;
                    else
                    {
                        flags |= 8;
                        grant = (hwnd, context);
                    }
                }
                BinaryPrimitives.WriteInt32LittleEndian(response, Magic);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(4), seq);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(8), flags);
                BinaryPrimitives.WriteInt32LittleEndian(response.AsSpan(12), text.Length);
                Encoding.Unicode.GetBytes(text.AsSpan(), response.AsSpan(16));
                page?.CopyTo(response, 16 + text.Length * 2);
                await pipe.WriteAsync(response.AsMemory(0, size), timeout.Token).ConfigureAwait(false);
                if (frame != null)
                    await pipe.WriteAsync(frame.Buffer.AsMemory(0, frame.Length), timeout.Token).ConfigureAwait(false);
                int Read(int offset) => BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException or UnauthorizedAccessException) { }
        finally
        {
            client?.Detach();
            if (!stop.IsCancellationRequested) ui.Post(_ => engine.Disconnect(id), null);
        }
    }

    public void Dispose()
    {
        SetDocuments(null);
        shutdown.Cancel();
        shutdown.Dispose();
    }
}
