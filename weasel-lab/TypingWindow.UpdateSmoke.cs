using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    // Exercise the same request and verification path without network access.
    private sealed class UpdateFixture(string metadata, string checksums, byte[] package) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (request.Method != HttpMethod.Get || request.Content != null || request.Headers.Authorization != null ||
                request.RequestUri.Scheme != "https" || request.RequestUri.Query != "") throw new InvalidDataException();
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = request.RequestUri.AbsolutePath switch
            {
                "/repos/Ridgeways/RAMREMPad/releases/latest" => new StringContent(metadata),
                var path when path.EndsWith("/SHA256SUMS.txt") => new StringContent(checksums),
                var path when path.EndsWith("-windows-x64.zip") => new ByteArrayContent(package),
                _ => throw new InvalidDataException()
            };
            return Task.FromResult(response);
        }
    }

    private void VerifyDraftUpdates(Action<bool, string> require)
    {
        using var prompt = CreateDraftMessage("更新", "检查更新", DraftMessageKind.Update);
        require(prompt.AcceptButton.DialogResult == DialogResult.Yes && prompt.CancelButton.DialogResult == DialogResult.Cancel &&
            DraftMessageShortcut(DraftMessageKind.Update, Keys.Y) == DialogResult.None, "更新确认或取消操作错误");
        using var progress = CreateDraftMessage("检查中", "检查更新", DraftMessageKind.Progress);
        require(progress.CancelButton.DialogResult == DialogResult.Cancel, "无法取消下载");
        var version = new Version(DraftUpdate.Current.Major, DraftUpdate.Current.Minor, DraftUpdate.Current.Build + 1);
        const DraftUpdateMode mode = DraftUpdateMode.Portable;
        string archive = DraftUpdate.PackageName(version, mode);
        string msi = DraftUpdate.PackageName(version, DraftUpdateMode.Installer);
        byte[] data = Encoding.UTF8.GetBytes("fixture");
        string sha = Convert.ToHexString(SHA256.HashData(data));
        string manifest = sha + "  " + archive + "\n";
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            tag_name = "v" + version, draft = false, prerelease = false, assets = new[] {
                new { name = archive, size = data.Length, digest = "sha256:" + sha },
                new { name = msi, size = data.Length, digest = "sha256:" + sha },
                new { name = "SHA256SUMS.txt", size = manifest.Length, digest = "" }
            }
        });
        var release = DraftUpdate.ParseRelease(json, mode, DraftUpdate.Current);
        RememberUpdateCheck(release);
        require(CheckedToday() && availableUpdate == version, "新版提示或当日检查记录未保存");
        CancelAutomaticUpdateCheck();
        require(availableUpdate == null, "关闭自动检查后仍显示新版提示");
        File.SetLastWriteTime(UpdateStamp, DateTime.Today.AddDays(-1));
        require(!CheckedToday(), "次日启动应重新检查");
        File.Delete(UpdateStamp);
        require(DraftUpdate.ParseRelease(json, mode, version) == null &&
            DraftUpdate.ParseRelease(json, mode, new Version(version.Major + 1, 0, 0)) == null &&
            DraftUpdate.ParseRelease(json, DraftUpdateMode.Installer, DraftUpdate.Current).Package == msi &&
            DraftUpdate.ParseRelease(json, DraftUpdateMode.Development, DraftUpdate.Current).Package == msi &&
            release.Package == archive && DraftUpdate.ReadChecksum(manifest, release) == sha, "安装渠道或版本比较错误");
        require(DraftUpdate.AllowedRedirect(new Uri("https://release-assets.githubusercontent.com/")) &&
            !DraftUpdate.AllowedRedirect(new Uri("https://release-assets.githubusercontent.com.example.org/")) &&
            !DraftUpdate.AllowedRedirect(new Uri("http://release-assets.githubusercontent.com/")), "更新重定向限制异常");
        void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("接受了无效的更新数据");
        }
        Reject(() => DraftUpdate.ParseVersion("v1.0.0-beta"));
        Reject(() => DraftUpdate.ParseRelease(json.Replace("false", "true"), mode, DraftUpdate.Current));
        Reject(() => DraftUpdate.ReadChecksum(manifest + manifest, release));
        Reject(() => DraftUpdate.ReadChecksum(manifest.Replace(archive, msi), release));
        Reject(() => DraftUpdate.ReadChecksum(manifest.Replace(sha, new string('0', 64)), release));

        string sandbox = Path.Combine(UpdateProfile, "update-smoke");
        string Attempt() => Directory.CreateDirectory(Path.Combine(sandbox, Guid.NewGuid().ToString("N"))).FullName;
        using var client = new HttpClient(new UpdateFixture(json, manifest, data));
        var checkedRelease = DraftUpdate.CheckAsync(mode, CancellationToken.None, client).GetAwaiter().GetResult();
        string Fetch(string dir) => DraftUpdate.DownloadAsync(checkedRelease, dir, null, CancellationToken.None, client)
            .GetAwaiter().GetResult();
        string attempt = Attempt();
        require(Fetch(attempt) == sha && File.ReadAllBytes(Path.Combine(attempt, archive)).SequenceEqual(data),
            "更新包下载或校验错误");
        data[0] ^= 1;
        Reject(() => Fetch(Attempt()));
        DraftPortableUpdate.Verify(require, sandbox);
    }
}
