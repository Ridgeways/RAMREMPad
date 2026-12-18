using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private async Task VerifySelectionProofread(Action<bool, string> require, Func<Func<bool>, Task> wait)
    {
        var original = draftDecoder;
        var preferences = draftCloudPreferences;
        var sent = new List<TrialCloudRequest>();
        var tab = activeDraftTab;
        var doc = tab.Document;
        const Keys expand = Keys.Control | Keys.A;
        try
        {
            draftCloudPreferences = preferences with { ContextBefore = 40, ContextAfter = 40 };
            draftDecoder = (request, _) =>
            {
                sent.Add(request);
                return Task.FromResult(request.Text.Replace("明添", "明天"));
            };
            // No commit records: this is what the editor sees after a paste.
            const string clause = "明添见。";
            doc.DocumentText = "前文。" + clause + "后文。";
            doc.SetSourceSelection(3, clause.Length);
            require(TryDraftShortcut(Keys.F8) && sent.Count == 1 && sent[0].Kind == TrialReviewKind.ManualProofread &&
                !sent[0].Automatic && sent[0].Text == clause && sent[0].Before == "前文。" && sent[0].After == "后文。" &&
                sent[0].Pinyin.Length == 3 && sent[0].ReadTermHints == null && doc.DocumentText == "前文。明天见。后文。" &&
                doc.SourceSelectionStart == 3 && doc.SourceSelectionLength == clause.Length,
                "粘贴整句没有按原文校对、反查拼音或保留选区");
            require(TryDraftShortcut(DefaultCloudUndoShortcut) && doc.DocumentText == "前文。" + clause + "后文。",
                "粘贴校对无法撤回");

            doc.DocumentText = "";
            doc.DocumentText = "明添\n\n中段\n\n明添";
            doc.SetSourceSelection(4, 0);
            require(TryDraftShortcut(expand) && TryDraftShortcut(Keys.F8) && sent.Count == 2 &&
                sent[^1].Kind == TrialReviewKind.ManualProofread && sent[^1].Text == "中段",
                "Ctrl+A 选短段后误走了排除原词的重选");
            var prior = new TrialDraftSession.Review { Start = 4, Length = 2, BeforeEdit = "中断", Highlights = [(1, 1)] };
            draft.Reviews.Add(prior);
            require(TryDraftShortcut(expand) && doc.SourceSelectionLength == doc.TextLength && TryDraftShortcut(Keys.F8) &&
                sent.Count == 4 && sent.Skip(2).All(request => request.Kind == TrialReviewKind.ManualProofread &&
                    !(request.Before + request.Text + request.After).Contains("中段")) &&
                doc.DocumentText == "明天\n\n中段\n\n明天" && draft.Reviews.Contains(prior) && prior.BeforeEdit == "中断",
                "全文校对泄漏手改范围、重复处理或损坏撤回记录");

            doc.DocumentText = "";
            doc.DocumentText = "第一句。第二句。";
            var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken cancellation = default;
            draftDecoder = (request, token) => { sent.Add(request); cancellation = token; return pending.Task; };
            doc.SetSourceSelection(0, 4);
            require(TryDraftShortcut(Keys.F8) && TryDraftShortcut(Keys.F8) && sent.Count == 5 &&
                !cancellation.IsCancellationRequested && tab.Proofread != null, "整句校对重复发出");
            doc.ReplaceSourceRange(0, 1, "新");
            pending.SetResult("地一句。");
            await wait(() => tab.Proofread == null);
            require(cancellation.IsCancellationRequested && draft.Text == "新一句。第二句。" &&
                !draft.Reviews.Any(item => item.SelectionProofread), "手改后过期校对仍能回填");

            doc.DocumentText = "";
            doc.DocumentText = string.Join('\n', Enumerable.Repeat("明添见。", 300));
            doc.SetSourceSelection(0, doc.TextLength);
            int count = sent.Count;
            Confirm(DialogResult.Cancel);
            require(sent.Count == count && tab.Proofread == null && !draft.Reviews.Any(item => item.SelectionProofread),
                "取消长请求后仍有数据发出");
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Confirm(DialogResult.Yes);
            require(sent.Count == count + 1 && sent[^1].Text.Length <= 600 && tab.Proofread?.Batches.Count == 3 &&
                TryDraftShortcut(Keys.Escape) && cancellation.IsCancellationRequested, "长文没有分批或不能停止");
            pending.SetResult(sent[^1].Text.Replace("明添", "明天"));
            await Task.Yield();
            require(sent.Count == count + 1 && tab.Proofread == null && draft.Text.StartsWith("明添") &&
                !draft.Reviews.Any(item => item.SelectionProofread), "停止校对后仍发送后续批次或写入迟到回复");

            using var source = new TrialDraftSession();
            source.Update("甲。行内`代码`。乙。\n\n~~~\n示例\n~~~\n\n丙。$公式$丁。[标签](https://example.invalid/地址)戊。");
            var plan = new DraftProofreadPlan(source, 0, source.Text.Length, 600, 600, []);
            string all = string.Concat(plan.Batches.Select(b =>
                source.Text.Substring(b.Start - b.Before, b.Before + b.Length + b.After)));
            require(all.Contains("标签") && all.Contains("戊") && !all.Contains("代码") && !all.Contains("示例") &&
                !all.Contains("公式") && !all.Contains("地址"), "校对请求或前后文包含受保护的 Markdown");
            source.Update("开头" + new string('字', 18) + "结尾");
            require(DraftProofreadPlan.IsProofread(source, 2, 18, false) &&
                !DraftProofreadPlan.IsProofread(source, 2, 3, false), "无标点长选区和短词未区分");

            void Confirm(DialogResult answer)
            {
                bool seen = false;
                using var timer = new System.Windows.Forms.Timer { Interval = 20 };
                timer.Tick += (_, _) =>
                {
                    var dialog = Application.OpenForms.OfType<DraftMessageForm>().LastOrDefault(form => form.Owner == this);
                    if (dialog == null) return;
                    timer.Stop();
                    seen = dialog.CancelButton.DialogResult == DialogResult.Cancel && dialog.AcceptButton == dialog.CancelButton &&
                        dialog.Body.Text.Contains("3 批") && sent.Count == count;
                    dialog.DialogResult = answer;
                };
                timer.Start();
                require(TryDraftShortcut(Keys.F8) && seen, "长文未在发出前确认批次数或默认允许了发送");
            }
        }
        finally
        {
            StopDraftProofread(tab);
            draftCloudPreferences = preferences;
            draftDecoder = original;
            doc.DocumentText = "";
        }
    }
}
