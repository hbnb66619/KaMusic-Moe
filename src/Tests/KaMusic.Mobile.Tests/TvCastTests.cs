using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KaMusic.Mobile.Services;
using KaMusic.Mobile.Services.Casting;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class TvCastTests
{
    [Fact]
    public void Discovery_ParsesSsdpResponseAndDeviceDescription()
    {
        const string response =
            "HTTP/1.1 200 OK\r\n" +
            "CACHE-CONTROL: max-age=1800\r\n" +
            "LOCATION: http://192.168.1.25:49152/description.xml\r\n" +
            "ST: urn:schemas-upnp-org:device:MediaRenderer:1\r\n" +
            "USN: uuid:tv-example::urn:schemas-upnp-org:device:MediaRenderer:1\r\n\r\n";

        Assert.True(DlnaDiscovery.TryParseSearchResponse(response, out var location, out var st));
        Assert.Equal("http://192.168.1.25:49152/description.xml", location);
        Assert.Contains("MediaRenderer", st);

        const string xml = """
            <?xml version="1.0"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
                <friendlyName>客厅大电视</friendlyName>
                <manufacturer>Hisense</manufacturer>
                <UDN>uuid:tv-example</UDN>
                <serviceList>
                  <service>
                    <serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
                    <serviceId>urn:upnp-org:serviceId:AVTransport</serviceId>
                    <controlURL>/upnp/control/AVTransport1</controlURL>
                  </service>
                  <service>
                    <serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>
                    <controlURL>upnp/control/RenderingControl1</controlURL>
                  </service>
                </serviceList>
              </device>
            </root>
            """;

        var device = DlnaDiscovery.ParseDeviceDescription(xml, location);
        Assert.NotNull(device);
        Assert.Equal("客厅大电视", device!.Name);
        Assert.Equal("Hisense", device.Manufacturer);
        Assert.Equal("192.168.1.25", device.IpAddress);
        Assert.Equal("uuid:tv-example", device.Udn);
        Assert.Equal("http://192.168.1.25:49152/upnp/control/AVTransport1", device.AvTransportUrl);
        Assert.Equal("http://192.168.1.25:49152/upnp/control/RenderingControl1", device.RenderingControlUrl);
        Assert.Contains("192.168.1.25", device.Subtitle);
    }

    [Fact]
    public void Discovery_IgnoresNonRendererDevices()
    {
        const string xml = """
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <friendlyName>路由器</friendlyName>
                <serviceList>
                  <service>
                    <serviceType>urn:schemas-upnp-org:service:Layer3Forwarding:1</serviceType>
                    <controlURL>/ctl</controlURL>
                  </service>
                </serviceList>
              </device>
            </root>
            """;
        Assert.Null(DlnaDiscovery.ParseDeviceDescription(xml, "http://192.168.1.1:1900/desc.xml"));
    }

    [Fact]
    public void Renderer_BuildsDidlMetadataAndDlnaTime()
    {
        var didl = DlnaRendererClient.BuildDidlMetadata(
            "替法老疼的人 & <测试>", "StellarWhisper", "专辑", "http://192.168.1.5:8000/cover/a.jpg",
            "http://192.168.1.5:8000/stream/a.mp3", "audio/mpeg", 151);

        Assert.Contains("object.item.audioItem.musicTrack", didl);
        Assert.Contains("http-get:*:audio/mpeg:*", didl);
        Assert.Contains("duration=\"00:02:31\"", didl);
        Assert.Contains("&amp;", didl);
        Assert.Contains("&lt;测试&gt;", didl);
        Assert.Contains("albumArtURI", didl);
        Assert.Equal("01:02:03", DlnaRendererClient.FormatDlnaTime(new TimeSpan(1, 2, 3)));
    }

    [Fact]
    public async Task CastHttpServer_ServesLocalFileWithRange()
    {
        var cancel = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "kamusic-cast-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "sample.mp3");
        var content = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(file, content);
        try
        {
            var server = new CastHttpServer();
            server.Start("127.0.0.1");
            const string token = "abc123";
            server.SetMedia(new CastMediaSource(token, true, file, "audio/mpeg", ".mp3"));

            using var http = new HttpClient();
            var url = $"{server.BaseUrl}/stream/{token}.mp3";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(100, 199);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal("bytes", response.Headers.AcceptRanges.Single());
            Assert.Equal(100, response.Content.Headers.ContentRange!.From);
            Assert.Equal(199, response.Content.Headers.ContentRange.To);
            Assert.Equal(4096, response.Content.Headers.ContentRange.Length);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancel);
            Assert.Equal(content[100..200], bytes);

            using var fullResponse = await http.GetAsync(url, cancel);
            Assert.Equal(HttpStatusCode.OK, fullResponse.StatusCode);
            Assert.Equal(4096, (await fullResponse.Content.ReadAsByteArrayAsync(cancel)).Length);

            await server.DisposeAsync();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void CastHttpServer_ResolveRangeHandlesOpenEndedAndInvalid()
    {
        Assert.Equal((0L, 99L, false), CastHttpServer.ResolveRange(null, 100));
        Assert.Equal((10L, 99L, true), CastHttpServer.ResolveRange("bytes=10-", 100));
        Assert.Equal((10L, 19L, true), CastHttpServer.ResolveRange("bytes=10-19", 100));
        Assert.Equal((10L, 99L, true), CastHttpServer.ResolveRange("bytes=10-500", 100));
    }

    [Fact]
    public void UpdateAnnouncement_FindsExactVersionSummaryAndCollapsesBugFixes()
    {
        const string json = """
            [
              {"tag_name":"v5.2.11-moe.9","draft":false,"prerelease":false,"body":"## 更新内容\n### 问题修复\n- 修复投屏偶尔断开的问题"},
              {"tag_name":"v5.2.11-moe.8","draft":false,"prerelease":false,"body":"## 更新内容\n### 新功能\n- 新增电视投屏播放"}
            ]
            """;
        using var doc = JsonDocument.Parse(json);
        Assert.True(MoeVersion.TryParseAppVersion("5.2.11-moe.8", out var current));
        Assert.True(MoeRelease.TryGetSummaryForVersion(doc.RootElement, current, out var summary));
        Assert.Contains("新增电视投屏播放", summary);

        Assert.True(MoeVersion.TryParseAppVersion("5.2.11-moe.9", out var next));
        Assert.True(MoeRelease.TryGetSummaryForVersion(doc.RootElement, next, out var fixSummary));
        Assert.Equal("修复已知 bug", fixSummary);

        Assert.True(MoeVersion.TryParseAppVersion("5.2.11-moe.7", out var missing));
        Assert.False(MoeRelease.TryGetSummaryForVersion(doc.RootElement, missing, out _));
    }
}
