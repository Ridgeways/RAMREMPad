using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed partial class TypingWindow
{
    // Only a process started by this editor with the bundled bridge and
    // worker is eligible. A pre-existing or custom loopback service isn't.
    internal int InputRemPid
    {
        get
        {
            if (AvailableInputModel is not { } decoder ||
                draftLocalService is not { OwnedProcess: { HasExited: false } process, OwnedLaunch: { } launch } ||
                launch.CommandLine != null || launch.Arguments == null ||
                !LocalRemChannel.Accepts(decoder.Endpoint) ||
                !LocalRemChannel.Same(launch.Executable, LocalRemChannel.Python)) return 0;
            var args = launch.Arguments.AsSpan();
            if (!TakePythonFlags(ref args, LocalRemChannel.Bridge) || args.Length < 6 ||
                args[0] != "--port" || !int.TryParse(args[1], out int port) || port != decoder.Endpoint.Port ||
                args[2] != "--scheme" || args[3] != RimeLab.XiaoheSchema || args[4] != "--" ||
                !LocalRemChannel.Same(args[5], LocalRemChannel.Python)) return 0;
            args = args[6..];
            if (!TakePythonFlags(ref args, LocalRemChannel.Worker)) return 0;
            return args.Length == 0 || args is ["--model", "200m" or "800m"] ? process.Id : 0;

            static bool TakePythonFlags(ref Span<string> args, string script)
            {
                if (args is ["-X", "utf8", ..]) args = args[2..];
                while (args.Length > 0 && args[0] is "-u" or "-B") args = args[1..];
                if (args.Length == 0 || !LocalRemChannel.Same(args[0], script)) return false;
                args = args[1..];
                return true;
            }
        }
    }
}

// This channel has no remote endpoint, proxy, redirect, prompt, logging or
// retry route. Check the server end of each new connection before writing
// HTTP bytes. A recycled port cannot receive a previous composition's text.
internal sealed class LocalRemChannel : IDisposable
{
    private static readonly string Root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
    internal static readonly string Python = Path.Combine(Root, ".local", "runtime", "python", "python.exe");
    internal static readonly string Bridge = Path.Combine(Root, "scripts", "local_candidate_bridge.py");
    internal static readonly string Worker = Path.Combine(Root, "weasel-lab", "vimeml_worker.py");
    internal static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    internal static bool Accepts(Uri address) =>
        address is { Scheme: "http", Host: "127.0.0.1" or "localhost", AbsolutePath: "/v1/chat/completions",
                     UserInfo.Length: 0, Fragment.Length: 0, Query.Length: 0, Port: > 0 };
    private readonly Process process;
    private readonly Uri endpoint;
    private readonly HttpClient http;
    internal int Id => process.Id;
    internal bool Alive => !process.HasExited;

    internal static LocalRemChannel Open(Uri address, int pid)
    {
        if (pid <= 0 || !Accepts(address)) return null;
        Process owner = null;
        try
        {
            owner = Process.GetProcessById(pid);
            _ = owner.Handle;
            if (owner.HasExited || !Same(owner.MainModule?.FileName, Python)) return null;
            var channel = new LocalRemChannel(owner, address.Port);
            owner = null;
            return channel;
        }
        catch (Exception e) when (e is ArgumentException or Win32Exception or InvalidOperationException) { return null; }
        finally { owner?.Dispose(); }
    }

    private LocalRemChannel(Process owner, int port)
    {
        process = owner;
        endpoint = new Uri($"http://127.0.0.1:{port}/v1/chat/completions");
        http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectCallback = ConnectAsync
        }) { MaxResponseContentBufferSize = 65536 };
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort,
        int family, int tableClass, int reserved);

    private static bool ServerOwnsConnection(int pid, int serverPort, int clientPort)
    {
        const int connectionsWithPid = 4, rowSize = 24; // MIB_TCPROW_OWNER_PID
        int size = 16384;
        for (int i = 0; i < 3 && size is >= 4 and <= 8388608; ++i)
        {
            var table = new byte[size];
            uint status = GetExtendedTcpTable(table, ref size, false, (int)AddressFamily.InterNetwork,
                connectionsWithPid, 0);
            if (status == 122) continue;
            if (status != 0) return false;
            int count = BinaryPrimitives.ReadInt32LittleEndian(table);
            for (int n = 0, offset = 4; n < count && offset <= table.Length - rowSize; n++, offset += rowSize)
            {
                ReadOnlySpan<byte> row = table.AsSpan(offset, rowSize);
                if (BinaryPrimitives.ReadInt32LittleEndian(row) == 5 && // ESTABLISHED
                    BinaryPrimitives.ReadInt32LittleEndian(row[20..]) == pid &&
                    BinaryPrimitives.ReadUInt32BigEndian(row[4..]) == 0x7f000001 &&
                    BinaryPrimitives.ReadUInt32BigEndian(row[12..]) == 0x7f000001 &&
                    BinaryPrimitives.ReadUInt16BigEndian(row[8..]) == serverPort &&
                    BinaryPrimitives.ReadUInt16BigEndian(row[16..]) == clientPort) return true;
            }
            break;
        }
        return false;
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, endpoint.Port, token).ConfigureAwait(false);
            if (!Alive || socket.LocalEndPoint is not IPEndPoint local ||
                !ServerOwnsConnection(Id, endpoint.Port, local.Port) || !Alive)
                throw new IOException("本地预测进程已更换");
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal async Task<TrialModelCandidateResult> PredictAsync(InputSurroundings nearby,
        TrialModelCandidateRequest request, CancellationToken token)
    {
        if (!Alive || request.Scheme != RimeLab.XiaoheSchema) return default;
        // Only the local candidate bridge parses this envelope. Context here
        // is the explicitly selected prefix in the current Rime composition.
        var input = JsonSerializer.Serialize(new
        {
            task = "candidate", scheme = request.Scheme, keys = request.Keys, preedit = request.Preedit,
            context = nearby.Before + request.Context, after = nearby.After, candidates = request.Candidates,
            wholeSyllables = request.WholeSyllables, compositionId = request.CompositionId,
            fixedCharacters = request.FixedCharacters
        });
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = "vimeml", messages = new[] { new { role = "user", content = input } }
        });
        try
        {
            using var content = new ByteArrayContent(body);
            content.Headers.ContentType = new("application/json");
            using var response = await http.PostAsync(endpoint, content, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return default;
            using var envelope = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            var message = envelope.RootElement.GetProperty("choices")[0].GetProperty("message");
            using var result = JsonDocument.Parse(message.GetProperty("content").GetString());
            var root = result.RootElement;
            string candidate = root.GetProperty("candidate").GetString();
            return new(candidate != null && !candidate.Any(char.IsControl) ? candidate : null,
                root.TryGetProperty("evaluated", out var evaluated) ? evaluated.GetBoolean() : null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or InvalidOperationException or
            ArgumentException or IndexOutOfRangeException or System.Collections.Generic.KeyNotFoundException) { return default; }
        finally { Array.Clear(body); }
    }

    public void Dispose()
    {
        http.Dispose();
        process.Dispose();
    }
}
