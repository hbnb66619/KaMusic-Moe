using System.Buffers;
using System.Text.Json;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.ViewModels;

namespace KugouAvaloniaPlayer.Services.ListenTogether;

/// <summary>一起听传输用的歌曲信息（只保留能重建 SongItem 并播放的字段）。</summary>
public sealed class ListenTogetherSongInfo
{
    public string Hash { get; set; } = "";
    public string Name { get; set; } = "";
    public string Singer { get; set; } = "";
    public string AlbumId { get; set; } = "";
    public string AlbumName { get; set; } = "";
    public long AlbumAudioId { get; set; }
    public long AudioId { get; set; }
    public long FileId { get; set; }
    public double DurationSeconds { get; set; }
    public string? Cover { get; set; }
    public string? LocalFilePath { get; set; }
    public string? LocalSourceType { get; set; }
    public long LocalTrackId { get; set; }
    public string? RemoteUrl { get; set; }
    public int PlaybackSource { get; set; }

    public static ListenTogetherSongInfo FromSong(SongItem song) => new()
    {
        Hash = song.Hash,
        Name = song.Name,
        Singer = song.Singer,
        AlbumId = song.AlbumId,
        AlbumName = song.AlbumName,
        AlbumAudioId = song.AlbumAudioId,
        AudioId = song.AudioId,
        FileId = song.FileId,
        DurationSeconds = song.DurationSeconds,
        Cover = song.Cover,
        LocalFilePath = song.LocalFilePath,
        LocalSourceType = song.LocalSourceType,
        LocalTrackId = song.LocalTrackId,
        RemoteUrl = song.RemoteUrl,
        PlaybackSource = (int)song.PlaybackSource
    };

    public SongItem ToSong() => new()
    {
        Hash = Hash,
        Name = Name,
        Singer = Singer,
        AlbumId = AlbumId,
        AlbumName = AlbumName,
        AlbumAudioId = AlbumAudioId,
        AudioId = AudioId,
        FileId = FileId,
        DurationSeconds = DurationSeconds,
        Cover = string.IsNullOrWhiteSpace(Cover) ? CoverAssets.Song : Cover,
        LocalFilePath = LocalFilePath,
        LocalSourceType = LocalSourceType,
        LocalTrackId = LocalTrackId,
        RemoteUrl = RemoteUrl,
        PlaybackSource = (SongPlaybackSource)PlaybackSource
    };
}

public sealed class ListenTogetherMessage
{
    /// <summary>
    /// state = 完整状态快照；hi = 我来了，请同步；bye = 我走了；
    /// kick = 房主踢人（Target 为被踢成员）；host = 新房主接任公告。
    /// </summary>
    public string Type { get; set; } = "state";

    public string ClientId { get; set; } = "";
    public string Name { get; set; } = "";
    public long Stamp { get; set; }
    public bool Playing { get; set; }
    public double Position { get; set; }
    public ListenTogetherSongInfo? Song { get; set; }

    /// <summary>房主的 ClientId。</summary>
    public string HostId { get; set; } = "";

    /// <summary>是否仅房主能切歌 / 暂停 / 拖动进度。</summary>
    public bool HostOnly { get; set; }

    /// <summary>kick 消息的目标成员 ClientId。</summary>
    public string Target { get; set; } = "";
}

/// <summary>一起听消息的手写 JSON 编解码（不依赖反射，AOT / 裁剪安全）。</summary>
public static class ListenTogetherCodec
{
    public static byte[] Encode(ListenTogetherMessage message)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("v", 1);
            writer.WriteString("t", message.Type);
            writer.WriteString("c", message.ClientId);
            writer.WriteString("n", message.Name);
            writer.WriteNumber("s", message.Stamp);
            if (!string.IsNullOrEmpty(message.HostId))
                writer.WriteString("hd", message.HostId);
            if (message.Type is "state" or "host")
                writer.WriteBoolean("ho", message.HostOnly);
            if (!string.IsNullOrEmpty(message.Target))
                writer.WriteString("tg", message.Target);
            if (message.Type == "state")
            {
                writer.WriteBoolean("pl", message.Playing);
                writer.WriteNumber("p", Math.Round(message.Position, 2));
                if (message.Song is { } song)
                {
                    writer.WriteStartObject("g");
                    writer.WriteString("h", song.Hash);
                    writer.WriteString("nm", song.Name);
                    writer.WriteString("sg", song.Singer);
                    writer.WriteString("ai", song.AlbumId);
                    writer.WriteString("an", song.AlbumName);
                    writer.WriteNumber("aa", song.AlbumAudioId);
                    writer.WriteNumber("au", song.AudioId);
                    writer.WriteNumber("fi", song.FileId);
                    writer.WriteNumber("du", song.DurationSeconds);
                    if (!string.IsNullOrEmpty(song.Cover))
                        writer.WriteString("cv", song.Cover);
                    if (!string.IsNullOrEmpty(song.LocalFilePath))
                        writer.WriteString("lf", song.LocalFilePath);
                    if (!string.IsNullOrEmpty(song.LocalSourceType))
                        writer.WriteString("ls", song.LocalSourceType);
                    if (song.LocalTrackId != 0)
                        writer.WriteNumber("lt", song.LocalTrackId);
                    if (!string.IsNullOrEmpty(song.RemoteUrl))
                        writer.WriteString("ru", song.RemoteUrl);
                    writer.WriteNumber("ps", song.PlaybackSource);
                    writer.WriteEndObject();
                }
            }
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static ListenTogetherMessage? Decode(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var message = new ListenTogetherMessage
            {
                Type = GetString(root, "t") ?? "",
                ClientId = GetString(root, "c") ?? "",
                Name = GetString(root, "n") ?? "",
                Stamp = GetLong(root, "s"),
                Playing = GetBool(root, "pl"),
                Position = GetDouble(root, "p"),
                HostId = GetString(root, "hd") ?? "",
                HostOnly = GetBool(root, "ho"),
                Target = GetString(root, "tg") ?? ""
            };
            if (message.ClientId.Length == 0 || message.Type.Length == 0)
                return null;
            if (root.TryGetProperty("g", out var g) && g.ValueKind == JsonValueKind.Object)
            {
                message.Song = new ListenTogetherSongInfo
                {
                    Hash = GetString(g, "h") ?? "",
                    Name = GetString(g, "nm") ?? "",
                    Singer = GetString(g, "sg") ?? "",
                    AlbumId = GetString(g, "ai") ?? "",
                    AlbumName = GetString(g, "an") ?? "",
                    AlbumAudioId = GetLong(g, "aa"),
                    AudioId = GetLong(g, "au"),
                    FileId = GetLong(g, "fi"),
                    DurationSeconds = GetDouble(g, "du"),
                    Cover = GetString(g, "cv"),
                    LocalFilePath = GetString(g, "lf"),
                    LocalSourceType = GetString(g, "ls"),
                    LocalTrackId = GetLong(g, "lt"),
                    RemoteUrl = GetString(g, "ru"),
                    PlaybackSource = (int)GetLong(g, "ps")
                };
            }
            return message;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long GetLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var result) ? result : 0;

    private static double GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var result) ? result : 0;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
