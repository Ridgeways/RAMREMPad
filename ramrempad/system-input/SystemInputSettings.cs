using System;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    internal bool ClosingForUpdate => updateCloseApproved;

    private int inputRefreshRevision;

    // An editor can be minimized, editing, or composing when the independent
    // panel saves. Update its input options without restoring or focusing it.
    internal async Task RefreshSystemInputAsync()
    {
        int revision = ++inputRefreshRevision;
        try
        {
            while (!IsDisposed && !Disposing && revision == inputRefreshRevision)
            {
                if (showingDraftSettings || lab.Input().Length != 0)
                {
                    await Task.Delay(140);
                    continue;
                }
                if (draftPreferencesPath == null || !File.Exists(draftPreferencesPath)) return;
                var prefs = JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(draftPreferencesPath));
                if (prefs == null) return;
                string scheme = lab.HasInputScheme(prefs.InputScheme) ? prefs.InputScheme : RimeLab.XiaoheSchema;
                bool changeScheme = scheme != lab.CurrentInputScheme;
                bool changed = changeScheme || DraftInputOptionsChanged(prefs.InputOptions, scheme);
                if (changeScheme && !lab.SelectInputScheme(scheme)) return;
                // A non-current scheme can also have been edited in the flyout.
                ApplyDraftInputOptions(prefs.InputOptions);
                ApplyDraftPreferences(prefs.VerticalCandidates, changed);
                return;
            }
        }
        catch (Exception e) when (IsFileError(e) || e is JsonException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            if (!IsDisposed && !Disposing) SetDraftStatus("未能同步输入设置");
        }
    }

    // A window placement save in Pad must not rebuild the input controls.
    // Use the same input-only snapshot for reuse and save conflicts.
    private static string ReadInputRevision(string path, out DraftPreferences prefs)
    {
        prefs = null;
        if (path == null || !File.Exists(path)) return "";
        try
        {
            prefs = JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(path));
            if (prefs == null) return "";
            return JsonSerializer.Serialize(new { prefs.InputScheme, prefs.VerticalCandidates, prefs.InputOptions });
        }
        catch (Exception e) when (IsFileError(e) || e is JsonException) { return null; }
    }

    // Reuse a pristine panel, including its HWNDs and input session. An edit
    // invalidates the entire draft, including edits to a different scheme.
    internal sealed class InputPreferences : IDisposable
    {
        private readonly Font font = new("Microsoft YaHei UI", 9.5f);
        private readonly RimeLab session;
        private readonly CandidatePopup.Floating surface;
        private readonly TypingWindow owner;
        private readonly SystemInputPanel dialog;
        private readonly Rectangle work;
        private readonly int shapeCount;
        private readonly bool restart;
        internal Form Form => dialog;
        internal bool CanDismiss => dialog.CanDismiss;
        internal bool Edited { get; private set; }

        internal InputPreferences(RimeLab engine, string profile, Point anchor)
        {
            try
            {
                session = engine.CreateSession();
                surface = new CandidatePopup.Floating { Font = font };
                owner = new TypingWindow(session, surface, _ => { })
                {
                    Font = font, draftPreferencesPath = Path.Combine(profile, "settings.json")
                };
                string source = ReadInputRevision(owner.draftPreferencesPath, out var prefs);
                prefs ??= new();
                session.SelectInputScheme(session.HasInputScheme(prefs.InputScheme) ? prefs.InputScheme : RimeLab.XiaoheSchema);
                owner.ApplyDraftInputOptions(prefs.InputOptions);
                owner.popup.VerticalLayout = prefs.VerticalCandidates;
                work = Screen.FromPoint(anchor).WorkingArea;
                shapeCount = session.ShapeTableCount;
                restart = session.ShapeTableRestartRequired;
                dialog = new SystemInputPanel(anchor, font, source);
                owner.CreateDraftSettingsDialog(dialog, dialog.Finish);
                TrackEdits(dialog);
            }
            catch { Dispose(); throw; }
        }

        private void TrackEdits(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                switch (child)
                {
                    case DraftShapeTableEditor shape: shape.AvailabilityChanged += () => Edited = true; break;
                    case DraftSettingsChoice choice: choice.SelectedIndexChanged += Dirty; break;
                    case DraftModelSwitch toggle: toggle.CheckedChanged += Dirty; break;
                    case TextBox field: field.TextChanged += Dirty; break;
                }
                if (child.HasChildren) TrackEdits(child);
            }

            void Dirty(object sender, EventArgs e) => Edited = true;
        }

        internal bool Matches(Point anchor) => work == Screen.FromPoint(anchor).WorkingArea &&
            shapeCount == session.ShapeTableCount && restart == session.ShapeTableRestartRequired &&
            dialog.InputRevision != null && dialog.InputRevision == ReadInputRevision(owner.draftPreferencesPath, out _);

        internal void Prepare() => dialog.Prepare();
        internal void Open(Point anchor, Action<bool> completed) => dialog.Open(anchor, completed);
        internal void Dismiss() => dialog.Finish(false);

        public void Dispose()
        {
            dialog?.Dispose();
            owner?.popup.Dispose();
            owner?.Dispose();
            surface?.Dispose();
            session?.Dispose();
            font.Dispose();
        }
    }

    // System input uses the same Save/Cancel boundary as the rest of Input.
    private (Control Surface, Func<Task> Apply) CreateSystemInputSettings(Form dialog, Func<int, int> px,
        Action<string> feedback)
    {
        var host = SystemInputHost.Current;
        bool configured = host?.Enabled == true;
        bool loginAtOpen = host?.AtLogin == true;
        string inputAtOpen = dialog is SystemInputPanel panel
            ? panel.InputRevision : ReadInputRevision(draftPreferencesPath, out _);
        void CheckCurrentInput()
        {
            // Neither view may overwrite a newer edit made in the other.
            if (inputAtOpen == null || inputAtOpen != ReadInputRevision(draftPreferencesPath, out _) ||
                configured != (host?.Enabled == true) || loginAtOpen != (host?.AtLogin == true))
                throw new InvalidOperationException("输入设置已在别处更改，请重新打开。");
        }
        if (dialog is SystemInputPanel)
        {
            // Installation and launch options belong to Pad. Do not unpack
            // the setup program or query Windows each time the flyout opens.
            return (null, () => { CheckCurrentInput(); return Task.CompletedTask; });
        }
        bool canEdit = host != null && !host.OtherCopy && SystemInputHost.HasSetup;
        var row = new TableLayoutPanel
        {
            ColumnCount = 3, RowCount = 1, Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        DraftModelSwitch Switch(string name, string label, bool value) => new()
        {
            Name = name, Text = label, AutoSize = true, Cursor = Cursors.Hand, Checked = value,
            AccessibleName = label, Enabled = canEdit, Margin = Padding.Empty, Anchor = AnchorStyles.Left
        };
        var toggle = Switch("systemInputEnabled", "系统输入法", configured);
        var startup = Switch("systemInputLogin", "开机自启", !configured || host.AtLogin);
        var action = new DraftSettingsButton
        {
            Name = "systemInputAction", VisualStyle = DraftSettingsButtonStyle.Subtle, Visible = false,
            Size = new Size(px(82), px(27)), Margin = Padding.Empty, Anchor = AnchorStyles.Right
        };
        row.Controls.Add(toggle, 0, 0);
        row.Controls.Add(startup, 1, 0);
        row.Controls.Add(action, 2, 0);
        int? installed = null;
        bool repair = false, remove = false;

        void RefreshRow()
        {
            startup.Visible = toggle.Checked;
            bool needsRepair = configured && installed.HasValue && (installed != 0 || !host.Running);
            action.Visible = canEdit && (toggle.Checked ? needsRepair :
                installed.HasValue && installed != SystemInputHost.Missing);
            action.Text = toggle.Checked
                ? repair ? "撤销" : installed == 0 ? "重新启动" :
                    installed == SystemInputHost.UserDisabled ? "重新启用" : "更新组件"
                : remove ? "撤销卸载" : "卸载组件";
            action.AccessibleName = action.Text;
        }

        toggle.CheckedChanged += (_, _) =>
        {
            repair = remove = false;
            RefreshRow();
        };
        action.Click += (_, _) =>
        {
            if (toggle.Checked) repair = !repair;
            else remove = !remove;
            RefreshRow();
        };
        RefreshRow();
        dialog.Shown += async (_, _) =>
        {
            if (host == null) return;
            if (!canEdit)
            {
                feedback(host.OtherCopy ? "其他副本已启用系统输入法" : "缺少系统输入组件");
                return;
            }
            // Opening the default settings tab must not launch the installer on
            // systems where the user has never installed a text service.
            if (!configured && !Directory.Exists(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RAMREMPad Input"))) return;
            try
            {
                installed = await host.StatusAsync();
                if (row.IsDisposed) return;
                RefreshRow();
                if (host.StartupError != null) feedback(host.StartupError);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or
                UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (!row.IsDisposed) feedback("无法检查系统输入组件");
            }
        };

        async Task ApplyAsync()
        {
            if (!canEdit) return;
            CheckCurrentInput();
            bool enable = toggle.Checked;
            if (remove && MessageBox.Show(dialog, "从这台电脑卸载输入组件？其他账户也会停用，个人词库保留。",
                "卸载系统输入法", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes)
                throw new InvalidOperationException("已取消卸载");
            try
            {
                if (enable != configured || repair || remove)
                {
                    await host.ChangeAsync(enable, startup.Checked, remove);
                    configured = host.Enabled;
                    repair = remove = false;
                }
                else if (enable && startup.Checked != host.AtLogin) host.SetLogin(startup.Checked);
            }
            catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
                System.Security.SecurityException)
            {
                throw new InvalidOperationException("无法保存系统输入法设置", error);
            }
        }
        return (row, ApplyAsync);
    }
}
