using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
/// 猫娘音乐电脑端更新源：读取 hbnb66619/KaMusic-Moe 的发布页与 Velopack 发布清单，
/// 并用多线程分段下载更新包（默认 8 线程，可在设置中调整）。
/// </summary>
internal sealed partial class MoeDesktopUpdateSource : IUpdateSource
{
    internal const string RepositoryUrl = "https://github.com/hbnb66619/KaMusic-Moe";
    internal const string ReleasesUrl = RepositoryUrl + "/releases";
    internal const string ReleasesAtomUrl = ReleasesUrl + ".atom";
    internal const string PackageId = "KugouAvaloniaPlayer";
    internal const int MinThreads = 1;
    internal const int MaxThreads = 16;
    internal const int DefaultThreads = 8;
    // 安卓端也会发只有 APK 的版本，探测上限要留足，避免电脑端版本被连续几个安卓标签挤出窗口。
    private const int MaxReleasePagesToProbe = 12;

    private readonly IHttpClientFactory _clients;
    private readonly Func<int> _threads;
    private readonly ConcurrentDictionary<string, string> _downloadUrls = new(StringComparer.OrdinalIgnoreCase);

    public MoeDesktopUpdateSource(IHttpClientFactory clients, Func<int> threads)
    {
        _clients = clients ?? throw new ArgumentNullException(nameof(clients));
        _threads = threads ?? throw new ArgumentNullException(nameof(threads));
    }

    internal static string CurrentRid
    {
        get
        {
            var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
                : "linux";
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "x64"
            };
            return $"{os}-{arch}";
        }
    }

    internal static string FeedAssetName(string rid) => $"releases.{rid}.json";

    public async Task<VelopackAssetFeed> GetReleaseFeed(
        IVelopackLogger logger, string? appId, string channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        using var client = CreateClient();
        var assets = await FetchFeedAsync(client, CurrentRid, CancellationToken.None).ConfigureAwait(false);
        return new VelopackAssetFeed { Assets = assets.ToArray() };
    }

    public async Task DownloadReleaseEntry(
        IVelopackLogger logger, VelopackAsset releaseEntry, string localFile, Action<int> progress,
        CancellationToken cancelToken = default)
    {
        if (string.IsNullOrWhiteSpace(releaseEntry.FileName) ||
            !_downloadUrls.TryGetValue(releaseEntry.FileName, out var url))
            throw new InvalidOperationException($"未知的更新包 {releaseEntry.FileName}，请重新检查更新。");

        using var client = CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        var threads = ResolveThreads(_threads());
        await DownloadAsync(client, url, releaseEntry.Size, localFile, threads, progress, cancelToken).ConfigureAwait(false);
    }

    private HttpClient CreateClient()
    {
        var client = _clients.CreateClient(nameof(MoeDesktopUpdateSource));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KA-Music/desktop");
        return client;
    }

    internal async Task<IReadOnlyList<VelopackAsset>> FetchFeedAsync(HttpClient client, string rid, CancellationToken token)
    {
        var atom = await client.GetStringAsync(ReleasesAtomUrl, token).ConfigureAwait(false);
        var tags = ParseAtomTags(atom);
        var probed = 0;
        foreach (var tag in tags)
        {
            if (probed++ >= MaxReleasePagesToProbe)
                break;

            var encodedTag = Uri.EscapeDataString(tag);
            var feedUrl = $"{ReleasesUrl}/download/{encodedTag}/{FeedAssetName(rid)}";
            using var response = await client.GetAsync(feedUrl, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                continue;
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var feed = VelopackAssetFeed.FromJson(json.TrimStart('\uFEFF'));
            var assets = new List<VelopackAsset>();
            foreach (var asset in feed.Assets ?? [])
            {
                if (asset is null || asset.Type != VelopackAssetType.Full)
                    continue;
                if (string.IsNullOrWhiteSpace(asset.FileName) ||
                    asset.FileName.IndexOfAny(['/', '\\']) >= 0 ||
                    !asset.FileName.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.IsNullOrWhiteSpace(asset.PackageId))
                    asset.PackageId = PackageId;
                _downloadUrls[asset.FileName] = $"{ReleasesUrl}/download/{encodedTag}/{Uri.EscapeDataString(asset.FileName)}";
                assets.Add(asset);
            }

            if (assets.Count > 0)
                return assets;
        }
        return [];
    }

    internal static IReadOnlyList<string> ParseAtomTags(string atom)
    {
        var tags = new List<(string Tag, MoeDesktopVersion Version)>();
        foreach (Match match in AtomTagRegex().Matches(atom))
        {
            var tag = WebUtility.HtmlDecode(match.Groups["tag"].Value).Trim();
            if (MoeDesktopVersion.TryParseTag(tag, out var version))
                tags.Add((tag, version));
        }
        return tags
            .OrderByDescending(item => item.Version)
            .Select(item => item.Tag)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [GeneratedRegex("href=\"https://github\\.com/hbnb66619/KaMusic-Moe/releases/tag/(?<tag>[^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex AtomTagRegex();

    internal static int ResolveThreads(int configured) =>
        configured <= 0 ? DefaultThreads : Math.Clamp(configured, MinThreads, MaxThreads);

    internal static async Task DownloadAsync(
        HttpClient client, string url, long expectedSize, string localFile, int threads,
        Action<int> progress, CancellationToken token)
    {
        var directory = Path.GetDirectoryName(localFile);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var part = localFile + ".segments";
        TryDelete(part);
        try
        {
            var (supportsRanges, probedTotal) = await ProbeAsync(client, url, token).ConfigureAwait(false);
            var total = expectedSize > 0 ? expectedSize : probedTotal;
            if (expectedSize > 0 && probedTotal > 0 && expectedSize != probedTotal)
                throw new InvalidDataException("更新包大小与发布信息不一致。");

            var reported = new StrongBoxInt(-1);
            void Report(long received)
            {
                var percent = total > 0 ? (int)Math.Min(99, received * 100 / total) : 0;
                var last = Interlocked.Exchange(ref reported.Value, percent);
                if (last != percent)
                    progress(percent);
            }

            Report(0);
            if (threads > 1 && supportsRanges && total > 0)
                await DownloadParallelAsync(client, url, part, total, threads, Report, token).ConfigureAwait(false);
            else
                await DownloadSingleAsync(client, url, part, total, Report, token).ConfigureAwait(false);

            var actual = new FileInfo(part).Length;
            if (total > 0 && actual != total)
                throw new InvalidDataException("更新包下载不完整。");

            File.Move(part, localFile, overwrite: true);
            progress(100);
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    private sealed class StrongBoxInt(int value)
    {
        public int Value = value;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 忽略清理失败
        }
    }

    internal static async Task<(bool SupportsRanges, long Total)> ProbeAsync(
        HttpClient client, string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PartialContent)
            return (true, response.Content.Headers.ContentRange?.Length ?? 0);
        if (response.IsSuccessStatusCode)
            return (false, response.Content.Headers.ContentLength ?? 0);
        response.EnsureSuccessStatusCode();
        return (false, 0);
    }

    private static async Task DownloadSingleAsync(
        HttpClient client, string url, string part, long total, Action<long> report, CancellationToken token)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var expected = total > 0 ? total : response.Content.Headers.ContentLength.GetValueOrDefault();
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[65536];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            received += read;
            report(received);
            if (expected > 0 && received > expected)
                throw new InvalidDataException("更新包超过预期大小。");
        }
        if (received == 0 || (expected > 0 && received != expected))
            throw new InvalidDataException("更新包下载不完整。");
    }

    private static async Task DownloadParallelAsync(
        HttpClient client, string url, string part, long total, int threads, Action<long> report, CancellationToken token)
    {
        await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            file.SetLength(total);

        var segmentSize = total / threads;
        if (segmentSize <= 0)
        {
            await DownloadSingleAsync(client, url, part, total, report, token).ConfigureAwait(false);
            return;
        }

        var received = 0L;
        var gate = new object();
        void OnReceived(int bytes)
        {
            lock (gate)
            {
                received += bytes;
                report(received);
            }
        }

        var tasks = new List<Task>(threads);
        for (var i = 0; i < threads; i++)
        {
            var start = i * segmentSize;
            var end = i == threads - 1 ? total - 1 : start + segmentSize - 1;
            tasks.Add(DownloadSegmentAsync(client, url, part, start, end, OnReceived, token));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task DownloadSegmentAsync(
        HttpClient client, string url, string part, long start, long end, Action<int> onReceived, CancellationToken token)
    {
        var position = start;
        var attempt = 0;
        while (position <= end)
        {
            if (attempt++ >= 3)
                throw new InvalidDataException("分段下载失败。");
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(position, end);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw new InvalidDataException("服务器未按分段返回更新包。");

                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var output = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 65536, true);
                output.Seek(position, SeekOrigin.Begin);
                var buffer = new byte[65536];
                int read;
                while (position <= end && (read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    var allowed = (int)Math.Min(read, end - position + 1);
                    await output.WriteAsync(buffer.AsMemory(0, allowed), token).ConfigureAwait(false);
                    position += allowed;
                    onReceived(allowed);
                }
                if (position <= end)
                    throw new InvalidDataException("分段下载不完整。");
            }
            catch (Exception ex) when (attempt < 3 && ex is not OperationCanceledException)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// 电脑端猫娘音乐版本号：基础版本 + moe 修订号，标签形如 v5.2.11-moe.3。
/// </summary>
internal readonly partial record struct MoeDesktopVersion(int Major, int Minor, int Patch, int Moe) : IComparable<MoeDesktopVersion>
{
    [GeneratedRegex(@"^v(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)-moe\.(?<moe>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TagRegex();

    public int CompareTo(MoeDesktopVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result != 0)
            return result;
        result = Minor.CompareTo(other.Minor);
        if (result != 0)
            return result;
        result = Patch.CompareTo(other.Patch);
        return result != 0 ? result : Moe.CompareTo(other.Moe);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}-moe.{Moe}";

    internal static bool TryParseTag(string? tag, out MoeDesktopVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        var match = TagRegex().Match(tag.Trim());
        if (!match.Success)
            return false;
        if (!int.TryParse(match.Groups["major"].Value, out var major) ||
            !int.TryParse(match.Groups["minor"].Value, out var minor) ||
            !int.TryParse(match.Groups["patch"].Value, out var patch) ||
            !int.TryParse(match.Groups["moe"].Value, out var moe))
            return false;
        version = new MoeDesktopVersion(major, minor, patch, moe);
        return true;
    }
}
