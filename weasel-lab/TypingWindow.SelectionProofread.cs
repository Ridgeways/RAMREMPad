using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private bool StopDraftProofread(DraftTab tab)
    {
        if (tab?.Proofread is not { } plan) return false;
        tab.Proofread = null;
        foreach (var batch in plan.Batches)
        {
            var item = batch.Anchor;
            item.Stale = true;
            tab.Session.Reviews.Remove(item);
            item.Request?.Cancel();
        }
        tab.Replies.RemoveAll(reply => reply.Review.Stale);
        if (activeDraftTab == tab)
        {
            UpdateDraftCloudFooter();
            SetDraftReviewNotice("已停止校对，已完成的修改可撤回", tab);
            QueueDraftInlineBar();
            QueueDraftChrome();
        }
        return true;
    }

    private async Task ProofreadDraftSelectionAsync(DraftTab tab, int start, int length)
    {
        if (tab.Proofread != null)
        {
            SetDraftReviewNotice("正在校对，按 Esc 停止", tab);
            return;
        }
        var session = tab.Session;
        string snapshot = session.Text;
        var decode = draftDecoder;
        var plan = new DraftProofreadPlan(session, start, length, draftCloudPreferences.ContextBefore,
            draftCloudPreferences.ContextAfter, session.Reviews.Where(item => !item.Stale && item.Length > 0 &&
                (!item.Automatic || !ReviewIsWaiting(item))));
        if (plan.Batches.Count == 0)
        {
            SetDraftReviewNotice("选区内没有需要校对的中文", tab);
            return;
        }

        bool local = DraftUsesLocalReviewEndpoint;
        if (plan.NeedsConfirmation)
        {
            string scope = length == snapshot.Length ? "全文" : "选区";
            string destination = local ? "本机模型" : "云端模型";
            string message = $"{scope}共 {length:N0} 个字符，将分 {plan.Batches.Count:N0} 批向手动改句的{destination}发送 " +
                $"{plan.TargetLength:N0} 个字符及对应拼音。";
            if (plan.ContextLength > 0) message += $" 前后文合计最多 {plan.ContextLength:N0} 个字符，含重复部分。";
            message += "\n已手动改过的范围会跳过。核对通过的同音字会直接替换，按 Esc 可以停止后续校对。";
            if (ShowDraftMessage(message, $"校对{scope}", DraftMessageKind.Proofread) != DialogResult.Yes) return;
            // The modal loop can receive edits and settings changes from other windows.
            if (IsDisposed || Disposing || tab != activeDraftTab || decode != draftDecoder ||
                !ReferenceEquals(snapshot, session.Text) || tab.Proofread != null)
            {
                if (!IsDisposed && !Disposing) SetDraftReviewNotice("文档或设置已变化，请重新发起校对", tab);
                return;
            }
        }

        PrioritizeManualReview(start, length);
        tab.Proofread = plan;
        tab.CloudNotices.RemoveAll(item => item.NoChange);
        draftInlineBar.Hide();
        // Register anchors up front. The normal edit path rebases unaffected
        // batches and discards the ones the writer touches, including unsent ones.
        session.Reviews.AddRange(plan.Batches.Select(batch => batch.Anchor));
        bool unchanged = true;
        int completed = 0;
        try
        {
            foreach (var batch in plan.Batches)
            {
                if (!Running()) return;
                plan.Position++;
                var item = batch.Anchor;
                if (item.Stale || !session.Reviews.Contains(item)) continue;
                int code = DraftCodeBlock.FirstEndingAfter(session.CodeBlocks, item.Start);
                if ((code < session.CodeBlocks.Count && session.CodeBlocks[code].Start < item.End) ||
                    DraftImageText.Intersects(session.Text, item.Start, item.End)) continue;
                string text = snapshot.Substring(batch.Start, batch.Length);
                if (item.End > session.Text.Length || !session.Text.AsSpan(item.Start, item.Length).SequenceEqual(text)) continue;
                var codes = session.CodesFor(item.Start, item.Length);
                int[] locked = ProtectedAutoOffsets(codes, item.Start, true, session.Text);
                var readings = tab.Owner.DraftReviewReadings(codes, item.Start, text);
                if (!readings.Any(entry => Array.BinarySearch(locked, entry.Offset) < 0)) continue;
                var (before, stable) = AutoBefore(snapshot, batch.Start, batch.Before, batch.Length);
                var request = new TrialCloudRequest(text, readings.Select(entry => entry.Pinyin).ToArray(), before,
                    TrialDraftSession.Around(snapshot, batch.Start, batch.Length, batch.After, false))
                {
                    Kind = TrialReviewKind.ManualProofread,
                    EnglishSpans = session.EnglishSpans(item.Start, item.Length),
                    CodeOffsets = readings.Select(entry => entry.Offset).ToArray(),
                    ProtectedOffsets = locked, StableBeforeLength = stable, BeforeStart = batch.Start - before.Length
                };
                item.LocalReview = local;
                using var ticket = new CancellationTokenSource();
                item.Request = ticket;
                if (tab.Active)
                {
                    tab.Owner.UpdateDraftCloudFooter();
                    tab.Owner.QueueDraftChrome();
                }
                string result;
                try { result = await decode(request, ticket.Token); }
                catch (OperationCanceledException) when (ticket.IsCancellationRequested) { continue; }
                finally { item.Request = null; }
                if (!Running()) return;
                if (item.Stale || ticket.IsCancellationRequested || !session.Reviews.Contains(item)) continue;
                completed++;
                if (result == null || result == text) continue;
                if (result.Length != text.Length) throw new InvalidOperationException("校对结果与原文长度不符。");
                var allowed = readings.Where(entry => Array.BinarySearch(locked, entry.Offset) < 0)
                    .ToDictionary(entry => entry.Offset, entry => entry.Pinyin);
                tab.Replies.Add(new DraftReply(item, text, result, allowed, WaitForCommit: true));
                unchanged = false;
                if (tab.Active) tab.Owner.ApplyDraftReplies();
            }
            if (!Running()) return;
            if (completed == 0) tab.Owner.SetDraftReviewNotice("选区已变化或没有可改的汉字", tab);
            else if (unchanged) tab.Owner.ShowDraftReviewMiss(tab, selection: true, repair: false);
            else tab.Owner.SetDraftReviewNotice("选区校对完成", tab);
        }
        catch (Exception error)
        {
            if (Running())
            {
                string detail = error is ArgumentException or InvalidOperationException ? error.Message : "请检查模型连接。";
                tab.Owner.SetDraftCloudStatus($"已完成 {completed}/{plan.Batches.Count} 批，后续校对已停止。{detail}", "校对中断", tab);
            }
        }
        finally
        {
            if (tab.Proofread == plan)
            {
                tab.Proofread = null;
                var waiting = tab.Replies.Select(reply => reply.Review).ToHashSet();
                session.Reviews.RemoveAll(item => item.SelectionProofread && !waiting.Contains(item));
                if (tab.Active)
                {
                    tab.Owner.UpdateDraftCloudFooter();
                    tab.Owner.QueueDraftChrome();
                    tab.Owner.QueueDraftInlineBar();
                }
            }
        }

        bool Running() => tab.Open && tab.Proofread == plan && (tab.Owner != this || decode == draftDecoder);
    }
}
