using System;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private const Keys DefaultCloudReviewShortcut = Keys.F8;
    private const Keys DefaultCloudUndoShortcut = Keys.Shift | Keys.F8;
    private const Keys DefaultCloudApplyShortcut = Keys.F9;
    private Keys draftCloudReviewShortcut = DefaultCloudReviewShortcut;
    private Keys draftCloudUndoShortcut = DefaultCloudUndoShortcut;
    private Keys draftCloudApplyShortcut = DefaultCloudApplyShortcut;

    private static string ShortcutLabel(Keys shortcut) => new KeysConverter().ConvertToInvariantString(shortcut);

    private void ApplyDraftCloudShortcuts(Keys reviewShortcut, Keys undoShortcut, Keys? applyShortcut = null)
    {
        draftCloudReviewShortcut = reviewShortcut;
        draftCloudUndoShortcut = undoShortcut;
        draftCloudApplyShortcut = applyShortcut ?? AvailableCloudApplyShortcut(reviewShortcut, undoShortcut);
        UpdateDraftReviewSwitchDescription();
    }

    private static Keys AvailableCloudApplyShortcut(Keys reviewShortcut, Keys undoShortcut)
    {
        foreach (Keys shortcut in new[] { DefaultCloudApplyShortcut, Keys.Control | Keys.F9 })
            if (shortcut != reviewShortcut && shortcut != undoShortcut) return shortcut;
        return Keys.Shift | Keys.F9;
    }

    private void UpdateDraftReviewSwitchDescription()
    {
        if (draftCloudSwitch == null) return;
        draftCloudSwitch.Cloud = !DraftUsesLocalReviewEndpoint;
        string source = draftCloudSwitch.Cloud ? "云端" : "本机";
        draftCloudSwitch.AccessibleDescription = $"{source}，快捷键 {ShortcutLabel(draftCloudReviewShortcut)}";
        PositionDraftReviewSwitch();
        UpdateDraftCloudFooter();
    }

    private static string CloudShortcutError(Keys reviewShortcut, Keys undoShortcut, Keys applyShortcut) =>
        CloudShortcutError(reviewShortcut) ?? CloudShortcutError(undoShortcut) ?? CloudShortcutError(applyShortcut) ??
        (reviewShortcut == undoShortcut || reviewShortcut == applyShortcut || undoShortcut == applyShortcut
            ? "改句、应用建议和撤回需要使用不同的快捷键。" : null);

    private static string CloudShortcutError(Keys shortcut)
    {
        Keys key = shortcut & Keys.KeyCode;
        Keys modifiers = shortcut & Keys.Modifiers;
        Keys controlOrAlt = modifiers & (Keys.Control | Keys.Alt);
        bool functionKey = key is >= Keys.F1 and <= Keys.F24;
        bool letterOrDigit = key is (>= Keys.A and <= Keys.Z) or (>= Keys.D0 and <= Keys.D9);
        if (controlOrAlt == (Keys.Control | Keys.Alt) || (!functionKey && !(letterOrDigit && controlOrAlt != Keys.None)))
            return "请使用功能键，或用 Ctrl / Alt 搭配字母或数字。";

        // Leave editor commands, input-method hotkeys and Windows window controls available.
        if (shortcut is Keys.F3 or (Keys.Shift | Keys.F3) or (Keys.Shift | Keys.F10) or (Keys.Alt | Keys.F4) ||
            modifiers == Keys.Control && key is (Keys.A or Keys.B or Keys.C or Keys.D0 or Keys.E or Keys.F or Keys.I or Keys.J or
                Keys.L or Keys.N or Keys.O or Keys.R or Keys.S or Keys.T or Keys.U or Keys.V or Keys.W or Keys.X or Keys.Y or Keys.Z) ||
            modifiers == (Keys.Control | Keys.Shift) && key is ((>= Keys.D0 and <= Keys.D9) or Keys.C or Keys.S or Keys.V or Keys.Z))
            return "这个快捷键已被占用。";
        return null;
    }

    private (DraftShortcutButton Review, DraftShortcutButton Undo, DraftShortcutButton Apply) AddDraftCloudShortcutSettings(
        Control page, Func<int, int> px, Action<string> feedback)
    {
        var layout = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 4, Dock = DockStyle.Top, AutoSize = true,
            Padding = new Padding(px(14), px(12), px(14), px(10))
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        page.Controls.Add(layout);
        var review = AddShortcut("改句", draftCloudReviewShortcut, 0);
        var apply = AddShortcut("应用建议", draftCloudApplyShortcut, 1);
        var undo = AddShortcut("撤回改句", draftCloudUndoShortcut, 2);
        var reset = new DraftSettingsButton
        {
            Text = "恢复默认", VisualStyle = DraftSettingsButtonStyle.Subtle,
            Size = new Size(px(94), px(32)), Margin = new Padding(0, px(8), 0, 0), Anchor = AnchorStyles.Left
        };
        reset.Click += (_, _) =>
        {
            review.SetShortcut(DefaultCloudReviewShortcut);
            apply.SetShortcut(DefaultCloudApplyShortcut);
            undo.SetShortcut(DefaultCloudUndoShortcut);
            feedback("");
        };
        layout.Controls.Add(reset, 0, 3);
        return (review, undo, apply);

        DraftShortcutButton AddShortcut(string label, Keys keys, int row)
        {
            layout.Controls.Add(new Label
            {
                Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty
            }, 0, row);
            var button = new DraftShortcutButton(keys, feedback)
            {
                AccessibleName = label + "快捷键", VisualStyle = DraftSettingsButtonStyle.Outline,
                Dock = DockStyle.Top, Height = px(34), Margin = new Padding(0, 0, 0, px(6)), UseMnemonic = false
            };
            layout.Controls.Add(button, 1, row);
            return button;
        }
    }

    private sealed class DraftShortcutButton : DraftSettingsButton
    {
        private readonly Action<string> feedback;
        private bool capturing;
        internal Keys Shortcut { get; private set; }

        internal DraftShortcutButton(Keys shortcut, Action<string> feedback)
        {
            this.feedback = feedback;
            SetShortcut(shortcut);
        }

        internal void SetShortcut(Keys shortcut)
        {
            capturing = false;
            Shortcut = shortcut;
            Text = ShortcutLabel(shortcut);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            capturing = true;
            Text = "按下快捷键";
            feedback("");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (!capturing) return base.ProcessCmdKey(ref msg, keyData);
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Tab:
                    SetShortcut(Shortcut);
                    feedback("");
                    return base.ProcessCmdKey(ref msg, keyData);
                case Keys.Escape:
                    SetShortcut(Shortcut);
                    feedback("");
                    return true;
                case Keys.ShiftKey:
                case Keys.ControlKey:
                case Keys.Menu:
                    return true;
            }
            if (CloudShortcutError(keyData) is { } error) feedback(error);
            else
            {
                SetShortcut(keyData);
                feedback("");
            }
            return true;
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            if (!capturing) return;
            SetShortcut(Shortcut);
            feedback("");
        }
    }
}
