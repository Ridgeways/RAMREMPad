using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

// The editor controls the optional Windows integration through EditorEngine.
// Only the independent RAMREM process owns the system composition and TSF pipe.
internal sealed partial class SystemInputHost : IDisposable
{
    private const string Key = @"Software\RAMREMPad\SystemInput";
    private const string LoginKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string LoginValue = "RAMREMPad.Input";
    private static readonly string App = EngineChannel.Host;
    private const string Setup = "RAMREMPad.InputSetup.exe";
    private static readonly string LoginCommand = $"\"{App}\" --input-host";
    private readonly string slot;
    private readonly RimeLab engine;
    private readonly string profile;
    private readonly Func<TypingWindow> editor;
    private readonly Action<Point> settings;
    private readonly EditorEngine link;
    private readonly Timer modelTimer;
    private TrialCloudDecoder borrowed;
    private int? borrowedLimit;
    private int borrowedRemPid;
    private readonly bool isolated;
    private bool testLogin;
    private TypingWindow.SystemComposition composition;
    private SystemInputPipe pipe;
    private string published;
    private System.Threading.EventWaitHandle ready;
    internal static SystemInputHost Current { get; private set; }
    internal bool Running => link?.Running ?? pipe != null;
    internal bool RecentInput => pipe?.RecentInput == true;
    internal bool Busy { get; private set; }
    internal string StartupError { get; private set; }

    private static string Read(string key, string name)
    {
        using var entry = Registry.CurrentUser.OpenSubKey(key);
        return entry?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    private static void Store(string key, string name, string value)
    {
        using var entry = Registry.CurrentUser.CreateSubKey(key);
        if (value == null) entry.DeleteValue(name, false);
        else entry.SetValue(name, value, RegistryValueKind.String);
    }

    private static bool EqualsPath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Owns(string path) => EqualsPath(path, App) || EqualsPath(path, EngineChannel.Editor);
    internal static bool Configured => Owns(Read(Key, "Host"));
    internal bool Enabled => isolated ? Running : Configured;
    internal bool AtLogin => isolated ? testLogin :
        EqualsPath(Read(LoginKey, LoginValue), LoginCommand) ||
        EqualsPath(Read(LoginKey, LoginValue), $"\"{EngineChannel.Editor}\" --input-host");
    internal static bool HasSetup => typeof(SystemInputHost).Assembly.GetManifestResourceInfo(Setup) != null;
    internal bool OtherCopy => !isolated && Read(Key, "Host") is { Length: > 0 } other && !Owns(other);

    internal SystemInputHost(RimeLab engine, string profile, Func<TypingWindow> editor,
        Action<Point> settings, bool isolated, EditorEngine link = null)
    {
        using var process = Process.GetCurrentProcess();
        slot = "Active." + process.SessionId;
        this.engine = engine;
        this.profile = profile;
        HasApplicationFiles = ApplicationDocumentFiles.MayHaveLinks(profile);
        this.editor = editor;
        this.settings = settings;
        this.link = link;
        this.isolated = isolated;
        if (link != null)
        {
            modelTimer = new Timer { Interval = 180 };
            modelTimer.Tick += (_, _) =>
            {
                PublishModel();
            };
            if (link.Running) modelTimer.Start();
        }
        Current = this;
    }

    internal void Start(bool editorConnected = true)
    {
        if (Running) return;
        if (link != null)
        {
            localDocuments?.Dispose();
            localDocuments = null;
            link.StartInput();
            modelTimer.Start();
            PublishModel();
            return;
        }
        try
        {
            composition = new TypingWindow.SystemComposition(engine, profile, editor);
            pipe = new SystemInputPipe(composition, settings: settings, documents: InputDocuments(editorConnected));
            StartupError = null;
            if (isolated) return;
            pipe.StartSearch();
            EditorChanged();
            published = $"{Environment.ProcessId}:{pipe.Name}";
            Store(Key, slot, published);
            ready = new System.Threading.EventWaitHandle(true, System.Threading.EventResetMode.ManualReset,
                @"Local\RAMREM.Ready.9c81e928831d419687c532cda901a927");
            ready.Set();
        }
        catch (Exception ex)
        {
            Stop();
            StartupError = "输入法启动失败 · " + ex.Message;
        }
    }

    internal void EditorChanged()
    {
        PublishModel();
        composition?.RefreshModel();
    }

    internal void SettingsChanged()
    {
        link?.UpdateSettings();
        composition?.ApplySettings();
    }

    private void PublishModel()
    {
        if (link == null || !Running) return;
        var window = editor();
        var decoder = window?.AvailableInputModel;
        int? limit = decoder == null ? null : window.InputSyllables;
        int remPid = decoder == null ? 0 : window.InputRemPid;
        try
        {
            if (decoder == borrowed && limit == borrowedLimit && remPid == borrowedRemPid && !link.ModelChanged) return;
            if (link.ModelChanged && HasApplicationFiles) DetachDocuments();
            link.Call(new(EngineOp.Model, Model: decoder == null ? null : window.DescribeInputModel()));
            borrowed = decoder;
            borrowedLimit = limit;
            borrowedRemPid = remPid;
            link.ModelChanged = false;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or Win32Exception or
            System.Security.Cryptography.CryptographicException or TimeoutException or OperationCanceledException)
        {
            borrowed = null;
            borrowedLimit = null;
            borrowedRemPid = 0;
        }
    }

    internal void BorrowModel(InputModel model) => composition?.BorrowModel(model);

    internal async Task VerifyBackgroundInput()
    {
        if (!isolated || !Running || editor() != null) throw new InvalidOperationException("后台输入未独立运行。");
        foreach (char k in "nq ")
        {
            var result = await composition.HandleAsync(new(300, 1, SystemInputCommand.Key, k, 0,
                new Rectangle(180, 140, 1, 20), () => true));
            if (!result.Handled || k == ' ' && result.Commit != "扭")
                throw new InvalidOperationException("关闭全部编辑器后用户词频丢失。");
        }
    }

    internal static void RestartForShapeTable()
    {
        if (Configured) Process.Start(new ProcessStartInfo(App, "--input-host") { UseShellExecute = false });
    }

    internal void Stop()
    {
        DetachDocuments();
        if (link != null)
        {
            modelTimer.Stop();
            borrowed = null;
            borrowedLimit = null;
            link.StopInput();
            return;
        }
        try
        {
            if (published != null && Read(Key, slot) == published) Store(Key, slot, null);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        ready?.Dispose();
        ready = null;
        published = null;
        pipe?.Dispose();
        pipe = null;
        composition?.Dispose();
        composition = null;
    }

    // The installer is part of this exact build. Do not load a second copy
    // from the application directory or require a separate installer update.
    // Preparing the helper and starting a process can take longer than painting
    // the entire dialog, even before the first asynchronous wait.
    private static Task<int> ComponentAsync(string operation) =>
        Task.Run(() => RunComponentAsync(operation));

    private static async Task<int> RunComponentAsync(string operation)
    {
        bool elevated = operation is "--install" or "--uninstall";
        using var image = typeof(SystemInputHost).Assembly.GetManifestResourceStream(Setup)
            ?? throw new InvalidOperationException("未找到内置的 Windows 输入组件，请更新 RAMREMPad。");
        var directory = Directory.CreateTempSubdirectory("RAMREMPad.Input.");
        string path = Path.Combine(directory.FullName, Setup);
        try
        {
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                image.CopyTo(output);
            // Keep the verified executable open without write/delete sharing
            // until the child has exited, including while the UAC dialog is open.
            using var file = File.OpenRead(path);
            image.Position = 0;
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(image), SHA256.HashData(file)))
                throw new InvalidDataException("Windows 输入组件校验失败。");
            var start = new ProcessStartInfo(path, operation)
            {
                WorkingDirectory = Environment.SystemDirectory, UseShellExecute = elevated,
                CreateNoWindow = !elevated, WindowStyle = ProcessWindowStyle.Hidden
            };
            if (elevated) start.Verb = "runas";
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Windows 组件管理器。");
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        finally
        {
            try { File.Delete(path); directory.Delete(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal const int Missing = 10, Outdated = 11, Incomplete = 12, UserDisabled = 13;
    private const int ProfilePending = 20, LayoutPending = 21, LayoutRejected = 22,
        ChangePending = 23, StateUnavailable = 24;

    // Registration, the account list and TSF's activation flags can become
    // visible at different times. Once Windows accepts the change, only read
    // back from fresh processes. Never retry elevation or a hard error.
    internal static async Task<int> ApplyUserChangeAsync(bool enable,
        Func<string, Task<int>> component, Func<int, Task> delay)
    {
        bool accepted = false;
        int code = 0;
        foreach (int milliseconds in new[] { 0, 80, 180, 320, 550, 950, 1500 })
        {
            if (milliseconds != 0) await delay(milliseconds);
            if (!accepted)
            {
                code = await component(enable ? "--enable" : "--disable");
                if (code is ProfilePending or LayoutPending or LayoutRejected) continue;
                if (code != 0) break;
                accepted = true;
            }
            code = await component("--user-status");
            if (code == (enable ? 0 : UserDisabled)) return 0;
            if (code is 0 or UserDisabled) code = ChangePending;
            if (code is not (ChangePending or StateUnavailable)) break;
        }
        return code;
    }

    internal static async Task VerifyComponentAsync()
    {
        if (!HasSetup || await ComponentAsync("--verify") != 0)
            throw new InvalidDataException("内置的 32 位或 64 位 Windows 输入组件校验失败。");
        await ReadStatusAsync(ComponentAsync);
    }

    private static InvalidOperationException ComponentError(string op, int code)
    {
        string action = op switch
        {
            "--install" => "安装", "--uninstall" => "卸载", "--enable" => "启用", "--disable" => "关闭", _ => "检查"
        };
        string reason = code switch
        {
            ProfilePending => "Windows 尚未识别 RAMREM 组件",
            LayoutPending => "Windows 尚未识别 RAMREM 中文配置",
            LayoutRejected => $"Windows 无法为当前账户{action} RAMREM",
            ChangePending => $"Windows 未确认 RAMREM 已{action}",
            StateUnavailable => "无法读取当前账户的 RAMREM 状态",
            _ => $"RAMREM {action}失败（0x{code:X8}）"
        };
        return new InvalidOperationException(reason);
    }

    private static async Task RunAsync(string op)
    {
        int code = op is "--enable" or "--disable"
            ? await ApplyUserChangeAsync(op == "--enable", ComponentAsync, Task.Delay)
            : await ComponentAsync(op);
        if (code != 0) throw ComponentError(op, code);
    }

    private static async Task<int> ReadStatusAsync(Func<string, Task<int>> component)
    {
        int code = await component("--status");
        if (code is ChangePending or StateUnavailable)
        {
            await Task.Delay(200);
            code = await component("--status");
        }
        // A partial account activation needs repair, not another UAC prompt.
        if (code == ChangePending) return UserDisabled;
        if (code is 0 or Missing or Outdated or Incomplete or UserDisabled) return code;
        throw ComponentError("--status", code);
    }

    internal async Task<int> StatusAsync() => isolated ? (Running ? 0 : Missing) :
        HasSetup ? await ReadStatusAsync(ComponentAsync) : throw new InvalidOperationException("缺少系统输入组件。");

    // Share only the read-only preview between settings windows. Every change
    // still checks the current installation and account immediately before use.
    private Task<int> settingsStatus;
    private long statusStarted;

    internal Task<int> SettingsStatusAsync()
    {
        if (isolated) return StatusAsync();
        if (componentUpgrade is { IsCompleted: false }) return StatusAfterUpgradeAsync();
        long now = Environment.TickCount64;
        if (settingsStatus == null || settingsStatus.IsCompleted &&
            (!settingsStatus.IsCompletedSuccessfully || now - statusStarted >= 30_000))
        {
            statusStarted = now;
            settingsStatus = StatusAsync();
        }
        return settingsStatus;
    }

    internal void SetLogin(bool enabled)
    {
        if (isolated) { testLogin = enabled; return; }
        if (enabled)
        {
            if (!Configured) throw new InvalidOperationException("请先启用系统输入法。");
            Store(LoginKey, LoginValue, LoginCommand);
        }
        else if (AtLogin) Store(LoginKey, LoginValue, null);
    }

    internal Task ChangeAsync(bool enable, bool login, bool remove = false) =>
        ApplyChangeAsync(enable, login, remove, repairStatus: null);

    // A maintenance button only acts on the already enabled input method.
    // Never commit a login switch or enable an unconfigured account here.
    internal Task RepairAsync(int displayedStatus) =>
        ApplyChangeAsync(enable: true, login: false, remove: false, repairStatus: displayedStatus);

    private async Task ApplyChangeAsync(bool enable, bool login, bool remove, int? repairStatus)
    {
        if (Busy) throw new InvalidOperationException("正在处理系统输入法设置。");
        // An isolated desktop exercises the same switch and engine without
        // registering a profile, publishing a pipe or changing login settings.
        if (isolated)
        {
            if (enable) Start(); else Stop();
            if (!repairStatus.HasValue) SetLogin(enable && login);
            return;
        }
        if (OtherCopy) throw new InvalidOperationException("另一份 RAMREMPad 已启用系统输入，请先在那份程序中关闭。");
        Busy = true;
        try
        {
            int status = await StatusAsync();
            if (repairStatus.HasValue && (status != repairStatus.Value || !Configured || OtherCopy))
                throw new InvalidOperationException("系统输入法状态已改变，请重新打开设置。");
            if (enable)
            {
                bool configuredBefore = Configured;
                bool disabledBefore = status == Missing ||
                    (status != 0 && await ComponentAsync("--user-status") == UserDisabled);
                if (status is Missing or Outdated or Incomplete) await RunAsync("--install");
                bool started = !Running;
                Start();
                if (!Running) throw new InvalidOperationException(StartupError);
                try
                {
                    await RunAsync("--enable");
                    if (!repairStatus.HasValue)
                    {
                        Store(Key, "Host", App);
                        SetLogin(login);
                    }
                }
                catch
                {
                    // A failed readback or preference write must not leave a
                    // newly added keyboard pointing to a stopped input host.
                    try
                    {
                        if (!configuredBefore && Configured) Store(Key, "Host", null);
                        if (disabledBefore && !OtherCopy &&
                            await ComponentAsync("--user-status") is 0 or ChangePending)
                            await RunAsync("--disable");
                    }
                    finally { if (started && !configuredBefore) Stop(); }
                    throw;
                }
            }
            else
            {
                if (status != Missing) await RunAsync("--disable");
                SetLogin(false);
                if (Configured) Store(Key, "Host", null);
                Stop();
                if (remove && status != Missing) await RunAsync("--uninstall");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("已取消 Windows 组件操作。", ex);
        }
        finally
        {
            settingsStatus = null;
            Busy = false;
        }
    }

    public void Dispose()
    {
        if (Current == this) Current = null;
        modelTimer?.Dispose();
        DetachDocuments();
        if (link == null) Stop();
        localDocuments?.Dispose();
        localDocuments = null;
    }
}
