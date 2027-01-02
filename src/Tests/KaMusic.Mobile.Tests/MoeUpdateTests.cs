using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using KaMusic.Mobile.Services;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MoeUpdateTests
{
    private const string Releases = "https://github.com/hbnb66619/KaMusic-Moe/releases";
    private const string Arm64Apk = "KaMusic_5.2.11-moe.2-arm64-v8a.apk";

    private static JsonElement Feed(params object[] releases) =>
        JsonDocument.Parse(JsonSerializer.Serialize(releases)).RootElement;

    private static object Release(string tag, params object[] assets) => new
    {
        tag_name = tag,
        draft = false,
        prerelease = false,
        html_url = $"{Releases}/tag/{tag}",
        published_at = "2027-01-01T10:00:00Z",
        body = "## 更新亮点\n- 一起听",
        assets
    };

    private static object Apk(string name, long size = 1024, string? url = null) => new
    {
        name,
        browser_download_url = url ?? $"{Releases}/download/v5.2.11-moe.2/{name}",
        size
    };

    [Theory]
    [InlineData("5.2.11", 0)]
    [InlineData("v5.2.11", 0)]
    [InlineData("5.2.11-moe.2", 2)]
    [InlineData("5.2.11-moe.10", 10)]
    public void AppVersionWithoutMoeSuffixCountsAsZero(string value, int expectedMoe)
    {
        Assert.True(MoeVersion.TryParseAppVersion(value, out var version));
        Assert.Equal(expectedMoe, version.Moe);
    }

    [Theory]
    [InlineData("v5.2.11-moe.2", true)]
    [InlineData("v5.2.11", false)]
    [InlineData("v5.2.12-rc.1", false)]
    [InlineData("5.2.11-moe.2", false)]
    public void OnlyMoeTagsAreAccepted(string tag, bool expected)
    {
        Assert.Equal(expected, MoeVersion.TryParseTag(tag, out _));
    }

    [Fact]
    public void NewerMoeReleaseIsSelected()
    {
        var current = new MoeVersion(5, 2, 11, 0);
        var feed = Feed(
            Release("v5.2.11-moe.1", Apk("KaMusic_5.2.11-moe.1-arm64-v8a.apk")),
            Release("v5.2.11-moe.2", Apk(Arm64Apk)));

        var best = MoeRelease.FindBest(feed, current, ["arm64-v8a"]);

        Assert.NotNull(best);
        Assert.Equal("v5.2.11-moe.2", best!.TagName);
        Assert.Equal(Arm64Apk, best.Asset.Name);
    }

    [Fact]
    public void CurrentMoeVersionReportsNoUpdate()
    {
        var current = new MoeVersion(5, 2, 11, 2);
        var feed = Feed(Release("v5.2.11-moe.2", Apk(Arm64Apk)));

        Assert.Null(MoeRelease.FindBest(feed, current, ["arm64-v8a"]));
    }

    [Fact]
    public void UpstreamStyleTagIsIgnored()
    {
        var current = new MoeVersion(5, 2, 11, 0);
        var feed = Feed(Release("v5.3.0", Apk("KaMusic-android-arm64-v8a.apk")));

        Assert.Null(MoeRelease.FindBest(feed, current, ["arm64-v8a"]));
    }

    [Fact]
    public void AssetMustMatchDeviceAbi()
    {
        var current = new MoeVersion(5, 2, 11, 0);
        var arm32Only = Feed(Release("v5.2.11-moe.2", Apk("KaMusic_5.2.11-moe.2-armeabi-v7a.apk")));
        var arm64 = Feed(Release("v5.2.11-moe.2", Apk(Arm64Apk)));

        Assert.Null(MoeRelease.FindBest(arm32Only, current, ["arm64-v8a"]));
        Assert.NotNull(MoeRelease.FindBest(arm64, current, ["arm64-v8a"]));
    }

    [Fact]
    public void ForeignDownloadUrlIsRejected()
    {
        var current = new MoeVersion(5, 2, 11, 0);
        var feed = Feed(Release("v5.2.11-moe.2",
            Apk(Arm64Apk, 1024, "https://update.kamusic.org/android/KaMusic_5.2.11-moe.2-arm64-v8a.apk")));

        Assert.Null(MoeRelease.FindBest(feed, current, ["arm64-v8a"]));
    }

    [Fact]
    public async Task ParallelDownloadSplitsIntoRangeRequestsAndKeepsBytes()
    {
        var payload = BuildPayload(64 * 1024 + 321);
        var handler = new RangeHandler(payload, supportsRanges: true);
        using var client = new HttpClient(handler);
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var asset = new MoeApkAsset(Arm64Apk, $"{Releases}/download/v5.2.11-moe.2/{Arm64Apk}", payload.Length, null);

        try
        {
            var path = await MoeAppUpdateService.DownloadAsync(client, asset, directory, 8, new Progress<long>(_ => { }), TestContext.Current.CancellationToken);

            Assert.True(File.Exists(path));
            Assert.Equal(payload, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            Assert.True(handler.RangeRequests >= 8, $"分段请求数 {handler.RangeRequests} 少于 8");
            Assert.Equal(0, handler.FullRequests);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task SingleThreadFallbackWhenRangeIsUnsupported()
    {
        var payload = BuildPayload(4096);
        var handler = new RangeHandler(payload, supportsRanges: false);
        using var client = new HttpClient(handler);
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var asset = new MoeApkAsset(Arm64Apk, $"{Releases}/download/v5.2.11-moe.2/{Arm64Apk}", payload.Length, null);

        try
        {
            var path = await MoeAppUpdateService.DownloadAsync(client, asset, directory, 8, new Progress<long>(_ => { }), TestContext.Current.CancellationToken);

            Assert.Equal(payload, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            Assert.Equal(0, handler.RangeRequests);
            Assert.True(handler.FullRequests >= 1);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ThreadCountFallsBackToEightWhenUnset()
    {
        var original = KugouAvaloniaPlayer.Services.SettingsManager.Settings.UpdateDownloadThreads;
        try
        {
            KugouAvaloniaPlayer.Services.SettingsManager.Settings.UpdateDownloadThreads = 0;
            Assert.Equal(8, MoeAppUpdateService.ResolveThreads());
            KugouAvaloniaPlayer.Services.SettingsManager.Settings.UpdateDownloadThreads = 64;
            Assert.Equal(16, MoeAppUpdateService.ResolveThreads());
            KugouAvaloniaPlayer.Services.SettingsManager.Settings.UpdateDownloadThreads = 4;
            Assert.Equal(4, MoeAppUpdateService.ResolveThreads());
        }
        finally
        {
            KugouAvaloniaPlayer.Services.SettingsManager.Settings.UpdateDownloadThreads = original;
        }
    }

    private const string AtomSample = """
<?xml version="1.0" encoding="UTF-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
  <entry>
    <id>tag:github.com,2008:Repository/1/v5.2.11-moe.2</id>
    <updated>2027-01-01T11:42:21Z</updated>
    <link rel="alternate" type="text/html" href="https://github.com/hbnb66619/KaMusic-Moe/releases/tag/v5.2.11-moe.2"/>
    <title>猫娘音乐 5.2.11-moe.2</title>
    <content type="html">&lt;p&gt;说明&lt;/p&gt;</content>
  </entry>
  <entry>
    <updated>2027-01-01T10:00:00Z</updated>
    <link rel="alternate" type="text/html" href="https://github.com/hbnb66619/KaMusic-Moe/releases/tag/v5.2.11-moe.1"/>
    <title>猫娘音乐 5.2.11-moe.1</title>
  </entry>
</feed>
""";

    private const string AssetsSample = """
<div class="Box">
  <a href="/hbnb66619/KaMusic-Moe/releases/download/v5.2.11-moe.2/KaMusic_5.2.11-moe.2-arm64-v8a.apk" rel="nofollow">
    <span class="text-bold">KaMusic_5.2.11-moe.2-arm64-v8a.apk</span>
  </a>
</div>
""";

    [Fact]
    public void AtomEntriesAreParsed()
    {
        var entries = MoeRelease.ParseAtomEntries(AtomSample);

        Assert.Equal(2, entries.Count);
        Assert.Equal("v5.2.11-moe.2", entries[0].Tag);
        Assert.Equal("猫娘音乐 5.2.11-moe.2", entries[0].Title);
        Assert.Equal("v5.2.11-moe.1", entries[1].Tag);
    }

    [Fact]
    public void ExpandedAssetsAreParsed()
    {
        var assets = MoeRelease.ParseExpandedAssets(AssetsSample);

        Assert.Single(assets);
        Assert.Equal("KaMusic_5.2.11-moe.2-arm64-v8a.apk", assets[0].Name);
        Assert.Equal($"{Releases}/download/v5.2.11-moe.2/KaMusic_5.2.11-moe.2-arm64-v8a.apk", assets[0].Url);
    }

    [Fact]
    public async Task WebFallbackFindsNewerMoeRelease()
    {
        using var client = new HttpClient(new WebHandler(AtomSample, AssetsSample));

        var release = await MoeRelease.FetchFromWebAsync(
            client, new MoeVersion(5, 2, 11, 0), ["arm64-v8a"], TestContext.Current.CancellationToken);

        Assert.NotNull(release);
        Assert.Equal("v5.2.11-moe.2", release!.TagName);
        Assert.Equal("KaMusic_5.2.11-moe.2-arm64-v8a.apk", release.Asset.Name);
    }

    [Fact]
    public async Task WebFallbackReturnsNullWhenCurrentIsNewest()
    {
        using var client = new HttpClient(new WebHandler(AtomSample, AssetsSample));

        var release = await MoeRelease.FetchFromWebAsync(
            client, new MoeVersion(5, 2, 11, 2), ["arm64-v8a"], TestContext.Current.CancellationToken);

        Assert.Null(release);
    }

    private sealed class WebHandler(string atom, string assets) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsoluteUri.Contains("expanded_assets", StringComparison.Ordinal) ? assets : atom;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static byte[] BuildPayload(int length)
    {
        var payload = new byte[length];
        for (var i = 0; i < length; i++)
            payload[i] = (byte)(i % 251);
        return payload;
    }

    private sealed class RangeHandler(byte[] payload, bool supportsRanges) : HttpMessageHandler
    {
        public int RangeRequests { get; private set; }
        public int FullRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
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

            FullRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }
    }

    [Fact]
    public void GitHubDigestFieldIsUsedAsSha256()
    {
        const string hex = "c80e56210a64ae59205c69258eb06af22f38ddcfbab9388f64fc7b113224e856";
        var current = new MoeVersion(5, 2, 11, 2);
        var feed = Feed(new
        {
            tag_name = "v5.2.11-moe.3",
            draft = false,
            prerelease = false,
            html_url = $"{Releases}/tag/v5.2.11-moe.3",
            published_at = "2027-01-01T10:00:00Z",
            body = "修复已知 bug",
            assets = new[]
            {
                new
                {
                    name = Arm64Apk,
                    browser_download_url = $"{Releases}/download/v5.2.11-moe.3/{Arm64Apk}",
                    size = 1024,
                    digest = $"sha256:{hex}"
                }
            }
        });

        var best = MoeRelease.FindBest(feed, current, ["arm64-v8a"]);

        Assert.NotNull(best);
        Assert.Equal(hex.ToUpperInvariant(), best!.Asset.Sha256);
    }
}
