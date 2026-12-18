using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed record DraftInputOptions(bool ToneKeys = true, bool ShapeCodes = true, bool InlineShapeCodes = true,
        string ToneTriggers = RimeLab.DefaultToneTriggers, string RearShapeTrigger = null,
        string InlineShapeTrigger = RimeLab.DefaultInlineAuxiliaryTrigger);
    private Dictionary<string, DraftInputOptions> draftInputOptions = new(StringComparer.Ordinal);

    private static DraftInputOptions InputOptionsFor(Dictionary<string, DraftInputOptions> options, string scheme)
    {
        var selected = options?.GetValueOrDefault(scheme) ?? new DraftInputOptions(ShapeCodes: scheme == RimeLab.XiaoheSchema);
        return selected with
        {
            ShapeCodes = selected.ShapeCodes && RimeLab.SupportsAuxiliaryShape(scheme),
            InlineShapeCodes = selected.InlineShapeCodes && scheme == RimeLab.XiaoheSchema,
            RearShapeTrigger = selected.RearShapeTrigger ?? RimeLab.AuxiliaryShapeTrigger(scheme).ToString()
        };
    }

    private static string DraftInputOptionsError(DraftInputOptions options, string scheme, bool hasShapeTable = true)
    {
        if (options.ToneTriggers is not { Length: 4 } || options.ToneTriggers.Distinct().Count() != 4 ||
            options.ToneTriggers.Any(key => !RimeLab.DefaultToneTriggers.Contains(key) && !CanUseSymbol(key)))
            return "按一至四声填写 4 个不同的可用按键。";
        if (RimeLab.SupportsAuxiliaryShape(scheme) &&
            (options.RearShapeTrigger is not { Length: 1 } || !CanUseSymbol(options.RearShapeTrigger[0])))
            return "后辅筛入口须为一个可用标点键。";
        if (scheme == RimeLab.XiaoheSchema &&
            (options.InlineShapeTrigger is not { Length: 1 } || !CanUseSymbol(options.InlineShapeTrigger[0])))
            return "间接辅入口须为一个可用标点键。";

        string active = (options.ToneKeys ? options.ToneTriggers : "") +
            (hasShapeTable && options.ShapeCodes ? options.RearShapeTrigger : "") +
            (hasShapeTable && options.InlineShapeCodes ? options.InlineShapeTrigger : "");
        return active.Distinct().Count() == active.Length ? null : "已启用的输入功能不能共用按键。";

        bool CanUseSymbol(char key) => key is >= '!' and <= '~' && !char.IsAsciiLetterOrDigit(key) &&
            key is not ('.' or ',' or '!' or '?' or '\'' or '@') && !(key == ';' && RimeLab.UsesSemicolonFinal(scheme)) &&
            !(scheme == RimeLab.XiaoheSchema && key is ('[' or ']'));
    }

    private static void ValidateDraftInputOptions(Dictionary<string, DraftInputOptions> options, bool hasShapeTable)
    {
        foreach (var (scheme, name) in RimeLab.InputSchemes)
            if (options?.ContainsKey(scheme) == true &&
                DraftInputOptionsError(InputOptionsFor(options, scheme), scheme, hasShapeTable) is { } error)
                throw new InvalidOperationException(name + " · " + error);
    }

    private bool DraftInputOptionsChanged(Dictionary<string, DraftInputOptions> options, string scheme) =>
        InputOptionsFor(options, scheme) != InputOptionsFor(draftInputOptions, scheme);

    private void ApplyDraftInputOptions(Dictionary<string, DraftInputOptions> options)
    {
        draftInputOptions = options == null
            ? new Dictionary<string, DraftInputOptions>(StringComparer.Ordinal)
            : new Dictionary<string, DraftInputOptions>(options, StringComparer.Ordinal);
        foreach (var (scheme, _) in RimeLab.InputSchemes)
        {
            if (!draftInputOptions.ContainsKey(scheme)) continue;
            var stored = InputOptionsFor(draftInputOptions, scheme);
            if (DraftInputOptionsError(stored, scheme, lab.HasShapeTable) == null) continue;
            draftInputOptions[scheme] = stored with
            {
                ToneTriggers = RimeLab.DefaultToneTriggers,
                RearShapeTrigger = RimeLab.AuxiliaryShapeTrigger(scheme).ToString(),
                InlineShapeTrigger = RimeLab.DefaultInlineAuxiliaryTrigger
            };
        }
        var selected = InputOptionsFor(draftInputOptions, lab.CurrentInputScheme);
        lab.SetDraftInputOptions(selected.ToneKeys, selected.ShapeCodes, selected.InlineShapeCodes,
            selected.ToneTriggers, selected.RearShapeTrigger, selected.InlineShapeTrigger);
    }

    private sealed class DraftShapeTableEditor : TableLayoutPanel
    {
        // A null edit preserves the current table. Only an explicit removal stages an empty array.
        public byte[] PendingChange { get; private set; }
        public bool HasTable { get; private set; }
        public event Action AvailabilityChanged;

        public DraftShapeTableEditor(RimeLab lab, Func<int, int> px)
        {
            Dock = DockStyle.Top;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = new Padding(0, 0, 0, px(5));
            ColumnCount = 3;
            RowCount = 2;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 0));
            RowStyles.Add(new RowStyle(SizeType.Absolute, px(28)));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var status = new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Margin = Padding.Empty
            };
            var import = new DraftSettingsButton
            {
                VisualStyle = DraftSettingsButtonStyle.Outline, Dock = DockStyle.Fill, Margin = Padding.Empty
            };
            var remove = new DraftSettingsButton { Dock = DockStyle.Fill, Margin = Padding.Empty };
            var detail = new Label
            {
                Dock = DockStyle.Top, AutoSize = true, Visible = false, ForeColor = TrialDocumentEditor.SecondaryInk,
                Margin = new Padding(0, px(4), 0, 0), UseMnemonic = false
            };
            Controls.Add(status, 0, 0);
            Controls.Add(import, 1, 0);
            Controls.Add(remove, 2, 0);
            Controls.Add(detail, 0, 1);
            SetColumnSpan(detail, 3);
            detail.TextChanged += (_, _) => detail.Visible = detail.Text.Length != 0;

            int originalCount = lab.ShapeTableCount;
            UpdateTable(null, originalCount);
            import.Click += (_, _) =>
            {
                using var picker = new OpenFileDialog
                {
                    Title = "选择个人形码表", Filter = "UTF-8 形码表 (*.txt)|*.txt|所有文件 (*.*)|*.*",
                    CheckFileExists = true, RestoreDirectory = true
                };
                if (picker.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    byte[] data = RimeLab.ParseShapeTable(picker.FileName, out int count);
                    UpdateTable(data, count);
                }
                catch (InvalidOperationException error) { detail.Text = error.Message; }
                catch (Exception error) when (IsFileError(error)) { detail.Text = "无法读取码表，请检查文件及 UTF-8 编码。"; }
            };
            remove.Click += (_, _) =>
            {
                if (PendingChange == null) UpdateTable(Array.Empty<byte>(), 0);
                else UpdateTable(null, originalCount);
            };

            void UpdateTable(byte[] change, int count)
            {
                PendingChange = change;
                HasTable = count > 0;
                status.Text = HasTable ? $"个人形码表 · {count:N0} 字" : "个人形码表 · 未导入";
                import.Text = HasTable ? "更换…" : "导入…";
                import.AccessibleName = HasTable ? "更换个人形码表" : "导入个人形码表";
                remove.Text = change == null ? "移除" : "撤销";
                remove.AccessibleName = change == null ? "移除个人形码表" : "撤销码表更改";
                remove.Enabled = HasTable || change != null;
                remove.Visible = remove.Enabled;
                ColumnStyles[1].Width = remove.Enabled ? 25 : 46;
                ColumnStyles[2].Width = remove.Enabled ? 21 : 0;
                detail.Text = change != null ? "保存并重启后生效" : lab.ShapeTableRestartRequired ? "重启后生效" : "";
                AvailabilityChanged?.Invoke();
            }
        }
    }

    private (Control Surface, Dictionary<string, DraftInputOptions> Values) AddDraftInputOptions(
        DraftSettingsChoice schemeChoice, (string Id, string Name)[] choices, DraftShapeTableEditor table, Func<int, int> px)
    {
        var values = new Dictionary<string, DraftInputOptions>(draftInputOptions, StringComparer.Ordinal);
        var settings = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, RowCount = 3, Margin = Padding.Empty
        };
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        settings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        var tone = AddOption("声调键", "声调键，按一至四声填写", 0, 4);
        var shape = AddOption("后辅筛", "后辅筛入口键", 1, 1);
        var inline = AddOption("间接辅", "间接辅入口键", 2, 1);

        string scheme = null;
        void ChangeScheme()
        {
            scheme = null;
            if (schemeChoice.SelectedIndex < 0) return;
            string next = choices[schemeChoice.SelectedIndex].Id;
            var options = InputOptionsFor(values, next);
            SetOption(tone, options.ToneKeys, options.ToneTriggers, supported: true);
            SetOption(shape, options.ShapeCodes, options.RearShapeTrigger, table.HasTable && RimeLab.SupportsAuxiliaryShape(next));
            SetOption(inline, options.InlineShapeCodes, options.InlineShapeTrigger, table.HasTable && next == RimeLab.XiaoheSchema);
            scheme = next;
        }

        void UpdateOptions()
        {
            if (scheme == null) return;
            var previous = InputOptionsFor(values, scheme);
            values[scheme] = new DraftInputOptions(tone.Switch.Checked,
                shape.Switch.Enabled ? shape.Switch.Checked : previous.ShapeCodes,
                inline.Switch.Enabled ? inline.Switch.Checked : previous.InlineShapeCodes,
                tone.Keys.Text, shape.Keys.Text, inline.Keys.Text);
        }

        schemeChoice.SelectedIndexChanged += (_, _) => ChangeScheme();
        table.AvailabilityChanged += ChangeScheme;
        foreach (var option in new[] { tone, shape, inline })
        {
            option.Switch.CheckedChanged += (_, _) =>
            {
                option.Keys.Enabled = option.Switch.Enabled && option.Switch.Checked;
                UpdateOptions();
            };
            option.Keys.TextChanged += (_, _) => UpdateOptions();
        }
        ChangeScheme();
        return (settings, values);

        (DraftModelSwitch Switch, TextBox Keys) AddOption(string label, string keyLabel, int row, int length)
        {
            settings.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var toggle = new DraftModelSwitch
            {
                Text = label, AccessibleName = label, Anchor = AnchorStyles.Left, AutoSize = true,
                Cursor = Cursors.Hand, MinimumSize = new Size(px(106), px(26)), Margin = new Padding(0, 0, 0, px(5))
            };
            var triggers = new TextBox
            {
                Name = row switch { 0 => "toneKeys", 1 => "rearShapeKey", _ => "inlineShapeKey" },
                AccessibleName = keyLabel, MaxLength = length, TextAlign = HorizontalAlignment.Center,
                ImeMode = ImeMode.Disable
            };
            var field = DraftFieldSurface(triggers, height: 27);
            field.Margin = new Padding(0, 0, 0, px(5));
            settings.Controls.Add(toggle, 0, row);
            settings.Controls.Add(field, 1, row);
            return (toggle, triggers);
        }

        static void SetOption((DraftModelSwitch Switch, TextBox Keys) controls, bool enabled, string keys, bool supported)
        {
            controls.Switch.Enabled = supported;
            controls.Switch.Checked = supported && enabled;
            controls.Keys.Enabled = supported && enabled;
            controls.Keys.Text = keys;
        }
    }

    private void VerifyDraftInputOptions(Action<bool, string> require)
    {
        string originalScheme = lab.CurrentInputScheme;
        var originalOptions = draftInputOptions;
        var configured = new Dictionary<string, DraftInputOptions>
        {
            [RimeLab.XiaoheSchema] = new DraftInputOptions(false, false),
            [RimeLab.FullPinyinSchema] = new DraftInputOptions(false, false)
        };
        try
        {
            require(lab.SelectInputScheme(RimeLab.XiaoheSchema), "声调和形码验收无法切入小鹤双拼");
            ApplyDraftInputOptions(configured);
            PressLetters("wq");
            lab.Press('7');
            require(lab.GetOption("ramrempad_no_tone_keys") && !lab.Input().Contains('7'),
                "关闭小鹤声调仍会把数字当成声调");
            lab.Clear();
            lab.TakeCommit();
            PressLetters("wo");
            string candidate = lab.Candidates()[lab.HighlightedIndex()];
            require(lab.Press(';') && lab.TakeCommit() == candidate + "；" && lab.Input() == "",
                "关闭小鹤辅助形码时分号未按标点上屏");

            require(lab.SelectInputScheme(RimeLab.FullPinyinSchema), "声调验收无法切入全拼");
            ApplyDraftInputOptions(configured);
            PressLetters("shi");
            lab.Press('9');
            require(lab.GetOption("ramrempad_no_tone_keys") && !lab.Input().Contains('9'),
                "关闭全拼声调仍会把数字当成声调");
            lab.Clear();
            lab.TakeCommit();

            require(lab.SelectInputScheme(RimeLab.SogouSchema), "声调验收无法切入搜狗双拼");
            ApplyDraftInputOptions(configured);
            PressLetters("m;8");
            require(lab.Input() == "m;8" && lab.Press(' ') && lab.TakeCommit().Length != 0,
                "另一双拼的声调默认值或分号韵母受到其他方案设置影响");

            require(lab.SelectInputScheme(RimeLab.XiaoheSchema), "形码验收无法切回小鹤双拼");
            ApplyDraftInputOptions(null);
            VerifyShapeTableSettings(require);
            PressLetters("xkma9;qa.");
            require(lab.TakeCommit() == "形码。", "默认形码和声调组合未能上屏");

            var older = JsonSerializer.Deserialize<DraftInputOptions>("{\"ToneKeys\":false,\"ShapeCodes\":false}");
            require(!older.ToneKeys && !older.ShapeCodes && older.InlineShapeCodes &&
                older.ToneTriggers == RimeLab.DefaultToneTriggers && older.InlineShapeTrigger == RimeLab.DefaultInlineAuxiliaryTrigger,
                "旧版输入设置丢失原开关或新增的默认键位");
            var remapped = new DraftInputOptions(ShapeCodes: false, ToneTriggers: "78:0", RearShapeTrigger: "=", InlineShapeTrigger: "-");
            require(DraftInputOptionsError(remapped, RimeLab.XiaoheSchema) == null &&
                DraftInputOptionsError(remapped with { ToneTriggers = "7891" }, RimeLab.XiaoheSchema) != null &&
                DraftInputOptionsError(remapped with { ToneTriggers = "78]0" }, RimeLab.XiaoheSchema) != null &&
                DraftInputOptionsError(remapped with { ToneTriggers = "78@0" }, RimeLab.XiaoheSchema) != null &&
                DraftInputOptionsError(remapped with { ShapeCodes = true, RearShapeTrigger = "-" }, RimeLab.XiaoheSchema) != null,
                "自定义输入键没有正确检查独立开关或按键冲突");
            ApplyDraftInputOptions(new Dictionary<string, DraftInputOptions> { [RimeLab.XiaoheSchema] = remapped });
            PressLetters("wh-q:b");
            require(lab.Input() == "wh9/qb" && lab.Candidates().FirstOrDefault() == "网" && lab.Press(' ') &&
                lab.TakeCommit() == "网" && lab.Input().Length == 0, "自定义间接辅和声调没有写入相同的规范键序");

            ApplyDraftInputOptions(new Dictionary<string, DraftInputOptions>
            {
                [RimeLab.XiaoheSchema] = remapped with { ShapeCodes = true, InlineShapeCodes = false }
            });
            require(lab.AuxiliaryShapeEnabled && !lab.InlineAuxiliaryShapeEnabled, "后辅筛和间接辅不能独立开启");
            PressLetters("ve=qc.");
            require(lab.TakeCommit() == "这。" && lab.Input().Length == 0, "只启用后辅筛时自定义入口未生效");
            ApplyDraftInputOptions(null);

            VerifyDraftSupplementBackspace(require);
            VerifyShapeHints(require);
            VerifyShapeOnOtherSchemes(require);
        }
        finally
        {
            DraftEditor.DocumentText = "";
            lab.Clear();
            lab.TakeCommit();
            lab.SelectInputScheme(originalScheme);
            ApplyDraftInputOptions(originalOptions);
            RefreshComposition();
        }

        void PressLetters(string keys)
        {
            foreach (char key in keys) require(lab.Press(key), "验收输入键未被识别 · " + key);
        }
    }

    private void VerifyShapeTableSettings(Action<bool, string> require)
    {
        using var table = new DraftShapeTableEditor(lab, DraftPopupPixels);
        using var scheme = new DraftSettingsChoice(this, cloud: false);
        scheme.SetOptions(new[] { "小鹤双拼" }, 0);
        var options = AddDraftInputOptions(scheme, new[] { (RimeLab.XiaoheSchema, "小鹤双拼") }, table, DraftPopupPixels);
        using var surface = options.Surface;
        var switches = surface.Controls.OfType<DraftModelSwitch>().ToArray();
        var tone = switches.Single(toggle => toggle.Text.StartsWith("声调", StringComparison.Ordinal));
        var shapes = switches.Where(toggle => toggle != tone).ToArray();
        var remove = table.Controls.OfType<DraftSettingsButton>().Single(button => button.AccessibleName == "移除个人形码表");
        require(shapes.Length == 2 && shapes.All(toggle => toggle.Enabled && toggle.Checked), "个人形码表未启用小鹤辅码设置");
        remove.PerformClick();
        require(table.PendingChange is { Length: 0 } && shapes.All(toggle => !toggle.Enabled && !toggle.Checked) &&
            lab.HasShapeTable && !lab.ShapeTableRestartRequired, "待移除形码表时错误修改了已保存的码表或未禁用辅码");
        tone.Checked = false;
        remove.PerformClick();
        require(table.PendingChange == null && !tone.Checked && shapes.All(toggle => toggle.Enabled && toggle.Checked) &&
            !lab.ShapeTableRestartRequired, "撤销码表移除时丢失了独立设置或改动了码表");
    }

    private void SelectDraftTestPrefix(string keys, string prefix, Action<bool, string> require)
    {
        CancelComposition();
        DraftEditor.DocumentText = "";
        foreach (char key in keys) require(DispatchEditorCharacter(key), "无法输入分段选词键序");
        for (int page = 0; page < 12 && !nativeCandidates.Contains(prefix); page++)
            if (!SendNavigation(PageDownKey)) break;
        int index = Array.IndexOf(nativeCandidates, prefix);
        require(index >= 0, "分段选词找不到首字 · " + keys);
        Choose((prefix, index), TrialDraftSession.Selection.Number);
        require(selectedPreeditPrefix == prefix, "分段选词没有保留首字");
    }

    private void VerifyDraftSupplementBackspace(Action<bool, string> require)
    {
        void CheckBackspace(string keys, string expected)
        {
            string prefix = selectedPreeditPrefix;
            foreach (char key in keys) require(DispatchEditorCharacter(key), "补码未被接收 · " + keys);
            require(SendNavigation(BackSpace) && lab.Input() == expected &&
                selectedPreeditPrefix == prefix && draft.Text.Length == 0,
                "补码后退格没有保留已选前缀和剩余拼音 · " + keys);
        }

        SelectDraftTestPrefix("xkma", "形", require);
        require(SendNavigation(BackSpace) && lab.Input() == "xkma" && selectedPreeditPrefix.Length == 0,
            "未补码时退格应撤回刚才的选择");
        foreach (string suffix in new[] { "9", "/", ";" })
        {
            SelectDraftTestPrefix("xkma", "形", require);
            CheckBackspace(suffix, "xkma");
        }
        SelectDraftTestPrefix("xkma", "形", require);
        CheckBackspace("/q9", "xkma/q");
        CheckBackspace("", "xkma/");
        CheckBackspace("", "xkma");
        SelectDraftTestPrefix("gsxkma", "公", require);
        require(SendNavigation(TabKey) && !lab.CaretAtEnd(), "无法进入待选串中间补码");
        CheckBackspace("8", "gsxkma");
        CancelComposition();
        require(lab.SelectInputScheme(RimeLab.FullPinyinSchema), "无法切换全拼检查退格");
        ApplyDraftInputOptions(null);
        SelectDraftTestPrefix("gongyi", "公", require);
        CheckBackspace("0", "gongyi");
        CancelComposition();
        require(lab.SelectInputScheme(RimeLab.XiaoheSchema), "退格验收后无法恢复小鹤");
        ApplyDraftInputOptions(null);
    }

    private void VerifyShapeHints(Action<bool, string> require)
    {
        require(lab.AuxiliaryShapeCode("这") == "qc" && lab.AuxiliaryShapeCode("着") == "qd" &&
            lab.AuxiliaryShapeCode("者") == "qe" && lab.AuxiliaryShapeCode("遮") == "qf",
            "单字辅码与实际筛选的码表不一致");
        DraftEditor.DocumentText = "";
        DraftEditor.RestoreViewport(Point.Empty);
        // A preceding window test can leave this form deactivated on an
        // isolated desktop. The popup is only visible in an active window.
        if (compositionHidden) OnActivated(EventArgs.Empty);
        foreach (char key in "veyh") require(DispatchEditorCharacter(key), "无法输入辅码候选验收词");
        int single = CandidateEntries().FindIndex(item => item.Text == "这");
        require(popup.IsShowing, "辅码验收未显示候选框");
        require(single >= 0, "辅码验收缺少单字候选");
        require(popup.ShapeHintAt(single) == null, "只输入拼音时显示了辅码");

        require(DispatchEditorCharacter(';'), "无法进入辅码筛选");
        var choices = CandidateEntries();
        int word = choices.FindIndex(item => item.Text == "这样");
        single = choices.FindIndex(item => item.Text == "这");
        require(popup.IsShowing && word >= 0 && single >= 0 && popup.ShapeHintAt(word) == null && popup.ShapeHintAt(single) == "qc",
            "进入辅码筛选后，候选框没有只给单字显示辅码");
        require(SendNavigation(BackSpace), "无法退掉辅码入口");
        single = CandidateEntries().FindIndex(item => item.Text == "这");
        require(lab.Input() == "veyh" && single >= 0 && popup.ShapeHintAt(single) == null, "退掉辅码入口后仍显示辅码");

        CancelComposition();
        foreach (char key in "xkma/q") require(DispatchEditorCharacter(key), "无法输入词内间接辅");
        int phrase = CandidateEntries().FindIndex(item => item.Text == "形码");
        require(phrase >= 0 && popup.ShapeHintAt(phrase) == "qa" &&
            RimeLab.InlineShapeSlot("ve/qcxkma9/q") == 2 && RimeLab.InlineShapeSlot("xkma/q9") == 1 &&
            RimeLab.InlineShapeSlot("xkma/qave") == -1 && lab.InlineShapeHint("𠀀码", 1) == "qa",
            "间接辅未按斜杠所在音节提供单字完整形码");
        Choose(CandidateEntries()[phrase], TrialDraftSession.Selection.Pointer);
        require(draft.Text == "形码" && lab.Input().Length == 0, "词组带入了间接辅提示");

        foreach (var (keys, prefix, remaining) in new[]
        {
            ("xkma", "形", "码"), ("gs7ma", "公", "码"), ("gsxkma", "公", "形码")
        })
        {
            SelectDraftTestPrefix(keys, prefix, require);
            require(DispatchEditorCharacter('/') && DispatchEditorCharacter('q') &&
                selectedPreeditPrefix == prefix && lab.Input() == keys + "/q", "分段选词后间接辅丢失前缀 · " + keys);
            var pending = CandidateEntries();
            int match = pending.FindIndex(item => item.Text == remaining);
            require(match >= 0 && popup.ShapeHintAt(match) == "qa", "分段选词后间接辅未对准剩余音节 · " + keys);
            Choose(pending[match], TrialDraftSession.Selection.Pointer);
            require(draft.Text == prefix + remaining && lab.Input().Length == 0, "分段选择间接辅候选上屏错误 · " + keys);
        }

        DraftEditor.DocumentText = "";
        foreach (char key in "ve;qc") require(DispatchEditorCharacter(key), "无法输入单字辅筛验收键序");
        Choose(CandidateEntries().First(item => item.Text == "这"), TrialDraftSession.Selection.Pointer);
        require(draft.Text == "这" && lab.Input().Length == 0, "选择带辅码的单字时带入了标注");

        ApplyDraftInputOptions(new Dictionary<string, DraftInputOptions>
        {
            [RimeLab.XiaoheSchema] = new DraftInputOptions(ShapeCodes: false)
        });
        foreach (char key in "ve") require(DispatchEditorCharacter(key), "关闭形码后无法输入候选");
        single = CandidateEntries().FindIndex(item => item.Text == "这");
        require(single >= 0 && popup.ShapeHintAt(single) == null, "关闭形码后候选仍显示辅码");
        CancelComposition();
    }

    private void VerifyShapeOnOtherSchemes(Action<bool, string> require)
    {
        foreach (var (scheme, keys, text, reading) in new[]
        {
            (RimeLab.FullPinyinSchema, "zhe;qc", "这", "zhe"),
            (RimeLab.SogouSchema, "m;8`qg", "明", "ming2")
        })
        {
            require(lab.SelectInputScheme(scheme), "形码验收无法切换输入方案");
            ApplyDraftInputOptions(new Dictionary<string, DraftInputOptions> { [scheme] = new(ShapeCodes: true) });
            DraftEditor.DocumentText = "";
            int trigger = RimeLab.AuxiliaryShapeStart(keys, scheme);
            foreach (char key in keys[..trigger]) require(DispatchEditorCharacter(key), "无法输入辅筛前的拼音：" + keys);
            int candidateCount = CandidateEntries().Count;
            require(popup.IsShowing && candidateCount > 0 &&
                Enumerable.Range(0, candidateCount).All(index => popup.ShapeHintAt(index) == null),
                "尚未输入入口键就显示了辅码：" + keys);
            foreach (char key in keys[trigger..]) require(DispatchEditorCharacter(key), "形码键序没有进入当前输入方案：" + keys);
            require(popup.ShapeHintAt(0) == keys[(trigger + 1)..], "输入入口键和辅码后没有显示单字辅码：" + keys);
            require(lab.Candidates().FirstOrDefault() == text && DispatchEditorCharacter('.') && draft.Text == text + "。",
                "辅码筛选或标点上屏失败：" + keys);
            var code = draft.CodesFor(0, text.Length).SingleOrDefault();
            require(code?.Keys == keys && code.Choice.HasFlag(TrialDraftSession.Selection.Shape) &&
                lab.CloudPinyin(code.Keys, scheme, code.Pinyin) == reading, "形码上屏丢失了拼音、声调或形码线索：" + keys);
        }
    }
}
