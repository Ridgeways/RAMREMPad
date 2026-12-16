using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class DraftToolTip : ToolTip
{
    private const string TooltipClass = "RAMREMPad.ToolTip";
    private const int ClassGlobal = 0x00004000, ClassDropShadow = 0x00020000;
    private static readonly Lazy<bool> Registered = new(RegisterTooltipClass);

    public DraftToolTip()
    {
        // Keep native timing, text measurement and screen placement. Read the
        // palette on every draw so existing hints follow live theme changes.
        OwnerDraw = true;
        Draw += (_, e) =>
        {
            var theme = DraftPalette.Current;
            bool contrast = SystemInformation.HighContrast;
            var ink = contrast ? SystemColors.InfoText : theme.Ink;
            e.Graphics.Clear(contrast ? SystemColors.Info : theme.PopupPaper);
            ControlPaint.DrawBorder(e.Graphics, e.Bounds, contrast ? ink : theme.PopupEdge, ButtonBorderStyle.Solid);
            var bounds = Rectangle.Inflate(e.Bounds, -2, -2);
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak;
            var size = TextRenderer.MeasureText(e.Graphics, e.ToolTipText, e.Font, bounds.Size, flags);
            bounds.Offset(Math.Max(0, (bounds.Width - size.Width) / 2), Math.Max(0, (bounds.Height - size.Height) / 2));
            TextRenderer.DrawText(e.Graphics, e.ToolTipText, e.Font, bounds, ink, flags);
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            if (Registered.Value) parameters.ClassName = TooltipClass;
            return parameters;
        }
    }

    private static bool RegisterTooltipClass()
    {
        var windowClass = new WindowClass { Size = Marshal.SizeOf<WindowClass>() };
        if (!GetClassInfoEx(IntPtr.Zero, "tooltips_class32", ref windowClass)) return false;

        // Use the Windows tooltip procedure without changing the shared system class.
        // Register it for this process so WinForms can look it up by name.
        windowClass.Style = (windowClass.Style & ~ClassDropShadow) | ClassGlobal;
        windowClass.Instance = GetModuleHandle(null);
        windowClass.Name = Marshal.StringToHGlobalUni(TooltipClass);
        try { return RegisterClassEx(ref windowClass) != 0; }
        finally { Marshal.FreeHGlobal(windowClass.Name); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        internal int Size, Style;
        internal IntPtr Procedure;
        internal int ClassExtra, WindowExtra;
        internal IntPtr Instance, Icon, Cursor, Background, Menu, Name, SmallIcon;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClassInfoEx(IntPtr instance, string name, ref WindowClass result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WindowClass windowClass);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string module);
}
