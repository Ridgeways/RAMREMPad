using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

internal enum DocumentAction { List = 100, Link, Pause, Resume, Read, Flush, Saved, Remove }
internal sealed record DocumentCommand(DocumentAction Action, Guid Id = default, string Program = null,
    string File = null, long Version = 0, bool Existing = false);
internal sealed record DocumentInfo(Guid Id, string Program, string File, bool Enabled, long Version,
    long Size, long Stamp, bool StorageError);
internal sealed record DocumentReply(DocumentInfo[] Items = null, string Text = null, int Trim = 0,
    string Folder = null, bool StorageError = false)
{
    // An open tab already has the saved file. Only its pending suffix travels
    // through the editor channel, never the full history on each keystroke.
    internal string ApplyTo(string disk)
    {
        if (Text == null || Trim < 0 || Trim > disk.Length) throw new IOException("文件末尾已变化。");
        if (Trim == 0 && Text.Length == 0) return disk;
        return string.Concat(disk.AsSpan(0, disk.Length - Trim), Text);
    }
}

// RAMREM is the single writer. A connection owns only a contiguous span that
// it actually inserted. No process name, path or text is accepted from the TIP.
internal sealed class ApplicationDocuments : IDisposable
{
    internal readonly record struct Position(int Offset, int Length)
    {
        internal static Position New => new(-1, 0);
        internal bool Valid => Offset == -1 ? Length == 0 :
            Offset is >= 0 and <= RunLimit && Length >= 0 && Length <= RunLimit - Offset;
    }
    internal sealed class Cursor
    {
        internal Guid Id;
        internal long Epoch, Run;
        internal ulong Context;
        internal nint Window;
        internal int Acknowledged;
        internal bool Suppressed;
        internal Guid Binding;
        internal string Program;
    }
    // A reply and its receipt share a value snapshot. Never mutate an
    // earlier reply, and do not allocate a target per key or commit.
    internal readonly record struct Target(Guid Id, long Epoch, long Run, int Start, int Removed,
        InputSurroundings Nearby, bool Suppressed = false)
    {
        internal bool Valid => Id != Guid.Empty;
    }
    private sealed class Document(ApplicationLink link, ApplicationDocumentFiles.Tail tail)
    {
        internal ApplicationLink Link = link;
        internal Guid Id => Link.Id;
        internal ApplicationDocumentFiles.Tail Disk = tail;
        // The cached disk string stays immutable. Only an actively edited
        // document needs a writable buffer, released after each save.
        private char[] pending;
        private int used;
        internal ReadOnlySpan<char> Text => pending == null ? (Disk?.Text).AsSpan() : pending.AsSpan(0, used);

        internal void Replace(int start, int count, string value)
        {
            int old = Text.Length;
            int size = checked(old - count + value.Length);
            if (pending == null || pending.Length < size)
            {
                var chars = new char[Math.Max(size, pending == null ? old + 512 : pending.Length * 2)];
                Text.CopyTo(chars);
                pending = chars;
            }
            if (start + count < old)
                pending.AsSpan(start + count, old - start - count).CopyTo(pending.AsSpan(start + value.Length));
            value.AsSpan().CopyTo(pending.AsSpan(start));
            used = size;
        }

        internal void Rebase(ApplicationDocumentFiles.Tail saved, string rest = null)
        {
            Disk = saved;
            pending = null;
            if (rest != null && rest != saved.Text)
                Replace(0, saved.Text.Length, rest);
        }
        internal bool Failed = link.Enabled && tail == null;
        internal bool AddedBreak;
        internal long Epoch, Version, Run, FirstPending, Due;
        internal int RunStart;
        internal DocumentInfo Info => new(Id, Link.Program, Link.File, Link.Enabled, Version,
            Disk?.Size ?? 0, Disk?.Stamp ?? 0, Failed);
    }
    internal const int RunLimit = 8192;
    internal const int IdleDelayMs = 60000, MaxDelayMs = 300000;
    private readonly object writer = new();
    private Timer timer;
    private readonly object gate = new();
    private readonly Dictionary<Guid, Document> documents = new();
    private readonly Dictionary<string, Document> programs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ApplicationDocumentFiles files;
    // Published only on configuration changes. Paused and failed links
    // still prohibit reading host context.
    internal event Action RoutesChanged;
    internal ApplicationInputPrivacy Privacy { get; private set; }
    private long clock = DateTime.UtcNow.Ticks;
    private bool closed;

    internal ApplicationDocuments(string profile)
    {
        files = new(profile);
        foreach (var link in files.Load())
        {
            var doc = new Document(link, OpenTail(link)) { Epoch = ++clock, Version = ++clock };
            programs.Add(link.Program, doc);
            documents.Add(link.Id, doc);
        }
        PublishLinks();
    }

    private static ApplicationDocumentFiles.Tail OpenTail(ApplicationLink link)
    {
        if (!link.Enabled) return null;
        try { return ApplicationDocumentFiles.Open(link.File); }
        catch (Exception e) when (ApplicationDocumentFiles.Failure(e)) { return null; }
    }

    // Each active store owns one filter set. Drop it on the last pause
    // or removal, along with the routes, without forcing a collection.
    private void PublishLinks()
    {
        bool enabled = false;
        if (!closed)
            foreach (var doc in documents.Values)
                if (doc.Link.Enabled) { enabled = true; break; }
        Privacy = enabled ? Privacy ?? new ApplicationInputPrivacy() : null;
        RoutesChanged?.Invoke();
    }

    internal bool HasLinks { get { lock (gate) return !closed && programs.Count != 0; } }
    internal bool HasEnabled { get { lock (gate) return Privacy != null; } }
    internal bool IsEnabled(string program)
    {
        lock (gate) return !closed && programs.TryGetValue(program, out var doc) && doc.Link.Enabled;
    }

    internal Cursor Bind(string program, Cursor current, out bool associated)
    {
        lock (gate)
        {
            associated = false;
            if (closed || program == null || !programs.TryGetValue(program, out var doc)) return null;
            associated = true;
            if (!doc.Link.Enabled) return null;
            return current?.Binding == doc.Id ? current : new Cursor { Binding = doc.Id, Program = program };
        }
    }

    private void Reset(Document doc)
    {
        doc.Epoch = ++clock;
        doc.Version = ++clock;
        doc.Run = 0;
    }

    private bool Owns(Document doc, Cursor cursor, nint window, ulong context) =>
        cursor.Id == doc.Id && cursor.Epoch == doc.Epoch && doc.Run != 0 && cursor.Run == doc.Run &&
        cursor.Context == context && cursor.Window == window;

    internal Target Prepare(string program, Cursor cursor, nint window, ulong context, Position position)
        => Prepare(program, cursor, window, context, position, true, out _);

    internal Target Prepare(string program, Cursor cursor, nint window, ulong context, Position position,
        bool needContext, out bool associated)
    {
        lock (gate)
        {
            associated = false;
            if (closed || program == null) return default;
            // A pipe binds an exact executable path once. Ignore its cached
            // identity if this call is for a different program.
            Document doc;
            if (ReferenceEquals(cursor.Program, program))
            {
                if (!documents.TryGetValue(cursor.Binding, out doc)) return default;
            }
            else if (!programs.TryGetValue(program, out doc)) return default;
            associated = true;
            if (!doc.Link.Enabled || doc.Failed || !position.Valid) return default;
            var text = doc.Text;
            // TSF resets its span on send, field change or loss of position.
            // A password label and its value may arrive in separate commits.
            if (position.Offset >= 0 && cursor.Suppressed && cursor.Id == doc.Id &&
                cursor.Epoch == doc.Epoch && cursor.Window == window && cursor.Context == context)
                return new(doc.Id, doc.Epoch, 0, 0, 0, null, true);
            bool same = position.Offset >= 0 && Owns(doc, cursor, window, context) &&
                position.Offset + position.Length <= text.Length - doc.RunStart;
            int at = same ? doc.RunStart + position.Offset : text.Length;
            int removed = same ? position.Length : 0;
            if (!Fits(text, at, removed)) return default;
            long run = same ? doc.Run : 0;
            int start = same ? position.Offset : 0;
            return new(doc.Id, doc.Epoch, run, start, removed,
                needContext ? InputSurroundings.FromDocument(text, at, removed) : null);
        }
    }

    // The text comes from the engine reply. The only thing the
    // TSF client can acknowledge is successful insertion of that exact reply.
    internal bool Applied(in Target target, Cursor cursor, nint window, ulong context, int sequence,
        string text, bool raw = false)
    {
        lock (gate)
        {
            if (closed || !target.Valid || string.IsNullOrEmpty(text) || text.Length > 4096 || text.Contains('\0') ||
                !documents.TryGetValue(target.Id, out var doc) || doc.Epoch != target.Epoch ||
                !doc.Link.Enabled || doc.Failed) return false;
            if (text.Contains('\r')) text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            bool same = target.Run != 0 && Owns(doc, cursor, window, context) &&
                doc.Run == target.Run &&
                doc.Text.Length - doc.RunStart + text.Length - target.Removed <= RunLimit;
            int at = same ? doc.RunStart + target.Start : doc.Text.Length;
            if (same && !Fits(doc.Text, at, target.Removed)) return false;
            if (target.Suppressed || Privacy.Omit(doc.Text,
                same ? doc.RunStart : at, at, text, raw))
            {
                cursor.Id = doc.Id;
                cursor.Epoch = doc.Epoch;
                cursor.Window = window;
                cursor.Context = context;
                cursor.Run = 0;
                cursor.Suppressed = target.Suppressed || !raw ||
                    Privacy.Suspect(text);
                return false;
            }
            cursor.Suppressed = false;
            if (!same)
            {
                doc.Run = ++clock;
                doc.AddedBreak = at != 0 && doc.Text[^1] != '\n';
                if (doc.AddedBreak)
                {
                    Edit(doc, at, 0, "\n");
                    at = doc.Text.Length;
                }
                doc.RunStart = at;
            }
            Edit(doc, at, same ? target.Removed : 0, text);
            cursor.Id = doc.Id;
            cursor.Epoch = doc.Epoch;
            cursor.Run = doc.Run;
            cursor.Context = context;
            cursor.Window = window;
            cursor.Acknowledged = sequence;
            return true;
        }
    }

    internal bool Deleted(Cursor cursor, nint window, ulong context, int receipt, Position deletion)
    {
        lock (gate)
        {
            if (closed || !deletion.Valid || deletion.Length == 0 || deletion.Offset < 0 ||
                !documents.TryGetValue(cursor.Id, out var doc) || !doc.Link.Enabled || doc.Failed ||
                !Owns(doc, cursor, window, context) || cursor.Acknowledged != receipt ||
                deletion.Offset + deletion.Length > doc.Text.Length - doc.RunStart) return false;
            int at = doc.RunStart + deletion.Offset;
            if (!Fits(doc.Text, at, deletion.Length)) return false;
            int length = deletion.Length;
            if (deletion.Offset == 0 && at + length == doc.Text.Length)
            {
                // A boundary added only for this run is part of its undo. Keep
                // any newline that was present before this run began.
                if (doc.AddedBreak && at > 0 && doc.Text[at - 1] == '\n') { at--; length++; }
                doc.Run = 0;
                doc.AddedBreak = false;
            }
            Edit(doc, at, length, "");
            return true;
        }
    }

    private static bool Fits(ReadOnlySpan<char> text, int start, int count) =>
        start >= 0 && count >= 0 && start <= text.Length - count &&
        (start == text.Length || !char.IsLowSurrogate(text[start])) &&
        (start + count == text.Length || !char.IsLowSurrogate(text[start + count]));

    private void Edit(Document doc, int start, int count, string text)
    {
        doc.Replace(start, count, text);
        doc.Version = ++clock;
        long now = Environment.TickCount64;
        bool first = doc.Due == 0;
        if (first) doc.FirstPending = now;
        doc.Due = Math.Min(doc.FirstPending + MaxDelayMs, now + IdleDelayMs);
        if (first) ArmTimer();
    }

    private void ArmTimer()
    {
        if (closed) return;
        long next = long.MaxValue;
        foreach (var doc in documents.Values)
        {
            if (!doc.Failed && doc.Due != 0) next = Math.Min(next, doc.Due);
        }
        if (next == long.MaxValue)
        {
            timer?.Dispose();
            timer = null;
            return;
        }
        timer ??= new Timer(_ => SaveDue(), null, Timeout.Infinite, Timeout.Infinite);
        timer.Change((int)Math.Clamp(next - Environment.TickCount64, 1, MaxDelayMs), Timeout.Infinite);
    }

    private void CheckFile(Document doc)
    {
        try
        {
            if (ApplicationDocumentFiles.Matches(doc.Link.File, doc.Disk)) return;
            Reload(doc, external: true);
        }
        catch (Exception e) when (ApplicationDocumentFiles.Failure(e))
        {
            lock (gate)
            {
                doc.Failed = true;
                Reset(doc);
            }
        }
    }

    private void SaveDue()
    {
        lock (writer)
        {
            Document[] due;
            lock (gate)
            {
                if (closed) return;
                long now = Environment.TickCount64;
                due = documents.Values.Where(d => !d.Failed && d.Due != 0 && d.Due <= now).ToArray();
            }
            foreach (var doc in due) if (!doc.Failed) Flush(doc);
            lock (gate) ArmTimer();
        }
    }


    // Writer serializes file operations, not composition. A concurrent commit
    // edits the in-memory text immediately and remains pending for the next save.
    private void Flush(Document doc)
    {
        string text;
        int active;
        lock (gate)
        {
            if (doc.Failed || doc.Due == 0 || doc.Disk == null) return;
            doc.Due = 0;
            if (doc.Text.SequenceEqual(doc.Disk.Text))
            {
                doc.Rebase(doc.Disk);
                return;
            }
            text = doc.Text.ToString();
            active = doc.Run == 0 ? 0 : text.Length - doc.RunStart;
        }
        try
        {
            var saved = ApplicationDocumentFiles.Write(doc.Link.File, doc.Disk, text, active, out int bytes);
            int cut = text.Length - saved.Text.Length;
            lock (gate)
            {
                // A deletion can bring the preceding characters back into
                // the fixed-size disk tail. Shift the run by the signed delta.
                if (!text.AsSpan(Math.Max(0, cut)).SequenceEqual(saved.Text.AsSpan(Math.Max(0, -cut))) ||
                    cut > doc.Text.Length || cut > 0 && !doc.Text[..cut].SequenceEqual(text.AsSpan(0, cut)))
                    throw new IOException("文件在写入后发生变化。");
                string newer = doc.Due == 0 ? null : cut >= 0 ? doc.Text[cut..].ToString() :
                    string.Concat(saved.Text.AsSpan(0, -cut), doc.Text);
                doc.Rebase(saved, newer);
                doc.RunStart = Math.Max(0, doc.RunStart - cut);
                doc.Failed = false;
                doc.Version = ++clock;
            }
        }
        catch (Exception ex) when (ApplicationDocumentFiles.Failure(ex))
        {
            lock (gate)
            {
                doc.Failed = true;
                doc.Due = Environment.TickCount64 + MaxDelayMs;
                Reset(doc);
            }
        }
    }

    private static int CommonPrefix(string a, ReadOnlySpan<char> b)
    {
        int n = 0;
        while (n < a.Length && n < b.Length && a[n] == b[n]) n++;
        return n > 0 && char.IsHighSurrogate(a[n - 1]) ? n - 1 : n;
    }

    private static DocumentReply Read(Document doc, long version)
    {
        var info = new[] { doc.Info };
        if (doc.Failed || version == doc.Version) return new(info, StorageError: doc.Failed);
        string before = doc.Disk.Text;
        int same = CommonPrefix(before, doc.Text);
        return new(info, doc.Text[same..].ToString(), before.Length - same);
    }

    // A save in a normal tab is authoritative. If another client has committed
    // more characters meanwhile, retain its suffix without reviving a deletion.
    private void Reload(Document doc, bool external = false)
    {
        var tail = ApplicationDocumentFiles.Open(doc.Link.File, active: doc.Due == 0 ? 0 : RunLimit);
        lock (gate)
        {
            if (external && doc.Due != 0 && !doc.Text.SequenceEqual(doc.Disk.Text))
                throw new IOException("同步期间文件被改动。");
            string before = doc.Disk?.Text ?? "";
            int same = CommonPrefix(before, doc.Text);
            string removed = before[same..];
            if (!tail.Text.EndsWith(removed, StringComparison.Ordinal))
                throw new IOException("文件末尾与待同步修改重叠，已保留原文件。");
            doc.Rebase(tail, doc.Due == 0 ? null :
                string.Concat(tail.Text.AsSpan(0, tail.Text.Length - removed.Length), doc.Text[same..]));
            doc.Failed = false;
            Reset(doc);
            ArmTimer();
        }
    }

    internal DocumentReply Execute(DocumentCommand command)
    {
        lock (writer)
        {
            Document doc;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (command.Action == DocumentAction.List) return List();
            }
            if (command.Action == DocumentAction.Link) return Link(command);
            if (!documents.TryGetValue(command.Id, out doc)) throw new InvalidOperationException("应用已解除关联。");
            if (!doc.Link.Enabled && command.Action is DocumentAction.Read or DocumentAction.Flush or DocumentAction.Saved)
                return new(new[] { doc.Info }, StorageError: doc.Failed);
            if (command.Action == DocumentAction.Read)
            {
                if (command.Version == 0 && !doc.Failed) CheckFile(doc);
                lock (gate) return Read(doc, command.Version);
            }

            if (command.Action == DocumentAction.Saved)
            {
                try { Reload(doc); }
                catch (Exception e) when (ApplicationDocumentFiles.Failure(e))
                {
                    lock (gate) { doc.Failed = true; Reset(doc); }
                    throw;
                }
                lock (gate) return Read(doc, 0);
            }
            if (command.Action == DocumentAction.Flush)
            {
                Flush(doc);
                lock (gate)
                {
                    ArmTimer();
                    return Read(doc, command.Version);
                }
            }
            if (command.Action is not (DocumentAction.Pause or DocumentAction.Remove or DocumentAction.Resume))
                throw new InvalidOperationException("未知的关联操作。");
            if (command.Action == DocumentAction.Resume) Reload(doc);
            bool remove = command.Action == DocumentAction.Remove;
            var next = doc.Link with { Enabled = command.Action == DocumentAction.Resume };
            var old = doc.Link;
            // Stop accepting receipts before flushing a paused or detached link.
            if (!next.Enabled) lock (gate) doc.Link = next;
            try
            {
                if (!next.Enabled) Flush(doc);
                if (remove && doc.Failed && doc.Due != 0)
                    throw new IOException("还有未保存的输入，请恢复同步后再解除关联。");
                // Retrying a failed save on an enabled link changes no setting.
                if (remove || next.Enabled != old.Enabled) SaveLinks(doc, remove ? null : next);
            }
            catch
            {
                lock (gate)
                {
                    doc.Link = old;
                    if (!old.Enabled && doc.Due == 0) doc.Rebase(null);
                    ArmTimer();
                }
                throw;
            }
            lock (gate)
            {
                doc.Link = next;
                Reset(doc);
                if (remove)
                {
                    programs.Remove(doc.Link.Program);
                    documents.Remove(doc.Id);
                }
                PublishLinks();
                ArmTimer();
                // Send the last saved stamp to open tabs before releasing
                // the tail. Never drop a pending edit if a flush failed.
                var result = List();
                if (!next.Enabled && doc.Due == 0) doc.Rebase(null);
                return result;
            }
        }
    }

    // Build the proposed configuration before committing the in-memory change.
    // A null previous link means add, a null replacement means remove.
    private void SaveLinks(Document previous, ApplicationLink replacement)
    {
        int count = documents.Count + (previous == null ? 1 : 0) - (replacement == null ? 1 : 0);
        var snapshot = count == 0 ? Array.Empty<ApplicationLink>() : new ApplicationLink[count];
        int i = 0;
        foreach (var doc in documents.Values)
        {
            if (doc != previous) snapshot[i++] = doc.Link;
            else if (replacement != null) snapshot[i++] = replacement;
        }
        if (previous == null) snapshot[i] = replacement;
        files.Store(snapshot);
    }

    private DocumentReply Link(DocumentCommand command)
    {
        if (!InputApplications.CanLink(command.Program) || !File.Exists(command.Program))
            throw new InvalidOperationException("请选择可以输入文字的本机应用。");
        string program = Path.GetFullPath(command.Program);
        if (programs.ContainsKey(program)) throw new InvalidOperationException("该应用已关联。");
        if (string.IsNullOrEmpty(command.File)) throw new InvalidOperationException("请选择文档的保存位置。");
        string path = Path.GetFullPath(command.File);
        foreach (var existing in documents.Values)
            if (string.Equals(existing.Link.File, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("该文档已用于另一个应用。");
        var tail = ApplicationDocumentFiles.Open(path, create: !command.Existing);
        var link = new ApplicationLink(Guid.NewGuid(), program, path, true);
        SaveLinks(null, link);
        var doc = new Document(link, tail);
        lock (gate)
        {
            programs.Add(program, doc);
            documents.Add(doc.Id, doc);
            Reset(doc);
            PublishLinks();
        }
        lock (gate) return List();
    }

    private DocumentReply List()
    {
        DocumentInfo[] items = documents.Count == 0 ? Array.Empty<DocumentInfo>() : new DocumentInfo[documents.Count];
        int i = 0;
        foreach (var doc in documents.Values) items[i++] = doc.Info;
        if (items.Length > 1)
            items = items.OrderBy(d => Path.GetFileName(d.Program), StringComparer.CurrentCultureIgnoreCase).ToArray();
        return new(items, Folder: files.Folder, StorageError: files.InvalidConfig);
    }

    public void Dispose() => Close(keepPending: false);

    // A locked or externally changed file can fail the last flush. In that
    // case park only unsaved edits, without a route, timer or active cursor.
    internal bool Close(bool keepPending)
    {
        lock (writer)
        {
            lock (gate)
            {
                if (!closed)
                {
                    closed = true;
                    PublishLinks();
                    timer?.Dispose();
                    timer = null;
                }
            }
            foreach (var doc in documents.Values) Flush(doc);
            lock (gate)
            {
                if (keepPending && documents.Values.Any(doc => doc.Due != 0))
                {
                    foreach (var doc in documents.Values)
                    {
                        Reset(doc);
                        if (doc.Due == 0) doc.Rebase(null);
                    }
                    return false;
                }
                documents.Clear();
                programs.Clear();
                return true;
            }
        }
    }

    internal void RestorePending()
    {
        lock (writer)
        lock (gate)
        {
            if (!closed || documents.Count == 0) return;
            foreach (var doc in documents.Values)
            {
                if (doc.Due != 0) continue; // user can retry a failed save
                doc.Rebase(OpenTail(doc.Link));
                doc.Failed = doc.Link.Enabled && doc.Disk == null;
            }
            closed = false;
            PublishLinks();
        }
    }
}
