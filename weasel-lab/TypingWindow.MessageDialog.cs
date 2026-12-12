using System;
using System.Drawing;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private DialogResult ShowDraftMessage(string message, string caption, MessageBoxButtons buttons,
        MessageBoxIcon icon, MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1)
    {
        var results = buttons switch
        {
            MessageBoxButtons.OK => new[] { DialogResult.OK },
            MessageBoxButtons.YesNo => new[] { DialogResult.Yes, DialogResult.No },
            MessageBoxButtons.YesNoCancel => new[] { DialogResult.Yes, DialogResult.No, DialogResult.Cancel },
            _ => throw new ArgumentOutOfRangeException(nameof(buttons))
        };
        int primary = defaultButton == MessageBoxDefaultButton.Button2 ? 1 : 0;
        int Px(int units) => DraftPopupPixels(units);
        var palette = DraftPalette.Current;
        bool contrast = SystemInformation.HighContrast;
        using var dialog = new Form
        {
            Text = caption, Font = Font, AccessibleRole = AccessibleRole.Alert, AccessibleDescription = message,
            BackColor = contrast ? SystemColors.Window : palette.Paper,
            ForeColor = contrast ? SystemColors.WindowText : palette.Ink,
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            AutoScaleMode = AutoScaleMode.None, MaximizeBox = false, MinimizeBox = false,
            ShowIcon = false, ShowInTaskbar = false
        };
        dialog.HandleCreated += (_, _) => ApplyDraftCaptionColors(dialog.Handle);

        Rectangle work = Screen.FromControl(this).WorkingArea;
        int width = Math.Min(Px(430), work.Width - Px(28));
        int margin = Px(20), gap = Px(8), buttonHeight = Px(34);
        int iconSize = Px(30), textStart = margin + iconSize + Px(14);
        var symbol = icon switch
        {
            MessageBoxIcon.Warning => SystemIcons.Warning,
            MessageBoxIcon.Question => SystemIcons.Question,
            _ => SystemIcons.Information
        };
        dialog.Paint += (_, e) => e.Graphics.DrawIcon(symbol, new Rectangle(margin, margin, iconSize, iconSize));

        // GDI+ also wraps long filenames with no word boundaries. Keep the actions
        // outside the scrolling region when the document name spans many lines.
        var body = new Label
        {
            Text = message, Font = Font, UseMnemonic = false, UseCompatibleTextRendering = true,
            TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
        };
        int bodyWidth = Math.Max(1, width - textStart - margin);
        int maxHeight = Math.Max(iconSize, work.Height - Px(62) - 3 * margin - buttonHeight);
        int BodyHeight(int w) => Math.Max(iconSize, body.GetPreferredSize(new Size(w, 0)).Height + Px(2));
        int bodyHeight = BodyHeight(bodyWidth);
        if (bodyHeight > maxHeight)
        {
            bodyWidth = Math.Max(1, bodyWidth - SystemInformation.VerticalScrollBarWidth - Px(2));
            bodyHeight = BodyHeight(bodyWidth);
        }
        int visibleHeight = Math.Min(bodyHeight, maxHeight);
        int buttonTop = margin * 2 + visibleHeight;
        dialog.ClientSize = new Size(width, buttonTop + buttonHeight + margin);
        var viewport = new Panel { AutoScroll = true };
        body.Size = new Size(bodyWidth, bodyHeight);
        viewport.Controls.Add(body);
        dialog.Controls.Add(new DraftScrollFrame(viewport, horizontal: true)
        {
            Bounds = new Rectangle(textStart, margin, width - textStart - margin, visibleHeight)
        });

        int buttonWidth = Math.Min(Px(84), (width - 2 * margin - gap * (results.Length - 1)) / results.Length);
        for (int i = 0; i < results.Length; i++)
        {
            var action = new DraftSettingsButton
            {
                Text = results[i] switch
                {
                    DialogResult.Yes => "是(&Y)",
                    DialogResult.No => "否(&N)",
                    DialogResult.Cancel => "取消",
                    _ => "确定"
                },
                DialogResult = results[i], TabIndex = i,
                VisualStyle = i == primary ? DraftSettingsButtonStyle.Primary : DraftSettingsButtonStyle.Outline,
                Bounds = new Rectangle(width - margin - buttonWidth - (results.Length - 1 - i) * (buttonWidth + gap),
                    buttonTop, buttonWidth, buttonHeight)
            };
            dialog.Controls.Add(action);
            if (i == primary)
            {
                dialog.AcceptButton = action;
                dialog.ActiveControl = action;
            }
            if (i == results.Length - 1) dialog.CancelButton = action;
        }

        // Treat closing the window like Escape. Neither can authorize an overwrite
        // or discard the user's unsaved changes.
        var answer = dialog.ShowDialog(this);
        return answer == DialogResult.Cancel ? results[^1] : answer;
    }
}
