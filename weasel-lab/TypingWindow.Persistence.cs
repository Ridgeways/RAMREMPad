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
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed record DraftTextFile(string Text, Encoding Encoding, string NewLine, byte[] Digest);
    private sealed record DraftLocalModelPreferences(bool Enabled);
    private sealed record DraftCloudPreferences(string Endpoint, string Model, bool? Enabled = null,
        string ProtectedKey = null, bool UseEnvironmentKey = true, string ReasoningEffort = null,
        int ContextBefore = 600, int ContextAfter = 600, string ReasoningProvider = null, LocalServiceLaunch Launcher = null);
    private sealed record DraftModelFields(string Endpoint, string Model, string Key, bool RememberKey, bool ClearKey, string ReviewKeySource,
        string ReasoningProvider, string ReasoningEffort, string Before, string After);

    private const int DraftCloudContextMaximum = 12000;

    private const string DraftFileFilter = "Markdown 文档|*.md;*.markdown|纯文本文件|*.txt";
    private static readonly UTF8Encoding DraftUtf8 = new(false, true);
    private string draftLocalModelPrefsPath;
    private string draftCloudPrefsPath;
    private string draftCandidatePrefsPath;
    private DraftCloudPreferences draftCloudPreferences = new("", "");
    private DraftCloudPreferences draftCandidatePreferences = new("", "", UseEnvironmentKey: false);
    private string draftCloudKey = "";
    private string draftCandidateKey = "";
    private bool draftCloudKeyUnavailable;
    private bool draftCandidateKeyUnavailable;
    private bool draftPersistenceReady;
    private bool applyingDraftLocalSwitch;
    private int draftFileDialogDepth;

    public void InitializeDraftPersistence(string profileDirectory, bool confirmClose = true, bool restoreDrafts = true)
    {
        if (draft == null || draftPersistenceReady) return;
        draftPersistenceReady = true;
        RegisterDraftFileDropTargets(this);
        InitializeDraftFileDropOverlay();
        if (!string.IsNullOrWhiteSpace(profileDirectory))
        {
            draftLocalModelPrefsPath = Path.Combine(profileDirectory, "local-model-settings.json");
            draftCloudPrefsPath = Path.Combine(profileDirectory, "cloud-settings.json");
            draftCandidatePrefsPath = Path.Combine(profileDirectory, "candidate-model-settings.json");
            draftPreferencesPath = Path.Combine(profileDirectory, "settings.json");
            InitializeDraftRecovery(profileDirectory, confirmClose, restoreDrafts);
        }
        activeDraftTab.SavedText = DraftEditor.DocumentText;
        if (confirmClose)
            FormClosing += (_, e) =>
            {
                if (!e.Cancel && e.CloseReason == CloseReason.UserClosing)
                    e.Cancel = !ConfirmCloseDraftTabs();
            };
        RefreshDraftFileTitle();
        LoadDraftPreferences();
        Load += (_, _) => ApplyDraftWindowPlacement();
        Resize += (_, _) => CaptureDraftWindowPlacement();
        FormClosing += (_, _) => CaptureDraftWindowPlacement();
        LoadDraftCloudSettings();
        LoadDraftCandidateSettings();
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
            SetDraftStatus("无法读取本地纠词开关状态");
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
            SetDraftStatus("本次开关已生效，无法保存本地纠词状态");
        }
    }

    public void OpenDraftPath(string path)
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
                target.ActivateDraftTab(alreadyOpen);
                return;
            }
            if (!File.Exists(fullPath)) throw new FileNotFoundException();
            DraftTextFile file = ReadDraftTextFile(fullPath);
            OpenDraftTab(fullPath, file);
        }
        catch (DecoderFallbackException)
        {
            MessageBox.Show(this, "文件的文本编码无法识别。支持 UTF-8、UTF-16 和带 BOM 的 UTF-32。", "无法打开文件",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception error) when (IsFileError(error))
        {
            MessageBox.Show(this, "无法读取所选文件。请确认文件仍然存在，并有权打开它。", "打开失败",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { if (ContainsFocus) DraftEditor.Focus(); }
    }

    private void OpenDraftFile()
    {
        FinishDraftComposition();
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
                    MessageBox.Show(this, "这个文件已经在其他窗口或标签页打开。请选择其他保存位置。", "无法保存",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return false;
                }
            }

            string text = tab.Document.DocumentText;
            bool samePath = string.Equals(path, tab.Path, StringComparison.OrdinalIgnoreCase);
            if (samePath && !chosePath && !tab.Changed) return true;
            byte[] authorizedTarget = DraftFileDigest(path);
            if (samePath && !chosePath)
            {
                if (!SameDigest(tab.Digest, authorizedTarget) && MessageBox.Show(this,
                    "文件已被其他程序修改、移动或删除。要把当前内容保存到原路径吗？",
                    "文件已变化", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return false;
            }

            bool recoveryCleared = SaveDraftContents(tab, path, text, authorizedTarget);
            SetDraftStatus(recoveryCleared ? "已保存" : "已保存，无法清理草稿恢复记录");
            return true;
        }
        catch (EncoderFallbackException)
        {
            MessageBox.Show(this, "当前正文包含无效的 Unicode 字符，请修正后再次保存。", "保存失败",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        catch (Exception error) when (IsFileError(error))
        {
            MessageBox.Show(this, "无法写入所选位置。请检查访问权限、文件占用和可用空间。", "保存失败",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
        byte[] written = EncodeDraftText(text, tab.Encoding, tab.NewLine);
        WriteDraftAtomically(path, written, authorizedTarget);
        tab.Path = path;
        tab.SavedText = text;
        tab.Digest = SHA256.HashData(written);
        tab.RecoveredName = null;
        SetDraftAutoSaveIssue(tab, null);
        bool recoveryCleared = RemoveDraftRecovery(tab);
        if (tab == activeDraftTab) RefreshDraftFileTitle();
        else UpdateDraftTabTitle(tab);
        return recoveryCleared;
    }

    private void AutoSaveDraftFiles()
    {
        if (!DraftAutoSaveEnabled || draftFileDialogDepth != 0 || showingDraftSettings) return;
        foreach (DraftTab tab in draftTabs)
        {
            string text = tab.Session.Text;
            if (tab.Path == null || text == tab.SavedText)
            {
                SetDraftAutoSaveIssue(tab, null);
                continue;
            }
            try
            {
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
                SetDraftAutoSaveIssue(tab, "自动保存失败，可按 Ctrl+S 重试");
            }
        }
    }

    private void SetDraftAutoSaveIssue(DraftTab tab, string issue)
    {
        if (tab.AutoSaveIssue == issue) return;
        tab.AutoSaveIssue = issue;
        if (tab == activeDraftTab) UpdateDraftFooter();
    }

    private bool ConfirmCloseDraftDocument()
    {
        FinishDraftComposition();
        if (!activeDraftTab.Changed) return true;
        draftFileDialogDepth++;
        try
        {
            return MessageBox.Show(this, $"「{activeDraftTab.Name}」有未保存的改动。要先保存吗？", "RAMREMPad",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1) switch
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

    private static DraftTextFile ReadDraftTextFile(string path)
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
        return new DraftTextFile(text, encoding, newLine, SHA256.HashData(bytes));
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

    private static void WriteDraftAtomically(string path, byte[] bytes, byte[] authorizedTarget)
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

    private void LoadDraftCloudSettings()
    {
        draftCloudPreferences = new DraftCloudPreferences(CloudEnvironment("ENDPOINT"), CloudEnvironment("MODEL"), Enabled: false);
        draftCloudKey = "";
        draftCloudKeyUnavailable = false;
        try
        {
            draftCloudPreferences = ReadDraftModelPreferences(draftCloudPrefsPath) ?? draftCloudPreferences;
            var current = draftCloudPreferences;
            draftCloudKey = LoadDraftModelKey(current, allowEnvironmentKey: true);
            ApplyDraftCloudSettings(current.Enabled != false ? CreateDraftCloudDecoder(current, draftCloudKey) : null);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            ApplyDraftCloudSettings(null);
            draftCloudKeyUnavailable = true;
            draftCloudSetting = "已保存的密钥无法解锁，请在模型设置中更新。";
        }
        catch (Exception error) when (error is JsonException || IsFileError(error))
        {
            ApplyDraftCloudSettings(null);
            draftCloudSetting = "改句配置无法读取，请重新设置。";
        }
        catch (InvalidOperationException error)
        {
            ApplyDraftCloudSettings(null);
            draftCloudSetting = error.Message;
        }
        SetDraftCloudStatus(draftCloudSetting, "配置问题");
    }

    private void LoadDraftCandidateSettings()
    {
        draftCandidatePreferences = new DraftCloudPreferences("", "", UseEnvironmentKey: false);
        draftCandidateKey = "";
        draftCandidateKeyUnavailable = false;
        try
        {
            draftCandidatePreferences = ReadDraftModelPreferences(draftCandidatePrefsPath) ?? draftCandidatePreferences;
            if (optionalDraftModel) LoadDraftLocalServiceLaunch();
            draftCandidateKey = LoadDraftModelKey(draftCandidatePreferences, allowEnvironmentKey: false);
            ApplyDraftCandidateDecoder(CreateDraftCandidateDecoder(draftCandidatePreferences, draftCandidateKey));
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            ApplyDraftCandidateDecoder(null);
            draftCandidateKeyUnavailable = true;
            SetDraftStatus("本地纠词密钥无法解锁，请在模型设置中更新。");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException || IsFileError(error))
        {
            ApplyDraftCandidateDecoder(null);
            SetDraftStatus(error is InvalidOperationException ? error.Message : "无法读取本地纠词连接。");
        }
    }

    private static DraftCloudPreferences ReadDraftModelPreferences(string path)
    {
        if (path == null || !File.Exists(path)) return null;
        var prefs = JsonSerializer.Deserialize<DraftCloudPreferences>(File.ReadAllText(path));
        if (prefs?.Endpoint == null || prefs.Model == null) throw new JsonException();
        return NormalizeDraftCloudReasoning(prefs with
        {
            Endpoint = prefs.Endpoint.Trim(), Model = prefs.Model.Trim(),
            ContextBefore = Math.Clamp(prefs.ContextBefore, 0, DraftCloudContextMaximum),
            ContextAfter = Math.Clamp(prefs.ContextAfter, 0, DraftCloudContextMaximum)
        });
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
            throw new InvalidOperationException("本地纠词需要本机服务的完整接口地址。");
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

    private string DraftReviewSwitchLabel => DraftUsesLocalReviewEndpoint ? "本机改句" : "云端改句";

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

    private void ToggleDraftCloud()
    {
        var current = draftCloudPreferences;
        if (draftDecoder == null && (draftCloudKeyUnavailable || current.Endpoint.Length == 0 || current.Model.Length == 0))
        {
            EditDraftModelSettings(candidate: false, enableAfterSave: true);
            return;
        }

        bool enable = draftDecoder == null;
        var next = current with { Enabled = enable };
        if (!enable)
        {
            // Stop current work even if the settings file cannot be written.
            ApplyDraftCloudSettings(null);
            draftCloudPreferences = next;
        }
        try
        {
            var decoder = enable ? CreateDraftCloudDecoder(current, draftCloudKey) : null;
            SaveDraftCloudPreferences(next);
            draftCloudPreferences = next;
            if (enable) ApplyDraftCloudSettings(decoder);
            foreach (var window in OtherDraftWindows) window.LoadDraftCloudSettings();
            SetDraftCloudStatus(DraftReviewSwitchLabel + (enable ? "已启用" : "已停用"), enable ? "已启用" : "已停用");
        }
        catch (InvalidOperationException error) { SetDraftCloudStatus(error.Message, "配置问题"); }
        catch (Exception error) when (IsFileError(error))
        {
            SetDraftCloudStatus(enable ? "无法保存改句开关状态" : "本次已停用，无法保存改句开关状态", "保存失败");
        }
        finally { DraftEditor.Focus(); }
    }

    private void ApplyDraftCloudSettings(TrialCloudDecoder decoder)
    {
        string model = draftCloudPreferences.Model;
        UpdateDraftReviewSwitchDescription();
        SizeDraftFooterContent();
        draftDecoder = decoder == null ? null : async (request, cancellation) =>
            (await DecodeAndRecordDraftCloudAsync(decoder, model, request, cancellation)).Replacement;
        foreach (DraftTab tab in draftTabs)
        {
            foreach (var review in tab.Session.Reviews)
            {
                var running = review.Request;
                review.Request = null;
                running?.Cancel();
            }
            tab.Replies.Clear();
        }
        draftCloudSetting = null;
        QueueDraftChrome();
    }

    private void ShowDraftCloudSettings() => ShowDraftModelSettings();

    private void ShowDraftModelSettings(bool candidate = false) => EditDraftModelSettings(candidate, enableAfterSave: false);

    private static (string Label, string Address)[] DraftConnectionPresets(bool candidate) =>
        new[] { (Label: "自定义", Address: "") }
            .Concat(TrialCloudReasoning.EndpointPresets.Where(entry => !candidate || new Uri(entry.Address).IsLoopback))
            .ToArray();

    private static int DraftConnectionPresetIndex((string Label, string Address)[] presets, string address) =>
        Math.Max(0, Array.FindIndex(presets, entry => SameCloudEndpoint(address.Trim(), entry.Address)));

    private void EditDraftModelSettings(bool candidate, bool enableAfterSave)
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
        using var dialog = new Form
        {
            Text = "模型设置", Font = Font, ForeColor = ink,
            BackColor = paper, StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, AutoScaleMode = AutoScaleMode.None,
            ClientSize = new Size(Math.Min(Px(590), available.Width - Px(28)), Math.Min(Px(421), available.Height - Px(42))),
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false
        };
        dialog.Shown += (_, _) => ApplyDraftCaptionColors(dialog.Handle);
        using var headingFont = new Font(Font, FontStyle.Bold);
        using var detailFont = new Font(Font.FontFamily, Font.Size * 0.9f, FontStyle.Regular, Font.Unit);
        var content = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 4, Dock = DockStyle.Fill, Margin = Padding.Empty
        };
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
        var candidatePurpose = Button("本地纠词", DraftSettingsButtonStyle.Subtle, 94, 32, cloud: false);
        var reviewPurpose = Button("手动改句", DraftSettingsButtonStyle.Subtle, 94, 32);
        reviewPurpose.Margin = new Padding(Px(4), 0, 0, 0);
        groups.Controls.Add(candidatePurpose);
        groups.Controls.Add(reviewPurpose);
        header.Controls.Add(groups, 0, 0);
        var pages = new FlowLayoutPanel
        {
            AutoSize = true, Anchor = AnchorStyles.Right, WrapContents = false, Margin = Padding.Empty
        };
        var connectionTab = Button("连接", DraftSettingsButtonStyle.Subtle, 62, 32);
        var parametersTab = Button("改句参数", DraftSettingsButtonStyle.Subtle, 88, 32);
        parametersTab.Margin = new Padding(Px(5), 0, 0, 0);
        pages.Controls.Add(connectionTab);
        pages.Controls.Add(parametersTab);
        header.Controls.Add(pages, 1, 0);
        using var connectionPage = Page();
        using var parametersPage = Page();
        var pageHost = new Panel { AutoScroll = true };
        content.Controls.Add(new DraftScrollFrame(pageHost) { Dock = DockStyle.Fill, Margin = Padding.Empty }, 0, 1);
        pageHost.Controls.Add(connectionPage);
        pageHost.Controls.Add(parametersPage);
        connectionTab.Click += (_, _) => ShowPage(false);
        parametersTab.Click += (_, _) => ShowPage(true);
        void ShowPage(bool parameters)
        {
            parameters &= !candidate;
            connectionTab.Selected = connectionPage.Visible = !parameters;
            parametersTab.Selected = parametersPage.Visible = parameters;
            pageHost.AutoScrollPosition = Point.Empty;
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
        var launchOptions = new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Top, WrapContents = true, Margin = new Padding(0, Px(6), 0, 0)
        };
        var manageLauncher = new DraftModelSwitch
        {
            Text = "随 RAMREMPad 启停", AutoSize = true, Margin = new Padding(0, 0, Px(8), 0),
            AccessibleDescription = "打开本地纠词时启动服务，关闭开关或退出应用时结束该服务",
            Cursor = Cursors.Hand
        };
        var editLauncher = Button("选择程序…", DraftSettingsButtonStyle.Outline, 111, 30, cloud: false);
        using var launchTip = new DraftToolTip();
        launchOptions.Controls.Add(manageLauncher);
        launchOptions.Controls.Add(editLauncher);
        FullRow(connectionPage, launchOptions, 6);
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
        var queryEfforts = new LinkLabel
        {
            Text = "查询档位", AutoSize = true, Visible = false, TabStop = true, Font = detailFont, Anchor = AnchorStyles.Left,
            Margin = new Padding(Px(9), 0, 0, 0),
            LinkColor = highContrast ? SystemColors.HotTrack : palette.CloudAccent,
            ActiveLinkColor = highContrast ? SystemColors.HotTrack : palette.CloudAccent
        };
        (string Id, string Label)[] effortOptions = Array.Empty<(string, string)>();
        string preferredEffort = current.ReasoningEffort;

        FullRow(parametersPage, PageTitle("推理"), 0);
        Row(parametersPage, 1, mode.AccessibleName, CompactField(ChoiceSurface(mode), 65));
        Row(parametersPage, 2, effort.AccessibleName, CompactField(ChoiceSurface(effort), 65, queryEfforts));
        var contextTitle = PageTitle("上下文");
        contextTitle.Margin = new Padding(0, Px(9), 0, Px(9));
        FullRow(parametersPage, contextTitle, 3);
        var before = ContextLength("前文字符数", current.ContextBefore);
        var after = ContextLength("后文字符数", current.ContextAfter);
        Row(parametersPage, 4, before.AccessibleName, CompactField(InputSurface(before, "字"), 37));
        Row(parametersPage, 5, after.AccessibleName, CompactField(InputSurface(after, "字"), 37));

        var presets = DraftConnectionPresets(candidate);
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
        candidatePurpose.Click += (_, _) => SelectPurpose(true);
        reviewPurpose.Click += (_, _) => SelectPurpose(false);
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
        queryEfforts.LinkClicked += async (_, _) =>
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
        test.Click += async (_, _) =>
        {
            test.Enabled = false;
            save.Enabled = false;
            feedback.Text = "正在测试连接";
            bool testingCandidate = candidate;
            int revision = settingsRevision;
            try
            {
                var (settings, sessionKey) = ReadSettings(testingCandidate, CaptureFields());
                var decoder = CreateDecoder(testingCandidate, settings, sessionKey) ??
                    throw new InvalidOperationException("请先填写接口地址和模型名。");
                var clock = Stopwatch.StartNew();
                string status;
                string launchStatus = "";
                if (testingCandidate)
                {
                    var launchForTest = UsesLauncher(settings.Endpoint)
                        ? ValidateDraftLocalServiceLaunch(launcher, settings.Endpoint) : null;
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
                if (candidateFields != savedCandidateFields || launcherChanged || (requestedCandidate && enableAfterSave))
                    ValidateChanges(true, candidateFields);
                if (reviewFields != savedReviewFields || (!requestedCandidate && enableAfterSave)) ValidateChanges(false, reviewFields);
                foreach (var change in changes)
                {
                    SaveDraftModelPreferences(PathFor(change.Candidate), change.Preferences);
                    if (change.Candidate)
                    {
                        savedCandidateFields = candidateFields;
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
                        draftCloudKeyUnavailable = false;
                        ApplyDraftCloudSettings(change.Preferences.Enabled == true ? change.Decoder : null);
                        foreach (var window in OtherDraftWindows) window.LoadDraftCloudSettings();
                    }
                }
                dialog.DialogResult = DialogResult.OK;

                void ValidateChanges(bool forCandidate, DraftModelFields fields)
                {
                    try
                    {
                        var (settings, keyValue) = ReadSettings(forCandidate, fields);
                        var decoder = CreateDecoder(forCandidate, settings, keyValue);
                        if (decoder == null && enableAfterSave && forCandidate == requestedCandidate)
                            throw new InvalidOperationException("请先填写接口地址和模型名。");
                        bool? enabled = forCandidate ? null : decoder != null && (enableAfterSave && !requestedCandidate || draftDecoder != null);
                        string protectedKey = decoder != null && !settings.UseEnvironmentKey && fields.RememberKey && keyValue.Length > 0
                            ? ProtectDraftCloudKey(settings.Endpoint, keyValue) : null;
                        LocalServiceLaunch launch = null;
                        if (forCandidate)
                        {
                            launch = launcherChanged ? ValidateDraftLocalServiceLaunch(launcher, settings.Endpoint) :
                                draftCandidatePreferences.Launcher;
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

        void SelectPurpose(bool forCandidate)
        {
            if (candidate == forCandidate) return;
            StoreCurrentFields();
            candidate = forCandidate;
            ShowPurpose();
        }

        void ShowPurpose()
        {
            var fields = candidate ? candidateFields : reviewFields;
            current = PreferencesFor(candidate);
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
            ShowPage(false);
        }

        bool UsesLauncher(string address) => launcher?.Enabled == true && !string.IsNullOrWhiteSpace(launcher.Executable) &&
            (launcher != savedLauncher || SameCloudEndpoint(address, launcher.Endpoint));

        void UpdateLaunchControls()
        {
            launchOptions.Visible = candidate;
            if (!candidate) return;
            updatingLauncher = true;
            try
            {
                manageLauncher.Checked = UsesLauncher(endpoint.Text.Trim());
                editLauncher.Text = string.IsNullOrWhiteSpace(launcher?.Executable) ? "选择程序…" : "启动设置…";
                launchTip.SetToolTip(editLauncher, launcher?.Executable ?? "");
            }
            finally { updatingLauncher = false; }
        }

        void ConfigureLauncher()
        {
            string address = endpoint.Text.Trim();
            LocalServiceLaunch edited;
            if (string.IsNullOrWhiteSpace(launcher?.Executable))
            {
                string program = ChooseDraftLauncherProgram(dialog, null);
                edited = program == null ? null : new LocalServiceLaunch(address, program, null);
            }
            else edited = EditDraftLauncher(dialog, launcher, address, manageLauncher.Checked);
            if (edited != null)
            {
                launcher = edited;
                settingsRevision++;
                feedback.Text = "";
            }
            UpdateLaunchControls();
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
            using var editor = new Form
            {
                Text = "本地服务启动设置", Font = Font, ForeColor = ink, BackColor = paper,
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                AutoScaleMode = AutoScaleMode.None, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
                ClientSize = new Size(Math.Min(Px(555), available.Width - Px(24)), Math.Min(Px(260), available.Height - Px(38)))
            };
            editor.Shown += (_, _) => ApplyDraftCaptionColors(editor.Handle);
            var layout = new TableLayoutPanel
            {
                ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Margin = Padding.Empty
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            editor.Controls.Add(layout);
            var scroll = new Panel { AutoScroll = true };
            layout.Controls.Add(new DraftScrollFrame(scroll) { Dock = DockStyle.Fill, Margin = Padding.Empty }, 0, 0);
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
            Row(fields, 0, program.AccessibleName, WithBrowse(InputSurface(program), browseProgram));
            Row(fields, 1, arguments.AccessibleName, InputSurface(arguments));
            Row(fields, 2, working.AccessibleName, WithBrowse(InputSurface(working), browseWorking));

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
            message.MaximumSize = new Size(Math.Max(1, editor.ClientSize.Width - message.Margin.Horizontal), 0);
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
                ReasoningProvider: fields.ReasoningProvider)), sessionKey);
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
            Text = label, VisualStyle = style, Cloud = cloud, Size = new Size(Px(width), Px(height)), Margin = Padding.Empty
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

        Control InputSurface(TextBox input, string unit = null)
        {
            int height = Px(36);
            var surface = new Panel
            {
                Padding = new Padding(Px(11), 0, Px(unit == null ? 11 : 33), 0), Height = height,
                Margin = Padding.Empty, Dock = DockStyle.Top
            };
            surface.Controls.Add(input);
            surface.Layout += (_, _) =>
            {
                int top = Math.Max(0, (surface.Height - input.PreferredHeight) / 2);
                if (surface.Padding.Top != top)
                    surface.Padding = new Padding(surface.Padding.Left, top, surface.Padding.Right, 0);
            };
            input.Enter += (_, _) => surface.Invalidate();
            input.Leave += (_, _) => surface.Invalidate();
            surface.Click += (_, _) => input.Focus();
            surface.Paint += (_, e) =>
            {
                if (surface.Width < 2 || surface.Height < 2) return;
                using var fill = new SolidBrush(fieldPaper);
                using var border = new Pen(highContrast ? rule : input.Focused ? palette.CloudAccent : palette.Rule);
                using var shape = DraftChromeShape(new RectangleF(0.5f, 0.5f, surface.Width - 1, surface.Height - 1), Px(7));
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                e.Graphics.FillPath(fill, shape);
                e.Graphics.DrawPath(border, shape);
                if (unit != null)
                    TextRenderer.DrawText(e.Graphics, unit, detailFont,
                        new Rectangle(surface.Width - Px(30), 0, Px(26), surface.Height), secondary,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
            };
            return surface;
        }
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
        require(result is { Replacement: "甲乙丙量。", InputTokens: 29, OutputTokens: 9, CachedInputTokens: 11 }, "Claude 结果或用量读取失败");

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

    private sealed class DraftCloudTestTransport(Action<HttpRequestMessage, JsonElement> verify, string response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            verify(request, json.RootElement);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
