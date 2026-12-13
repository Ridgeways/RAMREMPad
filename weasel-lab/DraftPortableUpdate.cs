using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text.Json;

internal static class DraftPortableUpdate
{
    private const string Launcher = "RAMREMPad.exe";
    private const string Library = "RAMREMPad.dll";
    private const string Config = "RAMREMPad.runtimeconfig.json";
    private const string Input = "weasel-lab/input-data/";
    private const string Rime = Input + "runtime/rime.dll";
    private static readonly HashSet<string> Payload = ReleaseFiles();

    // Exact archive paths from Export-Release.ps1. In particular, the public
    // input-data/user tree is separate from the editable profile under .local.
    private static HashSet<string> ReleaseFiles()
    {
        var files = new HashSet<string>(StringComparer.Ordinal) { Launcher, Library, Config, Rime };
        void Add(string directory, string names)
        {
            foreach (string name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                files.Add(directory + name);
        }
        Add("", "LICENSE README.md Register-Markdown.ps1 RAMREMPad.png RAMREMPad-Markdown.ico");
        Add("licenses/", "aux-code.LICENSE dotnet-apphost-LICENSE.TXT dotnet-apphost-THIRD-PARTY-NOTICES.TXT");
        Add("docs/demo/", "pad-paragraphs.gif ram-rewrite.gif rem-local.gif");
        Add("weasel-lab/", "ramrempad_learning.lua ramrempad_pinyin.lua xiaohe_inline_aux.lua xiaohe_tone.lua");
        Add(Input + "runtime/", "librime.LICENSE version-info.txt weasel-data.LICENSE");
        Add(Input + "shared/", "default.yaml essay.txt key_bindings.yaml punctuation.yaml weasel.yaml");
        Add(Input + "shared/opencc/", "s2t.json STCharacters.ocd2 STPhrases.ocd2");
        Add(Input + "user/", "LICENSE dicts/rime_ice.cn_en_flypy.txt");
        Add(Input + "user/opencc/", "emoji.json emoji.txt others.txt spoken.txt");
        Add(Input + "user/lua/", "autocap_filter.lua auxCode_filter.lua chineseLunarCalendar_translator.lua " +
            "codeLengthLimit_processor.lua corrector_filter.lua force_gc.lua mint_calculator_translator.lua " +
            "number_translator.lua reduce_english_filter.lua select_character.lua shijian.lua super_preedit.lua " +
            "xiaohe_inline_aux.lua xiaohe_tone.lua");
        Add(Input + "user/build/", "default.yaml weasel.yaml double_pinyin_flypy.prism.bin " +
            "double_pinyin_flypy.schema.yaml flypy_radical_pinyin.prism.bin radical_pinyin_flypy.schema.yaml " +
            "radical_pinyin.reverse.bin radical_pinyin.table.bin rime_mint.reverse.bin rime_mint.table.bin");
        foreach (string schema in new[] { "melt_eng", "stroke", "wubi98_mint" })
            foreach (string suffix in new[] { ".prism.bin", ".reverse.bin", ".schema.yaml", ".table.bin" })
                files.Add(Input + "user/build/" + schema + suffix);
        return files;
    }

    internal static void Install(string root, string archive, string work, Version version)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(work));
        string updates = Path.Combine(root, "ramrempad", ".local", "updates");
        if (!string.Equals(Path.GetDirectoryName(work), updates, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(Path.GetFileName(work), out _) || !Directory.Exists(work) ||
            !File.Exists(Path.Combine(root, Launcher)) || !File.Exists(Path.Combine(root, Library)) ||
            !Directory.Exists(Path.Combine(root, Input)))
            throw new IOException("未找到有效的便携版更新目录。");
        CheckPath(work);
        string incoming = Path.Combine(work, "payload");
        string backup = Path.Combine(work, "backup");
        if (Directory.Exists(incoming) || Directory.Exists(backup))
            throw new IOException("更新目录已被使用。");
        Extract(archive, incoming, version);

        // All moves stay on the same volume. Withhold the launcher until the
        // runtime, resources and DLL are in place. Roll back in reverse order.
        var journal = new Stack<(string From, string To)>();
        void Move(string from, string to)
        {
            CheckPath(from);
            CheckPath(to);
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Move(from, to);
            journal.Push((from, to));
        }
        try
        {
            Move(Path.Combine(root, Launcher), Path.Combine(backup, Launcher));
            foreach (string name in Payload)
            {
                if (name == Launcher) continue;
                string target = Path.Combine(root, name);
                if (File.Exists(target)) Move(target, Path.Combine(backup, name));
                Move(Path.Combine(incoming, name), target);
            }
            Move(Path.Combine(incoming, Launcher), Path.Combine(root, Launcher));
        }
        catch (Exception failure)
        {
            Exception rollback = null;
            while (journal.TryPop(out var move))
            {
                try
                {
                    CheckPath(move.To);
                    CheckPath(move.From);
                    File.Move(move.To, move.From);
                }
                catch (Exception error) { rollback ??= error; }
            }
            if (rollback != null)
                throw new IOException($"更新未能完整还原，原文件保留在 {backup}。",
                    new AggregateException(failure, rollback));
            throw;
        }
    }

    private static void CheckPath(string path)
    {
        for (string current = path; current != null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("更新路径中不能包含链接或重定向目录。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void Extract(string archive, string incoming, Version version)
    {
        using var zip = ZipFile.OpenRead(archive);
        var missing = new HashSet<string>(Payload, StringComparer.Ordinal);
        long remaining = 512L * 1024 * 1024;
        var buffer = new byte[81920];
        foreach (var entry in zip.Entries)
        {
            int attributes = entry.ExternalAttributes;
            if (!missing.Remove(entry.FullName) || entry.Length <= 0 || entry.Length > remaining ||
                (attributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                ((attributes >> 16) & 0xf000) is not (0 or 0x8000))
                throw new InvalidDataException("便携包包含不受支持的文件或路径。");
            remaining -= entry.Length;
            string path = Path.Combine(incoming, entry.FullName);
            CheckPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using var source = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            long left = entry.Length;
            while (left > 0)
            {
                int read = source.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (read == 0) throw new InvalidDataException("便携包文件被截断。");
                output.Write(buffer, 0, read);
                left -= read;
            }
            if (source.ReadByte() != -1) throw new InvalidDataException("便携包文件大小不符。");
        }
        if (missing.Count != 0) throw new InvalidDataException("便携包缺少发布文件。");
        var assembly = AssemblyName.GetAssemblyName(Path.Combine(incoming, Library));
        if (assembly.Name != "RAMREMPad" || assembly.Version?.ToString(3) != version.ToString(3))
            throw new InvalidDataException("便携包中的程序版本与发布版本不一致。");
        foreach (string name in new[] { Launcher, Rime })
        {
            using var executable = new PEReader(File.OpenRead(Path.Combine(incoming, name)));
            if (executable.PEHeaders.CoffHeader.Machine != Machine.Amd64)
                throw new InvalidDataException("便携包缺少有效的 x64 程序。");
        }
        using var config = File.OpenRead(Path.Combine(incoming, Config));
        using var json = JsonDocument.Parse(config);
        if (!json.RootElement.TryGetProperty("runtimeOptions", out _))
            throw new InvalidDataException("便携包缺少运行时配置。");
    }

    internal static void Verify(Action<bool, string> require, string sandbox)
    {
        string root = Path.Combine(sandbox, "portable-" + Guid.NewGuid().ToString("N"));
        string Work() => Directory.CreateDirectory(Path.Combine(root, "ramrempad", ".local", "updates",
            Guid.NewGuid().ToString("N"))).FullName;
        string profile = Path.Combine(root, "ramrempad", ".local", "profile");
        string launcher = Path.Combine(root, Launcher);
        string library = Path.Combine(root, Library);
        string engine = Path.Combine(root, Rime);
        string extra = Path.Combine(root, "extra.txt");
        string keep = Path.Combine(profile, "keep.txt");
        var assembly = typeof(DraftPortableUpdate).Assembly;
        Version version = assembly.GetName().Version;
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(Path.GetDirectoryName(engine));
        foreach (string path in new[] { launcher, library, engine, extra, keep }) File.WriteAllText(path, "before");
        string archive = Path.Combine(root, "portable.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (string name in Payload)
            {
                if (name == Library || name == Launcher || name == Rime) zip.CreateEntryFromFile(assembly.Location, name);
                else
                {
                    using var output = zip.CreateEntry(name).Open();
                    output.Write(name == Config ? "{\"runtimeOptions\":{}}"u8 : "data"u8);
                }
            }
        }
        bool rejected = false;
        try { Install(root, archive, Work(), new Version(version.Major + 1, 0, 0)); }
        catch (InvalidDataException) { rejected = true; }
        require(rejected && File.ReadAllText(launcher) == "before", "便携更新未拦截错误版本");
        bool rolledBack = false;
        using (File.Open(engine, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { Install(root, archive, Work(), version); }
            catch (IOException) { rolledBack = true; }
        }
        require(rolledBack && File.ReadAllText(launcher) == "before" && File.ReadAllText(library) == "before" &&
            !File.Exists(Path.Combine(root, Config)),
            "便携更新遇到文件占用时未还原原程序");
        Install(root, archive, Work(), version);
        require(File.Exists(launcher) && AssemblyName.GetAssemblyName(library).Version == version &&
            File.ReadAllText(keep) == "before" && File.ReadAllText(extra) == "before", "便携更新改动了个人数据或未完成安装");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
        {
            zip.GetEntry("LICENSE").Delete();
            using var invalid = zip.CreateEntry("../extra.txt").Open();
            invalid.WriteByte(1);
        }
        rejected = false;
        try { Install(root, archive, Work(), version); }
        catch (InvalidDataException) { rejected = true; }
        require(rejected, "便携更新未拒绝越界路径");
    }
}
