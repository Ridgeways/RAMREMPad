using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed record DraftTextFile(string Text, Encoding Encoding, string NewLine, byte[] Digest,
        long Size = 0, long Stamp = 0);
    private sealed record DraftLocalModelPreferences(bool Enabled);
    private sealed record AutoModelOptions(bool ShareConnection, string Model, string ReasoningEffort,
        string Endpoint = null, string ProtectedKey = null, string ReasoningProvider = "auto",
        bool UseCandidate = false, LocalServiceLaunch Launcher = null);
    private sealed record AutoReviewOptions(bool Enabled = false, int Minimum = 60, int Maximum = 150,
        int PauseSeconds = 3, int Before = 1000, int After = 200, bool ProtectSelections = true, AutoModelOptions Model = null,
        bool SentenceMode = false)
    {
        internal bool Valid => Minimum >= 2 && Minimum <= Maximum && Maximum <= 1500 &&
            PauseSeconds is >= 1 and <= 120 && Before is >= 0 and <= DraftCloudContextMaximum &&
            After is >= 0 and <= DraftCloudContextMaximum;
    }
    private AutoReviewOptions DraftAutoOptions => draftCloudPreferences.AutoReview ?? DefaultAutoOptions;
    private AutoReviewOptions DraftSentenceOptions => draftCloudPreferences.SentenceReview ?? DefaultSentenceOptions;
    private static readonly AutoReviewOptions DefaultAutoOptions = new();
    private static readonly AutoReviewOptions DefaultSentenceOptions = new(SentenceMode: true);
    private sealed record DraftCloudPreferences(string Endpoint, string Model, bool? Enabled = null,
        string ProtectedKey = null, bool UseEnvironmentKey = true, string ReasoningEffort = null,
        int ContextBefore = 600, int ContextAfter = 600, string ReasoningProvider = null, LocalServiceLaunch Launcher = null,
        AutoReviewOptions AutoReview = null, bool IndependentSwitches = false, AutoReviewOptions SentenceReview = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WholeSyllables = null);
    private sealed record DraftModelFields(string Endpoint, string Model, string Key, bool RememberKey, bool ClearKey, string ReviewKeySource,
        string ReasoningProvider, string ReasoningEffort, string Before, string After);

    private const int DraftCloudContextMaximum = 12000;
    private const int MinimumWholeSyllables = 8, MaximumWholeSyllables = 48, DefaultWholeSyllables = 16;
    private int DraftWholeSyllables => draftCandidatePreferences.WholeSyllables is int count &&
        count is >= MinimumWholeSyllables and <= MaximumWholeSyllables ? count : DefaultWholeSyllables;
    private const int LocalRoute = 1, SharedRoute = 2, IndependentRoute = 3;

    private const string DraftFileFilter = "Markdown 文档|*.md;*.markdown|纯文本文件|*.txt";
    private static readonly UTF8Encoding DraftUtf8 = new(false, true);
    private string draftLocalModelPrefsPath;
    private string draftCloudPrefsPath;
    private string draftCandidatePrefsPath;
    private DraftCloudPreferences draftCloudPreferences = new("", "");
    private DraftCloudPreferences draftCandidatePreferences = new("", "", UseEnvironmentKey: false);
    private string draftCloudKey = "";
    private string draftAutoKey = "";
    private string draftSentenceKey = "";
    private string draftCandidateKey = "";
    private bool draftCloudKeyUnavailable;
    private bool draftAutoKeyUnavailable;
    private bool draftSentenceKeyUnavailable;
    private bool draftCandidateKeyUnavailable;
    private bool draftPersistenceReady;
    private bool applyingDraftLocalSwitch;
    private int draftFileDialogDepth;

    public void InitializeDraftPersistence(string profileDirectory, bool confirmClose = true, bool restoreDrafts = true)
    {
        if (draft == null || draftPersistenceReady) return;
        draftPersistenceReady = true;
        AttachApplicationFiles(SystemInputHost.Current);
        Disposed += (_, _) => AttachApplicationFiles(null);
        RegisterDraftFileDropTargets(this);
        InitializeDraftFileDropOverlay();
        InitializeDraftFirstPaint();
        if (!string.IsNullOrWhiteSpace(profileDirectory))
        {
            draftLocalModelPrefsPath = Path.Combine(profileDirectory, "local-model-settings.json");
            draftCloudPrefsPath = Path.Combine(profileDirectory, "cloud-settings.json");
            draftCandidatePrefsPath = Path.Combine(profileDirectory, "candidate-model-settings.json");
            draftPreferencesPath = Path.Combine(profileDirectory, "settings.json");
            InitializeDraftRecovery(profileDirectory, confirmClose, restoreDrafts);
            InitializeDraftImages(profileDirectory);
        }
        activeDraftTab.SavedText = DraftEditor.DocumentText;
        if (confirmClose)
            FormClosing += (_, e) =>
            {
                if (!e.Cancel && !updateCloseApproved && e.CloseReason == CloseReason.UserClosing)
                {
                    // Walking the tabs for close confirmation must not write a
                    // document the user has just chosen to discard.
                    draftFileDialogDepth++;
                    try { e.Cancel = !ConfirmCloseDraftTabs(); }
                    finally { draftFileDialogDepth--; }
                    if (!e.Cancel) draftSaveReady = false;
                }
            };
        RefreshDraftFileTitle();
        LoadDraftPreferences();
        if (confirmClose && restoreDrafts && draftPreferencesPath != null)
            Shown += (_, _) => StartDraftUpdateCheck();
        Load += (_, _) => ApplyDraftWindowPlacement();
        Resize += (_, _) => CaptureDraftWindowPlacement();
        FormClosing += (_, _) => CaptureDraftWindowPlacement();
        LoadDraftCandidateSettings();
        LoadDraftCloudSettings();
    }

    private bool LoadDraftLocalModelEnabled()
    {
        try
        {
            return draftLocalModelPrefsPath != null && File.Exists(draftLocalModelPrefsPath) &&
                JsonSerializer.Deserialize<DraftLocalModelPreferences>(File.ReadAllText(draftLocalModelPrefsPath))?.Enabled == true;
        }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            SetDraftStatus("无法读取本地预测开关状态");
            return false;
        }
    }

    private void SaveDraftLocalModelEnabled(bool enabled)
    {
        if (draftLocalModelPrefsPath == null) return;
        try
        {
            WriteDraftAtomically(draftLocalModelPrefsPath,
                JsonSerializer.SerializeToUtf8Bytes(new DraftLocalModelPreferences(enabled)),
                DraftFileDigest(draftLocalModelPrefsPath));
            foreach (var window in OtherDraftWindows)
            {
                window.applyingDraftLocalSwitch = true;
                try { window.enableModel.Checked = enabled; }
                finally { window.applyingDraftLocalSwitch = false; }
            }
        }
        catch (Exception error) when (IsFileError(error))
        {
            SetDraftStatus("本次开关已生效，无法保存本地预测状态");
        }
    }

    public void OpenDraftPath(string path) => OpenDraftPath(path, false);

    private void OpenDraftPath(string path, bool fromApplicationDocuments)
    {
        if (draft == null || string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string fullPath = Path.GetFullPath(path);
            TypingWindow target = OtherDraftWindows.FirstOrDefault(window => window.DraftTabForPath(fullPath) != null) ?? this;
            target.RestoreDraftWindowIfMinimized();
            if (!target.ContainsFocus) target.Activate();
            if (target.DraftTabForPath(fullPath) is { } alreadyOpen)
            {
                if (fromApplicationDocuments) alreadyOpen.SkipAutoReview = true;
                target.ActivateDraftTab(alreadyOpen);
                if (alreadyOpen.ApplicationFile) target.RefreshLinkedTab(alreadyOpen, false);
                return;
            }
            var source = new FileInfo(fullPath);
            if (!source.Exists) throw new FileNotFoundException();
            DraftTextFile file = ReadDraftTextFile(fullPath, source);
            var opened = OpenDraftTab(fullPath, file);
            if (fromApplicationDocuments) opened.SkipAutoReview = true;
        }
        catch (DecoderFallbackException)
        {
            ShowDraftMessage("文件的文本编码无法识别。支持 UTF-8、UTF-16 和带 BOM 的 UTF-32。", "无法打开文件");
        }
        catch (Exception error) when (IsFileError(error))
        {
            ShowDraftMessage("无法读取所选文件。请确认文件仍然存在，并有权打开它。", "打开失败");
        }
        finally { if (ContainsFocus) DraftEditor.Focus(); }
    }

    private void OpenDraftFile()
    {
        FlushConfirmation();
        using var dialog = new OpenFileDialog
        {
            Title = "打开文档", Filter = DraftFileFilter, CheckFileExists = true, RestoreDirectory = true,
            Multiselect = true
        };
        if (activeDraftTab.Path != null) dialog.InitialDirectory = Path.GetDirectoryName(activeDraftTab.Path);
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            foreach (string path in dialog.FileNames) OpenDraftPath(path);
        }
        else DraftEditor.Focus();
    }

    private void NewDraftFile()
    {
        OpenDraftTab(null, new DraftTextFile("", DraftUtf8, "\n", null));
        DraftEditor.Focus();
    }

    private bool SaveDraftFile() => SaveOpenDraft(saveAs: false);
    private bool SaveDraftFileAs() => SaveOpenDraft(saveAs: true);

    private bool SaveOpenDraft(bool saveAs)
    {
        FlushConfirmation();
        DraftTab tab = activeDraftTab;
        draftFileDialogDepth++;
        try
        {
            string path = tab.Path;
            bool chosePath = saveAs || path == null;
            if (chosePath)
            {
                using var dialog = new SaveFileDialog
                {
                    Title = saveAs ? "另存为" : "保存文档", Filter = DraftFileFilter,
                    DefaultExt = "md", AddExtension = true, CheckPathExists = true, OverwritePrompt = true,
                    RestoreDirectory = true, FileName = tab.Name
                };
                if (path != null) dialog.InitialDirectory = Path.GetDirectoryName(path);
                if (string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase)) dialog.FilterIndex = 2;
                if (dialog.ShowDialog(this) != DialogResult.OK) return false;
                path = Path.GetFullPath(dialog.FileName);
                if (DraftPathInUse(path, tab))
                {
                    ShowDraftMessage("这个文件已经在其他窗口或标签页打开。请选择其他保存位置。", "无法保存");
                    return false;
                }
            }

            bool samePath = string.Equals(path, tab.Path, StringComparison.OrdinalIgnoreCase);
            if (!samePath && applicationHost?.HasApplicationFiles == true && applicationHost.FindApplicationFile(path) != null)
            {
                ShowDraftMessage("这个文件已关联应用，请选择其他位置。", "无法另存为");
                return false;
            }
            if (samePath && tab.ApplicationFile) RefreshLinkedTab(tab, true);
            string text = tab.Document.DocumentText;
            if (samePath && !chosePath && !tab.Changed) return true;
            byte[] authorizedTarget = DraftFileDigest(path);
            if (samePath && !chosePath)
            {
                if (!SameDigest(tab.Digest, authorizedTarget) && ShowDraftMessage(
                    "文件已被其他程序修改、移动或删除。要把当前内容保存到原路径吗？",
                    "文件已变化", DraftMessageKind.ConfirmOverwrite) != DialogResult.Yes)
                    return false;
            }

            bool recoveryCleared = SaveDraftContents(tab, path, text, authorizedTarget);
            if (recoveryCleared && draftSaveSchedule.Pending && !draftTabs.Exists(other =>
                other != tab && (other.RecoveryFile != null || other.Session.Text != other.SavedText)))
                ClearScheduledDraftSave();
            SetDraftStatus(recoveryCleared ? "已保存" : "已保存，无法清理草稿恢复记录");
            return true;
        }
        catch (EncoderFallbackException)
        {
            ShowDraftMessage("当前正文包含无效的 Unicode 字符，请修正后再次保存。", "保存失败");
            return false;
        }
        catch (Exception error) when (IsFileError(error))
        {
            ShowDraftMessage(tab.ApplicationFile && tab.AutoSaveIssue != null ? tab.AutoSaveIssue :
                "无法写入所选位置。请检查访问权限、文件占用和可用空间。", "保存失败");
            return false;
        }
        finally
        {
            draftFileDialogDepth--;
            DraftEditor.Focus();
        }
    }

    private bool SaveDraftContents(DraftTab tab, string path, string text, byte[] authorizedTarget)
    {
        bool updateTabs = tab.Path != path || tab.RecoveryFile != null;
        byte[] written = EncodeDraftText(text, tab.Encoding, tab.NewLine);
        draftImages?.Track(path, text, reserveOnly: true);
        WriteDraftAtomically(path, written, authorizedTarget);
        RegisterDraftImages(path, text);
        draftSaveSchedule.Written(Environment.TickCount64);
        tab.Path = path;
        tab.SavedText = text;
        tab.Digest = SHA256.HashData(written);
        tab.RecoveredName = null;
        SetDraftAutoSaveIssue(tab, null);
        if (tab.ApplicationFile) LinkedFileSaved(tab);
        bool recoveryCleared = RemoveDraftRecovery(tab);
        if (tab == activeDraftTab) RefreshDraftFileTitle();
        else UpdateDraftTabTitle(tab);
        if (updateTabs) openTabs?.Save();
        return recoveryCleared;
    }

    private bool AutoSaveDraftFiles()
    {
        if (!DraftAutoSaveEnabled) return true;
        if (draftFileDialogDepth != 0 || showingDraftSettings) return false;
        bool saved = true;
        foreach (DraftTab tab in draftTabs)
        {
            string text = tab.Session.Text;
            if (tab.Path == null || text == tab.SavedText)
            {
                if (!tab.ApplicationFile) SetDraftAutoSaveIssue(tab, null);
                continue;
            }
            try
            {
                if (tab.ApplicationFile)
                {
                    RefreshLinkedTab(tab, true);
                    text = tab.Session.Text;
                }
                byte[] onDisk = DraftFileDigest(tab.Path);
                if (onDisk == null || !SameDigest(tab.Digest, onDisk))
                {
                    SetDraftAutoSaveIssue(tab, "原文件已变化，自动保存暂停");
                    continue;
                }
                SaveDraftContents(tab, tab.Path, text, onDisk);
            }
            catch (Exception error) when (IsFileError(error))
            {
                saved = false;
                if (!tab.ApplicationFile || tab.AutoSaveIssue == null)
                    SetDraftAutoSaveIssue(tab, "自动保存失败，可按 Ctrl+S 重试");
            }
        }
        return saved;
    }

    private void SetDraftAutoSaveIssue(DraftTab tab, string issue)
    {
        if (tab.AutoSaveIssue == issue) return;
        tab.AutoSaveIssue = issue;
        if (tab == activeDraftTab) UpdateDraftFooter();
    }

    private bool ConfirmCloseDraftDocument()
    {
        FlushConfirmation();
        if (HasComposition)
        {
            SetDraftStatus("还有未确认的输入");
            return false;
        }
        if (!activeDraftTab.Changed) return true;
        draftFileDialogDepth++;
        try
        {
            return ShowDraftMessage($"如果不保存，对「{activeDraftTab.Name}」的更改将丢失。", "要保存更改吗？",
                DraftMessageKind.SaveChanges) switch
            {
                DialogResult.Yes => SaveDraftFile(),
                DialogResult.No => true,
                _ => false
            };
        }
        finally { draftFileDialogDepth--; }
    }

    private DraftTab DraftTabForPath(string path) =>
        draftTabs.Find(tab => string.Equals(path, tab.Path, StringComparison.OrdinalIgnoreCase));

    private bool DraftPathInUse(string path, DraftTab owner) =>
        (DraftTabForPath(path) is { } other && other != owner) ||
        OtherDraftWindows.Any(window => window.DraftTabForPath(path) != null);

    private void RefreshDraftFileTitle()
    {
        DraftTab tab = activeDraftTab;
        UpdateDraftTabTitle(tab);
        Text = tab.Name + (tab.Changed ? " *" : "");
    }

    private static byte[] DraftFileDigest(string path) => File.Exists(path) ? SHA256.HashData(File.ReadAllBytes(path)) : null;

    private static bool SameDigest(byte[] left, byte[] right) =>
        left == null ? right == null : right != null && left.AsSpan().SequenceEqual(right);

    private static DraftTextFile ReadDraftTextFile(string path, FileInfo source = null)
    {
        byte[] bytes = File.ReadAllBytes(path);
        ReadOnlySpan<byte> data = bytes;
        Encoding encoding = DraftUtf8;
        if (data.StartsWith(new byte[] { 0xff, 0xfe, 0, 0 })) encoding = new UTF32Encoding(false, true, true);
        else if (data.StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) encoding = new UTF32Encoding(true, true, true);
        else if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) encoding = new UTF8Encoding(true, true);
        else if (data.StartsWith(new byte[] { 0xff, 0xfe })) encoding = new UnicodeEncoding(false, true, true);
        else if (data.StartsWith(new byte[] { 0xfe, 0xff })) encoding = new UnicodeEncoding(true, true, true);
        string text = encoding.GetString(data[encoding.Preamble.Length..]);
        if (text.IndexOf('\0') >= 0) throw new DecoderFallbackException("文档包含不可编辑的空字符。");
        int lineBreak = text.IndexOfAny(new[] { '\r', '\n' });
        string newLine = lineBreak >= 0 && text[lineBreak] == '\r'
            ? lineBreak + 1 < text.Length && text[lineBreak + 1] == '\n' ? "\r\n" : "\r"
            : "\n";
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return new DraftTextFile(text, encoding, newLine, SHA256.HashData(bytes),
            bytes.LongLength, source?.Length == bytes.LongLength ? source.LastWriteTimeUtc.Ticks : 0);
    }

    private static byte[] EncodeDraftText(string text, Encoding encoding, string newLine)
    {
        string content = newLine == "\n" ? text : text.Replace("\n", newLine);
        int prefix = encoding.Preamble.Length;
        var bytes = new byte[prefix + encoding.GetByteCount(content)];
        encoding.Preamble.CopyTo(bytes);
        encoding.GetBytes(content.AsSpan(), bytes.AsSpan(prefix));
        return bytes;
    }

    internal static void WriteDraftAtomically(string path, byte[] bytes, byte[] authorizedTarget)
    {
        string temp = Path.Combine(Path.GetDirectoryName(path), $".ramrempad-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (authorizedTarget == null) File.Move(temp, path);
            else
            {
                if (!SameDigest(authorizedTarget, DraftFileDigest(path)))
                    throw new IOException("保存前文件已修改。");
                File.Replace(temp, path, null);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (Exception error) when (IsFileError(error)) { }
            }
        }
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or
        NotSupportedException or ArgumentException or System.Security.SecurityException;

    private void LoadDraftCloudSettings(bool keepManual = false, bool keepAuto = false, bool keepSentence = false)
    {
        try
        {
            draftCloudPreferences = ReadDraftModelPreferences(draftCloudPrefsPath) ??
                new DraftCloudPreferences(CloudEnvironment("ENDPOINT"), CloudEnvironment("MODEL"), Enabled: false);
        }
        catch (Exception error) when (error is JsonException || IsFileError(error))
        {
            draftCloudPreferences = new("", "", Enabled: false);
            draftCloudKey = draftAutoKey = draftSentenceKey = "";
            draftCloudKeyUnavailable = draftAutoKeyUnavailable = draftSentenceKeyUnavailable = false;
            ApplyDraftCloudSettings(null);
            draftCloudSetting = "改句配置无法读取，请重新设置。";
            SetDraftCloudStatus(draftCloudSetting, "配置问题");
            return;
        }

        var current = draftCloudPreferences;
        if (!keepManual)
        {
            draftCloudKey = "";
            draftCloudKeyUnavailable = false;
            try
            {
                draftCloudKey = LoadDraftModelKey(current, allowEnvironmentKey: true);
                ApplyDraftManualSettings(current.Enabled != false ? CreateDraftCloudDecoder(current, draftCloudKey) : null);
            }
            catch (Exception error) when (error is InvalidOperationException or CryptographicException or FormatException or ArgumentException)
            {
                ApplyDraftManualSettings(null);
                draftCloudKeyUnavailable = error is not InvalidOperationException;
                draftCloudSetting = draftCloudKeyUnavailable ? "已保存的密钥无法解锁，请在模型设置中更新。" : error.Message;
                SetDraftCloudStatus(draftCloudSetting, "配置问题");
            }
        }
        if (!keepAuto) LoadBackground(false, DraftAutoOptions, ref draftAutoKey, ref draftAutoKeyUnavailable);
        if (!keepSentence) LoadBackground(true, DraftSentenceOptions, ref draftSentenceKey, ref draftSentenceKeyUnavailable);

        void LoadBackground(bool sentenceMode, AutoReviewOptions options, ref string key, ref bool unavailable)
        {
            key = "";
            unavailable = false;
            try
            {
                if (options.Model is { UseCandidate: false, ShareConnection: false, ProtectedKey: { Length: > 0 } secret } alternate)
                    key = UnprotectDraftCloudKey(alternate.Endpoint, secret);
                ApplyBackgroundSettings(sentenceMode, options.Enabled);
            }
            catch (Exception error) when (error is InvalidOperationException or CryptographicException or FormatException or ArgumentException)
            {
                unavailable = error is not InvalidOperationException;
                ApplyBackgroundSettings(sentenceMode, false);
                string label = sentenceMode ? "自动改句" : DraftAutoModeLabel;
                SetDraftCloudStatus(label + "连接无法加载，请检查接口及密钥。", label + "暂停");
            }
        }
        UpdateDraftCloudFooter();
    }

    private void LoadDraftCandidateSettings()
    {
        draftCandidatePreferences = new DraftCloudPreferences("", "", UseEnvironmentKey: false);
        draftCandidateKey = "";
        draftCandidateKeyUnavailable = false;
        try
        {
            draftCandidatePreferences = ReadDraftModelPreferences(draftCandidatePrefsPath) ?? draftCandidatePreferences;
            LoadDraftLocalServiceLaunch();
            draftCandidateKey = LoadDraftModelKey(draftCandidatePreferences, allowEnvironmentKey: false);
            ApplyDraftCandidateDecoder(CreateDraftCandidateDecoder(draftCandidatePreferences, draftCandidateKey));
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            ApplyDraftCandidateDecoder(null);
            draftCandidateKeyUnavailable = true;
            SetDraftStatus("本地预测密钥无法解锁，请在模型设置中更新。");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException || IsFileError(error))
        {
            ApplyDraftCandidateDecoder(null);
            SetDraftStatus(error is InvalidOperationException ? error.Message : "无法读取本地预测连接。");
        }
    }

    private static DraftCloudPreferences ReadDraftModelPreferences(string path)
    {
        if (path == null || !File.Exists(path)) return null;
        var prefs = JsonSerializer.Deserialize<DraftCloudPreferences>(File.ReadAllText(path));
        if (prefs?.Endpoint == null || prefs.Model == null) throw new JsonException();
        var batch = prefs.AutoReview;
        var sentence = prefs.SentenceReview;
        if (batch?.SentenceMode == true)
        {
            // Earlier versions used the batch slot for one mutually exclusive mode.
            sentence ??= batch;
            batch = null;
        }
        return NormalizeDraftCloudReasoning(prefs with
        {
            Endpoint = prefs.Endpoint.Trim(), Model = prefs.Model.Trim(),
            ContextBefore = Math.Clamp(prefs.ContextBefore, 0, DraftCloudContextMaximum),
            ContextAfter = Math.Clamp(prefs.ContextAfter, 0, DraftCloudContextMaximum),
            AutoReview = Normalize(batch, false),
            SentenceReview = Normalize(sentence, true)
        });

        // A disabled legacy master switch must not restart either background route.
        AutoReviewOptions Normalize(AutoReviewOptions options, bool sentenceMode) =>
            options is not { Valid: true } ? null : options with
            {
                SentenceMode = sentenceMode,
                Enabled = options.Enabled && (prefs.IndependentSwitches || prefs.Enabled == true)
            };
    }

    private static string LoadDraftModelKey(DraftCloudPreferences current, bool allowEnvironmentKey) =>
        !string.IsNullOrEmpty(current.ProtectedKey) ? UnprotectDraftCloudKey(current.Endpoint, current.ProtectedKey) :
        allowEnvironmentKey && current.UseEnvironmentKey ? CloudEnvironmentKey(current.Endpoint) : "";

    private static DraftCloudPreferences NormalizeDraftCloudReasoning(DraftCloudPreferences preferences)
    {
        string mode = TrialCloudReasoning.NormalizeProvider(preferences.ReasoningProvider);
        var profile = TrialCloudReasoning.Resolve(mode, preferences.Endpoint, preferences.Model);
        if (preferences.ReasoningProvider == null && profile.ProviderId == "auto" &&
            preferences.ReasoningEffort is "low" or "medium" or "high")
        {
            mode = "compatible";
            profile = TrialCloudReasoning.Resolve(mode, preferences.Endpoint, preferences.Model);
        }
        return preferences with { ReasoningProvider = mode, ReasoningEffort = profile.NormalizeSavedEffort(preferences.ReasoningEffort) };
    }

    private static TrialCloudDecoder CreateDraftCloudDecoder(DraftCloudPreferences settings, string key) =>
        TrialCloudDecoder.FromSettings(settings.Endpoint, settings.Model, key, settings.ReasoningEffort, settings.ReasoningProvider);

    private static TrialCloudDecoder CreateDraftCandidateDecoder(DraftCloudPreferences settings, string key)
    {
        if (settings.Endpoint.Length == 0 && settings.Model.Length == 0) return null;
        if (!Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out Uri endpoint) || !endpoint.IsLoopback)
            throw new InvalidOperationException("本地预测需要本机服务的完整接口地址。");
        return CreateDraftCloudDecoder(settings, key);
    }

    private static string CloudEnvironment(string suffix) => Environment.GetEnvironmentVariable("RIME_TRIAL_CLOUD_" + suffix)?.Trim() ?? "";

    private static string CloudEnvironmentKey(string endpoint) =>
        SameCloudEndpoint(endpoint, CloudEnvironment("ENDPOINT")) ? CloudEnvironment("API_KEY") : "";

    private static bool SameCloudEndpoint(string left, string right) =>
        Uri.TryCreate(left, UriKind.Absolute, out Uri leftUri) &&
        Uri.TryCreate(right, UriKind.Absolute, out Uri rightUri) && leftUri == rightUri;

    private bool DraftUsesLocalReviewEndpoint =>
        Uri.TryCreate(draftCloudPreferences.Endpoint, UriKind.Absolute, out Uri endpoint) && endpoint.IsLoopback;

    private string DraftReviewSwitchLabel => "手动改句";
    private const string DraftAutoModeLabel = "自动校对";
    private bool IsAutoLocal(bool sentenceMode)
    {
        var model = (sentenceMode ? DraftSentenceOptions : DraftAutoOptions).Model;
        if (model?.UseCandidate == true) return true;
        return model?.ShareConnection == false
            ? Uri.TryCreate(model.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.IsLoopback
            : DraftUsesLocalReviewEndpoint;
    }

    private bool SameAutomaticModel()
    {
        var batch = DraftAutoOptions.Model;
        var sentence = DraftSentenceOptions.Model;
        if (batch?.UseCandidate == true || sentence?.UseCandidate == true)
            return batch?.UseCandidate == true && sentence?.UseCandidate == true;
        string Address(AutoModelOptions route) => route?.ShareConnection == false ? route.Endpoint : draftCloudPreferences.Endpoint;
        string Provider(AutoModelOptions route) => route?.ShareConnection == false ? route.ReasoningProvider : draftCloudPreferences.ReasoningProvider;
        return SameCloudEndpoint(Address(batch), Address(sentence)) &&
            (batch?.Model ?? draftCloudPreferences.Model) == (sentence?.Model ?? draftCloudPreferences.Model) &&
            Provider(batch) == Provider(sentence) &&
            (batch == null ? draftCloudPreferences.ReasoningEffort : batch.ReasoningEffort) ==
            (sentence == null ? draftCloudPreferences.ReasoningEffort : sentence.ReasoningEffort);
    }

    private static byte[] DraftCloudKeyEntropy(string endpoint) => Encoding.UTF8.GetBytes("RAMREMPad.CloudKey\n" + new Uri(endpoint).AbsoluteUri);

    private static string ProtectDraftCloudKey(string endpoint, string key)
    {
        byte[] plain = Encoding.UTF8.GetBytes(key);
        try { return Convert.ToBase64String(ProtectedData.Protect(plain, DraftCloudKeyEntropy(endpoint), DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static string UnprotectDraftCloudKey(string endpoint, string key)
    {
        byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(key), DraftCloudKeyEntropy(endpoint), DataProtectionScope.CurrentUser);
        try { return DraftUtf8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void SaveDraftCloudPreferences(DraftCloudPreferences preferences) =>
        SaveDraftModelPreferences(draftCloudPrefsPath, preferences);

    private static void SaveDraftModelPreferences(string path, DraftCloudPreferences preferences)
    {
        if (path == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        WriteDraftAtomically(path, JsonSerializer.SerializeToUtf8Bytes(preferences), DraftFileDigest(path));
    }

    private void ToggleDraftCloud() => ToggleDraftReview(automatic: false);
    private void ToggleDraftAuto() => ToggleDraftReview(automatic: true);
    private void ToggleDraftSentence() => ToggleDraftReview(automatic: true, sentenceMode: true);

    private bool DraftReviewKeyUnavailable(AutoModelOptions model, bool sentenceMode) => model switch
    {
        { UseCandidate: true } => draftCandidateKeyUnavailable,
        { ShareConnection: false } => sentenceMode ? draftSentenceKeyUnavailable : draftAutoKeyUnavailable,
        _ => draftCloudKeyUnavailable
    };

    private void ToggleDraftReview(bool automatic, bool sentenceMode = false)
    {
        var current = draftCloudPreferences;
        var options = sentenceMode ? DraftSentenceOptions : DraftAutoOptions;
        bool enable = automatic ? !options.Enabled || !(sentenceMode ? SentenceReviewConfigured : AutoReviewConfigured)
            : draftDecoder == null;
        var model = automatic ? options.Model : null;
        bool needsSettings = DraftReviewKeyUnavailable(model, sentenceMode) || (model switch
        {
            { UseCandidate: true } => draftCandidateDecoder == null,
            { ShareConnection: false } => string.IsNullOrWhiteSpace(model.Endpoint) || string.IsNullOrWhiteSpace(model.Model),
            _ => current.Endpoint.Length == 0 || string.IsNullOrWhiteSpace(model?.Model ?? current.Model)
        });
        if (enable && needsSettings)
        {
            EditDraftModelSettings(candidate: false, enableAfterSave: !automatic, requestAuto: automatic, requestSentence: sentenceMode);
            return;
        }

        var next = current with { IndependentSwitches = true };
        next = !automatic ? next with { Enabled = enable } :
            sentenceMode ? next with { SentenceReview = options with { Enabled = enable } } :
            next with { AutoReview = options with { Enabled = enable } };
        try
        {
            // Stop current work even if the settings file cannot be written.
            if (!enable) ApplySwitch(this);
            var decoder = !enable ? null : automatic ? CreateConfiguredAutoDecoder(sentenceMode) : CreateDraftCloudDecoder(current, draftCloudKey);
            SaveDraftCloudPreferences(next);
            if (enable) ApplySwitch(this, decoder);
            foreach (var window in OtherDraftWindows) ApplySwitch(window);
        }
        catch (InvalidOperationException error) { SetDraftCloudStatus(error.Message, "配置问题"); }
        catch (Exception error) when (IsFileError(error))
        {
            SetDraftCloudStatus("无法保存开关状态", "保存失败");
        }
        finally { DraftEditor.Focus(); }

        void ApplySwitch(TypingWindow window, TrialCloudDecoder prepared = null)
        {
            window.draftCloudPreferences = next;
            bool run = enable && !window.DraftReviewKeyUnavailable(model, sentenceMode);
            if (automatic) window.ApplyBackgroundSettings(sentenceMode, run, prepared);
            else window.ApplyDraftManualSettings(run ? prepared ?? CreateDraftCloudDecoder(next, window.draftCloudKey) : null);
            window.UpdateDraftCloudFooter();
        }
    }

    private static TrialCloudDecoder CreateAutoDecoder(AutoModelOptions options, DraftCloudPreferences manual,
        string manualKey, string independentKey)
    {
        string endpoint = options.ShareConnection ? manual.Endpoint : options.Endpoint;
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(options.Model))
            throw new InvalidOperationException("请填写自动校对的接口和模型名称。");
        return TrialCloudDecoder.FromSettings(endpoint, options.Model, options.ShareConnection ? manualKey : independentKey,
            options.ReasoningEffort, options.ShareConnection ? manual.ReasoningProvider : options.ReasoningProvider);
    }

    private Func<TrialCloudRequest, CancellationToken, Task<string>> independentAutoDecoder, independentSentenceDecoder;
    private TrialCloudDecoder autoCandidateDecoder, sentenceCandidateDecoder;
    private bool autoCandidateRequested, sentenceCandidateRequested;
    private bool ReviewRunning => draftDecoder != null || AutoReviewConfigured || SentenceReviewConfigured;
    private bool AutoReviewConfigured => autoCandidateDecoder != null || AutoDecoder != null;
    private bool SentenceReviewConfigured => sentenceCandidateDecoder != null || SentenceDecoder != null;
    private Func<TrialCloudRequest, CancellationToken, Task<string>> AutoDecoder =>
        independentAutoDecoder ?? (DraftAutoOptions.Model == null ? draftDecoder : null);
    private Func<TrialCloudRequest, CancellationToken, Task<string>> SentenceDecoder =>
        independentSentenceDecoder ?? (DraftSentenceOptions.Model == null ? draftDecoder : null);

    private void RefreshAutoCandidateRoute()
    {
        if (autoCandidateRequested) ApplyDraftAutoSettings(true);
        if (sentenceCandidateRequested) ApplyDraftSentenceSettings(true);
    }

    private void ApplyDraftCloudSettings(TrialCloudDecoder decoder, bool enableAuto = false, bool enableSentence = false)
    {
        ApplyDraftManualSettings(decoder);
        ApplyDraftAutoSettings(enableAuto);
        ApplyDraftSentenceSettings(enableSentence);
    }

    private void ApplyDraftManualSettings(TrialCloudDecoder decoder)
    {
        CancelDraftReviewRequests(automatic: false);
        string model = draftCloudPreferences.Model;
        draftDecoder = decoder == null ? null : async (request, cancellation) =>
            (await DecodeAndRecordDraftCloudAsync(decoder, model, request, cancellation)).Replacement;
        draftCloudSetting = null;
        UpdateDraftReviewSwitchDescription();
        SizeDraftFooterContent();
        UpdateDraftCloudFooter();
        QueueDraftChrome();
    }

    private TrialCloudDecoder CreateConfiguredAutoDecoder(bool sentenceMode = false)
    {
        var model = (sentenceMode ? DraftSentenceOptions : DraftAutoOptions).Model;
        if (model?.UseCandidate == true) return draftCandidateKeyUnavailable ? null : draftCandidateDecoder;
        if (DraftReviewKeyUnavailable(model, sentenceMode))
            throw new InvalidOperationException("已保存的密钥无法解锁，请在模型设置中更新。");
        return model != null ? CreateAutoDecoder(model, draftCloudPreferences, draftCloudKey,
            sentenceMode ? draftSentenceKey : draftAutoKey) : CreateDraftCloudDecoder(draftCloudPreferences, draftCloudKey) ??
            throw new InvalidOperationException("请先填写改句接口和模型名。");
    }

    private void ApplyDraftAutoSettings(bool enableAuto, TrialCloudDecoder prepared = null) =>
        ApplyBackgroundSettings(false, enableAuto, prepared);

    private void ApplyDraftSentenceSettings(bool enableSentence, TrialCloudDecoder prepared = null) =>
        ApplyBackgroundSettings(true, enableSentence, prepared);

    private void ApplyBackgroundSettings(bool sentenceMode, bool enable, TrialCloudDecoder prepared = null)
    {
        var options = sentenceMode ? DraftSentenceOptions : DraftAutoOptions;
        enable &= options.Enabled;
        var alternate = options.Model;
        bool candidate = enable && alternate?.UseCandidate == true;
        var decoder = enable ? prepared ?? CreateConfiguredAutoDecoder(sentenceMode) : null;
        CancelDraftReviewRequests(automatic: true, sentenceMode: sentenceMode);
        // Even when sharing a connection, each background route owns its requests and server reference.
        string model = alternate?.Model ?? draftCloudPreferences.Model;
        Func<TrialCloudRequest, CancellationToken, Task<string>> decode = candidate || decoder == null ? null :
            async (request, cancellation) => (await DecodeAndRecordDraftCloudAsync(decoder, model, request, cancellation)).Replacement;
        if (sentenceMode)
        {
            sentenceCandidateRequested = candidate;
            sentenceCandidateDecoder = candidate ? decoder : null;
            independentSentenceDecoder = decode;
        }
        else
        {
            autoCandidateRequested = candidate;
            autoCandidateDecoder = candidate ? decoder : null;
            independentAutoDecoder = decode;
        }
        SetAutoLocalService(decoder, candidate ? draftLocalServiceLaunch :
            alternate?.ShareConnection == false ? alternate.Launcher : null, sentenceMode);
        if (candidate && decoder == null)
            SetDraftCloudStatus("请先配置本地预测模型，不会切换到其他接口。", sentenceMode ? "自动改句暂停" : "自动校对暂停");
        UpdateDraftReviewSwitchDescription();
        SizeDraftFooterContent();
        UpdateDraftCloudFooter();
        QueueDraftChrome();
    }

    private void CancelDraftReviewRequests(bool automatic, bool sentenceMode = false)
    {
        bool Matches(TrialDraftSession.Review item) =>
            item.Automatic == automatic && (!automatic || item.SentenceMode == sentenceMode);
        foreach (DraftTab tab in draftTabs)
        {
            if (!automatic) StopDraftProofread(tab);
            if (automatic) (sentenceMode ? tab.Session.SentenceQueue : tab.Session.AutoQueue).Clear();
            foreach (var review in tab.Session.Reviews.Where(Matches).ToArray())
            {
                var running = review.Request;
                review.Request = null;
                running?.Cancel();
                if (automatic && (running != null || review.Stale)) tab.Session.Reviews.Remove(review);
            }
            // An undone correction still protects its range when a document is reviewed again.
            if (automatic)
                foreach (var reply in tab.Replies.Where(reply => Matches(reply.Review)))
                    tab.Session.Reviews.Remove(reply.Review);
            tab.Replies.RemoveAll(reply => Matches(reply.Review));
        }
    }

    private void ShowDraftModelSettings(bool candidate = false) => EditDraftModelSettings(candidate, enableAfterSave: false);

    private static (string Label, string Address)[] DraftConnectionPresets(bool candidate) =>
        new[] { (Label: "自定义", Address: "") }
            .Concat(TrialCloudReasoning.EndpointPresets.Where(entry => !candidate || new Uri(entry.Address).IsLoopback))
            .ToArray();

    private static int DraftConnectionPresetIndex((string Label, string Address)[] presets, string address) =>
        Math.Max(0, Array.FindIndex(presets, entry => SameCloudEndpoint(address.Trim(), entry.Address)));

    private sealed record AutomaticSettingsPage(TableLayoutPanel Page, DraftSettingsChoice Route,
        Func<bool> IsCloud, Func<bool, (AutoModelOptions Options, string Key)> ReadModel, Func<AutoReviewOptions> ReadOptions,
        Action Refresh, Func<bool> Changed);

    private void EditDraftModelSettings(bool candidate, bool enableAfterSave, bool requestAuto = false, bool requestSentence = false)
    {
        bool requestedCandidate = candidate;
        int Px(int units) => DraftPopupPixels(units);
        Rectangle available = Screen.FromControl(this).WorkingArea;
        var palette = DraftPalette.Current;
        bool highContrast = SystemInformation.HighContrast;
        Color paper = highContrast ? SystemColors.Window : palette.Paper;
        Color fieldPaper = highContrast ? SystemColors.Window : palette.PopupPaper;
        Color ink = highContrast ? SystemColors.WindowText : palette.Ink;
        Color secondary = highContrast ? SystemColors.WindowText : palette.SecondaryInk;
        Color rule = highContrast ? SystemColors.WindowText : palette.Rule;
        using var dialog = CreateDraftToolDialog("模型设置",
            new Size(Math.Min(Px(590), available.Width - Px(28)), Math.Min(Px(421), available.Height - Px(42))), ink, paper,
            minimum: new Size(Px(550), Px(286)));
        using var headingFont = new Font(Font, FontStyle.Bold);
        using var detailFont = new Font(Font.FontFamily, Font.Size * 0.9f, FontStyle.Regular, Font.Unit);
        var content = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 4, Dock = DockStyle.Fill, Margin = Padding.Empty
        };
        content.SuspendLayout();
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        dialog.Controls.Add(content);
        var header = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 1, AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty,
            Padding = new Padding(Px(24), Px(14), Px(24), Px(3))
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        content.Controls.Add(header, 0, 0);
        var groups = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty
        };
        var candidatePurpose = Button("本地预测", DraftSettingsButtonStyle.Subtle, 84, 32, cloud: false);
        var autoTab = Button(DraftAutoModeLabel, DraftSettingsButtonStyle.Subtle, 84, 32);
        var sentenceTab = Button("自动改句", DraftSettingsButtonStyle.Subtle, 84, 32);
        var reviewPurpose = Button("手动改句", DraftSettingsButtonStyle.Subtle, 84, 32);
        var purposes = new[] { candidatePurpose, reviewPurpose, sentenceTab, autoTab };
        foreach (var tab in purposes) tab.Margin = new Padding(0, 0, Px(4), 0);
        groups.Controls.AddRange(purposes);
        header.Controls.Add(groups, 0, 0);
        var pages = new FlowLayoutPanel
        {
            AutoSize = true, Anchor = AnchorStyles.Right, WrapContents = false, Margin = Padding.Empty
        };
        var connectionTab = Button("连接", DraftSettingsButtonStyle.Subtle, 62, 32);
        var parametersTab = Button("参数", DraftSettingsButtonStyle.Subtle, 62, 32);
        parametersTab.Margin = new Padding(Px(5), 0, 0, 0);
        pages.Controls.Add(connectionTab);
        pages.Controls.Add(parametersTab);
        header.Controls.Add(pages, 1, 0);
        using var connectionPage = Page();
        using var parametersPage = Page();
        using var batchPage = Page();
        using var sentencePage = Page();
        var pageHost = new Panel { AutoScroll = true };
        // Defer autosizing until all rows and the initial page visibility are known.
        pageHost.SuspendLayout();
        connectionPage.SuspendLayout();
        parametersPage.SuspendLayout();
        content.Controls.Add(new DraftScrollFrame(pageHost, horizontal: true) { Dock = DockStyle.Fill, Margin = Padding.Empty }, 0, 1);
        pageHost.Controls.Add(connectionPage);
        pageHost.Controls.Add(parametersPage);
        pageHost.Controls.Add(batchPage);
        pageHost.Controls.Add(sentencePage);
        AutomaticSettingsPage batch = null, sentence = null, activeAuto = null;
        bool activeCloud = !candidate;

        void FitModelDialog()
        {
            if (dialog.UserResized) return;
            int natural = activeAuto == null ? Px(421) : Math.Max(Px(274),
                activeAuto.Page.GetPreferredSize(new Size(dialog.DisplayRectangle.Width, 0)).Height + Px(118));
            if (candidate)
                natural = Math.Max(natural, connectionPage.GetPreferredSize(new Size(dialog.DisplayRectangle.Width, 0)).Height + Px(118));
            int height = Math.Min(natural, available.Height - Px(42)) + dialog.Padding.Vertical;
            if (dialog.ClientSize.Height == height) return;
            dialog.ClientSize = new Size(dialog.ClientSize.Width, height);
            if (dialog.Visible && dialog.Bottom > available.Bottom)
                dialog.Top = Math.Max(available.Top, available.Bottom - dialog.Height);
        }
        var current = PreferencesFor(candidate);
        var endpoint = NewTextBox("接口地址", current.Endpoint, "https://…/v1/chat/completions");
        var model = NewTextBox("模型名称", current.Model, "填写服务中的模型名");
        var key = NewTextBox("API 密钥", "", "");
        key.UseSystemPasswordChar = true;
        var preset = new DraftSettingsChoice(this) { AccessibleName = "连接预设" };
        Row(connectionPage, 0, preset.AccessibleName, ChoiceSurface(preset));
        Row(connectionPage, 1, endpoint.AccessibleName, InputSurface(endpoint));
        Row(connectionPage, 2, model.AccessibleName, InputSurface(model));
        Row(connectionPage, 3, key.AccessibleName, InputSurface(key));
        var keyOptions = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = Padding.Empty, Font = detailFont
        };
        var rememberKey = new DraftModelSwitch
        {
            Text = "记住密钥", AccessibleDescription = "为当前 Windows 用户记住密钥",
            Cloud = true,
            AutoSize = true, Margin = new Padding(0, 0, Px(9), 0), Cursor = Cursors.Hand
        };
        var clearKey = Button("清除现有密钥", DraftSettingsButtonStyle.Subtle, 110, 27);
        bool clearingKey = false;
        string reviewKeySource = null;
        clearKey.Click += (_, _) =>
        {
            clearingKey = !clearingKey;
            UpdateKeyControls();
        };
        keyOptions.Controls.Add(rememberKey);
        keyOptions.Controls.Add(clearKey);
        connectionPage.Controls.Add(keyOptions, 1, 4);
        var reuseReviewConnection = Button("沿用手动改句的本机连接", DraftSettingsButtonStyle.Subtle, 206, 29, cloud: false);
        reuseReviewConnection.Anchor = AnchorStyles.Left;
        reuseReviewConnection.Margin = new Padding(0, Px(6), 0, 0);
        connectionPage.Controls.Add(reuseReviewConnection, 1, 5);
        LocalServiceLaunch savedLauncher = draftLocalServiceLaunch;
        LocalServiceLaunch launcher = savedLauncher;
        bool updatingLauncher = false;
        var (launchOptions, manageLauncher, editLauncher) = LaunchControls("本地预测");
        FullRow(connectionPage, launchOptions, 6);
        string savedWholeSyllables = DraftWholeSyllables.ToString(CultureInfo.InvariantCulture);
        var wholeSyllables = NewTextBox("整句生成上限", savedWholeSyllables, $"{MinimumWholeSyllables}–{MaximumWholeSyllables}");
        Row(connectionPage, 7, wholeSyllables.AccessibleName, CompactField(InputSurface(wholeSyllables, "字"), 40));
        foreach (Control control in connectionPage.Controls)
            if (connectionPage.GetRow(control) == 7) control.Margin = new Padding(0, Px(9), 0, 0);
        (FlowLayoutPanel Panel, DraftModelSwitch Toggle, DraftSettingsButton Edit) LaunchControls(string purpose)
        {
            var panel = new FlowLayoutPanel
            {
                AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, Px(6), 0, 0)
            };
            var toggle = new DraftModelSwitch
            {
                Text = "随 RAMREMPad 启停", AutoSize = true, Margin = new Padding(0, 0, Px(8), 0),
                AccessibleDescription = $"打开{purpose}时启动服务，最后一个使用它的功能关闭时停止由本应用启动的服务",
                Cursor = Cursors.Hand
            };
            var edit = Button("选择程序…", DraftSettingsButtonStyle.Outline, 111, 30, cloud: false);
            panel.Controls.AddRange(new Control[] { toggle, edit });
            return (panel, toggle, edit);
        }
        endpoint.TextChanged += (_, _) => UpdateKeyControls();
        endpoint.TextChanged += (_, _) => UpdateLaunchControls();

        void UpdateKeyControls()
        {
            string address = endpoint.Text.Trim();
            bool same = SameCloudEndpoint(address, current.Endpoint);
            bool inherited = candidate && CanUseReviewKey(address, reviewKeySource);
            bool hasKey = inherited || (same && (current.ProtectedKey != null || KeyFor(candidate).Length > 0));
            bool removing = (same || inherited) && clearingKey;
            string hint = removing ? "保存时清除密钥" : same && KeyUnavailable(candidate) ? "请更新已保存的密钥" :
                inherited ? "留空沿用手动改句的密钥" :
                hasKey ? "留空沿用现有密钥" : "接口需要时填写";
            key.PlaceholderText = key.AccessibleDescription = hint;
            key.ReadOnly = removing;
            key.TabStop = !removing;
            rememberKey.Enabled = !removing && PathFor(candidate) != null;
            clearKey.Visible = hasKey;
            clearKey.Selected = removing;
            clearKey.Text = removing ? "撤销清除密钥" : "清除现有密钥";
        }

        var modes = TrialCloudReasoning.Providers.ToArray();
        var mode = new DraftSettingsChoice(this) { AccessibleName = "接口类型" };
        mode.SetOptions(modes.Select(item => item.Label).ToArray(),
            Math.Max(0, Array.FindIndex(modes, item => item.Id == current.ReasoningProvider)));
        var effort = new DraftSettingsChoice(this) { AccessibleName = "推理选项" };
        var queryEfforts = Button("查询档位", DraftSettingsButtonStyle.Subtle, 92, 32);
        queryEfforts.Visible = false;
        queryEfforts.Font = detailFont;
        queryEfforts.Anchor = AnchorStyles.Left;
        queryEfforts.Margin = new Padding(Px(9), 0, 0, 0);
        (string Id, string Label)[] effortOptions = Array.Empty<(string, string)>();
        string preferredEffort = current.ReasoningEffort;

        FullRow(parametersPage, PageTitle("推理"), 0);
        Row(parametersPage, 1, mode.AccessibleName, CompactField(ChoiceSurface(mode), 65));
        Row(parametersPage, 2, effort.AccessibleName, CompactField(ChoiceSurface(effort), 65, queryEfforts));
        var contextTitle = PageTitle("手动改句上下文");
        contextTitle.Margin = new Padding(0, Px(9), 0, Px(9));
        FullRow(parametersPage, contextTitle, 3);
        var before = ContextLength("前文字符数", current.ContextBefore);
        var after = ContextLength("后文字符数", current.ContextAfter);
        Row(parametersPage, 4, before.AccessibleName, CompactField(InputSurface(before, "字"), 37));
        Row(parametersPage, 5, after.AccessibleName, CompactField(InputSurface(after, "字"), 37));

        var presets = DraftConnectionPresets(candidate);
        preset.OptionIsCloud = index => !candidate && !Loopback(index == 0 ? endpoint.Text : presets[index].Address);
        endpoint.TextChanged += (_, _) => UpdatePresetSelection();
        preset.SelectionChangeCommitted += (_, _) =>
        {
            if (preset.SelectedIndex == 0)
            {
                endpoint.Focus();
                return;
            }
            string address = presets[preset.SelectedIndex].Address;
            if (SameCloudEndpoint(endpoint.Text.Trim(), address)) return;
            preferredEffort = null;
            mode.SelectedIndex = 0;
            endpoint.Text = address;
            model.Clear();
            key.Clear();
            model.Focus();
        };

        void UpdatePresetSelection() => preset.SelectedIndex = DraftConnectionPresetIndex(presets, endpoint.Text);

        var feedback = new Label
        {
            AutoSize = true, Dock = DockStyle.Top, Font = detailFont, ForeColor = ink, Visible = false,
            Margin = new Padding(Px(24), Px(5), Px(24), Px(9)), AccessibleName = "模型设置反馈"
        };
        feedback.TextChanged += (_, _) => feedback.Visible = feedback.Text.Length > 0;
        content.Controls.Add(feedback, 0, 2);
        content.SizeChanged += (_, _) => feedback.MaximumSize =
            new Size(Math.Max(1, content.ClientSize.Width - feedback.Margin.Horizontal), 0);

        var footer = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, Dock = DockStyle.Fill,
            AutoSize = true, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = rule, Margin = Padding.Empty }, 0, 0);
        var actions = new TableLayoutPanel
        {
            ColumnCount = 4, RowCount = 1, Dock = DockStyle.Fill, AutoSize = true,
            Padding = new Padding(Px(24), Px(10), Px(24), Px(12)), Margin = Padding.Empty
        };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var test = Button("测试连接", DraftSettingsButtonStyle.Outline, 98, 35);
        var cancel = Button("取消", DraftSettingsButtonStyle.Subtle, 62, 35);
        cancel.DialogResult = DialogResult.Cancel;
        cancel.Margin = new Padding(0, 0, Px(8), 0);
        var save = Button("保存设置", DraftSettingsButtonStyle.Primary, 98, 35);
        actions.Controls.Add(test, 0, 0);
        actions.Controls.Add(cancel, 2, 0);
        actions.Controls.Add(save, 3, 0);
        footer.Controls.Add(actions, 0, 1);
        content.Controls.Add(footer, 0, 3);
        dialog.AcceptButton = save;
        dialog.CancelButton = cancel;
        dialog.ActiveControl = candidate ? candidatePurpose : reviewPurpose;

        using var testing = new CancellationTokenSource();
        dialog.FormClosed += (_, _) => testing.Cancel();
        int settingsRevision = 0;
        void AutoConnectionChanged(object sender, EventArgs args)
        {
            settingsRevision++;
            feedback.Text = "";
        }
        wholeSyllables.TextChanged += AutoConnectionChanged;
        manageLauncher.CheckedChanged += (_, _) =>
        {
            if (updatingLauncher) return;
            if (manageLauncher.Checked && string.IsNullOrWhiteSpace(launcher?.Executable))
            {
                ConfigureLauncher();
                return;
            }
            if (launcher == null) return;
            launcher = launcher with { Enabled = manageLauncher.Checked, Endpoint = endpoint.Text.Trim() };
            settingsRevision++;
            feedback.Text = "";
            UpdateLaunchControls();
        };
        editLauncher.Click += (_, _) => ConfigureLauncher();
        bool catalogLoading = false;
        var savedCandidateFields = InitialFields(true);
        var savedReviewFields = InitialFields(false);
        var candidateFields = savedCandidateFields;
        var reviewFields = savedReviewFields;
        void ShowPage(bool parameters, AutomaticSettingsPage automatic = null)
        {
            pageHost.SuspendLayout();
            activeAuto = automatic;
            automatic?.Refresh();
            bool manual = !candidate && automatic == null;
            parameters &= manual;
            pages.Visible = manual;
            connectionTab.Selected = connectionPage.Visible = !parameters && automatic == null;
            parametersTab.Selected = parametersPage.Visible = parameters;
            reviewPurpose.Selected = manual;
            autoTab.Selected = batchPage.Visible = automatic?.Page == batchPage;
            sentenceTab.Selected = sentencePage.Visible = automatic?.Page == sentencePage;
            feedback.Text = "";
            settingsRevision++;
            RefreshColors();
            FitModelDialog();
            pageHost.ResumeLayout();
            pageHost.AutoScrollPosition = Point.Empty;
        }

        static bool Loopback(string value) => Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var address) && address.IsLoopback;
        bool ManualCloud() => !Loopback(candidate ? reviewFields.Endpoint : endpoint.Text);
        void RefreshColors()
        {
            // An unopened tab still reflects its saved route and any edits to the shared endpoint.
            bool AutomaticCloud(AutomaticSettingsPage panel, AutoModelOptions saved) =>
                panel?.IsCloud() ?? (saved switch
                {
                    { UseCandidate: true } => false,
                    { ShareConnection: false } => !Loopback(saved.Endpoint),
                    _ => ManualCloud()
                });
            reviewPurpose.Cloud = ManualCloud();
            autoTab.Cloud = AutomaticCloud(batch, DraftAutoOptions.Model);
            sentenceTab.Cloud = AutomaticCloud(sentence, DraftSentenceOptions.Model);
            activeCloud = !candidate && (activeAuto?.IsCloud() ?? reviewPurpose.Cloud);
            groups.SuspendLayout();
            int index = 0;
            foreach (var tab in purposes.OrderBy(tab => tab.Cloud))
            {
                if (groups.Controls.GetChildIndex(tab) != index) groups.Controls.SetChildIndex(tab, index);
                tab.TabIndex = index++;
            }
            groups.ResumeLayout();
            ApplySource(pages);
            ApplySource(actions);
            ApplySource(activeAuto?.Page ?? (parametersTab.Selected ? parametersPage : connectionPage));
            void ApplySource(Control owner)
            {
                foreach (Control control in owner.Controls)
                {
                    if (control is DraftSettingsButton button)
                    {
                        button.ModelColors = true;
                        button.Cloud = activeCloud;
                    }
                    else if (control is DraftModelSwitch toggle)
                    {
                        toggle.Footer = true;
                        toggle.Cloud = activeCloud;
                    }
                    else if (control.HasChildren) ApplySource(control);
                }
            }
        }

        AutomaticSettingsPage BuildAutomaticPage(bool bySentence, TableLayoutPanel autoPage)
        {
            autoPage.SuspendLayout();
            var originalAuto = bySentence ? DraftSentenceOptions : DraftAutoOptions;
            string savedKey = bySentence ? draftSentenceKey : draftAutoKey;
            bool keyUnavailable = bySentence ? draftSentenceKeyUnavailable : draftAutoKeyUnavailable;
            bool requested = requestAuto && requestSentence == bySentence;
            string title = bySentence ? "自动改句" : DraftAutoModeLabel;
            var autoEnable = AutoSwitch(bySentence ? "断句时自动改句" : "校对全文及新输入", requested || originalAuto.Enabled);
            var protect = AutoSwitch("保护手选和形码", originalAuto.ProtectSelections);
            var autoSwitches = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty };
            autoSwitches.Controls.AddRange(new Control[] { autoEnable, protect });
            FullRow(autoPage, autoSwitches, 0);
            var minBatch = bySentence ? null : AutoNumber("分批起点", originalAuto.Minimum, "字", 2);
            var maxBatch = bySentence ? null : AutoNumber("每批上限", originalAuto.Maximum, "字", 3);
            var idle = bySentence ? null : AutoNumber("停顿送出", originalAuto.PauseSeconds, "秒", 4);
            var autoBefore = AutoNumber("前文长度", originalAuto.Before, "字", 5);
            var autoAfter = AutoNumber("后文长度", originalAuto.After, "字", 6);
            var previousModel = originalAuto.Model;
            var routing = new DraftSettingsChoice(this) { AccessibleName = "模型选择" };
            routing.SetOptions(new[] { "沿用手动改句模型", "沿用本地预测模型", "共用手动改句接口，另选模型", "独立接口和密钥" },
                previousModel == null ? 0 : previousModel.UseCandidate ? LocalRoute : previousModel.ShareConnection ? SharedRoute : IndependentRoute);
            Row(autoPage, 1, routing.AccessibleName, ChoiceSurface(routing));
            var autoModelPage = Page();
            autoModelPage.SuspendLayout();
            autoModelPage.Padding = Padding.Empty;
            FullRow(autoPage, autoModelPage, 7);
            var alternateEndpoint = NewTextBox("校对接口", previousModel?.Endpoint, "https://…/v1/chat/completions");
            var alternateName = NewTextBox("校对模型名", previousModel?.Model, "输入服务中的模型名称");
            var alternateKey = NewTextBox("校对密钥", "", "接口需要时填写");
            alternateKey.UseSystemPasswordChar = true;
            var autoMode = new DraftSettingsChoice(this) { AccessibleName = "校对接口类型" };
            autoMode.SetOptions(modes.Select(item => item.Label).ToArray(),
                Math.Max(0, Array.FindIndex(modes, item => item.Id == previousModel?.ReasoningProvider)));
            var autoEffort = new DraftSettingsChoice(this) { AccessibleName = "校对推理档位" };
            var autoPresets = DraftConnectionPresets(false);
            var autoPreset = new DraftSettingsChoice(this) { AccessibleName = "校对连接预设" };
            autoPreset.SetOptions(autoPresets.Select(entry => entry.Label).ToArray(), 0);
            var autoRemember = AutoSwitch("记住密钥", previousModel?.ProtectedKey != null || savedKey.Length == 0);
            var autoClear = AutoSwitch("清除已有密钥", false);
            var autoKeyOptions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = Padding.Empty };
            autoKeyOptions.Controls.AddRange(new Control[] { autoRemember, autoClear });
            Row(autoModelPage, 1, "连接预设", ChoiceSurface(autoPreset));
            Row(autoModelPage, 2, "接口地址", InputSurface(alternateEndpoint));
            Row(autoModelPage, 3, "模型名称", InputSurface(alternateName));
            Row(autoModelPage, 4, "接口类型", CompactField(ChoiceSurface(autoMode), 77));
            Row(autoModelPage, 5, "推理档位", CompactField(ChoiceSurface(autoEffort), 77));
            Row(autoModelPage, 6, "API 密钥", InputSurface(alternateKey));
            autoModelPage.Controls.Add(autoKeyOptions, 1, 7);
            LocalServiceLaunch autoLauncher = previousModel is { ShareConnection: false, UseCandidate: false }
                ? previousModel.Launcher : null;
            var (autoLaunchOptions, manageAutoLauncher, editAutoLauncher) = LaunchControls(title);
            autoLaunchOptions.Margin = new Padding(0, 0, 0, Px(9));
            autoModelPage.Controls.Add(autoLaunchOptions, 1, 8);
            string autoPreferred = previousModel?.ReasoningEffort;
            (string Id, string Label)[] autoLevels = Array.Empty<(string, string)>();
            autoEffort.SelectionChangeCommitted += (_, _) => autoPreferred = autoLevels[autoEffort.SelectedIndex].Id;
            bool SameAlternate() => previousModel is { ShareConnection: false, UseCandidate: false } &&
                SameCloudEndpoint(alternateEndpoint.Text.Trim(), previousModel.Endpoint);
            bool showAutoLauncher = false;
            LocalServiceLaunch BoundAutoLauncher() => showAutoLauncher &&
                SameCloudEndpoint(alternateEndpoint.Text.Trim(), autoLauncher?.Endpoint) ? autoLauncher : null;

            void RefreshAutoModel(bool resize = true)
            {
                bool own = routing.SelectedIndex == IndependentRoute;
                bool shared = routing.SelectedIndex == SharedRoute;
                showAutoLauncher = own && Uri.TryCreate(alternateEndpoint.Text.Trim(), UriKind.Absolute, out var address) &&
                    address.IsLoopback && address.Scheme is ("http" or "https") && address.UserInfo.Length == 0 && address.Fragment.Length == 0;
                bool details = own || shared;
                autoPage.SuspendLayout();
                foreach (Control field in autoPage.Controls)
                    if (autoPage.GetRow(field) == 6) field.Visible = routing.SelectedIndex != LocalRoute;
                autoModelPage.Visible = details;
                autoModelPage.SuspendLayout();
                foreach (Control control in autoModelPage.Controls)
                {
                    int row = autoModelPage.GetRow(control);
                    control.Visible = row == 8 ? showAutoLauncher : own || shared && row is 3 or 5;
                }
                var bound = BoundAutoLauncher();
                updatingLauncher = true;
                try
                {
                    manageAutoLauncher.Checked = bound?.Enabled == true;
                    editAutoLauncher.Text = string.IsNullOrWhiteSpace(bound?.Executable) ? "选择程序…" : "启动设置…";
                }
                finally { updatingLauncher = false; }
                autoPreset.SelectedIndex = DraftConnectionPresetIndex(autoPresets, alternateEndpoint.Text);
                bool hasKey = SameAlternate() && (savedKey.Length > 0 || previousModel?.ProtectedKey != null);
                autoClear.Visible = hasKey;
                alternateKey.ReadOnly = hasKey && autoClear.Checked;
                alternateKey.PlaceholderText = alternateKey.ReadOnly ? "保存时清除密钥" :
                    hasKey ? "留空沿用已有校对密钥" : "接口需要时填写";
                var profile = TrialCloudReasoning.Resolve(own ? modes[autoMode.SelectedIndex].Id : CurrentMode(),
                    own ? alternateEndpoint.Text : endpoint.Text, alternateName.Text);
                autoLevels = profile.Options.ToArray();
                autoEffort.SetOptions(autoLevels.Select(level => level.Label).ToArray(),
                    Math.Max(0, Array.FindIndex(autoLevels, level => level.Id == profile.NormalizeSavedEffort(autoPreferred))));
                autoEffort.Enabled = autoLevels.Length > 1;
                autoModelPage.ResumeLayout(true);
                autoPage.ResumeLayout(true);
                if (resize && activeAuto?.Page == autoPage)
                {
                    RefreshColors();
                    FitModelDialog();
                }
            }

            autoPreset.SelectionChangeCommitted += (_, _) =>
            {
                if (autoPreset.SelectedIndex == 0) { alternateEndpoint.Focus(); return; }
                string address = autoPresets[autoPreset.SelectedIndex].Address;
                if (SameCloudEndpoint(alternateEndpoint.Text, address)) return;
                autoMode.SelectedIndex = 0;
                alternateEndpoint.Text = address;
                alternateName.Clear();
                alternateName.Focus();
            };
            alternateEndpoint.TextChanged += (_, _) =>
            {
                alternateKey.Clear();
                autoClear.Checked = false;
                RefreshAutoModel();
            };
            alternateName.TextChanged += (_, _) => RefreshAutoModel();
            routing.SelectedIndexChanged += (_, _) => RefreshAutoModel();
            autoMode.SelectedIndexChanged += (_, _) => RefreshAutoModel();
            autoClear.CheckedChanged += (_, _) => RefreshAutoModel();

            (AutoModelOptions Options, string Key) ReadAutoModel(bool persist)
            {
                if (routing.SelectedIndex == 0) return (null, "");
                if (routing.SelectedIndex == LocalRoute) return (new AutoModelOptions(false, "", null, UseCandidate: true), "");
                bool own = routing.SelectedIndex == IndependentRoute;
                string address = own ? alternateEndpoint.Text.Trim() : null;
                string name = alternateName.Text.Trim();
                string level = autoLevels[autoEffort.SelectedIndex].Id;
                if (!own) return (new AutoModelOptions(true, name, level), "");
                string typed = alternateKey.Text.Trim();
                if (keyUnavailable && SameAlternate() && !autoClear.Checked && typed.Length == 0)
                    throw new InvalidOperationException(title + "的密钥无法解锁，请重新输入或清除密钥。");
                string session = SameAlternate() && autoClear.Checked ? "" :
                    typed.Length > 0 ? typed : SameAlternate() ? savedKey : "";
                string provider = modes[autoMode.SelectedIndex].Id;
                if (TrialCloudDecoder.FromSettings(address, name, session, level, provider) == null)
                    throw new InvalidOperationException("请填写" + title + "的接口和模型名称。");
                string secret = null;
                if (persist && autoRemember.Checked && session.Length > 0)
                    secret = SameAlternate() && session == savedKey && previousModel?.ProtectedKey != null
                        ? previousModel.ProtectedKey : ProtectDraftCloudKey(address, session);
                var launch = ValidateDraftLocalServiceLaunch(BoundAutoLauncher(), address);
                return (new AutoModelOptions(false, name, level, address, secret, provider, Launcher: launch), session);
            }

            DraftModelSwitch AutoSwitch(string label, bool value) => new()
            {
                Text = label, AccessibleName = label, Cloud = true, AutoSize = true, Checked = value,
                Margin = new Padding(0, 0, Px(20), Px(10)), Cursor = Cursors.Hand
            };
            TextBox AutoNumber(string label, int value, string unit, int row)
            {
                var input = ContextLength(label, value);
                Row(autoPage, row, label, CompactField(InputSurface(input, unit), 40));
                return input;
            }
            AutoReviewOptions ReadAutoOptions()
            {
                int Number(TextBox input) => ReadContextLength(input.Text, input.AccessibleName);
                var options = new AutoReviewOptions(autoEnable.Checked, bySentence ? originalAuto.Minimum : Number(minBatch),
                    bySentence ? originalAuto.Maximum : Number(maxBatch), bySentence ? originalAuto.PauseSeconds : Number(idle),
                    Number(autoBefore), routing.SelectedIndex == LocalRoute ? originalAuto.After : Number(autoAfter),
                    protect.Checked, SentenceMode: bySentence);
                if (!options.Valid)
                    throw new InvalidOperationException("分批起点和上限须为 2 到 1500 字，起点不能超过上限。停顿须为 1 到 120 秒。");
                return options;
            }

            bool IsCloud() => RouteIsCloud(routing.SelectedIndex);
            bool RouteIsCloud(int route) => route switch
            {
                LocalRoute => false,
                IndependentRoute => !Loopback(alternateEndpoint.Text),
                _ => ManualCloud()
            };

            bool changed = requested;
            routing.OptionIsCloud = RouteIsCloud;
            autoPreset.OptionIsCloud = index => !Loopback(index == 0 ? alternateEndpoint.Text : autoPresets[index].Address);
            void MarkChanged(object sender, EventArgs args) => changed = true;
            foreach (var input in new[] { minBatch, maxBatch, idle, autoBefore, autoAfter, alternateEndpoint, alternateName, alternateKey })
                if (input != null) input.TextChanged += MarkChanged;
            foreach (var toggle in new[] { autoEnable, protect, autoRemember, autoClear })
                toggle.CheckedChanged += MarkChanged;
            foreach (var choice in new[] { routing, autoMode, autoEffort, autoPreset })
                choice.SelectionChangeCommitted += MarkChanged;

            routing.SelectedIndexChanged += AutoConnectionChanged;
            alternateEndpoint.TextChanged += AutoConnectionChanged;
            alternateName.TextChanged += AutoConnectionChanged;
            alternateKey.TextChanged += AutoConnectionChanged;
            autoClear.CheckedChanged += AutoConnectionChanged;
            manageAutoLauncher.CheckedChanged += (_, _) =>
            {
                if (updatingLauncher || !showAutoLauncher) return;
                var bound = BoundAutoLauncher();
                if (manageAutoLauncher.Checked && string.IsNullOrWhiteSpace(bound?.Executable))
                {
                    ConfigureAutomaticLauncher();
                    return;
                }
                if (bound == null) return;
                changed = true;
                autoLauncher = bound with { Enabled = manageAutoLauncher.Checked };
                settingsRevision++;
                feedback.Text = "";
                RefreshAutoModel();
            };
            editAutoLauncher.Click += (_, _) => ConfigureAutomaticLauncher();

            void ConfigureAutomaticLauncher()
            {
                var edited = ConfigureLauncherSettings(alternateEndpoint.Text.Trim(), BoundAutoLauncher(), manageAutoLauncher.Checked);
                if (edited != null)
                {
                    changed = true;
                    autoLauncher = edited;
                }
                RefreshAutoModel();
            }
            autoModelPage.ResumeLayout();
            autoPage.ResumeLayout();
            return new(autoPage, routing, IsCloud, ReadAutoModel, ReadAutoOptions, () => RefreshAutoModel(false), () => changed);
        }

        // Keep each page for this dialog only, so edits survive tab switches but Cancel discards them.
        AutomaticSettingsPage AutomaticPage(bool bySentence) => bySentence
            ? sentence ??= BuildAutomaticPage(true, sentencePage)
            : batch ??= BuildAutomaticPage(false, batchPage);
        connectionTab.Click += (_, _) => ShowPage(false);
        parametersTab.Click += (_, _) => ShowPage(true);
        endpoint.TextChanged += (_, _) => RefreshColors();
        candidatePurpose.Click += (_, _) => SelectPurpose(true);
        reviewPurpose.Click += (_, _) => SelectPurpose(false);
        autoTab.Click += (_, _) => SelectPurpose(false, AutomaticPage(false));
        sentenceTab.Click += (_, _) => SelectPurpose(false, AutomaticPage(true));
        reuseReviewConnection.Click += (_, _) =>
        {
            var review = PreferencesFor(false);
            if (!DraftUsesLocalReviewEndpoint || string.IsNullOrWhiteSpace(review.Model)) return;
            clearingKey = false;
            reviewKeySource = review.Endpoint;
            endpoint.Text = review.Endpoint;
            model.Text = review.Model;
            key.Clear();
            rememberKey.Checked = draftCandidatePrefsPath != null && review.ProtectedKey != null;
            preferredEffort = review.ReasoningEffort;
            mode.SelectedIndex = Math.Max(0, Array.FindIndex(modes, item => item.Id == review.ReasoningProvider));
            UpdateKeyControls();
            UpdateReasoningControls();
            feedback.Text = "";
        };
        mode.SelectedIndexChanged += (_, _) => UpdateReasoningControls();
        model.TextChanged += (_, _) => UpdateReasoningControls();
        endpoint.TextChanged += (_, _) => UpdateReasoningControls();
        effort.SelectionChangeCommitted += (_, _) => preferredEffort = CurrentEffort();
        queryEfforts.Click += async (_, _) =>
        {
            int revision = settingsRevision;
            catalogLoading = true;
            UpdateCatalogLink();
            try
            {
                string[] supported = await TrialOpenRouterReasoning.GetEffortsAsync(model.Text.Trim(), testing.Token);
                if (dialog.IsDisposed || testing.IsCancellationRequested || settingsRevision != revision) return;
                if (supported != null)
                {
                    RenderEffortChoices(supported);
                    feedback.Text = supported.Length == 0 ? "此型号由厂商决定推理强度。" : "已读取模型的推理档位。";
                }
                else feedback.Text = "未能查询该模型的推理档位。";
            }
            catch (OperationCanceledException) when (testing.IsCancellationRequested) { }
            finally
            {
                catalogLoading = false;
                if (!dialog.IsDisposed) UpdateCatalogLink();
            }
        };
        ShowPurpose();
        ShowPage(false, requestAuto ? AutomaticPage(requestSentence) : null);
        connectionPage.ResumeLayout();
        parametersPage.ResumeLayout();
        pageHost.ResumeLayout();
        content.ResumeLayout();
        test.Click += async (_, _) =>
        {
            test.Enabled = false;
            save.Enabled = false;
            feedback.Text = "正在测试连接";
            bool testingAutomatic = activeAuto != null;
            bool testingCandidate = candidate || testingAutomatic && activeAuto.Route.SelectedIndex == LocalRoute;
            int revision = settingsRevision;
            try
            {
                // The local route follows the pending candidate page, including changes not saved yet.
                var (settings, sessionKey) = testingAutomatic && activeAuto.Route.SelectedIndex == IndependentRoute
                    ? (new DraftCloudPreferences("", ""), "")
                    : ReadSettings(testingCandidate, testingAutomatic && testingCandidate ? candidateFields : CaptureFields());
                var routingTest = testingAutomatic && !testingCandidate ? activeAuto.ReadModel(false) : default;
                var decoder = (routingTest.Options == null ? CreateDecoder(testingCandidate, settings, sessionKey) :
                    CreateAutoDecoder(routingTest.Options, settings, sessionKey, routingTest.Key)) ??
                    throw new InvalidOperationException(testingAutomatic && testingCandidate
                        ? "请先在「本地预测」中填写接口地址和模型名。" : "请先填写接口地址和模型名。");
                var clock = Stopwatch.StartNew();
                string status;
                string launchStatus = "";
                if (testingCandidate || testingAutomatic && decoder.IsLoopback)
                {
                    var launchForTest = testingCandidate
                        ? CandidateLaunchFor(settings.Endpoint) : routingTest.Options?.Launcher is { Enabled: true } start ? start : null;
                    if (launchForTest != null) feedback.Text = "正在启动或测试本地服务";
                    var local = await TestDraftLocalConnectionAsync(launchForTest, decoder, testing.Token);
                    status = local.Status;
                    if (launchForTest != null) launchStatus = local.Started ? " · 启动已验证" : " · 复用运行中的服务";
                }
                else status = await decoder.TestConnectionAsync(testing.Token);
                if (dialog.IsDisposed || testing.IsCancellationRequested || revision != settingsRevision) return;
                feedback.Text = $"{status}{launchStatus} · {clock.Elapsed.TotalSeconds:F1} 秒";
            }
            catch (OperationCanceledException) when (testing.IsCancellationRequested) { }
            catch (InvalidOperationException error)
            {
                if (!dialog.IsDisposed && !testing.IsCancellationRequested && revision == settingsRevision) feedback.Text = error.Message;
            }
            finally
            {
                if (!dialog.IsDisposed) test.Enabled = save.Enabled = true;
            }
        };

        save.Click += (_, _) =>
        {
            StoreCurrentFields();
            try
            {
                var changes = new List<(bool Candidate, DraftCloudPreferences Preferences, string Key, TrialCloudDecoder Decoder)>();
                bool launcherChanged = launcher != savedLauncher;
                var (autoOptions, newAutoKey) = ReadAutomatic(batch, DraftAutoOptions, draftAutoKey);
                var (sentenceOptions, newSentenceKey) = ReadAutomatic(sentence, DraftSentenceOptions, draftSentenceKey);
                bool manualChanged = reviewFields != savedReviewFields || (!requestedCandidate && enableAfterSave);
                bool startDocumentReview = autoOptions.Enabled && !DraftAutoOptions.Enabled;
                bool autoChanged = autoOptions != DraftAutoOptions || newAutoKey != draftAutoKey || requestAuto && !requestSentence ||
                    (manualChanged && autoOptions.Model?.ShareConnection != false);
                bool sentenceChanged = sentenceOptions != DraftSentenceOptions || newSentenceKey != draftSentenceKey || requestAuto && requestSentence ||
                    (manualChanged && sentenceOptions.Model?.ShareConnection != false);
                bool candidateChanged = candidateFields != savedCandidateFields || launcherChanged || requestedCandidate && enableAfterSave;
                if (candidateChanged) ValidateChanges(true, candidateFields);
                if (manualChanged || autoChanged || sentenceChanged)
                    ValidateChanges(false, reviewFields);
                if (!candidateChanged && wholeSyllables.Text != savedWholeSyllables)
                {
                    // Changing the per-request limit must not restart a running local service.
                    int limit;
                    try { limit = ReadWholeSyllables(); }
                    catch (InvalidOperationException)
                    {
                        SelectPurpose(true);
                        wholeSyllables.Focus();
                        throw;
                    }
                    var next = draftCandidatePreferences with { WholeSyllables = limit };
                    SaveDraftModelPreferences(draftCandidatePrefsPath, next);
                    draftCandidatePreferences = next;
                    savedWholeSyllables = wholeSyllables.Text;
                    foreach (var window in OtherDraftWindows)
                        window.draftCandidatePreferences = window.draftCandidatePreferences with { WholeSyllables = limit };
                }
                foreach (var change in changes)
                {
                    SaveDraftModelPreferences(PathFor(change.Candidate), change.Preferences);
                    if (change.Candidate)
                    {
                        savedCandidateFields = candidateFields;
                        savedWholeSyllables = wholeSyllables.Text;
                        draftCandidatePreferences = change.Preferences;
                        draftCandidateKey = change.Key;
                        draftCandidateKeyUnavailable = false;
                        if (launcherChanged) launcher = savedLauncher = draftLocalServiceLaunch = change.Preferences.Launcher;
                        ApplyDraftCandidateDecoder(change.Decoder);
                        foreach (var window in OtherDraftWindows) window.LoadDraftCandidateSettings();
                        if (change.Decoder == null) enableModel.Checked = false;
                        else if (enableAfterSave && requestedCandidate) enableModel.Checked = true;
                    }
                    else
                    {
                        savedReviewFields = reviewFields;
                        draftCloudPreferences = change.Preferences;
                        draftCloudKey = change.Key;
                        draftAutoKey = newAutoKey;
                        draftSentenceKey = newSentenceKey;
                        if (batch?.Changed() == true) draftAutoKeyUnavailable = false;
                        if (sentence?.Changed() == true) draftSentenceKeyUnavailable = false;
                        if (manualChanged) draftCloudKeyUnavailable = false;
                        if (manualChanged) ApplyDraftManualSettings(change.Preferences.Enabled == true ? change.Decoder : null);
                        if (autoChanged) ApplyDraftAutoSettings(autoOptions.Enabled);
                        if (sentenceChanged) ApplyDraftSentenceSettings(sentenceOptions.Enabled);
                        foreach (var window in OtherDraftWindows)
                            window.LoadDraftCloudSettings(!manualChanged, !autoChanged, !sentenceChanged);
                    }
                }
                // Never scan old files on load, tab switches, or when settings propagate to another window.
                if (startDocumentReview) QueueCurrentDocumentReview();
                dialog.DialogResult = DialogResult.OK;

                (AutoReviewOptions Options, string Key) ReadAutomatic(AutomaticSettingsPage panel, AutoReviewOptions original, string keyValue)
                {
                    if (panel == null || !panel.Changed()) return (original, keyValue);
                    try
                    {
                        var options = panel.ReadOptions();
                        var connection = panel.ReadModel(true);
                        if (connection.Options?.UseCandidate == true && (options.Enabled || original.Model?.UseCandidate != true))
                        {
                            var (local, localKey) = ReadSettings(true, candidateFields);
                            if (CreateDraftCandidateDecoder(local, localKey) == null)
                                throw new InvalidOperationException("请先在「本地预测」中填写接口地址和模型名。");
                            CandidateLaunchFor(local.Endpoint);
                        }
                        else if (connection.Options?.ShareConnection == true)
                        {
                            var (manual, manualKey) = ReadSettings(false, reviewFields);
                            CreateAutoDecoder(connection.Options, manual, manualKey, connection.Key);
                        }
                        return (options with { Model = connection.Options }, connection.Key);
                    }
                    catch (InvalidOperationException)
                    {
                        SelectPurpose(false, panel);
                        throw;
                    }
                }
                void ValidateChanges(bool forCandidate, DraftModelFields fields)
                {
                    try
                    {
                        if (!forCandidate && !manualChanged)
                        {
                            bool NeedsManual(AutoReviewOptions options) => options.Enabled && options.Model?.ShareConnection != false;
                            if ((autoChanged && NeedsManual(autoOptions) || sentenceChanged && NeedsManual(sentenceOptions)) &&
                                (draftCloudKeyUnavailable || CreateDecoder(false, draftCloudPreferences, draftCloudKey) == null))
                                throw new InvalidOperationException("请先配置手动改句的连接。");
                            changes.Add((false, draftCloudPreferences with { AutoReview = autoOptions, SentenceReview = sentenceOptions,
                                IndependentSwitches = true }, draftCloudKey, null));
                            return;
                        }
                        var (settings, keyValue) = ReadSettings(forCandidate, fields);
                        var decoder = CreateDecoder(forCandidate, settings, keyValue);
                        bool needsManual = !forCandidate && (autoOptions.Enabled && autoOptions.Model?.ShareConnection != false ||
                            sentenceOptions.Enabled && sentenceOptions.Model?.ShareConnection != false);
                        if (decoder == null && (enableAfterSave && forCandidate == requestedCandidate || needsManual))
                            throw new InvalidOperationException("请先填写接口地址和模型名。");
                        if (!forCandidate) settings = settings with { AutoReview = autoOptions, SentenceReview = sentenceOptions, IndependentSwitches = true };
                        bool? enabled = forCandidate ? null : decoder != null && (enableAfterSave && !requestedCandidate || draftDecoder != null);
                        string protectedKey = decoder != null && !settings.UseEnvironmentKey && fields.RememberKey && keyValue.Length > 0
                            ? ProtectDraftCloudKey(settings.Endpoint, keyValue) : null;
                        LocalServiceLaunch launch = null;
                        if (forCandidate)
                        {
                            launch = launcherChanged
                                ? SameCloudEndpoint(settings.Endpoint, launcher?.Endpoint)
                                    ? ValidateDraftLocalServiceLaunch(launcher, settings.Endpoint) : null
                                : draftCandidatePreferences.Launcher;
                            if (launcherChanged && launch?.Enabled == true && decoder == null)
                                throw new InvalidOperationException("请先填写本地模型的接口地址和模型名称。");
                        }
                        changes.Add((forCandidate, settings with { Enabled = enabled, ProtectedKey = protectedKey, Launcher = launch },
                            decoder == null ? "" : keyValue, decoder));
                    }
                    catch (InvalidOperationException)
                    {
                        SelectPurpose(forCandidate);
                        throw;
                    }
                }
            }
            catch (InvalidOperationException error) { feedback.Text = error.Message; }
            catch (CryptographicException) { feedback.Text = "Windows 无法保护密钥。可取消记住密钥，仅在本次运行中使用。"; }
            catch (Exception error) when (IsFileError(error)) { feedback.Text = "无法保存接口设置，请检查 RAMREMPad 数据目录是否可写。"; }
        };

        FlushConfirmation();
        dialog.ShowDialog(this);
        DraftEditor.Focus();

        DraftCloudPreferences PreferencesFor(bool forCandidate) =>
            NormalizeDraftCloudReasoning(forCandidate ? draftCandidatePreferences : draftCloudPreferences);

        string KeyFor(bool forCandidate) => forCandidate ? draftCandidateKey : draftCloudKey;
        string PathFor(bool forCandidate) => forCandidate ? draftCandidatePrefsPath : draftCloudPrefsPath;
        bool KeyUnavailable(bool forCandidate) => forCandidate ? draftCandidateKeyUnavailable : draftCloudKeyUnavailable;

        DraftModelFields InitialFields(bool forCandidate)
        {
            var preferences = PreferencesFor(forCandidate);
            bool remember = PathFor(forCandidate) != null &&
                (preferences.ProtectedKey != null || preferences.UseEnvironmentKey || KeyFor(forCandidate).Length == 0);
            return new DraftModelFields(preferences.Endpoint, preferences.Model, "", remember, false, null,
                preferences.ReasoningProvider, preferences.ReasoningEffort,
                preferences.ContextBefore.ToString(CultureInfo.InvariantCulture), preferences.ContextAfter.ToString(CultureInfo.InvariantCulture));
        }

        DraftModelFields CaptureFields() => new(endpoint.Text, model.Text, key.Text, rememberKey.Checked, clearingKey, reviewKeySource,
            CurrentMode(), preferredEffort, before.Text, after.Text);

        void StoreCurrentFields()
        {
            if (candidate) candidateFields = CaptureFields();
            else reviewFields = CaptureFields();
        }

        void SelectPurpose(bool forCandidate, AutomaticSettingsPage automatic = null)
        {
            if (candidate != forCandidate)
            {
                StoreCurrentFields();
                candidate = forCandidate;
                ShowPurpose();
            }
            ShowPage(false, automatic);
        }

        void ShowPurpose()
        {
            var fields = candidate ? candidateFields : reviewFields;
            current = PreferencesFor(candidate);
            foreach (Control control in connectionPage.Controls)
                if (connectionPage.GetRow(control) == 7) control.Visible = candidate;
            candidatePurpose.Selected = candidate;
            reviewPurpose.Selected = !candidate;
            reuseReviewConnection.Visible = candidate && DraftUsesLocalReviewEndpoint &&
                !string.IsNullOrWhiteSpace(draftCloudPreferences.Model);
            pages.Visible = !candidate;
            presets = DraftConnectionPresets(candidate);
            preset.SetOptions(presets.Select(entry => entry.Label).ToArray(), DraftConnectionPresetIndex(presets, fields.Endpoint));
            endpoint.PlaceholderText = candidate ? "http://127.0.0.1:端口/v1/chat/completions" : "https://…/v1/chat/completions";
            endpoint.Text = fields.Endpoint;
            model.Text = fields.Model;
            clearingKey = fields.ClearKey;
            reviewKeySource = fields.ReviewKeySource;
            key.Text = fields.Key;
            rememberKey.Checked = fields.RememberKey;
            before.Text = fields.Before;
            after.Text = fields.After;
            preferredEffort = fields.ReasoningEffort;
            mode.SelectedIndex = Math.Max(0, Array.FindIndex(modes, item => item.Id == fields.ReasoningProvider));
            feedback.Text = "";
            UpdateKeyControls();
            UpdateLaunchControls();
            UpdateReasoningControls();
        }

        bool UsesLauncher(string address) => launcher?.Enabled == true && SameCloudEndpoint(address, launcher.Endpoint);

        LocalServiceLaunch CandidateLaunchFor(string address) => UsesLauncher(address)
            ? ValidateDraftLocalServiceLaunch(launcher, address) : null;

        void UpdateLaunchControls()
        {
            launchOptions.Visible = candidate;
            if (!candidate) return;
            updatingLauncher = true;
            try
            {
                manageLauncher.Checked = UsesLauncher(endpoint.Text.Trim());
                editLauncher.Text = string.IsNullOrWhiteSpace(launcher?.Executable) ? "选择程序…" : "启动设置…";
            }
            finally { updatingLauncher = false; }
        }

        void ConfigureLauncher()
        {
            var edited = ConfigureLauncherSettings(endpoint.Text.Trim(), launcher, manageLauncher.Checked);
            if (edited != null) launcher = edited;
            UpdateLaunchControls();
        }

        LocalServiceLaunch ConfigureLauncherSettings(string address, LocalServiceLaunch previous, bool enabled)
        {
            LocalServiceLaunch edited;
            if (string.IsNullOrWhiteSpace(previous?.Executable))
            {
                string program = ChooseDraftLauncherProgram(dialog, null);
                edited = program == null ? null : new LocalServiceLaunch(address, program, null);
            }
            else edited = EditDraftLauncher(dialog, previous, address, enabled);
            if (edited != null)
            {
                settingsRevision++;
                feedback.Text = "";
            }
            return edited;
        }

        static string ChooseDraftLauncherProgram(Form owner, string current)
        {
            using var pick = new OpenFileDialog
            {
                Title = "选择本机模型服务程序", Filter = "可执行程序|*.exe", DefaultExt = "exe",
                CheckFileExists = true, CheckPathExists = true, RestoreDirectory = true
            };
            if (File.Exists(current))
            {
                pick.InitialDirectory = Path.GetDirectoryName(current);
                pick.FileName = Path.GetFileName(current);
            }
            return pick.ShowDialog(owner) == DialogResult.OK ? pick.FileName : null;
        }

        LocalServiceLaunch EditDraftLauncher(Form owner, LocalServiceLaunch previous, string address, bool enabled)
        {
            using var editor = CreateDraftToolDialog("本地服务启动设置",
                new Size(Math.Min(Px(555), available.Width - Px(24)), Math.Min(Px(260), available.Height - Px(38))), ink, paper,
                minimum: new Size(Px(410), Px(240)));
            var layout = new TableLayoutPanel
            {
                ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Margin = Padding.Empty
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            editor.Controls.Add(layout);
            var scroll = new Panel { AutoScroll = true };
            layout.Controls.Add(new DraftScrollFrame(scroll, horizontal: true) { Dock = DockStyle.Fill, Margin = Padding.Empty }, 0, 0);
            var fields = Page();
            scroll.Controls.Add(fields);

            string initialArguments = previous?.CommandLine ?? FormatDraftLaunchArguments(previous?.Arguments);
            var program = NewTextBox("启动程序", previous?.Executable, "选择本机已安装的服务程序");
            var arguments = NewTextBox("启动参数", initialArguments, "可选，按服务提供的命令格式填写");
            var working = NewTextBox("工作目录", previous?.WorkingDirectory, "可选，默认使用程序所在目录");
            var browseProgram = Button("浏览…", DraftSettingsButtonStyle.Outline, 66, 36, cloud: false);
            var browseWorking = Button("浏览…", DraftSettingsButtonStyle.Outline, 66, 36, cloud: false);
            browseProgram.AccessibleName = "浏览启动程序";
            browseWorking.AccessibleName = "浏览工作目录";
            Row(fields, 0, program.AccessibleName, WithBrowse(DraftFieldSurface(program), browseProgram));
            Row(fields, 1, arguments.AccessibleName, DraftFieldSurface(arguments));
            Row(fields, 2, working.AccessibleName, WithBrowse(DraftFieldSurface(working), browseWorking));

            browseProgram.Click += (_, _) =>
            {
                string selected = ChooseDraftLauncherProgram(editor, program.Text.Trim().Trim('"'));
                if (selected != null) program.Text = selected;
            };
            browseWorking.Click += (_, _) =>
            {
                using var pick = new FolderBrowserDialog { Description = "选择服务工作目录", ShowNewFolderButton = false };
                string path = working.Text.Trim().Trim('"');
                if (Directory.Exists(path)) pick.SelectedPath = path;
                if (pick.ShowDialog(editor) == DialogResult.OK) working.Text = pick.SelectedPath;
            };

            var message = Caption("", detailFont, ink);
            message.Dock = DockStyle.Top;
            message.Margin = new Padding(Px(24), 0, Px(24), Px(6));
            void FitMessage() => message.MaximumSize = new Size(Math.Max(1, editor.DisplayRectangle.Width - message.Margin.Horizontal), 0);
            FitMessage();
            editor.ClientSizeChanged += (_, _) => FitMessage();
            message.Visible = false;
            layout.Controls.Add(message, 0, 1);
            var actions = new FlowLayoutPanel
            {
                AutoSize = true, FlowDirection = FlowDirection.RightToLeft, WrapContents = false,
                Dock = DockStyle.Fill, Padding = new Padding(Px(24), Px(8), Px(24), Px(12)), Margin = Padding.Empty
            };
            var accept = Button("确定", DraftSettingsButtonStyle.Primary, 82, 34, cloud: false);
            var close = Button("取消", DraftSettingsButtonStyle.Subtle, 62, 34, cloud: false);
            close.DialogResult = DialogResult.Cancel;
            close.Margin = new Padding(0, 0, Px(8), 0);
            actions.Controls.Add(accept);
            actions.Controls.Add(close);
            layout.Controls.Add(actions, 0, 2);
            editor.AcceptButton = accept;
            editor.CancelButton = close;
            editor.ActiveControl = browseProgram;
            LocalServiceLaunch result = null;
            accept.Click += (_, _) =>
            {
                string executable = program.Text.Trim().Trim('"');
                string directory = working.Text.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
                {
                    message.Text = "请选择本机已安装的启动程序。";
                    message.Visible = true;
                    program.Focus();
                    return;
                }
                if (directory.Length > 0 && (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory)))
                {
                    message.Text = "请选择有效的工作目录，或留空使用程序所在目录。";
                    message.Visible = true;
                    working.Focus();
                    return;
                }
                bool argumentsChanged = arguments.Text != initialArguments;
                bool sameProgram = string.Equals(previous?.Executable, executable, StringComparison.OrdinalIgnoreCase);
                string commandLine = argumentsChanged ? arguments.Text : previous?.CommandLine;
                result = new LocalServiceLaunch(address, executable, argumentsChanged ? null : previous?.Arguments,
                    directory.Length > 0 ? directory : null, sameProgram ? previous?.Environment : null,
                    Enabled: enabled, CommandLine: commandLine);
                editor.DialogResult = DialogResult.OK;
            };
            return editor.ShowDialog(owner) == DialogResult.OK ? result : null;

            Control WithBrowse(Control field, Control browse)
            {
                var row = new TableLayoutPanel
                {
                    ColumnCount = 2, RowCount = 1, AutoSize = true, Dock = DockStyle.Top, Margin = Padding.Empty
                };
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                browse.Margin = new Padding(Px(7), 0, 0, 0);
                row.Controls.Add(field, 0, 0);
                row.Controls.Add(browse, 1, 0);
                return row;
            }
        }

        TrialCloudDecoder CreateDecoder(bool forCandidate, DraftCloudPreferences settings, string sessionKey) =>
            forCandidate ? CreateDraftCandidateDecoder(settings, sessionKey) : CreateDraftCloudDecoder(settings, sessionKey);

        (DraftCloudPreferences Settings, string Key) ReadSettings(bool forCandidate, DraftModelFields fields)
        {
            string address = fields.Endpoint.Trim();
            var saved = PreferencesFor(forCandidate);
            bool sameEndpoint = SameCloudEndpoint(address, saved.Endpoint);
            bool inherited = forCandidate && CanUseReviewKey(address, fields.ReviewKeySource);
            bool removing = (sameEndpoint || inherited) && fields.ClearKey;
            string sessionKey = removing ? "" : fields.Key.Trim();
            bool useEnvironmentKey = !forCandidate && sessionKey.Length == 0 && !removing && (!sameEndpoint || saved.UseEnvironmentKey);
            if (sessionKey.Length == 0 && !removing)
            {
                if (inherited) sessionKey = draftCloudKey;
                else if (sameEndpoint && KeyUnavailable(forCandidate))
                    throw new InvalidOperationException("已保存的密钥无法解锁，请输入新密钥或清除现有密钥。");
                else sessionKey = sameEndpoint ? KeyFor(forCandidate) : useEnvironmentKey ? CloudEnvironmentKey(address) : "";
            }
            return (NormalizeDraftCloudReasoning(new DraftCloudPreferences(address, fields.Model.Trim(), UseEnvironmentKey: useEnvironmentKey,
                ReasoningEffort: fields.ReasoningEffort,
                ContextBefore: ReadContextLength(fields.Before, before.AccessibleName),
                ContextAfter: ReadContextLength(fields.After, after.AccessibleName),
                ReasoningProvider: fields.ReasoningProvider,
                WholeSyllables: forCandidate ? ReadWholeSyllables() : null)), sessionKey);
        }

        bool CanUseReviewKey(string address, string source) => source != null && DraftUsesLocalReviewEndpoint &&
            !draftCloudKeyUnavailable && draftCloudKey.Length != 0 && SameCloudEndpoint(address, source) &&
            SameCloudEndpoint(source, draftCloudPreferences.Endpoint);

        string CurrentMode() => mode.SelectedIndex >= 0 ? modes[mode.SelectedIndex].Id : "auto";

        string CurrentEffort() => effort.SelectedIndex >= 0 ? effortOptions[effort.SelectedIndex].Id : null;

        bool UsesOpenRouterCatalog() => !candidate && (CurrentMode() is "auto" or "openrouter") &&
            Uri.TryCreate(endpoint.Text.Trim(), UriKind.Absolute, out Uri address) &&
            address.Scheme == Uri.UriSchemeHttps && address.IdnHost.TrimEnd('.').Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase);

        void UpdateReasoningControls()
        {
            settingsRevision++;
            RenderEffortChoices();
            UpdateCatalogLink();
        }

        void UpdateCatalogLink()
        {
            queryEfforts.Visible = UsesOpenRouterCatalog() && !string.IsNullOrWhiteSpace(model.Text);
            queryEfforts.Enabled = !catalogLoading;
            queryEfforts.Text = catalogLoading ? "查询中…" : "查询档位";
        }

        void RenderEffortChoices(string[] supported = null)
        {
            var profile = TrialCloudReasoning.Resolve(CurrentMode(), endpoint.Text.Trim(), model.Text.Trim());
            string desired = profile.NormalizeSavedEffort(preferredEffort);
            if (UsesOpenRouterCatalog())
                effortOptions = profile.Options.Where(option => option.Id == null || (supported == null
                    ? option.Id == desired : supported.Contains(option.Id, StringComparer.Ordinal))).ToArray();
            else effortOptions = profile.Options.ToArray();
            effort.SetOptions(effortOptions.Select(option => option.Label).ToArray(),
                Math.Max(0, Array.FindIndex(effortOptions, item => item.Id == desired)));
            effort.Enabled = effortOptions.Length > 1;
        }

        TextBox ContextLength(string label, int value) => NewTextBox(label, value.ToString(CultureInfo.InvariantCulture), "0");

        int ReadWholeSyllables()
        {
            if (int.TryParse(wholeSyllables.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int count) &&
                count is >= MinimumWholeSyllables and <= MaximumWholeSyllables) return count;
            throw new InvalidOperationException($"整句生成上限为 {MinimumWholeSyllables} 到 {MaximumWholeSyllables} 字，请输入整数。");
        }

        int ReadContextLength(string input, string label)
        {
            string text = input.Trim();
            if (text.Length == 0) return 0;
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int length)
                && length <= DraftCloudContextMaximum) return length;
            throw new InvalidOperationException($"{label}须为 0 到 {DraftCloudContextMaximum} 之间的整数。");
        }

        TextBox NewTextBox(string label, string value, string placeholder) => new TextBox
        {
            AccessibleName = label, Text = value ?? "", PlaceholderText = placeholder,
            BorderStyle = BorderStyle.None, BackColor = fieldPaper, ForeColor = ink, Margin = Padding.Empty,
            Dock = DockStyle.Top
        };

        Label Caption(string text, Font font, Color color) => new Label
        {
            Text = text, Font = font, ForeColor = color, AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty
        };

        Label PageTitle(string text)
        {
            var title = Caption(text, headingFont, ink);
            title.Margin = new Padding(0, 0, 0, Px(11));
            return title;
        }

        DraftSettingsButton Button(string label, DraftSettingsButtonStyle style, int width, int height, bool cloud = true) => new DraftSettingsButton
        {
            Text = label, VisualStyle = style, Cloud = cloud, ModelColors = true, Size = new Size(Px(width), Px(height)), Margin = Padding.Empty
        };

        TableLayoutPanel Page()
        {
            var page = new TableLayoutPanel
            {
                ColumnCount = 2, Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(Px(24), Px(15), Px(24), Px(8)), Margin = Padding.Empty
            };
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(91)));
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return page;
        }

        void FullRow(TableLayoutPanel page, Control control, int row)
        {
            page.Controls.Add(control, 0, row);
            page.SetColumnSpan(control, 2);
        }

        void Row(TableLayoutPanel page, int row, string labelText, Control control)
        {
            var label = Caption(labelText, Font, secondary);
            label.Margin = new Padding(0, 0, 0, Px(9));
            control.Margin = new Padding(0, 0, 0, Px(9));
            page.Controls.Add(label, 0, row);
            page.Controls.Add(control, 1, row);
        }

        Control CompactField(Control input, int percent, Control accessory = null)
        {
            var row = new TableLayoutPanel
            {
                AutoSize = true, ColumnCount = 2, RowCount = 1, Dock = DockStyle.Top, Margin = Padding.Empty
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, percent));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100 - percent));
            row.Controls.Add(input, 0, 0);
            if (accessory != null) row.Controls.Add(accessory, 1, 0);
            return row;
        }

        Control ChoiceSurface(DraftSettingsChoice choice)
        {
            choice.Dock = DockStyle.Top;
            choice.Margin = Padding.Empty;
            choice.Height = Px(36);
            return choice;
        }

        Control InputSurface(TextBox input, string unit = null) =>
            DraftFieldSurface(input, unit: unit, unitFont: detailFont, cloudSource: () => activeCloud);
    }

    private static string FormatDraftLaunchArguments(string[] arguments) =>
        arguments == null ? "" : string.Join(" ", arguments.Select(QuoteArgument));

    private static string QuoteArgument(string argument)
    {
        argument ??= "";
        if (argument.Length > 0 && !argument.Any(character => char.IsWhiteSpace(character) || character == '"')) return argument;
        var quoted = new StringBuilder().Append('"');
        int slashes = 0;
        foreach (char value in argument)
        {
            if (value == '\\')
            {
                slashes++;
                continue;
            }
            quoted.Append('\\', value == '"' ? slashes * 2 + 1 : slashes).Append(value);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    private void VerifyDraftCloudSettings(Action<bool, string> require)
    {
        VerifyConnectionProbes(require);
        VerifyDraftCloudProtocols(require);
        VerifyDraftCandidateSettings(require);
        var candidatePresets = DraftConnectionPresets(true);
        var reviewPresets = DraftConnectionPresets(false);
        require(candidatePresets.Length > 1 && candidatePresets[0].Address == "" &&
            candidatePresets.Skip(1).All(entry => new Uri(entry.Address).IsLoopback) &&
            reviewPresets.Length > candidatePresets.Length && candidatePresets.All(reviewPresets.Contains),
            "共用连接预设没有按用途限制地址");
        const string customEndpoint = "http://127.0.0.1:28371/v1/chat/completions";
        require(DraftConnectionPresetIndex(candidatePresets, customEndpoint) == 0 &&
            DraftConnectionPresetIndex(reviewPresets, customEndpoint) == 0 &&
            DraftConnectionPresetIndex(candidatePresets, "http://127.0.0.1:11434/v1/chat/completions") > 0,
            "自定义本机地址被误标为连接预设");
        const string endpoint = "https://ramrempad-smoke.invalid/v1/chat/completions";
        const string model = "fixture-model";
        const string key = "ramrempad-fixture-key";
        string originalPath = draftCloudPrefsPath;
        string originalKey = draftCloudKey;
        string originalNotice = draftCloudSetting;
        var originalPreferences = draftCloudPreferences;
        var originalDecoder = draftDecoder;
        bool originalKeyUnavailable = draftCloudKeyUnavailable;
        string fixturePath = Path.Combine(originalPath == null ? Path.GetTempPath() : Path.GetDirectoryName(originalPath),
            $"cloud-smoke-{Guid.NewGuid():N}.json");
        draftCloudPrefsPath = fixturePath;
        var pending = new TrialDraftSession.Review();
        try
        {
            File.WriteAllText(fixturePath, """{"Endpoint":"","Model":""}""");
            LoadDraftCloudSettings();
            require(draftDecoder == null && !draftCloudSwitch.Checked, "空白配置启动了云端改句");

            File.WriteAllText(fixturePath, $$"""{"Endpoint":"{{endpoint}}","Model":"{{model}}"}""");
            LoadDraftCloudSettings();
            require(draftDecoder != null && draftCloudSwitch.Checked && draftCloudPreferences.UseEnvironmentKey, "旧版云端设置未正确迁移");

            string protectedKey = ProtectDraftCloudKey(endpoint, key);
            SaveDraftCloudPreferences(new DraftCloudPreferences(endpoint, model, true, protectedKey, false, "medium", 240, 80));
            LoadDraftCloudSettings();
            require(draftDecoder != null && draftCloudKey == key &&
                !File.ReadAllText(fixturePath).Contains(key, StringComparison.Ordinal), "密钥保护或加载失败");
            require(!File.ReadAllText(fixturePath).Contains(nameof(DraftCloudPreferences.WholeSyllables), StringComparison.Ordinal),
                "手动改句设置写入了本地预测的音节上限");

            using var ticket = new System.Threading.CancellationTokenSource();
            pending.Request = ticket;
            draft.Reviews.Add(pending);
            draftReplies.Add(new DraftReply(pending, "", ""));
            string existingText = draft.Text;
            ToggleDraftCloud();
            require(!draftCloudSwitch.Checked && draftDecoder == null && ticket.IsCancellationRequested && draftReplies.Count == 0 &&
                draft.Text == existingText, "停用后仍保留待处理请求或改动了正文");

            LoadDraftCloudSettings();
            require(draftDecoder == null && draftCloudKey == key && draftCloudPreferences is { Enabled: false, Endpoint: endpoint, Model: model },
                "重开后未保留停用状态、模型配置和密钥");
            require(draftCloudPreferences is { ReasoningProvider: "compatible", ReasoningEffort: "medium", ContextBefore: 240, ContextAfter: 80 },
                "重开后未迁移已有推理选项或保留前后文长度");
            ToggleDraftCloud();
            require(draftCloudSwitch.Checked && draftDecoder != null && draftCloudPreferences.ProtectedKey == protectedKey,
                "再次开启未恢复原配置");

            using var manualTicket = new CancellationTokenSource();
            pending.Request = manualTicket;
            draftReplies.Add(new DraftReply(pending, "", ""));
            ToggleDraftAuto();
            require(draftCloudSwitch.Checked && DraftAutoOptions.Enabled && independentAutoDecoder != null &&
                !manualTicket.IsCancellationRequested && draftReplies.Count == 1, "开启自动校对打断了手动改句");
            ToggleDraftAuto();
            require(draftCloudSwitch.Checked && !DraftAutoOptions.Enabled && !manualTicket.IsCancellationRequested &&
                draftReplies.Count == 1, "停用自动校对丢失手动改句回包");
            ToggleDraftAuto();
            var autoDecoder = independentAutoDecoder;
            ToggleDraftCloud();
            require(!draftCloudSwitch.Checked && DraftAutoOptions.Enabled && independentAutoDecoder == autoDecoder &&
                manualTicket.IsCancellationRequested, "关闭手动改句影响了共用模型的自动校对");
            LoadDraftCloudSettings();
            require(!draftCloudSwitch.Checked && DraftAutoOptions.Enabled && independentAutoDecoder != null,
                "重开后未保留独立的手动和自动开关");
            ToggleDraftAuto();
            SaveDraftCloudPreferences(draftCloudPreferences with { Enabled = false, IndependentSwitches = false,
                AutoReview = new AutoReviewOptions(true) });
            LoadDraftCloudSettings();
            require(!draftCloudSwitch.Checked && !DraftAutoOptions.Enabled && !DraftSentenceOptions.Enabled,
                "旧版总开关关闭后升级错误恢复自动校对");
            var oldSentence = new AutoReviewOptions(true, Before: 312, SentenceMode: true);
            // A legacy file has only one automatic slot, even if another test has saved both.
            SaveDraftCloudPreferences(draftCloudPreferences with
                { IndependentSwitches = true, AutoReview = oldSentence, SentenceReview = null });
            LoadDraftCloudSettings();
            require(!DraftAutoOptions.Enabled && DraftSentenceOptions == oldSentence && independentSentenceDecoder != null &&
                !draftCloudSwitch.Checked, "旧逐句配置迁移影响了手动模型或额外开启了全文校对");
            ToggleDraftAuto();
            var sentenceDecoder = independentSentenceDecoder;
            LoadDraftCloudSettings(keepSentence: true);
            require(DraftAutoOptions.Enabled && DraftSentenceOptions.Enabled && independentAutoDecoder != null &&
                independentSentenceDecoder == sentenceDecoder && !draftCloudSwitch.Checked, "双开保存或重读丢失独立设置");
            ToggleDraftSentence();
            ToggleDraftAuto();
        }
        finally
        {
            draft.Reviews.Remove(pending);
            draftCloudPrefsPath = originalPath;
            draftCloudPreferences = originalPreferences;
            draftCloudKey = originalKey;
            draftCloudKeyUnavailable = originalKeyUnavailable;
            draftCloudSetting = originalNotice;
            draftDecoder = originalDecoder;
            SetDraftStatus();
            File.Delete(fixturePath);
        }
    }

    private void VerifyDraftCandidateSettings(Action<bool, string> require)
    {
        const string localEndpoint = "http://127.0.0.1:1/v1/chat/completions";
        const string remoteEndpoint = "https://ramrempad-smoke.invalid/v1/chat/completions";
        const string fixtureModel = "candidate-fixture";
        const string fixtureKey = "candidate-fixture-key";
        string originalPath = draftCandidatePrefsPath;
        var original = draftCandidatePreferences;
        string originalKey = draftCandidateKey;
        bool keyUnavailable = draftCandidateKeyUnavailable;
        var originalDecoder = draftCandidateDecoder;
        var savedReview = draftCloudPreferences;
        string path = Path.Combine(originalPath == null ? Path.GetTempPath() : Path.GetDirectoryName(originalPath),
            $"candidate-smoke-{Guid.NewGuid():N}.json");
        draftCandidatePrefsPath = path;
        try
        {
            var candidateConnection = new DraftCloudPreferences(localEndpoint, fixtureModel,
                ProtectedKey: ProtectDraftCloudKey(localEndpoint, fixtureKey), UseEnvironmentKey: false);
            SaveDraftModelPreferences(path, candidateConnection);
            LoadDraftCandidateSettings();
            require(draftCandidatePreferences is { Endpoint: localEndpoint, Model: fixtureModel } &&
                draftCandidateDecoder != null && draftCandidateKey == fixtureKey && draftCloudPreferences == savedReview &&
                !File.ReadAllText(path).Contains(fixtureKey, StringComparison.Ordinal), "本地连接未独立保存，或密钥保护失效");
            require(DraftWholeSyllables == 16, "旧版本地预测设置未沿用 16 音节");
            foreach (int limit in new[] { 8, 24, 48, 7, 49 })
            {
                SaveDraftModelPreferences(path, candidateConnection with { WholeSyllables = limit });
                LoadDraftCandidateSettings();
                require(DraftWholeSyllables == (limit is >= 8 and <= 48 ? limit : 16) &&
                    draftCandidateDecoder != null && draftCandidateKey == fixtureKey && draftCloudPreferences == savedReview,
                    "本地整句生成上限回读或越界回退失败");
            }

            SaveDraftModelPreferences(path, candidateConnection with { Endpoint = remoteEndpoint, ProtectedKey = null });
            LoadDraftCandidateSettings();
            require(draftCandidateDecoder == null && draftCloudPreferences == savedReview, "实时纠词接受了远程连接");
        }
        finally
        {
            draftCandidatePrefsPath = originalPath;
            draftCandidatePreferences = original;
            draftCandidateKey = originalKey;
            draftCandidateKeyUnavailable = keyUnavailable;
            ApplyDraftCandidateDecoder(originalDecoder);
            File.Delete(path);
        }
    }

    private static void VerifyAutoReviewProtocol()
    {
        var queue = new DraftAutoQueue();
        const string sample = "甲乙。丙丁戊己庚辛壬";
        queue.Add(0, sample.Length, 100);
        Require(queue.Take(sample, 3, 5, 3, 100, out var first) && first == (0, 3) &&
            queue.Take(sample, 3, 5, 3, 100, out var second) && second == (3, 5), "自动批次超长或拆错分句");
        queue.Edit(0, 0, 1);
        Require(queue.Take("一" + sample, 3, 5, 3, 3200, out var tail) && tail == (9, 2), "待校对范围没有随正文移动");
        var prefs = new DraftCloudPreferences("http://localhost:1234", "test", AutoReview: new AutoReviewOptions(true, 13, 91, 5));
        Require(JsonSerializer.Deserialize<DraftCloudPreferences>(JsonSerializer.Serialize(prefs)) == prefs &&
            JsonSerializer.Deserialize<DraftCloudPreferences>("{}").AutoReview == null, "自动设置存取或旧版兼容失败");
        string document = new string('前', 850) + new string('后', 95);
        var early = AutoBefore(document, 850, 1000, 150);
        var later = AutoBefore(document, 940, 1000, 150);
        Require(early.Stable > 0 && early.Text[..early.Stable] == later.Text[..later.Stable], "自动校对前缀无法复用");
        var request = new TrialCloudRequest("甲乙丙。", new[] { "jia", "yi", "bing" }, later.Text, "后文")
        {
            Kind = TrialReviewKind.AutoProofread, StableBeforeLength = later.Stable, ProtectedOffsets = new[] { 2 }, CodeOffsets = new[] { 0, 1, 2 }
        };
        using var client = new HttpClient(new DraftCloudTestTransport((message, payload) =>
        {
            var messages = payload.GetProperty("messages");
            var data = messages[4].GetProperty("content").GetString();
            Require(payload.GetProperty("prompt_cache_options").GetProperty("mode").GetString() == "explicit" &&
                messages[1].GetProperty("content")[0].TryGetProperty("prompt_cache_breakpoint", out _) &&
                messages[2].GetProperty("content").GetString().Contains("recent") &&
                messages[3].GetProperty("content").GetString().Contains("后文") &&
                data.Contains("甲乙丙。") && data.Contains("protected_offsets"), "自动模式没有单独复用稳定前文或丢失原文");
        }, """
            {"choices":[{"finish_reason":"stop","message":{"content":"{\"edits\":[{\"offset\":0,\"from\":\"甲\",\"to\":\"假\"},{\"offset\":2,\"from\":\"丙\",\"to\":\"饼\"}]}"}}]}
            """));
        var decoder = new TrialCloudDecoder(new Uri("https://api.openai.com/v1/chat/completions"), "gpt-6.2-sol", "test", client);
        Require(decoder.DecodeAsync(request, CancellationToken.None).GetAwaiter().GetResult() == "假乙丙。",
            "单字自动校对或锁定位置检查失败");
    }

    // A connection check must never reach a generator or expose the reply.
    private sealed class ProbeFixture(HttpMethod method, Uri target, string key) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.Method != method || request.RequestUri != target || request.Content != null ||
                (request.Headers.Authorization?.Parameter != key &&
                    (!request.Headers.TryGetValues("x-api-key", out var values) || values.Single() != key)))
                throw new InvalidOperationException("连接探测必须无正文，且只能访问指定的服务");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("untrusted-response", Encoding.UTF8, "application/json")
            });
        }
    }

    private static void VerifyConnectionProbes(Action<bool, string> require)
    {
        const string key = "probe-fixture";
        foreach (var (address, metadata) in new[]
        {
            ("https://api.openai.com/v1/chat/completions", true),
            ("https://api.anthropic.com/v1/messages", true),
            ("https://api.openai.com.example.invalid/v1/chat/completions", false),
            ("https://example.invalid/custom", false),
            ("http://127.0.0.1:1/v1/chat/completions", false)
        })
        {
            var endpoint = new Uri(address);
            var handler = new ProbeFixture(metadata ? HttpMethod.Get : HttpMethod.Options,
                metadata ? new Uri(endpoint, "/v1/models/probe") : endpoint, key);
            using var client = new HttpClient(handler);
            var decoder = new TrialCloudDecoder(endpoint, "probe", key, client);
            string status = decoder.TestConnectionAsync(CancellationToken.None).GetAwaiter().GetResult();
            require(handler.Calls == 1 && status == (metadata ? "连接成功，模型信息可访问" : "已连通，未验证模型权限"),
                "连接探测状态异常或泄漏了回复内容");
        }
    }

    private static void VerifyDraftCloudProtocols(Action<bool, string> require)
    {
        const string key = "fixture-key";
        const string claudeUrl = "https://api.anthropic.com/v1/messages";
        var sample = new TrialCloudRequest("甲乙丙。", new[] { "jia", "yi", "bing" }, "前文，", "后文。");
        VerifyDraftCloudTransport(sample, require);
        VerifyManualReselection(require);
        VerifyReviewRequests(require);
        using var claudeTransport = new HttpClient(new DraftCloudTestTransport((request, body) =>
        {
            require(request.RequestUri.AbsoluteUri == claudeUrl && request.Headers.Authorization == null &&
                request.Headers.GetValues("x-api-key").Single() == key &&
                request.Headers.GetValues("anthropic-version").Single() == "2026-10-21", "Claude Messages 鉴权不正确");
            var messages = body.GetProperty("messages");
            require(body.GetProperty("system").GetString().Contains("JSON", StringComparison.Ordinal) &&
                body.GetProperty("max_tokens").GetInt32() > 0 && messages.GetArrayLength() == 3 &&
                messages.EnumerateArray().All(item => item.GetProperty("role").GetString() == "user"), "Claude Messages 请求结构不正确");
            require(body.GetProperty("output_config").GetProperty("format").GetProperty("type").GetString() == "json_schema" &&
                messages[2].GetProperty("content").GetString().Contains("□□□。", StringComparison.Ordinal), "Claude 没有遮盖待重选汉字或指定输出格式");
        }, """
            {"stop_reason":"end_turn","content":[{"type":"thinking","thinking":"fixture"},
            {"type":"text","text":"{\"replacement\":\"甲乙丙量。\"}"}],
            "usage":{"input_tokens":13,"output_tokens":9,"cache_creation_input_tokens":5,"cache_read_input_tokens":11}}
            """));
        var claude = new TrialCloudDecoder(new Uri(claudeUrl), "fixture-claude", key, claudeTransport);
        var result = claude.DecodeWithUsageAsync(sample, CancellationToken.None).GetAwaiter().GetResult();
        require(result is { Replacement: "甲乙丙量。", InputTokens: 29, OutputTokens: 9, CachedInputTokens: 11, CacheWriteTokens: 5 }, "Claude 结果或用量读取失败");

        const string kimiUrl = "https://api.moonshot.cn/v1/chat/completions";
        using var compatibleTransport = new HttpClient(new DraftCloudTestTransport((request, body) =>
        {
            require(request.RequestUri.AbsoluteUri == kimiUrl && request.Headers.Authorization?.Scheme == "Bearer" &&
                request.Headers.Authorization.Parameter == key && !request.Headers.Contains("x-api-key"), "兼容接口鉴权不正确");
            require(body.GetProperty("reasoning_effort").GetString() == "low" &&
                body.GetProperty("messages")[0].GetProperty("role").GetString() == "system" && !body.TryGetProperty("system", out _),
                "兼容接口请求结构或 Kimi 推理选项不正确");
        }, """
            {"choices":[{"finish_reason":"stop","message":{"content":"```json\r\n{\"replacement\":\"甲乙丙量。\"}\r\n```"}}]}
            """));
        var kimi = new TrialCloudDecoder(new Uri(kimiUrl), "kimi-k3.1-pro", key, compatibleTransport, "low");
        require(kimi.DecodeAsync(sample, CancellationToken.None).GetAwaiter().GetResult() == "甲乙丙量。", "兼容接口没有读取 JSON 改句结果");

        var nested = TrialCloudReasoning.Resolve("auto", kimiUrl, "kimi-k2.6").RequestParameters("none");
        require(JsonSerializer.Serialize(nested) == """{"thinking":{"type":"disabled"}}""", "Kimi K2.6 的思考开关编码不正确");
        require(TrialCloudReasoning.Resolve("auto", "https://api.anthropic.com.example.invalid/v1/messages", "fixture").ProviderId == "auto" &&
            TrialCloudReasoning.Resolve("auto", "https://api.anthropic.com/v1/chat/completions", "fixture").ProviderId == "auto",
            "Claude 自动识别超出了原生 Messages 接口");
    }

    private static void VerifyManualReselection(Action<bool, string> require)
    {
        const string original = "示例。", alternative = "实例。";
        Check(2, original, alternative);
        Check(2, original, alternative, missingUsage: true);
        Check(2, original, original, claude: true);
        Check(2, original, null);
        Check(2, "示例", alternative);
        Check(2, "示例？", alternative, claude: true);
        Check(2, "示例……", alternative);
        Check(2, "示例！", null);
        Check(1, alternative);
        Check(1, "实例？");
        Check(1, "示，例。"); // Only trailing delimiters may be ignored.
        Check(2, null, alternative);
        Check(2, "   ", alternative);
        Check(2, null, null);
        Check(2, "□□。", alternative);
        Check(2, "。", alternative);
        Check(1, null, canReconsider: () => false);
        Check(1, null, automatic: true);
        Check(1, original, cancel: true);
        Check(1, original, canReconsider: () => false);

        void Check(int expectedCalls, string first, string second = null, bool claude = false, bool automatic = false,
            bool cancel = false, bool missingUsage = false, Func<bool> canReconsider = null)
        {
            var sample = new TrialCloudRequest(original, new[] { "shi", "li4" }, "前文，", "后文。")
            {
                Kind = automatic ? TrialReviewKind.AutoProofread : TrialReviewKind.ManualClause, CanReconsider = canReconsider,
                SelectionHints = automatic ? null : new[] { new TrialCloudSelectionHint(0, 1, "number") }
            };
            int calls = 0;
            string firstInstructions = null;
            using var client = new HttpClient(new DraftCloudTestTransport((message, body) =>
            {
                require(++calls <= expectedCalls, "重选多发了模型请求");
                var messages = body.GetProperty("messages");
                int count = messages.GetArrayLength();
                string instructions = (claude ? body.GetProperty("system") : messages[0].GetProperty("content")).GetString();
                if (calls == 1) firstInstructions = instructions;
                else require(instructions.Contains("必须") && instructions.Contains("另一"),
                    "二轮指令没有要求在有合法替代时必须给出另一种选词");
                require(count == (claude ? 3 : 4) && firstInstructions == instructions &&
                    messages[count - 3].GetRawText().Contains("前文") && messages[count - 2].GetRawText().Contains("后文"),
                    "重选改变了系统指令、重复发送了系统消息或丢失了上下文");
                using var target = JsonDocument.Parse(messages[count - 1].GetProperty("content").GetString());
                var data = target.RootElement;
                require(calls == 1 ? !data.TryGetProperty("retry", out _) :
                    data.GetProperty("retry").GetString() == (first switch
                    {
                        null or "。" or "   " => "empty",
                        "□□。" => "unfilled",
                        _ => "unchanged"
                    }), "重选原因没有随当前目标单独发送");
                require(data.GetProperty("text").GetString() == (automatic || calls == 2 ? original : "□□。") &&
                    (automatic || calls == 2 || !body.GetRawText().Contains(original)) &&
                    data.GetProperty("pinyin")[0].GetString() == "shi" && data.GetProperty("pinyin")[1].GetString() == "li4" &&
                    data.GetProperty("pinyin_offsets")[1].GetInt32() == 1 &&
                    (automatic || data.GetProperty("selection_hints")[0].GetProperty("kind").GetString() == "number"),
                    "首轮遮盖或重选原文、读音、选词线索异常");
                string reply = automatic ? """{"edits":[]}""" : JsonSerializer.Serialize(new { replacement = calls == 1 ? first : second });
                if (claude) return JsonSerializer.Serialize(new
                {
                    content = new[] { new { type = "text", text = reply } },
                    usage = new { input_tokens = 4, output_tokens = 3, cache_read_input_tokens = 2, cache_creation_input_tokens = 1 }
                });
                return JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = reply } } },
                    usage = missingUsage && calls == 1 ? null :
                        new { prompt_tokens = 7, completion_tokens = 3, prompt_tokens_details = new { cached_tokens = 2 } }
                });
            }));
            var endpoint = new Uri(claude ? "https://api.anthropic.com/v1/messages" : "https://api.openai.com/v1/chat/completions");
            var decoder = new TrialCloudDecoder(endpoint, claude ? "fixture-claude" : "gpt-6.2-sol", "test", client);
            using var ticket = new CancellationTokenSource();
            var usage = new List<TrialCloudDecoder.CloudUsage>();
            TrialCloudDecoder.DecodeResult result = null;
            try
            {
                result = decoder.DecodeWithUsageAsync(sample, ticket.Token, item =>
                {
                    usage.Add(item);
                    if (cancel) ticket.Cancel();
                }).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (ticket.IsCancellationRequested) { }
            int known = calls - (missingUsage ? 1 : 0);
            require(calls == expectedCalls && usage.Count == calls &&
                usage.Count(item => item.InputTokens == 7 && item.OutputTokens == 3) == known,
                "改句重选次数或逐轮用量异常");
            string expected = expectedCalls == 2 ? second : first;
            require(cancel ? result == null : result.Replacement == (expected == original ? null : expected) &&
                result.InputTokens == 7 * known && result.OutputTokens == 3 * known && result.CachedInputTokens == 2 * known &&
                (!claude || result.CacheWriteTokens == calls), "改句重选结果、取消或汇总用量异常");
        }
    }

    private static void VerifyDraftCloudTransport(TrialCloudRequest sample, Action<bool, string> require)
    {
        const string secret = "fixture-confidential";
        const string reply = """{"choices":[{"message":{"content":"{\"replacement\":\"假乙丙。\"}"}}]}""";
        var tlsClosed = new HttpRequestException(HttpRequestError.SecureConnectionError, secret, new IOException(secret));
        Check(tlsClosed, 2, null);
        Check(tlsClosed, 2, "握手中途断开");
        Check(new HttpRequestException(HttpRequestError.SecureConnectionError, secret,
            new System.Security.Authentication.AuthenticationException(secret)), 1, "证书");
        Check(new HttpRequestException(HttpRequestError.ProxyTunnelError, secret), 1, "代理隧道");
        Check(new HttpRequestException(HttpRequestError.NameResolutionError, secret), 1, "域名解析");
        Check(new HttpRequestException(HttpRequestError.ResponseEnded, secret, new IOException(secret)), 1, "读取模型回复");
        Check(null, 1, "401", HttpStatusCode.Unauthorized);
        Check(null, 1, "429", HttpStatusCode.TooManyRequests);

        void Check(HttpRequestException failure, int expectedCalls, string expectedError, HttpStatusCode status = HttpStatusCode.OK)
        {
            int calls = 0;
            var fixture = new DraftCloudTestTransport((request, body) =>
            {
                calls++;
                require(request.Headers.Authorization?.Parameter == secret &&
                    body.GetProperty("model").GetString() == "gpt-6.2-sol", "模拟改句请求结构异常");
                if (failure != null && (calls == 1 || expectedError != null)) throw failure;
            }, reply, status);
            using var client = new HttpClient(new TrialCloudDecoder.HandshakeRetryHandler(fixture));
            var decoder = new TrialCloudDecoder(new Uri("https://api.openai.com/v1/chat/completions"), "gpt-6.2-sol", secret, client);
            string result = null, error = null;
            try { result = decoder.DecodeAsync(sample, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (InvalidOperationException ex) { error = ex.Message; }
            require(calls == expectedCalls, "连接重试次数不正确");
            require(expectedError == null ? result == "假乙丙。" :
                error != null && error.Contains(expectedError) && !error.Contains(secret), "模型连接结果或错误提示不正确");
        }
    }

    private sealed class DraftCloudTestTransport(Func<HttpRequestMessage, JsonElement, string> respond,
        HttpStatusCode status = HttpStatusCode.OK, bool delayed = false) : HttpMessageHandler
    {
        internal DraftCloudTestTransport(Action<HttpRequestMessage, JsonElement> verify, string response,
            HttpStatusCode status = HttpStatusCode.OK) : this((request, body) => { verify(request, body); return response; }, status) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (delayed) await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            string body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            string response = respond(request, json.RootElement);
            return new HttpResponseMessage(status) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
