using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

// librime's Windows C ABI. See src/rime_api.h in the 1.13.1 and 1.18.0 releases.
public partial class RimeLab : IDisposable
{
    private const string Library = "RimeLabNative";
    internal const string XiaoheSchema = "double_pinyin_flypy";
    internal const string FullPinyinSchema = "ramrempad_pinyin";
    internal const string ZiranmaSchema = "ramrempad_zrm";
    internal const string MicrosoftSchema = "ramrempad_mspy";
    internal const string SogouSchema = "ramrempad_sogou";
    internal const string AbcSchema = "ramrempad_abc";
    internal const string ZiguangSchema = "ramrempad_ziguang";
    internal const string PinyinJiajiaSchema = "ramrempad_pyjj";
    internal const string GuobiaoSchema = "ramrempad_gb";
    internal const string DefaultToneTriggers = "7890";
    internal const string DefaultInlineAuxiliaryTrigger = "/";

    internal static IReadOnlyList<(string Id, string Name)> InputSchemes { get; } = Array.AsReadOnly(new[]
    {
        (XiaoheSchema, "小鹤双拼"), (FullPinyinSchema, "全拼"),
        (ZiranmaSchema, "自然码双拼"), (MicrosoftSchema, "微软双拼"),
        (SogouSchema, "搜狗双拼"), (AbcSchema, "智能 ABC 双拼"), (ZiguangSchema, "紫光双拼"),
        (PinyinJiajiaSchema, "拼音加加双拼"), (GuobiaoSchema, "国标双拼")
    });

    internal static bool UsesSemicolonFinal(string scheme) =>
        scheme is MicrosoftSchema or SogouSchema or ZiguangSchema;

    internal static bool SupportsAuxiliaryShape(string scheme) => InputSchemes.Any(item => item.Id == scheme);

    internal static char AuxiliaryShapeTrigger(string scheme) => UsesSemicolonFinal(scheme) ? '`' : ';';

    internal static int AuxiliaryShapeStart(string input, string scheme) =>
        input == null || !SupportsAuxiliaryShape(scheme) ? -1 : input.IndexOf(AuxiliaryShapeTrigger(scheme));

    internal static bool UsesInlineAuxiliary(string input, string scheme)
    {
        int slash = input?.IndexOf('/') ?? -1;
        if (scheme != XiaoheSchema || slash < 2) return false;
        int index = 0;
        while (index < slash)
        {
            while (index < slash && input[index] is (' ' or '`')) index++;
            if (index + 1 >= slash || !IsDoublePinyinSyllable(input.AsSpan(index, 2), scheme)) return false;
            index += 2;
            if (index < slash && input[index] is ('7' or '8' or '9' or '0')) index++;
        }
        return true;
    }

    internal static int XiaoheInlineAuxiliaryLength(ReadOnlySpan<char> input)
    {
        if (input.IsEmpty || input[0] != '/') return 0;
        int length = 1;
        while (length < input.Length && length < 3 && char.IsAsciiLetterLower(input[length])) length++;
        return length;
    }

    internal static bool IsDoublePinyinSyllable(ReadOnlySpan<char> code, string scheme) =>
        code.Length == 2 && char.IsAsciiLetterLower(code[0]) &&
        (char.IsAsciiLetterLower(code[1]) || (code[1] == ';' && UsesSemicolonFinal(scheme)));

    internal string CurrentInputScheme { get; private set; } = XiaoheSchema;
    internal bool HasInputScheme(string id) => availableSchemes.Contains(id);

    [StructLayout(LayoutKind.Sequential)]
    private struct Traits
    {
        public int DataSize;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string SharedDirectory;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string UserDirectory;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string DistributionName;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string DistributionCodeName;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string DistributionVersion;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string AppName;
        public IntPtr Modules;
        public int MinLogLevel;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string LogDirectory;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string PrebuiltDirectory;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string StagingDirectory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Composition
    {
        public int Length;
        public int Cursor;
        public int SelectionStart;
        public int SelectionEnd;
        public IntPtr Preedit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Candidate
    {
        public IntPtr Text;
        public IntPtr Comment;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CandidateIterator
    {
        public IntPtr Menu;
        public int Index;
        public Candidate Candidate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Menu
    {
        public int PageSize;
        public int Page;
        public int IsLastPage;
        public int Highlight;
        public int Count;
        public IntPtr Candidates;
        public IntPtr SelectKeys;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Context
    {
        public int DataSize;
        public Composition Composition;
        public Menu Menu;
        public IntPtr CommitPreview;
        public IntPtr SelectLabels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Commit
    {
        public int DataSize;
        public IntPtr Text;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SchemaList
    {
        public UIntPtr Count;
        public IntPtr Entries;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SchemaEntry
    {
        public IntPtr Id;
        public IntPtr Name;
        public IntPtr Reserved;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetInput(UIntPtr session);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr rime_get_api();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeSetup(ref Traits traits);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeInitialize(ref Traits traits);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeDeployerInitialize(IntPtr traits);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeDeployWorkspace();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeDeploySchema([MarshalAs(UnmanagedType.LPUTF8Str)] string schemaFile);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeDeployConfigFile(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string versionKey);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeFinalize();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern UIntPtr RimeCreateSession();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeDestroySession(UIntPtr session);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeSelectSchema(UIntPtr session, [MarshalAs(UnmanagedType.LPUTF8Str)] string schema);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeGetSchemaList(out SchemaList schemas);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeFreeSchemaList(ref SchemaList schemas);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeProcessKey(UIntPtr session, int key, int modifiers);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeSelectCandidateOnCurrentPage(UIntPtr session, UIntPtr index);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeSelectCandidate(UIntPtr session, UIntPtr index);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeSetInput(UIntPtr session, [MarshalAs(UnmanagedType.LPUTF8Str)] string input);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeDeleteCandidateOnCurrentPage(UIntPtr session, UIntPtr index);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeClearComposition(UIntPtr session);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeGetContext(UIntPtr session, ref Context context);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeFreeContext(ref Context context);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeCandidateListBegin(UIntPtr session, out CandidateIterator iterator);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeCandidateListNext(ref CandidateIterator iterator);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeCandidateListEnd(ref CandidateIterator iterator);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeGetCommit(UIntPtr session, ref Commit commit);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeFreeCommit(ref Commit commit);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeSetOption(
        UIntPtr session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string option,
        int enabled);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeGetOption(UIntPtr session, [MarshalAs(UnmanagedType.LPUTF8Str)] string option);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void RimeSetProperty(UIntPtr session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int RimeGetProperty(UIntPtr session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [Out] byte[] value, UIntPtr size);

    private static IntPtr libraryHandle;
    private static string libraryFingerprint;
    // librime setup, deployment and finalization are process-wide. All live
    // sessions (including short-lived previews) run on the owner's UI thread.
    private static int engineInUse;
    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly RimeLab root;
    private readonly HashSet<RimeLab> children;
    private readonly GetInput getInput;
    private readonly Dictionary<string, string> auxiliaryShapeCodes;
    private readonly string shapeTablePath;
    private int shapeTableCount;
    private bool shapeTableRestartRequired;
    internal bool HasShapeTable => auxiliaryShapeCodes.Count != 0;
    internal int ShapeTableCount => root.shapeTableCount;
    internal bool ShapeTableRestartRequired => root.shapeTableRestartRequired;
    private readonly HashSet<string> availableSchemes;
    private readonly Dictionary<(string Scheme, string Input), string> cloudReadings = new();
    // Rime stores the count but not whether a first use was explicitly corrected.
    // Keep that distinction briefly within this engine, without another on-disk vocabulary.
    private readonly List<(string Keys, string Text)> recentPinnedWords = new();
    private UIntPtr session;
    private bool initialized;
    private bool disposed;

    private void VerifyAccess()
    {
        if (disposed) throw new ObjectDisposedException(nameof(RimeLab));
        if (Environment.CurrentManagedThreadId != ownerThread)
            throw new InvalidOperationException("请在创建 Rime 引擎的线程访问输入会话。");
    }

    private UIntPtr Session
    {
        get { VerifyAccess(); return session; }
    }

    public RimeLab(string libraryPath, string shared, string user, string staging, string logs, bool deploy)
        : this(libraryPath, shared, user, staging, logs, deploy, null, null)
    {
    }

    internal RimeLab(string libraryPath, string shared, string user, string staging, string logs, bool deploy,
        string prebuilt, IEnumerable<string> additionalSchemas)
    {
        root = this;
        children = new();
        availableSchemes = new() { XiaoheSchema };
        if (Interlocked.CompareExchange(ref engineInUse, 1, 0) != 0)
            throw new InvalidOperationException("Rime 引擎已启动，请使用 CreateSession 创建输入会话。");
        try
        {
            shapeTablePath = Path.Combine(user, "lua", "aux_code", "flypy_full.txt");
            CheckShapeTablePaths();
            ApplyPendingShapeTable();
            auxiliaryShapeCodes = ReadAuxiliaryShapeCodes(shapeTablePath);
            shapeTableCount = auxiliaryShapeCodes.Count;
            if (libraryHandle == IntPtr.Zero)
            {
                using var library = File.OpenRead(libraryPath);
                libraryFingerprint = Convert.ToHexString(SHA256.HashData(library));
                libraryHandle = NativeLibrary.Load(libraryPath);
                NativeLibrary.SetDllImportResolver(typeof(RimeLab).Assembly,
                    (name, _, _) => name == Library ? libraryHandle : IntPtr.Zero);
            }

            IntPtr api = rime_get_api();
            // The API's first field is a versioning integer, followed by native
            // pointers. get_input is the 70th pointer in librime 1.13.1 and 1.18.0.
            const int InputPointerIndex = 69;
            int offset = IntPtr.Size * (InputPointerIndex + 1);
            if (api == IntPtr.Zero || Marshal.ReadInt32(api) + sizeof(int) < offset + IntPtr.Size)
                throw new InvalidOperationException("This librime has no get_input API.");
            getInput = Marshal.GetDelegateForFunctionPointer<GetInput>(Marshal.ReadIntPtr(api, offset));

            var traits = new Traits
            {
                DataSize = DataSize<Traits>(),
                SharedDirectory = shared,
                UserDirectory = user,
                DistributionName = "Weasel Project Lab",
                DistributionCodeName = "Weasel",
                DistributionVersion = "0.17.4-lab",
                AppName = "rime.weasel-lab",
                MinLogLevel = 2,
                LogDirectory = logs,
                StagingDirectory = staging,
                PrebuiltDirectory = prebuilt
            };

            RimeSetup(ref traits);
            RimeInitialize(ref traits);
            initialized = true;
            if (deploy)
            {
                RimeDeployerInitialize(IntPtr.Zero);
                if (RimeDeployWorkspace() == 0 || RimeDeployConfigFile("weasel.yaml", "config_version") == 0)
                    throw new InvalidOperationException("librime deployment failed. Check the project logs.");
            }

            if (additionalSchemas != null)
            {
                var table = new FileInfo(Path.Combine(prebuilt ?? staging, "rime_mint.table.bin"));
                bool deployingAdditionalSchemas = false;
                foreach (string source in additionalSchemas)
                {
                    string id = Path.GetFileName(source)[..^".schema.yaml".Length];
                    string compiled = Path.Combine(staging, id + ".schema.yaml");
                    string prism = Path.Combine(staging, id + ".prism.bin");
                    string stamp = Path.Combine(staging, id + ".stamp");
                    string revision = $"{libraryFingerprint}:{table.Length}:{table.LastWriteTimeUtc.Ticks}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)))}";
                    if (!File.Exists(compiled) || !File.Exists(prism) || !File.Exists(stamp) || File.ReadAllText(stamp) != revision)
                    {
                        if (!deployingAdditionalSchemas)
                        {
                            RimeDeployerInitialize(IntPtr.Zero);
                            deployingAdditionalSchemas = true;
                        }
                        File.WriteAllText(stamp, "");
                        // Force the current engine to replace any index generated by another build.
                        File.Delete(prism);
                        if (RimeDeploySchema(source) == 0 || !File.Exists(compiled) || !File.Exists(prism))
                            throw new InvalidOperationException("无法构建 RAMREMPad 输入方案：" + id);
                        File.WriteAllText(stamp, revision);
                    }
                    availableSchemes.Add(id);
                }
            }

            englishWords = new EnglishWords(Path.Combine(user, "english-words.txt"));
            ResetSession();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private RimeLab(RimeLab root)
    {
        this.root = root;
        getInput = root.getInput;
        shapeTablePath = root.shapeTablePath;
        auxiliaryShapeCodes = root.auxiliaryShapeCodes;
        availableSchemes = root.availableSchemes;
        ResetSession();
    }

    internal virtual RimeLab CreateSession()
    {
        VerifyAccess();
        var child = new RimeLab(root);
        root.children.Add(child);
        return child;
    }

    public virtual void ResetSession()
    {
        VerifyAccess();
        UIntPtr previous = session;
        session = RimeCreateSession();
        try
        {
            if (session == UIntPtr.Zero || RimeSelectSchema(session, CurrentInputScheme) == 0)
                throw new InvalidOperationException("无法启动已选择的 Rime 输入方案。");
            DisableMissingShapeTable();
            SetEnglishWords();
        }
        catch
        {
            if (session != UIntPtr.Zero) RimeDestroySession(session);
            session = previous;
            throw;
        }
        if (previous != UIntPtr.Zero) RimeDestroySession(previous);
    }

    internal virtual bool SelectInputScheme(string id)
    {
        VerifyAccess();
        if (!availableSchemes.Contains(id)) return false;
        if (id == CurrentInputScheme) return true;
        string[] sharedOptions = { "ascii_mode", "ascii_punct", "full_shape", "emoji_suggestion", "transcription" };
        bool[] options = sharedOptions.Select(GetOption).ToArray();
        if (RimeSelectSchema(session, id) == 0) return false;
        CurrentInputScheme = id;
        for (int i = 0; i < sharedOptions.Length; i++) SetOption(sharedOptions[i], options[i]);
        DisableMissingShapeTable();
        SetEnglishWords();
        return true;
    }

    private void DisableMissingShapeTable()
    {
        if (HasShapeTable) return;
        SetOption("ramrempad_no_shape_codes", true);
        SetOption("ramrempad_no_inline_aux", true);
    }

    public sealed class ReplayResult
    {
        public string[] Candidates { get; set; }
        public string RawInput { get; set; }
        public int UnhandledKeys { get; set; }
        public string EarlyCommit { get; set; }
        public double ReplayMilliseconds { get; set; }
        public double FinalKeyMilliseconds { get; set; }
    }

    public virtual ReplayResult Replay(string keys, int candidateLimit)
    {
        if (string.IsNullOrEmpty(keys))
            throw new ArgumentException("A replay requires at least one key.", nameof(keys));

        ResetSession();
        var timer = Stopwatch.StartNew();
        int unhandled = 0;
        for (int i = 0; i < keys.Length - 1; i++)
            if (!Press(keys[i]))
                unhandled++;
        long beforeLastKey = timer.ElapsedTicks;
        if (!Press(keys[keys.Length - 1]))
            unhandled++;
        string[] candidates = FirstCandidates(candidateLimit);
        timer.Stop();
        return new ReplayResult
        {
            Candidates = candidates,
            RawInput = Input(),
            UnhandledKeys = unhandled,
            EarlyCommit = TakeCommit(),
            ReplayMilliseconds = timer.Elapsed.TotalMilliseconds,
            FinalKeyMilliseconds = 1000.0 * (timer.ElapsedTicks - beforeLastKey) / Stopwatch.Frequency
        };
    }

    public static int EditDistance(string expected, string actual)
    {
        var left = new List<int>();
        foreach (var rune in expected.EnumerateRunes())
            left.Add(rune.Value);
        var right = new List<int>();
        foreach (var rune in actual.EnumerateRunes())
            right.Add(rune.Value);

        var previous = new int[right.Count + 1];
        var current = new int[previous.Length];
        for (int j = 0; j <= right.Count; j++)
            previous[j] = j;
        for (int i = 1; i <= left.Count; i++)
        {
            current[0] = i;
            for (int j = 1; j <= right.Count; j++)
            {
                int substitution = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + substitution);
            }
            (previous, current) = (current, previous);
        }
        return previous[right.Count];
    }

    public virtual string[] Schemas()
    {
        VerifyAccess();
        if (RimeGetSchemaList(out SchemaList schemas) == 0)
            throw new InvalidOperationException("Cannot read deployed schemas.");
        try
        {
            var result = new string[(int)schemas.Count];
            int size = Marshal.SizeOf<SchemaEntry>();
            for (int i = 0; i < result.Length; i++)
            {
                SchemaEntry schema = Marshal.PtrToStructure<SchemaEntry>(schemas.Entries + i * size);
                result[i] = ReadText(schema.Id);
            }
            return result;
        }
        finally
        {
            RimeFreeSchemaList(ref schemas);
        }
    }

    public virtual void Clear() => RimeClearComposition(Session);
    // Reopen a frozen run without replaying number, punctuation or shape
    // keys as new selection commands.
    internal virtual bool RestoreSpelling(string keys)
    {
        if (string.IsNullOrEmpty(keys) || Input().Length != 0) return false;
        if (RimeSetInput(Session, keys) != 0 && Input() == keys) return true;
        Clear();
        return false;
    }
    public bool Press(char key) => PressKey(key);
    public virtual bool PressKey(int key, int modifiers = 0) => RimeProcessKey(Session, key, modifiers) != 0;
    public virtual bool SelectCandidate(int index) => index >= 0 &&
        RimeSelectCandidateOnCurrentPage(Session, (UIntPtr)(uint)index) != 0;

    internal virtual bool TryDeleteUserCandidate(int index, string expectedText) =>
        DeleteUserCandidate(index, expectedText, automatic: false);

    private bool DeleteUserCandidate(int index, string expectedText, bool automatic)
    {
        if (index < 0 || string.IsNullOrEmpty(expectedText)) return false;

        var context = new Context { DataSize = DataSize<Context>() };
        if (RimeGetContext(Session, ref context) == 0) return false;
        int absoluteIndex;
        try
        {
            if (index >= context.Menu.Count) return false;
            IntPtr entry = context.Menu.Candidates + index * Marshal.SizeOf<Candidate>();
            Candidate candidate = Marshal.PtrToStructure<Candidate>(entry);
            if (ReadText(candidate.Text) != expectedText) return false;
            absoluteIndex = context.Menu.Page * context.Menu.PageSize + index;
        }
        finally
        {
            RimeFreeContext(ref context);
        }

        if (!automatic && expectedText.All(char.IsAsciiLetter) &&
            string.Equals(expectedText, Input(), StringComparison.OrdinalIgnoreCase))
            return ForgetEnglish(expectedText);

        // The native delete API also removes user ranking for built-in words.
        // Check the candidate's source before calling it.
        const string resultProperty = "ramrempad_user_candidate";
        RimeSetProperty(Session, resultProperty, "");
        RimeSetProperty(Session, "ramrempad_probe_candidate", absoluteIndex.ToString(CultureInfo.InvariantCulture));
        var result = new byte[2];
        if (RimeGetProperty(Session, resultProperty, result, (UIntPtr)result.Length) == 0 ||
            result[0] != (byte)'1' || RimeDeleteCandidateOnCurrentPage(Session, (UIntPtr)(uint)index) == 0) return false;
        root.recentPinnedWords.RemoveAll(pair => pair.Text == expectedText);
        if (!automatic)
            foreach (var key in root.reviewPreferences.Where(p => p.Value.Text == expectedText).Select(p => p.Key).ToArray())
                root.reviewPreferences.Remove(key);
        return true;
    }

    internal virtual int UserCommitCount(int index)
    {
        if (index < 0) return 0;
        RimeSetProperty(Session, "ramrempad_commits", "");
        RimeSetProperty(Session, "ramrempad_probe_commits", index.ToString(CultureInfo.InvariantCulture));
        byte[] buffer = new byte[16];
        if (RimeGetProperty(Session, "ramrempad_commits", buffer, (UIntPtr)buffer.Length) == 0) return 0;
        int end = Array.IndexOf(buffer, (byte)0);
        return end > 0 && int.TryParse(buffer.AsSpan(0, end), CultureInfo.InvariantCulture, out int count) ? count : 0;
    }

    public virtual void SetOption(string option, bool enabled) => RimeSetOption(Session, option, enabled ? 1 : 0);
    public virtual bool GetOption(string option) => RimeGetOption(Session, option) != 0;
    internal virtual void SetDraftInputOptions(bool toneKeys, bool shapeCodes, bool inlineShapeCodes,
        string toneTriggers, string rearShapeTrigger, string inlineShapeTrigger)
    {
        // Negative options keep the standalone schemas' existing defaults.
        SetOption("ramrempad_no_tone_keys", !toneKeys);
        SetOption("ramrempad_no_shape_codes", !HasShapeTable || !shapeCodes);
        SetOption("ramrempad_no_inline_aux", !HasShapeTable || !inlineShapeCodes);
        RimeSetProperty(Session, "ramrempad_tone_triggers", toneTriggers);
        RimeSetProperty(Session, "ramrempad_rear_aux_trigger", rearShapeTrigger);
        RimeSetProperty(Session, "ramrempad_inline_aux_trigger", inlineShapeTrigger);
    }

    internal bool AuxiliaryShapeEnabled => SupportsAuxiliaryShape(CurrentInputScheme) && !GetOption("ramrempad_no_shape_codes");
    internal bool InlineAuxiliaryShapeEnabled => CurrentInputScheme == XiaoheSchema && !GetOption("ramrempad_no_inline_aux");

    internal string AuxiliaryShapeCode(string candidate) =>
        !string.IsNullOrEmpty(candidate) && Rune.TryGetRuneAt(candidate, 0, out Rune character) &&
        character.Utf16SequenceLength == candidate.Length
            ? auxiliaryShapeCodes.GetValueOrDefault(candidate) : null;

    private bool MatchesShape(Rune glyph, string shape) =>
        AuxiliaryShapeCode(glyph.ToString())?.Split(',').Any(code =>
            code.Length == 2 && code.StartsWith(shape, StringComparison.Ordinal)) == true;

    // A short shape inserted mid-composition abuts the next spelling. Use
    // separators only for parsing, never in Rime's input or the document.
    internal virtual string DelimitInlineShapes(string keys, int offset = 0)
    {
        if (!UsesInlineAuxiliary(keys, CurrentInputScheme)) return keys;
        byte[] widths = new byte[keys.Length + 1];
        if (RimeGetProperty(Session, "ramrempad_inline_widths", widths, (UIntPtr)widths.Length) == 0) return keys;
        StringBuilder result = null;
        int index = 0, copied = 0;
        for (int slash = keys.IndexOf('/'); slash >= 0; slash = keys.IndexOf('/', slash + 1))
        {
            int width = widths[index++] - '0';
            if (slash < offset || width is < 0 or > 1) continue;
            int next = slash + 1 + width;
            if (next >= keys.Length || !char.IsAsciiLetterLower(keys[next])) continue;
            result ??= new StringBuilder(keys.Length + 1);
            result.Append(keys, copied, next - copied).Append(' ');
            copied = next;
        }
        return result == null ? keys : result.Append(keys, copied, keys.Length - copied).ToString();
    }

    private const string InlinePinProperty = "ramrempad_inline_pins";
    private string ReadInlinePins(string keys)
    {
        byte[] bytes = new byte[keys.Length * 4 + 1];
        if (RimeGetProperty(Session, InlinePinProperty, bytes, (UIntPtr)bytes.Length) == 0) return "";
        int length = Array.IndexOf(bytes, (byte)0);
        return length > 0 ? Encoding.UTF8.GetString(bytes, 0, length) : "";
    }

    // Pins travel with their slash in Lua. Expose them by pending syllable to
    // the UI and the decoder. No raw spelling, confirmed prefix or user word
    // is rewritten when the cursor moves back to the end.
    internal readonly record struct InlineState(int Slot, string Fixed = null, string ModelKeys = null,
        string RawLeft = null, string RawRight = null);

    internal virtual InlineState InlineShapes(string keys)
    {
        int start = ConfirmedKeyCount();
        int caret = ReadKeyPosition("ramrempad_caret_pos", keys.Length);
        if (start < 0 || start >= keys.Length || caret > keys.Length) return new(-1);
        string before = caret <= start ? "" : DelimitInlineShapes(keys[..caret], start)[start..];
        int slot = InlineShapeSlot(before);
        string pins = ReadInlinePins(keys);
        if (pins.Length == 0) return new(slot);
        var selected = pins.EnumerateRunes().Skip(keys.AsSpan(0, start).Count('/')).ToArray();
        if (selected.Length == 0) return new(slot);
        var pending = DelimitInlineShapes(keys, start).AsSpan(start);
        var input = pending;
        var mask = new StringBuilder();
        var model = new StringBuilder();
        // Rime only expands the spelling left of the caret. Reuse the same
        // syllable boundaries for pins in the raw suffix and unmatched input.
        var display = new StringBuilder();
        int slash = 0, syllable = 0, displayCaret = -1;
        while (!input.IsEmpty)
        {
            if (pending.Length - input.Length == before.Length) displayCaret = display.Length;
            if (input[0] is ' ' or '\x60') { input = input[1..]; continue; }
            if (input.Length < 2 || !IsDoublePinyinSyllable(input[..2], XiaoheSchema)) break;
            var original = input;
            int size = input.Length > 2 && input[2] is '7' or '8' or '9' or '0' ? 3 : 2;
            model.Append(input[..size]);
            input = input[size..];
            int length = XiaoheInlineAuxiliaryLength(input);
            if (display.Length > 0) display.Append(' ');
            // A locked character supersedes even a bare / or a one-key shape.
            // The worker only accepts complete pairs, so omit just that filter.
            if (length > 0 && slash < selected.Length && selected[slash].Value != '-')
            {
                string glyph = selected[slash].ToString();
                mask.Append(glyph);
                if (caret < keys.Length && syllable == slot)
                    display.Append(original[..(size + length)]);
                else display.Append(glyph);
                // Backspacing the suffix can expose a pin at the end. This
                // is still a resolved slot, not a newly opened picker.
                if (caret == keys.Length && length == input.Length) slot = -1;
            }
            else
            {
                mask.Append('.');
                model.Append(input[..length]);
                display.Append(original[..(size + length)]);
            }
            if (length > 0) slash++;
            syllable++;
            input = input[length..];
        }
        if (!input.IsEmpty)
        {
            if (display.Length > 0 && input[0] != ';') display.Append(' ');
            display.Append(input);
        }
        if (caret == keys.Length) displayCaret = display.Length;
        string raw = display.ToString();
        // A complete rear suffix is not an unfinished spelling. Keep the
        // phonetic keys available for learning after confirmation. The rear
        // predicate is validated separately and never sent to the predictor.
        bool complete = input.IsEmpty || input[0] == ';' && input.Length <= 3 &&
            input[1..].IndexOfAnyExceptInRange('a', 'z') < 0;
        return new(slot, mask.ToString(), complete ? model.ToString() : null,
            displayCaret < 0 ? null : raw[..displayCaret],
            displayCaret < 0 || displayCaret == raw.Length ? null : raw[displayCaret..].TrimStart());
    }

    internal virtual bool PinInlineCandidate(int index, bool onlyIfUnique = false)
    {
        string keys = Input();
        if (!InlineAuxiliaryShapeEnabled || !keys.Contains('/')) return false;
        int slot = InlineShapes(keys).Slot;
        int caret = ReadKeyPosition("ramrempad_caret_pos", keys.Length);
        if (slot < 0 || caret > keys.Length) return false;
        var candidates = Candidates();
        if ((uint)index >= (uint)candidates.Length) return false;
        string glyph = InlineChoice(candidates[index], slot);
        if (glyph == null) return false;
        // The page is a fast precheck. Check all translations in case another
        // selectable glyph is on a later page. A bare trigger never auto-picks.
        if (onlyIfUnique && (caret == 0 || !char.IsAsciiLetterLower(keys[caret - 1]) ||
            UniqueInlineChoice(CandidateTexts(), slot)?.Glyph != glyph)) return false;
        int slashes = keys.AsSpan(0, caret).Count('/');
        if (slashes == 0) return false;
        RimeSetProperty(Session, onlyIfUnique ? "ramrempad_auto_pin_choice" : "ramrempad_pin_choice", glyph);
        return CaretAtEnd() && ReadInlinePins(keys).EnumerateRunes().ElementAtOrDefault(slashes - 1).ToString() == glyph;
    }

    // The inline translator returns a whole phrase even when only one
    // syllable has a shape constraint. Count slots, not UTF-16 units.
    internal static int InlineShapeSlot(ReadOnlySpan<char> keys)
    {
        int slot = 0;
        for (int i = 0; i < keys.Length; slot++)
        {
            while (i < keys.Length && keys[i] is ' ' or '`') i++;
            if (i + 2 > keys.Length || !IsDoublePinyinSyllable(keys.Slice(i, 2), XiaoheSchema)) break;
            i += 2;
            if (i < keys.Length && keys[i] is '7' or '8' or '9' or '0') i++;
            int length = XiaoheInlineAuxiliaryLength(keys[i..]);
            if (length == 0) continue;
            i += length;
            if (i < keys.Length && keys[i] is '7' or '8' or '9' or '0') i++;
            if (i == keys.Length) return slot;
        }
        return -1;
    }

    // Count the same distinct glyphs as the picker. Emoji expansions and
    // phrases that differ only before the chosen syllable add no new choice.
    internal static (int Index, string Glyph)? UniqueInlineChoice(IEnumerable<string> candidates, int slot)
    {
        (int Index, string Glyph)? only = null;
        int index = 0;
        foreach (string text in candidates)
        {
            string glyph = InlineChoice(text, slot);
            if (glyph != null)
            {
                if (only == null) only = (index, glyph);
                else if (only.Value.Glyph != glyph) return null;
            }
            index++;
        }
        return only;
    }

    // Emoji filters can insert variants after Lua has produced a page. Only a
    // single written character at the requested syllable can be picked.
    internal static string InlineChoice(string candidate, int slot)
    {
        if (slot < 0 || string.IsNullOrEmpty(candidate)) return null;
        var letters = candidate.EnumerateRunes();
        while (letters.MoveNext())
        {
            if (slot-- != 0) continue;
            Rune glyph = letters.Current;
            return !letters.MoveNext() && IsPhoneticCandidateLetter(glyph) ? glyph.ToString() : null;
        }
        return null;
    }

    internal bool MatchesInlineAuxiliary(string keys, string candidate)
    {
        if (!UsesInlineAuxiliary(keys, CurrentInputScheme)) return true;
        if (string.IsNullOrEmpty(candidate)) return false;
        int postfix = AuxiliaryShapeStart(keys, CurrentInputScheme);
        int end = postfix < 0 ? keys.Length : postfix;
        var characters = candidate.EnumerateRunes().GetEnumerator();
        for (int index = 0; index < end;)
        {
            if (keys[index] is '\'' or ' ' or '`') { index++; continue; }
            if (index + 1 >= end || !IsDoublePinyinSyllable(keys.AsSpan(index, 2), XiaoheSchema) ||
                !characters.MoveNext() || !IsPhoneticCandidateLetter(characters.Current)) return false;
            index += 2;
            if (index < end && keys[index] is '7' or '8' or '9' or '0') index++;
            int length = XiaoheInlineAuxiliaryLength(keys.AsSpan(index, end - index));
            if (length > 1)
            {
                string auxiliary = keys.Substring(index + 1, length - 1);
                if (!MatchesShape(characters.Current, auxiliary)) return false;
            }
            index += length;
        }
        return !characters.MoveNext();
    }

    private static bool IsPhoneticCandidateLetter(Rune character) =>
        character.Value == 0x3007 || Rune.GetUnicodeCategory(character) == UnicodeCategory.OtherLetter;

    private void CheckShapeTablePaths()
    {
        string directory = Path.GetDirectoryName(shapeTablePath);
        foreach (string path in new[] { Path.GetDirectoryName(directory), directory, shapeTablePath, shapeTablePath + ".pending" })
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("形码表不能使用重定向路径。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    // Both Lua filters cache data. Activate a saved edit only when the next engine opens
    // so every consumer uses the same table for the entire session.
    private void ApplyPendingShapeTable()
    {
        string pending = shapeTablePath + ".pending";
        if (!File.Exists(pending)) return;
        if (new FileInfo(pending).Length == 0)
        {
            File.Delete(shapeTablePath);
            File.Delete(pending);
        }
        else File.Move(pending, shapeTablePath, true);
    }

    internal static byte[] ParseShapeTable(string path, out int count)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 8 * 1024 * 1024) throw new InvalidOperationException("形码表不能超过 8 MB。");
        var data = new byte[(int)input.Length];
        input.ReadExactly(data);
        var codes = DecodeShapeTable(data, strict: true);
        count = codes.Count;
        var text = new StringBuilder();
        foreach (var (glyph, values) in codes)
            foreach (string code in values.Split(','))
                text.Append(glyph).Append('=').Append(code).Append('\n');
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    internal virtual void SaveShapeTable(byte[] data)
    {
        VerifyAccess();
        int count = data.Length == 0 ? 0 : DecodeShapeTable(data, strict: true).Count;
        CheckShapeTablePaths();
        string pending = shapeTablePath + ".pending";
        bool changed = data.Length == 0 ? File.Exists(shapeTablePath) :
            !File.Exists(shapeTablePath) || !data.AsSpan().SequenceEqual(File.ReadAllBytes(shapeTablePath));
        if (changed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(shapeTablePath));
            string temporary = pending + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(data);
                File.Move(temporary, pending, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        else if (File.Exists(pending)) File.Delete(pending);
        root.shapeTableCount = count;
        root.shapeTableRestartRequired = changed;
    }

    private static Dictionary<string, string> ReadAuxiliaryShapeCodes(string path)
    {
        try
        {
            if (File.Exists(path)) return DecodeShapeTable(File.ReadAllBytes(path), strict: false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static Dictionary<string, string> DecodeShapeTable(byte[] data, bool strict)
    {
        var codes = new Dictionary<string, string>(StringComparer.Ordinal);
        string content;
        try { content = new UTF8Encoding(false, strict).GetString(data); }
        catch (DecoderFallbackException) { throw new InvalidOperationException("请使用 UTF-8 编码的形码表。"); }
        using var reader = new StringReader(content.TrimStart('\uFEFF'));
        int number = 0;
        while (reader.ReadLine() is { } raw)
        {
            number++;
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int separator = line.IndexOf('=');
            string text = separator > 0 ? line[..separator].Trim() : "";
            string code = line[(separator + 1)..].Trim();
            if (text.Length == 0 || !Rune.TryGetRuneAt(text, 0, out Rune character) ||
                character.Utf16SequenceLength != text.Length || !IsPhoneticCandidateLetter(character) ||
                code.Length != 2 || !code.All(char.IsAsciiLetterLower))
            {
                if (strict) throw new InvalidOperationException($"形码表第 {number} 行格式有误。每行填写一个汉字、等号和两个小写英文字母。");
                continue;
            }
            if (!codes.TryGetValue(text, out string previous)) codes.Add(text, code);
            else if (!previous.Split(',').Contains(code, StringComparer.Ordinal)) codes[text] = previous + "," + code;
        }
        if (strict && codes.Count == 0) throw new InvalidOperationException("形码表中没有可用的编码。");
        return codes;
    }

    public virtual string Input() => ReadText(getInput(Session));

    // Native per-character protection, relative to the unconfirmed candidate.
    // A replay must use its own session so a delayed local review cannot affect typing.
    internal virtual string LearnedWordMask(string text, string replayKeys = null, string scheme = null,
        string alternative = null)
    {
        if (replayKeys == null) return ReadMask();
        return Preview("", scheme, "", () => RimeSetInput(Session, replayKeys) != 0 ? ReadMask() : "");

        string ReadMask()
        {
            const string property = "ramrempad_learned_word_mask";
            RimeSetProperty(Session, property, "");
            const string choice = "ramrempad_context_choice", recent = "ramrempad_recent_pins";
            string confirmed = "";
            if (replayKeys == null && CurrentInputScheme == XiaoheSchema && root.recentPinnedWords.Count > 0 &&
                !GetOption("private_mode"))
                foreach (var word in root.recentPinnedWords)
                    if (text.Contains(word.Text, StringComparison.Ordinal)) confirmed += " " + word.Keys + word.Text + " ";
            try
            {
                if (alternative != null) RimeSetProperty(Session, choice, alternative);
                if (confirmed.Length != 0) RimeSetProperty(Session, recent, confirmed);
                RimeSetProperty(Session, "ramrempad_probe_learned_words", text);
            }
            finally
            {
                if (alternative != null) RimeSetProperty(Session, choice, "");
                if (confirmed.Length != 0) RimeSetProperty(Session, recent, "");
            }
            byte[] value = new byte[text.Length + 1];
            if (RimeGetProperty(Session, property, value, (UIntPtr)value.Length) == 0) return "";
            int end = Array.IndexOf(value, (byte)0);
            return end > 0 && Array.IndexOf(value, (byte)'1') >= 0 ? Encoding.ASCII.GetString(value, 0, end) : "";
        }
    }

    internal virtual (int Start, int Length)[] LearnedPhraseSpans()
    {
        const int nativeUserPhraseQuery = 0xffe0; // F35, handled by the project Lua processor.
        if (!PressKey(nativeUserPhraseQuery)) return Array.Empty<(int, int)>();
        byte[] value = new byte[1024];
        if (RimeGetProperty(Session, "ramrempad_learned_phrases", value, (UIntPtr)value.Length) == 0)
            return Array.Empty<(int, int)>();
        int end = Array.IndexOf(value, (byte)0);
        if (end <= 0) return Array.Empty<(int, int)>();
        var spans = new List<(int, int)>();
        foreach (string item in System.Text.Encoding.ASCII.GetString(value, 0, end).Split(','))
        {
            int separator = item.IndexOf(':');
            if (separator > 0 && int.TryParse(item.AsSpan(0, separator), out int start) &&
                int.TryParse(item.AsSpan(separator + 1), out int length) && start >= 0 && length >= 4 &&
                start % 2 == 0 && length % 2 == 0)
                spans.Add((start / 2, length / 2));
        }
        return spans.ToArray();
    }

    public string[] PreviewCandidates(string keys, int limit) => PreviewCandidates(keys, limit, null);

    internal virtual string[] PreviewCandidates(string keys, int limit, string schema) =>
        Preview(keys, schema ?? CurrentInputScheme, Array.Empty<string>(), () => FirstCandidates(limit));

    // Read live user entries through the same engine as typing. Never open a
    // second database handle, commit candidates, or carry words across requests.
    internal virtual List<(int Index, string Text)> LookupReviewTerms(IEnumerable<(int Index, string Keys)> queries)
    {
        var result = new List<(int, string)>();
        return Preview("", FullPinyinSchema, result, () =>
        {
            SetOption("emoji_suggestion", false);
            var buffer = new byte[512];
            const string property = "ramrempad_review_terms";
            int serial = 0;
            foreach (var (index, keys) in queries)
            {
                if (RimeSetInput(Session, keys) == 0) continue;
                RimeSetProperty(Session, property, "");
                RimeSetProperty(Session, "ramrempad_probe_review_terms", (++serial).ToString(CultureInfo.InvariantCulture));
                if (RimeGetProperty(Session, property, buffer, (UIntPtr)buffer.Length) == 0) continue;
                int length = Array.IndexOf(buffer, (byte)0);
                if (length <= 0) continue;
                foreach (string term in Encoding.UTF8.GetString(buffer, 0, length).Split('\n'))
                    result.Add((index, term));
            }
            return result;
        });
    }

    // Rime can recognize a mixed word on its own, then return no candidates
    // once another syllable follows. Look up both pieces in one scratch session.
    internal virtual string PreviewMixedXiaohe(string keys, bool prefixOnly = false) =>
        Preview("", XiaoheSchema, (string)null, () =>
        {
            // A real English word may begin with a valid mixed term. When
            // recovering a committed string, give the complete word priority.
            if (prefixOnly && RimeSetInput(Session, keys) != 0 &&
                string.Equals(FirstCandidates(1).FirstOrDefault(), keys, StringComparison.OrdinalIgnoreCase)) return null;
            if (RimeSetInput(Session, keys[..3]) == 0) return null;
            string head = FirstCandidates(1).FirstOrDefault();
            if (head is not { Length: >= 2 } || head[0] != keys[0] ||
                !Rune.TryGetRuneAt(head, 1, out var first) || head.Length != 1 + first.Utf16SequenceLength ||
                !IsPhoneticCandidateLetter(first)) return null;
            if (prefixOnly || keys.Length == 3) return head;
            if (RimeSetInput(Session, keys[3..]) == 0) return null;
            string rest = FirstCandidates(1).FirstOrDefault();
            return string.IsNullOrEmpty(rest) ? null : head + rest;
        });

    internal virtual string[] ReversePinyin(Rune[] characters)
    {
        var result = new string[characters.Length];
        if (characters.Length == 0) return result;

        // Look up saved text through the local dictionary in an isolated Rime session.
        return Preview("", XiaoheSchema, result, () =>
        {
            const int reverseLookupKey = 0xffdf; // F34, handled by the project Lua processor.
            const int batchSize = 64;
            var buffer = new byte[16 * 1024];
            for (int start = 0; start < characters.Length; start += batchSize)
            {
                int count = Math.Min(batchSize, characters.Length - start);
                var text = new StringBuilder(count);
                for (int i = 0; i < count; i++) text.Append(characters[start + i].ToString());
                RimeSetProperty(Session, "ramrempad_reverse_text", text.ToString());
                RimeSetProperty(Session, "ramrempad_reverse_readings", "");
                if (!PressKey(reverseLookupKey)) break;
                if (RimeGetProperty(Session, "ramrempad_reverse_readings", buffer, (UIntPtr)buffer.Length) == 0) continue;
                int length = Array.IndexOf(buffer, (byte)0);
                if (length <= 0 || length == buffer.Length - 1) continue;
                string[] lines = Encoding.UTF8.GetString(buffer, 0, length).Split('\n');
                if (lines.Length != count) continue;
                for (int i = 0; i < count; i++)
                {
                    string reading = string.Join('/', lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Select(NormalizeCloudPinyin).Where(item => item != null).Distinct(StringComparer.Ordinal));
                    if (reading.Length != 0) result[start + i] = reading;
                }
            }
            return result;
        });
    }

    internal virtual string CloudPinyin(string keys, string scheme, string recorded)
    {
        VerifyAccess();
        if (string.IsNullOrEmpty(keys) || !HasInputScheme(scheme)) return null;
        int shape = AuxiliaryShapeStart(keys, scheme);
        string input = shape >= 0 ? keys[..shape] : keys;
        if (UsesInlineAuxiliary(input, scheme)) input = input[..input.IndexOf('/')];
        if (input.Length == 0) return null;

        char tone = input[^1] switch { '7' => '1', '8' => '2', '9' => '3', '0' => '4', _ => '\0' };
        string code = tone == '\0' ? input : input[..^1];
        string reading = NormalizeCloudPinyin(recorded);
        if (scheme == FullPinyinSchema)
        {
            if (NormalizeCloudPinyin(code) != code) return null;
            if (reading == null || reading.Replace('v', 'u') != code.Replace('v', 'u')) reading = code;
        }
        else
        {
            if (!IsDoublePinyinSyllable(code, scheme)) return null;

            // Some candidates expose the raw keys as preedit instead of an expanded syllable.
            if (reading == null || reading == code)
            {
                if (!cloudReadings.TryGetValue((scheme, input), out reading))
                {
                    reading = Preview(input, scheme, (string)null, () => ReadCloudCandidatePinyin(code, scheme));
                    cloudReadings[(scheme, input)] = reading;
                }
            }
        }
        return reading == null || tone == '\0' ? reading : reading + tone;
    }

    private string ReadCloudCandidatePinyin(string code, string scheme)
    {
        var context = new Context { DataSize = DataSize<Context>() };
        if (RimeGetContext(Session, ref context) == 0) return null;
        try
        {
            string preedit = NormalizeCloudPinyin(ReadText(context.Composition.Preedit));
            int size = Marshal.SizeOf<Candidate>();
            for (int i = 0; i < context.Menu.Count; i++)
            {
                Candidate candidate = Marshal.PtrToStructure<Candidate>(context.Menu.Candidates + i * size);
                string text = ReadText(candidate.Text);
                if (!Rune.TryGetRuneAt(text, 0, out Rune first) || first.Utf16SequenceLength != text.Length ||
                    !IsPhoneticCandidateLetter(first)) continue;
                if (preedit != null && preedit != code) return preedit;
                string hint = NormalizeCloudPinyin(ReadText(candidate.Comment));
                if (hint != null && hint != code) return hint;
                // The preedit formatter may leave vowel-only double-pinyin keys untouched.
                if ((scheme is XiaoheSchema or ZiranmaSchema or MicrosoftSchema) && (code is "aa" or "ee" or "oo"))
                    return code[..1];
                if (scheme == MicrosoftSchema && code is "oa" or "oe") return code[1..];
                return preedit ?? hint;
            }
            return null;
        }
        finally { RimeFreeContext(ref context); }
    }

    private static string NormalizeCloudPinyin(string reading)
    {
        if (string.IsNullOrWhiteSpace(reading)) return null;
        reading = reading.Trim();
        if (char.IsAsciiDigit(reading[^1])) reading = reading[..^1];
        var spelling = new StringBuilder(reading.Length);
        foreach (char character in reading.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterLower(character)) spelling.Append(character);
            else if (character == '\u0308' && spelling.Length > 0 && spelling[^1] == 'u') spelling[^1] = 'v';
            else if (character is not ('\u0300' or '\u0301' or '\u0302' or '\u0304' or '\u030c')) return null;
        }
        return spelling.Length is >= 1 and <= 6 ? spelling.ToString() : null;
    }

    internal virtual void LearnCommittedWords(string baseline, string accepted, string[] syllableKeys, string pins = null)
    {
        if (string.IsNullOrEmpty(accepted) || syllableKeys == null || syllableKeys.Length == 0 ||
            syllableKeys.Any(string.IsNullOrEmpty) || GetOption("private_mode")) return;
        if (pins == null && (string.IsNullOrEmpty(baseline) || baseline == accepted)) return;
        var original = (pins ?? baseline).EnumerateRunes().ToArray();
        var output = accepted.EnumerateRunes().ToArray();
        if (original.Length != output.Length || output.Length != syllableKeys.Length ||
            !output.All(IsPhoneticCandidateLetter)) return;
        if (pins == null)
        {
            if (!original.All(IsPhoneticCandidateLetter)) return;
        }
        else
        {
            // The inline translator already emits a learnable phrase for up to four syllables.
            if (output.Length <= 4 || original.All(r => r.Value == '.')) return;
            for (int i = 0; i < output.Length; i++)
                if (original[i].Value != '.' && original[i] != output[i]) return;
        }

        string scheme = CurrentInputScheme;
        // Keep the boundary after single-letter shapes when validating learned words.
        string raw = string.Join(' ', syllableKeys);
        if (!MatchesInlineAuxiliary(raw, accepted)) return;
        string[] phonetic = (string[])syllableKeys.Clone();
        int rear = AuxiliaryShapeStart(phonetic[^1], scheme);
        if (rear >= 0)
        {
            string shape = phonetic[^1][(rear + 1)..];
            // Both letters must match one code of one still-pending glyph.
            if (shape.Length > 0 && !output.Where((_, i) => pins == null || original[i].Value == '.')
                .Any(glyph => MatchesShape(glyph, shape))) return;
            phonetic[^1] = phonetic[^1][..rear];
        }
        if (UsesInlineAuxiliary(raw, scheme))
        {
            for (int index = 0; index < phonetic.Length; index++)
            {
                int slash = phonetic[index].IndexOf('/');
                if (slash >= 0) phonetic[index] = phonetic[index][..slash];
            }
        }

        string[] characters = output.Select(character => character.ToString()).ToArray();
        string separator = scheme == FullPinyinSchema ? "'" : "";
        bool traditional = GetOption("transcription");
        // Learning is best effort. Bound the extra work when a model changes
        // many positions or produces text the native dictionary cannot verify.
        long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 75 / 1000;
        Preview("", scheme, false, () =>
        {
            SetOption("transcription", traditional);
            SetOption("emoji_suggestion", false);
            var starts = pins == null ? null : ReadWordStarts(phonetic, separator);
            int first = 0;
            for (int changed = 0; changed < characters.Length && Stopwatch.GetTimestamp() < deadline; changed++)
            {
                if (pins != null ? original[changed].Value == '.' : original[changed] == output[changed]) continue;
                var word = FindModelWord(changed, first, characters, phonetic, separator, deadline, starts);
                if (word == null) continue;
                int row = FindLexicalCandidate(word.Value.Input, word.Value.Text, deadline);
                if (row < 0 || RimeSelectCandidate(Session, (UIntPtr)(uint)row) == 0) continue;
                if (TakeCommit() != word.Value.Text) { Clear(); continue; }
                Clear();
                if (pins != null)
                {
                    string keys = string.Concat(word.Value.Input.Where(char.IsAsciiLetterLower));
                    var recent = root.recentPinnedWords;
                    recent.RemoveAll(previous => previous.Keys == keys);
                    if (recent.Count >= 32) recent.RemoveAt(0);
                    recent.Add((keys, word.Value.Text));
                }
                first = word.Value.End;
                changed = first - 1;
            }
            return true;
        });
    }

    // A manual correction is stronger evidence than an ordinary space commit.
    // Keep only short spellings, never the review, note, context or model prompt.
    internal sealed record ReviewWord(long Ticket, int Index, string Text);
    private sealed record DeferredReview(string[] Keys, ReviewPreference Previous);
    private sealed record ReviewPreference(string Text, WeakReference<object> Owner, bool Created, string Input,
        long Ticket, DeferredReview Deferred = null, int WrittenCount = 0);
    private long nextReviewTicket;
    private readonly Dictionary<(string Scheme, string Keys), ReviewPreference> reviewPreferences = new();
    internal virtual bool HasReviewPreferredWords => root.reviewPreferences.Count != 0;
    internal virtual string ReviewPreferredWord(string keys, string scheme) =>
        root.reviewPreferences.GetValueOrDefault((scheme, ReviewSpelling(keys, scheme)))?.Text;

    private static string ReviewSpelling(string keys, string scheme)
    {
        // fang'an and fan'gan must remain different words.
        if (scheme == FullPinyinSchema) return keys;
        keys = keys.Replace("'", "");
        if (scheme != XiaoheSchema || !keys.Contains('v')) return keys;
        // Xiaohe accepts both u and v for ü after j, q, x and y.
        var letters = keys.ToCharArray();
        for (int i = 1; i < letters.Length; i += 2)
            if (letters[i] == 'v' && letters[i - 1] is 'j' or 'q' or 'x' or 'y') letters[i] = 'u';
        return new string(letters);
    }

    internal virtual void RespectExplicitWord(string keys, string text)
    {
        if (!HasReviewPreferredWords || string.IsNullOrEmpty(keys)) return;
        var key = (CurrentInputScheme, ReviewSpelling(keys, CurrentInputScheme));
        if (root.reviewPreferences.TryGetValue(key, out var recent) && text != recent.Text)
            root.reviewPreferences.Remove(key);
    }

    internal virtual void ForgetReviewPreference(object owner) => ForgetReviewWord(owner, 0);

    private void ForgetReviewWord(object owner, long ticket)
    {
        bool Matches(ReviewPreference w) => (ticket == 0 || w.Ticket == ticket) &&
            w.Owner.TryGetTarget(out var source) && source == owner;
        foreach (var (key, word) in root.reviewPreferences.ToArray())
        {
            if (Matches(word))
            {
                if (word.Deferred != null) DropDeferredWord(key, word);
                else
                {
                    root.reviewPreferences.Remove(key);
                    UndoNewEntry(key.Scheme, word);
                }
            }
            if (word.Deferred?.Previous is { } previous && Matches(previous))
            {
                if (Matches(word)) root.reviewPreferences.Remove(key);
                else root.reviewPreferences[key] = word with { Deferred = word.Deferred with { Previous = null } };
                UndoNewEntry(key.Scheme, previous);
            }
        }
    }

    private void UndoNewEntry(string scheme, ReviewPreference word)
    {
        // Rime deletion drops the entire user ranking. Never use it for an
        // older entry, or for a new one the user has since chosen again.
        if (!word.Created || word.WrittenCount <= 0) return;
        Preview("", scheme, false, () =>
        {
            if (RimeSetInput(Session, word.Input) == 0) return false;
            int index = Array.IndexOf(Candidates(), word.Text);
            return UserCommitCount(index) == word.WrittenCount && DeleteUserCandidate(index, word.Text, automatic: true);
        });
    }

    private int NewUserCommitCount(string input, string text)
    {
        Clear();
        if (RimeSetInput(Session, input) == 0) return 0;
        int count = UserCommitCount(Array.IndexOf(Candidates(), text));
        Clear();
        return count;
    }

    private void DropDeferredWord((string Scheme, string Keys) key, ReviewPreference word)
    {
        if (word.Deferred.Previous is { } previous) root.reviewPreferences[key] = previous;
        else root.reviewPreferences.Remove(key);
    }

    // A ticket is invalid as soon as a different correction or an explicit
    // candidate choice supersedes it. Never recreate it from the editor's copy.
    internal virtual void ResolveReviewWord(object owner, long ticket, bool keep)
    {
        if (ticket <= 0 || owner == null) return;
        if (!keep) { ForgetReviewWord(owner, ticket); return; }
        foreach (var (key, word) in root.reviewPreferences)
        {
            if (word.Ticket != ticket || word.Deferred == null ||
                !word.Owner.TryGetTarget(out var source) || source != owner) continue;
            DropDeferredWord(key, word);
            if (GetOption("private_mode")) return;
            var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 75 / 1000;
            bool traditional = GetOption("transcription");
            bool created = false;
            int written = 0;
            bool committed = Preview("", key.Scheme, false, () =>
            {
                SetOption("transcription", traditional);
                SetOption("emoji_suggestion", false);
                int row = FindLexicalCandidate(word.Input, word.Text, deadline, out bool existing);
                // There is no native decrement for one old selection. Keep a
                // personal word preferred and let its next real use add weight.
                if (existing) return true;
                if (row >= 0)
                {
                    if (RimeSelectCandidate(Session, (UIntPtr)(uint)row) == 0 || TakeCommit() != word.Text) return false;
                }
                else
                {
                    if (!word.Created) return false;
                    string[] text = word.Text.EnumerateRunes().Select(r => r.ToString()).ToArray();
                    if (!SelectReviewPhrase(word.Input, word.Deferred.Keys, text, 0, text.Length, deadline)) return false;
                }
                created = true;
                written = NewUserCommitCount(word.Input, word.Text);
                return true;
            });
            if (committed)
                root.reviewPreferences[key] = word with { Deferred = null, Created = created, WrittenCount = written };
            return;
        }
    }

    internal virtual ReviewWord[] LearnReviewRun(object owner, string scheme, string[] keys, string[] before,
        string[] after, long deadline, bool selectedWord = false, bool defer = false)
    {
        if (owner == null || !availableSchemes.Contains(scheme) || keys.Length == 0 ||
            keys.Length != before.Length || keys.Length != after.Length || Stopwatch.GetTimestamp() >= deadline ||
            GetOption("private_mode")) return [];
        var tracked = new List<ReviewWord>();
        string separator = scheme == FullPinyinSchema ? "'" : "";
        bool traditional = GetOption("transcription");
        Preview("", scheme, false, () =>
        {
            SetOption("transcription", traditional);
            SetOption("emoji_suggestion", false);
            string[] native = null;
            int first = 0;
            for (int i = 0; i < keys.Length && Stopwatch.GetTimestamp() < deadline; i++)
            {
                if (before[i] == after[i]) continue;
                var match = FindModelWord(i, first, after, keys, separator, deadline);
                bool created = false;
                // A short, explicit selection supplies the word boundary even
                // when a shorter dictionary word matches part of the change.
                if (selectedWord && keys.Length is >= 2 and <= 4)
                {
                    selectedWord = false;
                    string word = string.Concat(after);
                    string input = string.Join(separator, keys);
                    if (match?.Text != word && SelectReviewPhrase(input, keys, after, 0, keys.Length, deadline, defer))
                    {
                        match = (input, word, keys.Length);
                        created = true;
                    }
                }
                // A one-character diff can belong to a new word. Compare with
                // the native segmentation before falling back to the single.
                if (match == null || match.Value.Text == after[i])
                {
                    if (native == null)
                    {
                        Clear();
                        native = RimeSetInput(Session, string.Join(separator, keys)) == 0 ? Array.Empty<string>() :
                            (FirstCandidates(1).FirstOrDefault() ?? "").EnumerateRunes().Select(r => r.ToString()).ToArray();
                    }
                    int left = i, end = i + 1;
                    while (end < keys.Length && before[end] != after[end]) end++;
                    if (end == i + 1 && native.Length == after.Length)
                    {
                        while (left > first && native[left - 1] != after[left - 1]) left--;
                        while (end < keys.Length && native[end] != after[end]) end++;
                    }
                    if (end - left is >= 2 and <= 4)
                    {
                        string input = string.Join(separator, keys, left, end - left);
                        string word = string.Concat(after[left..end]);
                        // Do not infer a boundary across arbitrary neighbours.
                        // For an expanded change require a matching native word.
                        bool aligned = before[left] != after[left] && before[end - 1] != after[end - 1] ||
                            native.Length == after.Length &&
                            FindLexicalCandidate(input, string.Concat(native[left..end]), deadline) >= 0;
                        if (aligned && FindLexicalCandidate(input, word, deadline) < 0 &&
                            SelectReviewPhrase(input, keys, after, left, end, deadline, defer))
                        {
                            match = (input, word, end);
                            created = true;
                        }
                    }
                }
                if (match is not { } chosen) continue;
                if (!defer && !created)
                {
                    int row = FindLexicalCandidate(chosen.Input, chosen.Text, deadline, out bool existing);
                    if (row < 0) continue;
                    if (!existing)
                    {
                        if (RimeSelectCandidate(Session, (UIntPtr)(uint)row) == 0) continue;
                        if (TakeCommit() != chosen.Text) { Clear(); continue; }
                        created = true;
                    }
                }
                Clear();
                var preferences = root.reviewPreferences;
                var key = (scheme, ReviewSpelling(chosen.Input, scheme));
                if (preferences.Count >= 128 && !preferences.ContainsKey(key)) preferences.Remove(preferences.Keys.First());
                int start = chosen.End - chosen.Text.EnumerateRunes().Count();
                var previous = preferences.GetValueOrDefault(key);
                long ticket;
                if (defer && previous?.Deferred != null && previous.Text == chosen.Text &&
                    previous.Owner.TryGetTarget(out var priorOwner) && priorOwner == owner)
                    ticket = previous.Ticket;
                else
                {
                    ticket = ++root.nextReviewTicket;
                    if (previous?.Deferred != null) previous = previous.Deferred.Previous;
                    preferences[key] = new(chosen.Text, new(owner), created, chosen.Input, ticket,
                        defer ? new(keys[start..chosen.End], previous) : null,
                        !defer && created ? NewUserCommitCount(chosen.Input, chosen.Text) : 0);
                }
                tracked.Add(new(ticket, start, chosen.Text));
                first = chosen.End;
                i = first - 1;
            }
            return true;
        });
        return tracked.ToArray();
    }

    private bool SelectReviewPhrase(string input, string[] keys, string[] text, int start, int end, long deadline,
        bool verifyOnly = false)
    {
        // Verify each original syllable before making a single native commit.
        // Selecting all characters in one composition lets Rime learn the word.
        for (int i = start; i < end; i++)
            if (FindLexicalCandidate(keys[i], text[i], deadline) < 0) return false;
        if (verifyOnly) return true;
        Clear();
        if (RimeSetInput(Session, input) == 0) return false;
        try
        {
            for (int i = start; i < end; i++)
            {
                if (Stopwatch.GetTimestamp() >= deadline) return false;
                int row = Array.IndexOf(FirstCandidates(160), text[i]);
                if (row < 0 || RimeSelectCandidate(Session, (UIntPtr)(uint)row) == 0) return false;
                string commit = TakeCommit();
                if (i == end - 1) return commit == string.Concat(text[start..end]);
                if (commit.Length > 0) return false;
            }
            return false;
        }
        finally { Clear(); }
    }

    // Let the native sentence translator supply the most likely boundaries before
    // looking at overlapping words. Its spelling can differ from the pinned text.
    private string ReadWordStarts(string[] phonetic, string separator)
    {
        if (phonetic.Length > 64 || RimeSetInput(Session, string.Join(separator, phonetic)) == 0) return "";
        const string resultProperty = "ramrempad_word_starts";
        RimeSetProperty(Session, resultProperty, "");
        RimeSetProperty(Session, "ramrempad_probe_word_starts", "1");
        var result = new byte[phonetic.Length + 1];
        if (RimeGetProperty(Session, resultProperty, result, (UIntPtr)result.Length) == 0 ||
            Array.IndexOf(result, (byte)0) != phonetic.Length || result[0] != '1') return "";
        return Encoding.ASCII.GetString(result, 0, phonetic.Length);
    }

    private (string Input, string Text, int End)? FindModelWord(int changed, int first,
        string[] characters, string[] phonetic, string separator, long deadline, string wordStarts = null)
    {
        const int maximumWordLength = 4;
        int minimumLength = wordStarts == null ? 1 : 2;
        if (!string.IsNullOrEmpty(wordStarts))
        {
            int start = wordStarts.LastIndexOf('1', changed);
            int end = wordStarts.IndexOf('1', changed + 1);
            if (end < 0) end = characters.Length;
            if (start >= first && end - start is >= 2 and <= maximumWordLength)
            {
                string input = string.Join(separator, phonetic, start, end - start);
                string text = string.Join("", characters, start, end - start);
                if (FindLexicalCandidate(input, text, deadline) >= 0) return (input, text, end);
            }
        }
        for (int length = Math.Min(maximumWordLength, characters.Length - first); length >= minimumLength; length--)
        {
            (string Input, string Text, int End)? match = null;
            int earliest = Math.Max(first, changed - length + 1);
            int latest = Math.Min(changed, characters.Length - length);
            for (int start = earliest; start <= latest; start++)
            {
                if (Stopwatch.GetTimestamp() >= deadline) return null;
                string input = string.Join(separator, phonetic, start, length);
                string text = string.Join("", characters, start, length);
                if (FindLexicalCandidate(input, text, deadline) < 0) continue;
                if (match != null) return null; // Two different word boundaries fit equally well.
                match = (input, text, start + length);
            }
            if (match != null) return match;
        }
        return null;
    }

    private int FindLexicalCandidate(string input, string text, long deadline) =>
        FindLexicalCandidate(input, text, deadline, out _);

    private int FindLexicalCandidate(string input, string text, long deadline, out bool existingUserEntry)
    {
        existingUserEntry = false;
        const int candidateLimit = 64;
        if (Stopwatch.GetTimestamp() >= deadline || RimeSetInput(Session, input) == 0 ||
            RimeCandidateListBegin(Session, out CandidateIterator iterator) == 0)
            return -1;
        try
        {
            while (iterator.Index < candidateLimit - 1 && Stopwatch.GetTimestamp() < deadline &&
                RimeCandidateListNext(ref iterator) != 0)
            {
                if (ReadText(iterator.Candidate.Text) != text) continue;
                const string resultProperty = "ramrempad_lexical_candidate";
                RimeSetProperty(Session, resultProperty, "");
                RimeSetProperty(Session, "ramrempad_probe_lexical", iterator.Index.ToString(CultureInfo.InvariantCulture));
                var result = new byte[2];
                if (RimeGetProperty(Session, resultProperty, result, (UIntPtr)result.Length) != 0 &&
                    (result[0] == (byte)'1' || result[0] == (byte)'2'))
                {
                    existingUserEntry = result[0] == (byte)'2';
                    return iterator.Index;
                }
            }
            return -1;
        }
        finally
        {
            RimeCandidateListEnd(ref iterator);
        }
    }

    private T Preview<T>(string keys, string schema, T fallback, Func<T> result)
    {
        VerifyAccess();
        if (!availableSchemes.Contains(schema)) return fallback;
        UIntPtr compositionSession = session;
        session = UIntPtr.Zero;
        try
        {
            session = RimeCreateSession();
            if (session == UIntPtr.Zero || RimeSelectSchema(session, schema) == 0) return fallback;
            foreach (char key in keys)
                if (!Press(key) || TakeCommit().Length != 0) return fallback;
            return result();
        }
        finally
        {
            if (session != UIntPtr.Zero) RimeDestroySession(session);
            session = compositionSession;
        }
    }

    // This is a value snapshot for one render or IPC reply. No native pointer
    // or cached session state survives RimeFreeContext.
    internal readonly record struct CandidatePage(string Preedit, string Selected, int Caret,
        string[] Candidates, int Highlight, bool AtEnd)
    {
        internal static readonly CandidatePage Empty = new("", "", 0, Array.Empty<string>(), -1, false);
    }

    internal virtual CandidatePage ReadCandidatePage()
    {
        var context = new Context { DataSize = DataSize<Context>() };
        if (RimeGetContext(Session, ref context) == 0) return CandidatePage.Empty;
        try
        {
            var composition = context.Composition;
            string preedit = ReadPreedit(composition, out string selected, out int caret);
            return new(preedit, selected, caret, ReadCandidates(context.Menu),
                context.Menu.Count > 0 ? context.Menu.Highlight : -1, composition.Cursor == composition.Length);
        }
        finally { RimeFreeContext(ref context); }
    }

    public virtual bool CaretAtEnd()
    {
        var context = new Context { DataSize = DataSize<Context>() };
        if (RimeGetContext(Session, ref context) == 0)
            return false;
        try { return context.Composition.Cursor == context.Composition.Length; }
        finally { RimeFreeContext(ref context); }
    }

    public virtual int HighlightedIndex()
    {
        var context = new Context { DataSize = DataSize<Context>() };
        if (RimeGetContext(Session, ref context) == 0)
            return -1;
        try { return context.Menu.Count > 0 ? context.Menu.Highlight : -1; }
        finally { RimeFreeContext(ref context); }
    }

    public string Preedit() => Preedit(out _);

    internal string Preedit(out string selected) => Preedit(out selected, out _);

    internal virtual string Preedit(out string selected, out int caret)
    {
        var context = new Context { DataSize = DataSize<Context>() };
        if (RimeGetContext(Session, ref context) == 0)
        {
            selected = "";
            caret = 0;
            return "";
        }
        try { return ReadPreedit(context.Composition, out selected, out caret); }
        finally { RimeFreeContext(ref context); }
    }

    private static string ReadPreedit(Composition composition, out string selected, out int caret)
    {
        selected = "";
        if (composition.Preedit != IntPtr.Zero && composition.SelectionStart > 0 &&
            composition.SelectionStart <= composition.Length)
            selected = Marshal.PtrToStringUTF8(composition.Preedit, composition.SelectionStart);
        string text = ReadText(composition.Preedit);
        // Rime indexes UTF-8 bytes. The displayed text can already contain
        // confirmed Chinese characters, including supplementary ideographs.
        caret = composition.Cursor >= composition.Length ? text.Length :
            composition.Cursor <= 0 || text.Length == 0 ? 0 :
            Marshal.PtrToStringUTF8(composition.Preedit, composition.Cursor).Length;
        return text;
    }

    internal virtual string CandidateCoverage(int count, int highlight)
    {
        if (count is < 1 or > 128 || highlight < 0 || highlight >= count) return "";
        const string property = "ramrempad_coverage";
        RimeSetProperty(Session, property, "");
        RimeSetProperty(Session, "ramrempad_probe_coverage", FormattableString.Invariant($"{count}:{highlight}"));
        byte[] value = new byte[count + 1];
        return RimeGetProperty(Session, property, value, (UIntPtr)value.Length) != 0
            ? Encoding.ASCII.GetString(value, 0, count) : "";
    }

    internal virtual int ConfirmedKeyCount()
    {
        const string property = "ramrempad_confirmed_keys";
        RimeSetProperty(Session, property, "");
        RimeSetProperty(Session, "ramrempad_probe_confirmed", "1");
        return ReadKeyPosition(property, 0);
    }

    private int ReadKeyPosition(string property, int fallback)
    {
        byte[] value = new byte[16];
        if (RimeGetProperty(Session, property, value, (UIntPtr)value.Length) == 0) return fallback;
        int length = Array.IndexOf(value, (byte)0);
        return length > 0 && int.TryParse(value.AsSpan(0, length), out int count) ? count : fallback;
    }

    public virtual string TakeCommit()
    {
        var commit = new Commit { DataSize = DataSize<Commit>() };
        if (RimeGetCommit(Session, ref commit) == 0)
            return "";
        try
        {
            return ReadText(commit.Text);
        }
        finally
        {
            RimeFreeCommit(ref commit);
        }
    }

    public virtual string[] Candidates()
    {
        var context = new Context { DataSize = DataSize<Context>() };
        if (RimeGetContext(Session, ref context) == 0)
            return Array.Empty<string>();
        try { return ReadCandidates(context.Menu); }
        finally { RimeFreeContext(ref context); }
    }

    private static string[] ReadCandidates(Menu menu)
    {
        if (menu.Count == 0) return Array.Empty<string>();
        int size = Marshal.SizeOf<Candidate>();
        var result = new string[menu.Count];
        for (int i = 0; i < menu.Count; i++)
        {
            Candidate candidate = Marshal.PtrToStructure<Candidate>(menu.Candidates + i * size);
            result[i] = ReadText(candidate.Text);
        }
        return result;
    }

    private string[] FirstCandidates(int count) => CandidateTexts().Take(count).ToArray();

    private IEnumerable<string> CandidateTexts()
    {
        if (RimeCandidateListBegin(Session, out CandidateIterator iterator) == 0) yield break;
        try
        {
            while (RimeCandidateListNext(ref iterator) != 0)
                yield return ReadText(iterator.Candidate.Text);
        }
        finally
        {
            RimeCandidateListEnd(ref iterator);
        }
    }

    public virtual void Dispose()
    {
        if (disposed) return;
        VerifyAccess();
        disposed = true;
        if (root == this)
        {
            englishWords?.Save();
            foreach (var child in children.ToArray()) child.Dispose();
        }
        else
        {
            root.children.Remove(this);
        }
        if (session != UIntPtr.Zero)
        {
            RimeDestroySession(session);
            session = UIntPtr.Zero;
        }
        if (root != this) return;
        if (initialized) RimeFinalize();
        Volatile.Write(ref engineInUse, 0);
    }

    private static string ReadText(IntPtr address) => Marshal.PtrToStringUTF8(address) ?? "";
    private static int DataSize<T>() => Marshal.SizeOf<T>() - sizeof(int);
}
