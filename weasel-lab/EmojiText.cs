using System;
using System.Drawing;
using System.Runtime.InteropServices;

internal static class EmojiText
{
    internal const string FontFamily = "Segoe UI Emoji";

    private const int CreateTextFormatSlot = 15;
    private const int CreateTextLayoutSlot = 18;
    private const int SetTextAlignmentSlot = 3;
    private const int SetParagraphAlignmentSlot = 4;
    private const int SetWordWrappingSlot = 5;
    private const int GetMetricsSlot = 60;
    private const int GetOverhangMetricsSlot = 61;
    private const int CreateDcRenderTargetSlot = 16;
    private const int CreateSolidColorBrushSlot = 8;
    private const int DrawTextLayoutSlot = 28;
    private const int ClearSlot = 47;
    private const int BeginDrawSlot = 48;
    private const int EndDrawSlot = 49;
    private const int BindDcSlot = 57;

    private static readonly Lazy<(IntPtr Write, IntPtr Draw)> Factories = new(CreateFactories);

    [StructLayout(LayoutKind.Sequential)]
    private struct TargetProperties
    {
        public int Type, PixelFormat, AlphaMode;
        public float DpiX, DpiY;
        public int Usage, MinimumLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBounds
    {
        public int Left, Top, Right, Bottom;
        public NativeBounds(Rectangle bounds) => (Left, Top, Right, Bottom) = (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeColor
    {
        public float Red, Green, Blue, Alpha;
        public NativeColor(Color color) => (Red, Green, Blue, Alpha) = (color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextOrigin { public float X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Overhang { public float Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextMetrics
    {
        public float Left, Top, Width, WidthWithWhitespace, Height, LayoutWidth, LayoutHeight;
        public int Depth, Lines;
    }

    [DllImport("dwrite.dll", ExactSpelling = true)]
    private static extern int DWriteCreateFactory(int type, in Guid id, out IntPtr factory);

    [DllImport("d2d1.dll", ExactSpelling = true)]
    private static extern int D2D1CreateFactory(int type, in Guid id, IntPtr options, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int CreateTextFormat(IntPtr factory, string family, IntPtr collection, int weight,
        int style, int stretch, float size, string locale, out IntPtr format);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int CreateTextLayout(IntPtr factory, string text, int length, IntPtr format,
        float width, float height, out IntPtr layout);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetTextOption(IntPtr format, int option);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetMetrics(IntPtr layout, out TextMetrics metrics);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetOverhangMetrics(IntPtr layout, out Overhang metrics);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateDcRenderTarget(IntPtr factory, in TargetProperties properties, out IntPtr target);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int BindDc(IntPtr target, IntPtr dc, in NativeBounds bounds);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateSolidColorBrush(IntPtr target, in NativeColor color, IntPtr properties, out IntPtr brush);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void BeginDraw(IntPtr target);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void ClearTarget(IntPtr target, in NativeColor color);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DrawTextLayout(IntPtr target, TextOrigin origin, IntPtr layout, IntPtr brush, int options);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EndDraw(IntPtr target, IntPtr tag1, IntPtr tag2);

    internal static bool HasEmoji(ReadOnlySpan<char> text)
    {
        for (int index = 0; index < text.Length; index++)
        {
            int code = text[index];
            if (code is 0xfe0f or 0x20e3) return true;
            if (code is >= 0xd83c and <= 0xd83e && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                code = char.ConvertToUtf32(text[index], text[index + 1]);
                index++;
            }
            else if (code is < 0x231a or > 0x2b55) continue;
            if (index + 1 < text.Length && text[index + 1] == '\ufe0e') continue;
            // Unicode Emoji_Presentation below the pictograph blocks. Many IME
            // candidates (including the red dragon tile) arrive without VS16.
            if (code is 0x231a or 0x231b or >= 0x23e9 and <= 0x23ec or 0x23f0 or 0x23f3
                or 0x25fd or 0x25fe or 0x2614 or 0x2615 or >= 0x2648 and <= 0x2653
                or 0x267f or 0x2693 or 0x26a1 or 0x26aa or 0x26ab or 0x26bd or 0x26be
                or 0x26c4 or 0x26c5 or 0x26ce or 0x26d4 or 0x26ea or 0x26f2 or 0x26f3
                or 0x26f5 or 0x26fa or 0x26fd or 0x2705 or 0x270a or 0x270b or 0x2728
                or 0x274c or 0x274e or >= 0x2753 and <= 0x2755 or 0x2757 or >= 0x2795 and <= 0x2797
                or 0x27b0 or 0x27bf or 0x2b1b or 0x2b1c or 0x2b50 or 0x2b55
                or 0x1f004 or 0x1f0cf or 0x1f18e or >= 0x1f191 and <= 0x1f19a
                or >= 0x1f1e6 and <= 0x1f1ff or 0x1f201 or 0x1f21a or 0x1f22f
                or >= 0x1f232 and <= 0x1f236 or >= 0x1f238 and <= 0x1f23a or 0x1f250 or 0x1f251
                or >= 0x1f300 and <= 0x1faff) return true;
        }
        return false;
    }

    internal static bool TryMeasure(Graphics graphics, string text, Font font, int width, bool wrap, out SizeF size)
    {
        size = default;
        if (!HasEmoji(text) || !TryLayout(text, PixelSize(graphics, font), width, 100_000, wrap, out var layout))
            return false;
        try
        {
            if (Method<GetMetrics>(layout, GetMetricsSlot)(layout, out var metrics) < 0) return false;
            size = new SizeF(metrics.WidthWithWhitespace, metrics.Height);
            return true;
        }
        finally { Marshal.Release(layout); }
    }

    internal static bool TryDraw(Graphics graphics, string text, Font font, Color color, Rectangle bounds, bool wrap,
        bool fit = false, Color? paper = null)
    {
        float size = PixelSize(graphics, font);
        if (bounds.Width <= 1 || bounds.Height <= 1 || !HasEmoji(text) ||
            !TryLayout(text, size, bounds.Width, bounds.Height, wrap, out var layout, center: fit)) return false;
        IntPtr target = IntPtr.Zero, brush = IntPtr.Zero, dc = IntPtr.Zero;
        try
        {
            if (fit && Method<GetOverhangMetrics>(layout, GetOverhangMetricsSlot)(layout, out var ink) >= 0)
            {
                // A centered tile can have a narrow visible glyph and wide bearings.
                // Fit the ink, not the font's full advance, into the RichEdit cell.
                float width = bounds.Width + 2 * Math.Max(0, Math.Max(ink.Left, ink.Right));
                float height = bounds.Height + 2 * Math.Max(0, Math.Max(ink.Top, ink.Bottom));
                float scale = Math.Min(bounds.Width / width, bounds.Height / height);
                if (scale < 1)
                {
                    Marshal.Release(layout);
                    if (!TryLayout(text, size * scale, bounds.Width, bounds.Height, wrap, out layout, center: true))
                        return false;
                }
            }
            var draw = Factories.Value.Draw;
            var properties = new TargetProperties
            {
                PixelFormat = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
                AlphaMode = 3, // D2D1_ALPHA_MODE_IGNORE
                DpiX = 96, DpiY = 96
            };
            if (Method<CreateDcRenderTarget>(draw, CreateDcRenderTargetSlot)(draw, properties, out target) < 0) return false;
            dc = graphics.GetHdc();
            if (Method<BindDc>(target, BindDcSlot)(target, dc, new NativeBounds(bounds)) < 0 ||
                Method<CreateSolidColorBrush>(target, CreateSolidColorBrushSlot)(target, new NativeColor(color), IntPtr.Zero, out brush) < 0)
                return false;
            Method<BeginDraw>(target, BeginDrawSlot)(target);
            // GetHdc on a GDI+ bitmap can return a write-only scratch surface.
            // Blend antialiased edges against the actual editor cell in Direct2D.
            if (paper is Color background)
                Method<ClearTarget>(target, ClearSlot)(target, new NativeColor(background));
            const int clip = 2, enableColorFont = 4;
            Method<DrawTextLayout>(target, DrawTextLayoutSlot)(target, default, layout, brush, clip | enableColorFont);
            return Method<EndDraw>(target, EndDrawSlot)(target, IntPtr.Zero, IntPtr.Zero) >= 0;
        }
        finally
        {
            if (dc != IntPtr.Zero) graphics.ReleaseHdc(dc);
            if (brush != IntPtr.Zero) Marshal.Release(brush);
            if (target != IntPtr.Zero) Marshal.Release(target);
            if (layout != IntPtr.Zero) Marshal.Release(layout);
        }
    }

    private static bool TryLayout(string text, float fontSize, int width, int height, bool wrap, out IntPtr layout,
        bool center = false)
    {
        layout = IntPtr.Zero;
        var factories = Factories.Value;
        if (factories.Write == IntPtr.Zero || factories.Draw == IntPtr.Zero) return false;
        if (Method<CreateTextFormat>(factories.Write, CreateTextFormatSlot)(factories.Write, FontFamily, IntPtr.Zero,
            400, 0, 5, fontSize, "zh-CN", out var format) < 0) return false;
        try
        {
            const int noWrap = 1, verticallyCentered = 2;
            if (!wrap)
            {
                Method<SetTextOption>(format, SetWordWrappingSlot)(format, noWrap);
                Method<SetTextOption>(format, SetParagraphAlignmentSlot)(format, verticallyCentered);
            }
            if (center) Method<SetTextOption>(format, SetTextAlignmentSlot)(format, 2);
            return Method<CreateTextLayout>(factories.Write, CreateTextLayoutSlot)(factories.Write,
                text, text.Length, format, width, height, out layout) >= 0;
        }
        finally { Marshal.Release(format); }
    }

    private static float PixelSize(Graphics graphics, Font font) =>
        font.Unit == GraphicsUnit.Pixel ? font.Size : font.SizeInPoints * graphics.DpiY / 72f;

    private static (IntPtr Write, IntPtr Draw) CreateFactories()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 3)) return default;
        Guid writeFactory = new Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
        Guid drawFactory = new Guid("06152247-6f50-465a-9245-118bfd3b6007");
        if (DWriteCreateFactory(0, writeFactory, out var write) < 0) return default;
        if (D2D1CreateFactory(1, drawFactory, IntPtr.Zero, out var draw) >= 0) return (write, draw);
        Marshal.Release(write);
        return default;
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
}
