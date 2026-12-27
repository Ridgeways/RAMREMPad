using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed partial class TypingWindow
{
    // Only called for an explicit action in the active window. Loading settings,
    // restoring tabs and receiving cross-window updates must never enqueue files.
    private void QueueCurrentDocumentReview()
    {
        if (draft == null || activeDraftTab.SkipAutoReview || draft.Text.Length == 0 || !DraftAutoOptions.Enabled ||
            !AutoReviewConfigured || autoLocalServiceFailed) return;
        draft.AutoQueue.QueueDocument(draft,
            Environment.TickCount64 - DraftAutoOptions.PauseSeconds * 1000L);
    }

    private void TrackAutoCommit(int start, string text, string keys, TrialDraftSession.Selection choice)
    {
        if (activeDraftTab.SkipAutoReview) return;
        int end = start + text.Length;
        if (end > draft.Text.Length || !draft.Text.AsSpan(start, text.Length).SequenceEqual(text)) return;
        if (draft.CodeBlocks.Any(block => block.Start < end && block.End > start) ||
            DraftImageText.Intersects(draft.Text, start, end)) return;
        long now = Environment.TickCount64;
        if (DraftSentenceOptions.Enabled && SentenceReviewConfigured && !sentenceLocalServiceFailed)
            Track(draft.SentenceQueue, DraftSentenceOptions, true);
        if (DraftAutoOptions.Enabled && AutoReviewConfigured && !autoLocalServiceFailed)
            Track(draft.AutoQueue, DraftAutoOptions, false);

        void Track(DraftAutoQueue queue, AutoReviewOptions options, bool sentence)
        {
            // Standalone punctuation connects successive Rime commits. A paste
            // or an opened document is never a source for either queue.
            if (string.IsNullOrEmpty(keys) && (queue.Empty || !text.All(ch =>
                char.IsPunctuation(ch) || char.IsWhiteSpace(ch) || sentence && char.IsAsciiLetterOrDigit(ch)))) return;
            int from = start;
            if (options.ProtectSelections)
            {
                if (!sentence && choice != TrialDraftSession.Selection.None) return;
                // Rime may have dropped the flag for a segmented selection.
                if (selectedPreeditPrefix.Length > 0 && text.StartsWith(selectedPreeditPrefix, StringComparison.Ordinal))
                {
                    draft.ProtectAutoPrefix(start, selectedPreeditPrefix.Length);
                    if (!sentence) from += selectedPreeditPrefix.Length;
                }
            }
            queue.Add(from, end, now);

            // A pause may already have submitted this unfinished sentence.
            // Invalidate that reply before the next editor tick can apply it.
            if (!sentence || !draft.Reviews.Any(item => item.Automatic && !item.SentenceMode &&
                (item.Request != null || draftReplies.Any(reply => reply.Review == item)))) return;
            for (int i = start; i < end; i++)
            {
                if (!draft.IsCloudBoundary(i)) continue;
                var clause = draft.CloudTargetAt(i + 1, 0, true);
                InterruptAutoReviews(clause.Start, clause.Length, batchesOnly: true);
                break;
            }
        }
    }

    private void PrioritizeManualReview(int start, int length)
    {
        InterruptAutoReviews(start, length, batchesOnly: false);
        draft.AutoQueue.Edit(start, length, length);
        draft.SentenceQueue.Edit(start, length, length);
    }

    private void InterruptAutoReviews(int start, int length, bool batchesOnly)
    {
        int end = start + length;
        foreach (var item in draft.Reviews.Where(item => item.Automatic && item.BeforeEdit == null &&
            (!batchesOnly || !item.SentenceMode) && item.Start < end && item.End > start).ToArray())
        {
            bool awaitingApply = draftReplies.RemoveAll(reply => reply.Review == item) > 0;
            if (!awaitingApply && item.Request == null && !item.Stale) continue;
            // Only an interrupted batch has other clauses to preserve. An undone
            // word also has no BeforeEdit, but must never seed another request.
            if (!item.Stale && !item.SentenceMode)
                draft.AutoQueue.Add(item.Start, item.End, Environment.TickCount64);
            draft.Reviews.Remove(item);
            item.Request?.Cancel();
        }
    }

    private void PumpAutoReview(long now)
    {
        if (Disposing || IsDisposed || activeDraftTab.SkipAutoReview) return;
        if (!draft.SentenceQueue.Empty && now >= draft.SentenceQueue.NextCheck &&
            DraftSentenceOptions.Enabled && SentenceReviewConfigured &&
            TryPumpAutoReview(draft.SentenceQueue, DraftSentenceOptions, true, now)) return;
        if (!draft.AutoQueue.Empty && now >= draft.AutoQueue.NextCheck && DraftAutoOptions.Enabled && AutoReviewConfigured)
            TryPumpAutoReview(draft.AutoQueue, DraftAutoOptions, false, now);
    }

    private bool TryPumpAutoReview(DraftAutoQueue queue, AutoReviewOptions options, bool sentence, long now)
    {
        // A previous batch can still be running on another sentence. It must
        // not hold up a newly completed clause, but manual work always wins.
        bool Blocks(TrialDraftSession.Review item) => !sentence || !item.Automatic || item.SentenceMode;
        // Leave batches in the queue while the local server warms up or a
        // foreground composition needs its candidate response first.
        if (!(sentence ? SentenceLocalServiceReady() : AutoLocalServiceReady()) ||
            ((sentence ? sentenceCandidateDecoder : autoCandidateDecoder) != null &&
            (draftCandidateRequest != null || requestPending || HasComposition)) ||
            draftReplies.Any(reply => Blocks(reply.Review)) || draft.Reviews.Any(item => item.Request != null && Blocks(item)))
        {
            queue.NextCheck = now + 150;
            return false;
        }
        (int Start, int Length) batch;
        bool ready = sentence ? queue.TakeSentence(draft, now, out batch) :
            queue.Take(draft.Text, options.Minimum, options.Maximum, options.PauseSeconds, now, out batch);
        if (!ready) return false;
        int start = batch.Start;
        string text = draft.Text.Substring(start, batch.Length);
        int length = TrialDraftSession.CloudReviewBodyLength(text);
        if (length == 0) return true;
        // Fences can appear after queueing. Never send them in either the target
        // or its context, even when a long document is split next to a code block.
        var blocks = draft.CodeBlocks;
        int nextBlock = DraftCodeBlock.FirstEndingAfter(blocks, start);
        int end = start + batch.Length;
        if ((nextBlock < blocks.Count && blocks[nextBlock].Start < end) ||
            DraftImageText.Intersects(draft.Text, start, end)) return true;
        int beforeLimit = nextBlock > 0 ? Math.Min(options.Before, start - blocks[nextBlock - 1].End) : options.Before;
        int afterLimit = nextBlock < blocks.Count ? Math.Min(options.After, blocks[nextBlock].Start - end) : options.After;
        var codes = draft.CodesFor(start, length);
        var locked = ProtectedAutoOffsets(codes, start, options.ProtectSelections);
        var readings = DraftReviewReadings(codes, start, text[..length]);
        // In sentence mode protected words stay visible beside the masked
        // syllables. Even a malformed reply can't replace them during apply.
        if (sentence) readings.RemoveAll(entry => Array.BinarySearch(locked, entry.Offset) >= 0);
        if (!readings.Any(entry => Array.BinarySearch(locked, entry.Offset) < 0)) return true;
        var (before, stable) = sentence
            ? (TrialDraftSession.Around(draft.Text, start, batch.Length, beforeLimit, true), 0)
            : AutoBefore(draft.Text, start, beforeLimit, options.Maximum);
        string after = TrialDraftSession.Around(draft.Text, start, batch.Length, afterLimit, false);
        if (!sentence && DraftSentenceOptions.Enabled && SentenceReviewConfigured && SameAutomaticModel() &&
            queue.DeferRepeatedBatch(start, length, batch.Length, before, after)) return true;
        // Also cover clauses delayed while a local service was starting.
        if (sentence) InterruptAutoReviews(start, length, batchesOnly: true);
        var request = new TrialCloudRequest(text, readings.Select(entry => entry.Pinyin).ToArray(), before, after)
        {
            Kind = sentence ? TrialReviewKind.AutoSentence : TrialReviewKind.AutoProofread,
            EnglishSpans = draft.EnglishSpans(start, length),
            ProtectedOffsets = locked, BeforeStart = start - before.Length, StableBeforeLength = stable,
            CodeOffsets = readings.Select(entry => entry.Offset).ToArray()
        };
        _ = SendAutoReviewAsync(activeDraftTab, start, text[..length], request);
        return true;
    }

    // Keep an identical earlier message across adjacent batches, followed by a
    // growing tail. Advance the anchor in steps without exceeding the user's cap.
    private static (string Text, int Stable) AutoBefore(string source, int start, int limit, int batchSize)
    {
        int from = Math.Max(0, start - limit);
        DraftImageText.Clip(source, ref from, ref start, true);
        if (from > 0) limit = start - from;
        if (limit < 800) return (TrialDraftSession.Around(source, start, 0, limit, true), 0);
        int step = Math.Min(limit / 5, batchSize * 2);
        int anchor = start <= limit ? 0 : ((start - limit + step - 1) / step) * step;
        int split = anchor + limit - step;
        if (char.IsLowSurrogate(source[anchor])) anchor++;
        if (split > start) return (source[anchor..start], 0);
        if (split < source.Length && char.IsLowSurrogate(source[split])) split--;
        return (source[anchor..start], split - anchor);
    }

    // Resolve this when sending. Changing the model later must not recolor past edits.
    private static bool UsesPredictionModel(AutoModelOptions route, DraftCloudPreferences manual,
        DraftCloudPreferences prediction)
    {
        if (route?.UseCandidate == true) return true;
        string endpoint = route?.ShareConnection == false ? route.Endpoint : manual.Endpoint;
        string model = route?.Model ?? manual.Model;
        return !string.IsNullOrWhiteSpace(model) &&
            string.Equals(model.Trim(), prediction.Model?.Trim(), StringComparison.Ordinal) &&
            Uri.TryCreate(endpoint, UriKind.Absolute, out var address) && address.IsLoopback &&
            SameCloudEndpoint(endpoint, prediction.Endpoint);
    }

    private async Task SendAutoReviewAsync(DraftTab tab, int start, string body, TrialCloudRequest request)
    {
        using var ticket = new CancellationTokenSource();
        bool sentence = request.SentenceMode;
        var item = new TrialDraftSession.Review
        {
            Automatic = true, SentenceMode = sentence, LocalReview = IsAutoLocal(sentence),
            UsesPredictionModel = UsesPredictionModel((sentence ? DraftSentenceOptions : DraftAutoOptions).Model,
                draftCloudPreferences, draftCandidatePreferences),
            Start = start, Length = body.Length, Request = ticket
        };
        tab.Session.Reviews.Add(item);
        UpdateDraftCloudFooter();
        bool queued = false;
        try
        {
            var candidate = sentence ? sentenceCandidateDecoder : autoCandidateDecoder;
            var decoder = sentence ? SentenceDecoder : AutoDecoder;
            string result = candidate != null
                ? await ReviewWithLocalCandidatesAsync(candidate, request, tab.Session.CodesFor(start, body.Length), start, ticket.Token)
                : await decoder(request, ticket.Token);
            if (ticket.IsCancellationRequested || !tab.Open || item.Stale) return;
            if (sentence && (result == null || TrialDraftSession.CloudReviewBodyLength(result) == body.Length &&
                result.AsSpan(0, body.Length).SequenceEqual(body)))
            {
                if (!tab.Session.AutoQueue.Empty && tab.Owner.DraftAutoOptions.Enabled && tab.Owner.AutoReviewConfigured && tab.Owner.SameAutomaticModel())
                    tab.Session.AutoQueue.RememberSentence(item.Start, item.Length, request.Before, request.After);
                return;
            }
            if (result == null) return;
            if (sentence)
            {
                // F8 treats the closing delimiter as context. Models sometimes
                // omit it or normalize the punctuation in a full-sentence reply.
                if (TrialDraftSession.CloudReviewBodyLength(result) != body.Length) return;
            }
            else if (result.Length != request.Text.Length ||
                !result.AsSpan(body.Length).SequenceEqual(request.Text.AsSpan(body.Length))) return;
            if (result[..body.Length] == body) return;
            var readings = request.CodeOffsets.Zip(request.Pinyin)
                .Where(pair => Array.BinarySearch(request.ProtectedOffsets, pair.First) < 0)
                .ToDictionary(pair => pair.First, pair => pair.Second);
            tab.Replies.Add(new DraftReply(item, body, result[..body.Length], readings));
            queued = true;
        }
        catch (OperationCanceledException) when (ticket.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!ticket.IsCancellationRequested && tab.Open)
            {
                string title = sentence ? "自动改句失败" : "自动校对失败";
                string detail = error is InvalidOperationException ? error.Message : sentence ? "本句已跳过。" : "本批已跳过。";
                tab.Owner.SetDraftCloudStatus($"{title} · {detail}", title, tab);
            }
        }
        finally
        {
            item.Request = null;
            if (!queued) tab.Session.Reviews.Remove(item);
            if (tab.Active) tab.Owner.UpdateDraftCloudFooter();
        }
    }

    private void ApplyDraftProofreadReply(DraftReply reply)
    {
        var batch = reply.Review;
        draft.Reviews.Remove(batch);
        UpdateDraftCloudFooter();
        var options = batch.SentenceMode ? DraftSentenceOptions : DraftAutoOptions;
        if (batch.Stale || (batch.Automatic ? !options.Enabled : draftDecoder == null) ||
            batch.Start < 0 || batch.End > draft.Text.Length ||
            draft.Text.Substring(batch.Start, batch.Length) != reply.Original ||
            draft.CodeBlocks.Any(block => block.Start < batch.End && block.End > batch.Start) ||
            DraftImageText.Intersects(draft.Text, batch.Start, batch.End))
            return;

        // Apply only the changed words. Editing another sentence in the same
        // batch later must not destroy the correction's undo record.
        for (int i = 0; i < batch.Length;)
        {
            if (!Rune.TryGetRuneAt(reply.Original, i, out var oldRune) ||
                !Rune.TryGetRuneAt(reply.Replacement, i, out var newRune) ||
                oldRune.Utf16SequenceLength != newRune.Utf16SequenceLength) break;
            int first = i;
            i += oldRune.Utf16SequenceLength;
            if (oldRune == newRune) continue;
            while (i < batch.Length && Rune.TryGetRuneAt(reply.Original, i, out oldRune) &&
                Rune.TryGetRuneAt(reply.Replacement, i, out newRune) && oldRune != newRune &&
                oldRune.Utf16SequenceLength == newRune.Utf16SequenceLength) i += oldRune.Utf16SequenceLength;

            int start = batch.Start + first, length = i - first;
            var codes = draft.CodesFor(start, length);
            if ((batch.SelectionProofread || options.ProtectSelections) && codes.Any(code => code.Locked || code.AutoProtected)) continue;
            var item = new TrialDraftSession.Review
            {
                Start = start, Length = length, Automatic = batch.Automatic,
                SentenceMode = batch.SentenceMode, LocalReview = batch.LocalReview,
                UsesPredictionModel = batch.UsesPredictionModel
            };
            var readings = reply.Readings.Where(pair => pair.Key >= first && pair.Key < i)
                .ToDictionary(pair => pair.Key - first, pair => pair.Value);
            var word = new DraftReply(item, reply.Original[first..i], reply.Replacement[first..i], readings);
            if (!TryDraftReplacement(word, out var nextCodes, out var highlights, out var verified) ||
                verified != word.Replacement) continue;
            item.BeforeEdit = word.Original;
            item.BeforeEditCodes = codes.Select(code => code with { Start = code.Start - start }).ToArray();
            draft.Reviews.Add(item);
            ApplyDraftText(item, word.Replacement, nextCodes);
            item.Highlights = highlights;
        }
        if (batch.SelectionProofread && !batch.Automatic)
        {
            // A manual F8 selection uses the batch path for longer passages.
            // Learn only verified edits actually applied, with their adjacent
            // typed syllables available for word boundaries.
            string applied = draft.Text.Substring(batch.Start, batch.Length);
            if (applied != reply.Original)
                LearnDraftReplacement(batch, reply.Original, applied, draft.CodesFor(batch.Start, batch.Length)
                    .Select(c => c with { Start = c.Start - batch.Start }).ToArray(), complete: false, defer: true);
        }
        UpdateDraftCloudFooter();
    }

    private async Task VerifyAutoSentenceReview(Action<bool, string> require, Func<Func<bool>, Task> waitUntil)
    {
        var prediction = new DraftCloudPreferences("http://127.0.0.1:18575/v1/chat/completions", "prediction");
        var shared = new AutoModelOptions(true, prediction.Model, null);
        var own = shared with { ShareConnection = false, Endpoint = prediction.Endpoint };
        require(UsesPredictionModel(null, prediction, prediction) && UsesPredictionModel(own, prediction, prediction) &&
            UsesPredictionModel(shared, prediction with { Model = "other" }, prediction) &&
            !UsesPredictionModel(own with { Model = "other" }, prediction, prediction) &&
            !UsesPredictionModel(own with { Endpoint = "http://127.0.0.1:18576/v1/chat/completions" }, prediction, prediction),
            "相同预测模型应同时匹配接口和模型名");
        var options = new AutoReviewOptions(true, Before: 3, After: 2,
            Model: new AutoModelOptions(false, "fixture", null, "https://sentence.invalid/v1/chat/completions"),
            SentenceMode: true);
        require(JsonSerializer.Deserialize<AutoReviewOptions>(JsonSerializer.Serialize(options)) == options &&
            !JsonSerializer.Deserialize<AutoReviewOptions>("{}").SentenceMode, "自动改句设置未保存或改变了旧版默认值");
        using (var sample = new TrialDraftSession())
        {
            const string symbols = "甲3.14和1,234，乙a.b……丙？！”丁；尾句";
            sample.Update(symbols);
            var queue = sample.SentenceQueue;
            queue.Add(0, symbols.Length, 200);
            foreach (string clause in new[] { "甲3.14和1,234，", "乙a.b……", "丙？！”", "丁；" })
            {
                require(queue.TakeSentence(sample, 200, out var actual) &&
                    actual == sample.CloudTargetAt(actual.Start + actual.Length, 0, true) &&
                    symbols.Substring(actual.Start, actual.Length) == clause, "自动改句与手动断句规则不一致");
            }
            require(!queue.TakeSentence(sample, 100000, out _), "没有标点的尾句被停顿送出");
            sample.Update("甲3.");
            queue.Clear();
            queue.Add(0, 3, 100);
            require(!queue.TakeSentence(sample, 110, out _), "可能的小数点没有等待下一位数字");
            sample.Update("甲3.14。");
            queue.Add(3, 6, 130);
            require(queue.TakeSentence(sample, 130, out var number) && number == (0, 6), "连续数字被小数点拆开");

            sample.Update("旧稿。甲乙丙。丁戊己。");
            var documentQueue = sample.AutoQueue;
            sample.RecordCommit(3, "甲乙丙", "jxyibk", TrialDraftSession.Selection.None, "jia yi bing");
            sample.Reviews.Add(new TrialDraftSession.Review { Start = 3, Length = 1, BeforeEdit = "假" });
            sample.Reviews.Add(new TrialDraftSession.Review { Start = 4, Length = 1, Proposal = "已" });
            sample.Reviews.Add(new TrialDraftSession.Review { Start = 5, Length = 2, Automatic = true });
            documentQueue.QueueDocument(sample, 0);
            sample.Update("旧稿。甲乙丙。丁新己。", 8, 1);
            foreach (var span in new[] { (0, 3), (7, 1), (9, 2) })
                require(documentQueue.Take(sample.Text, 4, 12, 1, 2000, out var actual) && actual == span,
                    "整篇校对覆盖了已改、待确认、撤回或新手改内容");
            require(documentQueue.Empty, "整篇校对重复入队");
        }

        var previous = draftCloudPreferences;
        var originalAutoDecoder = independentAutoDecoder;
        var originalSentenceDecoder = independentSentenceDecoder;
        var originalManualDecoder = draftDecoder;
        int calls = 0;
        var masks = new List<string>();
        using var client = new HttpClient(new DraftCloudTestTransport((message, payload) =>
        {
            var messages = payload.GetProperty("messages");
            using var body = JsonDocument.Parse(messages[messages.GetArrayLength() - 1].GetProperty("content").GetString());
            masks.Add(body.RootElement.GetProperty("text").GetString());
            calls++;
            return calls == 1 ? """{"choices":[{"message":{"content":"{\"replacement\":\"假乙丙\"}"}}]}""" :
                """{"choices":[{"message":{"content":"{\"replacement\":\"甲乙丙。\"}"}}]}""";
        }));
        var decoder = new TrialCloudDecoder(new Uri(options.Model.Endpoint), "fixture", "", client);
        try
        {
            draftCloudPreferences = previous with { AutoReview = null, SentenceReview = options };
            draftDecoder = null;
            independentSentenceDecoder = decoder.DecodeAsync;
            DraftEditor.DocumentText = "原稿";
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            InsertCommit("甲乙丙", "jxyibk", preedit: "jia yi bing");
            PumpAutoReview(draft.SentenceQueue.LastInput + 6000);
            require(calls == 0, "未断句就请求自动改句");
            InsertCommit("。");
            await Pump();
            require(calls == 1 && masks[0] == "□□□。" && draft.Text == "原稿假乙丙。", "短句标点未立即触发遮盖重选或错误改动旧文");
            require(draft.Reviews.Any(item => item is { Automatic: true, SentenceMode: true, LocalReview: false, BeforeEdit: "甲" }
                && AppliedHighlight(item) == DraftReviewHighlight.AutoSentence),
                "自动改句应用后丢失云端来源");
            require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "原稿甲乙丙。", "自动改句无法撤回");
            InsertCommit("？！");
            await Pump();
            require(calls == 1, "连续标点重新发送了撤回的句子");
            InsertCommit("甲", "jx", TrialDraftSession.Selection.Pointer, "jia");
            InsertCommit("乙丙。", "yibk", preedit: "yi bing");
            await Pump();
            require(calls == 2 && masks[1] == "甲□□。" && draft.Text.EndsWith("甲乙丙。", StringComparison.Ordinal),
                "手选字未保护或自动改句返回原文后强制二次重选");
            InsertCommit("甲乙丙。", "jxyibk", TrialDraftSession.Selection.Shape, "jia yi bing");
            await Pump();
            require(calls == 2, "形码保护时仍重复发送整句");
            InsertCommit("甲乙丙。", "jxyibk", preedit: "jia yi bing");
            PrioritizeManualReview(draft.Text.Length - 4, 3);
            await Pump();
            require(calls == 2, "手动改句后自动改句重复请求");
            var batch = new AutoReviewOptions(true, 4, 12, 3, 3, 2, Model: options.Model);
            draftCloudPreferences = previous with { AutoReview = batch, SentenceReview = options };
            draft.AutoQueue.Clear();
            // This is the state left by undoing a multi-character automatic correction.
            draft.Reviews.Add(new TrialDraftSession.Review { Start = 2, Length = 2, Automatic = true });
            PrioritizeManualReview(2, 1);
            require(draft.AutoQueue.Empty, "手动重选一字后将同一已撤回词的另一字重复入队");

            var sent = new List<TrialCloudRequest>();
            independentSentenceDecoder = (request, _) =>
            {
                require(request.SentenceMode, "分批校对挪用了逐句接口");
                sent.Add(request);
                return Task.FromResult<string>(null);
            };
            independentAutoDecoder = (request, _) =>
            {
                require(!request.SentenceMode, "自动改句挪用了分批接口");
                sent.Add(request);
                return Task.FromResult<string>(null);
            };
            Reset();
            DraftEditor.DocumentText = "甲乙丙。\n```\n私有代码\n```\n丁戊己。";
            Flush();
            require(sent.Count == 0, "仅打开文档就自动发送了旧稿");
            QueueCurrentDocumentReview();
            QueueCurrentDocumentReview();
            Flush();
            Flush();
            Flush();
            require(sent.Count == 2 && sent.All(r => !r.SentenceMode && r.Pinyin.Length == 3) &&
                sent[0].Text.Trim() == "甲乙丙。" && sent[0].After == "" &&
                sent[1].Text.Trim() == "丁戊己。" && sent[1].Before.Trim() == "" &&
                draft.AutoQueue.Empty && draft.SentenceQueue.Empty,
                "整篇校对重复发送、将旧稿送入逐句队列或把代码带进了上下文");
            Reset();
            string picture = DraftImageText.Markdown("C:/images/" + new string('b', 200) + ".png");
            DraftEditor.DocumentText = "甲乙丙。\n" + picture + "\n丁戊己。";
            QueueCurrentDocumentReview();
            Flush();
            Flush();
            Flush();
            require(sent.Count == 2 && sent[0].Text.Trim() == "甲乙丙。" && sent[1].Text.Trim() == "丁戊己。" &&
                sent.All(request => (request.Before + request.After).Trim() == ""), "整篇自动校对没有隔离图片地址");
            Reset();
            InsertCommit("甲乙丙。", "jxyibk", preedit: "jia yi bing");
            Flush();
            Flush();
            require(sent.Count == 1 && sent[0].SentenceMode, "逐句和批次同时就绪时未优先逐句，或同模型无新上下文重复请求");
            InsertCommit("第四行", "disihh", preedit: "di si hang");
            PumpAutoReview(draft.AutoQueue.LastInput);
            require(sent.Count == 2 && sent[1] is { SentenceMode: false, Text: "甲乙丙。", After: "第四" },
                "逐句未改的内容有了后文仍不能分批复核");

            Reset();
            var local = new AutoModelOptions(false, "local-fixture", null, "http://127.0.0.1:18575/v1/chat/completions");
            draftCloudPreferences = draftCloudPreferences with { AutoReview = batch with { Model = local } };
            independentAutoDecoder = (request, _) =>
            {
                sent.Add(request);
                return Task.FromResult("假乙丙。");
            };
            InsertCommit("甲乙丙。", "jxyibk", preedit: "jia yi bing");
            Flush();
            Flush();
            require(sent.Count == 2 && sent[0].SentenceMode && !sent[1].SentenceMode &&
                draft.Text == "假乙丙。" && draft.Reviews.Any(item =>
                    item is { Automatic: true, SentenceMode: false, LocalReview: true, BeforeEdit: "甲" }
                    && AppliedHighlight(item) == DraftReviewHighlight.AutoBatch),
                "逐句未改时异源分批未独立生效，或应用后丢失本地来源");

            Reset();
            var delayed = new TaskCompletionSource<string>();
            CancellationToken oldBatch = default;
            independentAutoDecoder = (request, cancel) =>
            {
                sent.Add(request);
                oldBatch = cancel;
                return delayed.Task;
            };
            independentSentenceDecoder = (request, _) =>
            {
                sent.Add(request);
                return Task.FromResult("假乙丙。");
            };
            InsertCommit("甲乙丙", "jxyibk", preedit: "jia yi bing");
            Flush();
            InsertCommit("。");
            Flush();
            require(oldBatch.IsCancellationRequested && sent.Count == 2 && !sent[0].SentenceMode &&
                sent[1].SentenceMode && draft.Text == "假乙丙。", "标点未抢占同一句的旧批次");
            require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "甲乙丙。", "双开时无法撤回逐句修改");
            delayed.SetResult("假乙丙");
            ApplyDraftReplies();
            require(draft.Text == "甲乙丙。", "旧批次回包覆盖了已撤回的逐句修改");
            independentAutoDecoder = (request, _) =>
            {
                sent.Add(request);
                return Task.FromResult<string>(null);
            };
            Flush();
            require(sent.Count == 3 && sent[2] is { SentenceMode: false, Text: "乙丙。" },
                "撤回位置被分批重改，或未改的其余内容被丢弃");

            Reset();
            InsertCommit("甲乙丙。", "jxyibk", preedit: "jia yi bing");
            PrioritizeManualReview(0, 3);
            Flush();
            Flush();
            require(sent.Count == 0, "手动改句未同时排除逐句与分批目标");

            Reset();
            var earlier = new TaskCompletionSource<string>();
            independentAutoDecoder = (request, cancel) =>
            {
                sent.Add(request);
                oldBatch = cancel;
                return earlier.Task;
            };
            independentSentenceDecoder = (request, _) =>
            {
                sent.Add(request);
                return Task.FromResult<string>(null);
            };
            InsertCommit("甲乙丙。", "jxyibk", preedit: "jia yi bing");
            Flush();
            Flush();
            InsertCommit("甲乙丙。", "jxyibk", preedit: "jia yi bing");
            Flush();
            CancelDraftReviewRequests(automatic: true, sentenceMode: true);
            require(sent.Count == 3 && sent[0].SentenceMode && !sent[1].SentenceMode && sent[2].SentenceMode &&
                !oldBatch.IsCancellationRequested && !draft.AutoQueue.Empty, "旧批次阻塞了下一句，或停用逐句时误取消了独立批次");
            earlier.SetResult("假乙丙。");
            await waitUntil(() => !draft.Reviews.Any(item => item.Request != null));
            ApplyDraftReplies();
            require(draft.Text == "假乙丙。甲乙丙。", "独立旧批次没有应用到原来的位置");

            void Reset()
            {
                DraftEditor.DocumentText = "";
                draft.SentenceQueue.Clear();
                draft.AutoQueue.Clear();
                sent.Clear();
            }

            void Flush()
            {
                PumpAutoReview(Math.Max(draft.AutoQueue.LastInput, draft.SentenceQueue.LastInput) + 3100);
                ApplyDraftReplies();
            }
        }
        finally
        {
            draftCloudPreferences = previous;
            independentAutoDecoder = originalAutoDecoder;
            independentSentenceDecoder = originalSentenceDecoder;
            draftDecoder = originalManualDecoder;
            draft.SentenceQueue.Clear();
            draft.AutoQueue.Clear();
            DraftEditor.DocumentText = "";
        }

        async Task Pump()
        {
            PumpAutoReview(draft.SentenceQueue.LastInput);
            await waitUntil(() => !draft.Reviews.Any(item => item.Request != null));
            ApplyDraftReplies();
        }
    }
}
