using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed partial class TypingWindow
{
    // A candidate-only worker cannot answer an edits request. Replay contiguous
    // keystrokes with the committed text as its baseline, leaving live composition untouched.
    private async Task<string> ReviewWithLocalCandidatesAsync(TrialCloudDecoder decoder, TrialCloudRequest request,
        TrialDraftSession.Code[] codes, int start, CancellationToken cancellation)
    {
        if (!decoder.IsLoopback) throw new InvalidOperationException("本地预测只能使用本机服务。");
        int before = (request.SentenceMode ? DraftSentenceOptions : DraftAutoOptions).Before;
        string source = request.Before + request.Text;
        var output = new StringBuilder(request.Text);
        // Previously saved text has no keystrokes. Reuse unambiguous readings
        // for this local request only. Never write them into the document or learn them.
        if (!request.SentenceMode)
        {
            var byOffset = codes.ToDictionary(code => code.Start - start);
            for (int i = 0; i < request.CodeOffsets.Length; i++)
            {
                int offset = request.CodeOffsets[i];
                string reading = request.Pinyin[i];
                if (byOffset.ContainsKey(offset) || string.IsNullOrEmpty(reading) ||
                    !reading.All(char.IsAsciiLetterLower) || !Rune.TryGetRuneAt(request.Text, offset, out var rune)) continue;
                byOffset.Add(offset, new TrialDraftSession.Code(start + offset, rune.Utf16SequenceLength, reading,
                    TrialDraftSession.Selection.None, reading, RimeLab.FullPinyinSchema));
            }
            codes = byOffset.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray();
        }
        bool Eligible(TrialDraftSession.Code code) => !code.RawLetters && !string.IsNullOrEmpty(code.Keys) &&
            Array.BinarySearch(request.CodeOffsets, code.Start - start) >= 0 &&
            request.ProtectedOffsets?.Contains(code.Start - start) != true;

        for (int index = 0; index < codes.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            var first = codes[index];
            if (!Eligible(first)) { index++; continue; }
            int from = index++;
            while (index < codes.Length && index - from < 32 && codes[index].Start == codes[index - 1].End &&
                codes[index].Scheme == first.Scheme && Eligible(codes[index])) index++;
            int offset = first.Start - start;
            string original = request.Text.Substring(offset, codes[index - 1].End - first.Start);
            var group = codes[from..index];
            string keys = string.Concat(group.Select(code => code.Keys));
            string preedit = string.Join(' ', group.Select(code =>
                request.Pinyin[Array.BinarySearch(request.CodeOffsets, code.Start - start)]));
            string context = TrialDraftSession.Around(source, request.Before.Length + offset, 0, before, true);
            var input = new TrialModelCandidateRequest(first.Scheme, keys, preedit, context, new[] { original });
            using var work = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            work.CancelAfter(TimeSpan.FromSeconds(6));
            var reply = await decoder.RefineCandidateAsync(input, work.Token);
            string candidate = reply.Candidate;
            if (reply.Evaluated == false || candidate == null || candidate == original || candidate.Length != original.Length ||
                !HanText.TryHanOffsets(candidate, group.Length, out int[] offsets) ||
                !group.Select(code => code.Start - first.Start).SequenceEqual(offsets.Take(group.Length))) continue;
            cancellation.ThrowIfCancellationRequested();
            candidate = ProtectLocalWords(input, original, candidate, group);
            for (int i = 0; i < candidate.Length; i++) output[offset + i] = candidate[i];
        }
        // ApplyDraftProofreadReply still checks the original text, readings and protected
        // selections before applying any replacement, just like a normal batch.
        return output.ToString();
    }

    private async Task VerifyLocalAutoCandidates(Action<bool, string> require, Func<Func<bool>, Task> waitUntil)
    {
        int calls = 0;
        using var client = new HttpClient(new DraftCloudTestTransport((message, payload) =>
        {
            var messages = payload.GetProperty("messages");
            using var body = JsonDocument.Parse(messages[messages.GetArrayLength() - 1].GetProperty("content").GetString());
            var fields = body.RootElement;
            if (fields.GetProperty("scheme").GetString() == RimeLab.FullPinyinSchema)
            {
                require(message.RequestUri.IsLoopback && fields.GetProperty("keys").GetString() == "youhua" &&
                    fields.GetProperty("candidates")[0].GetString() == "油画", "旧文没有按反查的全拼送交本机预测");
                calls++;
                return """{"choices":[{"message":{"content":"{\"candidate\":\"优化\"}"}}]}""";
            }
            require(message.RequestUri.IsLoopback && fields.GetProperty("task").GetString() == "candidate" &&
                fields.GetProperty("scheme").GetString() == RimeLab.XiaoheSchema &&
                fields.GetProperty("keys").GetString() == "yzhx" && fields.GetProperty("context").GetString() == "前文。" &&
                fields.GetProperty("candidates")[0].GetString() == "油画" && !fields.TryGetProperty("after", out _),
                "本地自动校对未沿用候选协议或超出允许的前文");
            return ++calls == 1 ? """{"choices":[{"message":{"content":"{\"candidate\":\"优化\"}"}}]}""" :
                """{"choices":[{"message":{"content":"{\"candidate\":\"油布\"}"}}]}""";
        }));
        var local = new TrialCloudDecoder(new Uri("http://127.0.0.1:1/v1/chat/completions"), "fixture", "", client);
        var original = draftCandidateDecoder;
        var preferences = draftCloudPreferences;
        try
        {
            draftCloudPreferences = new DraftCloudPreferences("", "", Enabled: true, AutoReview:
                new AutoReviewOptions(true, Before: 3, Model: new AutoModelOptions(false, "", null, UseCandidate: true)));
            ApplyDraftCandidateDecoder(local);
            ApplyDraftCloudSettings(null, true);
            require(ReviewRunning && autoCandidateDecoder == local && draftDecoder == null &&
                !draftCloudSwitch.Checked && DraftAutoOptions.Enabled && AutoReviewConfigured &&
                IsAutoLocal(false) && draftCloudSwitch.Cloud, "沿用本地预测时错误依赖手动连接");
            for (int pass = 0; pass < 3; pass++)
            {
                DraftEditor.DocumentText = "旧前文。";
                DraftEditor.SetSourceSelection(draft.Text.Length, 0);
                InsertCommit("油画。", "yzhx", pass == 2 ? TrialDraftSession.Selection.Pointer :
                    TrialDraftSession.Selection.None, "you hua");
                PumpAutoReview(draft.AutoQueue.LastInput + 3100);
                await waitUntil(() => !draft.Reviews.Any(item => item.Request != null));
                ApplyDraftReplies();
                require(calls == Math.Min(2, pass + 1) && draft.Text == (pass == 0 ? "旧前文。优化。" : "旧前文。油画。"),
                    "沿用本地预测后的同音检查或手选保护失效");
                if (pass == 0)
                {
                    require(draft.Reviews.Any(item => item.Automatic && item.Highlights.Count > 0 &&
                        AppliedHighlight(item) == DraftReviewHighlight.Local), "沿用本地预测的自动校对应保留本地预测的蓝色");
                    require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "旧前文。油画。",
                        "本地自动校对无法撤回");
                }
            }
            DraftEditor.DocumentText = "";
            DraftEditor.DocumentText = "油画。";
            QueueCurrentDocumentReview();
            PumpAutoReview(Environment.TickCount64);
            await waitUntil(() => !draft.Reviews.Any(item => item.Request != null));
            ApplyDraftReplies();
            require(calls == 3 && draft.Text == "优化。" && draft.CodesFor(0, 2).Length == 0,
                "本机全文校对未处理旧文或将推断的拼音写回成了真实按键");
        }
        finally
        {
            ApplyDraftCloudSettings(null);
            ApplyDraftCandidateDecoder(original);
            draftCloudPreferences = preferences;
            DraftEditor.DocumentText = "";
        }
    }
}
