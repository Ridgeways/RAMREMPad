using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed partial class TypingWindow
{
    private async Task VerifyDraftLocalLauncher(Action<bool, string> require, Func<Func<bool>, Task> waitUntil)
    {
        const string legacyJson = """
            {
                "Endpoint": "http://127.0.0.1:43210/v1/chat/completions",
                "Executable": "C:\\test model\\server.exe",
                "Arguments": ["--label", "two words"],
                "Environment": {"FIXTURE_VAR": "sample"}
            }
            """;
        var legacy = JsonSerializer.Deserialize<LocalServiceLaunch>(legacyJson);
        require(legacy is { Enabled: true, Arguments.Length: 2 } && legacy.Arguments[1] == "two words" &&
            legacy.Environment?.GetValueOrDefault("FIXTURE_VAR") == "sample", "旧版启动设置未保留参数或环境变量");

        var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        int port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();

        var endpoint = new Uri($"http://127.0.0.1:{port}/v1/chat/completions");
        string powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        string executableScript = LocalLauncherFixtureScript.Replace("__PORT__", port.ToString(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
        string encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(executableScript));
        var launch = new LocalServiceLaunch(endpoint.AbsoluteUri, powerShell,
            new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encodedScript });
        var decoder = TrialCloudDecoder.FromSettings(endpoint.AbsoluteUri, "launcher-fixture", "");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(36));
        var token = timeout.Token;

        var (temporaryResult, temporaryStarted) = await TestDraftLocalConnectionAsync(launch, decoder, token);
        require(temporaryStarted && temporaryResult.Contains("已连通"), "测试连接未等待进程就绪");
        require(!await LocalPortIsListeningAsync(endpoint, token), "测试连接结束后临时服务仍在监听");

        Process separatelyStarted = StartDraftLocalServiceProcess(launch);
        try
        {
            await WaitForDraftLocalServiceAsync(separatelyStarted, decoder, token);
            var (reused, startedForReuse) = await TestDraftLocalConnectionAsync(launch, decoder, token);
            require(!startedForReuse && reused.Contains("已连通") && !separatelyStarted.HasExited &&
                await LocalPortIsListeningAsync(endpoint, token), "测试连接重复启动或停止了原有服务");
        }
        finally { StopOwnedDraftLocalService(separatelyStarted); }

        using (var cancelTest = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var test = TestDraftLocalConnectionAsync(launch, decoder, cancelTest.Token);
            try
            {
                while (!await LocalPortIsListeningAsync(endpoint, token)) await Task.Delay(20, token);
            }
            finally { cancelTest.Cancel(); }
            try
            {
                await test;
                require(false, "取消测试时仍继续执行模型连接");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            require(!await LocalPortIsListeningAsync(endpoint, token), "取消测试后仍有临时模型服务在运行");
        }

        var previousLaunch = draftLocalServiceLaunch;
        var previousPreferences = draftCandidatePreferences;
        var previousDecoder = draftCandidateDecoder;
        var previousCloud = draftCloudPreferences;
        var previousSetting = draftCloudSetting;
        var previousManual = draftDecoder;
        var previousIndependent = independentAutoDecoder;
        var previousAutoCandidate = autoCandidateDecoder;
        bool previousAutoRequested = autoCandidateRequested;
        var previousAutoDecoder = autoLocalDecoder;
        var previousAutoLaunch = autoLocalLaunch;
        bool previouslyEnabled = enableModel.Checked;
        try
        {
            if (previouslyEnabled) enableModel.Checked = false;
            await VerifyLocalAutoCandidates(require, waitUntil);
            draftCandidatePreferences = previousPreferences with { Endpoint = endpoint.AbsoluteUri, Model = "launcher-fixture" };
            draftLocalServiceLaunch = launch;
            ApplyDraftCandidateDecoder(decoder);

            enableModel.Checked = true;
            var second = SharedLocalService.Acquire(decoder, launch, out bool startedAgain);
            try
            {
                require(!startedAgain && second != null && second == draftLocalService, "并发开启本地预测重复启动了服务");
                enableModel.Checked = false;
                await second.Ready.WaitAsync(token);
                require(!HasDraftLocalModelService && second.OwnedProcess is { HasExited: false } &&
                    await decoder.ProbeLocalEndpointAsync(token), "发起窗口退出时中断了其他窗口的服务启动");

                int processId = second.OwnedProcess.Id;
                var (result, started) = await TestDraftLocalConnectionAsync(launch, decoder, token);
                require(!started && result.Contains("已连通") && second.OwnedProcess.Id == processId && !second.OwnedProcess.HasExited,
                    "测试连接重复启动或关闭了共享服务");
                enableModel.Checked = true;
                await waitUntil(() => draftLocalServiceStartup == null && HasDraftLocalModelService);
                require(draftLocalService == second, "重新启用本地预测未复用运行中的服务");
            }
            finally { second?.Release(); }
            require(HasDraftLocalModelService && await decoder.ProbeLocalEndpointAsync(token), "其他窗口退出时关闭了共享服务");
            enableModel.Checked = false;
            require(!HasDraftLocalModelService && !await LocalPortIsListeningAsync(endpoint, token),
                "关闭本地预测后仍有应用拥有的服务在运行");

            // Review can start the candidate server on its own. Either user can
            // release the same listener first, and only the last one stops it.
            var linked = new AutoModelOptions(false, "", null, UseCandidate: true);
            draftCloudPreferences = new DraftCloudPreferences("", "", Enabled: true, UseEnvironmentKey: false,
                AutoReview: new AutoReviewOptions(Enabled: true, Model: linked));
            ApplyDraftCloudSettings(null, true);
            var shared = autoLocalService;
            require(shared != null && autoCandidateDecoder == decoder && draftDecoder == null &&
                AutoReviewConfigured && !enableModel.Checked && !AutoLocalServiceReady(),
                "沿用本地预测的自动校对未独立启动服务或未等待就绪");
            await shared.Ready.WaitAsync(token);
            require(AutoLocalServiceReady() && shared.OwnedProcess is { HasExited: false } &&
                await decoder.ProbeLocalEndpointAsync(token), "自动校对启动的本地预测服务不可用");
            enableModel.Checked = true;
            await waitUntil(() => draftLocalServiceStartup == null && HasDraftLocalModelService);
            require(draftLocalService == shared, "实时纠词没有复用自动校对已启动的服务");
            enableModel.Checked = false;
            require(autoLocalService == shared && shared.OwnedProcess is { HasExited: false } &&
                await decoder.ProbeLocalEndpointAsync(token), "关闭实时纠词中断了自动校对");
            enableModel.Checked = true;
            await waitUntil(() => draftLocalServiceStartup == null && HasDraftLocalModelService);
            ApplyDraftCloudSettings(null);
            require(autoLocalService == null && draftLocalService == shared && HasDraftLocalModelService &&
                await decoder.ProbeLocalEndpointAsync(token), "关闭自动校对中断了实时纠词");
            enableModel.Checked = false;
            require(!await LocalPortIsListeningAsync(endpoint, token), "全部停用后共享模型服务未退出");

            var independent = new AutoModelOptions(false, "automatic-fixture", null, endpoint.AbsoluteUri, Launcher: launch);
            draftCloudPreferences = draftCloudPreferences with { AutoReview = DraftAutoOptions with { Model = independent } };
            draftLocalServiceLaunch = null;
            ApplyDraftCandidateDecoder(null);
            ApplyDraftCloudSettings(null, true);
            var standalone = autoLocalService;
            require(standalone != null && standalone != shared && draftDecoder == null &&
                autoCandidateDecoder == null && independentAutoDecoder != null, "独立自动校对错误依赖其他模型配置");
            await standalone.Ready.WaitAsync(token);
            require(AutoLocalServiceReady() && standalone.OwnedProcess is { HasExited: false } &&
                await decoder.ProbeLocalEndpointAsync(token), "独立自动校对服务未启动");
            ApplyDraftCloudSettings(null);
            require(autoLocalService == null && !await LocalPortIsListeningAsync(endpoint, token),
                "关闭自动校对后独立服务未退出");
        }
        finally
        {
            ApplyDraftCloudSettings(null);
            enableModel.Checked = false;
            StopDraftLocalService();
            draftCandidatePreferences = previousPreferences;
            draftLocalServiceLaunch = previousLaunch;
            ApplyDraftCandidateDecoder(previousDecoder);
            enableModel.Checked = previouslyEnabled;
            draftCloudPreferences = previousCloud;
            draftCloudSetting = previousSetting;
            draftDecoder = previousManual;
            independentAutoDecoder = previousIndependent;
            autoCandidateDecoder = previousAutoCandidate;
            autoCandidateRequested = previousAutoRequested;
            SetAutoLocalService(previousAutoDecoder, previousAutoLaunch);
            UpdateDraftReviewSwitchDescription();
            SizeDraftFooterContent();
            UpdateDraftCloudFooter();
        }
    }

    // The listener opens before the HTTP server is ready. The connection check must never send a prompt.
    private const string LocalLauncherFixtureScript = """
        $ErrorActionPreference = 'Stop'
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, __PORT__)
        $listener.Start()
        Start-Sleep -Milliseconds 900
        $encoding = [Text.Encoding]::GetEncoding(28591)
        try {
            while ($true) {
                $client = $listener.AcceptTcpClient()
                try {
                    $client.ReceiveTimeout = 2000
                    $stream = $client.GetStream()
                    $reader = [IO.StreamReader]::new($stream, $encoding, $false, 1024, $true)
                    try {
                        $request = $reader.ReadLine()
                        if ([string]::IsNullOrEmpty($request)) { continue }

                        $remaining = 0
                        while ($header = $reader.ReadLine()) {
                            if ($header -match '^Content-Length:\s*(\d+)\s*$') { $remaining = [int]$Matches[1] }
                        }
                        $body = ''
                        if ($request.StartsWith('OPTIONS ') -and $remaining -eq 0) {
                            $status = '204 No Content'
                        } else { $status = '405 Method Not Allowed' }
                        $bytes = [Text.Encoding]::UTF8.GetBytes($body)
                        $headers = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 $status`r`nContent-Length: $($bytes.Length)`r`nContent-Type: application/json`r`nConnection: close`r`n`r`n")
                        $stream.Write($headers, 0, $headers.Length)
                        if ($bytes.Length -gt 0) { $stream.Write($bytes, 0, $bytes.Length) }
                    } finally { $reader.Dispose() }
                } catch [IO.IOException] {
                    # Probe timeouts can disconnect while the synthetic service is still warming up.
                } finally { $client.Dispose() }
            }
        } finally { $listener.Stop() }
        """;
}
