using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private async Task VerifyDraftFileDrop(Action<bool, string> require)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"RAMREMPad-拖放验收-{Guid.NewGuid():N}");
        string markdown = Path.Combine(directory, "笔记.md");
        string plain = Path.Combine(directory, "第二项.TXT");
        string unsupported = Path.Combine(directory, "示例.png");
        Directory.CreateDirectory(directory);
        DraftTab original = activeDraftTab;
        int originalCount = draftTabs.Count;
        string originalText = DraftEditor.DocumentText;
        bool originalCanUndo = DraftEditor.CanUndo;
        try
        {
            File.WriteAllText(markdown, "# 拖入笔记\n\n正文");
            File.WriteAllText(plain, "第二个拖入的文件");
            File.WriteAllText(unsupported, "扩展名不支持");
            using var drag = new DraftNativeDropData(directory, markdown, unsupported, plain, markdown);
            using var invalid = new DraftNativeDropData(directory, unsupported);

            require(DraftNativeDropTarget.RegisteredOn(DraftEditor) == IntPtr.Zero, "RichEdit 仍注册了原生 OLE 文件嵌入目标");
            var editorTarget = new DraftNativeDropTarget(DraftEditor);
            var toolbarTarget = new DraftNativeDropTarget(draftChrome.FileCommandsHost);
            require(editorTarget.Enter(drag) == DragDropEffects.Copy &&
                draftFileDropOverlay?.Visible == true && !draftFileDropOverlay.Enabled &&
                draftFileDropOverlay.Title == "松开打开文件", "拖入正文时没有显示可打开文件的浮层");
            editorTarget.Leave();
            require(toolbarTarget.Enter(drag) == DragDropEffects.Copy, "文件工具栏不能接受原生文件拖放");
            await Task.Delay(90);
            require(draftFileDropOverlay.Visible, "在编辑区与工具栏之间移动时浮层消失");
            toolbarTarget.Leave();
            await Task.Delay(90);
            require(!draftFileDropOverlay.Visible, "拖离或取消后浮层未关闭");

            require(editorTarget.Enter(invalid) == DragDropEffects.None && draftFileDropOverlay.Visible &&
                draftFileDropOverlay.Title == "不支持此文件格式", "未显示文件格式反馈");
            editorTarget.Leave();
            require(editorTarget.Enter(drag) == DragDropEffects.Copy && editorTarget.Drop(drag) == DragDropEffects.Copy &&
                !draftFileDropOverlay.Visible, "松开文件后没有交给应用打开或撤掉浮层");
            await DrainFileDrop();
            DraftTab markdownTab = DraftTabForPath(markdown);
            DraftTab plainTab = DraftTabForPath(plain);
            require(draftTabs.Count == originalCount + 2 && activeDraftTab == plainTab &&
                markdownTab?.Document.DocumentText == "# 拖入笔记\n\n正文" && DraftEditor.DocumentText == "第二个拖入的文件",
                "拖放未按顺序打开并去重两个文件");
            require(DraftNativeDropTarget.EmbeddedObjects(original.Document) == 0, "原标签页被嵌入 OLE 对象");
            require(original.Document.DocumentText == originalText && original.Document.CanUndo == originalCanUndo,
                "拖放改变了原标签页的正文或撤销记录");

            using var openedFile = new DraftNativeDropData(directory, markdown);
            var newEditor = new DraftNativeDropTarget(DraftEditor);
            require(DraftNativeDropTarget.RegisteredOn(DraftEditor) == IntPtr.Zero &&
                newEditor.Enter(openedFile) == DragDropEffects.Copy && newEditor.Drop(openedFile) == DragDropEffects.Copy,
                "新标签页没有把文件拖放留给宿主");
            await DrainFileDrop();
            require(activeDraftTab == markdownTab && draftTabs.Count == originalCount + 2,
                "拖放已打开文件没有切换到原标签页");
        }
        finally
        {
            HideDraftFileDropOverlay();
            foreach (string path in new[] { markdown, plain, unsupported })
            {
                if (DraftTabForPath(path) is { } opened)
                {
                    ActivateDraftTab(opened);
                    CloseDraftTab(opened);
                }
                File.Delete(path);
            }
            Directory.Delete(directory);
        }

        Task DrainFileDrop()
        {
            var done = new TaskCompletionSource();
            BeginInvoke((Action)(() => done.SetResult()));
            return done.Task;
        }
    }

    private sealed class DraftNativeDropData : IDisposable
    {
        private static readonly Guid DataObjectId = new("0000010e-0000-0000-c000-000000000046");

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ILCreateFromPath(string path);

        [DllImport("shell32.dll")]
        private static extern IntPtr ILFindLastID(IntPtr list);

        [DllImport("shell32.dll")]
        private static extern int SHCreateDataObject(IntPtr parent, uint count, IntPtr[] children, IntPtr inner,
            in Guid id, out IntPtr data);

        internal IntPtr Pointer { get; private set; }

        internal DraftNativeDropData(string directory, params string[] files)
        {
            IntPtr parent = ILCreateFromPath(directory);
            IntPtr[] items = files.Select(ILCreateFromPath).ToArray();
            try
            {
                if (parent == IntPtr.Zero || items.Contains(IntPtr.Zero)) throw new IOException("无法取得测试文件的 Shell 标识");
                Marshal.ThrowExceptionForHR(SHCreateDataObject(parent, (uint)items.Length,
                    items.Select(ILFindLastID).ToArray(), IntPtr.Zero, in DataObjectId, out IntPtr data));
                Pointer = data;
            }
            finally
            {
                foreach (IntPtr item in items) Marshal.FreeCoTaskMem(item);
                Marshal.FreeCoTaskMem(parent);
            }
        }

        public void Dispose()
        {
            if (Pointer == IntPtr.Zero) return;
            Marshal.Release(Pointer);
            Pointer = IntPtr.Zero;
        }
    }

    private sealed class DraftNativeDropTarget
    {
        // IUnknown occupies slots 0–2 on both interfaces.
        private const int DragEnterSlot = 3, DragLeaveSlot = 5, DropSlot = 6;
        private const int RichEditGetOle = 0x043c, RichEditObjectCountSlot = 4;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetProp(IntPtr window, string name);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr parameter, out IntPtr value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FileDrag(IntPtr target, IntPtr data, uint keys, Point point, ref DragDropEffects effect);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int NoArguments(IntPtr target);

        private readonly IntPtr target;
        private readonly Point screen;

        internal DraftNativeDropTarget(Control over)
        {
            screen = over.PointToScreen(new Point(10, 10));
            for (Control control = over; control != null; control = control.Parent)
            {
                target = RegisteredOn(control);
                if (target != IntPtr.Zero) return;
            }
            throw new InvalidOperationException("没有原生文件拖放目标");
        }

        internal static IntPtr RegisteredOn(Control control) => GetProp(control.Handle, "OleDropTargetInterface");

        internal DragDropEffects Enter(DraftNativeDropData data) => Drag(DragEnterSlot, data, keys: 1);
        internal DragDropEffects Drop(DraftNativeDropData data) => Drag(DropSlot, data, keys: 0);
        internal void Leave() => Marshal.ThrowExceptionForHR(Method<NoArguments>(target, DragLeaveSlot)(target));

        internal static int EmbeddedObjects(TrialDocumentEditor editor)
        {
            SendMessage(editor.Handle, RichEditGetOle, IntPtr.Zero, out IntPtr richEdit);
            if (richEdit == IntPtr.Zero) throw new InvalidOperationException("无法检查 RichEdit 嵌入对象");
            try { return Method<NoArguments>(richEdit, RichEditObjectCountSlot)(richEdit); }
            finally { Marshal.Release(richEdit); }
        }

        private DragDropEffects Drag(int slot, DraftNativeDropData data, uint keys)
        {
            DragDropEffects effect = DragDropEffects.Copy | DragDropEffects.Move;
            Marshal.ThrowExceptionForHR(Method<FileDrag>(target, slot)(target, data.Pointer, keys, screen, ref effect));
            return effect;
        }

        private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
    }
}
