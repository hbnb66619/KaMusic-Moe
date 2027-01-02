using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace KaMusic.Mobile.Services.Casting;

/// <summary>通过 SSDP（M-SEARCH 组播）在同一个局域网内查找支持 DLNA/UPnP 投屏的电视。</summary>
public static class DlnaDiscovery
{
    private const string SsdpAddress = "239.255.255.250";
    private const int SsdpPort = 1900;
    private const string MediaRendererSearch = "urn:schemas-upnp-org:device:MediaRenderer:1";
    private const string AvTransportSearch = "urn:schemas-upnp-org:service:AVTransport:1";

    public static string BuildSearchRequest(string searchTarget) =>
        "M-SEARCH * HTTP/1.1\r\n" +
        $"HOST: {SsdpAddress}:{SsdpPort}\r\n" +
        "MAN: \"ssdp:discover\"\r\n" +
        "MX: 2\r\n" +
        $"ST: {searchTarget}\r\n" +
        "USER-AGENT: Windows/10.0 UPnP/1.0 KaMusic.Moe/1.0\r\n" +
        "\r\n";

    public static bool TryParseSearchResponse(string response, out string location, out string searchTarget)
    {
        location = string.Empty;
        searchTarget = string.Empty;
        if (string.IsNullOrWhiteSpace(response))
            return false;
        var lines = response.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length == 0 || !lines[0].Contains("200", StringComparison.Ordinal))
            return false;
        foreach (var line in lines.Skip(1))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0)
                continue;
            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (name.Equals("LOCATION", StringComparison.OrdinalIgnoreCase))
                location = value;
            else if (name.Equals("ST", StringComparison.OrdinalIgnoreCase))
                searchTarget = value;
        }
        return location.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || location.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    public static TvCastDevice? ParseDeviceDescription(string xml, string location)
    {
        if (string.IsNullOrWhiteSpace(xml) || !Uri.TryCreate(location, UriKind.Absolute, out var locationUri))
            return null;
        try
        {
            var document = XDocument.Parse(xml);
            var root = document.Root;
            if (root is null)
                return null;

            var urlBase = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "URLBase")?.Value?.Trim();
            var baseUri = Uri.TryCreate(urlBase, UriKind.Absolute, out var urlBaseUri) ? urlBaseUri : locationUri;
            var deviceElement = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "device");
            var friendlyName = ChildValue(deviceElement, "friendlyName");
            var manufacturer = ChildValue(deviceElement, "manufacturer");
            var udn = ChildValue(deviceElement, "UDN");

            var serviceElement = root.Descendants()
                .Where(e => e.Name.LocalName == "service")
                .FirstOrDefault(e => ChildValue(e, "serviceType").Contains("AVTransport", StringComparison.OrdinalIgnoreCase));
            if (serviceElement is null)
                return null;
            var controlUrl = ChildValue(serviceElement, "controlURL");
            if (string.IsNullOrWhiteSpace(controlUrl))
                return null;

            var avTransportUri = ResolveUrl(baseUri, controlUrl);
            if (avTransportUri is null)
                return null;

            Uri? renderingControlUri = null;
            var renderingElement = root.Descendants()
                .Where(e => e.Name.LocalName == "service")
                .FirstOrDefault(e => ChildValue(e, "serviceType").Contains("RenderingControl", StringComparison.OrdinalIgnoreCase));
            if (renderingElement is not null)
                renderingControlUri = ResolveUrl(baseUri, ChildValue(renderingElement, "controlURL"));

            var ip = locationUri.Host;
            var name = string.IsNullOrWhiteSpace(friendlyName) ? $"电视（{ip}）" : friendlyName.Trim();
            var id = string.IsNullOrWhiteSpace(udn) ? locationUri.AbsoluteUri : udn.Trim();
            return new TvCastDevice(name, manufacturer?.Trim() ?? string.Empty, ip, locationUri.AbsoluteUri, id,
                avTransportUri.AbsoluteUri, renderingControlUri?.AbsoluteUri);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static Uri? ResolveUrl(Uri baseUri, string value)
    {
        value = value.Trim();
        if (string.IsNullOrEmpty(value))
            return null;
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(value, UriKind.Absolute, out var absolute) ? absolute : null;
        return Uri.TryCreate(baseUri, value, out var relative) ? relative : null;
    }

    private static string ChildValue(XElement? parent, string localName) =>
        parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName)?.Value ?? string.Empty;

    public static async Task<IReadOnlyList<TvCastDevice>> DiscoverAsync(
        IMobilePlatformServices platform, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var locations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var multicastLock = platform.AcquireMulticastLock();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.EnableBroadcast = true;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        }
        catch (SocketException)
        {
            return [];
        }

        var remote = new IPEndPoint(IPAddress.Parse(SsdpAddress), SsdpPort);
        var requests = new[]
        {
            Encoding.ASCII.GetBytes(BuildSearchRequest(MediaRendererSearch)),
            Encoding.ASCII.GetBytes(BuildSearchRequest(AvTransportSearch))
        };

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);

        var sender = Task.Run(async () =>
        {
            try
            {
                for (var round = 0; round < 3 && !linked.IsCancellationRequested; round++)
                {
                    foreach (var request in requests)
                        udp.Client.SendTo(request, request.Length, SocketFlags.None, remote);
                    await Task.Delay(700, linked.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 发送失败或已取消时由接收循环统一收尾。
            }
        }, CancellationToken.None);

        try
        {
            while (!linked.IsCancellationRequested)
            {
                var result = await udp.ReceiveAsync(linked.Token).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(result.Buffer);
                if (TryParseSearchResponse(text, out var location, out _))
                    locations.Add(location);
            }
        }
        catch (OperationCanceledException)
        {
            // 扫描时间到。
        }
        catch (SocketException)
        {
            // 某些 Wi-Fi 网关会拒绝组播，直接按已收到的响应继续。
        }

        try
        {
            await sender.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (locations.Count == 0)
            return [];

        using var httpHandler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(3) };
        using var http = new HttpClient(httpHandler) { Timeout = TimeSpan.FromSeconds(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("KaMusic.Moe/1.0 UPnP/1.0");
        var tasks = locations.Select(location => FetchDeviceAsync(http, location, cancellationToken)).ToArray();
        var devices = await Task.WhenAll(tasks).ConfigureAwait(false);
        return devices
            .Where(device => device is not null)
            .Select(device => device!)
            .GroupBy(device => device.Udn, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static async Task<TvCastDevice?> FetchDeviceAsync(HttpClient http, string location, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(2.5));
            using var response = await http.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            var xml = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return ParseDeviceDescription(xml, location);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>取手机当前所在 Wi-Fi 的局域网 IPv4 地址。</summary>
    public static string? GetLocalIpAddress()
    {
        try
        {
            var candidates = new List<(int Score, string Address)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(unicast.Address))
                        continue;
                    var bytes = unicast.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                        continue;
                    var score = 0;
                    var name = nic.Name.ToLowerInvariant();
                    var description = (nic.Description ?? string.Empty).ToLowerInvariant();
                    if (name.StartsWith("wlan", StringComparison.Ordinal) || name.StartsWith("wl", StringComparison.Ordinal) ||
                        description.Contains("wi-fi", StringComparison.Ordinal) || description.Contains("wireless", StringComparison.Ordinal))
                        score += 100;
                    if (bytes[0] == 192 && bytes[1] == 168)
                        score += 20;
                    else if (bytes[0] == 10)
                        score += 15;
                    else if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                        score += 10;
                    else
                        score += 1;
                    candidates.Add((score, unicast.Address.ToString()));
                }
            }
            return candidates.OrderByDescending(item => item.Score).Select(item => item.Address).FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
