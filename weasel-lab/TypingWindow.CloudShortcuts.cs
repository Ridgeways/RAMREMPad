using System;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private const Keys DefaultCloudReviewShortcut = Keys.F8;
    private const Keys DefaultCloudUndoShortcut = Keys.Shift | Keys.F8;
    private const Keys DefaultCloudApplyShortcut = Keys.F9;
    private const Keys DefaultCommitReviewShortcut = Keys.LMenu;
    private Keys draftCommitReviewShortcut = DefaultCommitReviewShortcut;
    private Keys draftCloudReviewShortcut = DefaultCloudReviewShortcut;
    private Keys draftCloudUndoShortcut = DefaultCloudUndoShortcut;
    private Keys draftCloudApplyShortcut = DefaultCloudApplyShortcut;

    private static string ShortcutLabel(Keys shortcut) => shortcut switch
    {
        Keys.None => "已关闭",
        Keys.LMenu => "左 Alt",
        Keys.RMenu => "右 Alt",
        Keys.LControlKey => "左 Ctrl",
        Keys.RControlKey => "右 Ctrl",
        Keys.Apps => "菜单键",
        _ => new KeysConverter().ConvertToInvariantString(shortcut)
    };

    private static string CommitReviewShortcutError(Keys key, Keys review, Keys undo, Keys apply)
    {
        if (key == Keys.None) return null;
        if (key == review || key == undo || key == apply) return "上屏并改句需要单独的快捷键。";
        if ((key & Keys.KeyCode) == Keys.F6 && (key & Keys.Alt) == 0) return "F6 用于切换焦点。";
        return CloudShortcutError(key);
    }

    private static bool StandaloneReviewKey(Keys key) =>
        key is Keys.LMenu or Keys.RMenu or Keys.LControlKey or Keys.RControlKey or Keys.Apps;

    // WinForms reports both sides as Menu/ControlKey. Record and dispatch
    // from the same physical key, and wait for release so chords stay usable.
    private struct ReviewKeyPress
    {
        private Keys held;
        private int? leftControlTime;
        internal bool Pending => held != Keys.None;
        internal void Cancel() => this = default;

        private static Keys Physical(Keys key, IntPtr flags)
        {
            bool extended = (flags.ToInt64() & (1L << 24)) != 0;
            return key switch
            {
                Keys.Menu => extended ? Keys.RMenu : Keys.LMenu,
                Keys.ControlKey => extended ? Keys.RControlKey : Keys.LControlKey,
                _ => key
            };
        }

        internal Keys Press(Keys raw, IntPtr flags, Keys modifiers)
        {
            Keys key = Physical(raw, flags);
            if ((flags.ToInt64() & (1L << 30)) != 0)
            {
                if (key != held) Cancel();
                return held;
            }
            // AltGr layouts synthesize left Ctrl immediately before right Alt.
            bool altGr = key == Keys.RMenu && leftControlTime == GetMessageTime();
            Cancel();
            if (!StandaloneReviewKey(key)) return Keys.None;
            if (key == Keys.LControlKey) leftControlTime = GetMessageTime();
            if (key is Keys.LMenu or Keys.RMenu) modifiers &= ~Keys.Alt;
            if (key is Keys.LControlKey or Keys.RControlKey || altGr) modifiers &= ~Keys.Control;
            if (modifiers == Keys.None) held = key;
            return held;
        }

        internal Keys Release(Keys raw, IntPtr flags)
        {
            Keys key = Physical(raw, flags) == held ? held : Keys.None;
            Cancel();
            return key;
        }
    }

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
        if (StandaloneReviewKey(shortcut)) return null;
        Keys key = shortcut & Keys.KeyCode;
        Keys modifiers = shortcut & Keys.Modifiers;
        Keys controlOrAlt = modifiers & (Keys.Control | Keys.Alt);
        bool functionKey = key is >= Keys.F1 and <= Keys.F24;
        bool letterOrDigit = key is (>= Keys.A and <= Keys.Z) or (>= Keys.D0 and <= Keys.D9);
        if (controlOrAlt == (Keys.Control | Keys.Alt) || (!functionKey && !(letterOrDigit && controlOrAlt != Keys.None)))
            return "可单独按左右 Alt、左右 Ctrl、菜单键、功能键，或用 Ctrl / Alt 搭配字母或数字。";

        // Leave editor commands, input-method hotkeys and Windows window controls available.
        if (shortcut is Keys.F3 or (Keys.Shift | Keys.F3) or (Keys.Shift | Keys.F10) or (Keys.Alt | Keys.F4) ||
            modifiers == Keys.Control && key is (Keys.A or Keys.B or Keys.C or Keys.D0 or Keys.E or Keys.F or Keys.I or Keys.J or
                Keys.L or Keys.N or Keys.O or Keys.R or Keys.S or Keys.T or Keys.U or Keys.V or Keys.W or Keys.X or Keys.Y or Keys.Z) ||
            modifiers == (Keys.Control | Keys.Shift) && key is ((>= Keys.D0 and <= Keys.D9) or Keys.C or Keys.S or Keys.V or Keys.Z))
            return "这个快捷键已被占用。";
        return null;
    }

    private (Control Surface, DraftShortcutButton Review, DraftShortcutButton Undo, DraftShortcutButton Apply, DraftShortcutButton Commit)
        CreateDraftCloudShortcutSettings(Func<int, int> px, Action<string> feedback)
    {
        var layout = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 5, Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, px(6), 0, 0),
            Padding = new Padding(0, px(4), 0, 0)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        layout.Paint += (_, e) =>
        {
            using var pen = new Pen(DraftPalette.Current.Border);
            e.Graphics.DrawLine(pen, 0, 0, layout.Width, 0);
        };
        layout.Controls.Add(new Label
        {
            Text = "改句快捷键", ForeColor = TrialDocumentEditor.SecondaryInk, AutoSize = true,
            Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 0, px(4))
        }, 0, 0);
        var reset = new DraftSettingsButton
        {
            Text = "恢复默认", AccessibleName = "恢复默认改句快捷键", VisualStyle = DraftSettingsButtonStyle.Subtle,
            Size = new Size(px(82), px(26)), Margin = new Padding(0, 0, 0, px(4)), Anchor = AnchorStyles.Right
        };
        layout.Controls.Add(reset, 1, 0);
        var review = AddShortcut("改句", draftCloudReviewShortcut, 1);
        var commit = AddShortcut("上屏并改句", draftCommitReviewShortcut, 2, optional: true);
        var apply = AddShortcut("应用建议", draftCloudApplyShortcut, 3);
        var undo = AddShortcut("撤回改句", draftCloudUndoShortcut, 4);
        reset.Click += (_, _) =>
        {
            review.SetShortcut(DefaultCloudReviewShortcut);
            commit.SetShortcut(DefaultCommitReviewShortcut);
            apply.SetShortcut(DefaultCloudApplyShortcut);
            undo.SetShortcut(DefaultCloudUndoShortcut);
            feedback("");
        };
        return (layout, review, undo, apply, commit);

        DraftShortcutButton AddShortcut(string label, Keys keys, int row, bool optional = false)
        {
            var margin = row == layout.RowCount - 1 ? Padding.Empty : new Padding(0, 0, 0, px(5));
            layout.Controls.Add(new Label
            {
                Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = margin
            }, 0, row);
            var button = new DraftShortcutButton(keys, feedback, optional)
            {
                AccessibleName = label + "快捷键", VisualStyle = DraftSettingsButtonStyle.Outline,
                Dock = DockStyle.Top, Height = px(27), Margin = margin, UseMnemonic = false
            };
            layout.Controls.Add(button, 1, row);
            return button;
        }
    }

    private sealed class DraftShortcutButton : DraftSettingsButton
    {
        private readonly Action<string> feedback;
        private bool capturing;
        private readonly bool optional;
        private ReviewKeyPress press;
        internal Keys Shortcut { get; private set; }

        internal DraftShortcutButton(Keys shortcut, Action<string> feedback, bool optional = false)
        {
            this.feedback = feedback;
            this.optional = optional;
            SetShortcut(shortcut);
        }

        internal void SetShortcut(Keys shortcut)
        {
            capturing = false;
            press.Cancel();
            Shortcut = shortcut;
            Text = ShortcutLabel(shortcut);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            capturing = true;
            Text = "按下快捷键";
            feedback(optional ? "按退格键或 Delete 可关闭这个快捷键。" : "");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (!capturing) return base.ProcessCmdKey(ref msg, keyData);
            var key = keyData & Keys.KeyCode;
            if (press.Press(key, msg.LParam, keyData & Keys.Modifiers) != Keys.None) return true;
            switch (key)
            {
                case Keys.Delete or Keys.Back when optional && keyData == key:
                    SetShortcut(Keys.None);
                    feedback("");
                    return true;
                case Keys.Tab:
                    SetShortcut(Shortcut);
                    feedback("");
                    return base.ProcessCmdKey(ref msg, keyData);
                case Keys.Escape:
                    SetShortcut(Shortcut);
                    feedback("");
                    return true;
                case Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey:
                case Keys.ControlKey or Keys.LControlKey or Keys.RControlKey:
                case Keys.Menu or Keys.LMenu or Keys.RMenu:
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

        protected override void WndProc(ref Message message)
        {
            if (capturing && message.Msg is 0x101 or 0x105)
            {
                Keys key = press.Release((Keys)message.WParam.ToInt32(), message.LParam);
                if (key != Keys.None)
                {
                    SetShortcut(key);
                    feedback("");
                    return;
                }
            }
            base.WndProc(ref message);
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
