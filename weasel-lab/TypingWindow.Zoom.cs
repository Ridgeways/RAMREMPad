using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private const int DraftZoomMinimum = 80;
    private const int DraftZoomDefault = 100;
    private const int DraftZoomMaximum = 160;
    private const int DraftZoomStep = 10;
    private const int DraftZoomSettleMs = 108;
    private int draftZoomPercent = DraftZoomDefault;
    private int draftZoomWheelDelta;
    private int? draftPendingZoom;
    private int draftZoomPreview;
    private long draftZoomInputTime;
    private DraftReadingPosition? draftZoomAnchor;
    private Timer draftZoomTimer;
    private Font draftBaseUiFont;
    private Font draftScaledUiFont;
    private DraftWindowInput draftWindowInput;

    internal float DraftUiScale => draftZoomPercent / 100f;

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendDraftWindowMessage(IntPtr window, int message, IntPtr parameter, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr window, IntPtr rectangle, IntPtr region, uint flags);

    private void RedrawDraftSurface(IntPtr surface)
    {
        const uint invalidate = 0x0001, erase = 0x0004, allChildren = 0x0080, updateNow = 0x0100;
        if (RedrawWindow(surface, IntPtr.Zero, IntPtr.Zero, invalidate | erase | allChildren | updateNow))
            draftChrome.CancelPendingBodyRepaint();
        else Refresh();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetDraftWindowStyle(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetDraftWindowStyle(IntPtr window, int index, int value);

    private void InitializeDraftZoom()
    {
        draftBaseUiFont = Font;
        draftZoomTimer = new Timer { Interval = 12 };
        draftZoomTimer.Tick += (_, _) => AdvanceDraftZoom();
        Deactivate += (_, _) => ApplyPendingDraftZoom();
        Shown += (_, _) =>
        {
            draftWindowInput = new DraftWindowInput(this);
            Application.AddMessageFilter(draftWindowInput);
        };
        Disposed += (_, _) =>
        {
            if (draftWindowInput != null) Application.RemoveMessageFilter(draftWindowInput);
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

    // Reflow changes the pixel offset of every following line. Anchor zoom and
    // window moves to the first visible source character, or to the document end.
    private readonly record struct DraftReadingPosition(int Index, int Y, bool AtEnd)
    {
        internal static DraftReadingPosition? Capture(TrialDocumentEditor document)
        {
            if (!document.IsHandleCreated || document.ClientSize.Height <= 0) return null;
            int first = document.GetCharIndexFromPosition(Point.Empty);
            int scroll = document.GetViewport().Y;
            return new(first, document.GetPositionFromSourceIndex(first).Y,
                scroll > 0 && scroll >= document.WritingScrollMaximum - 1);
        }

        internal void Restore(TrialDocumentEditor document)
        {
            Point viewport = document.GetViewport();
            int after = document.GetPositionFromSourceIndex(Index).Y;
            int y = AtEnd ? document.WritingScrollMaximum : Math.Max(0, viewport.Y + after - Y);
            if (y != viewport.Y) document.RestoreViewport(new Point(viewport.X, y));
        }
    }

    private void AnchorDraftZoom()
    {
        var document = DraftEditor;
        document.StopWritingMotion();
        HideDraftInlineForMotion();
        draftZoomAnchor = DraftReadingPosition.Capture(document);
    }

    private void SetDraftUiZoom(int percent, bool persist = true, bool preview = false)
    {
        percent = Math.Clamp(percent, DraftZoomMinimum, DraftZoomMaximum);
        if (draftPendingZoom == null && percent == draftZoomPercent) return;
        if (draftPendingZoom == null) AnchorDraftZoom();
        if (!preview)
        {
            draftZoomTimer.Stop();
            draftPendingZoom = null;
        }
        var document = DraftEditor;
        // Keep the caption, commands, tabs and editor in one paint transaction
        // while their individual child HWNDs move. Leave native frame styles alone.
        var rows = draftTitleBar.Parent;
        bool compose = !preview && percent != draftZoomPercent && rows.IsHandleCreated && rows.Visible;
        const int extendedStyle = -20, composited = 0x02000000;
        IntPtr surface = compose ? rows.Handle : IntPtr.Zero;
        int style = compose ? GetDraftWindowStyle(surface, extendedStyle) : 0;
        if (compose) SetDraftWindowStyle(surface, extendedStyle, style | composited);
        try { ApplyDraftZoomLayout(document, percent, preview); }
        finally
        {
            if (compose && rows.IsHandleCreated && rows.Handle == surface)
            {
                try { RedrawDraftSurface(surface); }
                finally { SetDraftWindowStyle(surface, extendedStyle, style); }
            }
        }
        if (!preview && persist) QueueDraftLayoutSave();
    }

    private void ApplyDraftZoomLayout(TrialDocumentEditor document, int percent, bool preview)
    {
        document.SetZoomPreview(preview);
        const int SetRedraw = 0x000B;
        IntPtr redrawHandle = document.IsHandleCreated && document.Visible ? document.Handle : IntPtr.Zero;
        if (redrawHandle != IntPtr.Zero)
            SendDraftWindowMessage(redrawHandle, SetRedraw, IntPtr.Zero, IntPtr.Zero);
        try
        {
            // Only the visible RichEdit needs to reflow on intermediate frames. Resize
            // the strips and create their UI font once when the wheel settles.
            document.BeginZoomLayout();
            try
            {
                document.SetDraftUiZoom(percent / 100f);
                if (!preview && percent != draftZoomPercent) ResizeDraftWindowContent(percent);
            }
            finally { document.EndZoomLayout(); }

            draftZoomAnchor?.Restore(document);
        }
        finally
        {
            if (redrawHandle != IntPtr.Zero && document.IsHandleCreated && document.Handle == redrawHandle)
                SendDraftWindowMessage(redrawHandle, SetRedraw, new IntPtr(1), IntPtr.Zero);
        }
        draftZoomPreview = percent;
        document.Invalidate();
        if (!preview && redrawHandle != IntPtr.Zero && draftZoomAnchor.HasValue)
        {
            // RichEdit may move an unselected caret into view inside its first
            // WM_PAINT after a resize. Finish that paint before settling the anchor.
            document.Update();
            draftZoomAnchor?.Restore(document);
        }
        QueueDraftChrome();
        if (preview) return;
        draftZoomAnchor = null;
        QueueDraftInlineBar();
        popup.RefreshScale();
    }

    private void ResizeDraftWindowContent(int percent)
    {
        float previousScale = DraftUiScale;
        draftZoomPercent = percent;
        var oldFont = draftScaledUiFont;
        draftScaledUiFont = percent == DraftZoomDefault ? null : new Font(draftBaseUiFont.FontFamily,
            draftBaseUiFont.SizeInPoints * DraftUiScale, draftBaseUiFont.Style, GraphicsUnit.Point);
        // SuspendLayout does not propagate into child tables. Batch the title and
        // footer row changes, then arrange their children at the final size.
        var rows = draftTitleBar.Parent;
        SuspendLayout();
        rows.SuspendLayout();
        draftFooterBar.SuspendLayout();
        draftChrome.SuspendLayout();
        draftChrome.EditorHost.SuspendLayout();
        draftTabsFlow.SuspendLayout();
        draftInlineBar.SuspendLayout();
        try
        {
            Font = draftScaledUiFont ?? draftBaseUiFont;
            draftChrome.UiScale = DraftUiScale;
            foreach (DraftTab tab in draftTabs)
                if (tab != activeDraftTab)
                    tab.Viewport = new Point(tab.Viewport.X, (int)Math.Round(tab.Viewport.Y * DraftUiScale / previousScale));
            SizeDraftChrome();
            SizeDraftTabs();
            SizeDraftNavigation();
            RefreshDraftPopupSizing();
        }
        finally
        {
            rows.ResumeLayout(true);
            draftChrome.ResumeLayout(true);
            draftChrome.EditorHost.ResumeLayout(true);
            draftTabsFlow.ResumeLayout(true);
            draftFooterBar.ResumeLayout(true);
            draftInlineBar.ResumeLayout(true);
            ResumeLayout(true);
            oldFont?.Dispose();
        }
    }

    private void QueueDraftZoomSteps(int steps)
    {
        int current = draftPendingZoom ?? draftZoomPercent;
        int next = Math.Clamp(current + steps * DraftZoomStep, DraftZoomMinimum, DraftZoomMaximum);
        if (next == current) return;
        long now = Stopwatch.GetTimestamp();
        if (draftPendingZoom == null)
        {
            AnchorDraftZoom();
            draftZoomPreview = draftZoomPercent;
        }
        draftZoomInputTime = now;
        draftPendingZoom = next;
        if (!draftZoomTimer.Enabled) draftZoomTimer.Start();
    }

    private void AdvanceDraftZoom()
    {
        if (draftPendingZoom is not int target) { draftZoomTimer.Stop(); return; }
        long now = Stopwatch.GetTimestamp();
        double idle = Stopwatch.GetElapsedTime(draftZoomInputTime, now).TotalMilliseconds;
        if (idle >= DraftZoomSettleMs || !SystemInformation.IsMenuAnimationEnabled)
        {
            ApplyPendingDraftZoom();
            return;
        }
        // Present the latest requested text layout. Stretching a screenshot
        // clips the right edge on enlargement and leaves empty paper on reduction.
        if (target != draftZoomPreview) SetDraftUiZoom(target, preview: true);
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
            return draftWindowInput.PreFilterMessage(ref message);
        }
    }

    private sealed class DraftWindowInput(TypingWindow window) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message message)
        {
            if (window.FilterDraftRestore(message)) return true;
            if (message.Msg == 0x100 && message.WParam == (IntPtr)Keys.Escape &&
                window.draftChrome?.CancelParagraphDrag() == true) return true;
            if (window.FilterDraftReviewKey(message)) return true;
            const int Wheel = 0x020A;
            const int ControlDown = 0x0008;
            if (message.Msg != Wheel && (window.draftPendingZoom == null ||
                message.Msg is not (0x0100 or 0x0201 or 0x0204 or 0x00A1))) return false;
            if (Control.FromChildHandle(message.HWnd)?.FindForm() != window) return false;
            if (message.Msg != Wheel) { window.ApplyPendingDraftZoom(); return false; }
            if (window.popup?.FilterWheel(message) == true) return true;

            int delta = unchecked((short)(message.WParam.ToInt64() >> 16));
            if ((message.WParam.ToInt64() & ControlDown) == 0)
            {
                window.ApplyPendingDraftZoom();
                return window.draftChrome.ScrollRightWheelAt(CaptionMessagePoint(message.LParam), delta);
            }
            window.draftZoomWheelDelta += delta;
            int steps = window.draftZoomWheelDelta / SystemInformation.MouseWheelScrollDelta;
            window.draftZoomWheelDelta %= SystemInformation.MouseWheelScrollDelta;
            window.QueueDraftZoomSteps(steps);
            return true;
        }
    }
}
