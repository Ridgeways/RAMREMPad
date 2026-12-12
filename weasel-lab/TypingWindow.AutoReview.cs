using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public sealed partial class TypingWindow
{
    private void TrackAutoCommit(int start, string text, string keys, TrialDraftSession.Selection choice)
    {
        int end = start + text.Length;
        if (end > draft.Text.Length || !draft.Text.AsSpan(start, text.Length).SequenceEqual(text)) return;
        // Standalone punctuation connects successive Rime commits. A paste or an
        // opened document is never a batch source, even when the editor gains focus.
        if (string.IsNullOrEmpty(keys) && (draft.AutoQueue.Empty ||
            !text.All(ch => char.IsPunctuation(ch) || char.IsWhiteSpace(ch)))) return;
        if (draft.CodeBlocks.Any(block => block.Start < end && block.End > start)) return;
        if (DraftAutoOptions.ProtectSelections)
        {
            if (choice != TrialDraftSession.Selection.None) return;
            // A segmented selection was made before the final space/period.
            // Rime may no longer carry its original numbered selection flag.
            if (selectedPreeditPrefix.Length > 0 && text.StartsWith(selectedPreeditPrefix, StringComparison.Ordinal))
                start += selectedPreeditPrefix.Length;
        }
        draft.AutoQueue.Add(start, end, Environment.TickCount64);
    }

    private void PrioritizeManualReview(int start, int length)
    {
        int end = start + length;
        var queue = draft.AutoQueue;
        foreach (var item in draft.Reviews.Where(item => item.Automatic && item.BeforeEdit == null &&
            item.Start < end && item.End > start).ToArray())
        {
            draft.Reviews.Remove(item);
            draftReplies.RemoveAll(reply => reply.Review == item);
            item.Request?.Cancel();
            // Preserve unrelated clauses if F8 interrupted a larger batch.
            if (!item.Stale) queue.Add(item.Start, item.End, Environment.TickCount64);
        }
        queue.Edit(start, length, length);
    }

    private void PumpAutoReview(long now)
    {
        var queue = draft.AutoQueue;
        var options = DraftAutoOptions;
        if (now < queue.NextCheck || !options.Enabled || AutoDecoder == null || Disposing || IsDisposed) return;
        if (draftReplies.Count > 0 || draft.Reviews.Any(item => item.Request != null))
        {
            queue.NextCheck = now + 150;
            return;
        }
        if (!queue.Take(draft.Text, options.Minimum, options.Maximum, options.PauseSeconds, now, out var batch)) return;
        int start = batch.Start;
        string text = draft.Text.Substring(start, batch.Length);
        int length = TrialDraftSession.CloudReviewBodyLength(text);
        if (length == 0 || draft.CodeBlocks.Any(block => block.Start < start + length && block.End > start)) return;
        var codes = draft.CodesFor(start, length);
        var locked = options.ProtectSelections
            ? codes.Where(code => code.Locked).Select(code => code.Start - start).ToArray()
            : Array.Empty<int>();
        var readings = DraftReviewReadings(codes, start, text[..length]);
        if (!readings.Any(entry => !locked.Contains(entry.Offset))) return;
        var (before, stable) = AutoBefore(draft.Text, start, options.Before, options.Maximum);
        var request = new TrialCloudRequest(text, readings.Select(entry => entry.Pinyin).ToArray(), before,
            TrialDraftSession.Around(draft.Text, start, batch.Length, options.After, false))
        {
            Automatic = true, ProtectedOffsets = locked, StableBeforeLength = stable,
            CodeOffsets = readings.Select(entry => entry.Offset).ToArray()
        };
        _ = SendAutoReviewAsync(activeDraftTab, start, text[..length], request);
    }

    // Keep an identical earlier message across adjacent batches, followed by a
    // growing tail. Advance the anchor in steps without exceeding the user's cap.
    private static (string Text, int Stable) AutoBefore(string source, int start, int limit, int batchSize)
    {
        if (limit < 800) return (TrialDraftSession.Around(source, start, 0, limit, true), 0);
        int step = Math.Min(limit / 5, batchSize * 2);
        int anchor = start <= limit ? 0 : ((start - limit + step - 1) / step) * step;
        int split = anchor + limit - step;
        if (char.IsLowSurrogate(source[anchor])) anchor++;
        if (split > start) return (source[anchor..start], 0);
        if (split < source.Length && char.IsLowSurrogate(source[split])) split--;
        return (source[anchor..start], split - anchor);
    }

    private async Task SendAutoReviewAsync(DraftTab tab, int start, string body, TrialCloudRequest request)
    {
        using var ticket = new CancellationTokenSource();
        var item = new TrialDraftSession.Review { Automatic = true, Start = start, Length = body.Length, Request = ticket };
        tab.Session.Reviews.Add(item);
        UpdateDraftCloudFooter();
        bool queued = false;
        try
        {
            string result = await AutoDecoder(request, ticket.Token);
            if (ticket.IsCancellationRequested || Disposing || IsDisposed || item.Stale || result == null) return;
            if (result.Length != request.Text.Length ||
                !result.AsSpan(body.Length).SequenceEqual(request.Text.AsSpan(body.Length))) return;
            if (result[..body.Length] == body) return;
            var readings = request.CodeOffsets.Zip(request.Pinyin).ToDictionary(pair => pair.First, pair => pair.Second);
            tab.Replies.Add(new DraftReply(item, body, result[..body.Length], readings));
            queued = true;
        }
        catch (OperationCanceledException) when (ticket.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!ticket.IsCancellationRequested && !Disposing && !IsDisposed)
                SetDraftCloudStatus(error is InvalidOperationException ? error.Message : "自动校对请求失败，本批已跳过。",
                    "校对失败", tab);
        }
        finally
        {
            item.Request = null;
            if (!queued) tab.Session.Reviews.Remove(item);
            if (!Disposing && !IsDisposed && tab == activeDraftTab) UpdateDraftCloudFooter();
        }
    }

    private void ApplyAutoReply(DraftReply reply)
    {
        var batch = reply.Review;
        draft.Reviews.Remove(batch);
        UpdateDraftCloudFooter();
        if (batch.Stale || !DraftAutoOptions.Enabled || batch.Start < 0 || batch.End > draft.Text.Length ||
            draft.Text.Substring(batch.Start, batch.Length) != reply.Original ||
            draft.CodeBlocks.Any(block => block.Start < batch.End && block.End > batch.Start))
            return;

        // Apply only the changed words. Editing another sentence in the same
        // batch later must not destroy the correction's undo record.
        int applied = 0;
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
            if (DraftAutoOptions.ProtectSelections && codes.Any(code => code.Locked)) continue;
            var item = new TrialDraftSession.Review { Start = start, Length = length, Automatic = true };
            var readings = reply.Readings.Where(pair => pair.Key >= first && pair.Key < i)
                .ToDictionary(pair => pair.Key - first, pair => pair.Value);
            var word = new DraftReply(item, reply.Original[first..i], reply.Replacement[first..i], readings);
            if (!TryDraftReplacement(word, out var nextCodes, out var highlights)) continue;
            item.BeforeEdit = word.Original;
            item.BeforeEditCodes = codes.Select(code => code with { Start = code.Start - start }).ToArray();
            draft.Reviews.Add(item);
            ApplyDraftText(item, word.Replacement, nextCodes);
            item.Highlights = highlights;
            applied++;
        }
        if (applied > 0)
            SetDraftCloudStatus($"自动校对改了 {applied} 处 · {ShortcutLabel(draftCloudUndoShortcut)} 撤回", "自动已改", activeDraftTab);
        else UpdateDraftCloudFooter();
    }
}
