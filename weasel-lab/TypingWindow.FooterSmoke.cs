using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    // A layout event alone cannot tell whether the child window has painted
    // at its new location. The custom switch doesn't raise Control.Paint.
    private sealed class FooterPaintProbe : NativeWindow, IDisposable
    {
        private readonly Control control;
        internal Rectangle Painted;
        internal FooterPaintProbe(Control control)
        {
            this.control = control;
            AssignHandle(control.Handle);
        }
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x000F && m.WParam == IntPtr.Zero) Painted = control.Bounds;
        }
        public void Dispose() => ReleaseHandle();
    }

    private async Task VerifyDraftFooterScroll(Action<bool, string> require, Func<Func<bool>, Task> wait)
    {
        var original = activeDraftTab;
        bool enabled = Enabled;
        string text = string.Join("\n\n", Enumerable.Repeat(new string('字', 97), 180));
        var page = OpenDraftTab(null, new DraftTextFile(text, DraftUtf8, "\n", null));
        var document = page.Document;
        try
        {
            Enabled = true;
            document.Focus();
            document.SetSourceSelection(5, 0);
            await wait(() => !draftChromePending);
            int maximum = document.WritingScrollMaximum;
            int boundary = maximum - document.WritingTailHeight;
            int above = boundary - 3 * document.WritingLineHeight;
            require(above > 0 && draftCharacterCount.Visible && draftScrollToEnd.Visible, "长文底栏缺少字数或到文末按钮");
            using var count = new FooterPaintProbe(draftCharacterCount);
            using var review = new FooterPaintProbe(draftCloudSwitch);
            bool split = false;
            int changes = 0;
            void CheckLayout(object sender, LayoutEventArgs e) =>
                split |= draftScrollToEnd.Visible != (draftFooterBar.ColumnStyles[6].Width > 0);
            void CheckFrame(int y)
            {
                bool show = y < boundary;
                split |= draftScrollToEnd.Visible != show ||
                    draftCharacterCount.Visible && count.Painted != draftCharacterCount.Bounds ||
                    review.Painted != draftCloudSwitch.Bounds;
            }
            void OnChange(object sender, EventArgs e)
            {
                changes++;
                count.Painted = review.Painted = Rectangle.Empty;
            }
            draftFooterBar.Layout += CheckLayout;
            draftScrollToEnd.VisibleChanged += OnChange;
            document.WritingFramePresented += CheckFrame;
            try
            {
                draftFooterBar.Refresh();
                for (int i = 0; i < 4; i++)
                {
                    document.ScrollWritingViewport(above);
                    CheckFrame(above);
                    require(!split && draftScrollToEnd.Visible, "滚离文末时底栏分步移动或没有及时重画");
                    changes = 0;
                    bool wheel = i % 2 != 0 && SystemInformation.MouseWheelScrollLines != 0;
                    if (wheel)
                    {
                        int packet = -SystemInformation.MouseWheelScrollDelta * 8 << 16;
                        for (int n = 0; n < 8; n++)
                            SendDraftSmokeMessage(document.Handle, 0x020A, (IntPtr)packet, IntPtr.Zero);
                    }
                    else draftScrollToEnd.PerformClick();
                    await wait(() => !document.WritingWheelActive && !draftChromePending);
                    CheckFrame(document.GetViewport().Y);
                    require(!split && changes == 1 && !draftScrollToEnd.Visible && document.GetViewport().Y == maximum,
                        (wheel ? "快速连续滚轮" : "点击到文末") + "时字数、改句开关与到文末按钮没有同步刷新");
                    require(page.Session.Text == text && document.SourceSelectionStart == 5 &&
                        document.SourceSelectionLength == 0, "到底时改动了正文或光标");
                }
            }
            finally
            {
                draftFooterBar.Layout -= CheckLayout;
                draftScrollToEnd.VisibleChanged -= OnChange;
                document.WritingFramePresented -= CheckFrame;
            }
        }
        finally
        {
            ActivateDraftTab(original);
            page.SavedText = page.Session.Text;
            CloseDraftTab(page);
            Enabled = enabled;
        }
    }
}
