using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private async Task VerifyDraftReviewActions(Func<Func<bool>, Task> waitUntil)
    {
        var saved = draftDecoder;
        bool enabled = Enabled;
        try
        {
            DraftEditor.DocumentText = "挑转到文件和。";
            DraftEditor.SetSourceSelection(draft.Text.Length, 0);
            draftDecoder = (_, _) => Task.FromResult("跳转到文件后。");
            Require(TryDraftShortcut(Keys.F8), "无法发起混合同音改句");
            await waitUntil(() => NextDraftProposal() != null);
            var mixed = NextDraftProposal();
            Require(draft.Text == "跳转到文件和。" && mixed.Highlights.SequenceEqual(new[] { (0, 1) }) &&
                mixed.ProposalChanges.Count == 1 && mixed.ProposalChanges[0] == new TrialDraftSession.ProposalChange(5, 1, "后"),
                "等长改句没有把同音修改和异音建议分开 · " + draft.Text);
            Require(TryDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "跳转到文件后。" &&
                mixed.Highlights.SequenceEqual(new[] { (0, 1), (5, 1) }) && NextDraftProposal() == null,
                "F9 没有保留已应用的同音修正");
            UndoDraftReview(mixed);
            Require(draft.Text == "挑转到文件和。", "混合改句未一次撤回");

            DraftEditor.DocumentText = "甲乙丙丁戊。原文。";
            var first = Suggest(0, "甲乙丙丁戊", "前甲乙丁己");
            var second = Suggest(6, "原文", "正文");
            var separate = new TrialDraftSession.Review { Start = 1, Length = 1, Highlights = { (0, 1) } };
            draft.Reviews.Add(separate);
            DraftEditor.SetSourceSelection(1, 0);
            await waitUntil(() => Visible(first, "＋前") != null && Visible(first, "删除") != null && Visible(first, "己") != null);
            Enabled = true;
            Visible(first, "＋前").PerformClick();
            Require(draft.Text == "前甲乙丙丁戊。原文。" && first.ProposalChanges.Count == 2 &&
                first.ProposalChanges[0].Offset == 3 && second.Start == 7 && DraftEditor.SourceSelectionStart == 2 &&
                separate.Start == 2 && !separate.Stale, "左键应用了整句或未平移光标和其他标记");
            await waitUntil(() => Visible(first, "删除")?.Change?.Offset == 3);
            RightClick(Visible(first, "删除"));
            Require(draft.Text == "前甲乙丙丁戊。原文。" && first.ProposalChanges.Count == 1 &&
                first.ProposalChanges[0].Replacement == "己" && CanApplyDraftProposal(second),
                $"右键取消影响了正文或其他建议 · {draft.Text} · {first.Proposal} · {first.ProposalChanges.Count}");
            Require(TryDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "前甲乙丙丁己。原文。" &&
                NextDraftProposal() == second, "F9 恢复了已取消的改动或处理了其他句子");
            await waitUntil(() => Visible(second, "正") != null);
            RightClick(Visible(second, "正"));
            Require(NextDraftProposal() == null && !draft.Reviews.Contains(second) && !draftStatus.Text.Contains("条建议"),
                "右键取消最后一处后仍有建议");

            DraftEditor.DocumentText = "上文。原文。下文。";
            var removed = Suggest(3, "原文", "正文");
            var neighbour = Suggest(6, "下文", "后文");
            DraftEditor.ReplaceSourceRange(5, 1, "");
            Require(CanApplyDraftProposal(removed) && neighbour.Start == 5, "只删句末标点误丢正文建议");
            DraftEditor.ReplaceSourceRange(3, 2, "");
            Require(removed.Stale && removed.Proposal == null && removed.ProposalSource == null &&
                !draft.Reviews.Contains(removed) && neighbour.Start == 3 && NextDraftProposal() == neighbour &&
                draftStatus.Text == "1 条建议", "删句后旧建议仍在或后句建议受影响");
            DraftEditor.ReplaceSourceRange(3, 2, "");
            Require(NextDraftProposal() == null && !draftStatus.Text.Contains("条建议"), "删句后底栏仍有建议");
            var queued = new TrialDraftSession.Review { Start = 0, Length = 2 };
            draft.Reviews.Add(queued);
            draftReplies.Add(new DraftReply(queued, "上文", "前文"));
            DraftEditor.ReplaceSourceRange(0, 2, "");
            DraftEditor.ReplaceSourceRange(0, 0, "上文");
            Require(!draft.Reviews.Contains(queued) && !draftReplies.Any(r => r.Review == queued) &&
                NextDraftProposal() == null, "删句后重新输入同样文字恢复了已排队的回复");

            DraftEditor.DocumentText = "甲乙丙丁戊。";
            var edited = Suggest(0, "甲乙丙丁戊", "一乙二丁三");
            DraftEditor.ReplaceSourceRange(2, 1, "手");
            Require(edited.Proposal == "一乙手丁三" && edited.ProposalChanges.Count == 2 &&
                NextDraftProposal() == edited, "手改中间一处误删了同句其他气泡");
            DraftEditor.ReplaceSourceRange(1, 0, "补🙂");
            DraftEditor.ReplaceSourceRange(6, 1, "");
            await waitUntil(() => Visible(edited, "一") != null && Visible(edited, "三")?.Change?.Offset == 6);
            Require(draft.Text == "甲补🙂乙手戊。" && Visible(edited, "二") == null &&
                edited.Proposal == "一补🙂乙手三", "手动增删后没有更新剩余气泡");
            Visible(edited, "三").PerformClick();
            Require(draft.Text == "甲补🙂乙手三。" && edited.ProposalChanges.Count == 1,
                "左键未命中平移后的气泡");
            DraftEditor.ReplaceSourceRange(4, 1, "新");
            Require(TryDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "一补🙂新手三。",
                "F9 覆盖了手动修改或重新应用已失效气泡");
            UndoDraftReview(edited);
            Require(draft.Text == "甲补🙂新手戊。", "撤回改句时一并撤回了手动修改");

            DraftEditor.DocumentText = "甲甲乙。";
            var repeated = Suggest(0, "甲甲乙", "一甲二");
            DraftEditor.SetSourceSelection(0, 0);
            SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)Keys.Delete, (IntPtr)0x01530001);
            Require(draft.Text == "甲乙。" && repeated.Proposal == "甲二" && repeated.ProposalChanges.Count == 1 &&
                repeated.ProposalChanges[0].Offset == 1, "重复字误判了实际删除位置");
            DraftEditor.ReplaceSourceRange(1, 1, "手");
            Require(NextDraftProposal() == null && !draft.Reviews.Contains(repeated) &&
                !draftStatus.Text.Contains("条建议"), "手改最后一个气泡后仍有残留");

            DraftEditor.DocumentText = "甲甲乙。";
            var otherCopy = Suggest(0, "甲甲乙", "一甲二");
            DraftEditor.SetSourceSelection(2, 0);
            SendDraftSmokeMessage(DraftEditor.Handle, 0x0100, (IntPtr)Keys.Back, (IntPtr)0x000E0001);
            Require(draft.Text == "甲乙。" && otherCopy.Proposal == "一二" && otherCopy.ProposalChanges.Count == 2,
                "退格删除第二个重复字误删了第一个字的气泡");
            DraftEditor.ReplaceSourceRange(0, 1, "甲新");
            Require(otherCopy.Proposal == "甲新二" && otherCopy.ProposalChanges.Count == 1,
                "选区替换有相同前缀时未按实际选区取消气泡");

            DraftEditor.DocumentText = "甲乙丙丁戊。";
            var inserts = Suggest(0, "甲乙丙丁戊", "前甲乙中丙丁戊后");
            DraftEditor.ReplaceSourceRange(0, 0, "开");
            Require(inserts.Start == 1 && inserts.ProposalChanges.Count == 2, "在句首输入未取消同位置的插入建议");
            DraftEditor.ReplaceSourceRange(3, 0, "内");
            Require(inserts.ProposalChanges.Count == 1 && inserts.Proposal == "甲乙内丙丁戊后",
                "手动补字后仍重复建议插入");
            DraftEditor.ReplaceSourceRange(inserts.End, 0, "尾");
            Require(!draft.Reviews.Contains(inserts) && NextDraftProposal() == null, "在句末输入未取消同位置的插入建议");

            DraftEditor.DocumentText = "从甲乙丙丁戊到。";
            var clipped = Suggest(1, "甲乙丙丁戊", "一乙二丁三");
            clipped.PreviewHidden = true;
            DraftEditor.ReplaceSourceRange(0, 2, "先");
            DraftEditor.ReplaceSourceRange(4, 2, "终");
            Require(clipped.PreviewHidden && clipped.Start == 1 && clipped.Length == 3 &&
                clipped.Proposal == "乙二丁" && CanApplyDraftProposal(clipped),
                "跨选区删改时丢失了中间有效建议或重新弹出了隐藏气泡");
            Require(TryDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "先乙二丁终。",
                "跨选区编辑后 F9 恢复了被删除的文字");
        }
        finally
        {
            Enabled = enabled;
            draftDecoder = saved;
            DraftEditor.DocumentText = "";
        }

        TrialDraftSession.Review Suggest(int start, string source, string target)
        {
            var item = new TrialDraftSession.Review
            {
                Start = start, Length = source.Length, ProposalSource = source,
                Proposal = target, ProposalSequence = ++draftProposalSequence
            };
            draft.Reviews.Add(item);
            UpdateDraftCloudFooter();
            QueueDraftChrome();
            return item;
        }

        DraftReviewMarker Visible(TrialDraftSession.Review item, string text) =>
            draftReviewMarkers.SingleOrDefault(m => m.Visible && m.Item == item && m.Text == text);

        static void RightClick(DraftReviewMarker marker)
        {
            var at = (IntPtr)((marker.Height / 2 << 16) | marker.Width / 2);
            SendDraftSmokeMessage(marker.Handle, 0x0204, (IntPtr)2, at);
            SendDraftSmokeMessage(marker.Handle, 0x0205, IntPtr.Zero, at);
        }
    }
}
