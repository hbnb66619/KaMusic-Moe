namespace KaMusic.Mobile.Services.Casting;

/// <summary>局域网里扫描到的 DLNA/UPnP 媒体渲染设备（电视、音箱等）。</summary>
public sealed record TvCastDevice(
    string Name,
    string Manufacturer,
    string IpAddress,
    string Location,
    string Udn,
    string AvTransportUrl,
    string? RenderingControlUrl)
{
    public string Subtitle
    {
        get
        {
            var ip = string.IsNullOrWhiteSpace(IpAddress) ? "IP 未知" : $"IP {IpAddress}";
            return string.IsNullOrWhiteSpace(Manufacturer) ? ip : $"{ip} · {Manufacturer}";
        }
    }
}
