using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

// This endpoint is private to the two executables of this installation.
// Applications using TSF never get the editor endpoint or a model credential.
internal static class EngineChannel
{
    internal static readonly string Host = Path.Combine(AppContext.BaseDirectory, "RAMREM.exe");
    internal static readonly string Editor = Path.Combine(AppContext.BaseDirectory, "RAMREMPad.exe");
    internal static readonly string Build = typeof(EngineChannel).Module.ModuleVersionId.ToString("N");
    internal static string Name(string profile) =>
        "RAMREM.Engine." + Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(profile.ToUpperInvariant())));

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint process);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint process);

    internal static bool CheckPeer(PipeStream stream, bool server)
    {
        uint pid;
        if (!(server ? GetNamedPipeClientProcessId(stream.SafePipeHandle, out pid)
                     : GetNamedPipeServerProcessId(stream.SafePipeHandle, out pid))) return false;
        try
        {
            using var peer = Process.GetProcessById((int)pid);
            using var current = Process.GetCurrentProcess();
            return peer.SessionId == current.SessionId &&
                string.Equals(peer.MainModule?.FileName, server ? Editor : Host, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return false; }
    }

    private const int MaxMessage = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 16
    };

    // Only document commands carry a structured body.
    // Keep the ordinary keystroke DTOs and their JSON metadata independent
    // of these types, including on the very first editor request.
    internal static string EncodeBody<T>(T value) where T : class =>
        value == null ? null : JsonSerializer.Serialize(value, Json);

    internal static T DecodeBody<T>(string text) where T : class
    {
        if (text == null) return null;
        try { return JsonSerializer.Deserialize<T>(text, Json); }
        catch (JsonException ex) { throw new InvalidDataException("无效的输入消息内容。", ex); }
    }

    internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (data.Length > MaxMessage) throw new InvalidDataException("输入消息过长。");
        byte[] frame = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, data.Length);
        data.CopyTo(frame, 4);
        await stream.WriteAsync(frame, token).ConfigureAwait(false);
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 2 || size > MaxMessage) throw new InvalidDataException("无效的输入消息。");
        var data = new byte[size];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(data, Json) ?? throw new InvalidDataException("输入消息为空。");
    }
}

internal sealed partial class EditorEngine : IDisposable
{
    internal sealed record Owner(int Id);
    internal readonly ConditionalWeakTable<object, Owner> Owners = new();
    internal int LastOwner;
    internal readonly Dictionary<(string Scheme, string Keys), string> Preferences = new();
    internal readonly string Profile;
    private readonly Func<(FileStream Lease, RimeLab Lab)> openLocal;
    private readonly string testDesktop;
    private readonly Dictionary<int, RimeLab.EditorSession> sessions = new();
    private int next;
    private FileStream lease;
    private RimeLab local;
    private EditorSessions direct;
    private NamedPipeClientStream pipe;
    private Process testWorker;
    private bool disposing, reconnecting;
    internal bool Running { get; private set; }
    internal bool ModelChanged { get; set; }
    internal bool Shared => pipe != null;
    internal string[] Schemes { get; private set; }
    internal RimeLab.EditorSession Root { get; }
    internal string LastError { get; private set; }

    internal EditorEngine(string profile, Func<(FileStream, RimeLab)> openLocal, bool shared, string testDesktop = null)
    {
        Profile = profile;
        this.openLocal = openLocal;
        this.testDesktop = testDesktop;
        try
        {
            if (shared) Connect(); else OpenLocal();
            Root = OpenSession();
        }
        catch { Dispose(); throw; }
    }

    private void OpenLocal()
    {
        (lease, local) = openLocal();
        direct = new EditorSessions(local);
        Schemes = direct.Execute(new(EngineOp.Attach)).Values;
    }

    private void CloseLocal()
    {
        direct?.Dispose();
        direct = null;
        local?.Dispose();
        local = null;
        lease?.Dispose();
        lease = null;
    }

    internal RimeLab.EditorSession OpenSession()
    {
        int id = ++next;
        var result = new RimeLab.EditorSession(this, id, Root);
        sessions.Add(id, result);
        return result;
    }

    internal void CloseSession(int id)
    {
        if (!sessions.Remove(id) || disposing) return;
        try { Send(new(EngineOp.Close, id)); }
        catch (Exception ex) when (TransportError(ex)) { }
    }

    private static bool TransportError(Exception e) =>
        e is IOException or OperationCanceledException or TimeoutException or ObjectDisposedException;

    private EngineReply Send(EngineRequest request)
    {
        if (direct != null) return direct.Execute(request);
        if (pipe == null) throw new IOException("RAMREM 未连接。");
        using var timeout = new CancellationTokenSource(request.Op == EngineOp.Shape ? 12000 : 3000);
        EngineChannel.WriteAsync(pipe, request, timeout.Token).GetAwaiter().GetResult();
        var reply = EngineChannel.ReadAsync<EngineReply>(pipe, timeout.Token).GetAwaiter().GetResult();
        if (reply.Error != null) throw new InvalidOperationException(reply.Error);
        return reply;
    }

    private void Connect()
    {
        string name = EngineChannel.Name(Profile);
        long start = Environment.TickCount64;
        int launches = 0;
        Process launched = null;
        try
        {
            while (Environment.TickCount64 - start < 12000)
            {
                pipe?.Dispose();
                pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    pipe.Connect(launched == null ? 30 : 240);
                    if (!EngineChannel.CheckPeer(pipe, false)) throw new InvalidOperationException("无法验证 RAMREM 进程。");
                    var reply = Send(new(EngineOp.Attach, Text: EngineChannel.Build));
                    if (reply.Success)
                    {
                        Schemes = reply.Values;
                        if (testDesktop != null && launched != null)
                        {
                            testWorker?.Dispose();
                            testWorker = launched;
                            launched = null;
                        }
                        Running = reply.Index != 0;
                        ModelChanged = true;
                        LastError = null;
                        return;
                    }
                    // A previous build is releasing the one user dictionary.
                    launched?.Dispose();
                    launched = null;
                    Thread.Sleep(70);
                }
                catch (Exception e) when (e is TimeoutException or IOException)
                {
                    if (launched != null && !launched.HasExited) continue;
                    if (launched != null)
                    {
                        if (launched.ExitCode != 0) throw new InvalidOperationException("RAMREM 无法打开个人词库。");
                        launched.Dispose();
                        Thread.Sleep(80);
                    }
                    launched = null;
                    if (launches++ >= 3)
                        throw new InvalidOperationException("RAMREM 无法接管个人词库，请检查是否还有旧版进程。");
                    var info = new ProcessStartInfo(EngineChannel.Host)
                    {
                        UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory,
                        CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                    };
                    if (testDesktop == null) info.ArgumentList.Add("--engine");
                    else
                    {
                        info.ArgumentList.Add("--engine-smoke");
                        info.ArgumentList.Add(testDesktop);
                        info.ArgumentList.Add(Path.GetFileName(Profile));
                    }
                    launched = Process.Start(info);
                }
            }
            throw new InvalidOperationException("RAMREM 暂时无法连接，请检查是否有旧版本占用个人词库。");
        }
        catch { pipe?.Dispose(); pipe = null; throw; }
        finally { launched?.Dispose(); }
    }

    private void AttachShared()
    {
        reconnecting = true;
        try
        {
            Connect();
            foreach (var session in sessions.Values) session.Restore();
        }
        finally { reconnecting = false; }
    }

    internal EngineReply Call(EngineRequest request)
    {
        try { return Send(request); }
        catch (Exception error) when (direct == null && !disposing && !reconnecting && TransportError(error))
        {
            // Never repeat a commit, delete or learning request after a lost reply.
            AttachShared();
            if (request.Op == EngineOp.ApplicationDocuments)
                throw new InvalidOperationException("应用文档已重新连接，请刷新。");
            return request.Op switch
            {
                EngineOp.Key or EngineOp.Select or EngineOp.PinInline or EngineOp.Delete or EngineOp.Learn or EngineOp.Review or
                EngineOp.Respect or EngineOp.Forget or EngineOp.ResolveReview or EngineOp.EnglishWords =>
                    Send(new(EngineOp.Snapshot, request.Id)) with { Success = false },
                _ => Send(request)
            };
        }
    }

    internal void StartInput()
    {
        if (direct != null)
        {
            if (sessions.Values.Any(s => s.Input().Length != 0))
                throw new InvalidOperationException("请先完成编辑器中正在输入的文字。");
            CloseLocal();
            try { AttachShared(); }
            catch
            {
                pipe?.Dispose();
                pipe = null;
                OpenLocal();
                foreach (var session in sessions.Values) session.Restore();
                throw;
            }
        }
        var result = Call(new(EngineOp.StartInput));
        Running = result.Success;
        LastError = result.Text;
        if (!Running) throw new InvalidOperationException(LastError ?? "RAMREM 启动失败。");
    }

    internal void StopInput()
    {
        if (Shared) Call(new(EngineOp.StopInput));
        Running = false;
    }

    internal void UpdateSettings()
    {
        if (Shared) Call(new(EngineOp.Reload));
    }

    internal void PrepareUpdate()
    {
        if (Shared) Call(new(EngineOp.FinishUpdate));
    }

    public void Dispose()
    {
        if (disposing) return;
        disposing = true;
        foreach (var session in sessions.Values.ToArray()) session.Dispose();
        pipe?.Dispose();
        pipe = null;
        if (testWorker != null)
        {
            testWorker.WaitForExit(5000);
            testWorker.Dispose();
        }
        CloseLocal();
    }
}
