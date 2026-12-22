using System;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

internal sealed partial class SystemInputHost
{
    private const string CheckedBundle = "CheckedInputBundle";
    private Task<string> componentUpgrade;

    // Only the primary editor calls this after showing its first window. This
    // also covers direct MSI installs, portable replacements and delayed reboots.
    internal Task<string> UpgradeAfterLaunchAsync() => componentUpgrade ??= CheckBundleAsync();

    private async Task<int> StatusAfterUpgradeAsync()
    {
        await componentUpgrade;
        return await SettingsStatusAsync();
    }

    private async Task<string> CheckBundleAsync()
    {
        bool OwnsInput() => Current == this && Configured &&
            editor() is { IsDisposed: false, Disposing: false, ClosingForUpdate: false };

        try
        {
            if (isolated || link == null || !HasSetup || !OwnsInput()) return null;
            // The editor and the registered DLLs do not necessarily change in
            // the same release. An unchanged bundle needs no helper process.
            string bundle = await Task.Run(() =>
            {
                using var image = typeof(SystemInputHost).Assembly.GetManifestResourceStream(Setup);
                return Convert.ToHexString(SHA256.HashData(image));
            });
            if (Busy || !OwnsInput() || Read(Key, CheckedBundle) == bundle) return null;
            Busy = true;
            try
            {
                return await UpgradeRegisteredAsync(OwnsInput, ComponentAsync, () => Store(Key, CheckedBundle, bundle));
            }
            finally
            {
                settingsStatus = null;
                Busy = false;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or
            InvalidOperationException or UnauthorizedAccessException or System.Security.SecurityException or CryptographicException)
        {
            return "系统输入法组件检查或更新失败，可在「设置 → 输入」重试";
        }
    }

    internal static async Task<string> UpgradeRegisteredAsync(Func<bool> ownsInput,
        Func<string, Task<int>> component, Action remember)
    {
        if (!ownsInput()) return null;
        int status = await ReadStatusAsync(component);
        if (!ownsInput()) return null;
        if (status is not (Outdated or Incomplete))
        {
            remember();
            return status == Missing ? "未找到系统输入法组件，可在「设置 → 输入」修复" : null;
        }

        // --status checks the machine files before the per-user activation.
        // A disabled account must never be re-enabled as a side effect.
        int account = await component("--user-status");
        if (!ownsInput()) return null;
        if (account == UserDisabled) { remember(); return null; }
        if (account != 0) throw ComponentError("--user-status", account);

        // A cancelled UAC prompt must not recur on every launch. Keep manual
        // repair available, even if the editor closes during the prompt.
        remember();
        try
        {
            int code = await component("--install");
            if (code != 0) throw ComponentError("--install", code);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return "已取消系统输入法组件更新，可在「设置 → 输入」重试";
        }
        if (!ownsInput()) return null;
        return await ReadStatusAsync(component) == 0
            ? "系统输入法组件已更新"
            : "系统输入法组件仍需处理，请查看「设置 → 输入」";
    }
}
