using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DraftSelection = TrialDraftSession.Selection;

public sealed partial class TypingWindow
{
    // Rime owns only the live suffix. Frozen segments stay in the candidate
    // window until the user confirms the composition in a single edit.
    private sealed record InputSegment(string Keys, string Literal, string Chinese,
        TrialDraftSession.Code[] Codes, bool ClosesPair);
    private readonly List<InputSegment> inputSegments = new();
    private string segmentPrefix = "";
    private bool HasComposition => segmentPrefix.Length != 0 || lab.Input().Length != 0;
    private bool AtSegmentBoundary => segmentPrefix.Length != 0 && lab.Input().Length == 0;

    private void ClearInputSegments()
    {
        inputSegments.Clear();
        segmentPrefix = "";
    }

    private bool UsesChinese(int index) => index + 1 < inputSegments.Count && inputSegments[index + 1].ClosesPair;

    private void RefreshInputSegments()
    {
        var prefix = new StringBuilder();
        for (int i = 0; i < inputSegments.Count; i++)
            prefix.Append(UsesChinese(i) ? inputSegments[i].Chinese : inputSegments[i].Literal);
        segmentPrefix = prefix.ToString();
        InvalidateRanking();
        draftShowAllCandidates = false;
        syllableTab = SyllableTabState.None;
        modelSuspended = AtSegmentBoundary;
        RefreshComposition();
        if (!modelSuspended) EnqueueRefinement();
    }

    private bool TrySeparateEnglish()
    {
        string keys = lab.Input();
        if (keys.Length == 0) return AtSegmentBoundary;
        if (!lab.CaretAtEnd() || pickingInlineGlyph) return true;

        // An already chosen word stays Chinese. Keep its spelling separately
        // so that undoing the separator doesn't undo a previous choice.
        int fixedCount = selectedPreeditPrefix.Length == 0 ? 0 : Math.Clamp(lab.ConfirmedKeyCount(), 0, keys.Length);
        string tail = keys[fixedCount..];
        if (tail.Length == 0) return true;
        bool letters = tail.All(char.IsAsciiLetter);
        bool closes = fixedCount == 0 && letters && inputSegments.Count > 0 &&
            inputSegments[^1] is { ClosesPair: false, Chinese: not null };
        string preedit = fixedCount == 0 ? preeditText : preeditText[selectedPreeditPrefix.Length..].TrimStart();
        string chinese = closes ? null : CurrentCandidate();
        TrialDraftSession.Code[] codes = null;

        // The first delimiter is ambiguous: a second one can make the first
        // run Chinese. Only save a reading that accounts for the entire run.
        if (!string.IsNullOrEmpty(chinese) && chinese.EnumerateRunes().All(r => HanText.IsHan(r.Value)))
        {
            codes = SegmentCodes(tail, chinese, preedit, inlineShapes.Fixed);
            if (codes.Length == 0) chinese = null;
        }
        else chinese = null;
        if (!letters && chinese == null) return true;
        if (fixedCount > 0)
        {
            string selected = keys[..fixedCount];
            inputSegments.Add(new(selected, selectedPreeditPrefix, null,
                SegmentCodes(selected, selectedPreeditPrefix, null, null, DraftSelection.Number), false));
        }
        inputSegments.Add(new(tail, letters ? tail : chinese, chinese, codes, closes));
        lab.Clear();
        RefreshInputSegments();
        return true;
    }

    private TrialDraftSession.Code[] SegmentCodes(string keys, string text, string preedit,
        string pins, DraftSelection choice = DraftSelection.None)
    {
        using var mapping = new TrialDraftSession();
        mapping.RecordCommit(0, text, lab.DelimitInlineShapes(keys), choice, preedit, lab.CurrentInputScheme, pins);
        return mapping.CodesFor(0, text.Length);
    }

    private void RecordSegmentCodes(int start)
    {
        for (int i = 0; i < inputSegments.Count; i++)
        {
            var run = inputSegments[i];
            string output = UsesChinese(i) ? run.Chinese : run.Literal;
            if (run.Codes != null && (run.Chinese == null || output == run.Chinese))
                draft.RestoreCodes(start, run.Codes);
            start += output.Length;
        }
    }

    private bool NavigateInputSegments(int key)
    {
        if (segmentPrefix.Length == 0) return false;
        if (key == EscapeKey)
        {
            CancelComposition();
            return true;
        }
        if (!AtSegmentBoundary) return false;
        if (key == BackSpace || key == LeftKey)
        {
            if (lab.RestoreSpelling(inputSegments[^1].Keys))
            {
                inputSegments.RemoveAt(inputSegments.Count - 1);
                RefreshInputSegments();
            }
        }
        else if (key == ReturnKey) CommitInputSegments();
        return true;
    }

    private void CommitInputSegments()
    {
        InvalidateRanking();
        InsertCommit("", confirmPrefix: true);
        RefreshComposition();
    }

    private void VerifyEnglishSegments(Action<bool, string> require)
    {
        var original = draftInputOptions;
        var scheme = lab.CurrentInputScheme;
        void Type(string keys)
        {
            foreach (char key in keys)
                require(DispatchEditorCharacter(key) && HasComposition && popup.IsShowing && draft.Text.Length == 0,
                    "英文分隔丢键或提前写入正文");
        }
        void Commit(string keys, string expected, char confirm = ' ')
        {
            DraftEditor.DocumentText = "";
            Type(keys);
            require(DispatchEditorCharacter(confirm) && draft.Text == expected && !HasComposition && !popup.IsShowing,
                "中英混合输入时分隔符、大小写或待选内容错误");
        }
        try
        {
            CancelComposition();
            require(lab.SelectInputScheme(RimeLab.XiaoheSchema), "英文分隔测试不能切换到小鹤");
            ApplyDraftInputOptions(null);
            Commit("test'nihc", "test你好。", '.');
            require(draft.CodesFor(0, draft.Text.Length).Select(c => (c.Start, c.Keys)).SequenceEqual(
                new[] { (4, "ni"), (5, "hc") }), "开头的英文被记作拼音或中文位置偏移");
            Commit("ni'API'hc", "你API好");
            require(draft.CodesFor(0, draft.Text.Length).Select(c => (c.Start, c.Keys)).SequenceEqual(
                new[] { (0, "ni"), (4, "hc") }), "插入英文后两侧拼音记录错位");
            Commit("ni'test'hc'API'ui", "你test好API是");
            Commit("test'", "test");
            DraftEditor.DocumentText = "";
            Type("ni'abc'd");
            require(SendNavigation(BackSpace) && AtSegmentBoundary && segmentPrefix == "你abc" &&
                SendNavigation(BackSpace) && lab.Input() == "abc" && segmentPrefix == "ni" &&
                SendNavigation(BackSpace) && lab.Input() == "ab" && draft.Text.Length == 0,
                "英文分隔退格没有按相反顺序恢复输入");
            Type("c'nihc");
            require(SendNavigation(TabKey) && !lab.CaretAtEnd() && SendNavigation(TabKey) && lab.CaretAtEnd() &&
                SendNavigation(EscapeKey) && !HasComposition && draft.Text.Length == 0,
                "英文分段后无法轮询拼音或取消输入");
            Type("xkxzxz ");
            string chosen = selectedPreeditPrefix;
            Type("'");
            require(chosen.Length > 0 && SendNavigation(BackSpace) && segmentPrefix == chosen && lab.Input() == "xzxz",
                "撤回英文分隔时丢失了已选的字");
            CancelComposition();

            ApplyDraftInputOptions(new() { [RimeLab.XiaoheSchema] = new(EnglishSegments: true, EnglishTrigger: "=") });
            Commit("ni=demo=hc", "你demo好");
            ApplyDraftInputOptions(new() { [RimeLab.XiaoheSchema] = new(EnglishSegments: false) });
            DraftEditor.DocumentText = "";
            Type("ni");
            require(DispatchEditorCharacter('\'') && !HasComposition && draft.Text.StartsWith("你") &&
                draft.Text.Length > 1, "关闭英文分隔后单引号没有恢复标点行为");

            require(lab.SelectInputScheme(RimeLab.FullPinyinSchema), "英文分隔测试不能切换到全拼");
            ApplyDraftInputOptions(null);
            Commit("xi'an", "西安");
            ApplyDraftInputOptions(new() { [RimeLab.FullPinyinSchema] = new(EnglishSegments: true, EnglishTrigger: "=") });
            Commit("xi'an=API=hao", "西安API好");
        }
        finally
        {
            CancelComposition();
            lab.SelectInputScheme(scheme);
            ApplyDraftInputOptions(original);
            DraftEditor.DocumentText = "";
        }
    }
}
