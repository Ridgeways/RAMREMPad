using System;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed record DraftWindowPlacement(int Width, int Height, bool Maximized);
    private DraftWindowPlacement draftWindowPlacement;
    private DraftWindowPlacement savedDraftWindowPlacement;
    private bool draftWindowPlacementInitialized;
    private Rectangle? draftWindowOrigin;

    internal void PlaceNewDraftWindow(TypingWindow source)
    {
        // A new window should be visible alongside the old one, even when the latter is maximized.
        Rectangle bounds = source.WindowState == FormWindowState.Normal ? source.Bounds : source.RestoreBounds;
        StartPosition = FormStartPosition.Manual;
        Location = bounds.Location;
        draftWindowOrigin = bounds;
        draftWindowPlacement = source.draftWindowPlacement is { } size ? size with { Maximized = false } : null;
    }

    internal void RestoreDraftWindowIfMinimized()
    {
        if (WindowState == FormWindowState.Minimized) SendDraftSystemCommand(SystemRestore);
    }

    private void ApplyDraftWindowPlacement()
    {
        bool maximize = draftWindowPlacement?.Maximized == true;
        Rectangle work = (draftWindowOrigin is { } origin ? Screen.FromRectangle(origin) : Screen.FromControl(this)).WorkingArea;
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
        Bounds = new Rectangle(x, y, preferred.Width, preferred.Height);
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
