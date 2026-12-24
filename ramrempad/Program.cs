using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class RAMREMPadProgram
{
    private static bool reloadInput;
    // A save notification must never be treated as a request to open a window.
    private const string InputChanged = "\0input-changed";
    [STAThread]
    private static int Main(string[] args)
    {
        bool smoke = args.Length > 0 && args[0] is "--smoke" or "--input-smoke" or "--engine-smoke";
        bool resident = string.Equals(Environment.ProcessPath, EngineChannel.Host, StringComparison.OrdinalIgnoreCase);
        try
        {
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                throw new InvalidOperationException("RAMREMPad 需要 64 位 Windows。");
            if (resident)
            {
                if (smoke) return RunIsolatedSmoke(args);
                if (args.Length > 1 || args.Length == 1 && args[0] is not ("--engine" or "--input-host")) return 1;
                if (!SystemInputHost.Configured && (args.Length == 0 || args[0] != "--engine")) return 0;
                int resultCode = Run(false, null, inputHost: true);
                if (resultCode == 0 && reloadInput) SystemInputHost.RestartForShapeTable();
                return resultCode;
            }
            if (args.Length == 4 && args[0] == "--apply-update")
                return DraftUpdate.Apply(args);
            if (smoke) return RunIsolatedSmoke(args);
            // Accept a login entry created by older versions without opening a document.
            if (args.Length == 1 && args[0] == "--input-host")
            {
                SystemInputHost.RestartForShapeTable();
                return 0;
            }
            if (args.Length > 1)
                throw new ArgumentException("请直接启动 RAMREMPad，或提供一个本地 Markdown 或纯文本文件。");

            string initialPath = args.Length == 0 ? null : args[0] switch
            {
                string arg when !arg.StartsWith("--", StringComparison.Ordinal) => Path.GetFullPath(arg),
                _ => throw new ArgumentException("未知启动选项。")
            };
            DraftUpdate.CleanupAfterRestart();
            int result = Run(false, initialPath);
            if (result == 0) DraftUpdate.StartPending();
            return result;
        }
        catch (Exception error)
        {
            if (smoke || resident) Console.Error.WriteLine(error);
            else MessageBox.Show(error.Message, "RAMREMPad", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr attributes);
    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string Reserved, Desktop, Title;
        internal uint X, Y, Width, Height, Cols, Rows, Attributes, Flags;
        internal ushort ShowWindow, ReservedSize;
        internal IntPtr ReservedData, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal IntPtr Process, Thread;
        internal uint ProcessId, ThreadId;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string directory,
        ref StartupInfo info, out ProcessInfo child);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr handle, out int code);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    // A transparent window can still take focus. Isolate the entire test process,
    // including its IME and helper windows, and keep WinForms on its main STA.
    private static int RunIsolatedSmoke(string[] args)
    {
        const string prefix = "RAMREMPad.Smoke.";
        if (args.Length != 1)
        {
            var actual = new StringBuilder(128);
            const int objectName = 2;
            bool worker = args[0] == "--engine-smoke";
            if (args.Length != (worker ? 3 : 2) || !Guid.TryParseExact(args[1], "N", out _) ||
                worker && args[2] != "smoke-" + args[1] ||
                !GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), objectName, actual,
                    actual.Capacity * sizeof(char), out _) || actual.ToString() != prefix + args[1])
                throw new InvalidOperationException("自检桌面验证失败。");
            return Run(true, null, args[0] == "--input-smoke", worker, args[1]);
        }
        string id = Guid.NewGuid().ToString("N");
        const uint readObjects = 1, createWindow = 2, createMenu = 4, enumerate = 64, writeObjects = 128;
        IntPtr desktop = CreateDesktop(prefix + id, IntPtr.Zero,
            IntPtr.Zero, 0, readObjects | createWindow | createMenu | enumerate | writeObjects, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            string exe = Environment.ProcessPath;
            string host = Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
                ? $" \"{typeof(RAMREMPadProgram).Assembly.Location}\"" : "";
            var command = new StringBuilder($"\"{exe}\"{host} {args[0]} {id}");
            var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = prefix + id, Flags = 1 };
            if (!CreateProcess(exe, command, IntPtr.Zero, IntPtr.Zero, false, 0x08000000,
                IntPtr.Zero, null, ref info, out var child)) throw new Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(child.Thread);
            try
            {
                if (WaitForSingleObject(child.Process, uint.MaxValue) != 0 ||
                    !GetExitCodeProcess(child.Process, out int code)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return code;
            }
            finally { CloseHandle(child.Process); }
        }
        finally { CloseDesktop(desktop); }
    }

    private static int Run(bool smoke, string initialPath, bool inputSmoke = false, bool inputHost = false, string desktop = null)
    {
        string executableDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        bool portable = Directory.Exists(Path.Combine(executableDirectory, "weasel-lab", "input-data"));
        string app = portable ? Path.Combine(executableDirectory, "ramrempad") :
            Directory.GetParent(executableDirectory)?.FullName
                ?? throw new InvalidOperationException("RAMREMPad 应用目录不完整。");
        string project = portable ? executableDirectory : Directory.GetParent(app)?.FullName
            ?? throw new InvalidOperationException("未找到 RAMREMPad 的项目目录。");
        string labAssets = Path.Combine(project, "weasel-lab");
        string labLocal = Path.Combine(labAssets, ".local");
        string toneAssets = portable ? Path.Combine(labAssets, "input-data") : Path.Combine(labLocal, "tone");
        string originalProfile = Path.Combine(toneAssets, "user");
        string shared = Path.Combine(toneAssets, "shared");
        string staged = Path.Combine(originalProfile, "build");
        string rime = Path.Combine(toneAssets, "runtime", "rime.dll");
        string toneProcessor = Path.Combine(labAssets, "xiaohe_tone.lua");
        string inlineAuxiliary = Path.Combine(labAssets, "xiaohe_inline_aux.lua");
        string phoneticProcessor = Path.Combine(labAssets, "ramrempad_pinyin.lua");
        string learningPolicy = Path.Combine(labAssets, "ramrempad_learning.lua");
        if (!File.Exists(rime) || !File.Exists(Path.Combine(staged, "double_pinyin_flypy.prism.bin")) ||
            !File.Exists(toneProcessor) || !File.Exists(inlineAuxiliary))
            throw new InvalidOperationException("缺少 RAMREMPad 的输入资源。请完整解压发布包。若从源码构建，请运行 ramrempad/Prepare-Input.ps1。");

        string local = Path.Combine(app, ".local");
        string profile = Path.Combine(local, smoke ? "smoke-" + desktop : "profile");
        string user = Path.Combine(profile, "user");
        string inputBuild = Path.Combine(user, "build");
        string logs = Path.Combine(profile, "logs");
        string lockPath = Path.Combine(profile, "instance.lock");
        foreach (string path in new[] { labAssets, labLocal, toneAssets, originalProfile, shared, staged, rime, local, profile, user, logs, lockPath })
            CheckRegularPath(path);
        Directory.CreateDirectory(profile);

        try
        {
            string openPipe = "RAMREMPad.Open." + Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(lockPath.ToUpperInvariant())));
            string instance = inputHost ? lockPath : Path.Combine(profile, "editor.lock");
            CheckRegularPath(instance);
            using FileStream lease = LockProfile(instance, openPipe, initialPath, inputHost);
            if (lease == null) return 0;
            if (portable && !inputHost) DraftPortableUpdate.EnsureInputLauncher(executableDirectory);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.EnableVisualStyles();
            var ui = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ui);
            RimeLab OpenEngine()
            {
                PrepareUserProfile(originalProfile, user, portable ? null : Path.Combine(labAssets, "auxCode_filter.lua"));
                CopyFile(toneProcessor, Path.Combine(user, "lua", "xiaohe_tone.lua"));
                CopyFile(inlineAuxiliary, Path.Combine(user, "lua", "xiaohe_inline_aux.lua"));
                CopyFile(phoneticProcessor, Path.Combine(user, "lua", "ramrempad_pinyin.lua"));
                CopyFile(learningPolicy, Path.Combine(user, "lua", "ramrempad_learning.lua"));
                if (!smoke) Directory.CreateDirectory(logs);
                return new RimeLab(rime, shared, user, inputBuild, smoke ? "" : logs, false, staged,
                    RAMREMPadInputAssets.Prepare(user, inputBuild, CheckRegularPath));
            }
            (FileStream, RimeLab) OpenLocal()
            {
                // A disabled host may still be releasing its last editor connection.
                var owner = LockProfile(lockPath, openPipe, null, true);
                for (int attempt = 0; owner == null && attempt < 20; attempt++)
                {
                    Thread.Sleep(50);
                    owner = LockProfile(lockPath, openPipe, null, true);
                }
                if (owner == null) throw new InvalidOperationException("个人词库已由另一份 RAMREM 打开。");
                try { return (owner, OpenEngine()); }
                catch { owner.Dispose(); throw; }
            }
            string launcher = inputHost ? EngineChannel.Host : EngineChannel.Editor;
            using var appIcon = File.Exists(launcher) ? Icon.ExtractAssociatedIcon(launcher) : null;
            if (inputHost)
            {
                using var owner = OpenEngine();
                using var resident = new ResidentInput(owner, profile, smoke, !smoke && SystemInputHost.Configured,
                    () =>
                    {
                        if (smoke) return;
                        _ = Task.Run(() => TryForwardOpenRequest(openPipe, InputChanged));
                    });
                Application.Run(resident);
                reloadInput = resident.Reload;
                return 0;
            }
            string smokeLog = Path.Combine(local, inputSmoke ? "system-input-smoke.log" : "smoke.log");
            if (smoke)
            {
                CheckRegularPath(smokeLog);
                using var report = new StreamWriter(smokeLog) { AutoFlush = true };
                using var initial = OpenEngine();
                try { TypingWindow.VerifyPrivateShapeTable(initial, report.WriteLine); }
                catch (Exception error) { report.WriteLine(error); throw; }
            }
            if (inputSmoke)
            {
                using var report = new StreamWriter(smokeLog, append: true) { AutoFlush = true };
                using var transition = new EditorEngine(profile, OpenLocal, false, desktop);
                try { transition.VerifyTransition(report.WriteLine); }
                catch (Exception error) { report.WriteLine(error); throw; }
            }
            using var link = new EditorEngine(profile, OpenLocal, smoke || SystemInputHost.Configured, desktop);
            var engine = link.Root;
            using var windows = new EditorWindows(engine, profile, appIcon, smoke, link);
            if (inputSmoke)
            {
                using var report = new StreamWriter(smokeLog, append: true) { AutoFlush = true };
                using var testSystem = windows.CreateSystemHost();
                var editor = windows.Create();
                bool passed = false;
                editor.Shown += async (_, _) =>
                {
                    try
                    {
                        await TypingWindow.SystemComposition.VerifyAsync(engine, profile, editor, link, report.WriteLine);
                        await windows.VerifySystemLifecycle(editor, testSystem);
                        report.WriteLine("关闭编辑器窗口、后台词频输入、重新打开再关闭通过");
                        await link.VerifyResident(report.WriteLine);
                        passed = true;
                    }
                    catch (Exception error) { report.WriteLine(error); }
                    finally
                    {
                        if (!editor.IsDisposed) editor.Close();
                        windows.ExitThread();
                    }
                };
                Application.Run(windows);
                return passed ? 0 : 1;
            }
            if (smoke) return Smoke(windows, local, smokeLog);
            using var stopForwarding = new CancellationTokenSource();
            using var system = windows.CreateSystemHost();
            var first = windows.Create();
            if (initialPath != null) first.Shown += (_, _) => windows.Open(initialPath);
            first.Shown += async (_, _) =>
            {
                string notice = await system.UpgradeAfterLaunchAsync();
                if (notice != null && !first.IsDisposed && !first.Disposing) first.ShowInputUpdateNotice(notice);
            };
            _ = ListenForOpenRequests(openPipe, path =>
                ui.Post(_ => windows.Open(path), null), stopForwarding.Token);
            try { Application.Run(windows); }
            finally { stopForwarding.Cancel(); }
            return 0;
        }
        finally
        {
            if (smoke && !inputHost) RemoveSmokeProfile(local, profile);
        }
    }

    private sealed class EditorWindows(RimeLab engine, string profile, Icon icon, bool smoke, EditorEngine link) : ApplicationContext
    {
        private readonly List<TypingWindow> editors = new();
        private TypingWindow active;
        internal SystemInputHost CreateSystemHost() => new(engine, profile, () => active,
            null, smoke, smoke ? null : link);

        internal async Task VerifySystemLifecycle(TypingWindow initial, SystemInputHost system)
        {
            if (!smoke) throw new InvalidOperationException("请在隔离桌面验收。");
            if (!system.Running) throw new InvalidOperationException(system.StartupError ?? "输入法开关没有启动后台。");
            initial.Close();
            await Task.Yield();
            if (!initial.IsDisposed || editors.Count != 0 || active != null) throw new InvalidOperationException("编辑器未关闭。");
            await system.VerifyBackgroundInput();
            Open(null);
            await Task.Delay(80);
            if (active == null || active.IsDisposed || editors.Count != 1 || active.HasDraftLocalModelService)
                throw new InvalidOperationException("后台实例未能重新打开编辑器。");
            active.Close();
            await Task.Yield();
            await system.VerifyBackgroundInput();
        }

        internal TypingWindow Create(TypingWindow source = null, Point? drop = null)
        {
            if (!smoke && editors.Count == 0) DraftMarkdownAssociation.MigrateLegacyName();
            var session = engine.CreateSession();
            TypingWindow window = null;
            try
            {
                window = new TypingWindow(session);
                if (icon != null) { window.Icon = icon; window.ShowIcon = true; }
                if (smoke)
                {
                    window.ShowInTaskbar = false;
                    window.Enabled = false;
                    window.Opacity = 0;
                }
                window.AttachDraftWindows(editors, Create);
                window.InitializeDraftPersistence(profile, confirmClose: !smoke, restoreDrafts: source == null);
                window.UseOptionalDraftModel();
                if (source != null) window.PlaceNewDraftWindow(source, drop);
                window.Activated += (_, _) =>
                {
                    active = window;
                    SystemInputHost.Current?.EditorChanged();
                };
                window.FormClosed += (_, close) =>
                {
                    editors.Remove(window);
                    if (active == window) active = editors.Count == 0 ? null : editors[^1];
                    if (SystemInputHost.Current is { Running: true } system)
                    {
                        system.EditorChanged();
                        if (smoke && editors.Count == 0 && close.CloseReason == CloseReason.UserClosing) return;
                    }
                    if (!smoke && editors.Count == 0 && window.ClosingForUpdate) link.PrepareUpdate();
                    if (editors.Count == 0) ExitThread();
                };
                editors.Add(window);
                active = window;
                window.Show();
                return window;
            }
            catch
            {
                editors.Remove(window);
                active = source;
                window?.Dispose();
                session.Dispose();
                throw;
            }
        }

        internal void Open(string path)
        {
            if (path == InputChanged)
            {
                if (!smoke && link.Running && !SystemInputHost.Configured)
                    SystemInputHost.Current?.Stop();
                foreach (var window in editors.ToArray()) _ = window.RefreshSystemInputAsync();
                return;
            }
            if (path == null) { Create(active); return; }
            if (active == null) Create().Shown += (_, _) => active.OpenDraftPath(path);
            else active.OpenDraftPath(path);
        }
    }

    private static FileStream LockProfile(string lockPath, string openPipe, string initialPath, bool background)
    {
        try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            if (background || TryForwardOpenRequest(openPipe, initialPath)) return null;
            throw new InvalidOperationException("无法联系已打开的 RAMREMPad，请稍后重试。", error);
        }
    }

    private static bool TryForwardOpenRequest(string name, string path)
    {
        // A single NUL cannot be a file path and represents a launch without a document.
        byte[] message = Encoding.Unicode.GetBytes(path ?? "\0");
        if (message.Length > 65536) return false;
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
        try
        {
            pipe.Connect(3500);
            pipe.Write(message);
            return true;
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException) { return false; }
    }

    private static async Task ListenForOpenRequests(string name, Action<string> publish, CancellationToken stop)
    {
        byte[] message = new byte[65536];
        while (!stop.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Message,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var receive = CancellationTokenSource.CreateLinkedTokenSource(stop);
                receive.CancelAfter(TimeSpan.FromSeconds(3));
                int length = await pipe.ReadAsync(message, receive.Token).ConfigureAwait(false);
                if (length < 2 || (length & 1) != 0 || !pipe.IsMessageComplete) continue;
                string path = Encoding.Unicode.GetString(message, 0, length);
                if (path == "\0") publish(null);
                else if (path == InputChanged) publish(path);
                else if (path.IndexOf('\0') < 0 && Path.IsPathFullyQualified(path)) publish(path);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (InvalidOperationException) when (stop.IsCancellationRequested) { }
        }
    }

    private static void PrepareUserProfile(string from, string to, string rearFilter)
    {
        // The portable build ships the filter in input-data. A development
        // build uses its current source even with a previously staged schema.
        CopyDirectory(Path.Combine(from, "lua"), Path.Combine(to, "lua"), rearFilter);
        CopyDirectory(Path.Combine(from, "opencc"), Path.Combine(to, "opencc"));
        string fromDictionaries = Path.Combine(from, "dicts");
        string toDictionaries = Path.Combine(to, "dicts");
        const string english = "rime_ice.cn_en_flypy.txt";
        CheckRegularPath(fromDictionaries);
        CheckRegularPath(toDictionaries);
        Directory.CreateDirectory(toDictionaries);
        CopyFile(Path.Combine(fromDictionaries, english), Path.Combine(toDictionaries, english));
    }

    private static void CopyDirectory(string source, string destination, string rearFilter = null)
    {
        CheckRegularPath(source);
        CheckRegularPath(destination);
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            // Ignore optional input data left by an older installation.
            if (Path.GetFileNameWithoutExtension(file).Equals("fly_Chaifen", StringComparison.OrdinalIgnoreCase)) continue;
            string name = Path.GetFileName(file);
            CopyFile(rearFilter != null && name == "auxCode_filter.lua" ? rearFilter : file, Path.Combine(destination, name));
        }
        foreach (string directory in Directory.EnumerateDirectories(source))
        {
            if (Path.GetFileName(directory).Equals("aux_code", StringComparison.OrdinalIgnoreCase)) continue;
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static void CopyFile(string source, string destination)
    {
        CheckRegularPath(source);
        CheckRegularPath(destination);
        var sourceFile = new FileInfo(source);
        var destFile = new FileInfo(destination);
        if (!destFile.Exists || sourceFile.Length != destFile.Length || sourceFile.LastWriteTimeUtc != destFile.LastWriteTimeUtc)
            File.Copy(source, destination, true);
    }

    private static void CheckRegularPath(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("RAMREMPad 不能通过重定向目录加载应用配置：" + path);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static int Smoke(EditorWindows windows, string local, string logPath)
    {
        using var report = new StreamWriter(logPath, append: true) { AutoFlush = true };
        if (!SystemInputHost.HasSetup) throw new InvalidDataException("当前程序缺少内置系统输入组件。");
        report.WriteLine("同一份 RAMREMPad.dll 内含 Windows 输入组件，默认不启动输入后台");
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            string name = "RAMREMPad.Open.Smoke." + Guid.NewGuid().ToString("N");
            string path = Path.Combine(local, "示例 笔记.md");
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task listener = ListenForOpenRequests(name, value => received.TrySetResult(value), stop.Token);
            try
            {
                if (!TryForwardOpenRequest(name, path) || received.Task.WaitAsync(stop.Token).GetAwaiter().GetResult() != path)
                    throw new InvalidOperationException("同窗口打开文件的启动参数没有完整到达。");
                report.WriteLine("从资源管理器启动时，文件路径可交给当前窗口");
            }
            finally
            {
                stop.Cancel();
                listener.GetAwaiter().GetResult();
            }
        }
        bool passed = false;
        var window = windows.Create();
        window.Shown += (_, _) =>
        {
            if (window.HasDraftLocalModelService)
            {
                Report("未配置本地纠词时启动了模型服务");
                window.Close();
                return;
            }
            using var process = Process.GetCurrentProcess();
            Report($"默认启动无模型服务 · 编辑器工作集 {process.WorkingSet64 / 1048576.0:F1} MiB");
            window.RunDraftSmoke(Report, result => { passed = result; window.Close(); });
        };
        Application.Run(windows);
        return passed ? 0 : 1;

        void Report(string line)
        {
            report.WriteLine(line);
            Console.WriteLine(line);
        }
    }

    private static void RemoveSmokeProfile(string local, string profile)
    {
        string target = Path.GetFullPath(profile);
        if (!string.Equals(Path.GetDirectoryName(target), Path.GetFullPath(local), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(target).StartsWith("smoke-", StringComparison.Ordinal)) return;
        try
        {
            CheckRegularPath(local);
            CheckRegularPath(target);
            if (Directory.Exists(target)) Directory.Delete(target, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("未能清理测试目录：" + target);
        }
    }
}
