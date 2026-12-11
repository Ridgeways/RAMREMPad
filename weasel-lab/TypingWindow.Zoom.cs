using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private const int DraftZoomMinimum = 80;
    private const int DraftZoomDefault = 100;
    private const int DraftZoomMaximum = 160;
    private const int DraftZoomStep = 10;
    private int draftZoomPercent = DraftZoomDefault;
    private int draftZoomWheelDelta;
    private int? draftPendingZoom;
    private Timer draftZoomTimer;
    private Font draftBaseUiFont;
    private Font draftScaledUiFont;
    private DraftZoomInput draftZoomInput;

    internal float DraftUiScale => draftZoomPercent / 100f;

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendDraftWindowMessage(IntPtr window, int message, IntPtr parameter, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr window, IntPtr rectangle, IntPtr region, uint flags);

    private void InitializeDraftZoom()
    {
        draftBaseUiFont = Font;
        draftZoomTimer = new Timer { Interval = 16 };
        draftZoomTimer.Tick += (_, _) => ApplyPendingDraftZoom();
        Shown += (_, _) =>
        {
            draftZoomInput = new DraftZoomInput(this);
            Application.AddMessageFilter(draftZoomInput);
        };
        Disposed += (_, _) =>
        {
            if (draftZoomInput != null) Application.RemoveMessageFilter(draftZoomInput);
            draftZoomTimer.Dispose();
            draftScaledUiFont?.Dispose();
        };
    }

    private bool TryDraftZoomShortcut(Keys keys)
    {
        if (keys != (Keys.Control | Keys.D0) && keys != (Keys.Control | Keys.NumPad0)) return false;
        draftZoomWheelDelta = 0;
        SetDraftUiZoom(DraftZoomDefault);
        return true;
    }

    private void SetDraftUiZoom(int percent, bool persist = true)
    {
        draftZoomTimer.Stop();
        draftPendingZoom = null;
        percent = Math.Clamp(percent, DraftZoomMinimum, DraftZoomMaximum);
        if (percent == draftZoomPercent) return;

        var document = DraftEditor;
        bool anchorViewport = document.IsHandleCreated && document.ClientSize.Height > 0;
        int anchor = anchorViewport ? document.GetCharIndexFromPosition(Point.Empty) : 0;
        int before = anchorViewport ? document.GetPositionFromSourceIndex(anchor).Y : 0;
        float previousScale = DraftUiScale;
        draftZoomPercent = percent;
        var oldFont = draftScaledUiFont;
        draftScaledUiFont = percent == DraftZoomDefault ? null : new Font(draftBaseUiFont.FontFamily,
            draftBaseUiFont.SizeInPoints * DraftUiScale, draftBaseUiFont.Style, GraphicsUnit.Point);

        const int SetRedraw = 0x000B;
        IntPtr redrawHandle = document.IsHandleCreated && document.Visible ? document.Handle : IntPtr.Zero;
        if (redrawHandle != IntPtr.Zero)
            SendDraftWindowMessage(redrawHandle, SetRedraw, IntPtr.Zero, IntPtr.Zero);
        try
        {
            SuspendLayout();
            draftChrome.SuspendLayout();
            try
            {
                Font = draftScaledUiFont ?? draftBaseUiFont;
                draftChrome.UiScale = DraftUiScale;
                foreach (DraftTab tab in draftTabs)
                {
                    tab.Document.SetDraftUiZoom(DraftUiScale);
                    if (tab != activeDraftTab)
                        tab.Viewport = new Point(tab.Viewport.X, (int)Math.Round(tab.Viewport.Y * DraftUiScale / previousScale));
                }
                SizeDraftChrome();
                SizeDraftTabs();
                SizeDraftNavigation();
                RefreshDraftPopupSizing();
            }
            finally
            {
                draftChrome.ResumeLayout(true);
                ResumeLayout(true);
                oldFont?.Dispose();
            }

            if (anchorViewport)
            {
                Point viewport = document.GetViewport();
                int after = document.GetPositionFromSourceIndex(anchor).Y;
                document.RestoreViewport(new Point(viewport.X, Math.Max(0, viewport.Y + after - before)));
            }
        }
        finally
        {
            if (redrawHandle != IntPtr.Zero && document.IsHandleCreated && document.Handle == redrawHandle)
                SendDraftWindowMessage(redrawHandle, SetRedraw, new IntPtr(1), IntPtr.Zero);
        }
        QueueDraftChrome();
        QueueDraftInlineBar();
        popup.RefreshScale();
        // Erase both the native editor and the managed rails once their bounds have settled.
        if (IsHandleCreated && Visible)
        {
            const uint invalidate = 0x0001, erase = 0x0004, allChildren = 0x0080, frame = 0x0400;
            RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, invalidate | erase | allChildren | frame);
        }
        if (persist) QueueDraftLayoutSave();
    }

    private void QueueDraftZoomSteps(int steps)
    {
        int current = draftPendingZoom ?? draftZoomPercent;
        int next = Math.Clamp(current + steps * DraftZoomStep, DraftZoomMinimum, DraftZoomMaximum);
        if (next == current) return;
        draftPendingZoom = next;
        if (!draftZoomTimer.Enabled) draftZoomTimer.Start();
    }

    private void ApplyPendingDraftZoom()
    {
        if (draftPendingZoom is int requested) SetDraftUiZoom(requested);
        else draftZoomTimer.Stop();
    }

    private void VerifyDraftZoom(Action<bool, string> require)
    {
        int originalZoom = draftZoomPercent;
        Size originalSize = ClientSize;
        double? originalFraction = draftChrome.NavigationFraction;
        try
        {
            SetDraftUiZoom(DraftZoomDefault, persist: false);
            DraftEditor.DocumentText = "缩放保留这行";
            DraftEditor.SetSourceSelection(DraftEditor.TextLength, 0);
            InsertCommit("和撤销");
            int caret = DraftEditor.SourceSelectionStart;
            int header = draftChrome.FileCommandsHost.Height;
            int footer = draftFooterBar.Height;
            int tabs = draftTabsStrip.Height;
            float font = Font.SizeInPoints;

            require(!WheelOn(DraftEditor, 120, control: false) && draftZoomPercent == DraftZoomDefault,
                "普通滚轮触发了界面缩放");
            require(WheelOn(DraftEditor, 60, control: true) && draftPendingZoom == null &&
                WheelOn(draftFileButton, 60, control: true) && draftPendingZoom == 110 &&
                draftZoomPercent == DraftZoomDefault,
                "高精度滚轮或工具栏上的 Ctrl+滚轮没有全局缩放");
            ApplyPendingDraftZoom();
            require(DraftEditor.ZoomFactor > 1 && Font.SizeInPoints > font &&
                draftChrome.FileCommandsHost.Height > header && draftFooterBar.Height > footer && draftTabsStrip.Height > tabs,
                "正文、工具栏、底栏和标签页没有一起缩放");
            require(ClientSize == originalSize, "手动缩放改变了窗口大小");
            require(DraftEditor.SourceSelectionStart == caret && DraftEditor.CanUndo &&
                DraftEditor.DocumentText == "缩放保留这行和撤销", "缩放影响了正文、光标或撤销记录");
            require(WheelOn(draftFileButton, 120, control: true) && WheelOn(draftFileButton, 120, control: true) &&
                WheelOn(DraftEditor, -120, control: true) && draftPendingZoom == 120 && draftZoomPercent == 110,
                "快速滚轮未合并缩放请求");
            ApplyPendingDraftZoom();
            require(draftZoomPercent == 120 && draftPendingZoom == null, "合并的滚轮没有实际缩放");
            WheelOn(draftFileButton, 2400, control: true);
            ApplyPendingDraftZoom();
            require(draftZoomPercent == DraftZoomMaximum, "Ctrl+滚轮超过了缩放上限");
            WheelOn(DraftEditor, -2400, control: true);
            ApplyPendingDraftZoom();
            require(draftZoomPercent == DraftZoomMinimum, "Ctrl+滚轮低于缩放下限");
            require(TryDraftZoomShortcut(Keys.Control | Keys.D0) && draftZoomPercent == DraftZoomDefault,
                "Ctrl+0 未还原默认界面大小");
            WheelOn(DraftEditor, 120, control: true);
            TryDraftZoomShortcut(Keys.Control | Keys.D0);
            ApplyPendingDraftZoom();
            require(draftZoomPercent == DraftZoomDefault && !draftZoomTimer.Enabled,
                "Ctrl+0 还原后应用了尚未处理的滚轮缩放");

            if (draftPreferencesPath != null)
            {
                SetDraftUiZoom(130, persist: false);
                draftChrome.NavigationFraction = 0.42;
                FinishDraftLayoutSave();
                SaveDraftLayout();
                SetDraftUiZoom(DraftZoomDefault, persist: false);
                draftChrome.NavigationFraction = null;
                LoadDraftPreferences();
                require(draftZoomPercent == 130 && draftChrome.NavigationFraction == 0.42,
                    "重读设置未恢复整窗缩放与目录比例");
            }
        }
        finally
        {
            SetDraftUiZoom(originalZoom, persist: false);
            draftChrome.NavigationFraction = originalFraction;
            ClientSize = originalSize;
            FinishDraftLayoutSave();
            if (draftPreferencesPath != null) SaveDraftLayout();
        }

        bool WheelOn(Control target, short delta, bool control)
        {
            int parameters = ((int)delta << 16) | (control ? 0x0008 : 0);
            var message = Message.Create(target.Handle, 0x020A, (IntPtr)parameters, IntPtr.Zero);
            return draftZoomInput.PreFilterMessage(ref message);
        }
    }

    private sealed class DraftZoomInput(TypingWindow window) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message message)
        {
            const int Wheel = 0x020A;
            const int ControlDown = 0x0008;
            if (message.Msg != Wheel || Control.FromChildHandle(message.HWnd)?.FindForm() != window) return false;

            int delta = unchecked((short)(message.WParam.ToInt64() >> 16));
            if ((message.WParam.ToInt64() & ControlDown) == 0)
                return window.draftChrome.ScrollRightWheelAt(CaptionMessagePoint(message.LParam), delta);
            window.draftZoomWheelDelta += delta;
            int steps = window.draftZoomWheelDelta / SystemInformation.MouseWheelScrollDelta;
            window.draftZoomWheelDelta %= SystemInformation.MouseWheelScrollDelta;
            window.QueueDraftZoomSteps(steps);
            return true;
        }
    }
}
