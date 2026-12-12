using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed partial class TypingWindow
{
    private sealed record LocalServiceLaunch(string Endpoint, string Executable, string[] Arguments, string WorkingDirectory = null,
        Dictionary<string, string> Environment = null, bool Enabled = true, string CommandLine = null);
    private TrialCloudDecoder draftCandidateDecoder;
    private CancellationTokenSource draftCandidateRequest;
    private int draftCandidateRevision;
    private bool draftCandidateConnected;
    private string draftCandidateError;
    private bool? draftCandidateEvaluated;
    private LocalServiceLaunch draftLocalServiceLaunch;
    private Process draftLocalService;
    private CancellationTokenSource draftLocalServiceStartup;
    private bool draftLocalServiceFailed;
    internal bool HasDraftLocalModelService => draftLocalService != null && !draftLocalService.HasExited;

    private bool DraftLocalModelActive => enableModel.Checked &&
        (optionalDraftModel ? draftCandidateDecoder != null : draft == null || DraftUsesXiaohe);

    private void ApplyDraftCandidateDecoder(TrialCloudDecoder decoder)
    {
        StopDraftLocalService();
        draftCandidateDecoder = decoder?.IsLoopback == true ? decoder : null;
        draftCandidateConnected = false;
        draftCandidateError = null;
        if (optionalDraftModel) ChangeAutomaticMode();
    }

    private void CancelDraftCandidateRequest()
    {
        var request = draftCandidateRequest;
        draftCandidateRequest = null;
        request?.Cancel();
    }

    private async void SendDraftCandidateIfDue()
    {
        if (!requestPending || draftCandidateRequest != null || draftLocalServiceStartup != null || Environment.TickCount64 < requestAt) return;
        requestPending = false;
        if (draftLocalServiceFailed) return;
        if (draftLocalService is { HasExited: true })
        {
            StopDraftLocalService();
            draftLocalServiceFailed = true;
            draftCandidateConnected = false;
            draftCandidateError = "本地模型服务已停止，可重新开启本地纠词";
            RenderStatus();
            return;
        }
        var decoder = draftCandidateDecoder;
        if (decoder == null || EligibleKeys() is not { } keys) return;
        var request = new TrialModelCandidateRequest(lab.CurrentInputScheme, keys, preeditText, ContextBeforeCaret(), nativeCandidates);
        int revision = draftCandidateRevision;
        // The local bridge waits up to five seconds for its worker and then reports a timeout.
        using var work = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        draftCandidateRequest = work;
        RenderStatus();
        long started = Environment.TickCount64;
        try
        {
            var result = await decoder.RefineCandidateAsync(request, work.Token);
            if (!IsCurrentCandidateRequest() || work.IsCancellationRequested ||
                EligibleKeys() != keys || ContextBeforeCaret() != request.Context) return;
            draftCandidateConnected = true;
            draftCandidateError = null;
            string candidate = result.Candidate;
            // A local model can reorder candidates but must honor explicitly entered inline shape codes.
            if (candidate != null && RimeLab.UsesInlineAuxiliary(keys, request.Scheme) &&
                !lab.MatchesInlineAuxiliary(keys, candidate)) candidate = null;
            draftCandidateEvaluated = result.Evaluated;
            checkedMode = candidate == null ? "skip" : "whole";
            checkedMs = Environment.TickCount64 - started;
            if (!string.IsNullOrEmpty(candidate) && candidate != nativeCandidates[Math.Clamp(lab.HighlightedIndex(), 0, nativeCandidates.Length - 1)])
                correction = candidate;
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            if (IsCurrentCandidateRequest())
            {
                draftCandidateConnected = false;
                draftCandidateError = "本地纠词请求超时";
            }
        }
        catch (InvalidOperationException error)
        {
            if (IsCurrentCandidateRequest())
            {
                draftCandidateConnected = false;
                draftCandidateError = "本地纠词 · " + error.Message;
            }
        }
        finally
        {
            if (draftCandidateRequest == work)
            {
                draftCandidateRequest = null;
                RenderCandidates();
            }
        }

        bool IsCurrentCandidateRequest() => draftCandidateRequest == work && draftCandidateRevision == revision;
    }

    private void LoadDraftLocalServiceLaunch()
    {
        draftLocalServiceLaunch = draftCandidatePreferences.Launcher;
        if (draftLocalServiceLaunch != null) return;
        if (draftLocalModelPrefsPath == null) return;
        string path = Path.Combine(Path.GetDirectoryName(draftLocalModelPrefsPath), "local-service-launch.json");
        try
        {
            if (File.Exists(path)) draftLocalServiceLaunch = JsonSerializer.Deserialize<LocalServiceLaunch>(File.ReadAllText(path));
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            SetDraftStatus("无法读取本地服务启动配置");
        }
    }

    private static LocalServiceLaunch ValidateDraftLocalServiceLaunch(LocalServiceLaunch launch, string endpoint)
    {
        if (launch is not { Enabled: true }) return launch;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var address) || !address.IsLoopback ||
            address.Scheme is not ("http" or "https") || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
            throw new InvalidOperationException("请先填写本机模型服务的完整接口地址");

        string executable = launch.Executable?.Trim();
        string directory = string.IsNullOrWhiteSpace(launch.WorkingDirectory) ? null : launch.WorkingDirectory.Trim();
        if (string.IsNullOrEmpty(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new InvalidOperationException("请选择已安装的本地模型服务启动程序");
        if (directory != null && (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory)))
            throw new InvalidOperationException("请选择存在的工作目录，或留空使用程序所在目录");
        return launch with { Endpoint = endpoint, Executable = executable, WorkingDirectory = directory };
    }

    private async void SynchronizeDraftLocalService()
    {
        var launch = draftLocalServiceLaunch;
        if (!DraftLocalModelActive)
        {
            draftCandidateConnected = false;
            StopDraftLocalService();
            return;
        }
        if (!Visible || draftLocalService != null || draftLocalServiceStartup != null || launch is not { Enabled: true } ||
            !SameCloudEndpoint(launch.Endpoint, draftCandidatePreferences.Endpoint)) return;

        var decoder = draftCandidateDecoder;
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = startup.Token;
        draftLocalServiceStartup = startup;
        draftLocalServiceFailed = false;
        draftCandidateError = null;
        try
        {
            RenderStatus();
            bool existing = await LocalPortIsListeningAsync(decoder.Endpoint, token);
            token.ThrowIfCancellationRequested();
            if (existing) return;

            launch = ValidateDraftLocalServiceLaunch(launch, launch.Endpoint);
            draftLocalService = StartDraftLocalServiceProcess(launch);
            await WaitForDraftLocalServiceAsync(draftLocalService, decoder, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (draftLocalServiceStartup == startup) SetDraftLocalServiceFailure("本地模型服务启动超时，可重新开启本地纠词重试");
        }
        catch (InvalidOperationException error)
        {
            if (draftLocalServiceStartup == startup) SetDraftLocalServiceFailure(error.Message);
        }
        finally
        {
            if (draftLocalServiceStartup == startup) draftLocalServiceStartup = null;
            if (!IsDisposed && !Disposing) RenderStatus();
        }

        void SetDraftLocalServiceFailure(string message)
        {
            StopDraftLocalService();
            draftLocalServiceFailed = true;
            draftCandidateError = message;
        }
    }

    private static Process StartDraftLocalServiceProcess(LocalServiceLaunch launch)
    {
        var start = new ProcessStartInfo(launch.Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = launch.WorkingDirectory ?? Path.GetDirectoryName(launch.Executable)
        };
        if (launch.CommandLine != null) start.Arguments = launch.CommandLine;
        else foreach (string argument in launch.Arguments ?? Array.Empty<string>()) start.ArgumentList.Add(argument);
        if (launch.Environment != null)
            foreach (var (name, value) in launch.Environment) start.Environment[name] = value;
        try { return Process.Start(start) ?? throw new InvalidOperationException("无法启动本地模型服务"); }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InvalidOperationException($"无法启动本地模型服务（Windows 错误 {error.NativeErrorCode}）", error);
        }
        catch (ArgumentException error)
        {
            throw new InvalidOperationException("本地模型服务的启动参数无效", error);
        }
    }

    private static async Task<bool> LocalPortIsListeningAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probe.CancelAfter(TimeSpan.FromMilliseconds(400));
        try
        {
            await client.ConnectAsync(endpoint.IdnHost, endpoint.Port, probe.Token);
            return true;
        }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    private static async Task WaitForDraftLocalServiceAsync(Process service, TrialCloudDecoder decoder, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (service.HasExited) throw new InvalidOperationException("本地模型服务在就绪前已退出，请检查启动程序和参数");
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(650));
            try
            {
                if (await decoder.ProbeLocalEndpointAsync(attempt.Token))
                {
                    token.ThrowIfCancellationRequested();
                    if (!service.HasExited) return;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            await Task.Delay(200, token);
        }
    }

    private async Task<(string Status, bool Started)> TestDraftLocalConnectionAsync(LocalServiceLaunch launch,
        TrialCloudDecoder decoder, CancellationToken cancellationToken)
    {
        if (launch is not { Enabled: true }) return (await decoder.TestConnectionAsync(cancellationToken), false);

        Process service = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        try
        {
            while (draftLocalServiceStartup != null && SameCloudEndpoint(launch.Endpoint, draftCandidatePreferences.Endpoint))
                await Task.Delay(100, token);
            if (!await LocalPortIsListeningAsync(decoder.Endpoint, token))
            {
                token.ThrowIfCancellationRequested();
                service = StartDraftLocalServiceProcess(ValidateDraftLocalServiceLaunch(launch, launch.Endpoint));
                await WaitForDraftLocalServiceAsync(service, decoder, token);
            }
            return (await decoder.RefineCandidateAsync(request, token), service != null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("本地模型服务启动或测试连接超时");
        }
        finally { StopOwnedDraftLocalService(service); }
    }

    private void StopDraftLocalService()
    {
        var startup = draftLocalServiceStartup;
        draftLocalServiceStartup = null;
        startup?.Cancel();
        var service = draftLocalService;
        draftLocalService = null;
        draftLocalServiceFailed = false;
        StopOwnedDraftLocalService(service);
    }

    private static void StopOwnedDraftLocalService(Process service)
    {
        if (service == null) return;
        try
        {
            if (!service.HasExited)
            {
                service.Kill(entireProcessTree: true);
                service.WaitForExit(350);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally { service.Dispose(); }
    }

    private async Task VerifyDraftLocalBackend(Action<bool, string> require, Func<Func<bool>, Task> waitUntil)
    {
        if (!optionalDraftModel) return;
        const string sample = "测试语境";
        string originalScheme = lab.CurrentInputScheme;
        var originalDecoder = draftCandidateDecoder;
        bool originallyEnabled = enableModel.Checked;
        using var fixture = new CandidateFixture(sample, require);
        using var transport = new HttpClient(fixture, disposeHandler: false);
        var decoder = new TrialCloudDecoder(new Uri("http://127.0.0.1:1/v1/chat/completions"), "fixture", "", transport);
        try
        {
            require(lab.SelectInputScheme(RimeLab.FullPinyinSchema), "无法切换为全拼");
            ApplyDraftCandidateDecoder(decoder);
            enableModel.Checked = true;
            DraftEditor.DocumentText = sample;
            DraftEditor.SetSourceSelection(sample.Length, 0);
            foreach (char key in "shijie") require(DispatchEditorCharacter(key), "全拼未进入纠词");
            await waitUntil(() => CurrentCandidate() == "视界");
            require(draftModelActivity.StartsWith("本地模型已换首选", StringComparison.Ordinal), "本地换词状态未显示");
            require(DispatchEditorCharacter(' ') && draft.Text == sample + "视界", "接口返回的全拼候选未正常上屏");
            enableModel.Checked = false;
            foreach (char key in "shijie") require(DispatchEditorCharacter(key), "停用纠词后无法继续打字");
            require(DispatchEditorCharacter(' ') && draft.Text == sample + "视界世界", "停用后未回到 Rime 候选");
            enableModel.Checked = true;
            DraftEditor.DocumentText = sample;
            DraftEditor.SetSourceSelection(sample.Length, 0);
            fixture.HoldNextRequest();
            foreach (char key in "shijie") require(DispatchEditorCharacter(key), "并发验收未进入首次组词");
            await waitUntil(() => fixture.HeldRequestStarted);
            int sent = fixture.RequestCount;
            CancelComposition();
            foreach (char key in "qibu") require(DispatchEditorCharacter(key), "并发验收未进入最新组词");
            await Task.Delay(DebounceMs * 3);
            require(fixture.RequestCount == sent && lab.Input() == "qibu" && correction == null,
                "上一条本地纠词仍在运行时发出了新请求");
            fixture.ReleaseHeldRequest();
            await waitUntil(() => fixture.RequestCount == sent + 1 &&
                draftModelActivity?.StartsWith("本地模型已校对 · 首选未变", StringComparison.Ordinal) == true);
            require(lab.Input() == "qibu" && draft.Text == sample && correction == null,
                "上一条拼音的返回结果干扰了最新候选");
            foreach (var (keys, statusText) in new[]
            {
                ("qibu", "本地模型已校对 · 首选未变"), ("nihao", "本地模型跳过"),
                ("zaijian", "本地服务已响应"), ("zheli", "本地纠词 · 模型请求失败（HTTP 503）")
            })
            {
                CancelComposition();
                DraftEditor.DocumentText = sample;
                DraftEditor.SetSourceSelection(sample.Length, 0);
                foreach (char letter in keys) require(DispatchEditorCharacter(letter), "状态验收未进入纠词");
                await waitUntil(() => draftModelActivity?.StartsWith(statusText, StringComparison.Ordinal) == true);
                require(draft.Text == sample && correction == null, "候选状态回退时改变了正文或首选");
            }
        }
        finally
        {
            fixture.ReleaseHeldRequest();
            CancelComposition();
            lab.SelectInputScheme(originalScheme);
            ApplyDraftInputOptions(draftInputOptions);
            ApplyDraftCandidateDecoder(originalDecoder);
            enableModel.Checked = originallyEnabled;
        }
    }

    private sealed class CandidateFixture(string context, Action<bool, string> require) : HttpMessageHandler
    {
        private readonly TaskCompletionSource<bool> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int holdNext;
        private int requestCount;

        internal bool HeldRequestStarted => started.Task.IsCompleted;
        internal int RequestCount => Volatile.Read(ref requestCount);
        internal void HoldNextRequest() => Interlocked.Exchange(ref holdNext, 1);
        internal void ReleaseHeldRequest() => release.TrySetResult(true);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            var envelope = body.RootElement;
            using var input = JsonDocument.Parse(envelope.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
            var payload = input.RootElement;
            require(envelope.GetProperty("model").GetString() == "fixture" &&
                payload.GetProperty("task").GetString() == "candidate" &&
                payload.GetProperty("scheme").GetString() == RimeLab.FullPinyinSchema &&
                payload.GetProperty("context").GetString() == context, "实时纠词未使用模型连接或方案语境");
            string keys = payload.GetProperty("keys").GetString();
            if (Interlocked.Exchange(ref holdNext, 0) != 0)
            {
                started.TrySetResult(true);
                await release.Task.WaitAsync(cancellationToken);
            }
            if (keys == "zheli") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            string candidate = keys == "shijie" &&
                payload.GetProperty("candidates").EnumerateArray().Any(item => item.GetString() == "世界") ? "视界" : null;
            string result = keys switch
            {
                "shijie" => JsonSerializer.Serialize(new { candidate, evaluated = true }),
                "qibu" => "{\"candidate\":null,\"evaluated\":true}",
                "nihao" => "{\"candidate\":null,\"evaluated\":false}",
                _ => JsonSerializer.Serialize(new { candidate })
            };
            string reply = JsonSerializer.Serialize(new { choices = new[] { new { message = new
            {
                content = result
            } } } });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }
}
