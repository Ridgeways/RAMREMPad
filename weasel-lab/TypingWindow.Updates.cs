using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private static CancellationTokenSource backgroundUpdateCheck;
    private static Version availableUpdate;
    private static bool manualUpdateActive;
    private bool updateCloseApproved;
    private ClosedFile[] updateReopenFiles;
    private string UpdateProfile => Path.GetDirectoryName(draftPreferencesPath);
    private string UpdateStamp => Path.Combine(UpdateProfile, "update-check.txt");

    private bool CheckedToday()
    {
        CheckDraftRecoveryPath(UpdateStamp);
        return File.Exists(UpdateStamp) && File.GetLastWriteTime(UpdateStamp).Date == DateTime.Today;
    }

    private void RememberUpdateCheck(DraftRelease release)
    {
        availableUpdate = release?.Version;
        foreach (var window in draftWindows.ToArray())
            if (!window.IsDisposed) window.UpdateDraftFooter();
        try
        {
            CheckDraftRecoveryPath(UpdateStamp);
            WriteDraftAtomically(UpdateStamp, System.Text.Encoding.ASCII.GetBytes(release?.Version.ToString() ?? ""),
                DraftFileDigest(UpdateStamp));
        }
        catch (Exception error) when (IsFileError(error)) { }
    }

    private void CancelAutomaticUpdateCheck()
    {
        backgroundUpdateCheck?.Cancel();
        availableUpdate = null;
        foreach (var window in draftWindows.ToArray())
            if (!window.IsDisposed) window.UpdateDraftFooter();
    }

    private async void StartDraftUpdateCheck()
    {
        if (!DraftCheckUpdates || manualUpdateActive || backgroundUpdateCheck != null) return;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        backgroundUpdateCheck = cancel;
        try
        {
            // Let initial rendering, file restoration and input startup finish first.
            await Task.Delay(3500, cancel.Token);
            if (!DraftCheckUpdates || IsDisposed || manualUpdateActive) return;
            if (CheckedToday())
            {
                // A reminder can survive a restart. Never install from this cache.
                if (new FileInfo(UpdateStamp).Length <= 32 && Version.TryParse(File.ReadAllText(UpdateStamp), out var cached)
                    && cached > DraftUpdate.Current)
                {
                    availableUpdate = cached;
                    UpdateDraftFooter();
                }
                return;
            }
            var mode = DraftUpdate.DetectMode(AppContext.BaseDirectory);
            var release = await DraftUpdate.CheckAsync(mode, cancel.Token);
            if (!IsDisposed && !cancel.IsCancellationRequested && DraftCheckUpdates) RememberUpdateCheck(release);
        }
        catch (Exception) { /* Offline startup is silent. Manual checks expose failures. */ }
        finally { if (backgroundUpdateCheck == cancel) backgroundUpdateCheck = null; }
    }

    private async void CheckDraftUpdates()
    {
        if (manualUpdateActive || IsDisposed || draftPreferencesPath == null) return;
        manualUpdateActive = true;
        backgroundUpdateCheck?.Cancel();
        string work = null;
        bool downloading = false;
        try
        {
            var mode = DraftUpdate.DetectMode(AppContext.BaseDirectory);
            var release = await WithUpdateProgress("正在检查更新", $"当前版本 {DraftUpdate.Current}",
                TimeSpan.FromSeconds(25), (token, _) => DraftUpdate.CheckAsync(mode, token));
            if (IsDisposed) return;
            RememberUpdateCheck(release);
            if (release == null)
            {
                ShowDraftMessage($"当前版本 {DraftUpdate.Current}，暂无更新的正式版。", "检查更新");
                return;
            }
            bool development = mode == DraftUpdateMode.Development;
            string detail = development ? "将单独安装公开版，保留当前开发目录和窗口。" :
                "重启前会逐一确认所有窗口中未保存的更改。";
            string size = $"{release.Size / 1048576.0:0.#} MB";
            if (ShowDraftMessage($"当前版本 {DraftUpdate.Current}，下载大小 {size}。\n{detail}",
                $"发现新版本 {release.Version}", development ? DraftMessageKind.Install : DraftMessageKind.Update)
                != DialogResult.Yes) return;
            if (!development && HasPendingUpdateInput()) return;

            downloading = true;
            work = DraftUpdate.CreateWork(UpdateProfile);
            string hash = await WithUpdateProgress($"正在下载 {release.Version}", $"准备下载  ·  {size}",
                TimeSpan.FromMinutes(10), (token, progress) =>
                    DraftUpdate.DownloadAsync(release, work, progress, token));
            if (IsDisposed) return;
            if (development)
            {
                string file = Path.Combine(work, release.Package);
                int result = await Task.Run(() => DraftUpdate.RunInstaller(file, hash, release.Version));
                if (!IsDisposed) ShowDraftMessage(result switch
                {
                    0 => "公开版已安装，可从开始菜单打开。当前开发版保持不变。",
                    3010 => "公开版已安装，重启 Windows 后生效。",
                    1602 => "已取消安装。",
                    _ => $"Windows 安装程序未能完成安装（{result}）。"
                }, "安装公开版");
                return;
            }
            if (mode == DraftUpdateMode.Installer)
                DraftUpdate.ValidateInstaller(Path.Combine(work, release.Package), release.Version);
            DraftUpdate.PrepareHelper(work);
            if (!CloseForUpdate()) return;
            DraftUpdate.QueueInstall(work, release, hash);
            work = null; // The out-of-process installer now owns this directory.
        }
        catch (OperationCanceledException error)
        {
            if (!IsDisposed && error is not UpdateDismissed)
                ShowDraftMessage("连接超时，请稍后重试。", "检查更新");
        }
        catch (Exception error)
        {
            if (IsDisposed) return;
            string reason = error switch
            {
                HttpRequestException => "无法连接 GitHub 发布服务，请检查网络后重试。",
                InvalidDataException => "发布信息或安装包未通过校验，已停止更新。",
                IOException or UnauthorizedAccessException => "无法读写更新文件，请检查目录权限和可用空间。",
                _ => "无法完成版本检查或准备安装，请稍后重试。"
            };
            ShowDraftMessage(reason, downloading ? "更新未完成" : "检查更新失败");
        }
        finally
        {
            manualUpdateActive = false;
            DraftUpdate.Cleanup(work);
        }
    }

    private sealed class UpdateDismissed : OperationCanceledException { }

    private async Task<T> WithUpdateProgress<T>(string title, string initial, TimeSpan timeout,
        Func<CancellationToken, IProgress<int>, Task<T>> run)
    {
        using var cancel = new CancellationTokenSource(timeout);
        using var dialog = CreateDraftMessage(initial, title, DraftMessageKind.Progress);
        var label = dialog.Body;
        var progress = new Progress<int>(percent =>
        {
            if (!label.IsDisposed) label.Text = percent == 100 ? "正在校验安装包…" : $"已下载 {percent}%";
        });
        Task<T> running = null;
        dialog.Shown += (_, _) =>
        {
            running = run(cancel.Token, progress);
            _ = running.ContinueWith(_ =>
            {
                if (!dialog.IsDisposed && dialog.Visible) dialog.DialogResult = DialogResult.OK;
            }, TaskScheduler.FromCurrentSynchronizationContext());
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || running == null)
        {
            cancel.Cancel();
            // Let the worker release any open files before cleaning up the attempt.
            if (running != null) try { await running; } catch (Exception) { }
            throw new UpdateDismissed();
        }
        return await running;
    }

    private bool HasPendingUpdateInput()
    {
        if (!draftWindows.Any(window => !window.IsDisposed && window.lab.Input().Length != 0)) return false;
        ShowDraftMessage("请先完成候选框中的输入，再更新。已保留当前输入和所有窗口。", "还有未上屏的内容");
        return true;
    }

    private bool CloseForUpdate()
    {
        if (HasPendingUpdateInput()) return false;
        var windows = OtherDraftWindows.Append(this).ToArray();
        // Resolve all decisions before closing the first window. A cancelled
        // Save As, or a new edit during a modal prompt, vetoes the entire restart.
        var texts = windows.SelectMany(window => window.draftTabs)
            .ToDictionary(tab => tab, tab => tab.Document.DocumentText);
        foreach (var window in windows)
            if (window.IsDisposed || !window.ConfirmCloseDraftTabs()) return false;
        if (windows.Length != draftWindows.Count || windows.Any(window => window.IsDisposed ||
            !draftWindows.Contains(window) || window.lab.Input().Length != 0 ||
            window.draftTabs.Any(tab => !texts.TryGetValue(tab, out var text) || text != tab.Document.DocumentText)))
        {
            ShowDraftMessage("确认期间窗口或内容发生了变化，请核对后重新更新。", "已暂停更新");
            return false;
        }
        updateReopenFiles = windows.SelectMany(window => window.OpenFilesForRestart()).ToArray();
        try
        {
            foreach (var window in windows)
            {
                window.updateCloseApproved = true;
                window.Close();
                if (!window.IsDisposed) return false;
            }
            return true;
        }
        finally
        {
            foreach (var window in windows) window.updateCloseApproved = false;
            updateReopenFiles = null;
        }
    }
}
