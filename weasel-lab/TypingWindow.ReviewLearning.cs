using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using DraftSelection = TrialDraftSession.Selection;

public sealed partial class TypingWindow
{
    // Use evidence from the exact input the user reviewed. Pasted text, inferred
    // readings, spelling repairs and unmatched positions must not create entries.
    private void LearnDraftReplacement(TrialDraftSession.Review item, string original, string replacement,
        TrialDraftSession.Code[] codes, bool complete)
    {
        if (item.Automatic || item.Stale || codes is not { Length: > 0 } || original == replacement) return;
        var old = original.EnumerateRunes().ToArray();
        var next = replacement.EnumerateRunes().ToArray();
        if (old.Length != next.Length) return;

        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 75 / 1000;
        var keys = new List<string>();
        var before = new List<string>();
        var after = new List<string>();
        string scheme = null;
        int offset = 0, index = 0;
        for (int i = 0; i < old.Length; i++)
        {
            while (index < codes.Length && codes[index].Start < offset) index++;
            var code = index < codes.Length && codes[index].Start == offset ? codes[index] : null;
            offset += old[i].Utf16SequenceLength;
            bool usable = code != null && !code.RawLetters && code.Length == old[i].Utf16SequenceLength &&
                HanText.IsHan(old[i].Value) && HanText.IsHan(next[i].Value) &&
                !string.IsNullOrEmpty(code.Keys) && code.Keys.All(c => char.IsAsciiLetterLower(c) ||
                    c == ';' && RimeLab.UsesSemicolonFinal(code.Scheme));
            if (!usable || code.Scheme != scheme)
            {
                FlushRun();
                if (!usable) continue;
                scheme = code.Scheme;
            }
            keys.Add(code.Keys);
            before.Add(old[i].ToString());
            after.Add(next[i].ToString());
        }
        FlushRun();

        void FlushRun()
        {
            if (keys.Count == 0) return;
            if (!before.SequenceEqual(after))
                lab.LearnReviewRun(item, scheme, keys.ToArray(), before.ToArray(), after.ToArray(), deadline,
                    selectedWord: complete && item.RequestedSelectionLength == original.Length &&
                        keys.Count == old.Length && !item.UndoRebased);
            keys.Clear();
            before.Clear();
            after.Clear();
        }
    }

    // Also protect subsequent occurrences in automatic reviews. A matching
    // spelling alone is not enough: the committed text must be the learned word.
    private int[] ProtectedAutoOffsets(TrialDraftSession.Code[] codes, int start, bool protectSelections, string source = null)
    {
        var locked = new HashSet<int>();
        for (int i = 0; i < codes.Length; i++)
        {
            var first = codes[i];
            if (protectSelections && (first.Locked || first.AutoProtected)) locked.Add(first.Start - start);
            if (!lab.HasReviewPreferredWords || first.RawLetters) continue;
            string keys = first.Keys;
            for (int j = i + 1; j < codes.Length && j < i + 4; j++)
            {
                var next = codes[j];
                if (next.RawLetters || next.Start != codes[j - 1].End || first.Scheme != next.Scheme) break;
                keys += first.Scheme == RimeLab.FullPinyinSchema ? "'" + next.Keys : next.Keys;
                string term = lab.ReviewPreferredWord(keys, first.Scheme);
                if (term == null || !(source ?? draft.Text).AsSpan(first.Start, next.End - first.Start).SequenceEqual(term)) continue;
                for (int k = i; k <= j; k++) locked.Add(codes[k].Start - start);
            }
        }
        return locked.OrderBy(offset => offset).ToArray();
    }

    private async Task VerifyReviewLearning(Action<bool, string> require, Func<Func<bool>, Task> waitUntil)
    {
        const string keys = "gdju";
        const string word = "改句";
        var saved = draftDecoder;
        try
        {
            CancelComposition();
            DraftEditor.DocumentText = "";
            InsertCommit("前句。");
            InsertCommit("手动改距快捷键。", "uzdsgdjukkjpjm", DraftSelection.None,
                "shou dong gai ju kuai jie jian");
            DraftEditor.SetSourceSelection(5, 2);
            TrialCloudRequest sent = default;
            draftDecoder = (_, _) => Task.FromResult<string>(null);
            require(TryDraftShortcut(Keys.F8) && draftStatus.Text == "选区未改" &&
                activeDraftTab.CloudNotices.Count(item => item.NoChange) == 1 &&
                !draft.Reviews.Any(item => item.Start == 5 && item.Length == 2),
                "选区无结果未显示在改句区，或空建议仍留在列表中");
            draftDecoder = (request, _) => { sent = request; return Task.FromResult(word); };
            require(TryDraftShortcut(Keys.F8) && sent.Kind == TrialReviewKind.ManualSelection && sent.Text == "改距" &&
                sent.Pinyin.SequenceEqual(new[] { "gai", "ju" }) && !activeDraftTab.CloudNotices.Any(item => item.NoChange),
                "选区 F8 没有只对所选词发起重选或未清除上次无结果提示");
            await waitUntil(() => draft.Text == "前句。手动改句快捷键。");
            require(lab.PreviewCandidates(keys, 1).FirstOrDefault() == word &&
                lab.ReviewPreferredWord(keys, RimeLab.XiaoheSchema) == word &&
                lab.ReviewPreferredWord("gdjv", RimeLab.XiaoheSchema) == word, "只改一字后没有学习整个新词");
            if (lab.HasInputScheme(RimeLab.FullPinyinSchema))
            {
                var terms = DraftReviewTerms.Find(lab, "🙂该剧和", [(2, "gai"), (3, "ju"), (4, "he")]);
                require(terms?.Contains(new TrialTermHint(2, word)) == true &&
                    DraftReviewTerms.Find(lab, "该，剧", [(0, "gai"), (2, "ju")]) == null &&
                    DraftReviewTerms.Find(lab, word, [(0, "gai"), (1, "ju")])?.Any(h => h.Text == word) != true,
                    "本次采纳的词没有实时用于下次改句、跨标点匹配或泄露了被遮盖的词");
            }
            require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "前句。手动改距快捷键。" &&
                lab.ReviewPreferredWord(keys, RimeLab.XiaoheSchema) == null, "撤回没有撤销近期改词偏好");

            DraftEditor.DocumentText = "";
            InsertCommit("手动该剧和自动校对。", "uzdsgdjuhezidsjndv", DraftSelection.None,
                "shou dong gai ju he zi dong jiao dui");
            draftDecoder = (request, _) => { sent = request; return Task.FromResult("手动改句和自动校对。"); };
            require(TryDraftShortcut(Keys.F8) && sent.Kind == TrialReviewKind.ManualClause, "整句 F8 未触发");
            await waitUntil(() => draft.Text == "手动改句和自动校对。");
            require(lab.PreviewCandidates(keys, 1).FirstOrDefault() == word &&
                lab.ReviewPreferredWord("uzdsgdjuhezidsjndv", RimeLab.XiaoheSchema) == null,
                "分词学习未保留纠正词或记入了整句");
            string input = "uzdsgdju";
            foreach (char ch in input) require(lab.Press(ch), "学习后无法继续输入");
            RefreshComposition();
            var request = new TrialModelCandidateRequest(lab.CurrentInputScheme, input, preeditText, "", nativeCandidates);
            require(ProtectLocalWords(request, nativeCandidates[0], "手动改距") == "手动改句",
                "本机模型再次改错了已采纳的词");
            CancelComposition();
            require(ProtectedAutoOffsets(draft.CodesFor(0, draft.Text.Length), 0, false).SequenceEqual(new[] { 2, 3 }),
                "关闭手选保护也应保留已采纳的改词，且不能锁定两侧正文");

            DraftEditor.DocumentText = "";
            InsertCommit("公事", "gsui", DraftSelection.None, "gong shi");
            var proposal = new TrialDraftSession.Review
            {
                Start = 0, Length = 2, Proposal = "公式", ProposalSource = "公事"
            };
            draft.Reviews.Add(proposal);
            require(lab.ReviewPreferredWord("gsui", RimeLab.XiaoheSchema) == null &&
                TryDraftShortcut(DefaultCloudApplyShortcut) && draft.Text == "公式" &&
                lab.ReviewPreferredWord("gsui", RimeLab.XiaoheSchema) == "公式", "F9 确认前后未正确区分学习时机");
            require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == "公事" &&
                lab.ReviewPreferredWord("gsui", RimeLab.XiaoheSchema) == null, "F9 撤回仍强制使用旧建议");

            if (lab.HasInputScheme(RimeLab.FullPinyinSchema))
            {
                // A shared first character or an existing two-character word
                // must not shrink the boundaries of a three-character selection.
                foreach (var (wrong, right, inputKeys, pinyin) in new[]
                {
                    ("后附晒", "后辅筛", "hzfuud", "hou fu shai"),
                    ("简介附", "间接辅", "jmjpfu", "jian jie fu")
                })
                {
                    DraftEditor.DocumentText = "";
                    InsertCommit(wrong, inputKeys, DraftSelection.None, pinyin);
                    DraftEditor.SetSourceSelection(0, wrong.Length);
                    var sounds = DraftReviewReadings(draft.CodesFor(0, wrong.Length), 0, wrong);
                    bool HasTerm() => DraftReviewTerms.Find(lab, wrong, sounds)?.Contains(new TrialTermHint(0, right)) == true;
                    require(!HasTerm(), "选区整词学习验收前已有该词");
                    draftDecoder = (request, _) => Task.FromResult(right);
                    require(TryDraftShortcut(Keys.F8), "无法启动选区整词改句");
                    await waitUntil(() => draft.Text == right);
                    require(lab.ReviewPreferredWord(inputKeys, RimeLab.XiaoheSchema) == right && HasTerm(),
                        "短选区只学到了改动的部分或已有子词");
                    require(TryDraftShortcut(DefaultCloudUndoShortcut) && draft.Text == wrong && !HasTerm(),
                        "撤回已应用的短选区后仍向下一次改句提供新建的词");
                }
            }
        }
        finally { draftDecoder = saved; }
    }
}
