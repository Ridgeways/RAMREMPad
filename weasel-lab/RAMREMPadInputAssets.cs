using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

internal static class RAMREMPadInputAssets
{
    private sealed record DoublePinyinLayout(string RetroflexKeys, char ZeroInitial, (string Finals, char Key)[] FinalKeys);

    // Published keyboard positions, expressed as data for the tone-aware algebra below.
    // https://shouji.sogou.com/bangzhu.php?cid=99&pid=5
    // https://ulpb.app/schemes/
    // https://laidazi.com/shuangpin/guobiao-introduce (GB/T 34947-2017 layout)
    private static readonly Dictionary<string, DoublePinyinLayout> DoublePinyinLayouts = new()
    {
        [RimeLab.SogouSchema] = new("viu", 'o', new[]
        {
            ("ai", 'l'), ("an", 'j'), ("ang", 'h'), ("ao", 'k'), ("ei", 'z'), ("en", 'f'),
            ("eng", 'g'), ("er|uan|van", 'r'), ("ia|ua", 'w'), ("ian", 'm'), ("iang|uang", 'd'),
            ("iao", 'c'), ("ie", 'x'), ("in", 'n'), ("ing", ';'), ("iong|ong", 's'), ("iu", 'q'),
            ("ou", 'b'), ("uai|v", 'y'), ("ue|ve", 't'), ("ui", 'v'), ("un|vn", 'p'), ("uo", 'o')
        }),
        [RimeLab.AbcSchema] = new("aev", 'o', new[]
        {
            ("ai", 'l'), ("an", 'j'), ("ang", 'h'), ("ao", 'k'), ("ei", 'q'), ("en", 'f'),
            ("eng", 'g'), ("er|iu", 'r'), ("ia|ua", 'd'), ("ian", 'w'), ("iang|uang", 't'),
            ("iao", 'z'), ("ie", 'x'), ("in|uai", 'c'), ("ing", 'y'), ("iong|ong", 's'),
            ("ou", 'b'), ("uan|van", 'p'), ("ue|ui|ve", 'm'), ("un|vn", 'n'), ("uo", 'o')
        }),
        [RimeLab.ZiguangSchema] = new("uai", 'o', new[]
        {
            ("ai", 'p'), ("an", 'r'), ("ang", 's'), ("ao", 'q'), ("ei", 'k'), ("en", 'w'),
            ("eng", 't'), ("er|iu", 'j'), ("ia|ua", 'x'), ("ian", 'f'), ("iang|uang", 'g'),
            ("iao", 'b'), ("ie", 'd'), ("in|uai", 'y'), ("ing", ';'), ("iong|ong", 'h'),
            ("ou", 'z'), ("uan|van", 'l'), ("ue|ui|ve", 'n'), ("un|vn", 'm'), ("uo", 'o')
        }),
        [RimeLab.PinyinJiajiaSchema] = new("vui", '\0', new[]
        {
            ("ai", 's'), ("an", 'f'), ("ang", 'g'), ("ao", 'd'), ("ei", 'w'), ("en", 'r'),
            ("eng", 't'), ("er|ing", 'q'), ("ia|ua", 'b'), ("ian", 'j'), ("iang|uang", 'h'),
            ("iao", 'k'), ("ie", 'm'), ("in", 'l'), ("iong|ong", 'y'), ("iu", 'n'), ("ou", 'p'),
            ("uai|ue|ve", 'x'), ("uan|van", 'c'), ("ui", 'v'), ("un|vn", 'z'), ("uo", 'o')
        }),
        [RimeLab.GuobiaoSchema] = new("viu", 'a', new[]
        {
            ("ai", 'k'), ("an", 'f'), ("ang", 'g'), ("ao", 'c'), ("ei", 'b'), ("en", 'r'),
            ("eng", 'h'), ("er|in", 'l'), ("ia|ua", 'q'), ("ian", 'd'), ("iang|uang", 'n'),
            ("iao", 'm'), ("ie", 't'), ("ing", 'j'), ("iong|ong", 's'), ("iu|uai", 'y'),
            ("ou", 'p'), ("uan|van", 'w'), ("ue|ve", 'x'), ("ui", 'v'), ("un|vn", 'z'), ("uo", 'o')
        })
    };

    internal static IEnumerable<string> Prepare(string user, string staging, Action<string> checkPath)
    {
        checkPath(staging);
        Directory.CreateDirectory(staging);
        foreach (var (id, name) in RimeLab.InputSchemes)
        {
            if (id == RimeLab.XiaoheSchema) continue;
            string schema = Path.Combine(user, id + ".schema.yaml");
            checkPath(schema);
            checkPath(Path.Combine(staging, id + ".schema.yaml"));
            checkPath(Path.Combine(staging, id + ".prism.bin"));
            checkPath(Path.Combine(staging, id + ".stamp"));
            string content = BuildSchema(id, name);
            if (!File.Exists(schema) || File.ReadAllText(schema) != content)
                File.WriteAllText(schema, content);
            yield return schema;
        }
    }

    private static string BuildSchema(string id, string name)
    {
        bool fullPinyin = id == RimeLab.FullPinyinSchema;
        bool microsoft = id == RimeLab.MicrosoftSchema;
        var algebra = new StringBuilder();
        void Rule(string rule) => algebra.Append("    - '").Append(rule).Append("'\n");

        // The shared Mint dictionary stores tone-marked syllables. Keep a plain
        // spelling and additionally expose the matching 7/8/9/0 tone spelling.
        Rule("derive/^([a-zü]+)$/$1④/");
        const string toneMarkers = "①②③④";
        foreach (var (vowel, marks) in new[]
        {
            ('a', "āáǎà"), ('o', "ōóǒò"), ('e', "ēéěè"), ('i', "īíǐì"),
            ('u', "ūúǔù"), ('v', "ǖǘǚǜ")
        })
            for (int i = 0; i < marks.Length; i++) Rule($"derive/{marks[i]}([a-z]*)$/{vowel}$1{toneMarkers[i]}/");
        Rule("derive/ń([a-z]*)$/n$1②/");
        Rule("derive/ň([a-z]*)$/n$1③/");
        Rule("derive/ǹ([a-z]*)$/n$1④/");
        Rule("derive/ḿ([a-z]*)$/m$1②/");
        Rule("derive/m̀([a-z]*)$/m$1④/");
        Rule("xlit/āáǎàōóǒòēéěèīíǐìūúǔùǖǘǚǜüńňǹḿ①②③④/aaaaooooeeeeiiiiuuuuvvvvvnnnm7890/");
        Rule("xform/m̀/m/");
        Rule("erase/^xx(?=[7890]?$)/");
        if (fullPinyin) Rule("derive/^([jqxy])u(?=[7890]?$)/$1v/");
        else if (DoublePinyinLayouts.TryGetValue(id, out DoublePinyinLayout layout)) AddLayoutRules(layout, Rule);
        else
        {
            const string end = "(?=[7890]?$)";
            Rule($"xform/^ng{end}/eng/");
            Rule($"derive/^([jqxy])u{end}/$1v/");
            if (microsoft)
            {
                Rule("derive/^([aoe].*)$/o$1/");
                Rule($"xform/^([ae])([a-z]*){end}/$1$1$2/");
            }
            else
            {
                Rule($"derive/^([aoe])([ioun]){end}/$1$1$2/");
                Rule($"xform/^([aoe])(ng)?{end}/$1$1$2/");
            }

            // Keyboard mappings from the Rime Double Pinyin scheme definitions.
            // https://github.com/rime/rime-double-pinyin
            // Uppercase placeholders keep earlier substitutions out of later rules.
            Rule("xform/^zh/V/");
            Rule("xform/^ch/I/");
            Rule("xform/^sh/U/");
            foreach (var (final, key) in new[]
            {
                ("iu", 'Q'), ("[iu]a", 'W'), (microsoft ? "(er|[uv]an)" : "[uv]an", 'R'),
                ("[uv]e", 'T'), ("uai", 'Y'), ("uo", 'O'), ("[uv]n", 'P'),
                ("i?ong", 'S'), ("[iu]ang", 'D'), ("ian", 'M'), ("iao", 'C'),
                ("ie", 'X'), ("ui", 'V'), ("in", 'N')
            }) Rule($"xform/{final}{end}/{key}/");
            foreach (var (final, key) in new[]
            {
                ("eng", 'G'), ("en", 'F'), ("ang", 'H'), ("an", 'J'),
                ("ao", 'K'), ("ai", 'L'), ("ei", 'Z'), ("ou", 'B')
            }) Rule($"xform/(.){final}{end}/$1{key}/");
            Rule($"xform/ing{end}/{(microsoft ? ';' : 'Y')}/");
            if (microsoft)
            {
                Rule($"xform/v{end}/Y/");
                Rule($"derive/T{end}/V/");
            }
            Rule("xlit/QWRTYUIOPSDFGHMJCKLZXVBN/qwrtyuiopsdfghmjcklzxvbn/");
        }

        string doublePreedit = fullPinyin ? "" : "\n    - lua_filter@*ramrempad_pinyin*preedit";
        bool semicolonFinal = RimeLab.UsesSemicolonFinal(id);
        string keys = semicolonFinal ? "abcdefghijklmnopqrstuvwxyz;" : "abcdefghijklmnopqrstuvwxyz";
        char shapeTrigger = semicolonFinal ? '`' : ';';
        return $$"""
            schema:
              schema_id: {{id}}
              name: {{name}}
              version: "1.0"
            switches:
              - {name: ascii_mode, reset: 0}
              - {name: emoji_suggestion, reset: 1}
              - {name: full_shape, reset: 0}
              - {name: transcription, reset: 0}
              - {name: ascii_punct, reset: 0}
              - {name: ramrempad_no_shape_codes, reset: 1}
            engine:
              processors:
                - lua_processor@*codeLengthLimit_processor
                - ascii_composer
                - recognizer
                - lua_processor@*ramrempad_pinyin*tone
                - key_binder
                - speller
                - punctuator
                - selector
                - navigator
                - express_editor
              segmentors: [ascii_segmentor, matcher, abc_segmentor, punct_segmentor, fallback_segmentor]
              translators: [punct_translator, script_translator]
              filters:{{doublePreedit}}
                - lua_filter@*ramrempad_learning*filter
                - simplifier@emoji_suggestion
                - lua_filter@*ramrempad_learning*shape_choices
                - simplifier@transcription_cc
                - lua_filter@*auxCode_filter@flypy_full
                - uniquifier
                - lua_filter@*ramrempad_learning*rear_choices
            ramrempad_full_pinyin: {{(fullPinyin ? "true" : "false")}}
            aux_code:
              trigger_word: "{{shapeTrigger}}"
              show_aux_notice: trigger
            codeLengthLimit_processor: 256
            emoji_suggestion:
              opencc_config: emoji.json
              option_name: emoji_suggestion
              tips: all
              inherit_comment: false
            transcription_cc:
              opencc_config: s2t.json
              option_name: transcription
              tips: none
            translator:
              dictionary: rime_mint
              prism: {{id}}
              contextual_suggestions: true
              max_homophones: 7
              max_homographs: 7
              enable_user_dict: true
              enable_completion: false
              enable_word_completion: false
              spelling_hints: 256
              always_show_comments: true
            speller:
              alphabet: "{{keys}}{{shapeTrigger}}7890"
              initials: "abcdefghijklmnopqrstuvwxyz"
              delimiter: " '"
              algebra:
            {{algebra.ToString().TrimEnd()}}
            punctuator:
              import_preset: default
              half_shape:
                ",": {commit: "，"}
                ".": {commit: "。"}
              full_shape:
                ",": {commit: "，"}
                ".": {commit: "。"}
            recognizer:
              import_preset: default
            key_binder:
              bindings:
                - {accept: Control+Shift+E, toggle: emoji_suggestion, when: always}
                - {accept: Control+Shift+1, toggle: transcription, when: has_menu}
            menu:
              page_size: 6
            """;
    }

    private static void AddLayoutRules(DoublePinyinLayout layout, Action<string> rule)
    {
        const string end = "(?=[7890]?$)";
        rule($"xform/^ng{end}/eng/");
        rule($"derive/^([jqxy])u{end}/$1v/");
        rule($"xform/^zh/{char.ToUpperInvariant(layout.RetroflexKeys[0])}/");
        rule($"xform/^ch/{char.ToUpperInvariant(layout.RetroflexKeys[1])}/");
        rule($"xform/^sh/{char.ToUpperInvariant(layout.RetroflexKeys[2])}/");

        if (layout.ZeroInitial == '\0')
        {
            // Pinyin Jiajia uses the first vowel and also accepts the Rime O-prefixed spelling.
            rule("derive/^([aoe])/O$1/");
            rule("xform/^([aoe])/$1$1/");
        }
        else rule($"xform/^([aoe])/{char.ToUpperInvariant(layout.ZeroInitial)}$1/");

        // Replace a whole final after the initial, using uppercase keys until all mappings are applied.
        foreach (var (finals, key) in layout.FinalKeys)
            rule($"xform/^([a-zA-Z])(?:{finals}){end}/$1{char.ToUpperInvariant(key)}/");
        rule("xlit/ABCDEFGHIJKLMNOPQRSTUVWXYZ/abcdefghijklmnopqrstuvwxyz/");
    }
}
