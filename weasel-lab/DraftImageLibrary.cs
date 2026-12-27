using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// All editor windows using the same profile share this object on the UI
// thread. The editor already holds the exclusive lease for the profile.
internal sealed class DraftImageLibrary
{
    private sealed record Entry(HashSet<string> Notes, DateTimeOffset? UnusedSince);
    private const int MaxBytes = 64 * 1024 * 1024;
    private const long MaxPixels = 40_000_000;
    private static readonly TimeSpan Grace = TimeSpan.FromDays(1);
    private readonly string directory;
    private readonly string prefix;
    private readonly string index;
    private Dictionary<string, Entry> images = new();
    private byte[] indexDigest;
    private bool unavailable;
    private bool changed;

    internal DraftImageLibrary(string profile)
    {
        directory = Path.Combine(Path.GetFullPath(profile), "images");
        prefix = directory.Replace('\\', '/') + "/";
        index = Path.Combine(directory, "index.json");
        try
        {
            CheckLocation(index);
            if (!File.Exists(index)) return;
            byte[] bytes = File.ReadAllBytes(index);
            var entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(bytes);
            if (entries == null || entries.Any(pair => !IsDigest(pair.Key) || pair.Value?.Notes == null ||
                pair.Value.Notes.Any(key => !IsDigest(key)) ||
                (pair.Value.Notes.Count == 0) != pair.Value.UnusedSince.HasValue))
                throw new InvalidDataException();
            indexDigest = SHA256.HashData(bytes);
            images = entries;
        }
        catch (Exception ex) when (IsImageError(ex)) { unavailable = true; }
    }

    internal bool NeedsCleanup => !unavailable && images.Values.Any(item => item.UnusedSince.HasValue);
    internal static bool IsImageError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or System.Security.SecurityException or ArgumentException or NotSupportedException or ExternalException
        or JsonException or OutOfMemoryException;

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static bool IsDigest(string id) => id?.Length == 64 && id.All(c => char.IsAsciiHexDigit(c));

    private void CheckLocation(string file)
    {
        if (directory.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException("图片目录须位于本机。");
        foreach (var path in new[] { Path.GetDirectoryName(directory), directory, file })
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("图片目录和文件不能使用重定向路径。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private void Flush()
    {
        if (!changed) return;
        CheckLocation(index);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(images);
        TypingWindow.WriteDraftAtomically(index, bytes, indexDigest);
        indexDigest = SHA256.HashData(bytes);
        changed = false;
    }

    internal static Bitmap Decode(Stream input, bool preview = false)
    {
        if (!input.CanSeek || input.Length > MaxBytes) throw new InvalidDataException("图片过大。");
        input.Position = 0;
        using var image = Image.FromStream(input, false, false);
        if (image is not Bitmap) throw new InvalidDataException("不支持这种图片格式。");
        CheckSize(image);
        if (!preview && image.PropertyIdList.Contains(0x0112) &&
            image.GetPropertyItem(0x0112)?.Value is { Length: >= 2 } orientation)
        {
            // PNG copies do not carry over source metadata. Apply the camera
            // orientation first so portrait photographs stay upright.
            var turn = BitConverter.ToUInt16(orientation, 0) switch
            {
                2 => RotateFlipType.RotateNoneFlipX, 3 => RotateFlipType.Rotate180FlipNone,
                4 => RotateFlipType.RotateNoneFlipY, 5 => RotateFlipType.Rotate90FlipX,
                6 => RotateFlipType.Rotate90FlipNone, 7 => RotateFlipType.Rotate270FlipX,
                8 => RotateFlipType.Rotate270FlipNone, _ => RotateFlipType.RotateNoneFlipNone
            };
            if (turn != RotateFlipType.RotateNoneFlipNone) image.RotateFlip(turn);
        }
        return Rasterize(image, preview);
    }

    private static void CheckSize(Image image)
    {
        if ((long)image.Width * image.Height > MaxPixels || image.Width > 32767 || image.Height > 32767)
            throw new InvalidDataException("图片过大。");
    }

    internal static Bitmap Rasterize(Image image, bool preview = false)
    {
        CheckSize(image);
        double scale = preview ? Math.Min(1, Math.Min(1600.0 / image.Width, 1100.0 / image.Height)) : 1;
        var copy = new Bitmap(Math.Max(1, (int)Math.Round(image.Width * scale)),
            Math.Max(1, (int)Math.Round(image.Height * scale)), PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(copy);
            g.CompositingMode = CompositingMode.SourceCopy;
            if (scale == 1) g.DrawImageUnscaled(image, 0, 0);
            else
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, new Rectangle(Point.Empty, copy.Size), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            }
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    internal string Save(Bitmap bitmap)
    {
        if (unavailable) throw new IOException("无法读取本机图片索引。");
        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        if (output.Length > MaxBytes) throw new InvalidDataException("图片过大。");
        byte[] bytes = output.ToArray();
        string id = Digest(bytes);
        string path = Path.Combine(directory, id + ".png");
        CheckLocation(path);
        Directory.CreateDirectory(directory);
        CheckLocation(path);
        if (!File.Exists(path))
        {
            TypingWindow.WriteDraftAtomically(path, bytes, null);
            images.TryAdd(id, new Entry(new(), DateTimeOffset.UtcNow));
            changed = true;
        }
        else if (!Matches(path, id)) throw new IOException("同名图片内容不一致。");
        // An identical pre-existing file missing from the index is safe to
        // display, but ownership cannot be established. Never adopt or delete it.
        if (images.TryGetValue(id, out var item) && item.Notes.Count == 0)
        {
            images[id] = item with { UnusedSince = DateTimeOffset.UtcNow };
            changed = true;
        }
        Flush();
        return path;
    }

    private static bool Matches(string path, string id)
    {
        using var input = File.OpenRead(path);
        return input.Length <= MaxBytes && SHA256.HashData(input).AsSpan().SequenceEqual(Convert.FromHexString(id));
    }

    internal Bitmap Preview(string id)
    {
        if (!IsDigest(id)) return null;
        try
        {
            string path = Path.Combine(directory, id + ".png");
            CheckLocation(path);
            using var file = File.OpenRead(path);
            if (file.Length > MaxBytes || !SHA256.HashData(file).AsSpan().SequenceEqual(Convert.FromHexString(id)))
                return null;
            return Decode(file, preview: true);
        }
        catch (Exception ex) when (IsImageError(ex)) { return null; }
    }

    // Accept only a single content-addressed file directly below our fixed
    // directory. No URI resolution, network requests or arbitrary file reads.
    internal bool TryPath(ReadOnlySpan<char> line, out string id, out string path)
    {
        id = path = null;
        if (line.Length != DraftImageText.Prefix.Length + prefix.Length + 68 + DraftImageText.Suffix.Length ||
            !line.StartsWith(DraftImageText.Prefix) || !line.EndsWith(DraftImageText.Suffix)) return false;
        string value = line[DraftImageText.Prefix.Length..^DraftImageText.Suffix.Length].ToString().Replace('\\', '/');
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !value.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
        id = value[prefix.Length..^4].ToLowerInvariant();
        if (!IsDigest(id)) return false;
        path = Path.Combine(directory, id + ".png");
        return true;
    }

    internal IEnumerable<string> References(string source)
    {
        if (string.IsNullOrEmpty(source) || !source.Contains("images", StringComparison.OrdinalIgnoreCase)) yield break;
        string text = source.Replace('\\', '/');
        for (int pos = 0; (pos = text.IndexOf(prefix, pos, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            pos += prefix.Length;
            if (text.Length - pos < 68) yield break;
            if (string.Compare(text, pos + 64, ".png", 0, 4, StringComparison.OrdinalIgnoreCase) != 0) continue;
            string id = text.Substring(pos, 64).ToLowerInvariant();
            if (IsDigest(id)) yield return id;
        }
    }

    // Store one opaque key per saved note, never the note's text or path.
    // Reserve additions before writing; release old links only after a
    // successful write. Save As intentionally leaves the old note untouched.
    internal void Track(string path, string source, bool reserveOnly = false)
    {
        if (unavailable || images.Count == 0 || path == null) return;
        var refs = References(source).ToHashSet();
        if (reserveOnly && refs.Count == 0) return;
        string key = Digest(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
        foreach (var (id, entry) in images)
        {
            if (refs.Contains(id))
            {
                if (!entry.Notes.Add(key)) continue;
                images[id] = entry with { UnusedSince = null };
            }
            else
            {
                if (reserveOnly || !entry.Notes.Remove(key)) continue;
                if (entry.Notes.Count == 0) images[id] = entry with { UnusedSince = DateTimeOffset.UtcNow };
            }
            changed = true;
        }
        Flush();
    }

    internal void Retain(IEnumerable<string> ids, DateTimeOffset now)
    {
        if (unavailable) return;
        foreach (string id in ids)
        {
            if (!images.TryGetValue(id, out var entry) || !entry.UnusedSince.HasValue) continue;
            images[id] = entry with { UnusedSince = now };
            changed = true;
        }
        Flush();
    }

    internal void Clean(HashSet<string> retained, DateTimeOffset now)
    {
        if (!NeedsCleanup) return;
        Retain(retained, now);
        CheckLocation(index);
        if (indexDigest == null || !Matches(index, Convert.ToHexString(indexDigest))) return;
        foreach (var (id, entry) in images.ToArray())
        {
            if (retained.Contains(id) || entry.UnusedSince is not { } since || now - since < Grace) continue;
            string path = Path.Combine(directory, id + ".png");
            CheckLocation(path);
            if (File.Exists(path))
            {
                if (!Matches(path, id)) continue;
                File.Delete(path);
            }
            images.Remove(id);
            changed = true;
        }
        Flush();
    }
}
