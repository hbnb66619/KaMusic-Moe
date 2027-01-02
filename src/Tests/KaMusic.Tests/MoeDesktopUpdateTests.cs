using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KugouAvaloniaPlayer.Services;
using Velopack;
using Velopack.Logging;
using Xunit;

namespace KaMusic.Tests;

public sealed class MoeDesktopUpdateTests
{
    private const string Releases = "https://github.com/hbnb66619/KaMusic-Moe/releases";

    private const string AtomSample = """
<?xml version="1.0" encoding="UTF-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
  <entry>
    <link rel="alternate" type="text/html" href="https://github.com/hbnb66619/KaMusic-Moe/releases/tag/v5.2.11-moe.3"/>
  </entry>
  <entry>
    <link rel="alternate" type="text/html" href="https://github.com/hbnb66619/KaMusic-Moe/releases/tag/cli-v0.4.2"/>
  </entry>
  <entry>
    <link rel="alternate" type="text/html" href="https://github.com/hbnb66619/KaMusic-Moe/releases/tag/v5.2.11-moe.10"/>
  </entry>
</feed>
""";

    private static string FeedJson(string fileName, long size = 1234) => JsonSerializer.Serialize(new
    {
        Assets = new object[]
        {
            new
            {
                PackageId = "KugouAvaloniaPlayer",
                Version = "5.2.11-moe.3",
                Type = "Full",
                FileName = fileName,
                SHA1 = new string('A', 40),
                SHA256 = new string('B', 64),
                Size = size
            },
            new
            {
                PackageId = "KugouAvaloniaPlayer",
                Version = "5.2.11-moe.3",
                Type = "Portable",
                FileName = "KugouAvaloniaPlayer-win-x64-Portable.zip",
                Size = 1
            }
        }
    });

    [Fact]
    public void OnlyMoeTagsAreParsedAndSortedNewestFirst()
    {
        var tags = MoeDesktopUpdateSource.ParseAtomTags(AtomSample);

        Assert.Equal(["v5.2.11-moe.10", "v5.2.11-moe.3"], tags);
    }

    [Theory]
    [InlineData("v5.2.11-moe.3", true)]
    [InlineData("v5.2.11", false)]
    [InlineData("5.2.11-moe.3", false)]
    [InlineData("v5.2.12-rc.1", false)]
    public void OnlyMoeTagsAreAccepted(string tag, bool expected)
    {
        Assert.Equal(expected, MoeDesktopVersion.TryParseTag(tag, out _));
    }

    [Fact]
    public void MoeVersionsCompareByBaseVersionThenRevision()
    {
        Assert.True(MoeDesktopVersion.TryParseTag("v5.2.11-moe.10", out var newer));
        Assert.True(MoeDesktopVersion.TryParseTag("v5.2.11-moe.3", out var older));

        Assert.True(newer.CompareTo(older) > 0);
        Assert.Equal("5.2.11-moe.3", older.ToString());
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(-1, 8)]
    [InlineData(1, 1)]
    [InlineData(8, 8)]
    [InlineData(16, 16)]
    [InlineData(99, 16)]
    public void ThreadsAreClampedBetweenOneAndSixteen(int configured, int expected)
    {
        Assert.Equal(expected, MoeDesktopUpdateSource.ResolveThreads(configured));
    }

    [Fact]
    public async Task FeedSkipsReleasesWithoutDesktopManifestAndKeepsFullPackage()
    {
        var fileName = "KugouAvaloniaPlayer-5.2.11-moe.3-win-x64-full.nupkg";
        var handler = new FeedHandler(
            atom: AtomSample,
            feed: FeedJson(fileName));
        using var client = new HttpClient(handler);
        var source = new MoeDesktopUpdateSource(new SingleClientFactory(new HttpClient(handler)), () => 8);

        var assets = await source.FetchFeedAsync(client, "win-x64", CancellationToken.None);

        var asset = Assert.Single(assets);
        Assert.Equal(fileName, asset.FileName);
        Assert.Equal(VelopackAssetType.Full, asset.Type);
        Assert.Equal("KugouAvaloniaPlayer", asset.PackageId);
        Assert.Contains($"{Releases}/download/v5.2.11-moe.3/{MoeDesktopUpdateSource.FeedAssetName("win-x64")}",
            handler.RequestedUris);
    }

    [Fact]
    public async Task FeedStillFindsDesktopReleaseBehindSeveralAndroidOnlyTags()
    {
        var atom = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><feed xmlns=\"http://www.w3.org/2005/Atom\">");
        foreach (var tag in new[] { "v5.2.11-moe.8", "v5.2.11-moe.7", "v5.2.11-moe.6", "v5.2.11-moe.5", "v5.2.11-moe.4", "v5.2.11-moe.3" })
            atom.Append($"<entry><link rel=\"alternate\" type=\"text/html\" href=\"{Releases}/tag/{tag}\"/></entry>");
        atom.Append("</feed>");
        var fileName = "KugouAvaloniaPlayer-5.2.11-moe.3-win-x64-full.nupkg";
        var handler = new AndroidTagsSkippedHandler(atom.ToString(), FeedJson(fileName));
        using var client = new HttpClient(handler);
        var source = new MoeDesktopUpdateSource(new SingleClientFactory(new HttpClient(handler)), () => 8);

        var assets = await source.FetchFeedAsync(client, "win-x64", CancellationToken.None);

        Assert.Equal(fileName, Assert.Single(assets).FileName);
        Assert.Contains($"{Releases}/download/v5.2.11-moe.3/{MoeDesktopUpdateSource.FeedAssetName("win-x64")}", handler.RequestedUris);
    }

    [Fact]
    public async Task DownloadReleaseEntryUsesMultipleRangeRequests()
    {
        var payload = BuildPayload(300_000);
        var fileName = "KugouAvaloniaPlayer-5.2.11-moe.3-win-x64-full.nupkg";
        var handler = new FeedAndRangeHandler(FeedJson(fileName, payload.Length), payload);
        var source = new MoeDesktopUpdateSource(new SingleClientFactory(new HttpClient(handler)), () => 8);
        using var client = new HttpClient(handler);

        var assets = await source.FetchFeedAsync(client, "win-x64", CancellationToken.None);
        var asset = Assert.Single(assets);
        var partial = Path.Combine(Path.GetTempPath(), $"kamusic-update-test-{Guid.NewGuid():N}.partial");
        var percentages = new List<int>();
        try
        {
            await source.DownloadReleaseEntry(
                new NullLogger(), asset, partial, p => percentages.Add(p), CancellationToken.None);

            Assert.True(File.Exists(partial));
            Assert.Equal(payload, await File.ReadAllBytesAsync(partial, CancellationToken.None));
            Assert.True(handler.RangeRequests >= 8, $"expected parallel range requests, got {handler.RangeRequests}");
            Assert.Contains(100, percentages);
            Assert.False(File.Exists(partial + ".segments"));
        }
        finally
        {
            if (File.Exists(partial))
                File.Delete(partial);
        }
    }

    [Fact]
    public async Task DownloadFallsBackToSingleRequestWhenRangesUnsupported()
    {
        var payload = BuildPayload(200_000);
        var handler = new FeedAndRangeHandler(FeedJson("KugouAvaloniaPlayer-5.2.11-moe.3-win-x64-full.nupkg", payload.Length),
            payload, supportsRanges: false);
        var source = new MoeDesktopUpdateSource(new SingleClientFactory(new HttpClient(handler)), () => 8);
        using var client = new HttpClient(handler);
        var assets = await source.FetchFeedAsync(client, "win-x64", CancellationToken.None);
        var partial = Path.Combine(Path.GetTempPath(), $"kamusic-update-test-{Guid.NewGuid():N}.partial");
        try
        {
            await source.DownloadReleaseEntry(
                new NullLogger(), Assert.Single(assets), partial, _ => { }, CancellationToken.None);

            Assert.Equal(payload, await File.ReadAllBytesAsync(partial, CancellationToken.None));
            Assert.Equal(0, handler.RangeRequests);
        }
        finally
        {
            if (File.Exists(partial))
                File.Delete(partial);
        }
    }

    [Fact]
    public async Task DownloadRejectsUnknownPackage()
    {
        var source = new MoeDesktopUpdateSource(new SingleClientFactory(new HttpClient(new FeedHandler(AtomSample, FeedJson("a.nupkg")))), () => 8);
        var asset = new VelopackAsset { FileName = "unknown.nupkg", Size = 1 };

        await Assert.ThrowsAsync<InvalidOperationException>(() => source.DownloadReleaseEntry(
            new NullLogger(), asset, Path.Combine(Path.GetTempPath(), "never.partial"), _ => { },
            CancellationToken.None));
    }

    private static byte[] BuildPayload(int length)
    {
        var payload = new byte[length];
        for (var i = 0; i < length; i++)
            payload[i] = (byte)(i % 251);
        return payload;
    }

    private sealed class NullLogger : IVelopackLogger
    {
        public void Log(VelopackLogLevel logLevel, string? message, Exception? exception)
        {
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FeedHandler(string atom, string feed) : HttpMessageHandler
    {
        public List<string> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            RequestedUris.Add(uri);
            if (uri.EndsWith(".atom", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(atom) });
            if (uri.Contains("v5.2.11-moe.10", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed) });
        }
    }

    private sealed class AndroidTagsSkippedHandler(string atom, string feed) : HttpMessageHandler
    {
        public List<string> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            RequestedUris.Add(uri);
            if (uri.EndsWith(".atom", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(atom) });
            if (!uri.Contains("moe.3", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed) });
        }
    }

    private sealed class FeedAndRangeHandler(string feed, byte[] payload, bool supportsRanges = true) : HttpMessageHandler
    {
        public int RangeRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri.EndsWith(".atom", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AtomSample) });
            if (uri.EndsWith(".json", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed) });

            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (supportsRanges && range?.From is { } from)
            {
                RangeRequests++;
                var to = Math.Min(range.To ?? payload.Length - 1, payload.Length - 1);
                var length = (int)(to - from + 1);
                var slice = new byte[length];
                Array.Copy(payload, (int)from, slice, 0, length);
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
                return Task.FromResult(partial);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }
}
