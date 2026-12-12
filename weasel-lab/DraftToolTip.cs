using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal sealed class DraftToolTip : ToolTip
{
    private const string TooltipClass = "RAMREMPad.ToolTip";
    private const int ClassGlobal = 0x00004000, ClassDropShadow = 0x00020000;
    private static readonly Lazy<bool> Registered = new(RegisterTooltipClass);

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

    // ToolStrip creates its own native provider. Keep its per-item hover events
    // and screen placement while directing the hints to an app-owned provider.
    internal static void UseForItems(ToolStrip strip)
    {
        if (!strip.ShowItemToolTips) return;
        strip.ShowItemToolTips = false;
        var tooltip = new DraftToolTip();
        ToolStripItem active = null;
        foreach (ToolStripItem item in strip.Items) Bind(item);
        strip.ItemAdded += (_, e) => Bind(e.Item);
        strip.ItemRemoved += (_, e) =>
        {
            if (active == e.Item) Hide();
            e.Item.MouseHover -= Show;
            e.Item.MouseLeave -= Leave;
        };
        strip.VisibleChanged += (_, _) => { if (!strip.Visible) Hide(); };
        strip.ItemClicked += (_, _) => Hide();
        strip.Disposed += (_, _) => tooltip.Dispose();

        void Bind(ToolStripItem item)
        {
            item.MouseHover += Show;
            item.MouseLeave += Leave;
        }

        void Show(object sender, EventArgs e)
        {
            var item = (ToolStripItem)sender;
            if (active == item || !strip.Visible || string.IsNullOrEmpty(item.ToolTipText) ||
                Cursor.Current is not { } cursor) return;
            Hide();
            active = item;
            Point screen = Cursor.Position;
            screen.Y = Math.Min(screen.Y + cursor.Size.Height - cursor.HotSpot.Y, Screen.FromPoint(screen).Bounds.Bottom - 1);
            tooltip.Show(item.ToolTipText, strip, strip.PointToClient(screen), tooltip.AutoPopDelay);
        }

        void Leave(object sender, EventArgs e)
        {
            if (active == sender) Hide();
        }

        void Hide()
        {
            if (active == null) return;
            active = null;
            if (strip.IsHandleCreated) tooltip.Hide(strip);
        }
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
