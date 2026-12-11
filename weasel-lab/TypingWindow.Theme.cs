using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private DraftThemeSettings CurrentDraftTheme { get; set; } = DraftThemeSettings.Default;

    private void ApplyDraftTheme(DraftThemeSettings settings)
    {
        if (draft == null) return;
        if (settings == null || !settings.TryGetColors(out _, out _, out _)) settings = DraftThemeSettings.Default;
        CurrentDraftTheme = settings;
        var theme = DraftPalette.FromSettings(settings);
        DraftPalette.Current = theme;

        SuspendLayout();
        try
        {
            BackColor = theme.Paper;
            ForeColor = theme.Ink;
            UpdateDraftFooter();
            draftCharacterCount.ForeColor = theme.SecondaryInk;
            draftViewStrip.BackColor = theme.Segment;
            draftFooterBar.Parent.BackColor = theme.Chrome;
            draftFooterRule.BackColor = theme.Rule;
            DraftEditor.ApplyCurrentTheme();
            draftChrome.ApplyCurrentTheme();
            ApplyDraftTabTheme();
            ApplyDraftNavigationTheme();
            popup.ApplyCurrentTheme();

            foreach (ToolStrip strip in new ToolStrip[] { draftInlineBar, draftFileMenu, draftMenu })
            {
                if (strip == null) continue;
                strip.BackColor = theme.PopupPaper;
                strip.ForeColor = theme.Ink;
            }
            if (IsHandleCreated) ApplyDraftCaptionColors(Handle);
        }
        finally
        {
            ResumeLayout();
            Invalidate(true);
        }
    }
}
