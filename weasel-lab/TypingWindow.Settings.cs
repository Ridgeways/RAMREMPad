using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed record DraftPreferences(string InputScheme = RimeLab.XiaoheSchema, bool VerticalCandidates = true,
        DraftThemeSettings Theme = null, int UiZoom = DraftZoomDefault, double? NavigationFraction = null, bool AutoSave = true,
        Keys CloudReviewShortcut = DefaultCloudReviewShortcut, Keys CloudUndoShortcut = DefaultCloudUndoShortcut,
        Dictionary<string, DraftInputOptions> InputOptions = null, DraftWindowPlacement WindowPlacement = null,
        Keys? CloudApplyShortcut = null, bool ReopenFiles = true, bool CheckUpdates = true,
        Keys CommitReviewShortcut = DefaultCommitReviewShortcut, bool SkipSingleTaskMarker = true,
        string QuickParagraphStyle = DefaultQuickParagraphStyle);

    private string draftPreferencesPath;
    private Timer draftLayoutSaveTimer;
    private bool showingDraftSettings;
    private bool draftAutoSaveEnabled = true;
    private bool DraftAutoSaveEnabled
    {
        get => draftAutoSaveEnabled;
        set
        {
            if (value == draftAutoSaveEnabled) return;
            draftAutoSaveEnabled = value;
            if (value && draftTabs.Exists(tab => tab.Path != null && tab.Session.Text != tab.SavedText))
                QueueDraftSave();
        }
    }
    private bool DraftReopenFiles { get; set; } = true;
    private bool DraftCheckUpdates { get; set; } = true;
    private bool DraftUsesXiaohe => lab.CurrentInputScheme == RimeLab.XiaoheSchema;

    private void ApplyDraftWritingPreferences(DraftPreferences preferences)
    {
        draftReviewKey.Cancel();
        draftCommitReviewShortcut = CommitReviewShortcutError(preferences.CommitReviewShortcut, draftCloudReviewShortcut,
            draftCloudUndoShortcut, draftCloudApplyShortcut) == null ? preferences.CommitReviewShortcut : Keys.None;
        skipSingleTaskMarker = preferences.SkipSingleTaskMarker;
        quickParagraphStyle = Array.Exists(QuickParagraphStyles, item => item.Marker == preferences.QuickParagraphStyle)
            ? preferences.QuickParagraphStyle : DefaultQuickParagraphStyle;
    }

    private void LoadDraftPreferences(bool includeLayout = true)
    {
        var preferences = new DraftPreferences();
        try
        {
            if (draftPreferencesPath != null && File.Exists(draftPreferencesPath))
                preferences = JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(draftPreferencesPath)) ?? preferences;
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            SetDraftStatus("无法读取 RAMREMPad 设置");
        }

        if (!draftWindowPlacementInitialized)
            draftWindowPlacement = savedDraftWindowPlacement = preferences.WindowPlacement;
        DraftAutoSaveEnabled = preferences.AutoSave;
        DraftReopenFiles = preferences.ReopenFiles;
        DraftCheckUpdates = preferences.CheckUpdates;
        Keys reviewShortcut = preferences.CloudReviewShortcut;
        Keys undoShortcut = preferences.CloudUndoShortcut;
        if (reviewShortcut == undoShortcut || CloudShortcutError(reviewShortcut) != null || CloudShortcutError(undoShortcut) != null)
        {
            reviewShortcut = DefaultCloudReviewShortcut;
            undoShortcut = DefaultCloudUndoShortcut;
        }
        Keys? applyShortcut = preferences.CloudApplyShortcut;
        if (applyShortcut.HasValue && CloudShortcutError(reviewShortcut, undoShortcut, applyShortcut.Value) != null)
            applyShortcut = null;
        ApplyDraftCloudShortcuts(reviewShortcut, undoShortcut, applyShortcut);
        ApplyDraftWritingPreferences(preferences);
        string scheme = lab.HasInputScheme(preferences.InputScheme) ? preferences.InputScheme : RimeLab.XiaoheSchema;
        bool schemeChanged = lab.CurrentInputScheme != scheme || DraftInputOptionsChanged(preferences.InputOptions, scheme);
        if (!lab.SelectInputScheme(scheme)) SetDraftStatus("无法加载已保存的输入方案");
        ApplyDraftInputOptions(preferences.InputOptions);
        ApplyDraftPreferences(preferences.VerticalCandidates, optionalDraftModel && schemeChanged);
        ApplyDraftTheme(preferences.Theme ?? DraftThemeSettings.Default);
        if (!includeLayout) return;
        SetDraftUiZoom(preferences.UiZoom, persist: false);
        draftChrome.NavigationFraction = preferences.NavigationFraction;
    }

    private Keys ValidateDraftPreferences(DraftPreferences preferences, byte[] shapeTableChange)
    {
        if (preferences.Theme != null && !preferences.Theme.TryGetColors(out _, out _, out _))
            throw new InvalidOperationException("请选择有效的主题颜色。");
        Keys applyShortcut = preferences.CloudApplyShortcut ??
            AvailableCloudApplyShortcut(preferences.CloudReviewShortcut, preferences.CloudUndoShortcut);
        if (CloudShortcutError(preferences.CloudReviewShortcut, preferences.CloudUndoShortcut, applyShortcut) is { } shortcutError)
            throw new InvalidOperationException(shortcutError);
        if (CommitReviewShortcutError(preferences.CommitReviewShortcut, preferences.CloudReviewShortcut,
            preferences.CloudUndoShortcut, applyShortcut) is { } commitError)
            throw new InvalidOperationException(commitError);
        bool hasShapeTable = lab.HasShapeTable || (shapeTableChange?.Length ?? lab.ShapeTableCount) > 0;
        ValidateDraftInputOptions(preferences.InputOptions, hasShapeTable);
        if ((lab.CurrentInputScheme != preferences.InputScheme || DraftInputOptionsChanged(preferences.InputOptions, preferences.InputScheme)) &&
            (HasDraftInput || OtherDraftWindows.Any(window => window.HasDraftInput)))
            throw new InvalidOperationException("请先完成当前输入，再修改输入设置。");
        return applyShortcut;
    }

    private void SaveDraftPreferences(DraftPreferences preferences, byte[] shapeTableChange = null)
    {
        Keys applyShortcut = ValidateDraftPreferences(preferences, shapeTableChange);
        string previousScheme = lab.CurrentInputScheme;
        bool schemeChanged = previousScheme != preferences.InputScheme;
        bool inputChanged = DraftInputOptionsChanged(preferences.InputOptions, preferences.InputScheme);
        if (schemeChanged)
        {
            if (!lab.SelectInputScheme(preferences.InputScheme))
                throw new InvalidOperationException("当前输入方案无法加载。");
        }

        try
        {
            WriteDraftPreferences(preferences with
            {
                UiZoom = draftZoomPercent, NavigationFraction = draftChrome.NavigationFraction, CloudApplyShortcut = applyShortcut
            }, shapeTableChange);
        }
        catch (Exception error) when (IsFileError(error) || error is InvalidOperationException)
        {
            if (schemeChanged)
            {
                lab.SelectInputScheme(previousScheme);
                ApplyDraftInputOptions(draftInputOptions);
            }
            throw;
        }
        DraftAutoSaveEnabled = preferences.AutoSave;
        DraftReopenFiles = preferences.ReopenFiles;
        DraftCheckUpdates = preferences.CheckUpdates;
        if (!DraftCheckUpdates) CancelAutomaticUpdateCheck();
        if (!DraftReopenFiles) ClearClosedWindowFiles();
        ApplyDraftCloudShortcuts(preferences.CloudReviewShortcut, preferences.CloudUndoShortcut, applyShortcut);
        ApplyDraftWritingPreferences(preferences);
        ApplyDraftInputOptions(preferences.InputOptions);
        ApplyDraftPreferences(preferences.VerticalCandidates, schemeChanged || inputChanged);
        ApplyDraftTheme(preferences.Theme ?? DraftThemeSettings.Default);
        foreach (var window in OtherDraftWindows) window.LoadDraftPreferences(includeLayout: false);
        openTabs?.Save();
        SystemInputHost.Current?.SettingsChanged();
    }

    private void WriteDraftPreferences(DraftPreferences preferences, byte[] shapeTableChange = null)
    {
        if (draftPreferencesPath == null)
        {
            if (shapeTableChange != null) throw new InvalidOperationException("个人形码表需要本地用户目录。");
            return;
        }
        var saved = preferences with { WindowPlacement = draftWindowPlacement };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(saved);
        if (shapeTableChange == null)
            WriteDraftAtomically(draftPreferencesPath, json, DraftFileDigest(draftPreferencesPath));
        else
        {
            byte[] previous = File.Exists(draftPreferencesPath) ? File.ReadAllBytes(draftPreferencesPath) : null;
            WriteDraftAtomically(draftPreferencesPath, json, previous == null ? null : SHA256.HashData(previous));
            try { lab.SaveShapeTable(shapeTableChange); }
            catch
            {
                // Leave unrelated settings intact if the private table could not be committed.
                byte[] written = SHA256.HashData(json);
                if (previous != null) WriteDraftAtomically(draftPreferencesPath, previous, written);
                else if (SameDigest(DraftFileDigest(draftPreferencesPath), written)) File.Delete(draftPreferencesPath);
                throw;
            }
        }
        savedDraftWindowPlacement = saved.WindowPlacement;
    }

    private void QueueDraftLayoutSave()
    {
        if (draftPreferencesPath == null) return;
        if (draftLayoutSaveTimer == null)
        {
            draftLayoutSaveTimer = new Timer { Interval = 300 };
            draftLayoutSaveTimer.Tick += (_, _) =>
            {
                draftLayoutSaveTimer.Stop();
                SaveDraftLayout();
            };
        }
        draftLayoutSaveTimer.Stop();
        draftLayoutSaveTimer.Start();
    }

    private void SaveDraftLayout()
    {
        try
        {
            // An older window's resize/close must never undo a change saved in another window.
            var current = File.Exists(draftPreferencesPath)
                ? JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(draftPreferencesPath)) : null;
            current ??= new DraftPreferences(lab.CurrentInputScheme, popup.VerticalLayout, CurrentDraftTheme,
                AutoSave: DraftAutoSaveEnabled, CloudReviewShortcut: draftCloudReviewShortcut,
                CloudUndoShortcut: draftCloudUndoShortcut, InputOptions: draftInputOptions, CloudApplyShortcut: draftCloudApplyShortcut,
                ReopenFiles: DraftReopenFiles, CheckUpdates: DraftCheckUpdates,
                CommitReviewShortcut: draftCommitReviewShortcut, SkipSingleTaskMarker: skipSingleTaskMarker,
                QuickParagraphStyle: quickParagraphStyle);
            WriteDraftPreferences(current with { UiZoom = draftZoomPercent, NavigationFraction = draftChrome.NavigationFraction });
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException) { SetDraftStatus("无法保存界面布局"); }
    }

    private void FinishDraftLayoutSave()
    {
        bool pending = draftLayoutSaveTimer?.Enabled == true;
        draftLayoutSaveTimer?.Dispose();
        draftLayoutSaveTimer = null;
        if (pending || draftWindowPlacementInitialized && draftWindowPlacement != savedDraftWindowPlacement) SaveDraftLayout();
    }

    private void ApplyDraftPreferences(bool vertical, bool schemeChanged)
    {
        popup.VerticalLayout = vertical;
        if (schemeChanged) ChangeAutomaticMode();
    }

    private void VerifyDraftApplicationSettings(Action<bool, string> require)
    {
        var original = new DraftPreferences(lab.CurrentInputScheme, popup.VerticalLayout, CurrentDraftTheme,
            AutoSave: DraftAutoSaveEnabled, CloudReviewShortcut: draftCloudReviewShortcut, CloudUndoShortcut: draftCloudUndoShortcut,
            InputOptions: draftInputOptions, CloudApplyShortcut: draftCloudApplyShortcut, ReopenFiles: DraftReopenFiles,
            CheckUpdates: DraftCheckUpdates, CommitReviewShortcut: draftCommitReviewShortcut,
            SkipSingleTaskMarker: skipSingleTaskMarker, QuickParagraphStyle: quickParagraphStyle);
        var custom = new DraftThemeSettings("custom", "#FBF4E5", "#292722", "#206D59")
            { AutoSentenceColor = "#DE92E4", AutoBatchColor = "#B098EC" };
        foreach (var theme in new[] { DraftThemeSettings.Default, new DraftThemeSettings("warm"),
            new DraftThemeSettings("dark"), custom })
        {
            var palette = DraftPalette.FromSettings(theme);
            require(palette.SelectedInk == palette.Ink && palette.CloudSelectedInk == palette.Ink &&
                palette.CloudEmphasisInk == palette.Ink, "选中标签和改句建议应沿用主题文字色");
            require(palette.CloudPaper != palette.CloudSelected && palette.CloudSelected != palette.CloudEmphasis,
                "原文标记、建议气泡和悬停底色应能区分");
            require(palette.Footer.LocalSignal == DraftThemeSettings.RemBlue && palette.Footer.CloudSignal == palette.CloudSignal &&
                palette.LocalReviewSelected != palette.CloudSelected && palette.LocalReviewPaper != palette.CloudPaper,
                "底栏和手动改句须以蓝色标记本机、粉色标记云端");
            require(new[] { palette.CloudSelected, palette.LocalReviewSelected,
                palette.AutoSentenceSelected, palette.AutoBatchSelected }.Distinct().Count() == 4,
                "自动改句、自动批量校对、本地预测与手动改句的默认高亮需要能区分");
            require(palette.InkOnSignal(palette.CloudSignal) == (palette.IsDark ? palette.Paper : palette.Ink),
                "粉色主按钮应使用主题里的深色文字");
        }
        var oldTheme = JsonSerializer.Deserialize<DraftThemeSettings>("{\"Preset\":\"dark\"}");
        var oldPalette = DraftPalette.FromSettings(oldTheme);
        require(oldPalette.IsDark && oldPalette.AutoSentenceSignal == DraftThemeSettings.DefaultSentenceSignal &&
            oldPalette.AutoBatchSignal == DraftThemeSettings.DefaultBatchSignal, "旧主题应自动获得两种高亮默认色");
        var configured = new DraftPreferences("ramrempad_pinyin", false, custom, AutoSave: false,
            CloudReviewShortcut: Keys.Control | Keys.Shift | Keys.R, CloudUndoShortcut: Keys.F9, CloudApplyShortcut: Keys.F10,
            ReopenFiles: false, CheckUpdates: false, CommitReviewShortcut: Keys.RMenu,
            SkipSingleTaskMarker: false, QuickParagraphStyle: "> ");
        require(JsonSerializer.Deserialize<DraftPreferences>("{}")?.AutoSave == true,
            "旧设置缺少自动保存选项时未默认开启");
        var legacy = JsonSerializer.Deserialize<DraftPreferences>("{\"CloudUndoShortcut\":" + (int)Keys.F9 + "}");
        require(legacy.ReopenFiles, "旧设置应默认恢复上次窗口中的文件");
        require(legacy.CheckUpdates, "旧设置应默认检查正式版更新");
        require(legacy.CommitReviewShortcut == Keys.LMenu && legacy.SkipSingleTaskMarker &&
            legacy.QuickParagraphStyle == "- [ ] ", "旧设置未获得上屏改句和段落快捷操作的默认值");
        WriteDraftPreferences(legacy);
        LoadDraftPreferences();
        require(legacy.CloudApplyShortcut == null && draftCloudReviewShortcut == DefaultCloudReviewShortcut &&
            draftCloudUndoShortcut == Keys.F9 && draftCloudApplyShortcut == (Keys.Control | Keys.F9),
            "旧设置已占用 F9 时没有保留原快捷键并迁移应用建议键");
        require(AvailableCloudApplyShortcut(Keys.F9, Keys.Control | Keys.F9) == (Keys.Shift | Keys.F9) &&
            AvailableCloudApplyShortcut(DefaultCloudReviewShortcut, DefaultCloudUndoShortcut) == DefaultCloudApplyShortcut,
            "应用建议的默认快捷键或备用键不正确");
        SaveDraftPreferences(configured);
        require(lab.CurrentInputScheme == configured.InputScheme && !popup.VerticalLayout && CurrentDraftTheme == custom,
            "全拼、横排或自定义主题未生效");
        require(!DraftAutoSaveEnabled, "保存设置后自动保存开关未生效");
        require(!DraftReopenFiles, "保存后文件恢复开关未生效");
        require(openTabs?.Read() == null && !File.Exists(closedWindowPath), "关闭文件恢复后仍保留标签清单");

        SaveDraftLayout();
        DraftAutoSaveEnabled = true;
        DraftReopenFiles = true;
        DraftCheckUpdates = true;
        ApplyDraftCloudShortcuts(DefaultCloudReviewShortcut, DefaultCloudUndoShortcut);
        ApplyDraftWritingPreferences(legacy);
        lab.SelectInputScheme(RimeLab.XiaoheSchema);
        popup.VerticalLayout = true;
        ApplyDraftTheme(DraftThemeSettings.Default);
        LoadDraftPreferences();
        require(lab.CurrentInputScheme == configured.InputScheme && !popup.VerticalLayout && CurrentDraftTheme == custom,
            "重读设置没有恢复全拼、布局和自定义主题");
        require(!DraftAutoSaveEnabled, "界面布局保存或重读设置时丢失了自动保存开关");
        require(!DraftReopenFiles, "保存布局或重读设置时丢失了文件恢复开关");
        require(!DraftCheckUpdates, "保存布局或重读设置时丢失了更新检查开关");
        require(draftCommitReviewShortcut == Keys.RMenu && !skipSingleTaskMarker && quickParagraphStyle == "> " &&
            CommitReviewShortcutError(Keys.F10, Keys.F8, Keys.F9, Keys.F10) != null &&
            CommitReviewShortcutError(Keys.None, Keys.F8, Keys.F9, Keys.F10) == null,
            "改句备用键或段落设置未保存，或冲突检查不正确");
        var currentPalette = DraftPalette.Current;
        require(currentPalette.AutoSentenceSignal == Color.FromArgb(222, 146, 228) &&
            currentPalette.AutoBatchSignal == Color.FromArgb(176, 152, 236), "重读主题时丢失了自动修正的自定义颜色");
        using (var sample = new TrialDocumentEditor { DocumentText = "甲乙丙丁" })
        {
            _ = sample.Handle;
            var kinds = new[] { DraftReviewHighlight.Local, DraftReviewHighlight.AutoBatch,
                DraftReviewHighlight.AutoSentence, DraftReviewHighlight.Cloud };
            var marks = kinds.Select((kind, i) => (i, 1, kind));
            sample.SetReviewHighlights(marks, null);
            foreach (bool rendered in new[] { true, false })
            {
                if (sample.IsRendered != rendered) sample.ToggleRendering();
                for (int i = 0; i < kinds.Length; i++)
                {
                    sample.SetSourceSelection(i, 1);
                    require(sample.SelectionBackColor.ToArgb() == currentPalette.ReviewBackground(kinds[i]).ToArgb(),
                        "正文或源码中的修正高亮与主题预览不一致");
                }
            }
        }
        require(draftCloudReviewShortcut == configured.CloudReviewShortcut && draftCloudUndoShortcut == configured.CloudUndoShortcut &&
            draftCloudApplyShortcut == configured.CloudApplyShortcut &&
            draftCloudSwitch.AccessibleDescription.Contains("Ctrl+Shift+R") &&
            new Control[] { addDraftTab, draftFileButton, draftRenderButton, draftSourceButton, draftNavigationButton,
                draftSearchPrevious, draftSearchNext, draftLanguageButton, draftCharacterCount, enableModel,
                draftCloudSwitch, draftStatus }
                .All(control => string.IsNullOrEmpty(draftTabPathTip.GetToolTip(control))) &&
            !draftInlineBar.ShowItemToolTips && !string.IsNullOrWhiteSpace(addDraftTab.AccessibleName) &&
            CloudShortcutError(Keys.Control | Keys.S) != null && CloudShortcutError(Keys.Shift | Keys.F10) != null &&
            CloudShortcutError(Keys.F8, Keys.F10, Keys.F8) != null && CloudShortcutError(Keys.F8, Keys.F10, Keys.F10) != null,
            "快捷键保存、重读或冲突检查失败");

        try
        {
            foreach (bool remote in new[] { true, false })
            {
                draftCloudSwitch.Cloud = remote;
                PositionDraftReviewSwitch();
                require(draftFooterBar.Controls.OfType<DraftModelSwitch>().Count() == 2 &&
                    draftFooterBar.GetColumn(enableModel) == 1 && draftFooterBar.GetColumn(draftCloudSwitch) == (remote ? 4 : 2) &&
                    draftFooterBar.ColumnStyles[draftFooterBar.GetColumn(status)].SizeType == SizeType.Percent &&
                    enableModel.Text == "本地预测" && draftCloudSwitch.Text == "手动改句",
                    "底栏只保留预测和手动改句，且应按实际连接分组");
            }
        }
        finally { UpdateDraftReviewSwitchDescription(); }

        var samples = new[]
        {
            (Scheme: "ramrempad_pinyin", Keys: "shijie", Syllables: new[] { "shi", "jie" }),
            (Scheme: "ramrempad_zrm", Keys: "uijx", Syllables: new[] { "ui", "jx" }),
            (Scheme: "ramrempad_mspy", Keys: "uijx", Syllables: new[] { "ui", "jx" }),
            (Scheme: RimeLab.SogouSchema, Keys: "uijx", Syllables: new[] { "ui", "jx" }),
            (Scheme: RimeLab.AbcSchema, Keys: "vijx", Syllables: new[] { "vi", "jx" }),
            (Scheme: RimeLab.ZiguangSchema, Keys: "iijd", Syllables: new[] { "ii", "jd" }),
            (Scheme: RimeLab.PinyinJiajiaSchema, Keys: "iijm", Syllables: new[] { "ii", "jm" }),
            (Scheme: RimeLab.GuobiaoSchema, Keys: "uijt", Syllables: new[] { "ui", "jt" }),
            (Scheme: RimeLab.XiaoheSchema, Keys: "uijp", Syllables: new[] { "ui", "jp" })
        };
        foreach (var (scheme, keys, syllables) in samples)
        {
            SaveDraftPreferences(configured with { InputScheme = scheme });
            DraftEditor.DocumentText = "";
            foreach (char key in keys) require(DispatchEditorCharacter(key), "已切换方案未接收拼音键");
            require(DispatchEditorCharacter(' ') && draft.Text == "世界" &&
                draft.CodesFor(0, 2).Select(code => code.Keys).SequenceEqual(syllables) &&
                draft.CodesFor(0, 2).All(code => code.Scheme == scheme && code.Pinyin != null),
                $"输入与原键序对齐失败 · {scheme} · {draft.Text}");
        }

        foreach (var (scheme, first, second) in new[]
        {
            (RimeLab.SogouSchema, "oj7", "pl8"), (RimeLab.AbcSchema, "oj7", "pl8"),
            (RimeLab.ZiguangSchema, "or7", "pp8"), (RimeLab.PinyinJiajiaSchema, "af7", "ps8"),
            (RimeLab.GuobiaoSchema, "af7", "pk8")
        })
        {
            SaveDraftPreferences(configured with { InputScheme = scheme });
            DraftEditor.DocumentText = "";
            foreach (char key in first + second) require(DispatchEditorCharacter(key), "零声母或声调键未进入输入法");
            require(CandidatePopup.FormatPreedit(lab.Preedit()) == "ān pái",
                $"预编辑声调显示错误 · {scheme} · {lab.Preedit()}");
            require(DispatchEditorCharacter(' ') && draft.Text == "安排" && lab.CloudPinyin(first, scheme, null) == "an1" &&
                lab.CloudPinyin(second, scheme, null) == "pai2", $"零声母或声调读音错误 · {scheme} · {draft.Text}");
        }

        foreach (string scheme in new[] { RimeLab.SogouSchema, RimeLab.ZiguangSchema })
        {
            SaveDraftPreferences(configured with { InputScheme = scheme });
            DraftEditor.DocumentText = "";
            foreach (char key in "m;8") require(DispatchEditorCharacter(key), "分号韵母未进入输入法");
            require(lab.Input() == "m;8" && DispatchEditorCharacter(' ') &&
                draft.CodesFor(0, 1).SingleOrDefault()?.Keys == "m;8" && lab.CloudPinyin("m;8", scheme, null) == "ming2",
                $"分号韵母的提交或读音错误 · {scheme} · {draft.Text}");
        }
        SaveDraftPreferences(configured with
        {
            InputScheme = RimeLab.XiaoheSchema,
            InputOptions = new Dictionary<string, DraftInputOptions>
            {
                [RimeLab.XiaoheSchema] = new(false, false, true, "78:0", "=", "-", true, "~")
            }
        });
        SaveDraftLayout();
        ApplyDraftInputOptions(null);
        LoadDraftPreferences();
        require(lab.GetOption("ramrempad_no_tone_keys") && !lab.AuxiliaryShapeEnabled && lab.InlineAuxiliaryShapeEnabled &&
            InputOptionsFor(draftInputOptions, RimeLab.XiaoheSchema) == new DraftInputOptions(false, false, true, "78:0", "=", "-", true, "~") && englishSeparator == '~',
            "声调、英文分隔或独立辅码开关未随方案保存和重读");
        SaveDraftPreferences(original);
        VerifyDraftInputOptions(require);
    }

    // Keep native page selection, focus traversal and accessibility, but draw
    // the entire tab surface. OwnerDrawFixed alone leaves a system-coloured frame.
    private sealed class DraftSettingsTabs : TabControl
    {
        private int hot = -1;

        // The input page has native edit fields and custom switches. Present them
        // together with the tab surface instead of exposing unpainted child windows.
        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x02000000; // WS_EX_COMPOSITED
                return parameters;
            }
        }

        public DraftSettingsTabs()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SizeMode = TabSizeMode.Fixed;
            AccessibleName = "设置分类";
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            // The managed ItemSize setter resizes the whole tab control twice.
            // Only the native header widths need to follow the client width.
            if (IsHandleCreated && TabCount > 0)
            {
                const int setItemSize = 0x1329; // TCM_SETITEMSIZE
                int width = Math.Max(1, (ClientSize.Width - 8) / TabCount);
                var item = GetTabRect(0);
                if (item.Height > 0 && item.Width != width)
                    SendDraftWindowMessage(Handle, setItemSize, IntPtr.Zero, (IntPtr)(width | (item.Height << 16)));
            }
            base.OnSizeChanged(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = -1;
            for (int i = 0; i < TabCount; i++)
                if (GetTabRect(i).Contains(e.Location)) { index = i; break; }
            SetHot(index);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetHot(-1);
        }

        private void SetHot(int index)
        {
            if (hot == index) return;
            hot = index;
            Cursor = index < 0 ? Cursors.Default : Cursors.Hand;
            Invalidate();
        }

        protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var palette = DraftPalette.Current;
            bool contrast = SystemInformation.HighContrast;
            float scale = DeviceDpi / 96f * DraftControlUiScale(this);
            var g = e.Graphics;
            g.Clear(contrast ? SystemColors.Window : palette.Paper);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int i = 0; i < TabCount; i++)
            {
                bool selected = i == SelectedIndex;
                Rectangle tab = GetTabRect(i);
                var box = RectangleF.Inflate(tab, -2 * scale, -scale);
                if (box.Width <= 1 || box.Height <= 1) continue;
                Color ink = contrast ? SystemColors.WindowText : selected ? palette.SelectedInk :
                    i == hot ? palette.Ink : palette.SecondaryInk;
                if (selected || i == hot)
                {
                    using var shape = DraftChromeShape(box, 7 * scale);
                    using var fill = new SolidBrush(contrast ? SystemColors.Highlight :
                        selected ? palette.Selected : palette.Hover);
                    g.FillPath(fill, shape);
                    if (contrast) ink = SystemColors.HighlightText;
                    if (selected && Focused && ShowFocusCues)
                    {
                        using var focus = new Pen(ink, scale);
                        g.DrawPath(focus, shape);
                    }
                }
                TextRenderer.DrawText(g, TabPages[i].Text, Font, tab, ink, TextFormatFlags.HorizontalCenter |
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            }
        }
    }

    private void ShowDraftSettings()
    {
        using var dialog = CreateDraftSettingsDialog();
        FlushConfirmation();
        showingDraftSettings = true;
        try { dialog.ShowDialog(this); }
        finally
        {
            showingDraftSettings = false;
            editor.Focus();
            RenderCandidates();
        }
    }

    private Form CreateDraftSettingsDialog(Form inputPanel = null, Action<bool> completePanel = null)
    {
        bool inputOnly = inputPanel != null;
        int Px(int value) => inputOnly ? (int)Math.Round(value * inputPanel.DeviceDpi / 96.0) : DraftPopupPixels(value);
        Rectangle available = Screen.FromControl(this).WorkingArea;
        var dialog = inputPanel ?? CreateDraftToolDialog("RAMREMPad 设置",
            new Size(Math.Min(Px(398), available.Width - Px(22)), Math.Min(Px(536), available.Height - Px(38))),
            TrialDocumentEditor.Ink, TrialDocumentEditor.Paper, AutoScaleMode.Dpi, new Size(Px(358), Px(334)));
        var frame = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill,
            Padding = inputOnly ? new Padding(Px(8), Px(5), Px(8), Px(6)) : new Padding(Px(11), Px(8), Px(11), Px(7))
        };
        frame.SuspendLayout();
        frame.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        frame.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        frame.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        frame.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var inputScroll = new Panel { Name = "inputScroll", AutoScroll = true };
        var scroll = new DraftScrollFrame(inputScroll) { Dock = DockStyle.Fill };
        if (inputOnly) frame.Controls.Add(scroll, 0, 0);
        dialog.Controls.Add(frame);

        var layout = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 6, Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = inputOnly ? new Padding(Px(5), Px(6), Px(5), 0) : new Padding(Px(12), Px(8), Px(12), 0), Margin = Padding.Empty
        };
        layout.SuspendLayout();
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        for (int i = 0; i < layout.RowCount; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        inputScroll.Controls.Add(layout);
        var choices = RimeLab.InputSchemes.Where(item => lab.HasInputScheme(item.Id)).ToArray();
        var scheme = AddChoice("输入方案", choices.Select(item => item.Name).ToArray(),
            Math.Max(0, Array.FindIndex(choices, item => item.Id == lab.CurrentInputScheme)), 0);
        var orientation = AddChoice("候选排列", new[] { "竖排", "横排" }, popup.VerticalLayout ? 0 : 1, 1);

        var shapeTable = new DraftShapeTableEditor(lab, Px);
        AddRow(shapeTable, 2);
        var inputOptions = AddDraftInputOptions(scheme, choices, shapeTable, Px);
        AddRow(inputOptions.Surface, 3);

        var feedback = new Label
        {
            Dock = DockStyle.Top, ForeColor = TrialDocumentEditor.SecondaryInk, AutoSize = true,
            Name = "settingsFeedback", Visible = false, UseMnemonic = false,
            TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(Px(6), Px(2), Px(6), Px(4))
        };
        frame.Controls.Add(feedback, 0, 1);
        void Feedback(string text)
        {
            feedback.Text = text;
            feedback.Visible = !string.IsNullOrEmpty(text);
        }
        var system = CreateSystemInputSettings(dialog, Px, Feedback);
        if (system.Surface != null) AddRow(system.Surface, 4);
        var ApplySystem = system.Apply;
        Func<DraftPreferences> otherSettings = ReadInputDefaults;
        if (!inputOnly)
        {
            var tabs = new DraftSettingsTabs { Dock = DockStyle.Fill, Margin = Padding.Empty };
            var inputPage = new TabPage("输入") { BackColor = TrialDocumentEditor.Paper };
            var filePage = new TabPage("文件") { BackColor = TrialDocumentEditor.Paper };
            var themePage = new TabPage("主题") { BackColor = TrialDocumentEditor.Paper, Padding = new Padding(Px(14), Px(12), Px(14), Px(10)) };
            inputPage.Controls.Add(scroll);
            tabs.TabPages.Add(inputPage);
            tabs.TabPages.Add(filePage);
            var (paragraphPage, skipTask, quickStyle) = CreateDraftParagraphSettings(Px);
            tabs.TabPages.Add(paragraphPage);
            tabs.TabPages.Add(themePage);
            int tabWidth = (dialog.DisplayRectangle.Width - frame.Padding.Horizontal - 8) / tabs.TabCount;
            tabs.ItemSize = new Size(Math.Max(1, tabWidth), Math.Max(Font.Height + 8, Px(32)));
            frame.Controls.Add(tabs, 0, 0);
            var theme = new DraftThemeSettingsControl(this, CurrentDraftTheme, Px);
            var themeScroll = new Panel { AutoScroll = true };
            themeScroll.Controls.Add(theme);
            themePage.Controls.Add(new DraftScrollFrame(themeScroll) { Dock = DockStyle.Fill });

            const string autoSaveLabel = "自动保存原文件";
            var autoSave = new DraftModelSwitch
            {
                Text = autoSaveLabel, AccessibleName = autoSaveLabel, Checked = DraftAutoSaveEnabled,
                AutoSize = true, Cursor = Cursors.Hand, Location = new Point(Px(14), Px(12)),
                MinimumSize = new Size(Px(156), Px(27))
            };
            filePage.Controls.Add(autoSave);
            const string reopenLabel = "启动时恢复上次打开的文件";
            var reopenFiles = new DraftModelSwitch
            {
                Text = reopenLabel, AccessibleName = reopenLabel, Checked = DraftReopenFiles,
                AutoSize = true, Cursor = Cursors.Hand, Location = new Point(Px(14), Px(53)),
                MinimumSize = new Size(Px(220), Px(27))
            };
            filePage.Controls.Add(reopenFiles);
            const string updatesLabel = "启动时自动检查更新";
            var updates = new DraftModelSwitch
            {
                Text = updatesLabel, AccessibleName = updatesLabel, Checked = DraftCheckUpdates,
                AutoSize = true, Cursor = Cursors.Hand, Location = new Point(Px(14), Px(94)),
                MinimumSize = new Size(Px(220), Px(27))
            };
            filePage.Controls.Add(updates);
            var versionLabel = new Label
            {
                ForeColor = TrialDocumentEditor.SecondaryInk, AutoSize = true, MaximumSize = new Size(Px(320), 0),
                Location = new Point(Px(14), Px(128))
            };
            void UpdateVersionLabel() => versionLabel.Text = $"当前版本 {DraftUpdate.Current}　·　" +
                (updates.Checked ? "每天检查一次，确认后下载" : "可在「文件」中手动检查");
            updates.CheckedChanged += (_, _) => UpdateVersionLabel();
            UpdateVersionLabel();
            filePage.Controls.Add(versionLabel);

            var (shortcuts, cloudReviewKey, cloudUndoKey, cloudApplyKey, commitKey) = CreateDraftCloudShortcutSettings(Px, Feedback);
            AddRow(shortcuts, 5);
            otherSettings = () => new DraftPreferences(Theme: theme.Selection,
                AutoSave: autoSave.Checked, CloudReviewShortcut: cloudReviewKey.Shortcut,
                CloudUndoShortcut: cloudUndoKey.Shortcut, CloudApplyShortcut: cloudApplyKey.Shortcut,
                ReopenFiles: reopenFiles.Checked, CheckUpdates: updates.Checked, CommitReviewShortcut: commitKey.Shortcut,
                SkipSingleTaskMarker: skipTask.Checked,
                QuickParagraphStyle: QuickParagraphStyles[quickStyle.SelectedIndex].Marker);
        }
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, AutoSize = true,
            Margin = Padding.Empty
        };
        var save = new DraftSettingsButton { Text = "保存", Selected = true, Size = new Size(Px(86), Px(34)), Margin = Padding.Empty };
        var cancel = new DraftSettingsButton
        {
            Name = "settingsCancel", Text = "取消", DialogResult = DialogResult.Cancel,
            Size = new Size(Px(72), Px(34)), Margin = new Padding(0, 0, Px(6), 0)
        };
        actions.Controls.Add(save);
        actions.Controls.Add(cancel);
        frame.Controls.Add(actions, 0, 2);
        dialog.AcceptButton = save;
        // The taskbar flyout may open while another application still owns
        // keyboard focus. Its Cancel action is an explicit button only.
        if (inputOnly) cancel.Click += (_, _) => completePanel(false);
        else dialog.CancelButton = cancel;
        bool saving = false;
        dialog.FormClosing += (_, e) =>
        {
            if (saving && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        };
        save.Click += async (_, _) =>
        {
            if (saving) return;
            try
            {
                var preferences = otherSettings() with
                {
                    InputScheme = choices[scheme.SelectedIndex].Id, VerticalCandidates = orientation.SelectedIndex == 0,
                    InputOptions = inputOptions.Values
                };
                // Reject key conflicts before starting any Windows component operation.
                ValidateDraftPreferences(preferences, shapeTable.PendingChange);
                saving = true;
                frame.Enabled = false;
                await ApplySystem();
                if (IsSystemInput)
                {
                    // The editor may have saved its layout while Windows was
                    // applying an input component change. Merge only our fields.
                    preferences = ReadInputDefaults() with
                    {
                        InputScheme = preferences.InputScheme, VerticalCandidates = preferences.VerticalCandidates,
                        InputOptions = preferences.InputOptions
                    };
                    draftWindowPlacement = preferences.WindowPlacement;
                    WriteDraftPreferences(preferences, shapeTable.PendingChange);
                    SystemInputHost.Current?.SettingsChanged();
                }
                else
                    SaveDraftPreferences(preferences, shapeTable.PendingChange);
                if (shapeTable.PendingChange != null && lab.ShapeTableRestartRequired)
                    SetDraftStatus("个人形码表已保存，重启 RAMREMPad 后生效");
                saving = false;
                dialog.DialogResult = DialogResult.OK;
                completePanel?.Invoke(true);
            }
            catch (InvalidOperationException error) { Feedback(error.Message); }
            catch (Exception error) when (IsFileError(error)) { Feedback("无法保存设置，请检查 RAMREMPad 数据目录。"); }
            finally
            {
                saving = false;
                if (!frame.IsDisposed) frame.Enabled = true;
            }
        };

        layout.ResumeLayout(true);
        frame.ResumeLayout(true);
        return dialog;

        // Settings opened from the Windows indicator only edit the input
        // fields. Preserve editor preferences and window placement at save.
        DraftPreferences ReadInputDefaults()
        {
            try
            {
                return draftPreferencesPath != null && File.Exists(draftPreferencesPath)
                    ? JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(draftPreferencesPath)) ?? new()
                    : new();
            }
            catch (JsonException) { throw new InvalidOperationException("无法读取已有设置。"); }
        }

        void AddRow(Control control, int row)
        {
            layout.Controls.Add(control, 0, row);
            layout.SetColumnSpan(control, 2);
        }

        DraftSettingsChoice AddChoice(string label, string[] values, int selected, int row)
        {
            layout.Controls.Add(new Label
            {
                Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 0, Px(5))
            }, 0, row);
            var choice = new DraftSettingsChoice(this, cloud: false, cycleWithArrow: true)
            {
                AccessibleName = label, Dock = DockStyle.Top, Height = Px(28), UseMnemonic = false,
                Margin = new Padding(0, 0, 0, Px(5))
            };
            choice.SetOptions(values, values.Length > 0 ? selected : -1);
            layout.Controls.Add(choice, 1, row);
            return choice;
        }
    }
}
