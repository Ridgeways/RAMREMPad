using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class DraftUpdate
{
    private const string Host = "RAMREMPad.exe";
    private const string Library = "RAMREMPad.dll";
    private const string Runtime = "RAMREMPad.runtimeconfig.json";
    private const string UpdatedWork = "RAMREMPAD_UPDATED_WORK";
    private static readonly string Root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    private static (string Work, DraftRelease Release, string Hash)? pending;

    private static void NoLinks(string path)
    {
        for (string p = path; p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static string CreateWork(string profile)
    {
        string work = Path.Combine(Path.GetDirectoryName(profile), "updates", Guid.NewGuid().ToString("N"));
        NoLinks(work);
        Directory.CreateDirectory(work);
        return work;
    }

    // A work directory contains only this attempt's validated download and
    // helper. Never traverse a link or remove a backup after a failed rollback.
    internal static void Cleanup(string work)
    {
        if (work == null || !Guid.TryParseExact(Path.GetFileName(work), "N", out _) ||
            Path.GetFileName(Path.GetDirectoryName(work)) != "updates") return;
        try
        {
            NoLinks(work);
            if (!Directory.Exists(work)) return;
            foreach (string name in Directory.EnumerateFileSystemEntries(work, "*", new EnumerationOptions {
                RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }))
                if (File.GetAttributes(name).HasFlag(FileAttributes.ReparsePoint)) return;
            Directory.Delete(work, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static void PrepareHelper(string work)
    {
        foreach (string name in new[] { Host, Library, Runtime })
        {
            string source = Path.Combine(Root, name);
            NoLinks(source);
            File.Copy(source, Path.Combine(work, name));
        }
    }

    internal static void QueueInstall(string work, DraftRelease release, string hash) => pending = (work, release, hash);

    // Called only after a normal UI shutdown, after disposing the Rime engine
    // and releasing the active profile. No command line accepts a path or URL.
    internal static void StartPending()
    {
        if (pending is not { } plan) return;
        string id = Path.GetFileName(plan.Work);
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\RAMREMPad.Update." + id);
        var info = new ProcessStartInfo(Path.Combine(plan.Work, Host))
            { UseShellExecute = false, WorkingDirectory = plan.Work };
        info.ArgumentList.Add("--apply-update");
        info.ArgumentList.Add(Environment.ProcessId.ToString());
        info.ArgumentList.Add($"v{plan.Release.Version}");
        info.ArgumentList.Add(plan.Hash);
        using var helper = Process.Start(info);
        if (helper == null || !ready.WaitOne(TimeSpan.FromSeconds(12)))
            throw new IOException("更新助手未能启动。请重新打开 RAMREMPad 后重试。");
    }

    private static FileStream VerifiedPackage(string package, string expected)
    {
        NoLinks(package);
        var stream = File.OpenRead(package);
        try
        {
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabaseW(string path, IntPtr mode, out uint database);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint view);
    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(uint view, uint parameters);
    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetStringW(uint record, uint field, StringBuilder value, ref uint length);
    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(uint handle);

    internal static void ValidateInstaller(string path, Version version)
    {
        if (MsiOpenDatabaseW(path, IntPtr.Zero, out uint database) != 0) throw new InvalidDataException();
        try
        {
            Check("ProductName", "RAMREMPad");
            Check("UpgradeCode", "{4C7EB35A-9C20-421A-A286-292D7D6B83EB}");
            Check("ProductVersion", version.ToString(3));
        }
        finally { MsiCloseHandle(database); }

        void Check(string key, string expected)
        {
            string query = $"SELECT `Value` FROM `Property` WHERE `Property` = '{key}'";
            if (MsiDatabaseOpenViewW(database, query, out uint view) != 0) throw new InvalidDataException();
            uint row = 0;
            try
            {
                var value = new StringBuilder(128);
                uint length = (uint)value.Capacity;
                if (MsiViewExecute(view, 0) != 0 || MsiViewFetch(view, out row) != 0 ||
                    MsiRecordGetStringW(row, 1, value, ref length) != 0 || value.ToString() != expected)
                    throw new InvalidDataException();
            }
            finally { if (row != 0) MsiCloseHandle(row); MsiCloseHandle(view); }
        }
    }

    internal static int RunInstaller(string package, string expected, Version version)
    {
        using var file = VerifiedPackage(package, expected);
        ValidateInstaller(package, version);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = false };
        foreach (string arg in new[] { "/i", package, "/passive", "/norestart" }) start.ArgumentList.Add(arg);
        using var installer = Process.Start(start) ?? throw new IOException();
        installer.WaitForExit();
        return installer.ExitCode;
    }

    internal static int Apply(string[] args)
    {
        // Only the private copy in a fresh staging directory may perform an
        // update, and only after a handshake with the running original app.
        string id = Path.GetFileName(Root);
        var root = Directory.GetParent(Root)?.Parent?.Parent?.Parent?.FullName;
        if (root == null || !Guid.TryParseExact(id, "N", out _) || !IsHash(args[3]) ||
            !int.TryParse(args[1], out int pid) ||
            !Root.Equals(Path.Combine(root, "ramrempad", ".local", "updates", id), StringComparison.OrdinalIgnoreCase))
            return 1;
        var version = ParseVersion(args[2]);
        var mode = DetectMode(root);
        if (mode == DraftUpdateMode.Development || version <= Current) return 1;
        NoLinks(Root);
        string host = Path.Combine(root, Host);
        using var parent = Process.GetProcessById(pid);
        if (!host.Equals(parent.MainModule?.FileName, StringComparison.OrdinalIgnoreCase)) return 1;
        using var ready = EventWaitHandle.OpenExisting(@"Local\RAMREMPad.Update." + id);
        ready.Set();
        if (!parent.WaitForExit(60000)) return 1;

        string package = Path.Combine(Root, PackageName(version, mode));
        bool done = false;
        try
        {
            // Closing the editor disconnects the input process. Wait for it to
            // finish writing the shared user dictionary before updating files.
            FileStream Acquire(string name)
            {
                string path = Path.Combine(root, "ramrempad", ".local", "profile", name);
                NoLinks(path);
                for (int i = 0; ; i++)
                {
                    try { return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                    catch (IOException error) when (i < 50 && (error.HResult & 0xffff) is 32 or 33)
                    { Thread.Sleep(100); }
                }
            }
            using var editorLease = Acquire("editor.lock");
            using var lease = Acquire("instance.lock");
            if (mode == DraftUpdateMode.Portable)
            {
                using var file = VerifiedPackage(package, args[3]);
                DraftPortableUpdate.Install(root, package, Root, version);
            }
            else
            {
                int result = RunInstaller(package, args[3], version);
                if (result == 3010)
                {
                    MessageBox.Show("更新已安装，重启 Windows 后生效。", "RAMREMPad");
                    return 0;
                }
                if (result != 0) throw new IOException();
            }
            done = AssemblyName.GetAssemblyName(Path.Combine(root, Library)).Version.ToString(3) == version.ToString();
            if (!done) throw new InvalidDataException();
        }
        catch (Exception error)
        {
            if (error.InnerException is AggregateException || !File.Exists(host))
            {
                MessageBox.Show("无法完整还原程序，已保留更新目录，个人资料未删除。\n" + Root, "RAMREMPad");
                return 1;
            }
            MessageBox.Show("更新未完成。请关闭占用程序文件的窗口，稍后再试。", "RAMREMPad");
        }

        var restart = new ProcessStartInfo(host) { UseShellExecute = false, WorkingDirectory = root };
        restart.Environment[UpdatedWork] = id;
        using var restarted = Process.Start(restart);
        if (restarted == null) throw new IOException("更新后未能启动编辑器。请重新打开 RAMREMPad。");
        try { restarted.WaitForInputIdle(10000); }
        catch (InvalidOperationException) { /* A forwarded launch can exit immediately. */ }
        return done ? 0 : 1;
    }

    internal static void CleanupAfterRestart()
    {
        string id = Environment.GetEnvironmentVariable(UpdatedWork);
        Environment.SetEnvironmentVariable(UpdatedWork, null);
        if (!Guid.TryParseExact(id, "N", out _)) return;
        string work = Path.Combine(Root, "ramrempad", ".local", "updates", id);
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 6 && Directory.Exists(work); i++)
            {
                await Task.Delay(500).ConfigureAwait(false);
                Cleanup(work);
            }
        });
    }
}
