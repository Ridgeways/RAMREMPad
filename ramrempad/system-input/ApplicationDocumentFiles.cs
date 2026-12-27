using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

internal sealed record ApplicationLink(Guid Id, string Program, string File, bool Enabled);

// The ordinary UTF-8 file is the document. Only the association is a setting.
// Keep just enough of the end for the current TSF run and prediction context.
internal sealed class ApplicationDocumentFiles
{
    // Keep a small history for inactive applications. Only a long, still
    // editable span needs the larger window. UTF-8 uses at most three bytes
    // per UTF-16 code unit (also covers CRLF for one normalized newline).
    private const int HistoryCharacters = 2048;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string config;
    private byte[] configDigest;
    internal string Folder { get; }
    internal bool InvalidConfig { get; private set; }

    internal sealed record Tail(long Size, long Stamp, byte[] Bytes, string Text, string NewLine);

    // A missing file and the writer's two-byte [] both mean no links.
    // Validate the full JSON and its digest before any explicit configuration edit.
    internal static bool MayHaveLinks(string profile)
    {
        var config = new FileInfo(Path.Combine(profile, "application-links.json"));
        try { return config.Exists && config.Length > 2; }
        catch (Exception e) when (Failure(e)) { return true; }
    }

    // A separate, explicit opt-in keeps old profiles editor-only. Never write
    // this setting on startup, on editor connect/disconnect or while typing.
    private static string BackgroundPath(string profile) => Path.Combine(profile, "application-background.json");

    internal static bool RecordInBackground(string profile)
    {
        try
        {
            var file = new FileInfo(BackgroundPath(profile));
            return file.Exists && file.Length == 4 && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                File.ReadAllBytes(file.FullName).AsSpan().SequenceEqual("true"u8);
        }
        catch (Exception error) when (Failure(error)) { return false; }
    }

    internal static void SetRecordInBackground(string profile, bool enabled)
    {
        var file = new FileInfo(BackgroundPath(profile));
        byte[] digest = null;
        if (file.Exists)
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > 256)
                throw new IOException("无法安全更新记录设置。");
            digest = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file.FullName));
        }
        Directory.CreateDirectory(profile);
        TypingWindow.WriteDraftAtomically(file.FullName, enabled ? "true"u8.ToArray() : "false"u8.ToArray(), digest);
    }

    internal ApplicationDocumentFiles(string profile)
    {
        config = Path.Combine(profile, "application-links.json");
        Folder = Path.Combine(profile, "应用文档");
    }

    internal static bool Failure(Exception e) => e is IOException or UnauthorizedAccessException or
        NotSupportedException or ArgumentException or System.Security.SecurityException or JsonException;

    internal ApplicationLink[] Load()
    {
        try
        {
            if (!File.Exists(config)) return Array.Empty<ApplicationLink>();
            if ((File.GetAttributes(config) & FileAttributes.ReparsePoint) != 0) throw new IOException();
            byte[] data = File.ReadAllBytes(config);
            var all = ReadLinks(data);
            configDigest = System.Security.Cryptography.SHA256.HashData(data);
            return all;
        }
        catch (Exception e) when (Failure(e) || e is InvalidDataException)
        {
            InvalidConfig = true;
            return Array.Empty<ApplicationLink>();
        }
    }

    private static ApplicationLink[] ReadLinks(byte[] data)
    {
        if (data.AsSpan().SequenceEqual("[]"u8)) return Array.Empty<ApplicationLink>();
        try
        {
            using var json = JsonDocument.Parse(data);
            var array = json.RootElement;
            var links = new ApplicationLink[array.GetArrayLength()];
            int i = 0;
            foreach (var item in array.EnumerateArray())
            {
                var id = item.GetProperty(nameof(ApplicationLink.Id)).GetGuid();
                string program = item.GetProperty(nameof(ApplicationLink.Program)).GetString();
                string file = item.GetProperty(nameof(ApplicationLink.File)).GetString();
                bool enabled = item.TryGetProperty(nameof(ApplicationLink.Enabled), out var flag) && flag.GetBoolean();
                if (id == Guid.Empty || !InputApplications.CanLink(program) || !ValidPath(file) ||
                    Path.GetFullPath(program) != program || Path.GetFullPath(file) != file)
                    throw new InvalidDataException();
                links[i++] = new(id, program, file, enabled);
            }
            if (links.Length > 1 && (links.DistinctBy(x => x.Id).Count() != links.Length ||
                links.DistinctBy(x => x.Program, StringComparer.OrdinalIgnoreCase).Count() != links.Length ||
                links.DistinctBy(x => x.File, StringComparer.OrdinalIgnoreCase).Count() != links.Length))
                throw new InvalidDataException();
            return links;
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new InvalidDataException("关联设置格式无效。", e);
        }
    }

    internal static void WriteLink(Utf8JsonWriter json, Guid id, string program, string file, bool enabled)
    {
        json.WriteString(nameof(ApplicationLink.Id), id);
        json.WriteString(nameof(ApplicationLink.Program), program);
        json.WriteString(nameof(ApplicationLink.File), file);
        json.WriteBoolean(nameof(ApplicationLink.Enabled), enabled);
    }

    internal void Store(ApplicationLink[] links)
    {
        if (InvalidConfig) throw new IOException("关联设置无法读取，已保留原文件。");
        Directory.CreateDirectory(Path.GetDirectoryName(config));
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var link in links)
            {
                json.WriteStartObject();
                WriteLink(json, link.Id, link.Program, link.File, link.Enabled);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        byte[] bytes = buffer.WrittenSpan.ToArray();
        TypingWindow.WriteDraftAtomically(config, bytes, configDigest);
        configDigest = System.Security.Cryptography.SHA256.HashData(bytes);
    }

    private static bool ValidPath(string path) => !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) && Path.GetPathRoot(path)?.Length == 3 &&
        path[1] == ':' && path.IndexOf(':', 2) < 0 &&
        Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md" or ".markdown";

    // Both pickers and the writer require a local drive. Avoid keeping a
    // separate DriveInfo assembly open for the life of the input process.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);

    internal static bool OnLocalDrive(string path)
    {
        const uint removable = 2, fixedDisk = 3;
        return Path.GetPathRoot(path) is { Length: 3 } root && GetDriveTypeW(root) is removable or fixedDisk;
    }

    private static void CheckLocation(string file)
    {
        if (!ValidPath(file) || !OnLocalDrive(file))
            throw new IOException("请选择本机的 UTF-8 文本或 Markdown 文件。");
        for (DirectoryInfo dir = Directory.GetParent(file); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("请直接选择本地目录，不使用链接或联接点。");
        if (File.Exists(file) && (File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
            throw new IOException("请选择可写的本地文件。");
    }

    // Existing files are never truncated by linking. Creation is exclusive
    // so a file that appeared after the save dialog cannot be overwritten.
    internal static Tail Open(string file, bool create = false, int active = 0)
    {
        CheckLocation(file);
        using var stream = new FileStream(file, create ? FileMode.CreateNew : FileMode.Open,
            FileAccess.ReadWrite, FileShare.Read);
        return Read(stream, active);
    }

    private static Tail Read(FileStream stream, int active)
    {
        int limit = 3 * Math.Clamp(active + 512, HistoryCharacters, ApplicationDocuments.RunLimit + 512);
        int size = (int)Math.Min(stream.Length, limit);
        var buffer = new byte[size];
        stream.Position = stream.Length - size;
        stream.ReadExactly(buffer);
        int from = 0;
        if (stream.Length > size)
        {
            while (from < size && (buffer[from] & 0xc0) == 0x80) from++;
            // Do not start between CR and LF.
            if (from < size && buffer[from] == '\n') from++;
        }
        else if (buffer.AsSpan().StartsWith("\uFEFF"u8)) from = 3;
        byte[] bytes = from == 0 ? buffer : buffer[from..];
        string raw = Utf8.GetString(bytes);
        if (raw.Contains('\0')) throw new IOException("请选择 UTF-8 文本文件。");
        return new(stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks, bytes,
            raw.Replace("\r\n", "\n").Replace('\r', '\n'),
            raw.Contains("\r\n") ? "\r\n" : raw.Contains('\r') ? "\r" : "\n");
    }

    internal static bool Matches(string file, Tail tail)
    {
        var info = new FileInfo(file);
        return info.Exists && info.Length == tail.Size && info.LastWriteTimeUtc.Ticks == tail.Stamp;
    }

    // Compute the byte boundary in the original file. In particular, preserve
    // a BOM, mixed line endings and everything before the edited suffix.
    private static int CommonBytes(Tail original, string text, out int common)
    {
        common = 0;
        while (common < original.Text.Length && common < text.Length && original.Text[common] == text[common])
            common++;
        if (common == original.Text.Length) return original.Bytes.Length;
        if (char.IsLowSurrogate(original.Text[common])) common--;
        int index = 0;
        for (int i = 0; i < common; i++)
        {
            byte b = original.Bytes[index++];
            if (b == '\r' && index < original.Bytes.Length && original.Bytes[index] == '\n') index++;
            else if (b >= 0xf0) { index += 3; i++; }
            else if (b >= 0xe0) index += 2;
            else if (b >= 0xc0) index++;
        }
        return index;
    }

    private static bool Unchanged(FileStream stream, Tail original)
    {
        if (stream.Length != original.Size || File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks != original.Stamp)
            return false;
        // Check only the bytes we may be replacing. Don't decode a second
        // copy of the tail just to check its identity.
        stream.Position = original.Size - original.Bytes.Length;
        Span<byte> block = stackalloc byte[1024];
        ReadOnlySpan<byte> previous = original.Bytes;
        while (!previous.IsEmpty)
        {
            int n = Math.Min(block.Length, previous.Length);
            stream.ReadExactly(block[..n]);
            if (!previous[..n].SequenceEqual(block[..n])) return false;
            previous = previous[n..];
        }
        return true;
    }

    internal static Tail Write(string file, Tail original, string text, int active, out int written)
    {
        CheckLocation(file);
        int offset = CommonBytes(original, text, out int common);
        byte[] bytes = Utf8.GetBytes(text[common..].Replace("\n", original.NewLine));
        written = bytes.Length;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            if (!Unchanged(stream, original))
                throw new IOException("同步期间文件被改动。");
            long pos = original.Size - original.Bytes.Length + offset;
            try
            {
                stream.Position = pos;
                if (bytes.Length != 0) stream.Write(bytes);
                if (stream.Length != pos + bytes.Length) stream.SetLength(pos + bytes.Length);
                stream.Flush();
            }
            catch (IOException)
            {
                stream.Position = pos;
                stream.Write(original.Bytes.AsSpan(offset));
                stream.SetLength(original.Size);
                throw;
            }
        }
        // Windows publishes the new timestamp when the writer closes.
        return Open(file, active: active);
    }
}
