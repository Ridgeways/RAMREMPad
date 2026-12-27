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
    // Installed only for a single system composition. Never put application
    // text in the editor context, shared decoder or its fallback requests.
    private Func<TrialModelCandidateRequest, CancellationToken, Task<TrialModelCandidateResult>> systemContextPrediction;
    private CancellationTokenSource draftCandidateRequest;
    private int draftCandidateRevision;
    private string draftCandidateKeys = "";
    private sealed record EnglishContinuation(string Before, string Keys, string Spelling, string Candidate);
    private EnglishContinuation englishContinuation;
    private int draftSubmittedSyllables;
    private string draftCompositionId;
    private (TrialDraftSession Session, string Scheme, string Prefix, string Context, int WholeSyllables) draftCompositionScope;
    private bool draftCandidateConnected;
    private string draftCandidateError;
    private bool? draftCandidateEvaluated;
    private LocalServiceLaunch draftLocalServiceLaunch;
    private SharedLocalService draftLocalService;
    private CancellationTokenSource draftLocalServiceStartup;
    private bool draftLocalServiceFailed;
    internal bool HasDraftLocalModelService => draftLocalService?.OwnedProcess is { HasExited: false };

    private bool DraftLocalModelActive => (IsSystemInput || enableModel.Checked) &&
        (optionalDraftModel ? draftCandidateDecoder != null : draft == null || DraftUsesXiaohe);

    private void ApplyDraftCandidateDecoder(TrialCloudDecoder decoder)
    {
        StopDraftLocalService();
        draftCandidateDecoder = decoder?.IsLoopback == true ? decoder : null;
        draftCandidateConnected = false;
        draftCandidateError = null;
        if (optionalDraftModel) ChangeAutomaticMode();
        RefreshAutoCandidateRoute();
    }

    private void CancelDraftCandidateRequest()
    {
        var request = draftCandidateRequest;
        draftCandidateRequest = null;
        request?.Cancel();
    }

    private void TrackDraftCandidateKeys(string keys)
    {
        if (keys.Length == 0) systemContextPrediction = null;
        // Observe every edit, even if debounce or a busy worker hides it from
        // the next request. Backspacing and retyping must start a fresh prefix.
        if (keys.Length <= draftCandidateKeys.Length || !keys.StartsWith(draftCandidateKeys, StringComparison.Ordinal) ||
            modelSuspended || !DraftLocalModelActive)
        {
            draftCompositionId = null;
            draftCompositionScope = default;
            draftSubmittedSyllables = 0;
        }
        draftCandidateKeys = keys;
    }

    // A mixed candidate keeps its native keys. Resolve the Chinese suffix
    // before scheduling work so a half syllable cannot make Space wait for
    // a prediction that will never be sent.
    private EnglishContinuation EnglishTail(string keys)
    {
        int closing = preeditText.LastIndexOf('’');
        if (closing < 0 || closing == preeditText.Length - 1 || !DraftUsesXiaohe ||
            !nativePage.AtEnd || nativeCandidates.Length == 0) return null;
        int selected = selectedPreeditPrefix.Length == 0 ? 0 : lab.ConfirmedKeyCount();
        if (selected < 0 || selected >= keys.Length) return null;
        string native = nativeCandidates[Math.Clamp(nativePage.Highlight, 0, nativeCandidates.Length - 1)];
        var words = TrialDraftSession.MixedWords(native, keys[selected..]);
        if (words == null) return null;
        var word = words[^1];
        int start = selected + word.Key + word.Last - word.First;
        if (start >= keys.Length || (keys.Length - start) % 2 != 0) return null;
        return new(native[..word.Last], keys[start..], preeditText[(closing + 1)..].TrimStart(), native[word.Last..]);
    }

    // Count only complete pairs. A tone and an optional shape belong to the
    // preceding syllable. Partial keys keep the ordinary debounce.
    private static int CompleteXiaoheSyllables(ReadOnlySpan<char> keys)
    {
        int count = 0;
        while (!keys.IsEmpty)
        {
            if (keys.Length < 2 || !RimeLab.IsDoublePinyinSyllable(keys[..2], RimeLab.XiaoheSchema)) return 0;
            keys = keys[2..];
            if (!keys.IsEmpty && keys[0] is '7' or '8' or '9' or '0') keys = keys[1..];
            int shape = RimeLab.XiaoheInlineAuxiliaryLength(keys);
            if (shape is 1 or 2) return 0;
            keys = keys[shape..];
            count++;
        }
        return count;
    }

    // Enforce manual choices even with older backends and learned words.
    private string RespectInlineChoices(string text)
    {
        if (inlineShapes.Fixed == null || text == null) return text;
        var actual = text.EnumerateRunes().GetEnumerator();
        foreach (var expected in inlineShapes.Fixed.EnumerateRunes())
            if (!actual.MoveNext() || expected.Value != '.' && expected != actual.Current) return null;
        return actual.MoveNext() ? null : text;
    }

    private async void SendDraftCandidateIfDue()
    {
        if (!requestPending || draftCandidateRequest != null || draftLocalServiceStartup != null || Environment.TickCount64 < requestAt) return;
        // Another window may have started the service since this one connected without a launcher.
        if (!IsSystemInput && draftLocalService == null && !draftLocalServiceFailed && draftCandidateDecoder != null)
        {
            SynchronizeDraftLocalService(reuseOnly: true);
            if (draftLocalServiceStartup != null) return;
        }
        requestPending = false;
        if (draftLocalServiceFailed) return;
        if (draftLocalService?.OwnedProcess is { HasExited: true })
        {
            StopDraftLocalService();
            draftLocalServiceFailed = true;
            draftCandidateConnected = false;
            draftCandidateError = "本地模型服务已停止，可重新开启本地预测";
            RenderStatus();
            return;
        }
        var decoder = draftCandidateDecoder;
        if (decoder == null || EligibleKeys() is not { } keys) return;
        var predict = IsSystemInput ? systemContextPrediction : null;
        string context = ContextBeforeCaret();
        string prefix = selectedPreeditPrefix;
        // A manual selection remains part of Rime's input until the last segment
        // commits. Its key count varies with schema, tones and auxiliary codes.
        int offset = prefix.Length == 0 ? 0 : lab.ConfirmedKeyCount();
        if (offset >= keys.Length || (prefix.Length != 0 && (offset <= 0 ||
            !preeditText.StartsWith(prefix, StringComparison.Ordinal) || prefix.Length == preeditText.Length))) return;
        var tail = englishContinuation;
        string before = context + MixedContext() + prefix + tail?.Before;
        var scope = (draft, lab.CurrentInputScheme, prefix, before, DraftWholeSyllables);
        if (draftCompositionId == null || draftCompositionScope != scope)
        {
            draftCompositionId = Guid.NewGuid().ToString("N");
            draftCompositionScope = scope;
        }
        var request = new TrialModelCandidateRequest(lab.CurrentInputScheme, tail?.Keys ?? keys[offset..],
            tail?.Spelling ?? preeditText[prefix.Length..], before, tail == null ? nativeCandidates : [tail.Candidate],
            DraftWholeSyllables, draftCompositionId);
        var prediction = request;
        if (inlineShapes.Fixed != null)
        {
            if (inlineShapes.ModelKeys == null) return;
            prediction = request with { Keys = inlineShapes.ModelKeys, FixedCharacters = inlineShapes.Fixed };
        }
        if (DraftUsesXiaohe)
            draftSubmittedSyllables = Math.Max(draftSubmittedSyllables, CompleteXiaoheSyllables(prediction.Keys));
        int revision = draftCandidateRevision;
        // The local bridge waits up to five seconds for its worker and then reports a timeout.
        using var work = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        draftCandidateRequest = work;
        RenderStatus();
        long started = Environment.TickCount64;
        try
        {
            var result = predict == null ? await decoder.RefineCandidateAsync(prediction, work.Token)
                : await predict(prediction, work.Token);
            if (!IsCurrentCandidateRequest() || work.IsCancellationRequested ||
                EligibleKeys() != keys || selectedPreeditPrefix != prefix || ContextBeforeCaret() != context ||
                predict != systemContextPrediction) return;
            draftCandidateConnected = true;
            draftCandidateError = null;
            string candidate = result.Candidate;
            // Ignore whole-word echoes (e.g. 公益 for pending yi0 after selecting 公).
            if (candidate != null && (prefix.Length > 0 || tail != null) &&
                !HanText.TryHanOffsets(candidate, request.Preedit.Split(DraftSyllableSeparators,
                    StringSplitOptions.RemoveEmptyEntries).Length, out _)) candidate = null;
            // A local model can reorder candidates but must honor explicitly entered inline shape codes.
            if (candidate != null && RimeLab.UsesInlineAuxiliary(request.Keys, request.Scheme) &&
                !lab.MatchesInlineAuxiliary(lab.DelimitInlineShapes(keys, offset)[offset..], candidate)) candidate = null;
            string native = nativeCandidates[Math.Clamp(nativePage.Highlight, 0, nativeCandidates.Length - 1)];
            if (tail != null)
            {
                if (!string.IsNullOrEmpty(candidate)) candidate = tail.Before + candidate;
            }
            else candidate = RespectInlineChoices(ProtectLocalWords(request, native, candidate, evaluated: result.Evaluated == true));
            draftCandidateEvaluated = result.Evaluated;
            checkedMode = candidate == null ? "skip" : "whole";
            checkedMs = Environment.TickCount64 - started;
            if (!string.IsNullOrEmpty(candidate) && candidate != native)
                correction = candidate;
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            if (IsCurrentCandidateRequest())
            {
                draftCandidateConnected = false;
                draftCandidateError = "本地预测请求超时";
            }
        }
        catch (InvalidOperationException error)
        {
            if (IsCurrentCandidateRequest())
            {
                draftCandidateConnected = false;
                draftCandidateError = "本地预测 · " + error.Message;
            }
        }
        finally
        {
            if (draftCandidateRequest == work)
            {
                draftCandidateRequest = null;
                RenderCandidates();
                if (revision != draftCandidateRevision && queuedConfirmation.HasValue && requestPending)
                    SendDraftCandidateIfDue();
            }
        }

        bool IsCurrentCandidateRequest() => draftCandidateRequest == work && draftCandidateRevision == revision;
    }

    // Only the unselected suffix reaches here. Preserve whole learned words but
    // still allow the local model to improve the rest of the sentence.
    private string ProtectLocalWords(TrialModelCandidateRequest request, string original, string candidate,
        TrialDraftSession.Code[] replay = null, bool evaluated = false)
    {
        string keys = request.Keys, scheme = request.Scheme;
        bool inline = RimeLab.UsesInlineAuxiliary(keys, scheme);
        if (original.Length is < 2 or > 128 || keys.Length > 384 || !lab.HasInputScheme(scheme) ||
            (replay == null && scheme != lab.CurrentInputScheme) ||
            (keys.Contains('/') && (!inline || replay != null)) ||
            RimeLab.AuxiliaryShapeStart(keys, scheme) >= 0) return candidate;
        bool constrained = inline || keys.Any(char.IsAsciiDigit);
        bool preferences = lab.HasReviewPreferredWords && (!constrained || replay == null);
        string mask = candidate == null || candidate == original ? "" :
            lab.LearnedWordMask(original, replay == null ? null : keys, scheme,
                evaluated && replay == null && !constrained ? candidate : null);
        if (mask.Length == 0 && !preferences) return candidate;

        int count = original.EnumerateRunes().Count();
        if (count is < 2 or > 64 || !HanText.TryHanOffsets(original, count, out var source)) return candidate;
        if (mask.Length != count) mask = "";
        string proposed = candidate ?? original;
        if (!HanText.TryHanOffsets(proposed, count, out var output))
            return mask.Length == 0 ? candidate : original;

        // Without a manually confirmed prefix, do not splice half a prediction onto
        // a learned word. Keep a contiguous edit together if it crosses
        // the word boundary. Unchanged characters separate independent edits.
        if (IsSystemInput && replay == null && string.IsNullOrEmpty(request.Context) && mask.Length != 0)
        {
            int start = 0;
            char[] expanded = null;
            for (int end = 0; end <= count; end++)
            {
                if (end < count && !original.AsSpan(source[end]..source[end + 1])
                    .SequenceEqual(proposed.AsSpan(output[end]..output[end + 1]))) continue;
                var edit = mask.AsSpan(start, end - start);
                if (edit.Contains('1') && edit.Contains('0'))
                    Array.Fill(expanded ??= mask.ToCharArray(), '1', start, edit.Length);
                start = end + 1;
            }
            if (expanded != null) mask = new string(expanded);
        }

        // Reuse the editor's syllable alignment for full pinyin, double pinyin
        // and delimited input. Explicit tones and shape codes take priority.
        var codes = replay;
        if (preferences && codes == null)
        {
            using var pending = new TrialDraftSession();
            pending.RecordCommit(0, original, inline ? lab.DelimitInlineShapes(keys) : keys,
                TrialDraftSession.Selection.None, request.Preedit, scheme);
            codes = pending.CodesFor(0, original.Length);
        }
        if (preferences && codes.Length != count) preferences = false;
        if (!preferences && mask.Length == 0) return candidate;
        string[] bare = null;
        if (preferences && constrained)
        {
            bare = new string[count];
            for (int i = 0; i < count; i++)
            {
                var glyph = Rune.GetRuneAt(original, source[i]);
                bare[i] = ReviewSpellingForLearning(codes[i], glyph, glyph);
                if (bare[i] == null) { preferences = false; break; }
            }
        }
        var merged = new StringBuilder(proposed.Length);
        for (int i = 0; i < count;)
        {
            if (preferences)
            {
                int length = Math.Min(4, count - i);
                for (; length >= 2; length--)
                {
                    string spelling = bare != null
                        ? string.Join(scheme == RimeLab.FullPinyinSchema ? "'" : "", bare, i, length)
                        : scheme == RimeLab.FullPinyinSchema
                        ? string.Join("'", codes.Skip(i).Take(length).Select(code => code.Keys))
                        : string.Concat(codes[i].Keys, codes[i + 1].Keys,
                            length >= 3 ? codes[i + 2].Keys : "", length == 4 ? codes[i + 3].Keys : "");
                    string word = lab.ReviewPreferredWord(spelling, scheme);
                    if (word == null || !HanText.TryHanOffsets(word, length, out var target)) continue;
                    if (constrained)
                    {
                        // Check the original filters again before inserting a
                        // pending word that is not in the native dictionary yet.
                        bool allowed = true;
                        for (int j = 0; j < length && allowed; j++)
                            if (bare[i + j] != codes[i + j].Keys)
                                allowed = ReviewSpellingForLearning(codes[i + j], Rune.GetRuneAt(original, source[i + j]),
                                    Rune.GetRuneAt(word, target[j])) != null;
                        if (!allowed) continue;
                    }
                    // Background checks can preserve an accepted word, never
                    // insert a different historical spelling into the document.
                    if (replay != null && !original.AsSpan(source[i], source[i + length] - source[i]).SequenceEqual(word)) continue;
                    merged.Append(word);
                    break;
                }
                if (length >= 2) { i += length; continue; }
            }
            if (mask.Length != 0 && mask[i] == '1') merged.Append(original, source[i], source[i + 1] - source[i]);
            else merged.Append(proposed, output[i], output[i + 1] - output[i]);
            i++;
        }
        string result = merged.ToString();
        return result == proposed ? candidate : result;
    }

    private void VerifyLearnedLocalCandidate(string keys, int prefixLength, Action<bool, string> require)
    {
        string first = CurrentCandidate();
        var request = new TrialModelCandidateRequest(lab.CurrentInputScheme, keys, preeditText, "", nativeCandidates);
        string leading = prefixLength == 0 ? "" : "折个";
        string replaced = leading + "代选款";
        string expected = leading + "待选框";
        require(ProtectLocalWords(request, first, replaced) == expected,
            "实时纠词覆盖了已学习整词或影响了相邻候选");
        using var sample = new TrialDraftSession();
        sample.RecordCommit(0, first, keys, TrialDraftSession.Selection.None, preeditText, request.Scheme);
        var codes = sample.CodesFor(0, first.Length);
        require(ProtectLocalWords(request, first, replaced, codes) == expected && lab.Input() == keys &&
            CurrentCandidate() == first, "本机自动校对未保留用户词或干扰了待选拼音");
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

    // All windows and connection tests run on the same WinForms thread. Reserve the
    // listener before the first await so two open windows cannot both launch it.
    private sealed class SharedLocalService
    {
        private static readonly Dictionary<(string Host, int Port), SharedLocalService> listeners = new();
        private readonly (string Host, int Port) key;
        private CancellationTokenSource startup;
        private int users = 1;

        private SharedLocalService((string Host, int Port) key) => this.key = key;
        internal Process OwnedProcess { get; private set; }
        internal LocalServiceLaunch OwnedLaunch { get; private set; }
        internal Task Ready { get; private set; }

        internal static SharedLocalService Acquire(TrialCloudDecoder decoder, LocalServiceLaunch launch, out bool first)
        {
            var endpoint = decoder.Endpoint;
            var key = (endpoint.IdnHost == "localhost" ? "127.0.0.1" : endpoint.IdnHost, endpoint.Port);
            first = false;
            if (listeners.TryGetValue(key, out var current) && current.OwnedProcess is not { HasExited: true })
            {
                current.users++;
                return current;
            }
            if (launch is not { Enabled: true }) return null;

            first = true;
            var service = new SharedLocalService(key);
            listeners[key] = service;
            service.Ready = service.StartAsync(decoder, launch);
            return service;
        }

        private async Task StartAsync(TrialCloudDecoder decoder, LocalServiceLaunch launch)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            startup = timeout;
            var token = timeout.Token;
            try
            {
                bool existing = await LocalPortIsListeningAsync(decoder.Endpoint, token);
                token.ThrowIfCancellationRequested();
                if (existing) return;
                OwnedLaunch = ValidateDraftLocalServiceLaunch(launch, launch.Endpoint);
                OwnedProcess = StartDraftLocalServiceProcess(OwnedLaunch);
                await WaitForDraftLocalServiceAsync(OwnedProcess, decoder, token);
            }
            finally
            {
                startup = null;
                // External listeners remain entirely under their original owner's control.
                if (OwnedProcess == null) Unregister();
            }
        }

        private void Unregister()
        {
            if (listeners.GetValueOrDefault(key) == this) listeners.Remove(key);
        }

        internal void Release()
        {
            if (--users != 0) return;
            Unregister();
            startup?.Cancel();
            StopOwnedDraftLocalService(OwnedProcess);
            OwnedProcess = null;
        }
    }

    private async void SynchronizeDraftLocalService(bool reuseOnly = false)
    {
        var launch = draftLocalServiceLaunch;
        if (!DraftLocalModelActive)
        {
            draftCandidateConnected = false;
            StopDraftLocalService();
            return;
        }
        if (!Visible || draftLocalService != null || draftLocalServiceStartup != null) return;
        if (reuseOnly || launch is not { Enabled: true } ||
            !SameCloudEndpoint(launch.Endpoint, draftCandidatePreferences.Endpoint)) launch = null;

        var service = SharedLocalService.Acquire(draftCandidateDecoder, launch, out _);
        if (service == null) return;
        draftLocalService = service;
        using var startup = new CancellationTokenSource();
        draftLocalServiceStartup = startup;
        draftLocalServiceFailed = false;
        draftCandidateError = null;
        try
        {
            RenderStatus();
            await service.Ready.WaitAsync(startup.Token);
            if (draftLocalServiceStartup == startup && service.OwnedProcess == null)
            {
                draftLocalService = null;
                service.Release();
            }
        }
        catch (OperationCanceledException)
        {
            if (draftLocalServiceStartup == startup) SetDraftLocalServiceFailure("本地模型服务启动超时，可重新开启本地预测重试");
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
        cancellationToken.ThrowIfCancellationRequested();
        var service = SharedLocalService.Acquire(decoder, launch, out bool first);
        if (service == null) return (await decoder.TestConnectionAsync(cancellationToken), false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        try
        {
            await service.Ready.WaitAsync(token);
            return (await decoder.TestConnectionAsync(token), first && service.OwnedProcess != null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("本地模型服务启动或测试连接超时");
        }
        finally { service.Release(); }
    }

    private void StopDraftLocalService()
    {
        var startup = draftLocalServiceStartup;
        draftLocalServiceStartup = null;
        var service = draftLocalService;
        draftLocalService = null;
        draftLocalServiceFailed = false;
        startup?.Cancel();
        service?.Release();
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
        var originalCandidatePreferences = draftCandidatePreferences;
        bool originallyEnabled = enableModel.Checked;
        using var fixture = new CandidateFixture(sample, require);
        using var transport = new HttpClient(fixture, disposeHandler: false);
        var decoder = new TrialCloudDecoder(new Uri("http://127.0.0.1:1/v1/chat/completions"), "fixture", "", transport);
        try
        {
            require(CompleteXiaoheSyllables("uijp") == 2 && CompleteXiaoheSyllables("ui0/abjp8") == 2 &&
                CompleteXiaoheSyllables("uij") == 0 && CompleteXiaoheSyllables("ui0/a") == 0,
                "连续预测应按完整双拼音节计数，声调和形码不另计");
            require(lab.SelectInputScheme(RimeLab.FullPinyinSchema), "无法切换为全拼");
            ApplyDraftCandidateDecoder(decoder);
            enableModel.Checked = true;
            DraftEditor.DocumentText = sample;
            DraftEditor.SetSourceSelection(sample.Length, 0);
            // Replays by automatic review and spelling repair have no live composition.
            await decoder.RefineCandidateAsync(new TrialModelCandidateRequest(RimeLab.FullPinyinSchema,
                "qibu", "qi bu", sample, new[] { "起步" }), CancellationToken.None);
            fixture.ExpectedWholeSyllables = DraftWholeSyllables;
            // The scheme tests already committed 世界 nine times. Verify its
            // protection, then exercise an ordinary unlearned homophone.
            foreach (char key in "shi") require(DispatchEditorCharacter(key), "全拼未进入纠词");
            await waitUntil(() => checkedMode != null);
            string initial = fixture.CompositionId;
            foreach (char key in "jie") require(DispatchEditorCharacter(key), "全拼未继续组字");
            await waitUntil(() => checkedMode != null);
            require(fixture.CompositionId == initial, "连续追加音节未沿用当前组字");
            require(CurrentCandidate() == "世界" && correction == null, "本地预测覆盖了多次上屏的已学词");
            require(SendNavigation(BackSpace) && DispatchEditorCharacter('e') && lab.Input() == "shijie",
                "退格重输未恢复原键序");
            await waitUntil(() => checkedMode != null);
            string retyped = fixture.CompositionId;
            require(retyped != initial, "退格重输复用了旧组字");
            draftCandidatePreferences = originalCandidatePreferences with { WholeSyllables = 24 };
            fixture.ExpectedWholeSyllables = 24;
            ApplyDraftCandidateDecoder(decoder);
            await waitUntil(() => checkedMode != null);
            require(fixture.CompositionId != retyped, "切换预测设置仍复用旧组字");
            string configured = fixture.CompositionId;
            CancelComposition();
            foreach (char key in "shijie") require(DispatchEditorCharacter(key), "重新组字未进入纠词");
            await waitUntil(() => checkedMode != null);
            require(fixture.CompositionId != configured, "取消后重输相同键序复用了旧组字");
            CancelComposition();
            foreach (char key in "youxiang") require(DispatchEditorCharacter(key), "全拼未进入新词纠词");
            await waitUntil(() => checkedMode != null);
            require(CurrentCandidate() == "油箱", "未学习词未参与本地预测");
            require(draftModelActivity.StartsWith("本地模型已换首选", StringComparison.Ordinal), "本地换词状态未显示");
            require(DispatchEditorCharacter(' ') && draft.Text == sample + "油箱", "接口返回的全拼候选未正常上屏");
            enableModel.Checked = false;
            foreach (char key in "shijie") require(DispatchEditorCharacter(key), "停用纠词后无法继续打字");
            require(DispatchEditorCharacter(' ') && draft.Text == sample + "油箱世界", "停用后未回到 Rime 候选");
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
                "上一条本地预测仍在运行时发出了新请求");
            fixture.ReleaseHeldRequest();
            await waitUntil(() => fixture.RequestCount == sent + 1 &&
                draftModelActivity?.StartsWith("本地模型已校对 · 首选未变", StringComparison.Ordinal) == true);
            require(lab.Input() == "qibu" && draft.Text == sample && correction == null,
                "上一条拼音的返回结果干扰了最新候选");
            foreach (var (keys, statusText) in new[]
            {
                ("qibu", "本地模型已校对 · 首选未变"), ("nihao", "本地模型跳过"),
                ("zaijian", "本地服务已响应"), ("zheli", "本地预测 · 模型请求失败（HTTP 503）")
            })
            {
                CancelComposition();
                DraftEditor.DocumentText = sample;
                DraftEditor.SetSourceSelection(sample.Length, 0);
                foreach (char letter in keys) require(DispatchEditorCharacter(letter), "状态验收未进入纠词");
                await waitUntil(() => draftModelActivity?.StartsWith(statusText, StringComparison.Ordinal) == true);
                require(draft.Text == sample && correction == null, "候选状态回退时改变了正文或首选");
            }
            foreach (var (scheme, input, reply, key) in new[]
            {
                (RimeLab.XiaoheSchema, "gsyi", "公益", ' '),
                (RimeLab.XiaoheSchema, "gs7yi", "亦", ','),
                (RimeLab.FullPinyinSchema, "gongyi", "益", '1')
            })
            {
                CancelComposition();
                require(lab.SelectInputScheme(scheme), "无法切换分段验收方案");
                ApplyDraftInputOptions(draftInputOptions);
                DraftEditor.DocumentText = sample;
                DraftEditor.SetSourceSelection(sample.Length, 0);
                fixture.ExpectedScheme = scheme;
                fixture.PartialReply = null;
                foreach (char letter in input) require(DispatchEditorCharacter(letter), "分段选词输入失败");
                await waitUntil(() => checkedMode != null);
                string unselected = fixture.CompositionId;
                for (int page = 0; page < 12 && !nativeCandidates.Contains("公"); page++)
                    if (!SendNavigation(PageDownKey)) break;
                int index = Array.IndexOf(nativeCandidates, "公");
                require(index >= 0, "未找到可手选的「公」 · " + input);
                Choose(new("公", index), TrialDraftSession.Selection.Number);
                fixture.PartialReply = reply;
                require(DispatchEditorCharacter('0') && lab.Input() == input + "0" &&
                    CandidatePopup.FormatPreedit(preeditText) == "公 yì", "分段选词声调显示错误 · " + preeditText);
                string first = nativeCandidates[0];
                await waitUntil(() => checkedMode != null);
                require(fixture.CompositionId != unselected, "手选前缀未隔离旧组字");
                require(!CandidateEntries().Any(item => item.Text == "公益") &&
                    CurrentCandidate() == (reply == "公益" ? first : reply), "已选部分再次进入候选 · " + reply);
                string expected = sample + "公" + CurrentCandidate() + (key == ',' ? "，" : "");
                require(DispatchEditorCharacter(key) && lab.Input().Length == 0 && draft.Text == expected,
                    "分段选词上屏丢失或重复已选文字 · " + draft.Text);
            }
            fixture.PartialReply = null;
            fixture.ExpectedScheme = RimeLab.XiaoheSchema;
            require(lab.SelectInputScheme(fixture.ExpectedScheme), "无法切换回小鹤双拼");
            ApplyDraftInputOptions(draftInputOptions);
            foreach (var (pick, reply) in new[]
            {
                ("click", "一二者网络"), ("click", "一二这网络"),
                ("space", "一二者网络"), ("auto", "一二者网络")
            })
            {
                DraftEditor.DocumentText = sample;
                DraftEditor.SetSourceSelection(sample.Length, 0);
                foreach (char key in "yiervewhlo") require(DispatchEditorCharacter(key), "间接辅预测组字失败");
                require(SendNavigation(TabKey) && SendNavigation(TabKey) && SendNavigation(TabKey) &&
                    DispatchEditorCharacter('/') && DispatchEditorCharacter('q'), "未能定位中间音节");
                fixture.FixedReply = reply;
                if (pick == "auto") require(DispatchEditorCharacter('e'), "自动锁字丢键");
                else if (pick == "space")
                {
                    int index = CandidateEntries().FindIndex(e => e.Text == "者");
                    require(index >= 0, "未找到要用空格锁定的字");
                    for (int i = 0; i < index; i++) require(SendNavigation(DownKey), "无法切换单字候选");
                    require(DispatchEditorCharacter(' '), "空格锁字丢键");
                }
                else Choose(CandidateEntries().First(e => e.Text == "者"), TrialDraftSession.Selection.Pointer);
                require(lab.Input() == (pick == "auto" ? "yierve/qewhlo" : "yierve/qwhlo") &&
                    lab.CaretAtEnd() && selectedPreeditPrefix == "" && draft.Text == sample,
                    "锁字后未回到末尾，或本地预测前已经提交了部分拼音");
                string native = nativeCandidates[0];
                await waitUntil(() => checkedMode != null && fixture.FixedReply == null);
                require(CurrentCandidate() == (reply[2] == '者' ? reply : native) && draft.Text == sample,
                    "未按已选字约束整串预测");
                require(SendNavigation(TabKey) && inlineShapes.RawLeft?.EndsWith("者 wh", StringComparison.Ordinal) == true,
                    "整句预测返回后 Tab 丢失了刚锁定的位置");
                CancelComposition();
            }
            DraftEditor.DocumentText = sample;
            DraftEditor.SetSourceSelection(sample.Length, 0);
            // Use a fresh prefix. Earlier picks learned a protected phrase in
            // this same temporary dictionary, which must outrank a prediction.
            fixture.TailReply = "伍肆叁者";
            foreach (char key in "wusisjve/q") require(DispatchEditorCharacter(key), "句尾间接辅预测组字失败");
            require(pickingInlineGlyph && !PrepareConfirmation(' '),
                "确认末字仍在等待下一次预测");
            await waitUntil(() => checkedMode != null);
            var picks = CandidateEntries();
            require(picks[0] is { Text: "者", NativeIndex: -1 } && popup.ShapeHintAt(0) == "qe" &&
                picks.Count(e => e.Text == "者") == 1, "预测的末字未显示形码或挤占多个位置");
            fixture.FixedReply = "五四三这";
            require(DispatchEditorCharacter(' ') && lab.Input() == "wusisjve/q" && draft.Text == sample &&
                inlineShapes.Fixed == "...者" && CurrentCandidate() == fixture.TailReply && !PrepareConfirmation(' '),
                "预测的末字未单独锁定，或整句确认仍等待后台换词");
            await waitUntil(() => checkedMode != null && fixture.FixedReply == null);
            string shown = CandidateEntries()[0].Text;
            require(shown.EndsWith("者") && DispatchEditorCharacter(' ') && lab.Input() == "" && draft.Text == sample + shown,
                "预测覆盖了末字，或第二次空格提交的内容与可见整句不符");
        }
        finally
        {
            fixture.ReleaseHeldRequest();
            CancelComposition();
            lab.SelectInputScheme(originalScheme);
            ApplyDraftInputOptions(draftInputOptions);
            draftCandidatePreferences = originalCandidatePreferences;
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
        internal string PartialReply { get; set; }
        internal string FixedReply { get; set; }
        internal string TailReply { get; set; }
        internal string ExpectedScheme { get; set; } = RimeLab.FullPinyinSchema;
        internal int? ExpectedWholeSyllables { get; set; }
        internal string CompositionId { get; private set; }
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
            require(payload.EnumerateObject().All(field => field.Name is "task" or "scheme" or "keys" or "preedit" or
                "context" or "candidates" or "wholeSyllables" or "compositionId" or "fixedCharacters"),
                "本地预测请求包含未声明的字段");
            string keys = payload.GetProperty("keys").GetString();
            require(envelope.GetProperty("model").GetString() == "fixture" &&
                payload.GetProperty("task").GetString() == "candidate", "实时纠词未使用模型连接");
            if (ExpectedWholeSyllables is int limit)
            {
                CompositionId = payload.GetProperty("compositionId").GetString();
                require(Guid.TryParseExact(CompositionId, "N", out var id) && id.ToString("N") == CompositionId &&
                    payload.GetProperty("wholeSyllables").GetInt32() == limit, "实时预测组字标识或整句音节上限错误");
            }
            else require(!payload.TryGetProperty("compositionId", out _) && !payload.TryGetProperty("wholeSyllables", out _),
                "非实时预测请求携带了实时组字参数");
            string constrained = null;
            if (payload.TryGetProperty("fixedCharacters", out var fixedCharacters))
            {
                bool atTail = keys == "wusisjve";
                require(FixedReply != null && fixedCharacters.GetString() == (atTail ? "...者" : "..者..") &&
                    (atTail || keys == "yiervewhlo") &&
                    payload.GetProperty("context").GetString() == context &&
                    payload.GetProperty("candidates").EnumerateArray().All(item => item.GetString()[atTail ? 3 : 2] == '者'),
                    "整串拼音、已选字位置或预测语境有误");
                constrained = FixedReply;
                FixedReply = null;
            }
            else if (PartialReply != null)
                require(keys == "yi0" && payload.GetProperty("preedit").GetString() == "yi0" &&
                    payload.GetProperty("context").GetString() == context + "公", "已选的「公」未与待选音节分开");
            else
                require(payload.GetProperty("scheme").GetString() == ExpectedScheme &&
                    payload.GetProperty("context").GetString() == context, "实时纠词未使用方案语境");
            if (Interlocked.Exchange(ref holdNext, 0) != 0)
            {
                started.TrySetResult(true);
                await release.Task.WaitAsync(cancellationToken);
            }
            if (keys == "zheli") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            string candidate = keys == "youxiang" ? "油箱" : keys == "shijie" &&
                payload.GetProperty("candidates").EnumerateArray().Any(item => item.GetString() == "世界") ? "视界" : constrained ?? PartialReply ?? TailReply;
            string result = keys switch
            {
                "shijie" or "youxiang" => JsonSerializer.Serialize(new { candidate, evaluated = true }),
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
