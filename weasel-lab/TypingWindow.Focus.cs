using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private bool draftCompositionSuspended;

    private void FocusDraftControl(Control target)
    {
        bool leavingEditor = editor.Focused && target != editor;
        if (target == draftSearch) FocusDraftSearch();
        else target.Focus();
        if (leavingEditor && !editor.Focused && lab.Input().Length != 0)
        {
            // Preserve the engine's page, highlight, pending choice and insertion point.
            draftCompositionSuspended = true;
            compositionHidden = true;
            popup.Hide();
        }
    }

    private void ResumeDraftComposition()
    {
        if (!draftCompositionSuspended) return;
        draftCompositionSuspended = false;
        compositionHidden = false;
        RenderCandidates();
    }

    private List<Control> DraftFocusOrder()
    {
        // The toolbar, tab strip and footer live in separate WinForms containers.
        // Visit their visible commands in reading order, then return to writing.
        var order = new List<Control>(draftTabs.Count + 16);
        void Add(Control control)
        {
            if (control is { TabStop: true, CanSelect: true, Width: > 0, Height: > 0 }) order.Add(control);
        }
        Add(draftFileButton);
        Add(draftNavigationButton);
        Add(draftRenderButton);
        Add(draftSourceButton);
        foreach (var tab in draftTabs) Add(tab.SelectButton);
        Add(addDraftTab);
        if (draftNavigation.Visible)
        {
            // An empty search box is represented by a hint until it gets focus.
            if (draftSearch.Enabled && draftSearchSurface.Visible) order.Add(draftSearch);
            Add(draftSearchPrevious);
            Add(draftSearchNext);
            Add(draftNavigationList);
            Add(draftChrome.NavigationDividerControl);
        }
        Add(draftLanguageButton);
        Add(enableModel);
        Add(draftCloudSwitch);
        Add(draftStatus);
        Add(draftScrollToEnd);
        return order;
    }

    private bool TryDraftFocusShortcut(Keys keys, IntPtr state)
    {
        bool switchArea = (keys & Keys.KeyCode) == Keys.F6 && (keys & Keys.Alt) == 0;
        bool tab = keys is Keys.Tab or (Keys.Shift | Keys.Tab);
        if (!switchArea && (!tab && keys != Keys.Escape || editor.Focused)) return false;
        if (!ContainsFocus || showingDraftSettings) return false;
        if (switchArea)
        {
            // Preserve custom review bindings. There are four F6 combinations and
            // only three review commands, so at least one remains available.
            if (editor.Focused && (keys == draftCloudReviewShortcut || keys == draftCloudApplyShortcut ||
                keys == draftCloudUndoShortcut)) return false;
            if ((state.ToInt64() & (1L << 30)) != 0) return true;
        }
        if (keys == Keys.Escape && draftNavigation.ContainsFocus) return false;
        Control target = editor;
        if (tab || switchArea && editor.Focused)
        {
            var order = DraftFocusOrder();
            bool backward = (keys & Keys.Shift) != 0;
            int index = order.FindIndex(control => control.Focused ||
                control is DraftCommandButton { TabPeer.Focused: true });
            if (index < 0 && !switchArea && !draftTitleBar.ContainsFocus) return false;
            int next = index < 0 ? (backward ? order.Count - 1 : 0) : index + (backward ? -1 : 1);
            if (next >= 0 && next < order.Count) target = order[next];
        }
        // Custom navigation bypasses the default dialog-key handler that
        // normally makes keyboard focus visible after using the mouse.
        const int changeUiState = 0x0127, clearHideFocus = 2 | (1 << 16);
        if (target != editor) SendDraftWindowMessage(Handle, changeUiState, new IntPtr(clearHideFocus), IntPtr.Zero);
        FocusDraftControl(target);
        return true;
    }

    private void VerifyDraftFocusNavigation(Action<bool, string> require)
    {
        bool enabled = Enabled;
        DraftTab original = activeDraftTab;
        try
        {
            Enabled = true;
            NewDraftFile();
            DraftTab second = activeDraftTab;
            require(editor.Focus() && Press(Keys.F6) && draftFileButton.Focused, "F6 没有从正文进入顶部工具栏");
            require(Press(Keys.F6, repeat: true) && draftFileButton.Focused, "长按 F6 反复切换焦点");
            require(Press(Keys.Tab) && draftNavigationButton.Focused && Press(Keys.Shift | Keys.Tab) &&
                draftFileButton.Focused, "工具栏焦点未按视觉顺序前进和后退");
            original.SelectButton.Focus();
            require(Press(Keys.Tab) && second.SelectButton.Focused && second.CloseButton.HasTabFocus &&
                !second.CloseButton.TabStop && Press(Keys.Tab) && addDraftTab.Focused &&
                Press(Keys.Shift | Keys.Tab) && second.SelectButton.Focused, "标签与关闭按钮没有共用一个焦点");
            addDraftTab.Focus();
            require(Press(Keys.Tab) && draftLanguageButton.Focused && Press(Keys.Tab) && enableModel.Focused &&
                Press(Keys.Tab) && draftCloudSwitch.Focused &&
                (!draftStatus.Visible || Press(Keys.Tab) && draftStatus.Focused) &&
                Press(Keys.Tab) && editor.Focused, "底栏焦点顺序不正确或无法回到正文");
            CloseDraftTab(second);

            foreach (char key in "wo") require(DispatchEditorCharacter(key), "焦点切换前未能开始组字");
            string pending = lab.Input(), preedit = preeditText;
            var choices = CandidateEntries().Select(entry => entry.Text).ToArray();
            int caret = editor.SelectionStart;
            var press = Message.Create(Handle, 0x00A1, new IntPtr(CaptionDrag), IntPtr.Zero);
            require(!HandleDraftFrameMessage(ref press) && draftTitleBar.Focused && !popup.IsShowing,
                "标题栏没有移走正文焦点或拦截了系统拖动");
            OnDeactivate(EventArgs.Empty);
            OnActivated(EventArgs.Empty);
            require(!popup.IsShowing && Press(Keys.Tab) && draftFileButton.Focused && Press(Keys.F6) &&
                editor.Focused && popup.IsShowing && lab.Input() == pending && preeditText == preedit &&
                editor.SelectionStart == caret && CandidateEntries().Select(entry => entry.Text).SequenceEqual(choices),
                "切换标题栏、窗口或工具栏时丢失了组字、选词或光标位置");
            require(Press(Keys.Control | Keys.F6) && draftFileButton.Focused, "备用焦点快捷键不可用");
            SendDraftWindowMessage(editor.Handle, 0x0201, new IntPtr(1), IntPtr.Zero);
            require(editor.Focused && popup.IsShowing && lab.Input() == pending && editor.SelectionStart == caret,
                "点击正文时未能恢复原有组字");
        }
        finally
        {
            CancelComposition();
            if (activeDraftTab != original) CloseDraftTab(activeDraftTab);
            editor.Focus();
            Enabled = enabled;
        }

        bool Press(Keys keys, bool repeat = false)
        {
            var message = Message.Create(Handle, 0x0100, new IntPtr((int)(keys & Keys.KeyCode)),
                new IntPtr(repeat ? 1 << 30 : 0));
            return ProcessCmdKey(ref message, keys);
        }
    }
}
