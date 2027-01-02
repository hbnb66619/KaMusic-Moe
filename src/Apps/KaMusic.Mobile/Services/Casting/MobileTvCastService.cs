using System.Net.Http;
using System.Net.Http.Headers;
using KugouAvaloniaPlayer.Services;
using KugouAvaloniaPlayer.ViewModels;
using Microsoft.Extensions.Logging;

namespace KaMusic.Mobile.Services.Casting;

/// <summary>
/// 手机端电视投屏服务：用 DLNA/UPnP AVTransport 把当前播放歌曲投到同一局域网里的电视。
/// 投屏期间手机继续当遥控器：本机静音，播放 / 暂停 / 切歌 / 拖动进度都同步给电视。
/// </summary>
public sealed class MobileTvCastService : IDisposable
{
    private readonly PlayerViewModel _player;
    private readonly IPlaybackSourceResolver _resolver;
    private readonly IMobilePlatformServices _platform;
    private readonly IKugouToastManager _toasts;
    private readonly ILogger<MobileTvCastService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CastHttpServer? _server;
    private DlnaRendererClient? _renderer;
    private TvCastDevice? _device;
    private CancellationTokenSource? _sessionCts;
    private Timer? _monitorTimer;
    private int _trackVersion;
    private bool _switchingTrack;
    private bool _disposed;
    private volatile bool _isCasting;
    private string? _nowPlayingText;
    private double _expectedPosition = -1;
    private DateTime _lastTickAt;

    public MobileTvCastService(
        PlayerViewModel player,
        IPlaybackSourceResolver resolver,
        IMobilePlatformServices platform,
        IKugouToastManager toasts,
        ILogger<MobileTvCastService> logger)
    {
        _player = player;
        _resolver = resolver;
        _platform = platform;
        _toasts = toasts;
        _logger = logger;
    }

    public bool IsCasting => _isCasting;
    public string? DeviceName => _device?.Name;
    public string? DeviceIp => _device?.IpAddress;
    public string? NowPlayingText => _nowPlayingText;

    public event Action? StateChanged;

    private void NotifyStateChanged()
    {
        try
        {
            StateChanged?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    public Task<IReadOnlyList<TvCastDevice>> ScanAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        DlnaDiscovery.DiscoverAsync(_platform, timeout, cancellationToken);

    public async Task CastToAsync(TvCastDevice device, CancellationToken cancellationToken = default)
    {
        await DisconnectCoreAsync(stopRenderer: true).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(MobileTvCastService));
            var localIp = DlnaDiscovery.GetLocalIpAddress();
            if (string.IsNullOrWhiteSpace(localIp))
                throw new InvalidOperationException("没找到手机的局域网地址喵~ 请先连接 Wi-Fi。");

            var server = new CastHttpServer();
            server.Start(localIp);
            var renderer = new DlnaRendererClient(device);
            _server = server;
            _renderer = renderer;
            _device = device;
            _sessionCts = new CancellationTokenSource();
            _isCasting = true;
            _switchingTrack = false;
            _expectedPosition = -1;
            _player.SetCastOutputMuted(true);
            _player.PropertyChanged += OnPlayerPropertyChanged;
            _monitorTimer = new Timer(_ => _ = MonitorTickAsync(), null, 1500, 1500);

            var song = _player.CurrentPlayingSong;
            if (song is not null)
            {
                _switchingTrack = true;
                try
                {
                    await CastTrackCoreAsync(song, _sessionCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _switchingTrack = false;
                    _expectedPosition = _player.CurrentPositionSeconds;
                    _lastTickAt = DateTime.UtcNow;
                }
            }
            _nowPlayingText = song is null ? "还没有播放歌曲喵~" : $"{song.DisplayTitle} - {song.Singer}";
        }
        catch
        {
            await CleanupCoreAsync(stopRenderer: true).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }

        NotifyStateChanged();
        _toasts.CreateToast().WithTitle("已连接电视喵~")
            .WithContent($"{device.Name}（{device.IpAddress}）").Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
    }

    public async Task DisconnectAsync()
    {
        var wasCasting = _isCasting;
        await DisconnectCoreAsync(stopRenderer: true).ConfigureAwait(false);
        NotifyStateChanged();
        if (wasCasting)
        {
            _toasts.CreateToast().WithTitle("已断开电视投屏喵~").Dismiss().After(TimeSpan.FromSeconds(2)).Queue();
        }
    }

    private async Task DisconnectCoreAsync(bool stopRenderer)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CleanupCoreAsync(stopRenderer).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CleanupCoreAsync(bool stopRenderer)
    {
        _isCasting = false;
        _switchingTrack = false;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        _monitorTimer?.Dispose();
        _monitorTimer = null;
        try
        {
            _player.SetCastOutputMuted(false);
        }
        catch (Exception)
        {
        }
        try
        {
            _sessionCts?.Cancel();
        }
        catch (Exception)
        {
        }
        _sessionCts?.Dispose();
        _sessionCts = null;
        if (stopRenderer && _renderer is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await _renderer.StopAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        _renderer?.Dispose();
        _renderer = null;
        if (_server is not null)
        {
            try
            {
                await _server.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        _server = null;
        _device = null;
        _nowPlayingText = null;
        _expectedPosition = -1;
    }

    private void OnPlayerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_isCasting)
            return;
        if (e.PropertyName == nameof(PlayerViewModel.CurrentPlayingSong))
            _ = SwitchTrackAsync();
        else if (e.PropertyName == nameof(PlayerViewModel.IsPlayingAudio))
            _ = SyncPlayStateAsync();
        else if (e.PropertyName == nameof(PlayerViewModel.MusicVolume))
            _ = SyncVolumeAsync();
    }

    private async Task SwitchTrackAsync()
    {
        var version = Interlocked.Increment(ref _trackVersion);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isCasting || _sessionCts is null || _renderer is null || _server is null)
                return;
            if (version != Volatile.Read(ref _trackVersion))
                return;
            var song = _player.CurrentPlayingSong;
            _switchingTrack = true;
            try
            {
                if (song is null)
                {
                    await _renderer.StopAsync(_sessionCts.Token).ConfigureAwait(false);
                    _nowPlayingText = "还没有播放歌曲喵~";
                }
                else
                {
                    await CastTrackCoreAsync(song, _sessionCts.Token).ConfigureAwait(false);
                    _nowPlayingText = $"{song.DisplayTitle} - {song.Singer}".Trim(' ', '-');
                }
            }
            finally
            {
                _switchingTrack = false;
                _expectedPosition = _player.CurrentPositionSeconds;
                _lastTickAt = DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "切换电视投屏歌曲失败");
            _toasts.CreateToast().WithTitle("切换投屏歌曲失败喵~").WithContent("可以在投屏面板里断开后重试。")
                .Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
        }
        finally
        {
            _gate.Release();
        }
        NotifyStateChanged();
    }

    private async Task CastTrackCoreAsync(SongItem song, CancellationToken token)
    {
        var server = _server ?? throw new InvalidOperationException("投屏服务未启动喵~");
        var renderer = _renderer ?? throw new InvalidOperationException("投屏服务未启动喵~");
        var (source, isLocal, mime, extension) = await ResolveCastSourceAsync(song, token).ConfigureAwait(false);
        var trackToken = Guid.NewGuid().ToString("N");
        server.SetMedia(new CastMediaSource(trackToken, isLocal, source, mime, extension));
        server.SetCover(trackToken, song.Cover);
        var streamUrl = $"{server.BaseUrl}/stream/{trackToken}{extension}";
        var coverUrl = string.IsNullOrWhiteSpace(song.Cover) ? null : $"{server.BaseUrl}/cover/{trackToken}.jpg";
        var metadata = DlnaRendererClient.BuildDidlMetadata(
            song.Name, song.Singer, song.AlbumName, coverUrl, streamUrl, mime, song.DurationSeconds);
        await renderer.SetAvTransportUriAsync(streamUrl, metadata, token).ConfigureAwait(false);
        if (_player.IsPlayingAudio)
        {
            await renderer.PlayAsync(token).ConfigureAwait(false);
            var position = _player.CurrentPositionSeconds;
            if (position > 1.5)
            {
                try
                {
                    await renderer.SeekAsync(TimeSpan.FromSeconds(position), token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "电视投屏定位到当前进度失败");
                }
            }
        }
    }

    private async Task<(string Source, bool IsLocal, string Mime, string Extension)> ResolveCastSourceAsync(
        SongItem song, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var result = await _resolver.ResolveAsync(song, _player.MusicQuality, timeout.Token).ConfigureAwait(false);
        if (!result.Success || string.IsNullOrWhiteSpace(result.Source))
            throw new InvalidOperationException("没拿到这首歌的播放地址喵~");

        var source = result.Source;
        var isLocal = result.IsLocal || (!source.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                         && !source.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var extension = GetExtension(source);
        return (source, isLocal, MimeForExtension(extension), extension);
    }

    internal static string GetExtension(string source)
    {
        string path;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            path = uri.AbsolutePath;
        else
            path = source;
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".mp3" => ".mp3",
            ".flac" => ".flac",
            ".m4a" => ".m4a",
            ".aac" => ".aac",
            ".mp4" => ".mp4",
            ".wav" => ".wav",
            ".ogg" => ".ogg",
            ".opus" => ".opus",
            _ => ".mp3"
        };
    }

    internal static string MimeForExtension(string extension) => extension switch
    {
        ".flac" => "audio/flac",
        ".m4a" or ".mp4" or ".aac" => "audio/mp4",
        ".wav" => "audio/wav",
        ".ogg" or ".opus" => "audio/ogg",
        _ => "audio/mpeg"
    };

    private async Task SyncPlayStateAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isCasting || _switchingTrack || _renderer is null || _sessionCts is null)
                return;
            if (_player.IsPlayingAudio)
                await _renderer.PlayAsync(_sessionCts.Token).ConfigureAwait(false);
            else
                await _renderer.PauseAsync(_sessionCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "同步电视播放状态失败");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SyncVolumeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isCasting || _renderer is null || _sessionCts is null)
                return;
            await _renderer.SetVolumeAsync((int)Math.Round(_player.MusicVolume * 100), _sessionCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "同步电视音量失败");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task MonitorTickAsync()
    {
        if (!_isCasting || _switchingTrack || _disposed)
            return;
        var now = DateTime.UtcNow;
        var position = _player.CurrentPositionSeconds;
        if (!_player.IsPlayingAudio || _expectedPosition < 0)
        {
            _expectedPosition = position;
            _lastTickAt = now;
            return;
        }
        var elapsed = (now - _lastTickAt).TotalSeconds;
        if (elapsed <= 0 || elapsed > 10)
        {
            _expectedPosition = position;
            _lastTickAt = now;
            return;
        }
        var expected = _expectedPosition + elapsed;
        var jumped = Math.Abs(position - expected) > 3.0;
        _expectedPosition = position;
        _lastTickAt = now;
        if (!jumped)
            return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isCasting || _switchingTrack || _renderer is null || _sessionCts is null)
                return;
            await _renderer.SeekAsync(TimeSpan.FromSeconds(position), _sessionCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "同步电视播放进度失败");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _isCasting = false;
        try
        {
            _player.PropertyChanged -= OnPlayerPropertyChanged;
            _monitorTimer?.Dispose();
            _monitorTimer = null;
            _player.SetCastOutputMuted(false);
            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            _sessionCts = null;
        }
        catch (Exception)
        {
        }
        try
        {
            _renderer?.Dispose();
        }
        catch (Exception)
        {
        }
        _renderer = null;
        if (_server is not null)
            _ = _server.DisposeAsync();
        _server = null;
    }
}
