using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private async Task VerifyDraftImages(Action<bool, string> require, Func<Keys, bool> press, Func<string> copied)
    {
        var read = draftPasteData;
        var decode = draftDecoder;
        using var bitmap = new Bitmap(180, 96);
        var ink = Color.FromArgb(198, 54, 107);
        using (var paint = Graphics.FromImage(bitmap)) paint.Clear(ink);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        var data = new DataObject();
        data.SetData("PNG", false, stream);
        try
        {
            draftPasteData = () => data;
            var editor = DraftEditor;
            editor.DocumentText = "前文后文";
            editor.SetSourceSelection(2, 0);
            require(press(Keys.Control | Keys.V), "未接收图片粘贴键");
            var lines = draft.Text.Split('\n');
            require(lines.Length == 3 && lines[0] == "前文" && lines[2] == "后文", "粘贴图片覆盖相邻文字");
            string full = draft.Text;
            bool managed = draftImages.TryPath(lines[1], out string id, out string path);
            require(managed && File.Exists(path) && draftImages.References(full).Single() == id &&
                File.Exists(activeDraftTab.RecoveryFile), "粘贴后未保存图片或未及时写入恢复草稿");
            require(press(Keys.Control | Keys.Shift | Keys.C) && copied() == $"前文\r\n{path}\r\n后文",
                "复制含图段落未保留文字和本机地址");
            int y = (editor.GetPositionFromSourceIndex(3).Y + editor.GetPositionFromSourceIndex(full.Length - 2).Y) / 2;
            int x = editor.ClientSize.Width / 2;
            using (var frame = editor.CaptureWritingFrame())
                require(frame.GetPixel(x, y).ToArgb() == ink.ToArgb(), "渲染视图没有居中显示本机图片");
            IntPtr click = (IntPtr)((y << 16) | x);
            SendDraftSmokeMessage(editor.Handle, 0x0201, (IntPtr)1, click);
            SendDraftSmokeMessage(editor.Handle, 0x0202, IntPtr.Zero, click);
            require(editor.SelectedText == lines[1] && press(Keys.Control | Keys.C) && copied() == path,
                "选中图片没有复制完整地址");
            SendDraftSmokeMessage(editor.Handle, 0x0100, (IntPtr)Keys.Delete, IntPtr.Zero);
            require(draft.Text == "前文\n后文", "删除图片破坏了相邻段落");
            editor.Undo();
            require(draft.Text == full && File.Exists(path), "撤销删除无法还原图片");
            editor.Redo();
            editor.SetSourceSelection(3, 0);
            data = new DataObject(DataFormats.Bitmap, bitmap);
            require(press(Keys.Shift | Keys.Insert) && draft.Text == full, "位图粘贴没有复用已保存的图片");
            ToggleDraftView();
            require(!editor.IsRendered && editor.DocumentText == full, "源码视图没有保留原图路径");
            editor.DocumentText = "";
            SendDraftSmokeMessage(editor.Handle, 0x0302, IntPtr.Zero, IntPtr.Zero);
            require(draft.Text == lines[1] + "\n", "源码粘贴没有复用同一图片");
            ToggleDraftView();
            editor.DocumentText = "";
            editor.ClearUndo();
            data = new DataObject(DataFormats.UnicodeText, "普通文字");
            require(!TryPasteDraftImages(), "纯文字粘贴错误进入图片处理");
            VerifyImageRetention(Path.GetDirectoryName(draftRecoveryDirectory), bitmap, require);

            string image = DraftImageText.Markdown("C:/images/" + new string('a', 300) + ".png");
            string source = "甲乙丙。\n" + image + "\n丁戊己。";
            editor.DocumentText = source;
            editor.SetSourceSelection(source.Length, 0);
            require(ContextBeforeCaret().Trim() == "丁戊己。" &&
                AutoBefore(source, source.Length, 1000, 150).Text.Trim() == "丁戊己。" &&
                TrialDraftSession.Around(source, 0, 4, 100, false).Trim() == "", "从中间切出了图片路径");
            ToggleDraftView();
            editor.SetSourceSelection(80, 0);
            require(ContextBeforeCaret() == "", "源码视图在图片地址内取到了路径片段");
            var sent = new List<TrialCloudRequest>();
            draftDecoder = (request, _) => { sent.Add(request); return Task.FromResult<string>(null); };
            RequestDraftReview((60, 20));
            require(sent.Count == 0, "局部图片地址被作为改句目标");
            RequestDraftReview((source.Length - 4, 4), fromCommit: true);
            require(sent.Count == 1 && sent[0].Text == "丁戊己。" && sent[0].Before.Trim() == "",
                "上屏并改句泄露了图片地址");
            sent.Clear();
            await ProofreadDraftSelectionAsync(activeDraftTab, 0, source.Length);
            require(sent.Count == 2 && sent[0].Text.Trim() == "甲乙丙。" && sent[1].Text.Trim() == "丁戊己。" &&
                sent.All(r => (r.Before + r.After).Trim() == ""), "跨图校对没有保留两侧正文或请求包含图片地址");
            require(TrialDraftSession.Around("甲![图](data:image/png;base64,QUJD)乙", 0, 1, 9, false) == "" &&
                TrialDraftSession.Around("甲![图](https://example.invalid/1.png)乙", 0, 1, 9, false) == "",
                "嵌入图片或远程地址没有被隔离");
            ToggleDraftView();
        }
        finally
        {
            draftPasteData = read;
            draftDecoder = decode;
            DraftEditor.DocumentText = "";
            DraftEditor.ClearUndo();
            CheckpointDrafts();
        }
    }

    private static void VerifyImageRetention(string root, Bitmap bitmap, Action<bool, string> require)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "图片 (测试) " + Guid.NewGuid().ToString("N"))).FullName;
        var library = new DraftImageLibrary(folder);
        string path = library.Save(bitmap);
        string source = DraftImageText.Markdown(path);
        string first = Path.Combine(folder, "一.md"), second = Path.Combine(folder, "二.md");
        library.Track(first, source + "\n" + source);
        library.Track(second, source);
        library.Track(first, "");
        library = new DraftImageLibrary(folder);
        var later = DateTimeOffset.UtcNow.AddDays(2);
        library.Clean(new(), later);
        require(File.Exists(path), "误清理另一篇已关闭笔记仍引用的图片");
        library.Track(second, source, reserveOnly: true);
        library.Track(second, "");
        library.Clean(new(), DateTimeOffset.UtcNow.AddHours(23));
        require(File.Exists(path), "未到清理时间就删除了图片");
        library.Clean(library.References(source).ToHashSet(), later);
        require(File.Exists(path), "清理忽略了恢复草稿和撤销历史");
        library.Clean(new(), later.AddDays(2));
        require(!File.Exists(path), "最后一处引用移除后未清理本机副本");
        path = library.Save(bitmap);
        File.WriteAllText(path, "内容已被外部替换");
        library.Clean(new(), later);
        require(File.Exists(path), "删除了已被外部替换的文件");
    }
}
