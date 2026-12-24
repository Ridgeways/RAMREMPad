using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed record DraftWindowPlacement(int Width, int Height, bool Maximized);
    private DraftWindowPlacement draftWindowPlacement;
    private DraftWindowPlacement savedDraftWindowPlacement;
    private bool draftWindowPlacementInitialized;
    private Rectangle? draftWindowOrigin;
    private Point? draftWindowDrop;
    private IntPtr pendingDraftActivation;
    private IntPtr restoredDraftActivation;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    private void CancelDraftActivation()
    {
        restoredDraftActivation = IntPtr.Zero;
        if (pendingDraftActivation == IntPtr.Zero) return;
        pendingDraftActivation = IntPtr.Zero;
        timer.Tick -= RestoreActivatedDraft;
    }

    private void RestoreActivatedDraft(object sender, EventArgs args)
    {
        IntPtr window = pendingDraftActivation;
        CancelDraftActivation();
        if (window == IntPtr.Zero || IsDisposed || Disposing || !IsHandleCreated ||
            Handle != window || !Visible || !Enabled || GetActiveWindow() != window || !IsIconic(window)) return;
        // The thread's active window can outlive a switch to another process.
        IntPtr foreground = GetForegroundWindow();
        if (foreground != IntPtr.Zero && foreground != window) return;
        RestoreDraftWindowIfMinimized();
        RememberDraftRestore(window);
    }

    private void RememberDraftRestore(IntPtr window)
    {
        if (GetActiveWindow() == window && !IsIconic(window))
            restoredDraftActivation = window;
    }

    private static bool IsDraftRestoreCommand(in Message message) =>
        message.Msg == SystemCommandMessage && (message.WParam.ToInt64() & 0xFFF0) == SystemRestore;

    private bool FilterDraftRestore(in Message message)
    {
        // A second SC_RESTORE is redundant and can undo the maximized state.
        // Coalesce posted requests for this switch, never sent caption commands.
        if (restoredDraftActivation == IntPtr.Zero) return false;
        // A new input action ends the switch. Releasing Alt does not.
        const int keyDown = 0x0100, systemKeyDown = 0x0104, pointerDown = 0x0246;
        const int mouseDown = 0x0201, horizontalWheel = 0x020E;
        const int captionDown = 0x00A1, captionLastButton = 0x00AD;
        if (message.Msg is keyDown or systemKeyDown or pointerDown or
            (>= mouseDown and <= horizontalWheel) or (>= captionDown and <= captionLastButton))
        {
            restoredDraftActivation = IntPtr.Zero;
            return false;
        }
        return message.HWnd == restoredDraftActivation && message.LParam == IntPtr.Zero &&
            IsDraftRestoreCommand(message) && !IsIconic(message.HWnd);
    }

    internal void PlaceNewDraftWindow(TypingWindow source, Point? drop)
    {
        // A new window should be visible alongside the old one, even when the latter is maximized.
        Rectangle bounds = source.WindowState == FormWindowState.Normal ? source.Bounds : source.RestoreBounds;
        StartPosition = FormStartPosition.Manual;
        Location = drop ?? bounds.Location;
        draftWindowDrop = drop;
        if (!drop.HasValue) draftWindowOrigin = bounds;
        draftWindowPlacement = source.draftWindowPlacement is { } size ? size with { Maximized = false } : null;
    }

    private static Rectangle DraftWindowAtDrop(Point point, Size size, int dpi)
    {
        Rectangle area = Screen.FromPoint(point).WorkingArea;
        int width = Math.Min(size.Width, area.Width), height = Math.Min(size.Height, area.Height);
        // Keep the first tab close to the pointer and the title bar reachable on the drop monitor.
        int x = Math.Clamp(point.X - ScaleDraftWindowLength(68, dpi, 96), area.Left, area.Right - width);
        int y = Math.Clamp(point.Y - ScaleDraftWindowLength(52, dpi, 96), area.Top, area.Bottom - height);
        return new Rectangle(x, y, width, height);
    }

    internal void RestoreDraftWindowIfMinimized()
    {
        if (IsHandleCreated && IsIconic(Handle)) SendDraftSystemCommand(SystemRestore);
    }

    private void ApplyDraftWindowPlacement()
    {
        bool maximize = draftWindowPlacement?.Maximized == true;
        Rectangle work = (draftWindowDrop is { } drop ? Screen.FromPoint(drop) :
            draftWindowOrigin is { } origin ? Screen.FromRectangle(origin) : Screen.FromControl(this)).WorkingArea;
        if (work.Width <= 0 || work.Height <= 0) return;
        var minimum = new Size(Math.Min(MinimumSize.Width, work.Width), Math.Min(MinimumSize.Height, work.Height));
        Size preferred = ChooseDraftWindowSize(work.Size, minimum, draftWindowPlacement, DeviceDpi);
        if (MinimumSize != minimum) MinimumSize = minimum;
        StartPosition = FormStartPosition.Manual;
        WindowState = FormWindowState.Normal;
        int x = work.X + (work.Width - preferred.Width) / 2;
        int y = work.Y + (work.Height - preferred.Height) / 2;
        if (draftWindowOrigin is { } previous)
        {
            int offset = ScaleDraftWindowLength(28, DeviceDpi, 96);
            x = Math.Clamp(previous.X + offset, work.Left, work.Right - preferred.Width);
            y = Math.Clamp(previous.Y + offset, work.Top, work.Bottom - preferred.Height);
            if (x == previous.X && y == previous.Y) { x = work.Left; y = work.Top; }
            draftWindowOrigin = null;
        }
        Bounds = draftWindowDrop is { } point ? DraftWindowAtDrop(point, preferred, DeviceDpi) :
            new Rectangle(x, y, preferred.Width, preferred.Height);
        draftWindowDrop = null;
        draftWindowPlacementInitialized = true;
        CaptureDraftWindowPlacement();
        if (maximize) WindowState = FormWindowState.Maximized;
    }

    private void CaptureDraftWindowPlacement()
    {
        if (!draftWindowPlacementInitialized || WindowState == FormWindowState.Minimized) return;
        if (WindowState == FormWindowState.Maximized)
        {
            draftWindowPlacement = draftWindowPlacement with { Maximized = true };
            return;
        }
        draftWindowPlacement = new(ScaleDraftWindowLength(Width, 96, DeviceDpi),
            ScaleDraftWindowLength(Height, 96, DeviceDpi), false);
    }

    private static Size ChooseDraftWindowSize(Size work, Size minimum, DraftWindowPlacement placement, int dpi)
    {
        if (placement is { Width: > 0, Height: > 0 })
            return new Size(Math.Clamp(ScaleDraftWindowLength(placement.Width, dpi, 96), minimum.Width, work.Width),
                Math.Clamp(ScaleDraftWindowLength(placement.Height, dpi, 96), minimum.Height, work.Height));

        return new Size(DefaultLength(work.Width, minimum.Width, 1120, 0.74),
            DefaultLength(work.Height, minimum.Height, 740, 0.80));

        int DefaultLength(int available, int min, int logicalDefault, double fraction)
        {
            int margin = Math.Min(ScaleDraftWindowLength(24, dpi, 96), available / 12);
            int target = Math.Max(ScaleDraftWindowLength(logicalDefault, dpi, 96), (int)Math.Round(available * fraction));
            return Math.Clamp(target, min, Math.Max(min, available - margin));
        }
    }

    private static int ScaleDraftWindowLength(int value, int targetDpi, int sourceDpi) =>
        (int)Math.Clamp(Math.Round(value * (double)targetDpi / sourceDpi), 1, int.MaxValue);

    private async Task VerifyDraftActivationAsync(Action<bool, string> require, Func<Func<bool>, Task> waitUntil)
    {
        bool enabled = Enabled;
        FormWindowState original = WindowState;
        using var other = new Form { ShowInTaskbar = false };
        try
        {
            Enabled = true;
            other.Show();
            foreach (bool maximized in new[] { false, true })
            {
                WindowState = maximized ? FormWindowState.Maximized : FormWindowState.Normal;
                SelectTestWindow(this);
                editor.Focus();
                SelectTestWindow(other);
                SelectTestWindow(this);
                require(pendingDraftActivation == IntPtr.Zero && !IsIconic(Handle) && IsZoomed(Handle) == maximized,
                    "未最小化时切窗不应请求还原或改变窗口大小");
                int caret = editor.SelectionStart;
                foreach (char key in "wo") require(DispatchEditorCharacter(key), "切窗前未进入组字状态");
                string preedit = preeditText;
                RunDraftCaptionCommand(CaptionMinimize);
                SelectTestWindow(other);
                require(IsIconic(Handle) && !popup.IsShowing, "最小化后候选框仍可见");
                // Activate without issuing the usual shell restore command.
                SelectTestWindow(this);
                await waitUntil(() => !IsIconic(Handle) && editor.Focused && popup.IsShowing);
                require(!IsIconic(Handle) && IsZoomed(Handle) == maximized && editor.Focused,
                    "最小化后仅收到激活消息时未恢复原窗口或正文焦点");
                require(DeliverQueuedRestore() && IsZoomed(Handle) == maximized, "迟到的切窗还原命令重复改变窗口状态");
                require(lab.Input() == "wo" && preeditText == preedit && popup.IsShowing &&
                    editor.SelectionStart == caret, "还原窗口后丢失组字、候选框或光标位置");
                CancelComposition();
            }

            RunDraftCaptionCommand(CaptionMaximize);
            require(!IsZoomed(Handle) && !IsIconic(Handle), "切窗后标题栏还原操作被拦截");
            RunDraftCaptionCommand(CaptionMaximize);
            RunDraftCaptionCommand(CaptionMinimize);
            SelectTestWindow(other);
            SelectTestWindow(this);
            bool firstIgnored = DeliverQueuedRestore();
            bool duplicateIgnored = DeliverQueuedRestore();
            require(!firstIgnored && duplicateIgnored && IsZoomed(Handle) && !IsIconic(Handle) &&
                pendingDraftActivation == IntPtr.Zero,
                "正常还原后再次收到切窗消息时退出了最大化");
            var press = Message.Create(editor.Handle, 0x0100, (IntPtr)Keys.Left, IntPtr.Zero);
            Application.FilterMessage(ref press);
            require(!DeliverQueuedRestore() && !IsZoomed(Handle) && !IsIconic(Handle), "新操作后的正常还原命令被拦截");

            RunDraftCaptionCommand(CaptionMinimize);
            SelectTestWindow(other);
            SelectTestWindow(this);
            SelectTestWindow(other);
            await Task.Delay(140);
            require(IsIconic(Handle) && GetActiveWindow() == other.Handle, "切走后最小化窗口抢回了焦点");
            SelectTestWindow(this);
            RestoreDraftWindowIfMinimized();
            RunDraftCaptionCommand(CaptionMinimize);
            await Task.Delay(140);
            require(IsIconic(Handle), "之前的激活请求撤销了后来的最小化操作");
        }
        finally
        {
            CancelComposition();
            RestoreDraftWindowIfMinimized();
            WindowState = original;
            other.Close();
            SelectTestWindow(this);
            editor.Focus();
            Enabled = enabled;
        }

        // Keep the smoke test on its own UI thread. Requesting the desktop
        // foreground can fail before a minimized window even receives WM_ACTIVATE.
        [DllImport("user32.dll")]
        static extern IntPtr SetActiveWindow(IntPtr window);

        void SelectTestWindow(Form target)
        {
            SetActiveWindow(target.Handle);
            require(GetActiveWindow() == target.Handle, "切窗测试未能激活目标窗口");
        }

        bool DeliverQueuedRestore()
        {
            var restore = Message.Create(Handle, SystemCommandMessage, (IntPtr)SystemRestore, IntPtr.Zero);
            if (Application.FilterMessage(ref restore)) return true;
            WndProc(ref restore);
            return false;
        }
    }

    private void VerifyDraftWindowPlacement(Action<bool, string> require)
    {
        var minimum = new Size(620, 390);
        var work = new Size(1920, 1040);
        var defaultSize = ChooseDraftWindowSize(work, minimum, null, 96);
        require(defaultSize.Width > 990 && defaultSize.Height > 670 && defaultSize.Width < work.Width &&
            defaultSize.Height < work.Height, "首次启动的窗口没有随工作区放大");
        var saved = new DraftWindowPlacement(1200, 760, false);
        require(ChooseDraftWindowSize(new Size(2560, 1440), minimum, saved, 144) == new Size(1800, 1140) &&
            ChooseDraftWindowSize(new Size(1280, 720), minimum, saved, 144) == new Size(1280, 720),
            "窗口尺寸未随 DPI 换算或未限制在较小工作区内");
        if (!draftWindowPlacementInitialized || draftPreferencesPath == null) return;

        Rectangle originalBounds = Bounds;
        FormWindowState originalState = WindowState;
        try
        {
            WindowState = FormWindowState.Normal;
            Size = new Size(Math.Max(MinimumSize.Width, Width - 58), Math.Max(MinimumSize.Height, Height - 41));
            Size normal = Size;
            FinishDraftLayoutSave();
            DraftWindowPlacement stored = ReadPlacement();
            require(stored is { Maximized: false } && stored == draftWindowPlacement,
                "仅调整窗口后关闭时没有保存普通尺寸");

            WindowState = FormWindowState.Maximized;
            WindowState = FormWindowState.Minimized;
            FinishDraftLayoutSave();
            DraftWindowPlacement maximized = ReadPlacement();
            require(maximized == stored with { Maximized = true }, "从最小化关闭时丢失此前的最大化或还原大小");

            WindowState = FormWindowState.Normal;
            draftWindowPlacement = maximized;
            ApplyDraftWindowPlacement();
            require(WindowState == FormWindowState.Maximized && IsZoomed(Handle), "重开未恢复最大化状态");
            WindowState = FormWindowState.Normal;
            require(Math.Abs(Size.Width - normal.Width) <= 1 && Math.Abs(Size.Height - normal.Height) <= 1,
                "重开并还原后未保留普通窗口大小");
        }
        finally
        {
            WindowState = FormWindowState.Normal;
            Bounds = originalBounds;
            WindowState = originalState;
            FinishDraftLayoutSave();
        }

        DraftWindowPlacement ReadPlacement() =>
            JsonSerializer.Deserialize<DraftPreferences>(File.ReadAllText(draftPreferencesPath))?.WindowPlacement;
    }
}
