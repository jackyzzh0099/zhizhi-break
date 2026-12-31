using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PixelMouse;

internal sealed class GitHubLimit(DateTimeOffset retryAt) : Exception
{
    internal DateTimeOffset RetryAt { get; } = retryAt;
}

internal sealed record GitHubRelease(Version Version, Uri Download, long Size, string Digest)
{
    private const string Repository = "jackyzzh0099/zhizhi-break";
    private const string Latest = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        DefaultRequestHeaders = { { "User-Agent", "ZhizhiBreak" } },
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };
    internal static readonly Version Current = Version.Parse(typeof(GitHubRelease).Assembly.GetName().Version!.ToString(3));

    internal static async Task<GitHubRelease?> Check(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await Client.GetAsync(Latest,timeout.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            var headers = response.Headers;
            var now = DateTimeOffset.UtcNow;
            if (headers.RetryAfter?.Delta is { } delay) throw new GitHubLimit(now + delay);
            if (headers.RetryAfter?.Date is { } retry) throw new GitHubLimit(retry);
            if (headers.TryGetValues("X-RateLimit-Remaining",out var remaining) && remaining.Contains("0") &&
                headers.TryGetValues("X-RateLimit-Reset",out var reset) && long.TryParse(reset.FirstOrDefault(),out long time))
                throw new GitHubLimit(DateTimeOffset.FromUnixTimeSeconds(time).AddSeconds(5));
            if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new GitHubLimit(now.AddHours(1));
        }
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false),Current);
    }

    internal static GitHubRelease? Parse(string json, Version installed)
    {
        using var doc = JsonDocument.Parse(json);
        var release = doc.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        var match = Regex.Match(tag,@"\A(?:zhizhi-break-)?v?([0-9]{1,5}\.[0-9]{1,5}(?:\.[0-9]{1,5})?)\z");
        if (!match.Success) throw new InvalidDataException("无法识别正式版标签。");
        string number = match.Groups[1].Value;
        var version = Version.Parse(number);
        if (version.Build < 0) version = new Version(version.Major,version.Minor,0);
        if (version <= installed) return null;

        string name = $"ZhizhiBreak-v{number}-win-x64.zip";
        string url = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
        var asset = release.GetProperty("assets").EnumerateArray().FirstOrDefault(a => a.GetProperty("name").GetString() == name);
        if (asset.ValueKind != JsonValueKind.Object || asset.GetProperty("state").GetString() != "uploaded" ||
            asset.GetProperty("browser_download_url").GetString() != url)
            throw new InvalidDataException($"v{version} 暂无可用的官方便携包。");
        long size = asset.GetProperty("size").GetInt64();
        if (size is <= 0 or > 256 * 1024 * 1024 || !asset.TryGetProperty("digest",out var digest) ||
            digest.GetString() is not string hash || !Regex.IsMatch(hash,@"\Asha256:[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException($"v{version} 的安装包信息不完整。");
        return new(version,new Uri(url),size,hash[7..]);
    }

    internal async Task<FileStream> Fetch(IProgress<int> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        token = timeout.Token;
        using var initial = await Client.GetAsync(Download,HttpCompletionOption.ResponseHeadersRead,token);
        using var redirected = (int)initial.StatusCode is >= 300 and < 400
            ? await Client.GetAsync(AssetRedirect(initial.Headers.Location),HttpCompletionOption.ResponseHeadersRead,token)
            : null;
        var response = redirected ?? initial;
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(token);
        var zip = new FileStream(Path.Combine(Path.GetTempPath(),Path.GetRandomFileName()),FileMode.CreateNew,
            FileAccess.ReadWrite,FileShare.None,81920,FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            await CopyVerified(input,zip,progress,token);
            return zip;
        }
        catch { zip.Dispose(); throw; }
    }

    internal static Uri AssetRedirect(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "",
            Host: "release-assets.githubusercontent.com" or "objects.githubusercontent.com" }
        ? uri : throw new InvalidDataException("已阻止非官方地址的下载。");

    internal async Task CopyVerified(Stream input, Stream output, IProgress<int> progress, CancellationToken token)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int last = -1;
        int count;
        while ((count = await input.ReadAsync(buffer,token).ConfigureAwait(false)) > 0)
        {
            total += count;
            if (total > Size) throw new InvalidDataException("安装包大小不符。");
            sha.AppendData(buffer,0,count);
            await output.WriteAsync(buffer.AsMemory(0,count),token).ConfigureAwait(false);
            int percent = (int)(total * 100 / Size);
            if (percent != last) progress.Report(last = percent);
        }
        if (total != Size || !Convert.ToHexString(sha.GetHashAndReset()).Equals(Digest,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包校验失败，已取消更新。");
        output.Position = 0;
    }
}
