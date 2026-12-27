using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;

// Only the application adapter crosses this boundary. Both kinds of input use
// the very same unmodified librime, its userdb and the existing RimeLab methods.
internal enum EngineOp
{
    Attach, Open, Close, Snapshot, Reset, Scheme, Clear, Key, Select, Delete, Option, SetOption,
    Triggers, Delimit, InlineSlot, Shape, WordMask, Spans, Preview, Terms, Mixed, Reverse, Pinyin,
    Learn, Respect, Forget, Review, Confirmed, Schemas, Replay,
    StartInput, StopInput, Reload, Model, FinishUpdate, Smoke, ResolveReview, UserCommits, PinInline, RestoreSpelling,
    EnglishWords, CandidateCoverage, ApplicationDocuments
}

internal sealed record EngineRequest(EngineOp Op, int Id = 0, string Text = null, string Keys = null,
    string Scheme = null, int Index = 0, int Flags = 0, string[] Syllables = null, string[] Before = null,
    string[] After = null, long Deadline = 0, byte[] Shape = null, (int, string)[] Queries = null,
    InputModel Model = null, long Ticket = 0, string Pins = null, string Alternative = null);

internal sealed record EngineReply(bool Success = true, string Text = null, int Index = 0,
    string[] Values = null, (int, string)[] Terms = null, (int, int)[] Spans = null,
    RimeLab.ReplayResult Replay = null, string Error = null, EngineView View = null,
    (string Scheme, string Keys, string Text)[] Preferences = null, RimeLab.ReviewWord[] ReviewWords = null);

// Return a coherent snapshot with each editing operation. Reading the preedit,
// candidate page, input, highlight or options while rendering needs no IPC.
internal sealed record EngineView(string Scheme, string Input, string Preedit, string Selected,
    string[] Candidates, int Highlight, bool AtEnd, string Commit, int Options,
    int ShapeCount, bool Restart, int PreeditCaret = -1)
{
    internal static readonly string[] Names =
    {
        "ascii_mode", "ascii_punct", "full_shape", "emoji_suggestion", "transcription",
        "ramrempad_no_tone_keys", "ramrempad_no_shape_codes", "ramrempad_no_inline_aux",
        "private_mode", "ramrempad_mixed_english"
    };

    internal static EngineView Read(RimeLab lab)
    {
        int flags = 0;
        for (int i = 0; i < Names.Length; i++) if (lab.GetOption(Names[i])) flags |= 1 << i;
        var page = lab.ReadCandidatePage();
        return new(lab.CurrentInputScheme, lab.Input(), page.Preedit, page.Selected, page.Candidates, page.Highlight,
            page.AtEnd, lab.TakeCommit(), flags, lab.ShapeTableCount, lab.ShapeTableRestartRequired, page.Caret);
    }
}

// One of these belongs to one editor connection. A disconnected editor releases
// its own sessions; it never tears down the input method or its composition.
internal sealed class EditorSessions(RimeLab engine) : IDisposable
{
    private readonly Dictionary<int, RimeLab> sessions = new();
    private readonly Dictionary<int, object> owners = new();
    private (string Scheme, string Keys, string Text)[] previous;

    private object Owner(int id)
    {
        if (id == 0) return null;
        if (!owners.TryGetValue(id, out var owner)) owners[id] = owner = new object();
        return owner;
    }

    internal EngineReply Execute(EngineRequest r)
    {
        var result = Dispatch(r);
        if (result.View == null) return result;
        // The local and review scorers perform many substring lookups for one
        // key. Publish the small in-memory preference table only on change.
        var changed = engine.ChangedPreferences(previous);
        if (owners.Count > 256) engine.PruneReviewOwners(owners);
        if (changed == null) return result;
        previous = changed;
        return result with { Preferences = changed };
    }

    private EngineReply Dispatch(EngineRequest r)
    {
        if (r.Op == EngineOp.Attach)
            return new(Values: RimeLab.InputSchemes.Select(x => x.Id).Where(engine.HasInputScheme).ToArray());
        if (r.Op == EngineOp.Close)
        {
            if (sessions.Remove(r.Id, out var closed)) closed.Dispose();
            return new();
        }
        if (r.Op == EngineOp.Open)
        {
            if (sessions.ContainsKey(r.Id)) throw new InvalidOperationException("输入会话重复。");
            sessions.Add(r.Id, engine.CreateSession());
        }
        if (!sessions.TryGetValue(r.Id, out var lab)) throw new InvalidOperationException("输入会话已关闭。");
        bool success = true;
        switch (r.Op)
        {
            case EngineOp.Open:
            case EngineOp.Snapshot: break;
            case EngineOp.Reset: lab.ResetSession(); break;
            case EngineOp.Scheme: success = lab.SelectInputScheme(r.Scheme); break;
            case EngineOp.Clear: lab.Clear(); break;
            case EngineOp.RestoreSpelling: success = lab.RestoreSpelling(r.Keys); break;
            case EngineOp.EnglishWords: return new(lab.ObserveEnglish(r.Before, r.After));
            case EngineOp.Key: success = lab.PressKey(r.Index, r.Flags); break;
            case EngineOp.Select: success = lab.SelectCandidate(r.Index); break;
            case EngineOp.Delete: success = lab.TryDeleteUserCandidate(r.Index, r.Text); break;
            case EngineOp.UserCommits: return new(Index: lab.UserCommitCount(r.Index));
            case EngineOp.Option: return new(lab.GetOption(r.Text));
            case EngineOp.SetOption: lab.SetOption(r.Text, r.Flags != 0); break;
            case EngineOp.Triggers:
                lab.SetDraftInputOptions((r.Flags & 1) != 0, (r.Flags & 2) != 0, (r.Flags & 4) != 0,
                    r.Syllables[0], r.Syllables[1], r.Syllables[2]);
                break;
            case EngineOp.Delimit: return new(Text: lab.DelimitInlineShapes(r.Keys, r.Index));
            case EngineOp.InlineSlot:
                var inline = lab.InlineShapes(r.Keys);
                return new(Index: inline.Slot, Text: inline.Fixed, Values: inline.Fixed == null ? null :
                    new[] { inline.ModelKeys, inline.RawLeft, inline.RawRight });
            case EngineOp.PinInline: success = lab.PinInlineCandidate(r.Index, r.Flags != 0); break;
            case EngineOp.Shape: lab.SaveShapeTable(r.Shape); break;
            case EngineOp.WordMask: return new(Text: lab.LearnedWordMask(r.Text, r.Keys, r.Scheme, r.Alternative));
            case EngineOp.Spans: return new(Spans: lab.LearnedPhraseSpans());
            case EngineOp.Preview: return new(Values: lab.PreviewCandidates(r.Keys, r.Index, r.Scheme));
            case EngineOp.Terms: return new(Terms: lab.LookupReviewTerms(r.Queries).ToArray());
            case EngineOp.Mixed: return new(Text: lab.PreviewMixedXiaohe(r.Keys, r.Flags != 0));
            case EngineOp.Reverse: return new(Values: lab.ReversePinyin(r.Text.EnumerateRunes().ToArray()));
            case EngineOp.Pinyin: return new(Text: lab.CloudPinyin(r.Keys, r.Scheme, r.Text));
            case EngineOp.Learn: lab.LearnCommittedWords(r.Text, r.Keys, r.Syllables, r.Pins); break;
            case EngineOp.Respect: lab.RespectExplicitWord(r.Keys, r.Text); break;
            case EngineOp.Forget:
                if (owners.Remove(r.Index, out var owner)) lab.ForgetReviewPreference(owner);
                break;
            case EngineOp.Review:
                var reviewed = lab.LearnReviewRun(Owner(r.Index), r.Scheme, r.Syllables, r.Before, r.After,
                    r.Deadline, (r.Flags & 1) != 0, (r.Flags & 2) != 0);
                return new(View: EngineView.Read(lab), ReviewWords: reviewed);
            case EngineOp.ResolveReview:
                if (owners.TryGetValue(r.Index, out var source))
                    lab.ResolveReviewWord(source, r.Ticket, r.Flags != 0);
                break;
            case EngineOp.Confirmed: return new(Index: lab.ConfirmedKeyCount());
            case EngineOp.CandidateCoverage: return new(Text: lab.CandidateCoverage(r.Index, r.Flags));
            case EngineOp.Schemas: return new(Values: lab.Schemas());
            case EngineOp.Replay: return new(Replay: lab.Replay(r.Keys, r.Index), View: EngineView.Read(lab));
            default: throw new InvalidDataException("未知的输入操作。");
        }
        return new(success, View: EngineView.Read(lab));
    }

    public void Dispose()
    {
        engine.DiscardPendingReviews(owners);
        foreach (var lab in sessions.Values) lab.Dispose();
        sessions.Clear();
        owners.Clear();
    }
}

public partial class RimeLab
{
    // An editor that disconnects unexpectedly cannot confirm its pending words.
    internal void DiscardPendingReviews(Dictionary<int, object> owners)
    {
        foreach (var (key, word) in root.reviewPreferences.ToArray())
            if (word.Deferred != null && word.Owner.TryGetTarget(out var owner) && owners.ContainsValue(owner))
                DropDeferredWord(key, word);
    }

    internal (string Scheme, string Keys, string Text)[] ChangedPreferences(
        (string Scheme, string Keys, string Text)[] previous)
    {
        var table = root.reviewPreferences;
        if (previous != null && previous.Length == table.Count)
        {
            int i = 0;
            foreach (var (key, word) in table)
            {
                if (previous[i] != (key.Scheme, key.Keys, word.Text)) break;
                i++;
            }
            if (i == previous.Length) return null;
        }
        return table.Select(pair => (pair.Key.Scheme, pair.Key.Keys, pair.Value.Text)).ToArray();
    }

    internal void PruneReviewOwners(Dictionary<int, object> owners)
    {
        var live = new HashSet<object>();
        foreach (var word in root.reviewPreferences.Values)
        {
            if (word.Owner.TryGetTarget(out var owner)) live.Add(owner);
            if (word.Deferred?.Previous is { } previous && previous.Owner.TryGetTarget(out var prior)) live.Add(prior);
        }
        foreach (var pair in owners.ToArray())
            if (!live.Contains(pair.Value)) owners.Remove(pair.Key);
    }

    // A view never initializes or finalizes the native library. Shape lookup
    // uses the same read-only code table as the active engine; writes go to it.
    private RimeLab(string profile, RimeLab parent, string[] schemes)
    {
        root = parent ?? this;
        availableSchemes = parent?.availableSchemes ?? new HashSet<string>(schemes);
        shapeTablePath = parent?.shapeTablePath ?? Path.Combine(profile, "user", "lua", "aux_code", "flypy_full.txt");
        auxiliaryShapeCodes = parent?.auxiliaryShapeCodes ?? ReadAuxiliaryShapeCodes(shapeTablePath);
    }

    internal sealed class EditorSession : RimeLab
    {
        private readonly EditorEngine link;
        private readonly int id;
        private EngineView view;
        private EngineRequest triggers;
        private string pending = "";
        private int? confirmed;
        private readonly Dictionary<string, bool> options = new();

        internal EditorSession(EditorEngine link, int id, EditorSession parent)
            : base(link.Profile, parent, link.Schemes)
        {
            this.link = link;
            this.id = id;
            Restore();
        }

        internal void Restore()
        {
            var previous = view;
            Call(new(EngineOp.Open));
            if (previous == null) return;
            SelectInputScheme(previous.Scheme);
            foreach (var option in options) Call(new(EngineOp.SetOption, Text: option.Key, Flags: option.Value ? 1 : 0));
            if (triggers != null) Call(triggers);
        }

        private EngineReply Call(EngineRequest request)
        {
            VerifyAccess();
            var reply = link.Call(request with { Id = id });
            if (reply.View is { } state)
            {
                view = state;
                CurrentInputScheme = state.Scheme;
                root.shapeTableCount = state.ShapeCount;
                root.shapeTableRestartRequired = state.Restart;
                if (reply.Preferences != null)
                {
                    link.Preferences.Clear();
                    foreach (var (scheme, keys, text) in reply.Preferences)
                        link.Preferences[(scheme, keys)] = text;
                }
                if (state.Commit.Length != 0) pending = state.Commit;
                confirmed = null;
            }
            return reply;
        }

        internal override RimeLab CreateSession() => link.OpenSession();
        public override void ResetSession() { options.Clear(); triggers = null; pending = ""; Call(new(EngineOp.Reset)); }
        internal override bool SelectInputScheme(string id) => id == CurrentInputScheme || Call(new(EngineOp.Scheme, Scheme: id)).Success;
        public override ReplayResult Replay(string keys, int candidateLimit) => Call(new(EngineOp.Replay, Keys: keys, Index: candidateLimit)).Replay;
        public override string[] Schemas() => Call(new(EngineOp.Schemas)).Values;
        public override void Clear() { pending = ""; Call(new(EngineOp.Clear)); }
        internal override bool RestoreSpelling(string keys) => Call(new(EngineOp.RestoreSpelling, Keys: keys)).Success;
        internal override bool ObserveEnglish(string[] explicitWords, string[] accepted) =>
            Call(new(EngineOp.EnglishWords, Before: explicitWords, After: accepted)).Success;
        public override bool PressKey(int key, int modifiers = 0) => Call(new(EngineOp.Key, Index: key, Flags: modifiers)).Success;
        public override bool SelectCandidate(int index) => Call(new(EngineOp.Select, Index: index)).Success;
        internal override bool TryDeleteUserCandidate(int index, string expectedText) =>
            Call(new(EngineOp.Delete, Text: expectedText, Index: index)).Success;

        public override void SetOption(string option, bool enabled)
        {
            Call(new(EngineOp.SetOption, Text: option, Flags: enabled ? 1 : 0));
            options[option] = enabled;
        }
        public override bool GetOption(string option)
        {
            int index = Array.IndexOf(EngineView.Names, option);
            return index >= 0 ? (view.Options & 1 << index) != 0 : Call(new(EngineOp.Option, Text: option)).Success;
        }
        internal override void SetDraftInputOptions(bool toneKeys, bool shapeCodes, bool inlineShapeCodes,
            string toneTriggers, string rearShapeTrigger, string inlineShapeTrigger)
        {
            triggers = new(EngineOp.Triggers, Flags: (toneKeys ? 1 : 0) | (shapeCodes ? 2 : 0) | (inlineShapeCodes ? 4 : 0),
                Syllables: new[] { toneTriggers, rearShapeTrigger, inlineShapeTrigger });
            Call(triggers);
        }
        internal override string DelimitInlineShapes(string keys, int offset = 0) => !UsesInlineAuxiliary(keys, CurrentInputScheme)
            ? keys : Call(new(EngineOp.Delimit, Keys: keys, Index: offset)).Text;
        internal override InlineState InlineShapes(string keys)
        {
            var reply = Call(new(EngineOp.InlineSlot, Keys: keys));
            return new(reply.Index, reply.Text, reply.Values?[0],
                reply.Values is { Length: >= 3 } ? reply.Values[1] : null,
                reply.Values is { Length: >= 3 } ? reply.Values[2] : null);
        }
        internal override bool PinInlineCandidate(int index, bool onlyIfUnique = false) =>
            Call(new(EngineOp.PinInline, Index: index, Flags: onlyIfUnique ? 1 : 0)).Success;
        internal override void SaveShapeTable(byte[] data) => Call(new(EngineOp.Shape, Shape: data));
        public override string Input() => view.Input;
        internal override string LearnedWordMask(string text, string replayKeys = null, string scheme = null,
            string alternative = null) =>
            Call(new(EngineOp.WordMask, Text: text, Keys: replayKeys, Scheme: scheme, Alternative: alternative)).Text;
        internal override (int Start, int Length)[] LearnedPhraseSpans() => Call(new(EngineOp.Spans)).Spans;
        internal override string[] PreviewCandidates(string keys, int limit, string schema) =>
            Call(new(EngineOp.Preview, Keys: keys, Index: limit, Scheme: schema)).Values;
        internal override List<(int Index, string Text)> LookupReviewTerms(IEnumerable<(int Index, string Keys)> queries) =>
            new(Call(new(EngineOp.Terms, Queries: queries.ToArray())).Terms);
        internal override string PreviewMixedXiaohe(string keys, bool prefixOnly = false) =>
            Call(new(EngineOp.Mixed, Keys: keys, Flags: prefixOnly ? 1 : 0)).Text;
        internal override string[] ReversePinyin(Rune[] characters) =>
            Call(new(EngineOp.Reverse, Text: string.Concat(characters))).Values;
        internal override string CloudPinyin(string keys, string scheme, string recorded) =>
            Call(new(EngineOp.Pinyin, Keys: keys, Scheme: scheme, Text: recorded)).Text;
        internal override void LearnCommittedWords(string baseline, string accepted, string[] syllableKeys, string pins = null) =>
            Call(new(EngineOp.Learn, Text: baseline, Keys: accepted, Syllables: syllableKeys, Pins: pins));
        internal override bool HasReviewPreferredWords => link.Preferences.Count != 0;
        internal override int UserCommitCount(int index) => Call(new(EngineOp.UserCommits, Index: index)).Index;
        internal override string ReviewPreferredWord(string keys, string scheme) =>
            link.Preferences.GetValueOrDefault((scheme, ReviewSpelling(keys, scheme)));
        internal override void RespectExplicitWord(string keys, string text)
        {
            if (HasReviewPreferredWords) Call(new(EngineOp.Respect, Keys: keys, Text: text));
        }
        internal override void ForgetReviewPreference(object owner)
        {
            if (owner != null && link.Owners.TryGetValue(owner, out var token))
            {
                Call(new(EngineOp.Forget, Index: token.Id));
                link.Owners.Remove(owner);
            }
        }
        internal override ReviewWord[] LearnReviewRun(object owner, string scheme, string[] keys, string[] before,
            string[] after, long deadline, bool selectedWord = false, bool defer = false)
        {
            if (owner == null || Stopwatch.GetTimestamp() >= deadline) return [];
            var token = link.Owners.GetValue(owner, _ => new(++link.LastOwner));
            return Call(new(EngineOp.Review, Index: token.Id, Scheme: scheme, Syllables: keys, Before: before,
                After: after, Deadline: deadline, Flags: (selectedWord ? 1 : 0) | (defer ? 2 : 0))).ReviewWords ?? [];
        }
        internal override void ResolveReviewWord(object owner, long ticket, bool keep)
        {
            if (owner != null && link.Owners.TryGetValue(owner, out var token))
                Call(new(EngineOp.ResolveReview, Index: token.Id, Ticket: ticket, Flags: keep ? 1 : 0));
        }
        internal override CandidatePage ReadCandidatePage()
        {
            // Each reply owns a new array. The UI only reads it and replaces the
            // whole page on the next edit.
            string preedit = Preedit(out string selected, out int caret);
            return new(preedit, selected, caret, view.Candidates, view.Highlight, view.AtEnd);
        }
        public override bool CaretAtEnd() => view.AtEnd;
        public override int HighlightedIndex() => view.Highlight;
        internal override string Preedit(out string selected, out int caret)
        {
            selected = view.Selected;
            caret = view.PreeditCaret < 0 ? view.Preedit.Length : view.PreeditCaret;
            return view.Preedit;
        }
        internal override int ConfirmedKeyCount() => confirmed ??= Call(new(EngineOp.Confirmed)).Index;
        internal override string CandidateCoverage(int count, int highlight) =>
            Call(new(EngineOp.CandidateCoverage, Index: count, Flags: highlight)).Text ?? "";
        public override string TakeCommit() { string text = pending; pending = ""; return text; }
        public override string[] Candidates() => (string[])view.Candidates.Clone();
        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            link.CloseSession(id);
        }
    }
}
