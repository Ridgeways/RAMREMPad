using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class EditorEngine
{
    private static void CheckPopup(EngineReply state, string name, Action<string> report)
    {
        report(name + " · " + string.Join(" ", state.Values.Skip(4)));
        if (state.Values[4] != "visible" || state.Values[8] != "pinned=True")
            throw new InvalidOperationException("独立进程候选窗不可见或失去置顶 · " + name);
    }

    private static void MeasureKeys(RimeLab session, string mode, Action<string> report)
    {
        var samples = new List<double>();
        for (int i = 0; i < 43; i++)
        {
            foreach (char key in "uijp")
            {
                long start = Stopwatch.GetTimestamp();
                if (!session.Press(key) || session.Input().Length == 0 || session.Candidates().Length == 0)
                    throw new InvalidOperationException(mode + "没有候选。");
                if (i >= 3) samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            session.Clear();
        }
        samples.Sort();
        report($"{mode} · 按键与候选读取 {samples.Count} 次 · 中位 {samples[samples.Count / 2]:F2} ms · P95 {samples[samples.Count * 95 / 100]:F2} ms");
    }

    internal void VerifyTransition(Action<string> report)
    {
        if (testDesktop == null || Shared || local == null) throw new InvalidOperationException("需要本地隔离引擎。");
        using (var native = local.CreateSession()) MeasureKeys(native, "原引擎直连", report);
        using var editor = Root.CreateSession();
        MeasureKeys(editor, "编辑器未启用系统输入", report);
        editor.Press('u');
        try { StartInput(); } catch (InvalidOperationException) when (!Shared) { }
        if (Shared || editor.Input() != "u") throw new InvalidOperationException("接管时丢失正在输入的拼音。");
        editor.Clear();
        StartInput();
        try
        {
            if (!Shared || local != null || !Running || Call(new(EngineOp.Smoke, Keys: "uijp ")).Text != "世界")
                throw new InvalidOperationException("开启开关后未正确交接词库。");
            MeasureKeys(editor, "编辑器已启用系统输入", report);
        }
        finally { StopInput(); }
        if (!editor.Press('u') || editor.Input() != "u") throw new InvalidOperationException("关闭开关后编辑器无法继续输入。");
        editor.Clear();
        report("系统输入开关 · 本地引擎交接、在途拼音保护、原编辑窗口持续输入通过");
    }

    internal async Task VerifyResident(Action<string> report)
    {
        if (testDesktop == null || !Shared) throw new InvalidOperationException("独立输入测试需要隔离进程。");
        EngineReply Input(string keys) => Call(new(EngineOp.Smoke, Keys: keys));
        StartInput();
        try
        {
            var first = Input("nq ");
            if (first.Index == Environment.ProcessId || first.Text != "扭")
                throw new InvalidOperationException("独立进程没有使用已学的用户词频。" + first.Text);
            using var editor = Root.CreateSession();
            editor.Press('w');
            editor.Press('h');
            using (var target = new Form
            {
                Text = "RAMREM 输入目标", StartPosition = FormStartPosition.Manual,
                Bounds = new Rectangle(30, 30, 680, 660), ShowInTaskbar = false
            })
            {
                using var field = new TextBox { Dock = DockStyle.Fill, Multiline = true };
                target.Controls.Add(field);
                target.Show();
                target.Activate();
                field.Focus();
                await Task.Delay(100);
                CheckPopup(Input("ui"), "编辑器也在组词", report);
                target.BringToFront();
                await Task.Delay(45);
                var popup = Input("");
                CheckPopup(popup, "普通编辑窗口前移后", report);
                if (popup.Values[7] != "top=True")
                    throw new InvalidOperationException("普通编辑窗口可以遮住系统候选。");
                var lowered = Call(new(EngineOp.Smoke, Text: "lower"));
                if (lowered.Values[8] != "pinned=False") throw new InvalidOperationException("无法模拟候选失去置顶。");
                target.BringToFront();
                var healed = Input("j");
                CheckPopup(healed, "候选失去置顶后再输入", report);
                if (healed.Values[7] != "top=True") throw new InvalidOperationException("恢复置顶后候选仍被遮挡。");
                if (!field.Focused) throw new InvalidOperationException("候选窗口抢了输入焦点。");
                if (editor.Input() != "wh" || Input("p ").Text != "世界")
                    throw new InvalidOperationException("系统和编辑器的组词相互干扰。");
            }
            editor.Clear();
            var panels = Call(new(EngineOp.Smoke, Text: "settings"));
            if (!panels.Success || panels.Index != 10)
                throw new InvalidOperationException("右键面板取消后未能重复打开。" + panels.Error);
            report("独立进程连续右键、隐藏、鼠标点击取消并立即重开共 10 轮，复用同一窗口、键位改动取消后重置通过");
            report("同一面板再次打开并绘制耗时 (ms) · " + string.Join(" / ", panels.Values));
            CheckPopup(Input("ui"), "关闭独立设置后", report);
            var review = new object();
            var unresolved = editor.LearnReviewRun(review, RimeLab.XiaoheSchema, ["wh", "xk", "mi"],
                ["网", "星", "密"], ["网", "星", "米"], Stopwatch.GetTimestamp() + Stopwatch.Frequency,
                selectedWord: true, defer: true);
            if (unresolved.Length != 1 || editor.ReviewPreferredWord("whxkmi", RimeLab.XiaoheSchema) != "网星米")
                throw new InvalidOperationException("独立引擎断开前未收到待学词。");
            pipe.Dispose();
            pipe = null;
            await Task.Delay(180);
            AttachShared();
            editor.ResolveReviewWord(review, unresolved[0].Ticket, true);
            if (editor.ReviewPreferredWord("whxkmi", RimeLab.XiaoheSchema) != null ||
                editor.LookupReviewTerms([(0, "wang'xing'mi")]).Any(t => t.Text == "网星米"))
                throw new InvalidOperationException("编辑器断开后遗留或恢复了尚未确认的临时改词。");
            CheckPopup(Input(""), "编辑器断开并重连后", report);
            var after = Input("jp ");
            if (!Running || first.Index != after.Index || after.Text != "世界")
                throw new InvalidOperationException("断开编辑器后系统组词未保留。");
            report($"RAMREM 独立进程 {first.Index} · 编辑器 {Environment.ProcessId} · 学词、同时组词、断开重连不丢拼音通过");
        }
        finally { StopInput(); }
        if (Input("").Success) throw new InvalidOperationException("关闭系统输入后仍处理按键。");
    }
}

internal sealed partial class SystemInputHost
{
    internal EngineReply TestResident(EngineRequest request)
    {
        if (!isolated) throw new InvalidOperationException("只能在隔离桌面测试。");
        if (!Running) return new(false, Index: Environment.ProcessId);
        if (request.Text == "lower") composition.LowerTestCandidate();
        if (request.Text == "settings")
        {
            var screen = Screen.PrimaryScreen.WorkingArea;
            var anchor = new Point(screen.Right - 40, screen.Bottom + 6);
            Form first = null;
            int count = 0;
            var samples = new List<string>();
            Rectangle[] layout = null;
            static IEnumerable<Control> VisibleChildren(Control parent) =>
                parent.Controls.Cast<Control>().Where(c => c.Visible).SelectMany(c => VisibleChildren(c).Prepend(c));
            Form CurrentPanel() => Application.OpenForms.Cast<Form>().SingleOrDefault(f => f.Visible && f.Text == "RAMREM 设置");
            for (; count < 10; count++)
            {
                var watch = Stopwatch.StartNew();
                settings(anchor);
                if (count > 0) samples.Add(watch.Elapsed.TotalMilliseconds.ToString("F1"));
                var dialog = CurrentPanel();
                if (dialog == null) break;
                first ??= dialog;
                if (first != dialog) throw new InvalidOperationException("未修改的面板重复创建。");
                var currentLayout = VisibleChildren(dialog).Select(c => c.Bounds).ToArray();
                layout ??= currentLayout;
                if (currentLayout.Length == 0 || !layout.SequenceEqual(currentLayout))
                    throw new InvalidOperationException("取消后重开时控件消失或发生位移。");
                settings(anchor);
                if (!dialog.Visible) throw new InvalidOperationException("重复右键使面板闪退。");
                if (count == 0) dialog.Hide();
                else if (count % 2 == 1) TypingWindow.MouseCancelInputPanel(dialog);
                else TypingWindow.CancelInputPanel(dialog);
                if (dialog.Visible) throw new InvalidOperationException("点击取消未收起面板。");
            }
            settings(anchor);
            var draft = CurrentPanel() ?? throw new InvalidOperationException("最后一次取消后未显示。");
            var field = (TextBox)draft.Controls.Find("inlineShapeKey", true).Single();
            var old = field.Text;
            field.Text = old == "+" ? "-" : "+";
            TypingWindow.MouseCancelInputPanel(draft);
            settings(anchor);
            var restored = CurrentPanel() ?? throw new InvalidOperationException("改动后取消不能重新打开。");
            if (restored == draft || restored.Controls.Find("inlineShapeKey", true).Single().Text != old)
                throw new InvalidOperationException("面板保留了已取消的键位修改。");
            TypingWindow.CancelInputPanel(restored);
            return new(Index: count, Values: samples.ToArray());
        }
        string text = "";
        InputSurroundings nearby = null;
        foreach (char key in request.Keys ?? "")
        {
            var task = composition.HandleAsync(new(520, 1, SystemInputCommand.Key, key, 0,
                new Rectangle(140, 150, 1, 20), () => true, nearby));
            if (!task.IsCompletedSuccessfully) throw new InvalidOperationException("测试按键未同步完成。");
            var reply = task.Result;
            if (!reply.Handled)
                throw new InvalidOperationException("独立 RAMREM 进程未处理输入。");
            text += reply.Commit;
        }
        return new(Text: text, Index: Environment.ProcessId, Values: composition.SmokeModelState());
    }

    internal static InputSurroundings SmokeContext(string left, string right)
    {
        byte[] block = new byte[InputSurroundings.WireSize];
        block[0] = (byte)left.Length;
        block[2] = (byte)right.Length;
        System.Text.Encoding.Unicode.GetBytes(left, block.AsSpan(4));
        System.Text.Encoding.Unicode.GetBytes(right, block.AsSpan(4 + 2 * InputSurroundings.BeforeLimit));
        return InputSurroundings.Decode(block);
    }
}

public sealed partial class TypingWindow
{
    internal static void CancelInputPanel(Form dialog) =>
        ((Button)dialog.Controls.Find("settingsCancel", true).Single()).PerformClick();

    internal static void MouseCancelInputPanel(Form dialog)
    {
        var button = (Button)dialog.Controls.Find("settingsCancel", true).Single();
        var point = (nint)((button.Height / 2 << 16) | (button.Width / 2));
        SendDraftSmokeMessage(button.Handle, 0x0201, 1, point);
        SendDraftSmokeMessage(button.Handle, 0x0202, 0, point);
    }

    private static async Task ShowInputPreferences(RimeLab engine, string profile, Action<Form> opened, Point? anchor = null)
    {
        var click = anchor ?? Cursor.Position;
        using var input = new InputPreferences(engine, profile, click);
        opened(input.Form);
        await OpenTestPanel(input, click);
    }

    private static Task OpenTestPanel(InputPreferences input, Point anchor)
    {
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        input.Open(anchor, ok => closed.TrySetResult(ok));
        return closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    internal sealed partial class SystemComposition
    {
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(nint hwnd);
        [DllImport("user32.dll")]
        private static extern nint WindowFromPoint(Point point);
        [DllImport("user32.dll")]
        private static extern nint GetAncestor(nint hwnd, uint flag);
        // Exercise a lost native topmost flag without changing the managed
        // TopMost property or touching a real application window.
        internal void LowerTestCandidate() => SetWindowPos(surface.Handle, new IntPtr(-2), 0, 0, 0, 0, 0x213);

        private string PopupVisibility()
        {
            var box = surface.Bounds;
            if (!surface.Visible || !surface.IsHandleCreated || !IsWindowVisible(surface.Handle) ||
                !input.popup.IsShowing || box.IsEmpty || !Screen.GetWorkingArea(surface.Caret).Contains(box))
                return "hidden";
            return "visible";
        }

        internal (string Text, string Hint)[] SmokeVisibleChoices() => input.popup.IsShowing
            ? input.CandidateEntries().Select((entry, i) => (entry.Text, input.popup.ShapeHintAt(i))).ToArray()
            : Array.Empty<(string, string)>();

        internal string[] SmokeModelState() => new[]
        {
            input.draftCandidateDecoder == null ? "off" :
                input.checkedMode != null && input.draftCandidateEvaluated == true ? "evaluated" : "waiting",
            input.draftCandidateDecoder?.Endpoint.AbsoluteUri ?? "",
            input.draftLocalService == null && !input.HasDraftLocalModelService ? "borrowed" : "owned",
            input.lab.Input().Length == 0 ? "" : input.CurrentCandidate(),
            PopupVisibility(),
            $"frame={surface.Bounds} dpi={surface.DeviceDpi} exstyle={GetWindowStyle(surface.Handle,-20):X8}",
            $"visible={surface.Visible} popup={input.popup.IsShowing} shown={IsWindowVisible(surface.Handle)}",
            $"top={GetAncestor(WindowFromPoint(new Point(surface.Left + 12, surface.Top + 12)), 2) == surface.Handle}",
            $"pinned={(GetWindowStyle(surface.Handle,-20) & 8) != 0}",
            $"age={Environment.TickCount64 - lastContact} pending={input.lab.Input().Length}",
            input.systemContextPrediction != null ? "in-use" : rem is { Alive: true } ? "ready" : "plain"
        };

        // Called only on the isolated, verified --input-smoke desktop, using
        // the disposable smoke profile and its artificial shape codes.
        internal static async Task VerifyAsync(RimeLab root, string profile, TypingWindow editor, EditorEngine link,
            Action<string> report)
        {
            void Require(bool ok, string what)
            {
                if (!ok) throw new InvalidOperationException(what);
            }
            TypingWindow source = null;
            if (Environment.GetEnvironmentVariable("RAMREMPAD_TEST_LINK_COST") == "1")
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                long tick = System.Diagnostics.Stopwatch.GetTimestamp();
                _ = new ApplicationInputPrivacy();
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(tick);
                long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
                report($"RAMREM filters · first initialization {elapsed.TotalMilliseconds:F2} ms, allocated {bytes} B");
            }
            Require(SystemInputHost.SmokeContext(new string('甲', 64), new string('乙', 16)) is
                { Before.Length: 64, After.Length: 16 } &&
                SystemInputHost.SmokeContext("跨\n段", "") == null &&
                SystemInputHost.SmokeContext(new string('c', 60) + ".png", "") == null &&
                SystemInputHost.SmokeContext(@"C:\note\images\", "a1.png") == null &&
                SystemInputHost.SmokeContext(new string('甲', 65), "") == null &&
                InputSurroundings.Decode(new byte[InputSurroundings.WireSize - 1]) == null,
                "输入框上下文长度或段落边界校验错误");
            Require(!LocalRemChannel.Accepts(new Uri("http://127.0.0.1/v1/chat/completions?forward=true")) &&
                !LocalRemChannel.Accepts(new Uri("http://127.0.0.1/proxy")) &&
                !LocalRemChannel.Accepts(new Uri("http://localhost.example.invalid/v1/chat/completions")) &&
                LocalRemChannel.Open(new Uri("http://127.0.0.1/v1/chat/completions"), Environment.ProcessId) == null,
                "未验证的接口取得了上下文通道");
            await SystemInputHost.VerifyComponentAsync();
            // Delayed registration can be reproduced without changing the
            // installed IME or the user's selected keyboard during smoke tests.
            async Task CheckChange(bool enable, int expected, int writes, params int[] results)
            {
                int calls = 0, changes = 0;
                int code = await SystemInputHost.ApplyUserChangeAsync(enable, op =>
                {
                    if (op == (enable ? "--enable" : "--disable")) changes++;
                    else Require(op == "--user-status", "等待账户生效时只能检查状态");
                    return Task.FromResult(results[Math.Min(calls++, results.Length - 1)]);
                }, _ => Task.CompletedTask);
                Require(code == expected && changes == writes && calls == results.Length,
                    $"系统输入法启停校验失败 · 结果 {code} · 修改 {changes} · 调用 {calls}");
            }
            await CheckChange(true, 0, 4, 20, 21, 22, 0, 13, 23, 0);
            await CheckChange(false, 0, 1, 0, 0, 23, 13);
            await CheckChange(true, 23, 1, 0, 23, 23, 23, 23, 23, 23, 23);
            await CheckChange(true, -1, 1, -1);
            report("内嵌 32/64 位组件、只读安装状态、延迟注册、启停回读、超时和硬错误通过");
            using var host = new SystemComposition(root, profile, () => source);
            var input = host.input;
            var lab = input.lab;
            var caret = new Rectangle(240, 180, 2, 20);
            ulong context = 1;
            ValueTask<SystemInputReply> Send(int key, int mod = 0, SystemInputCommand action = SystemInputCommand.Key) =>
                host.HandleAsync(new(1, context, action, key, mod, caret, () => true));
            async Task Type(string text)
            {
                foreach (char key in text)
                {
                    var result = await Send(key);
                    Require(result.Handled && result.Composing && result.Commit == "",
                        $"输入 {text} 时键 {key} 提前上屏或漏键 · {lab.Input()} · {result}");
                }
            }
            async Task Confirm(int key, string expected)
            {
                var reply = await Send(key);
                Require(reply.Handled && !reply.Composing && reply.Commit == expected && !host.surface.Visible,
                    $"期待上屏 {expected} · 实际 {reply} · {lab.Input()}");
            }
            async Task Wait(Func<bool> ok, string what)
            {
                long end = Environment.TickCount64 + 2500;
                while (!ok() && Environment.TickCount64 < end) await Task.Delay(15);
                Require(ok(), what);
            }
            void Snapshot(string name)
            {
                using var bitmap = new Bitmap(host.surface.Width, host.surface.Height);
                host.surface.DrawToBitmap(bitmap, host.surface.ClientRectangle);
                bitmap.Save(Path.Combine(Path.GetDirectoryName(profile), "system-input-" + name + ".png"),
                    System.Drawing.Imaging.ImageFormat.Png);
            }

            Require(input.draftCandidateDecoder == null && input.draft == null && input.editor == null &&
                input.draftLocalService == null && !input.HasDraftLocalModelService, "无编辑器时加载了文档或本地模型");
            Require(!(await Send('7')).Handled && !(await Send(TabKey)).Handled, "未组字时拦截了数字或 Tab");
            // Only address our own hidden forms on the disposable desktop.
            // Both a cancelled logoff and an actual close go through Form.WmClose.
            const int querySession = 0x0011, endSession = 0x0016;
            using (var ending = new SystemComposition(root, profile, () => null))
            {
                var closing = ending.input;
                CloseReason reason = CloseReason.None;
                closing.FormClosed += (_, e) => reason = e.CloseReason;
                Require(SendDraftSmokeMessage(closing.Handle, querySession, 0, 0) != 0,
                    "输入法阻止了结束会话");
                SendDraftSmokeMessage(closing.Handle, endSession, 1, 0);
                Require(reason == CloseReason.WindowsShutDown && closing.IsDisposed,
                    "输入法隐藏窗口没有完成关机清理");
            }
            await Type("vu8");
            var currentHandle = input.Handle;
            Require(SendDraftSmokeMessage(currentHandle, querySession, 0, 0) != 0, "输入法没有响应关机请求");
            SendDraftSmokeMessage(currentHandle, endSession, 0, 0);
            Require(!input.IsDisposed && input.Handle == currentHandle && lab.Input() == "vu8",
                "取消关机后丢失了输入会话");
            await Type("yi");
            await Confirm(',', "逐一，");
            report("输入法隐藏窗口正常结束会话，取消关机后同一会话可继续组字上屏");
            for (int i = 0; i < 2; i++)
            {
                await Type("uijp");
                Require(host.surface.Visible, "普通组词未显示候选窗");
                var delegated = await host.HandleAsync(new(1, context, SystemInputCommand.Check, 0, 0, caret,
                    () => true, ApplicationUi: true));
                Require(delegated.Composing && !host.surface.Visible && delegated.Frame == null &&
                    delegated.CandidatePage is { Length: > 4 } bytes &&
                    System.Text.Encoding.Unicode.GetString(bytes, 4, bytes.Length - 4)
                        .Split('\0', StringSplitOptions.RemoveEmptyEntries).SequenceEqual(input.CandidateEntries().Select(c => c.Text)),
                    "应用接管候选后仍显示独立候选窗，或收到的当前页与编辑器不符");
                var restored = await Send(0, 0, SystemInputCommand.Check);
                Require(restored.Composing && restored.CandidatePage == null && host.surface.Visible,
                    "应用交回候选显示权后未恢复独立候选窗");
                await Confirm(EscapeKey, "");
            }
            report("应用接管候选时只返回当前页，交回后恢复普通候选窗，连续两次通过");
            async Task VerifySearchFrame(bool vertical)
            {
                host.Reset();
                input.popup.VerticalLayout = vertical;
                var display = Screen.FromRectangle(caret);
                var work = display.WorkingArea;
                var screen = Rectangle.FromLTRB(work.Left, work.Top, work.Right, work.Bottom + 72);
                var startCaret = new Rectangle(work.Left + 220, work.Top + 48, 1, 24);
                var taskbar = new Rectangle(work.Left + 80, work.Bottom + 10, 300, 48);
                var bottomCaret = new Rectangle(work.Left + 135, work.Bottom + 22, 1, 24);
                var projected = SearchInputPipe.SearchCaret(startCaret, taskbar, screen, work, 144);
                Require(SearchInputPipe.SearchCaret(startCaret, work, screen, work, 144) == startCaret &&
                    SearchInputPipe.SearchCaret(startCaret, Rectangle.Empty, screen, work, 144) == startCaret &&
                    SearchInputPipe.SearchCaret(bottomCaret, taskbar, screen, work, 144) == bottomCaret &&
                    projected.Top == taskbar.Top && projected.X == startCaret.X &&
                    SearchInputPipe.SearchCaret(startCaret, taskbar, screen, screen, 144) == startCaret &&
                    SearchInputPipe.SearchCaret(new Rectangle(-1870, 52, 1, 24), new Rectangle(-1900, 835, 200, 40),
                        new Rectangle(-1920, -200, 1920, 1080), new Rectangle(-1920, -200, 1920, 1032), 96)
                        == new Rectangle(-1870, 835, 1, 40), "开始菜单、任务栏和多屏搜索候选定位错误");
                // Captured on the same Windows 11 desktop while alternating
                // Start and taskbar. Replay the previous field's stale caret.
                foreach (int dpi in new[] { 96, 120, 144, 192 })
                {
                    int Scale(int value) => (int)Math.Round(value * dpi / 144.0);
                    int left = dpi == 144 ? 0 : -Scale(2560);
                    int top = dpi == 144 ? 0 : -130;
                    Rectangle Bounds(int x, int y, int right, int bottom) => Rectangle.FromLTRB(
                        left + Scale(x), top + Scale(y), left + Scale(right), top + Scale(bottom));
                    var full = Bounds(0, 0, 2560, 1600);
                    var usable = Bounds(0, 0, 2560, 1528);
                    var menu = Bounds(636, 193, 1923, 1528);
                    var tray = Bounds(801, 193, 2088, 1600);
                    var header = Bounds(678, 223, 1881, 274);
                    var box = Bounds(819, 1540, 1148, 1588);
                    var oldPoint = Bounds(874, 1550, 876, 1578);
                    foreach (bool inStart in new[] { true, false, true, false, true })
                    {
                        var currentPanel = inStart ? menu : tray;
                        oldPoint = SearchInputPipe.SearchCaret(oldPoint, currentPanel, full, usable, dpi);
                        var middle = new Point(oldPoint.Left, oldPoint.Top + oldPoint.Height / 2);
                        Require((inStart ? header : box).Contains(middle) &&
                            SearchInputPipe.SearchCaret(oldPoint, currentPanel, full, usable, dpi) == oldPoint,
                            $"搜索入口反向定位或漂移 · {dpi} · {currentPanel} · {oldPoint}");
                    }
                    var real = Bounds(982, 232, 985, 260);
                    Require(SearchInputPipe.SearchCaret(real, menu, full, usable, dpi) == real,
                        "开始菜单的有效光标位置被替换");
                }
                if (!display.Bounds.Contains(bottomCaret)) bottomCaret.Y = work.Bottom - 25;
                int previous = 0;
                foreach (char key in "uijp")
                {
                    bool upper = (key is 'i' or 'p') != vertical;
                    var searchCaret = upper ? startCaret : bottomCaret;
                    var reply = await host.HandleAsync(new(2, context, SystemInputCommand.Key, key, 0, searchCaret,
                        () => true, ClientPopup: true));
                    using var frame = reply.Frame;
                    Require(frame != null && reply.Handled && reply.Composing && !host.surface.Visible,
                        "搜索候选没有提供独立画面或重复显示了后台窗");
                    int version = BitConverter.ToInt32(frame.Buffer, 20);
                    int y = BitConverter.ToInt32(frame.Buffer, 4);
                    int bottom = y + BitConverter.ToInt32(frame.Buffer, 12);
                    int gap = upper ? y - startCaret.Bottom : Math.Min(work.Bottom, bottomCaret.Top) - bottom;
                    Require(gap >= 0 && gap < host.surface.DeviceDpi / 4,
                        upper ? "开始菜单候选未跟随上方输入框" : "任务栏候选未跟随下方输入框");
                    Require(version > previous, "搜索候选版本没有随组字更新");
                    if (key == 'p')
                    {
                        int width = BitConverter.ToInt32(frame.Buffer, 8), height = BitConverter.ToInt32(frame.Buffer, 12);
                        using var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                        var bits = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size),
                            System.Drawing.Imaging.ImageLockMode.WriteOnly, bitmap.PixelFormat);
                        try { Marshal.Copy(frame.Buffer, CandidatePopup.SearchFrame.Header, bits.Scan0, width * height * 4); }
                        finally { bitmap.UnlockBits(bits); }
                        bitmap.Save(Path.Combine(Path.GetDirectoryName(profile),
                            vertical ? "system-input-search-vertical.png" : "system-input-search.png"),
                            System.Drawing.Imaging.ImageFormat.Png);
                        var idle = await host.HandleAsync(new(2, context, SystemInputCommand.Check, version, 0, searchCaret,
                            () => true, ClientPopup: true));
                        Require(idle.Frame == null && idle.Composing, "搜索空闲检查重复传输相同的候选画面");
                        var unchanged = await host.HandleAsync(new(2, context, SystemInputCommand.Poll, version, 0,
                            searchCaret, () => true, ClientPopup: true));
                        Require(unchanged.Frame == null && unchanged.Composing, "搜索位置没变时重复传输");
                        var hit = new Rectangle(40 * host.surface.DeviceDpi / 96, 52 * host.surface.DeviceDpi / 96, 1, 1);
                        var stale = await host.HandleAsync(new(2, context, SystemInputCommand.Pick, previous, 0, hit,
                            () => true, ClientPopup: true));
                        using var refresh = stale.Frame;
                        Require(stale.Commit == "" && stale.Composing && lab.Input() == "uijp", "点击过期搜索候选导致误选");
                        // A late prediction is already in the host, but the
                        // native window still shows the previous first choice.
                        input.popup.Present("shi jie", new[] { "时节", "世界" }, 0,
                            _ => throw new InvalidOperationException("尚未显示的重排结果替换了点选目标"));
                        var picked = await host.HandleAsync(new(2, context, SystemInputCommand.Pick, version, 0, hit,
                            () => true, ClientPopup: true));
                        Require(picked.Commit == "世界" && !picked.Composing, "搜索候选点选与画面不一致");
                    }
                    previous = version;
                }
            }
            bool wasVertical = input.popup.VerticalLayout;
            await VerifySearchFrame(false);
            await VerifySearchFrame(true);
            host.Reset();
            input.popup.VerticalLayout = wasVertical;
            report("搜索横竖排、开始菜单和任务栏反向光标切换、点选、过期点击拒绝、同帧不重传和单一窗口显示通过");
            await Type("ve;");
            Require(input.popup.ShapeHintAt(input.CandidateEntries().FindIndex(item => item.Text == "这")) == "qc",
                "单字后辅筛未显示形码提示");
            Snapshot("rear");
            var work = Screen.GetWorkingArea(caret);
            caret = new Rectangle(work.Right - 3, work.Bottom - 20, 1, 19);
            await Send(0, 0, SystemInputCommand.Poll);
            await Task.Delay(45);
            Require(work.Contains(host.surface.Bounds) && host.surface.Bottom <= caret.Top,
                $"屏幕右下角候选窗越界 · 工作区 {work} · 实际 {host.surface.Bounds}");
            caret = new Rectangle(work.Left + 1, work.Top + 1, 1, 20);
            await Send(0, 0, SystemInputCommand.Poll);
            await Task.Delay(45);
            Require(work.Contains(host.surface.Bounds) && host.surface.Top >= caret.Bottom,
                "屏幕左上角候选窗越界");
            caret = new Rectangle(240, 180, 2, 20);
            await Confirm(EscapeKey, "");
            await Type("xkma9;qa");
            Require(lab.Input() == "xkma9;qa" && host.surface.Visible &&
                input.popup.ShapeHintAt(0) == null && input.CurrentCandidate() == "形码", "后辅筛结果或词组提示错误");
            await Confirm('.', "形码。");
            // A single resolved syllable now commits immediately. Enter the
            // phrase first, then constrain its first syllable as in the editor.
            async Task ShapeFirst(string rest)
            {
                await Type("wh9" + rest);
                Require((await Send(TabKey)).Composing, "无法回到首个音节");
                await Type("/qb");
            }
            await ShapeFirst("lowfti");
            string sentence = input.CurrentCandidate();
            Require(sentence?.Length == 4 && sentence[0] == '网' && (await Send(TabKey)).Handled &&
                input.CurrentCandidate()?.Length == 2 && input.popup.ShapeHintAt(0) == null, "间接辅锁字后未从下一音节继续");
            Require((await Send(TabKey, 1)).Handled && input.CurrentCandidate() == "网" &&
                input.popup.ShapeHintAt(0) == "qb", "反向切分失效");
            for (int i = 0; i < 3; i++) Require((await Send(TabKey)).Handled, "Tab 未切换音节");
            Require(lab.CaretAtEnd() && sentence == input.CurrentCandidate(), "Tab 未回到末尾");
            await Confirm('.', sentence + "。");
            await ShapeFirst("lowfti");
            await Type(";qb");
            Require(input.CurrentCandidate() == null && (await Send(' ')) is { Composing: true, Commit.Length: 0 },
                "后辅筛匹配了已锁定的字或上屏了未匹配的原码");
            Require((await Send(BackSpace)).Handled && (await Send(BackSpace)).Handled &&
                input.CurrentCandidate() == sentence, "删除后辅码后未保留间接辅选字");
            await Confirm('1', sentence);
            report($"无编辑器 · 数字与 Tab 透传 · 声调、标点、后辅筛、间接辅同句、Tab 双向切分 · {sentence}");

            await Type("uij");
            Require((await Send(BackSpace)).Handled && lab.Input() == "ui", "退格没有只移除最后一键");
            await Confirm(ReturnKey, "ui");
            await Type("uijp");
            context++;
            Require(!(await Send(' ')).Composing && lab.Input() == "", "跨输入框泄漏组字");
            await Type("uijp");
            await Confirm(EscapeKey, "");
            await Type("uijp");
            var mode = await Send(0, 0, SystemInputCommand.Toggle);
            Require(mode.Handled && mode.English && mode.Commit == "uijp" &&
                !(await Send(0, 8, SystemInputCommand.Toggle)).English, "Shift 没有确认原码并切换中英文");
            report("焦点隔离、取消、退格、原码上屏和 Shift 切换正常");

            var samples = new (string Id, string Keys)[] {
                (RimeLab.FullPinyinSchema, "shijie"), ("ramrempad_zrm", "uijx"), ("ramrempad_mspy", "uijx"),
                (RimeLab.SogouSchema, "uijx"), (RimeLab.AbcSchema, "vijx"), (RimeLab.ZiguangSchema, "iijd"),
                (RimeLab.PinyinJiajiaSchema, "iijm"), (RimeLab.GuobiaoSchema, "uijt"), (RimeLab.XiaoheSchema, "uijp")
            };
            foreach (var (id, keys) in samples)
            {
                editor.SaveDraftPreferences(new DraftPreferences(id, false));
                host.ApplySettings();
                Require(lab.CurrentInputScheme == id && !input.popup.VerticalLayout, "未从文件恢复输入方案和候选方向 · " + id);
                await Type(keys);
                if (id == RimeLab.XiaoheSchema) Snapshot("horizontal");
                await Confirm(' ', "世界");
                await Type(keys);
                Require((await Send(LeftKey)).Composing && !lab.CaretAtEnd(), "未能在句中定位 · " + id);
                await Confirm(ReturnKey, keys);
            }
            report("九种拼音方案均可在句中直接回车上屏完整原码");
            source = editor;
            editor.SaveDraftPreferences(new DraftPreferences(InputOptions: new Dictionary<string, DraftInputOptions> {
                [RimeLab.XiaoheSchema] = new(ToneTriggers: "78:0", RearShapeTrigger: "=", InlineShapeTrigger: "-")
            }));
            host.ApplySettings();
            // The final shape key resolves the only syllable and commits it.
            await Type("wh-q:");
            await Confirm('b', "网");
            await Type("ve=qc");
            await Confirm('.', "这。");
            editor.SaveDraftPreferences(new DraftPreferences());
            host.ApplySettings();
            report("全拼和 8 种双拼均上屏「世界」· 横竖排、重映射的声调键和两种辅码与 Pad 一致");

            const string word = "ddxrkl";
            for (int i = 0; i < 2; ++i)
            {
                await Type(word);
                foreach (string part in new[] { "待选", "框" })
                {
                    var entries = input.CandidateEntries();
                    int index = entries.FindIndex(entry => entry.Text == part);
                    Require(index >= 0, "手选测试没找到 " + part);
                    input.Choose(entries[index], TrialDraftSession.Selection.Pointer);
                }
                var click = await Send(0, 0, SystemInputCommand.Poll);
                Require(click.Commit == "待选框" && !click.Composing &&
                    (await Send(0, 0, SystemInputCommand.Poll)).Commit == "", "鼠标上屏遗漏或重复");
            }
            foreach (char k in word) editor.lab.Press(k);
            editor.RefreshComposition();
            Require(editor.CurrentCandidate() == "待选框" && editor.lab.LearnedPhraseSpans().Length > 0,
                "外部手选词未进入编辑器词库");
            editor.CancelComposition();
            await Type(word);
            Require((await Send(DeleteKey, 4)).Handled && lab.Input() == word && lab.LearnedPhraseSpans().Length == 0,
                "Ctrl+Delete 未清除用户词");
            host.Reset();
            for (int pass = 0; pass < 20; pass++)
            {
                editor.lab.Press('n'); editor.lab.Press('q');
                int index = Array.IndexOf(editor.lab.Candidates(), "扭");
                Require(index >= 0 && editor.lab.SelectCandidate(index) && editor.lab.TakeCommit() == "扭",
                    "编辑器手选词验收失败");
            }
            await Type("nq");
            Require(input.CurrentCandidate() == "扭", "编辑器学习未影响系统候选");
            await Confirm(' ', "扭");
            report("同一引擎两路学习 · 系统手选造词进入编辑器、编辑器调频反馈给系统、Ctrl+Delete 删词不丢拼音");

            // An explicitly shaped first character must not hide the ordinary
            // dictionary for the rest. Only the accepted choice may be learned.
            const string shaped = "wh9/qbxkma", plain = "whxkma", assembled = "网星码";
            bool HasAssembledWord() => editor.lab.LookupReviewTerms(new[] { (0, "wang'xing'ma") })
                .Any(term => term.Text == assembled);
            var suffixOwner = new object();
            editor.lab.LearnReviewRun(suffixOwner, RimeLab.XiaoheSchema, new[] { "xk", "ma" },
                new[] { "行", "吗" }, new[] { "星", "码" }, Stopwatch.GetTimestamp() + Stopwatch.Frequency, true);
            await ShapeFirst("xkma");
            var shapedRequest = new TrialModelCandidateRequest(lab.CurrentInputScheme, shaped,
                input.preeditText, "", input.nativeCandidates);
            Require(input.CurrentCandidate() == assembled && input.nativeCandidates.Contains("网行吗") &&
                input.nativeCandidates.All(t => t.StartsWith("网", StringComparison.Ordinal)) &&
                lab.LearnedWordMask(assembled) == "011" &&
                input.ProtectLocalWords(shapedRequest, assembled, "网行吗") == assembled,
                "间接辅没有保留已学后缀、原生备选或模型保护位置");
            await Confirm(EscapeKey, "");
            Require(!HasAssembledWord(), "取消间接辅也写入了整词");
            await ShapeFirst("xkma");
            await Confirm(' ', assembled);
            Require(HasAssembledWord() && editor.lab.PreviewCandidates("wh9xk7ma9", 6).FirstOrDefault() == assembled &&
                !editor.lab.PreviewCandidates("wh0xk7ma9", 6).Contains(assembled),
                "间接辅上屏没有按实际声调学习三个字");
            editor.lab.ForgetReviewPreference(suffixOwner);
            await Type(plain);
            Require(input.CurrentCandidate() == assembled && lab.LearnedWordMask(assembled) == "111" &&
                lab.UserCommitCount(0) == 1, "间接辅新词未受到保护，或一次上屏重复计数");
            await Confirm(EscapeKey, "");
            await Type("vege" + plain);
            var inClause = new TrialModelCandidateRequest(lab.CurrentInputScheme, "vege" + plain,
                input.preeditText, "前文", input.nativeCandidates);
            Require(input.CurrentCandidate() == "这个" + assembled &&
                lab.LearnedWordMask("这个" + assembled) == "00111" &&
                input.ProtectLocalWords(inClause, "这个" + assembled, "这歌往星马") == "这歌" + assembled,
                "一次上屏的新词在长句里被改写，或错误地锁住了邻词");
            await Confirm(EscapeKey, "");
            await ShapeFirst("xkma");
            Require(input.CurrentCandidate() == assembled && lab.LearnedWordMask(assembled) == "111" &&
                (await Send(DeleteKey, 4)).Handled && !HasAssembledWord(),
                "间接辅不能重新读取或删除已经学过的整词");
            host.Reset();
            report("间接辅 · 共享词库后缀、模型保护、取消、声调、三字词学习与删除通过");

            var watch = Stopwatch.StartNew();
            string longInput = string.Concat(Enumerable.Repeat("uijp", 64));
            await Type(longInput);
            Require(lab.Input() == longInput && input.DraftCompactCandidates && host.surface.Visible, "长句候选截断");
            string full = input.CurrentCandidate();
            Require(full?.Length == 128, "256 键长句不完整 · " + full?.Length);
            watch.Stop();
            await Confirm('.', full + "。");
            report($"连续 {longInput.Length} 键完整上屏 {full.Length} 字 · 组字与绘制总计 {watch.ElapsedMilliseconds} ms");

            editor.SaveDraftPreferences(new DraftPreferences(RimeLab.FullPinyinSchema));
            host.ApplySettings();
            editor.DraftEditor.DocumentText = "禁止送出这段编辑器上下文";
            var fixture = new CandidateFixture("", Require) { ExpectedWholeSyllables = editor.DraftWholeSyllables };
            using var client = new HttpClient(fixture);
            var decoder = new TrialCloudDecoder(new Uri("http://127.0.0.1:1/v1/chat/completions"), "fixture", "", client);
            editor.enableModel.Checked = true;
            editor.draftCandidateDecoder = decoder;
            host.RefreshModel();
            Require(input.draftCandidateDecoder == decoder && input.draftLocalService == null && !input.HasDraftLocalModelService,
                "系统端没有借用现有解码器");
            await Type("shijie");
            await Wait(() => input.checkedMode != null, "本地候选未到达");
            Require(input.CurrentCandidate() == "世界" && input.correction == null, "预测推翻了反复确认的已学词");
            await Confirm('.', "世界。");
            await Type("youxiang");
            await Wait(() => input.CurrentCandidate() == "油箱", "本地预测未能重排未学习的候选");
            await Confirm('.', "油箱。");
            await Type("zheli");
            await Wait(() => input.draftCandidateError != null, "模拟故障未被识别");
            await Confirm(' ', "这里");
            fixture.HoldNextRequest();
            await Type("nihao");
            await Wait(() => fixture.HeldRequestStarted, "未捕获延迟回复");
            source = null;
            host.RefreshModel();
            fixture.ReleaseHeldRequest();
            await Task.Delay(60);
            Require(input.draftCandidateDecoder == null && input.correction == null &&
                input.draftCandidateRequest == null && !input.HasDraftLocalModelService, "关闭编辑器后没有退回原生候选");
            string first = input.CurrentCandidate();
            await Confirm(' ', first);
            int calls = fixture.RequestCount;
            await Type("shijie");
            await Task.Delay(90);
            Require(fixture.RequestCount == calls, "无编辑器时仍访问预测服务");
            await Confirm(' ', "世界");
            source = editor;
            editor.draftCandidateDecoder = new TrialCloudDecoder(new Uri("https://example.invalid/v1/chat/completions"), "fixture", "", client);
            host.RefreshModel();
            Require(input.draftCandidateDecoder == null, "错误接入非回环端点");
            editor.enableModel.Checked = false;
            editor.draftCandidateDecoder = null;
            editor.SaveDraftPreferences(new());
            host.ApplySettings();
            report("复用同一回环解码器 · 无外部正文 · 故障回退、窗口关闭取消迟到回复、禁用远程端点通过（模拟响应）");

            await VerifyNativeAsync(host, editor, report);
            await VerifyInputSettingsAsync(editor, profile, report, Require);
            report("系统输入自检通过");
        }

        private static async Task VerifyInputSettingsAsync(TypingWindow editor, string profile, Action<string> report,
            Action<bool, string> require)
        {
            var system = SystemInputHost.Current;
            static IEnumerable<Control> All(Control c) =>
                c.Controls.Cast<Control>().SelectMany(child => All(child).Prepend(child));
            static T Find<T>(Control root, string name) where T : Control =>
                (T)root.Controls.Find(name, true).Single();
            static nint At(int x, int y) => (y << 16) | (x & 0xffff);
            static void ClickSwitch(Control control)
            {
                var point = At(10, control.ClientSize.Height / 2);
                SendDraftSmokeMessage(control.Handle, 0x0201, 1, point);
                SendDraftSmokeMessage(control.Handle, 0x0202, 0, point);
            }
            void Capture(Form form, string suffix)
            {
                using var bitmap = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                bitmap.Save(Path.Combine(Path.GetDirectoryName(profile), $"system-input-settings{suffix}.png"),
                    System.Drawing.Imaging.ImageFormat.Png);
            }
            async Task<Form> Open()
            {
                var form = editor.CreateDraftSettingsDialog();
                form.ShowInTaskbar = false;
                form.Show(editor);
                await Task.Delay(65);
                return form;
            }
            editor.SaveDraftPreferences(new DraftPreferences(RimeLab.XiaoheSchema, false));
            using (var form = await Open())
            {
                var tabs = All(form).OfType<DraftSettingsTabs>().Single();
                require(tabs.TabPages.Cast<TabPage>().Select(p => p.Text).SequenceEqual(new[] { "输入", "文件", "段落", "主题" }),
                    "设置分类未合并");
                var page = tabs.SelectedTab;
                var toggle = Find<DraftModelSwitch>(page, "systemInputEnabled");
                var startup = Find<DraftModelSwitch>(page, "systemInputLogin");
                var scroll = Find<Panel>(page, "inputScroll");
                var shortcuts = All(page).OfType<DraftShortcutButton>().ToArray();
                require(shortcuts.Length == 4 && toggle.Visible && toggle.Enabled && !toggle.Checked && !startup.Visible &&
                    !system.Running && !system.AtLogin, "主开关、开机自启或改句快捷键初始状态有误");
                Capture(form, "");
                report($"输入页 · {form.DeviceDpi} DPI · 窗口 {form.Width}×{form.Height} · 可视 {scroll.ClientSize.Height} · 内容 {scroll.DisplayRectangle.Height}");
                var original = form.Size;
                int d = editor.DraftPopupPixels(4);
                int Hit(int x, int y)
                {
                    var pt = form.PointToScreen(new Point(x, y));
                    return (int)SendDraftSmokeMessage(form.Handle, CaptionHitTestMessage, 0, At(pt.X, pt.Y));
                }
                int w = original.Width, h = original.Height;
                int originalTabsWidth = tabs.Width;
                require(Hit(w/2, editor.DraftPopupPixels(16)) == CaptionDrag &&
                    Hit(d, h/2) == 10 && Hit(w-d, h/2) == 11 && Hit(w/2, d) == 12 &&
                    Hit(d,d) == 13 && Hit(w-d,d) == 14 && Hit(w/2,h-d) == 15 &&
                    Hit(d,h-d) == 16 && Hit(w-d,h-d) == 17, "设置窗口没有将八个边角交给 Windows 调整大小");
                SendDraftSmokeMessage(form.Handle, 0x0231, 0, 0); // WM_ENTERSIZEMOVE
                for (int step = 1; step <= 12; step++)
                {
                    form.Size = new Size(w + step * 8, h - step * 6);
                    await Task.Yield();
                }
                require(form.Width > w && form.Height < h, "设置窗口不能同时调宽和调低");
                long limit = Environment.TickCount64 + 1500;
                while (tabs.Width <= originalTabsWidth && Environment.TickCount64 < limit) await Task.Delay(15);
                require(tabs.Width > originalTabsWidth && tabs.Visible, "暂停调整大小后输入页没有按新宽度排版");
                form.Size = form.MinimumSize;
                SendDraftSmokeMessage(form.Handle, 0x0232, 0, 0); // WM_EXITSIZEMOVE
                var input = Find<TextBox>(form, "toneKeys");
                require(tabs.Visible && tabs.Width < originalTabsWidth && scroll.Visible && input.CanFocus,
                    $"完成调整大小后没有立即恢复输入控件 · 标签 {tabs.Visible} {tabs.Width}/{originalTabsWidth}，输入页 {scroll.Visible}，声调键 {input.CanFocus}");
                await Task.Delay(45);
                require(scroll.VerticalScroll.Visible, "缩小窗口后未显示输入页滚动条");
                scroll.ScrollControlIntoView(shortcuts[^1]);
                await Task.Delay(45);
                var last = shortcuts[^1];
                require(scroll.ClientRectangle.Contains(scroll.RectangleToClient(last.RectangleToScreen(last.ClientRectangle))) &&
                    !scroll.HorizontalScroll.Visible && ((Control)form.AcceptButton).Visible && ((Control)form.CancelButton).Visible,
                    "小屏幕下无法滚到输入页最后一行");
                Capture(form, "-small");
                SendDraftSmokeMessage(form.Handle, 0x0231, 0, 0);
                form.Size = original;
                require(tabs.Visible && tabs.Width == originalTabsWidth && input.CanFocus,
                    "大幅调整时仍在显示上一个尺寸的输入页");
                SendDraftSmokeMessage(form.Handle, 0x0232, 0, 0);
                scroll.AutoScrollPosition = Point.Empty;
                await Task.Delay(45);
                require(tabs.GetTabRect(tabs.TabCount - 1).Right <= tabs.ClientSize.Width &&
                    tabs.GetTabRect(tabs.TabCount - 1).Right >= tabs.ClientSize.Width - 16, "恢复尺寸后标签宽度未对齐");
                ClickSwitch(toggle);
                require(toggle.Checked && startup.Visible && !system.Running, "未保存就启用了系统输入");
                form.CancelButton.PerformClick();
            }
            require(!system.Running && !system.AtLogin, "取消后仍启用了输入法");
            using (var form = await Open())
            {
                var tone = Find<TextBox>(form, "toneKeys");
                var rear = Find<TextBox>(form, "rearShapeKey");
                var inline = Find<TextBox>(form, "inlineShapeKey");
                var toggle = Find<DraftModelSwitch>(form, "systemInputEnabled");
                var scheme = All(form).OfType<DraftSettingsChoice>().Single(c => c.AccessibleName == "输入方案");
                tone.Text = "78:0";
                rear.Text = "=";
                inline.Text = "-";
                tone.Focus();
                tone.Select(1, 2);
                var savedSize = form.Size;
                SendDraftSmokeMessage(form.Handle, 0x0231, 0, 0);
                form.Size = new Size(savedSize.Width + 54, savedSize.Height - 28);
                SendDraftSmokeMessage(form.Handle, 0x0232, 0, 0);
                require(tone.Focused && tone.SelectedText == "8:" && rear.Text == "=" && inline.Text == "-",
                    "调整大小后丢失输入焦点、选区或未保存的方案键");
                tone.SelectedText = "96";
                require(tone.Text == "7960", "调整大小后不能直接修改选区");
                tone.Text = "78:0";
                form.Size = savedSize;
                var removeShape = All(form).OfType<DraftSettingsButton>().Single(b => b.AccessibleName == "移除个人形码表");
                removeShape.PerformClick();
                require(!rear.Enabled && !inline.Enabled && tone.Enabled, "移除码表时误停声调或未停用辅码");
                removeShape.PerformClick();
                require(rear.Enabled && inline.Enabled && rear.Text == "=" && inline.Text == "-", "撤销移除码表后丢失自定义辅码");
                scheme.SelectedIndex = 1;
                require(tone.Text == RimeLab.DefaultToneTriggers && !inline.Enabled, "切换方案后未切换输入键");
                scheme.SelectedIndex = 0;
                var keys = All(form).OfType<DraftShortcutButton>().ToArray();
                keys[0].SetShortcut(Keys.F11);
                All(form).OfType<DraftSettingsButton>().Single(b => b.AccessibleName == "恢复默认改句快捷键").PerformClick();
                require(tone.Text == "78:0" && rear.Text == "=" && inline.Text == "-" &&
                    keys[0].Shortcut == DefaultCloudReviewShortcut, "重置改句快捷键覆盖了方案键位");
                keys[0].SetShortcut(Keys.F11);
                ClickSwitch(toggle);
                Capture(form, "-custom");
                inline.Text = "=";
                form.AcceptButton.PerformClick();
                require(form.DialogResult != DialogResult.OK && !system.Running && Find<Label>(form, "settingsFeedback").Visible,
                    "键位冲突时改动了系统输入");
                inline.Text = "-";
                form.AcceptButton.PerformClick();
                require(form.DialogResult == DialogResult.OK && system.Running && system.AtLogin, "保存输入法开关失败");
            }
            using (var form = await Open())
            {
                require(Find<TextBox>(form, "toneKeys").Text == "78:0" && Find<TextBox>(form, "rearShapeKey").Text == "=" &&
                    Find<TextBox>(form, "inlineShapeKey").Text == "-" && editor.draftCloudReviewShortcut == Keys.F11,
                    "重开设置后丢失自定义按键");
                ClickSwitch(Find<DraftModelSwitch>(form, "systemInputLogin"));
                form.AcceptButton.PerformClick();
                require(!system.AtLogin && system.Running, "关闭开机自启误停了输入法");
            }
            using (var form = await Open())
            {
                ClickSwitch(Find<DraftModelSwitch>(form, "systemInputEnabled"));
                form.AcceptButton.PerformClick();
                require(!system.Running && !system.AtLogin, "未关闭后台输入");
            }
            using (var form = await Open())
            {
                ClickSwitch(Find<DraftModelSwitch>(form, "systemInputEnabled"));
                ClickSwitch(Find<DraftModelSwitch>(form, "systemInputLogin"));
                var startup = Find<DraftModelSwitch>(form, "systemInputLogin");
                var action = Find<DraftSettingsButton>(form, "systemInputAction");
                var startupBounds = startup.Bounds;
                action.Visible = true;
                require(startup.Bounds == startupBounds && startup.Right <= action.Left,
                    "组件状态返回时开机自启开关跳位或被按钮遮挡");
                action.Visible = false;
                require(startup.Bounds == startupBounds, "隐藏组件按钮后开机自启开关跳位");
                form.AcceptButton.PerformClick();
                require(system.Running && !system.AtLogin, "无法单独启用输入法");
            }
            report("输入页四种入口键按方案保存 · 快捷键重置、冲突检查、原生边角、连续调宽调高、暂停排版、焦点选区、小屏滚动、组件按钮布局、开关保存和取消通过（隔离模拟系统注册）");
            for (int j = 0; j < 8; ++j)
            {
                var timer = Stopwatch.StartNew();
                var click = new Point(Screen.PrimaryScreen.WorkingArea.Right - 24, Screen.PrimaryScreen.WorkingArea.Bottom + 4);
                using var test = new InputPreferences(editor.lab, profile, click);
                var dialog = test.Form;
                if (j > 0) test.Prepare();
                require(!dialog.Visible && dialog != Form.ActiveForm, "准备右键面板时意外显示或激活");
                double prepared = timer.Elapsed.TotalMilliseconds, shownMs = 0, painted = 0;
                dialog.Shown += (_, _) =>
                {
                    shownMs = timer.Elapsed.TotalMilliseconds;
                    dialog.BeginInvoke(() =>
                    {
                        dialog.Update();
                        painted = timer.Elapsed.TotalMilliseconds;
                        if (j == 1) Capture(dialog, "-warm");
                        CancelInputPanel(dialog);
                    });
                };
                if (j > 0) timer.Restart();
                require(test.Matches(click), "刚创建的面板未能读回相同的设置");
                await OpenTestPanel(test, click);
                require(shownMs > 0 && painted >= shownMs && !dialog.Visible, "面板没有正确显示或收起");
                report($"面板基准 {j} prepared={prepared:F1} shown={shownMs:F1} painted={painted:F1} done={timer.Elapsed.TotalMilliseconds:F1}");
            }
            using var session = editor.lab.CreateSession();
            var work = Screen.PrimaryScreen.WorkingArea;
            var anchor = new Point(work.Right - 12, work.Bottom + 4);
            var alternate = new Rectangle(-1830, -620, 1280, 720);
            var requested = new Size(540, 440);
            var left = SystemInputPanel.Placement(alternate, new Point(-1840, -400), requested, 8);
            var right = SystemInputPanel.Placement(alternate, new Point(-520, -120), requested, 8);
            var top = SystemInputPanel.Placement(alternate, new Point(-1230, -630), requested, 8);
            var tiny = new Rectangle(110, 0, 460, 340);
            require(alternate.Contains(left) && left.Left == alternate.Left + 8 &&
                alternate.Contains(right) && right.Right == alternate.Right - 8 &&
                alternate.Contains(top) && top.Top == alternate.Top + 8 &&
                tiny.Contains(SystemInputPanel.Placement(tiny, new Point(565, 343), requested, 8)),
                "右键面板越过了显示器工作区");
            bool opened = false;
            await ShowInputPreferences(session, profile, dialog =>
            {
                dialog.Shown += (_, _) => dialog.BeginInvoke(() =>
                {
                    opened = work.Contains(dialog.Bounds) && work.Bottom - dialog.Bottom is > 0 and <= 24 &&
                        dialog.Visible && !dialog.ShowInTaskbar && dialog.TopMost &&
                        dialog.FormBorderStyle == FormBorderStyle.None && dialog is SystemInputPanel &&
                        !All(dialog).Any(c => c.Name is "systemInputEnabled" or "systemInputLogin" or "systemInputAction") &&
                        dialog.Text == "RAMREM 设置" &&
                        Find<TextBox>(dialog, "inlineShapeKey").Text == "-" && dialog.Owner == null;
                    report($"右键面板 · {dialog.Bounds} · 工作区 {work} · 任务栏={dialog.ShowInTaskbar} 屏幕边距={work.Bottom - dialog.Bottom}");
                    Capture(dialog, "-only");
                    CancelInputPanel(dialog);
                });
            }, anchor);
            require(opened && system.Running, "独立输入设置未使用已保存的键位或改变了启用状态");
            var savedPath = Path.Combine(profile, "settings.json");
            string OtherFields()
            {
                var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(savedPath)).AsObject();
                json.Remove("VerticalCandidates");
                return json.ToJsonString();
            }
            string fields = OtherFields();
            bool vertical = System.Text.Json.JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(savedPath)).VerticalCandidates;
            byte[] beforeCancel = File.ReadAllBytes(savedPath);
            bool noEscapeShortcut = false;
            await ShowInputPreferences(session, profile, dialog =>
            {
                dialog.Shown += (_, _) => dialog.BeginInvoke(() =>
                {
                    var field = Find<TextBox>(dialog, "inlineShapeKey");
                    field.Focus();
                    field.Text = "+";
                    var escape = Message.Create(field.Handle, 0x0100 /* WM_KEYDOWN */, (nint)Keys.Escape, 1);
                    noEscapeShortcut = dialog.CancelButton == null && !field.PreProcessMessage(ref escape) &&
                        dialog.DialogResult == DialogResult.None && dialog.Visible && field.Text == "+";
                    CancelInputPanel(dialog);
                });
            }, anchor);
            require(noEscapeShortcut && File.ReadAllBytes(savedPath).SequenceEqual(beforeCancel),
                "右键面板占用了 Esc 或取消后仍写入设置");
            report("右键面板不绑定 Esc，点击取消放弃改动通过");
            bool childKept = false, selected = false, dismissed = false;
            using (var outside = new Form { ShowInTaskbar = false })
            {
                await ShowInputPreferences(session, profile, dialog =>
                {
                    dialog.Shown += (_, _) => dialog.BeginInvoke(async () =>
                    {
                        var list = All(dialog).OfType<DraftSettingsChoice>().Single(item => item.AccessibleName == "候选排列");
                        list.PerformClick();
                        await Task.Delay(35);
                        if (list.ContextMenuStrip.Visible)
                        {
                            list.ContextMenuStrip.Items[vertical ? 1 : 0].PerformClick();
                            list.ContextMenuStrip.Close();
                            selected = list.SelectedIndex == (vertical ? 1 : 0);
                        }
                        using (var child = new Form { Text = "子窗口", ShowInTaskbar = false })
                        {
                            child.Shown += (_, _) => child.BeginInvoke(() => child.Close());
                            child.ShowDialog(dialog);
                        }
                        await Task.Delay(50);
                        childKept = dialog.Visible && dialog.DialogResult == DialogResult.None;
                        if (!childKept) return;
                        outside.Show();
                        outside.Activate();
                        await Task.Delay(120);
                        if (dialog.Visible) CancelInputPanel(dialog);
                        else dismissed = true;
                    });
                }, anchor);
                await Task.Delay(185);
            }
            require(selected && childKept && dismissed && File.ReadAllBytes(savedPath).SequenceEqual(beforeCancel),
                $"右键面板下拉选择={selected} 子窗口返回={childKept} 失焦收起={dismissed}，未保存的设置应当丢弃");
            report("右键面板下拉选择、模态子窗口返回、失焦收起与取消不写入通过");
            await ShowInputPreferences(session, profile, dialog =>
            {
                dialog.Shown += (_, _) => dialog.BeginInvoke(() =>
                {
                    var orientation = All(dialog).OfType<DraftSettingsChoice>().Last();
                    orientation.SelectedIndex = vertical ? 1 : 0;
                    dialog.AcceptButton.PerformClick();
                    if (dialog.DialogResult != DialogResult.OK) CancelInputPanel(dialog);
                });
            });
            var updated = System.Text.Json.JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(savedPath));
            using (var pending = new InputPreferences(session, profile, anchor))
            {
                pending.Prepare();
                require(pending.Matches(anchor), "预备面板状态不符");
                var original = File.ReadAllBytes(savedPath);
                try
                {
                    File.WriteAllText(savedPath, System.Text.Json.JsonSerializer.Serialize(updated with { AutoSave = !updated.AutoSave }));
                    require(pending.Matches(anchor), "编辑器无关选项导致右键面板失效");
                    File.WriteAllText(savedPath, System.Text.Json.JsonSerializer.Serialize(updated with { VerticalCandidates = vertical }));
                    require(!pending.Matches(anchor), "旧面板会覆盖另一端提交的改动");
                }
                finally { File.WriteAllBytes(savedPath, original); }
            }
            require(updated.VerticalCandidates != vertical && fields == OtherFields() && system.Running && !system.AtLogin,
                "独立输入设置保存时丢失编辑器选项或未切换候选排列");
            report("独立输入设置打开、键位回读、取消与保存通过 · 编辑器非输入选项变化时复用面板");
            bool wasVisible = editor.Visible;
            var previousState = editor.WindowState;
            bool staleRejected = false;
            using (var stale = await Open())
            {
                // The same input profile can now have two views in separate
                // processes. Changing one must not let a stale form overwrite it.
                var conflict = updated with { VerticalCandidates = !updated.VerticalCandidates };
                File.WriteAllText(savedPath, System.Text.Json.JsonSerializer.Serialize(conflict));
                stale.AcceptButton.PerformClick();
                staleRejected = stale.Visible && Find<Label>(stale, "settingsFeedback").Text.Contains("别处");
                stale.CancelButton.PerformClick();
                File.WriteAllText(savedPath, System.Text.Json.JsonSerializer.Serialize(updated));
            }
            require(staleRejected, "允许旧设置窗口覆盖另一端刚保存的输入设置");
            editor.lab.Press('u');
            var refresh = editor.RefreshSystemInputAsync();
            await Task.Delay(40);
            require(!refresh.IsCompleted && editor.lab.Input() == "u", "同步输入设置打断了编辑器正在组的词");
            editor.lab.Clear();
            await refresh.WaitAsync(TimeSpan.FromSeconds(3));
            require(editor.popup.VerticalLayout == updated.VerticalCandidates && wasVisible == editor.Visible &&
                previousState == editor.WindowState, "设置同步改变了编辑器显示状态或没有应用候选排列");
            report("不同任务栏方向、小屏、并发保存冲突和静默同步通过");
        }
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(nint window, out uint process);

        private static async Task VerifyNativeAsync(SystemComposition host, TypingWindow editor, Action<string> report,
            bool withModel = false)
        {
            int pid = 0, settings = 0;
            using var documents = new ApplicationDocuments(Path.Combine(Path.GetDirectoryName(host.settingsFile),
                "doc-probe-" + Guid.NewGuid().ToString("N")));
            using var pipe = new SystemInputPipe(host, (client, hwnd) =>
                client == Volatile.Read(ref pid) && GetWindowThreadProcessId(hwnd, out uint owner) != 0 && client == owner,
                _ => settings++, documents);
            foreach (int bits in new[] { 64, 32 })
            {
                string bin = AppContext.BaseDirectory;
                string test = Path.GetFullPath(Path.Combine(bin, "..", ".local", "input-probes", $"Probe{bits}.exe"));
                var start = new ProcessStartInfo(test)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true
                };
                start.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(test), $"Tip{bits}.dll"));
                if (withModel) start.ArgumentList.Add("--rem");
                start.Environment["RRP_TEST_ENDPOINT"] = $"{Environment.ProcessId}:{pipe.Name}";
                using var process = Process.Start(start);
                Volatile.Write(ref pid, process.Id);
                var output = ObserveOutput();
                var error = process.StandardError.ReadToEndAsync();
                async Task<string> ObserveOutput()
                {
                    string result = "";
                    Guid document = default;
                    string paused = null;
                    string file = Path.Combine(Path.GetDirectoryName(host.settingsFile), $"probe-{bits}-{Guid.NewGuid():N}.txt");
                    bool CheckDocumentState(bool linked, bool enabled)
                    {
                        bool valid = documents.HasLinks == linked && documents.HasEnabled == enabled;
                        return valid;
                    }
                    while (await process.StandardOutput.ReadLineAsync() is string line)
                    {
                        if (line.StartsWith("@app-", StringComparison.Ordinal))
                        {
                            bool accepted = true;
                            if (line == "@app-link")
                            {
                                accepted = CheckDocumentState(false, false);
                                document = documents.Execute(new(DocumentAction.Link, Program: test, File: file)).Items.Single().Id;
                                accepted &= CheckDocumentState(true, true);
                            }
                            else if (line == "@app-pause")
                            {
                                documents.Execute(new(DocumentAction.Pause, document));
                                paused = File.ReadAllText(file);
                                accepted = CheckDocumentState(true, false);
                            }
                            else if (line == "@app-resume")
                            {
                                accepted = CheckDocumentState(true, false) && File.ReadAllText(file) == paused;
                                documents.Execute(new(DocumentAction.Resume, document));
                                accepted &= CheckDocumentState(true, true);
                            }
                            else if (line == "@app-off")
                            {
                                accepted = CheckDocumentState(false, false);
                            }
                            else if (line == "@app-cost-on")
                                document = documents.Execute(new(DocumentAction.Link, Program: test, File: file, Existing: true)).Items.Single().Id;
                            else if (line == "@app-unlink")
                            {
                                documents.Execute(new(DocumentAction.Remove, document));
                                accepted = CheckDocumentState(false, false);
                            }
                            else if (line == "@app-clear")
                            {
                                documents.Execute(new(DocumentAction.Flush, document));
                                File.WriteAllText(file, "");
                                documents.Execute(new(DocumentAction.Saved, document));
                            }
                            else if (line is "@app-predict" or "@app-predict-after-send" or "@app-predict-after-delete")
                            {
                                long until = Environment.TickCount64 + 1600;
                                while (host.input.checkedMode == null && Environment.TickCount64 < until) await Task.Delay(10);
                                var predicted = host.input.CurrentCandidate();
                                accepted = host.input.systemContextPrediction != null && host.input.draftCandidateEvaluated == true &&
                                    host.input.lab.Input() == "ueji" && predicted == "涉及";
                                string field = line == "@app-predict" ? "拒读输入框" :
                                    line == "@app-predict-after-delete" ? "连续退格后的拒读输入框" : "发送并重获焦点的空输入框";
                                report($"{bits} 位{field} · RAMREM 上屏「这个问题可能」后 ueji → {predicted} · REM {host.input.checkedMs:F0} ms");
                            }
                            else
                            {
                                string expected = line switch
                                {
                                    "@app-empty" => "", "@app-two" => "世界世界", "@app-back" => "世界世",
                                    "@app-middle" => "世世界", "@app-middle-insert" => "世世界世界",
                                    "@app-continuation" => "世界\n世界", "@app-resumed" => paused + "\n世界",
                                    "@app-replaced" => "世世界", "@app-delete" or "@app-once" => "世界", _ => null
                                };
                                long until = Environment.TickCount64 + 500;
                                string actual;
                                do
                                {
                                    await Task.Delay(12);
                                    actual = documents.Execute(new(DocumentAction.Read, document)).ApplyTo(File.ReadAllText(file));
                                } while (actual != expected && Environment.TickCount64 < until);
                                accepted = actual == expected;
                                if (!accepted) report($"{bits} 位应用文档 {line} 预期「{expected}」实际「{actual}」");
                            }
                            await process.StandardInput.WriteLineAsync(accepted ? "1" : "0");
                            continue;
                        }
                        if (line is "@mail" or "@oil" or "@design" or "@involve")
                        {
                            long deadline = Environment.TickCount64 + 1250;
                            while (host.input.checkedMode == null && Environment.TickCount64 < deadline)
                                await Task.Delay(10);
                            var (keys, expected) = line switch
                            {
                                "@mail" => ("yzxl", "邮箱"), "@oil" => ("yzxl", "油箱"),
                                "@design" => ("ueji", "设计"), _ => ("ueji", "涉及")
                            };
                            string predicted = host.input.CurrentCandidate();
                            bool ok = host.input.checkedMode != null && host.input.draftCandidateEvaluated == true &&
                                host.input.systemContextPrediction != null && host.input.lab.Input() == keys &&
                                predicted == expected;
                            report($"{bits} 位 TSF · {line} · {host.input.nativeCandidates.FirstOrDefault()} → {predicted} · 期望 {expected} · REM {host.input.draftCandidateEvaluated} · {host.input.checkedMs:F0} ms");
                            await process.StandardInput.WriteLineAsync(ok ? "1" : "0");
                            continue;
                        }
                        if (line == "@model")
                        {
                            try
                            {
                                long deadline = Environment.TickCount64 + 1250;
                                while (host.input.checkedMode == null && Environment.TickCount64 < deadline)
                                    await Task.Delay(10);
                                if (host.input.checkedMode == null || host.input.draftCandidateEvaluated != true ||
                                    host.input.draftCandidateDecoder != editor.draftCandidateDecoder ||
                                    host.input.draftLocalService != null || host.input.lab.Input() != "vegewftikengueji")
                                    throw new InvalidOperationException("跨进程输入未完成共享模型推理。");
                                string expected = host.input.CurrentCandidate() + "。";
                                report($"Windows 跨进程 · VimeML 200M · {host.input.nativeCandidates[0]} → {expected}");
                                await process.StandardInput.WriteLineAsync(Convert.ToHexString(System.Text.Encoding.Unicode.GetBytes(expected)));
                            }
                            finally { process.StandardInput.Close(); }
                            continue;
                        }
                        if (line != "@click-first") { result += line + Environment.NewLine; continue; }
                        var row = Descendants(host.surface).OfType<Label>().First(control =>
                            control.Visible && control.AccessibleName?.StartsWith("候选 1 ", StringComparison.Ordinal) == true);
                        nint point = (row.ClientSize.Height / 2 << 16) | row.ClientSize.Width / 2;
                        SendDraftSmokeMessage(row.Handle, 0x0201, 1, point);
                        SendDraftSmokeMessage(row.Handle, 0x0202, 0, point);
                    }
                    return result;

                    static IEnumerable<Control> Descendants(Control c) =>
                        c.Controls.Cast<Control>().SelectMany(child => Descendants(child).Prepend(child));
                }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(
                    Environment.GetEnvironmentVariable("RAMREMPAD_TEST_LINK_COST") == "1" ? 120 : 35)); }
                catch (TimeoutException)
                {
                    if (!process.HasExited) process.Kill();
                    throw;
                }
                report((await output + await error).Trim());
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"{bits} 位 Windows TSF 端到端验收失败 · {process.ExitCode}");
                if (settings != 2) throw new InvalidOperationException("语言指示器右键请求数错误。");
                report($"{bits} 位语言指示器有输入焦点、无焦点且无文档时各收到一次右键请求");
                settings = 0;
                host.Reset();
            }
        }
    }
}
