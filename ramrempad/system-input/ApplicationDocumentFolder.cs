using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    // The picker owns this preference. Neither the input engine nor a normal
    // editor startup reads it. Existing links always contain absolute paths.
    private sealed record ApplicationFolder(string BuiltIn, string PathName, byte[] Digest, bool Invalid = false)
    {
        private static string Config(string builtIn) =>
            Path.Combine(Path.GetDirectoryName(builtIn), "application-folder.json");

        internal bool IsCustom => !string.Equals(PathName, BuiltIn, StringComparison.OrdinalIgnoreCase);

        internal static ApplicationFolder Read(string builtIn)
        {
            string config = Config(builtIn);
            try
            {
                if ((File.GetAttributes(config) & FileAttributes.ReparsePoint) != 0 ||
                    new FileInfo(config).Length > 256 * 1024) throw new IOException();
                byte[] bytes = File.ReadAllBytes(config);
                var digest = SHA256.HashData(bytes);
                try
                {
                    string folder = JsonSerializer.Deserialize<string>(bytes);
                    return new(builtIn, folder == null ? builtIn : LocalPath(folder), digest);
                }
                catch (Exception error) when (error is JsonException || IsFileError(error))
                {
                    // Keep a damaged setting intact until the user picks or resets a folder.
                    return new(builtIn, builtIn, digest, Invalid: true);
                }
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(builtIn, builtIn, null);
            }
        }

        private static string LocalPath(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder) ||
                Path.GetPathRoot(folder)?.Length != 3 || folder[1] != ':' || folder.IndexOf(':', 2) >= 0)
                throw new IOException("请选择本机文件夹。");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        }

        internal static string Check(string folder, bool create = false)
        {
            string path = LocalPath(folder);
            if (!ApplicationDocumentFiles.OnLocalDrive(path))
                throw new IOException("请选择本机磁盘上的文件夹。");
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            {
                if (create && !dir.Exists) continue;
                var attributes = File.GetAttributes(dir.FullName);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)
                    throw new IOException("请选择本机目录，不使用链接或联接点。");
            }
            if (create && !Directory.Exists(path)) Directory.CreateDirectory(path);
            return path;
        }

        internal void Save(string folder)
        {
            string path = folder == null ? BuiltIn : Check(folder);
            if (!Invalid && string.Equals(path, PathName, StringComparison.OrdinalIgnoreCase)) return;
            // A reset forgets the old path. Do not move, rewrite or index documents.
            string setting = string.Equals(path, BuiltIn, StringComparison.OrdinalIgnoreCase) ? null : path;
            Directory.CreateDirectory(Path.GetDirectoryName(BuiltIn));
            WriteDraftAtomically(Config(BuiltIn), JsonSerializer.SerializeToUtf8Bytes(setting), Digest);
        }
    }

    private static string SuggestedApplicationFile(ApplicationFolder choice, string name)
    {
        if (choice.Invalid) return null;
        try
        {
            var folder = choice.IsCustom ? ApplicationFolder.Check(choice.PathName) : choice.BuiltIn;
            return Path.Combine(folder, ApplicationFileName(name));
        }
        catch (Exception error) when (IsFileError(error)) { return null; }
    }

    private static string ApplicationFileName(string name) =>
        string.Join("_", name.Split(Path.GetInvalidFileNameChars())).Trim('.', ' ') + ".txt";

    private static SaveFileDialog CreateApplicationFilePicker(string file, string name)
    {
        string folder = file == null ? null : Path.GetDirectoryName(file);
        return new SaveFileDialog
        {
            Title = folder == null ? $"默认目录不可用，请为「{name}」另选位置" : $"为「{name}」选择本地文档",
            Filter = DraftFileFilter, DefaultExt = "txt",
            FilterIndex = file == null || Path.GetExtension(file).Equals(".txt", StringComparison.OrdinalIgnoreCase) ? 2 : 1,
            AddExtension = true, CheckPathExists = true, OverwritePrompt = false, RestoreDirectory = true, AddToRecent = false,
            FileName = file == null ? ApplicationFileName(name) : Path.GetFileName(file), InitialDirectory = folder ?? ""
        };
    }
}
