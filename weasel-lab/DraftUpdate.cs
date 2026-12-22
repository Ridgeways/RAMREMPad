using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

internal enum DraftUpdateMode { Installer, Portable, Development }

internal sealed record DraftRelease(Version Version, DraftUpdateMode Mode, long Size, string Digest)
{
    internal string Package => DraftUpdate.PackageName(Version, Mode);
    internal string DownloadRoot => $"https://github.com/Ridgeways/RAMREMPad/releases/download/v{Version}/";
}

internal static partial class DraftUpdate
{
    private const string Latest = "https://api.github.com/repos/Ridgeways/RAMREMPad/releases/latest";
    private const string Sums = "SHA256SUMS.txt";
    private const int MaxPackage = 256 * 1024 * 1024;
    internal static readonly Version Current = new(typeof(DraftUpdate).Assembly.GetName().Version.ToString(3));
    private static readonly HttpClient Web = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal static DraftUpdateMode DetectMode(string root)
    {
        if (!Directory.Exists(Path.Combine(root, "weasel-lab", "input-data"))) return DraftUpdateMode.Development;
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\RAMREMPad\Installer");
        string installed = key?.GetValue("InstallDirectory") as string;
        // Older per-user MSIs registered the shortcut component at this fixed location.
        if (string.IsNullOrEmpty(installed) && key?.GetValue("Shortcuts") is 1)
            installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "RAMREMPad");
        return installed != null && Path.TrimEndingDirectorySeparator(installed).Equals(
            Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)
            ? DraftUpdateMode.Installer : DraftUpdateMode.Portable;
    }

    // Source builds are updated in their original directory by the local build.
    internal static string PackageName(Version version, DraftUpdateMode mode) => mode switch
    {
        DraftUpdateMode.Portable => $"RAMREMPad-v{version}-windows-x64.zip",
        DraftUpdateMode.Installer => $"RAMREMPad-v{version}-windows-x64.msi",
        _ => null
    };

    internal static Version LocalBuildVersion(string root)
    {
        var assembly = System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(root, Library));
        if (assembly.Name != "RAMREMPad") throw new InvalidDataException();
        return new Version(assembly.Version.ToString(3));
    }

    internal static Version ParseVersion(string tag)
    {
        if (tag == null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) ||
            version.Build < 0 || version.Revision >= 0 || "v" + version != tag ||
            version.Major > 255 || version.Minor > 255 || version.Build > 65535)
            throw new InvalidDataException();
        return version;
    }

    // Never follow an arbitrary asset URL from release metadata. Construct the
    // two expected URLs from a validated numeric tag and fixed package names.
    internal static DraftRelease ParseRelease(string json, DraftUpdateMode mode, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var release = doc.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException();
        var version = ParseVersion(release.GetProperty("tag_name").GetString());
        if (version <= current) return null;
        if (mode == DraftUpdateMode.Development) return new DraftRelease(version, mode, 0, null);
        var assets = release.GetProperty("assets").EnumerateArray().ToArray();
        JsonElement Asset(string name) => assets.Single(item => item.GetProperty("name").GetString() == name);
        var file = Asset(PackageName(version, mode));
        long size = file.GetProperty("size").GetInt64();
        if (size <= 0 || size > MaxPackage || Asset(Sums).GetProperty("size").GetInt64() is <= 0 or > 65536)
            throw new InvalidDataException();
        string digest = file.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
        if (digest != null && (!digest.StartsWith("sha256:", StringComparison.Ordinal) || !IsHash(digest[7..])))
            throw new InvalidDataException();
        return new DraftRelease(version, mode, size, digest?[7..]);
    }

    private static bool IsHash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static string ReadChecksum(string sums, DraftRelease release)
    {
        string hash = null;
        foreach (string line in sums.Split('\n'))
        {
            string[] parts = line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || parts[1] != release.Package) continue;
            if (hash != null || !IsHash(parts[0])) throw new InvalidDataException();
            hash = parts[0];
        }
        if (hash == null || (release.Digest != null && !hash.Equals(release.Digest, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        return hash;
    }

    internal static bool AllowedRedirect(Uri uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true }
        && uri.UserInfo.Length == 0 && uri.IdnHost is "release-assets.githubusercontent.com"
            or "objects.githubusercontent.com" or "github-releases.githubusercontent.com";

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, CancellationToken token)
    {
        var destination = new Uri(url);
        for (int hop = 0; hop < 4; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, destination);
            request.Headers.UserAgent.ParseAdd("RAMREMPad");
            if (url == Latest) request.Headers.Accept.ParseAdd("application/vnd.github+json");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.OK) return response;
            using (response)
            {
                if (url != Latest && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                    AllowedRedirect(response.Headers.Location))
                    destination = response.Headers.Location;
                else throw new HttpRequestException();
            }
        }
        throw new HttpRequestException();
    }

    private static async Task<string> ReadTextAsync(HttpClient client, string url, int limit, CancellationToken token)
    {
        using var response = await GetAsync(client, url, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException();
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var text = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (text.Length + n > limit) throw new InvalidDataException();
            text.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length);
    }

    internal static async Task<DraftRelease> CheckAsync(DraftUpdateMode mode, CancellationToken token, HttpClient client = null)
    {
        string text = await ReadTextAsync(client ?? Web, Latest, 1024 * 1024, token).ConfigureAwait(false);
        return ParseRelease(text, mode, Current);
    }

    internal static async Task<string> DownloadAsync(DraftRelease release, string work,
        IProgress<int> progress, CancellationToken token, HttpClient client = null)
    {
        if (release.Package == null) throw new InvalidDataException("源码构建不下载公开安装包。");
        client ??= Web;
        string sums = await ReadTextAsync(client, release.DownloadRoot + Sums, 65536, token).ConfigureAwait(false);
        string expected = ReadChecksum(sums, release);
        using var response = await GetAsync(client, release.DownloadRoot + release.Package, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long size && size != release.Size) throw new InvalidDataException();
        using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new FileStream(Path.Combine(work, release.Package), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int count, previous = -1;
        while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > release.Size) throw new InvalidDataException();
            hasher.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            int percent = (int)(total * 100 / release.Size);
            if (percent != previous) progress?.Report(previous = percent);
        }
        if (total != release.Size || !expected.Equals(Convert.ToHexString(hasher.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        return expected;
    }
}
