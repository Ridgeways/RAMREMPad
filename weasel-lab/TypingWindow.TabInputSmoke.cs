using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr handle, IntPtr dc, uint flags);

    private async Task VerifyTabInputAndReturn(Action<bool, string> require)
    {
        var source = createDraftWindow(this, null);
        try
        {
            source.DraftAutoSaveEnabled = false;
            source.Enabled = true;
            source.Opacity = 1;
            source.AllowTransparency = false;
            source.WindowState = FormWindowState.Normal;
            var area = Screen.FromControl(source).WorkingArea;
            source.SetBounds(area.Left + 10, area.Top + 10, Math.Min(900, area.Width - 20), Math.Min(640, area.Height - 20));
            source.Activate();
            source.DraftEditor.Focus();
            source.Refresh();
            await Task.Yield();
            var first = source.activeDraftTab;
            first.Document.DocumentText = "甲乙丙";
            first.Document.SetSourceSelection(1, 1);
            foreach (char key in "vewhlo;qc2") require(source.DispatchEditorCharacter(key), "首标签选字失败");
            string spelling = source.CandidatePreedit();
            var choices = source.CandidateEntries();
            require(source.selectedPreeditPrefix == "这" && source.TryDraftShortcut(Keys.Control | Keys.T),
                "组字中新建标签页失败");
            var second = source.activeDraftTab;
            require(first.Document.DocumentText == "甲乙丙" && first.Pending != null && !source.HasComposition,
                "打开新页把拼音写进原页或带到了新页");
            second.Document.DocumentText = "第二页";
            second.SavedText = second.Session.Text;
            second.Document.SetSourceSelection(2, 0);
            foreach (char key in "ni'Open API'hc") require(source.DispatchEditorCharacter(key), "第二页混输失败");
            string mixed = source.CandidatePreedit();
            for (int i = 0; i < 2; i++)
            {
                require(source.TryDraftShortcut(Keys.Control | Keys.Shift | Keys.Tab) &&
                    source.activeDraftTab == first && source.CandidatePreedit() == spelling &&
                    source.CandidateEntries().SequenceEqual(choices) && first.Document.SelectedText == "乙" &&
                    source.selectedPreeditPrefix == "这", "反向切页丢失选区、已选字或待选拼音");
                require(source.TryDraftShortcut(Keys.Control | Keys.Tab) && source.activeDraftTab == second &&
                    source.CandidatePreedit() == mixed && source.CurrentCandidate() != null &&
                    second.Document.SelectionStart == 2 && second.Document.DocumentText == "第二页",
                    "正向切页丢失混输、插入位置或正文");
            }
            require(!source.ConfirmCloseDraftTabs() && first.Session.Text == "甲乙丙" && second.Session.Text == "第二页",
                "关窗时把待选拼音写进了文档");
            source.ActivateDraftTab(first);
            source.CloseDraftTab(second);
            require(source.draftTabs.Count == 2 && source.activeDraftTab == second && source.CandidatePreedit() == mixed,
                "关闭正文未变的后台标签时丢失待选输入");
            IntPtr handle = first.Document.Handle;
            var drop = source.draftTabsStrip.PointToScreen(new Point(52, source.draftTabsStrip.Height * 4));
            Drag(first, drop);
            var detached = first.Owner;
            require(detached != source && source.activeDraftTab == second && source.CandidatePreedit() == mixed &&
                detached.CandidatePreedit() == spelling && first.Document.Handle == handle,
                "拖出后台标签时带走了当前页输入或丢失了原页输入");
            detached.WindowState = FormWindowState.Normal;
            detached.Enabled = true;
            detached.Opacity = 1;
            detached.Activate();
            await Task.Yield();
            await CheckReceivers(first, detached);
            detached.Location = source.Location + new Size(0, source.draftTabsStrip.Height * 4);
            Point back = source.draftTabsStrip.PointToScreen(new Point(20, source.draftTabsStrip.Height / 2));
            source.Refresh();
            for (int i = 0; i < 40 && WindowFromPoint(back) == IntPtr.Zero; i++) await Task.Delay(15);
            require(Control.FromChildHandle(WindowFromPoint(back))?.FindForm() == source,
                "测试窗口没有露出可接收标签的位置");
            Drag(first, back, source);
            await Task.Yield();
            require(first.Owner == source && source.draftTabs.Count == 2 && Mark(source) == null,
                "拖回时标签没有进入接收窗口或松手后仍高亮");
            require(detached.IsDisposed, "拖回最后一页后留下空窗口");
            require(source.draftTabs[0] == first && source.activeDraftTab == first, "拖回后标签位置或激活状态不对");
            require(first.Document.Handle == handle && first.Document.SelectedText == "乙", "拖回时未保留编辑器或选区");
            require(source.CandidatePreedit() == spelling && source.CandidateEntries().SequenceEqual(choices),
                "拖回时丢失组字或改变候选顺序");
            require(source.DispatchEditorCharacter(' ') && first.Session.Text == "甲这网络丙",
                "拖回的文档未在原选区确认");
            source.ActivateDraftTab(second);
            require(source.CandidatePreedit() == mixed && source.DispatchEditorCharacter(' ') &&
                second.Session.Text == "第二你Open API好页", "拖回操作破坏了接收窗口的输入");
            second.Document.Undo();
            require(second.Session.Text == "第二页" && first.Session.Text == "甲这网络丙", "拖回后两页撤销记录互相影响");
            source.CloseDraftTab(second);
            require(!source.IsDisposed && source.draftTabs.Count == 1, "关闭一页影响了其他标签");
            first.SavedText = first.Session.Text;
            void CancelClose(object sender, FormClosingEventArgs e) => e.Cancel = true;
            source.FormClosing += CancelClose;
            source.CloseDraftTab(first);
            source.FormClosing -= CancelClose;
            require(!source.IsDisposed && !source.closingFinalTab && source.draftTabs.Count == 1 &&
                source.activeDraftTab == first && first.Document.Handle == handle && first.Session.Text == "甲这网络丙",
                "取消关闭最后一页后丢失原文或多建了空白页");
            require(source.TryDraftShortcut(Keys.Control | Keys.W) && source.IsDisposed && !IsDisposed,
                "关闭最后一页没有只关当前窗口");
        }
        finally
        {
            foreach (var window in OtherDraftWindows.ToArray()) window.Close();
        }

        static IntPtr Pack(Point point) => (IntPtr)((point.Y << 16) | (point.X & 0xffff));
        static DraftTabDropMark Mark(TypingWindow window) =>
            window.draftTabsStrip.Controls.OfType<DraftTabDropMark>().SingleOrDefault();

        async Task CheckReceivers(DraftTab page, TypingWindow detached)
        {
            var other = createDraftWindow(this, null);
            var theme = CurrentDraftTheme;
            int scale = source.draftZoomPercent;
            try
            {
                other.WindowState = FormWindowState.Normal;
                other.Enabled = true;
                other.Opacity = 1;
                other.AllowTransparency = false;
                foreach (string name in new[] { "提纲.md", "观测记录.md", "图表.md", "进度.md", "附录.md" })
                {
                    if (other.activeDraftTab.Path != null) other.NewDraftFile();
                    other.activeDraftTab.Path = Path.Combine(other.draftRecoveryDirectory, name);
                    other.RefreshDraftFileTitle();
                }
                other.ActivateDraftTab(other.draftTabs[0]);
                other.SizeDraftTabs();
                foreach (var (preset, zoom) in new[] { ("default", 80), ("default", 100), ("warm", 100),
                    ("dark", 100), ("dark", 160) })
                {
                    var settings = new DraftThemeSettings(preset);
                    source.ApplyDraftTheme(settings);
                    other.ApplyDraftTheme(settings);
                    source.SetDraftUiZoom(zoom, persist: false);
                    other.SetDraftUiZoom(zoom, persist: false);
                    other.draftTabsFlow.AutoScrollPosition = Point.Empty;
                    int gap = Math.Max(source.draftTabsStrip.Height, other.draftTabsStrip.Height) * 3;
                    var area = Screen.FromControl(source).WorkingArea;
                    int width = zoom == 100 ? Math.Min(area.Width - 20, 1250) : source.Width;
                    other.SetBounds(area.Right - width - 10, source.Top + gap, width, source.Height);
                    detached.Location = source.Location + new Size(0, gap * 2);
                    Point OnStrip(TypingWindow window, int x) =>
                        window.draftTabsStrip.PointToScreen(new Point(x, window.draftTabsStrip.Height / 2));
                    var covered = OnStrip(source, source.draftTabsStrip.Width / 2);
                    using var cover = new Form
                    {
                        FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, TopMost = true,
                        StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(covered.X - 25, covered.Y - 25, 50, 50)
                    };
                    cover.Show();
                    other.Activate();
                    detached.Activate();
                    await Task.Yield();
                    var left = OnStrip(source, source.DraftPopupPixels(14));
                    var middle = OnStrip(other, other.draftTabs[1].View.Left);
                    int scroll = other.draftTabsFlow.AutoScrollPosition.X;
                    source.Refresh();
                    other.Refresh();
                    bool Ready() => Control.FromChildHandle(WindowFromPoint(middle))?.FindForm() == other &&
                        Control.FromChildHandle(WindowFromPoint(covered))?.FindForm() == cover;
                    for (int i = 0; i < 40 && !Ready(); i++) await Task.Delay(15);
                    require(Ready(), "换窗测试的接收栏和遮挡窗口未就绪");
                    var drag = Start(page, left);
                    void Move(Point screen) =>
                        SendDraftSmokeMessage(drag.Handle, 0x0200, 1, Pack(drag.PointToClient(screen)));
                    void Check(TypingWindow target)
                    {
                        var top = Control.FromChildHandle(WindowFromPoint(drag.DropLocation))?.FindForm();
                        string Name(Form f) => f == null ? "空" : f == source ? "原窗" : f == other ? "另一窗"
                            : f == detached ? "拖出窗" : f.GetType().Name;
                        require(drag.Capture && Mark(detached) == null && (Mark(source) != null) == (target == source) &&
                            (Mark(other) != null) == (target == other),
                            $"接收栏高亮与实际目标不符 · {preset} · 应为 {Name(target)} · 命中 {Name(top)} · " +
                            $"原窗 {Mark(source) != null} · 另一窗 {Mark(other) != null} · {drag.DropLocation}");
                        if (target == null) return;
                        var mark = Mark(target);
                        require(mark.Visible && mark.Width == target.draftTabsStrip.Width &&
                            mark.Height == target.draftTabs[0].View.Height &&
                            mark.Slot >= 0 && mark.Slot <= target.draftTabs.Count &&
                            mark.Landing.Top == target.DraftPopupPixels(4) && mark.Landing.Right <= mark.Width &&
                            mark.Held.Size == mark.Landing.Size && mark.Held.Top == mark.Landing.Top &&
                            mark.Held.Left >= 0 && mark.Held.Right <= mark.Width - target.addDraftTab.Width &&
                            !detached.OwnedForms.Any(f => f.Visible && f.Region != null && f.ClientSize == page.View.Size),
                            "接收栏预览位置、缩放或悬浮标签状态不对");
                    }
                    Check(source);
                    CheckStripPixels(source, $"tab-drop-{preset}-{zoom}");
                    Move(covered);
                    Check(null);
                    require(detached.OwnedForms.Any(f => f.Visible && f.Region != null && f.ClientSize == page.View.Size),
                        "移出接收栏后没有恢复悬浮标签");
                    Move(OnStrip(source, source.draftTabsStrip.Width - 6));
                    Check(source);
                    require(Mark(source).Slot == source.draftTabs.Count, "移到末尾未显示追加位置");
                    CheckStripPixels(source, $"tab-drop-{preset}-end");
                    Move(middle);
                    Check(other);
                    require(Mark(other).Slot == 1 && other.draftTabs.Count == 5,
                        "两页之间的预览错位或提前插入了标签");
                    CheckMotion();
                    CheckStripPixels(other, $"tab-drop-{preset}-{zoom}-between");
                    Move(OnStrip(other, other.draftTabsStrip.Width - 4));
                    Check(other);
                    require((other.draftTabs[^1].View.Right > other.draftTabsViewport.Width ||
                        Mark(other).Slot == other.draftTabs.Count) &&
                        Mark(other).Landing.Right <= other.draftTabsStrip.Width - other.addDraftTab.Width &&
                        other.draftTabsFlow.AutoScrollPosition.X == scroll, "在末尾预览时超出可见区域或改变了滚动位置");
                    CheckStripPixels(other, $"tab-drop-{preset}-{zoom}-last");
                    Move(other.draftTabsStrip.PointToScreen(new Point(20, other.draftTabsStrip.Height + 2)));
                    Check(null);
                    Move(left);
                    Check(source);
                    Message escape = default;
                    require(detached.ProcessCmdKey(ref escape, Keys.Escape) && detached.draftTabDrag == null &&
                        Mark(source) == null && page.Owner == detached, "取消拖回后高亮残留或移动了标签");
                    CheckStripPixels(source, null);
                    int grab = page.SelectButton.Padding.Left +
                        (page.View.Width - page.SelectButton.Padding.Horizontal) / 4;
                    drag = Start(page, middle, grab);
                    Check(other);
                    var held = Mark(other).Held;
                    require(Math.Abs(middle.X - other.draftTabsStrip.PointToScreen(held.Location).X - held.Width / 4) <= 2,
                        "从标签左侧抓起后跨窗改变了抓取点");
                    Move(OnStrip(other, other.draftTabs[1].View.Right));
                    Check(other);
                    drag.Capture = false;
                    require(Mark(other) == null && detached.draftTabDrag == null && page.Owner == detached,
                        "失去捕获后高亮残留或移动了标签");

                    void CheckMotion()
                    {
                        var mark = Mark(other);
                        var original = other.draftTabs.Select(t => t.View.Bounds).ToArray();
                        var first = mark.Held;
                        int distance = Math.Min(other.draftTabs[1].View.Width + other.DraftPopupPixels(24),
                            other.draftTabsStrip.Width - other.addDraftTab.Width - first.Right - other.DraftPopupPixels(6));
                        int steps = distance / 4;
                        require(steps > 4, "测试栏没有留出连续拖动的空间");
                        var slots = new int[steps + 1];
                        for (int frame = 0; frame <= steps * 2; frame++)
                        {
                            int step = Math.Min(frame, 2 * steps - frame);
                            int dx = step * 4;
                            Move(middle + new Size(dx, 0));
                            mark.Update();
                            require(Mark(other) == mark && mark.Held.X == first.X + dx &&
                                mark.Held.Y == first.Y && drag.Capture, "标签没有逐步跟手，或跨过相邻标签时跳动");
                            if (frame <= steps)
                            {
                                slots[step] = mark.Slot;
                                require(step == 0 || slots[step] >= slots[step - 1], "向右拖动时预览顺序反转");
                            }
                            else require(mark.Slot == slots[step], "反向拖动经过同一点时落位改变");
                            if (step == steps / 2 || step == steps) CheckStripPixels(other, null);
                        }
                        require((zoom != 100 || slots[^1] > slots[0]) && mark.Held == first &&
                            original.SequenceEqual(other.draftTabs.Select(t => t.View.Bounds)) &&
                            other.draftTabsFlow.AutoScrollPosition.X == scroll, "预览没有换位或改变了实际布局");
                    }
                }
            }
            finally
            {
                detached.EndDraftTabDrag();
                other.Close();
                source.ApplyDraftTheme(theme);
                source.SetDraftUiZoom(scale, persist: false);
                detached.Activate();
            }
        }

        void CheckStripPixels(TypingWindow window, string name)
        {
            // DrawToBitmap paints overlapping child windows in reverse order.
            var strip = window.draftTabsStrip;
            strip.Update();
            using var shot = new Bitmap(strip.Width, strip.Height);
            using (var g = Graphics.FromImage(shot))
            {
                var dc = g.GetHdc();
                try { require(PrintWindow(strip.Handle, dc, 3), "无法读取接收栏绘制结果"); }
                finally { g.ReleaseHdc(dc); }
            }
            var mark = Mark(window);
            var theme = DraftPalette.Current;
            var color = mark?.BackColor ?? theme.TabStrip;
            int bottom = window.draftTabs[0].View.Height - 1;
            for (int x = 0; x < strip.Width; x++)
                require(shot.GetPixel(x, 0).ToArgb() == color.ToArgb() &&
                    shot.GetPixel(x, bottom).ToArgb() == color.ToArgb(), "接收栏残留外框或贯穿竖线");
            if (mark != null)
            {
                Rectangle r = mark.Held;
                require((SystemInformation.HighContrast || color != theme.Accent && color != theme.TabStrip) &&
                    shot.GetPixel(r.Left, r.Top).ToArgb() == color.ToArgb() &&
                    shot.GetPixel(r.Left + window.DraftPopupPixels(4), r.Top + r.Height / 2).ToArgb() != color.ToArgb(),
                    "插入位置未显示主题圆角标签");
            }
            if (name != null)
                shot.Save(Path.Combine(Directory.GetParent(draftRecoveryDirectory).Parent.FullName, name + ".png"));
        }

        DraftTabDrag Start(DraftTab page, Point end, int? grab = null)
        {
            var button = page.SelectButton;
            SendDraftSmokeMessage(button.Handle, 0x0201, (IntPtr)1, Pack(new Point(grab ?? button.Width / 2, button.Height / 2)));
            SendDraftSmokeMessage(button.Handle, 0x0200, (IntPtr)1, Pack(button.PointToClient(end)));
            var drag = page.Owner.draftTabDrag;
            require(drag != null && drag.Capture && drag.Target < 0, "跨窗拖动未捕获指针");
            if (page.Owner.DraftTabReceiver(end) != null) return drag;
            var preview = page.Owner.OwnedForms.Single(f => f.Visible && f.Region != null && f.ClientSize == page.View.Size);
            using var shot = new Bitmap(preview.Width, preview.Height);
            preview.DrawToBitmap(shot, preview.ClientRectangle);
            int y = shot.Height / 2;
            Color accent = DraftPalette.Current.Accent;
            Color paper = page.Active ? DraftPalette.Current.Selected : DraftPalette.Current.PopupPaper;
            static int Distance(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
            bool HasStroke(int x) => preview.Region.IsVisible(x, y) &&
                Distance(shot.GetPixel(x, y), accent) * 4 < Distance(paper, accent) * 3;
            var offsets = Enumerable.Range(0, page.Owner.DraftPopupPixels(3));
            require(offsets.Any(i => HasStroke(button.Padding.Left + i)) &&
                offsets.Any(i => HasStroke(shot.Width - button.Padding.Right - 1 - i)),
                "拖动预览左右边框被裁掉");
            return drag;
        }

        void Drag(DraftTab page, Point end, TypingWindow receiver = null)
        {
            var drag = Start(page, end);
            if (receiver != null) require(Mark(receiver)?.Visible == true, "松手前接收窗口未高亮");
            SendDraftSmokeMessage(drag.Handle, 0x0202, IntPtr.Zero, Pack(drag.PointToClient(end)));
        }
    }
}
