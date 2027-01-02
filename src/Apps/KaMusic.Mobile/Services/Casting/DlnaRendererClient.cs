using System.Net.Http;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace KaMusic.Mobile.Services.Casting;

/// <summary>DLNA/UPnP AVTransport 与 RenderingControl 的 SOAP 控制客户端。</summary>
public sealed class DlnaRendererClient : IDisposable
{
    private const string AvTransportService = "urn:schemas-upnp-org:service:AVTransport:1";
    private const string RenderingControlService = "urn:schemas-upnp-org:service:RenderingControl:1";
    private const string SoapEnvelopeNamespace = "http://schemas.xmlsoap.org/soap/envelope/";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly Uri _avTransportUri;
    private readonly Uri? _renderingControlUri;

    public DlnaRendererClient(TvCastDevice device)
    {
        _avTransportUri = new Uri(device.AvTransportUrl);
        _renderingControlUri = string.IsNullOrWhiteSpace(device.RenderingControlUrl)
            ? null
            : new Uri(device.RenderingControlUrl);
    }

    public Task SetAvTransportUriAsync(string streamUrl, string metadataXml, CancellationToken token) =>
        InvokeAsync(_avTransportUri, AvTransportService, "SetAVTransportURI",
            $"<InstanceID>0</InstanceID><CurrentURI>{Escape(streamUrl)}</CurrentURI>" +
            $"<CurrentURIMetaData>{Escape(metadataXml)}</CurrentURIMetaData>", token);

    public Task PlayAsync(CancellationToken token) =>
        InvokeAsync(_avTransportUri, AvTransportService, "Play",
            "<InstanceID>0</InstanceID><Speed>1</Speed>", token);

    public Task PauseAsync(CancellationToken token) =>
        InvokeAsync(_avTransportUri, AvTransportService, "Pause", "<InstanceID>0</InstanceID>", token);

    public Task StopAsync(CancellationToken token) =>
        InvokeAsync(_avTransportUri, AvTransportService, "Stop", "<InstanceID>0</InstanceID>", token);

    public Task SeekAsync(TimeSpan position, CancellationToken token) =>
        InvokeAsync(_avTransportUri, AvTransportService, "Seek",
            $"<InstanceID>0</InstanceID><Unit>REL_TIME</Unit><Target>{FormatDlnaTime(position)}</Target>", token);

    public async Task<string?> GetTransportStateAsync(CancellationToken token)
    {
        var response = await InvokeAsync(_avTransportUri, AvTransportService, "GetTransportInfo",
            "<InstanceID>0</InstanceID>", token).ConfigureAwait(false);
        try
        {
            var document = XDocument.Parse(response);
            return document.Descendants().FirstOrDefault(e => e.Name.LocalName == "CurrentTransportState")?.Value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task SetVolumeAsync(int volume, CancellationToken token)
    {
        if (_renderingControlUri is null)
            return;
        volume = Math.Clamp(volume, 0, 100);
        await InvokeAsync(_renderingControlUri, RenderingControlService, "SetVolume",
            $"<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>{volume}</DesiredVolume>", token)
            .ConfigureAwait(false);
    }

    private async Task<string> InvokeAsync(Uri url, string serviceType, string action, string arguments, CancellationToken token)
    {
        var envelope =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            $"<s:Body><u:{action} xmlns:u=\"{serviceType}\">{arguments}</u:{action}></s:Body></s:Envelope>";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "text/xml")
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", $"\"{serviceType}#{action}\"");
        request.Headers.TryAddWithoutValidation("User-Agent", "KaMusic.Moe/1.0 UPnP/1.0");
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"电视返回 {(int)response.StatusCode}：{DescribeFault(body, response.ReasonPhrase)}");
        return body;
    }

    private static string DescribeFault(string body, string? reason)
    {
        try
        {
            var document = XDocument.Parse(body);
            var description = document.Descendants().FirstOrDefault(e => e.Name.LocalName == "errorDescription")?.Value;
            if (!string.IsNullOrWhiteSpace(description))
                return description;
        }
        catch (Exception)
        {
        }
        return string.IsNullOrWhiteSpace(reason) ? "操作失败喵~" : reason;
    }

    internal static string Escape(string value) => SecurityElement.Escape(value) ?? string.Empty;

    internal static string FormatDlnaTime(TimeSpan position)
    {
        if (position < TimeSpan.Zero)
            position = TimeSpan.Zero;
        var totalHours = (int)position.TotalHours;
        return $"{totalHours:D2}:{position.Minutes:D2}:{position.Seconds:D2}";
    }

    internal static string BuildDidlMetadata(
        string title, string artist, string album, string? albumArtUri,
        string streamUrl, string mimeType, double durationSeconds)
    {
        var duration = FormatDlnaTime(TimeSpan.FromSeconds(Math.Max(0, durationSeconds)));
        var albumArt = string.IsNullOrWhiteSpace(albumArtUri)
            ? string.Empty
            : $"<upnp:albumArtURI>{Escape(albumArtUri)}</upnp:albumArtURI>";
        return "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" " +
               "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
               "xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\">" +
               "<item id=\"1\" parentID=\"0\" restricted=\"1\">" +
               $"<dc:title>{Escape(title)}</dc:title>" +
               $"<dc:creator>{Escape(artist)}</dc:creator>" +
               $"<upnp:artist>{Escape(artist)}</upnp:artist>" +
               $"<upnp:album>{Escape(album)}</upnp:album>" +
               "<upnp:class>object.item.audioItem.musicTrack</upnp:class>" +
               $"<res protocolInfo=\"http-get:*:{Escape(mimeType)}:*\" duration=\"{duration}\">{Escape(streamUrl)}</res>" +
               albumArt +
               "</item></DIDL-Lite>";
    }

    public void Dispose() => _http.Dispose();
}
