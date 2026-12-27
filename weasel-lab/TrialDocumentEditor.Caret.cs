using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed partial class TrialDocumentEditor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct EditorThreadInfo
    {
        internal int Size, Flags;
        internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal NativeRectangle Bounds;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref EditorThreadInfo info);

    private Timer caretTimer;
    private bool caretOn;
    private Rectangle paintedCaret;
    internal Rectangle PaintedCaret => paintedCaret;

    // A double click can select only RichEdit's trailing paragraph mark.
    // SelectionLength excludes it, but the native caret then spans the
    // selection edge, not an insertion point.
    private bool HasNativeSelection()
    {
        const int EmSelectionType = 0x0442;
        return SendMessage(Handle, EmSelectionType, IntPtr.Zero, IntPtr.Zero) != IntPtr.Zero;
    }

    // RichEdit remains responsible for the insertion point, including wrap
    // affinity, IME anchoring, zoom and line metrics. Only replace its XOR
    // pixels, which can be partly erased by a clipped blit or an overlay.
    private Rectangle EditorCaretBounds()
    {
        if (Disposing || !IsHandleCreated || !Focused || !Visible || formatting) return Rectangle.Empty;
        var info = new EditorThreadInfo { Size = Marshal.SizeOf<EditorThreadInfo>() };
        if (!GetGUIThreadInfo(GetCurrentThreadId(), ref info) || info.Caret != Handle)
            return Rectangle.Empty;
        // RichEdit can recreate the system caret after a format or zoom.
        // HideCaret is counted, so only hide a newly visible native caret.
        const int GuiCaretBlinking = 1;
        if ((info.Flags & GuiCaretBlinking) != 0 && !HideCaret(Handle)) return Rectangle.Empty;
        if (zoomPreview || WritingWheelActive || HasNativeSelection()) return Rectangle.Empty;
        var r = info.Bounds;
        return Rectangle.Intersect(ClientRectangle, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
    }

    private void ClearPaintedCaret()
    {
        if (paintedCaret.IsEmpty) return;
        Rectangle old = paintedCaret;
        paintedCaret = Rectangle.Empty;
        if (IsHandleCreated && !Disposing) Invalidate(old);
    }

    private void StopCaretBlink()
    {
        caretTimer?.Stop();
        caretOn = false;
        ClearPaintedCaret();
    }

    private void RestartCaretBlink()
    {
        StopCaretBlink();
        if (Disposing || !IsHandleCreated || !Focused || !Visible || HasNativeSelection()) return;
        caretOn = true;
        int interval = SystemInformation.CaretBlinkTime;
        if (interval > 0)
        {
            if (caretTimer == null)
            {
                caretTimer = new Timer();
                caretTimer.Tick += BlinkEditorCaret;
            }
            caretTimer.Interval = interval;
            caretTimer.Start();
        }
        var bounds = EditorCaretBounds();
        if (!bounds.IsEmpty) Invalidate(bounds);
    }

    private void BlinkEditorCaret(object sender, EventArgs e)
    {
        if (!Focused || !Visible || Disposing)
        {
            StopCaretBlink();
            return;
        }
        if (formatting || zoomPreview || WritingWheelActive) return;
        caretOn = !caretOn;
        if (caretOn) PaintEditorCaret();
        else ClearPaintedCaret();
    }

    // Never bake the insertion point into WM_PRINTCLIENT or the scroll cache.
    private void PaintEditorCaret()
    {
        Rectangle bounds = EditorCaretBounds();
        if (paintedCaret != bounds) ClearPaintedCaret();
        if (!caretOn || bounds.IsEmpty) return;
        using var graphics = Graphics.FromHwnd(Handle);
        using var brush = new SolidBrush(Ink);
        graphics.FillRectangle(brush, bounds);
        paintedCaret = bounds;
    }
}
