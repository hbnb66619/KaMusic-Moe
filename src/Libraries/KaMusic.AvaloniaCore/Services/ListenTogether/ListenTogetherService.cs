using System.ComponentModel;
using System.Security.Cryptography;
using Avalonia.Threading;
using KugouAvaloniaPlayer.ViewModels;
using Serilog;

namespace KugouAvaloniaPlayer.Services.ListenTogether;

public sealed record ListenTogetherMember(string ClientId, string Name, bool IsSelf, bool IsHost);

/// <summary>
///     “一起听”房间服务：通过公共 MQTT Broker 中继房间状态，实现异地多人同步听歌。
///     规则：默认所有成员都能切歌 / 暂停 / 拖动进度，房主可以在房间设置里改为“仅房主能切歌”，
///     按状态时间戳（Stamp）裁决先后；房主可以把成员踢出房间；
///     各自播放自己的音源，进度自动对齐；掉线后自动重连并请求房间快照。
/// </summary>
public sealed class ListenTogetherService : IDisposable
{
    private const string BrokerHost = "broker.emqx.io";
    private const int BrokerPort = 1883;
    private const string TopicPrefix = "kamusic/ltsync/v1/";
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private const int TickIntervalMs = 500;
    private const long HeartbeatIntervalMs = 6000;
    private const long MemberTtlMs = 20000;
    private const long JoinWaitMs = 2500;
    private const long LocalPublishDebounceMs = 400;
    private const long SuppressLocalWindowMs = 1500;
    private const double LocalSeekJumpThreshold = 2.5;
    private const double DriftCorrectionThreshold = 1.8;
    private const int MaxNicknameLength = 12;

    private readonly PlayerViewModel _player;
    private readonly ILogger _logger = Log.ForContext<ListenTogetherService>();
    private readonly object _stateLock = new();

    private readonly Dictionary<string, MemberEntry> _members = new();
    private string _status = "还没加入房间喵~";
    private string _clientId = "";
    private string _nickname = "猫友";
    private string _roomCode = "";
    private string _hostId = "";
    private bool _hostOnly;
    private long _stamp;
    private bool _roomHasState;
    private ListenTogetherSongInfo? _roomSong;
    private bool _roomPlaying;
    private double _roomPos;
    private long _roomStampLocalMs;
    private long _localDirtySinceMs;
    private long _lastHeartbeatMs;
    private long _lastTickMs;
    private double _lastPos;
    private bool _lastPlaying;
    private string _lastSongKey = "";
    private int _inRoom;
    private int _connected;
    private int _applying;
    private long _suppressLocalUntilMs;
    private long _disposed;
    private MqttLiteClient? _client;
    private string? _topic;
    private CancellationTokenSource? _cts;
    private Timer? _tickTimer;

    public ListenTogetherService(PlayerViewModel player)
    {
        _player = player;
        _player.PropertyChanged += OnPlayerPropertyChanged;
    }

    /// <summary>房间信息变化（成员、状态、房间码等），总是在 UI 线程触发。</summary>
    public event Action? Changed;

    public bool IsInRoom => Volatile.Read(ref _inRoom) == 1;
    public bool IsConnected => Volatile.Read(ref _connected) == 1;
    public string RoomCode => _roomCode;
    public string Nickname => _nickname;

    /// <summary>本机是否为房主（创建房间的人是房主，房主离开后由剩余成员按 ClientId 最小者接任）。</summary>
    public bool IsHost
    {
        get { lock (_stateLock) return _clientId.Length > 0 && _hostId == _clientId; }
    }

    /// <summary>是否开启了“仅房主能切歌”。</summary>
    public bool HostOnlyControl
    {
        get { lock (_stateLock) return _hostOnly; }
    }

    /// <summary>本机是否因为“仅房主能切歌”而被限制了播放控制。</summary>
    private bool IsControlRestricted
    {
        get
        {
            lock (_stateLock)
                return _hostOnly && _hostId.Length > 0 && _hostId != _clientId;
        }
    }

    public string StatusText
    {
        get { lock (_stateLock) return _status; }
    }

    public string? RoomSongText
    {
        get
        {
            lock (_stateLock)
            {
                if (_roomSong is not { } song)
                    return null;
                return string.IsNullOrWhiteSpace(song.Singer) ? song.Name : $"{song.Name} - {song.Singer}";
            }
        }
    }

    public IReadOnlyList<ListenTogetherMember> GetMembers()
    {
        lock (_stateLock)
        {
            return _members
                .Select(pair => new ListenTogetherMember(pair.Key, pair.Value.Name, pair.Key == _clientId, pair.Key == _hostId))
                .OrderByDescending(member => member.IsHost)
                .ThenByDescending(member => member.IsSelf)
                .ThenBy(member => member.Name, StringComparer.Ordinal)
                .ToList();
        }
    }

    public static string GenerateRoomCode()
    {
        var bytes = RandomNumberGenerator.GetBytes(6);
        var chars = new char[6];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = CodeAlphabet[bytes[i] % CodeAlphabet.Length];
        return new string(chars);
    }

    public static string NormalizeRoomCode(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "";
        var builder = new System.Text.StringBuilder(6);
        foreach (var ch in input.Trim().ToUpperInvariant())
        {
            if (char.IsLetterOrDigit(ch))
                builder.Append(ch);
        }
        return builder.ToString();
    }

    /// <summary>把输入框里的内容规范成房间码可用字符（大写、去混淆字母、最长 6 位）。</summary>
    public static string FilterRoomCodeInput(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "";
        var builder = new System.Text.StringBuilder(6);
        foreach (var ch in input.Trim().ToUpperInvariant())
        {
            if (CodeAlphabet.Contains(ch) && builder.Length < 6)
                builder.Append(ch);
        }
        return builder.ToString();
    }

    public Task<bool> CreateRoomAsync(string nickname) => JoinCoreAsync(GenerateRoomCode(), nickname, isCreator: true);

    public Task<bool> JoinRoomAsync(string? roomCode, string nickname)
    {
        var code = NormalizeRoomCode(roomCode);
        if (code.Length != 6 || code.Any(ch => !CodeAlphabet.Contains(ch)))
        {
            SetStatus("房间码不对喵~，应该是 6 位字母或数字");
            return Task.FromResult(false);
        }
        return JoinCoreAsync(code, nickname, isCreator: false);
    }

    private async Task<bool> JoinCoreAsync(string code, string nickname, bool isCreator)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        await LeaveAsync().ConfigureAwait(true);

        var cts = new CancellationTokenSource();
        _cts = cts;
        _clientId = "ka" + Guid.NewGuid().ToString("N")[..12];
        _nickname = SanitizeNickname(nickname);
        _roomCode = code;
        _topic = TopicPrefix + code;
        var now = Environment.TickCount64;
        lock (_stateLock)
        {
            _hostId = isCreator ? _clientId : "";
            _hostOnly = false;
            _stamp = 0;
            _roomHasState = false;
            _roomSong = null;
            _roomPlaying = false;
            _roomPos = 0;
            _roomStampLocalMs = now;
            _localDirtySinceMs = 0;
            _lastHeartbeatMs = now;
            _members.Clear();
            _members[_clientId] = new MemberEntry(_nickname, now);
        }

        SetStatus($"正在连接房间 {code} 喵~");
        var client = new MqttLiteClient(BrokerHost, BrokerPort, _clientId);
        client.MessageReceived += OnWireMessage;
        client.Disconnected += OnClientDisconnected;
        _client = client;

        bool ok;
        try
        {
            ok = await client.ConnectAsync([_topic], cts.Token).ConfigureAwait(true);
        }
        catch
        {
            ok = false;
        }

        if (!ok || cts.IsCancellationRequested || !ReferenceEquals(_client, client))
        {
            client.MessageReceived -= OnWireMessage;
            client.Disconnected -= OnClientDisconnected;
            try { await client.DisposeAsync(); } catch { /* ignore */ }
            if (ReferenceEquals(_client, client))
            {
                _client = null;
                _topic = null;
                _roomCode = "";
                _cts = null;
                cts.Dispose();
            }
            SetStatus("连不上中转服务器喵~，检查网络后再试一次");
            return false;
        }

        Volatile.Write(ref _inRoom, 1);
        Volatile.Write(ref _connected, 1);
        ResetLocalBaseline();
        lock (_stateLock)
        {
            _lastHeartbeatMs = Environment.TickCount64;
        }
        StartTimer();
        SetStatus($"已进入房间 {code} 喵~");
        _ = SendHiAsync();
        _ = SeedRoomIfEmptyAsync(cts.Token);
        return true;
    }

    private async Task SeedRoomIfEmptyAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay((int)JoinWaitMs, ct).ConfigureAwait(true);
        }
        catch
        {
            return;
        }

        if (ct.IsCancellationRequested || !IsInRoom || Volatile.Read(ref _connected) == 0)
            return;

        bool empty;
        lock (_stateLock)
            empty = !_roomHasState;
        if (!empty)
            return;

        // 房间是新建的（或暂时没人应答）：以本机当前播放状态作为房间初始状态。
        // 如果房间还没有房主（例如首位加入者进了空房间），由本机接任房主。
        lock (_stateLock)
        {
            if (_hostId.Length == 0)
                _hostId = _clientId;
        }
        PublishLocalSnapshot(bumpStamp: true);
    }

    public async Task LeaveAsync()
    {
        var wasInRoom = IsInRoom;
        Volatile.Write(ref _inRoom, 0);
        Volatile.Write(ref _connected, 0);
        StopTimer();
        var oldCts = _cts;
        _cts = null;
        try { oldCts?.Cancel(); } catch { /* ignore */ }
        try { oldCts?.Dispose(); } catch { /* ignore */ }

        var client = _client;
        var topic = _topic;
        _client = null;
        _topic = null;

        if (client is not null)
        {
            if (wasInRoom && topic is not null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(600);
                    var bye = ListenTogetherCodec.Encode(new ListenTogetherMessage
                    {
                        Type = "bye",
                        ClientId = _clientId,
                        Name = _nickname
                    });
                    await client.PublishAsync(topic, bye, cts.Token).ConfigureAwait(false);
                    await Task.Delay(120).ConfigureAwait(false);
                }
                catch
                {
                    // ignore
                }
            }

            client.MessageReceived -= OnWireMessage;
            client.Disconnected -= OnClientDisconnected;
            try { await client.DisposeAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }

        _roomCode = "";
        lock (_stateLock)
        {
            _members.Clear();
            _hostId = "";
            _hostOnly = false;
            _stamp = 0;
            _roomHasState = false;
            _roomSong = null;
            _roomPlaying = false;
            _roomPos = 0;
            _localDirtySinceMs = 0;
        }

        if (wasInRoom)
            SetStatus("已离开房间喵~");
    }

    private void StartTimer()
    {
        StopTimer();
        _tickTimer = new Timer(_ => OnTick(), null, TickIntervalMs, TickIntervalMs);
    }

    private void StopTimer()
    {
        var timer = Interlocked.Exchange(ref _tickTimer, null);
        try { timer?.Dispose(); } catch { /* ignore */ }
    }

    private void OnTick()
    {
        if (!IsInRoom)
            return;
        Dispatcher.UIThread.Post(TickOnUiThread, DispatcherPriority.Background);
    }

    private void TickOnUiThread()
    {
        if (!IsInRoom || Volatile.Read(ref _applying) != 0)
            return;

        var now = Environment.TickCount64;
        var changed = false;

        // 成员过期清理
        List<string>? expired = null;
        lock (_stateLock)
        {
            foreach (var pair in _members)
            {
                if (pair.Key == _clientId)
                    continue;
                if (now - pair.Value.LastSeenMs > MemberTtlMs)
                    (expired ??= []).Add(pair.Key);
            }
            if (expired is not null)
            {
                foreach (var id in expired)
                    _members.Remove(id);
                changed = true;
            }
        }
        if (changed)
            NotifyChanged();

        var restricted = IsControlRestricted;
        if (!_player.IsDraggingProgress)
        {
            var song = _player.CurrentPlayingSong;
            var playing = _player.IsPlayingAudio;
            var pos = _player.CurrentPositionSeconds;
            var songKey = SongKey(song);
            var dtMs = now - _lastTickMs;

            if (dtMs is > 0 and < 5000)
            {
                if (songKey != _lastSongKey || playing != _lastPlaying)
                {
                    ResetLocalBaseline();
                    if (restricted)
                        TryEnforceRestrictedState();
                    else
                        MarkLocalDirty(now);
                }
                else
                {
                    var expectedLocal = _lastPos + (playing ? dtMs / 1000.0 : 0);
                    if (Math.Abs(pos - expectedLocal) > LocalSeekJumpThreshold)
                    {
                        // 本机拖动或点击了进度条 → 作为本机主动作广播出去
                        ResetLocalBaseline();
                        if (restricted)
                        {
                            TryEnforceRestrictedState();
                            TryCorrectDrift(now, pos, playing);
                        }
                        else
                        {
                            MarkLocalDirty(now);
                        }
                    }
                    else
                    {
                        TryCorrectDrift(now, pos, playing);
                    }
                }
            }
            else
            {
                ResetLocalBaseline();
            }
        }

        // 本机动作去抖后发布
        long dirtySince;
        lock (_stateLock)
            dirtySince = _localDirtySinceMs;
        if (dirtySince > 0 && now - dirtySince >= LocalPublishDebounceMs && now >= _suppressLocalUntilMs)
        {
            lock (_stateLock)
                _localDirtySinceMs = 0;
            PublishLocalSnapshot(bumpStamp: true);
            lock (_stateLock)
                _lastHeartbeatMs = now;
            return;
        }

        // 心跳：维持在线并让新加入的人拿到快照
        long heartbeatAt;
        lock (_stateLock)
            heartbeatAt = _lastHeartbeatMs;
        if (now - heartbeatAt >= HeartbeatIntervalMs)
        {
            lock (_stateLock)
                _lastHeartbeatMs = now;
            if (Volatile.Read(ref _connected) == 0)
                return;
            long stamp;
            lock (_stateLock)
                stamp = _stamp;
            if (stamp == 0)
                _ = SendHiAsync();
            else
                PublishLocalSnapshot(bumpStamp: false);
        }
    }

    private void TryCorrectDrift(long now, double pos, bool playing)
    {
        if (!_roomHasState || _roomSong is null)
            return;
        var song = _player.CurrentPlayingSong;
        if (song is null || !IsSameSong(song, _roomSong))
            return;
        if (_roomPlaying && !playing)
            return;
        if (!_roomPlaying && playing)
            return;

        var roomExpected = _roomPos + (_roomPlaying ? Math.Max(0, now - _roomStampLocalMs) / 1000.0 : 0);
        var total = _player.TotalDurationSeconds;
        if (total > 0 && roomExpected > total - 0.3)
            roomExpected = Math.Max(0, total - 0.3);
        if (Math.Abs(pos - roomExpected) <= DriftCorrectionThreshold)
            return;

        SeekTo(roomExpected);
        ResetLocalBaseline();
        lock (_stateLock)
        {
            _roomPos = roomExpected;
            _roomStampLocalMs = now;
        }
    }

    private void MarkLocalDirty(long now)
    {
        if (now < _suppressLocalUntilMs)
            return;
        lock (_stateLock)
        {
            if (_localDirtySinceMs == 0)
                _localDirtySinceMs = now;
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsInRoom || Volatile.Read(ref _applying) != 0)
            return;
        if (e.PropertyName is not (nameof(PlayerViewModel.CurrentPlayingSong) or nameof(PlayerViewModel.IsPlayingAudio)))
            return;
        if (IsControlRestricted)
        {
            // 仅房主能切歌：普通成员本地切歌 / 暂停会被拉回房间状态
            TryEnforceRestrictedState();
            return;
        }
        MarkLocalDirty(Environment.TickCount64);
    }

    /// <summary>仅房主能切歌时，把被限制成员的本地播放状态拉回房主广播的状态。</summary>
    private void TryEnforceRestrictedState()
    {
        if (!IsInRoom || Volatile.Read(ref _applying) != 0)
            return;
        ListenTogetherMessage? message = null;
        long receiveMs;
        lock (_stateLock)
        {
            if (!_hostOnly || _hostId.Length == 0 || _hostId == _clientId)
                return;
            if (!_roomHasState || _roomSong is not { } roomSong)
                return;
            receiveMs = _roomStampLocalMs;
            var now = Environment.TickCount64;
            var expected = _roomPos + (_roomPlaying ? Math.Max(0, now - receiveMs) / 1000.0 : 0);
            // 歌曲已经快到结尾：房主很快会广播下一首，先不抢回旧状态，避免自然播完后反复跳回
            if (_roomPlaying && roomSong.DurationSeconds > 0 && expected >= roomSong.DurationSeconds - 1.0)
                return;
            var sameSong = IsSameSong(_player.CurrentPlayingSong, roomSong);
            var samePlaying = _player.IsPlayingAudio == _roomPlaying;
            if (sameSong && samePlaying)
                return;
            message = new ListenTogetherMessage
            {
                Type = "state",
                ClientId = _hostId,
                Playing = _roomPlaying,
                Position = _roomPos,
                Song = roomSong
            };
        }

        if (message is not null)
            _ = ApplyRemoteStateAsync(message, receiveMs);
    }

    private void ResetLocalBaseline()
    {
        _lastTickMs = Environment.TickCount64;
        _lastPos = _player.CurrentPositionSeconds;
        _lastPlaying = _player.IsPlayingAudio;
        _lastSongKey = SongKey(_player.CurrentPlayingSong);
    }

    private void PublishLocalSnapshot(bool bumpStamp)
    {
        var client = _client;
        var topic = _topic;
        if (client is null || topic is null)
            return;

        if (IsControlRestricted)
        {
            // 仅房主能切歌：普通成员不覆盖房间状态，心跳只重复发送房主最近一次快照维持在线
            string hostId;
            bool hostOnly;
            long roomStamp;
            bool roomPlaying;
            double roomPos;
            ListenTogetherSongInfo? roomSong;
            lock (_stateLock)
            {
                hostId = _hostId;
                hostOnly = _hostOnly;
                roomStamp = _stamp;
                roomPlaying = _roomPlaying;
                roomPos = _roomPos;
                roomSong = _roomSong;
            }
            if (roomStamp == 0)
                return;
            _ = SendMessageAsync(client, topic, new ListenTogetherMessage
            {
                Type = "state",
                ClientId = _clientId,
                Name = _nickname,
                Stamp = roomStamp,
                Playing = roomPlaying,
                Position = roomPos,
                Song = roomSong,
                HostId = hostId,
                HostOnly = hostOnly
            });
            return;
        }

        var song = _player.CurrentPlayingSong;
        var playing = _player.IsPlayingAudio;
        var pos = _player.CurrentPositionSeconds;
        var now = Environment.TickCount64;
        var info = song is null ? null : ListenTogetherSongInfo.FromSong(song);
        long stamp;
        string host;
        bool onlyHost;
        lock (_stateLock)
        {
            if (bumpStamp || _stamp == 0)
                _stamp = Math.Max(_stamp, now) + 1;
            stamp = _stamp;
            _roomHasState = true;
            _roomSong = info;
            _roomPlaying = playing;
            _roomPos = pos;
            _roomStampLocalMs = now;
            host = _hostId;
            onlyHost = _hostOnly;
        }

        ResetLocalBaseline();
        _ = SendMessageAsync(client, topic, new ListenTogetherMessage
        {
            Type = "state",
            ClientId = _clientId,
            Name = _nickname,
            Stamp = stamp,
            Playing = playing,
            Position = pos,
            Song = info,
            HostId = host,
            HostOnly = onlyHost
        });
        NotifyChanged();
    }

    /// <summary>房主切换“仅房主能切歌 / 都能切歌”，成功后广播房间状态。</summary>
    public bool SetHostOnlyControl(bool hostOnly)
    {
        if (!IsInRoom)
            return false;
        lock (_stateLock)
        {
            if (_hostId != _clientId)
                return false;
            if (_hostOnly == hostOnly)
                return true;
            _hostOnly = hostOnly;
        }
        PublishLocalSnapshot(bumpStamp: true);
        return true;
    }

    /// <summary>房主把指定成员踢出房间；成功后本机列表移除该成员并广播 kick 消息。</summary>
    public bool KickMember(string clientId)
    {
        if (!IsInRoom || string.IsNullOrEmpty(clientId) || clientId == _clientId)
            return false;

        var client = _client;
        var topic = _topic;
        string hostId;
        bool hostOnly;
        lock (_stateLock)
        {
            if (_hostId != _clientId || !_members.ContainsKey(clientId))
                return false;
            _members.Remove(clientId);
            hostId = _hostId;
            hostOnly = _hostOnly;
        }

        NotifyChanged();
        if (client is not null && topic is not null)
        {
            _ = SendMessageAsync(client, topic, new ListenTogetherMessage
            {
                Type = "kick",
                ClientId = _clientId,
                Name = _nickname,
                Target = clientId,
                HostId = hostId,
                HostOnly = hostOnly
            });
        }
        return true;
    }

    private async Task HandleKickedAsync()
    {
        if (!IsInRoom)
            return;
        await LeaveAsync();
        SetStatus("你已被房主移出房间喵~");
    }

    private Task SendHiAsync()
    {
        var client = _client;
        var topic = _topic;
        if (client is null || topic is null || Volatile.Read(ref _connected) == 0)
            return Task.CompletedTask;
        string hostId;
        lock (_stateLock)
            hostId = _hostId;
        return SendMessageAsync(client, topic, new ListenTogetherMessage
        {
            Type = "hi",
            ClientId = _clientId,
            Name = _nickname,
            HostId = hostId
        });
    }

    private Task SendHostAsync()
    {
        var client = _client;
        var topic = _topic;
        if (client is null || topic is null || Volatile.Read(ref _connected) == 0)
            return Task.CompletedTask;
        string hostId;
        bool hostOnly;
        lock (_stateLock)
        {
            hostId = _hostId;
            hostOnly = _hostOnly;
        }
        return SendMessageAsync(client, topic, new ListenTogetherMessage
        {
            Type = "host",
            ClientId = _clientId,
            Name = _nickname,
            HostId = hostId,
            HostOnly = hostOnly
        });
    }

    private Task RespondToHiAsync()
    {
        if (!IsInRoom)
            return Task.CompletedTask;
        // 仅房主能切歌时，普通成员不用自己的播放状态回应新人，统一由房主同步
        if (IsControlRestricted)
            return Task.CompletedTask;
        var client = _client;
        var topic = _topic;
        if (client is null || topic is null || Volatile.Read(ref _connected) == 0)
            return Task.CompletedTask;
        long stamp;
        bool isHost;
        lock (_stateLock)
        {
            stamp = _stamp;
            isHost = _hostId.Length > 0 && _hostId == _clientId;
        }
        if (stamp == 0)
        {
            // 房间还没有播放快照时，房主先广播房主身份，避免新人误以为没人当房主
            return isHost ? SendHostAsync() : Task.CompletedTask;
        }

        // 必须回到 UI 线程读取本机播放状态
        Dispatcher.UIThread.Post(() =>
        {
            if (IsInRoom)
                PublishLocalSnapshot(bumpStamp: false);
        }, DispatcherPriority.Background);
        return Task.CompletedTask;
    }

    private async Task SendMessageAsync(MqttLiteClient client, string topic, ListenTogetherMessage message)
    {
        try
        {
            using var cts = new CancellationTokenSource(4000);
            var payload = ListenTogetherCodec.Encode(message);
            await client.PublishAsync(topic, payload, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "一起听消息发送失败");
        }
    }

    private void OnWireMessage(string topic, byte[] payload)
    {
        if (topic != _topic)
            return;
        var message = ListenTogetherCodec.Decode(payload);
        if (message is null || message.ClientId == _clientId)
            return;

        var now = Environment.TickCount64;
        var apply = false;
        var replyHi = false;
        var changed = false;
        var kickSelf = false;
        var announceHost = false;
        lock (_stateLock)
        {
            if (message.Type == "kick")
            {
                // 只有当前房主发出的踢人消息才有效，也不把踢人消息当作普通上线包
                if (_hostId.Length > 0 && message.ClientId == _hostId)
                {
                    if (message.Target == _clientId)
                    {
                        kickSelf = true;
                    }
                    else if (!string.IsNullOrEmpty(message.Target) && _members.Remove(message.Target))
                    {
                        changed = true;
                    }
                }
            }
            else if (message.Type == "host")
            {
                _members[message.ClientId] = new MemberEntry(message.Name, now);
                if (_hostId != message.ClientId)
                {
                    _hostId = message.ClientId;
                    changed = true;
                }
            }
            else if (message.Type == "bye")
            {
                var wasHost = message.ClientId == _hostId;
                if (_members.Remove(message.ClientId))
                    changed = true;
                if (wasHost)
                {
                    // 房主离开：剩余成员里 ClientId 最小的一位接任房主，所有端按同一规则计算
                    string? next = null;
                    foreach (var id in _members.Keys)
                    {
                        if (next is null || string.CompareOrdinal(id, next) < 0)
                            next = id;
                    }
                    _hostId = next ?? "";
                    if (next == _clientId)
                        announceHost = true;
                    if (next is not null)
                        changed = true;
                }
            }
            else
            {
                _members[message.ClientId] = new MemberEntry(message.Name, now);
                changed = true;
            }

            if (message.Type == "hi")
            {
                replyHi = true;
            }
            else if (message.Type == "state")
            {
                // 房主身份与权限：首个消息可采纳声明的房主；已知房主后以现有房主为准
                if (_hostId.Length == 0 && message.HostId.Length > 0 &&
                    (message.HostId == message.ClientId || _members.ContainsKey(message.HostId)))
                {
                    _hostId = message.HostId;
                    _hostOnly = message.HostOnly;
                    changed = true;
                }

                var senderIsHost = _hostId.Length > 0 && message.ClientId == _hostId;
                if (senderIsHost && _hostOnly != message.HostOnly)
                {
                    _hostOnly = message.HostOnly;
                    changed = true;
                }

                var allowed = !_hostOnly || _hostId.Length == 0 || message.ClientId == _hostId;
                if (allowed && message.Stamp > _stamp)
                {
                    _stamp = message.Stamp;
                    _roomHasState = true;
                    _roomSong = message.Song;
                    _roomPlaying = message.Playing;
                    _roomPos = message.Position;
                    _roomStampLocalMs = now;
                    apply = true;
                }
            }
        }

        if (kickSelf)
        {
            Dispatcher.UIThread.Post(() => _ = HandleKickedAsync());
            return;
        }
        if (changed)
            NotifyChanged();
        if (announceHost)
            _ = SendHostAsync();
        if (replyHi)
            _ = RespondToHiAsync();
        if (apply)
        {
            long receiveMs;
            lock (_stateLock)
                receiveMs = _roomStampLocalMs;
            Dispatcher.UIThread.Post(() => _ = ApplyRemoteStateAsync(message, receiveMs), DispatcherPriority.Background);
        }
    }

    private async Task ApplyRemoteStateAsync(ListenTogetherMessage message, long receiveMs)
    {
        if (!IsInRoom)
            return;
        if (Interlocked.CompareExchange(ref _applying, 1, 0) != 0)
            return;
        _suppressLocalUntilMs = Environment.TickCount64 + SuppressLocalWindowMs;
        lock (_stateLock)
            _localDirtySinceMs = 0;
        try
        {
            var target = message.Song;
            if (target is null)
                return;
            if (string.IsNullOrEmpty(target.Hash) && string.IsNullOrEmpty(target.RemoteUrl) && string.IsNullOrEmpty(target.LocalFilePath))
                return;

            var sameSong = IsSameSong(_player.CurrentPlayingSong, target);
            if (!sameSong)
            {
                var item = target.ToSong();
                await _player.PlaySongAsync(item, [item]).ConfigureAwait(true);
                if (message.Playing)
                {
                    await WaitForPlayingAsync(1500).ConfigureAwait(true);
                }
                else
                {
                    await WaitForPlayingAsync(800).ConfigureAwait(true);
                    if (_player.IsPlayingAudio)
                        _player.TogglePlayPauseCommand.Execute(null);
                }
            }
            else if (_player.IsPlayingAudio != message.Playing)
            {
                _player.TogglePlayPauseCommand.Execute(null);
            }

            var elapsed = message.Playing ? Math.Max(0, Environment.TickCount64 - receiveMs) / 1000.0 : 0;
            var targetPos = message.Position + elapsed;
            var total = _player.TotalDurationSeconds;
            if (total > 0 && targetPos > total - 0.3)
                targetPos = Math.Max(0, total - 0.3);
            if (targetPos > 0.3 && Math.Abs(_player.CurrentPositionSeconds - targetPos) > 0.8)
                SeekTo(targetPos);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "一起听：应用房间状态失败");
        }
        finally
        {
            _suppressLocalUntilMs = Environment.TickCount64 + SuppressLocalWindowMs;
            ResetLocalBaseline();
            Interlocked.Exchange(ref _applying, 0);
            NotifyChanged();
        }
    }

    private async Task WaitForPlayingAsync(int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!_player.IsPlayingAudio && Environment.TickCount64 < deadline)
            await Task.Delay(50).ConfigureAwait(true);
    }

    private void SeekTo(double seconds)
    {
        if (_player.CurrentPlayingSong is null)
            return;
        var total = _player.TotalDurationSeconds;
        if (total > 0)
            seconds = Math.Min(seconds, Math.Max(0, total - 0.2));
        seconds = Math.Max(0, seconds);
        _player.BeginProgressDrag();
        _player.CommitProgressDrag(seconds);
    }

    private void OnClientDisconnected()
    {
        if (!IsInRoom)
            return;
        Volatile.Write(ref _connected, 0);
        SetStatus("掉线了喵~，正在重新连接");
        var token = _cts?.Token ?? CancellationToken.None;
        if (token.IsCancellationRequested)
            return;
        _ = Task.Run(() => ReconnectLoopAsync(token), CancellationToken.None);
    }

    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        int[] delays = [1500, 3000, 5000, 8000, 12000, 20000];
        var attempt = 0;
        while (!ct.IsCancellationRequested && IsInRoom && Volatile.Read(ref _connected) == 0)
        {
            try
            {
                await Task.Delay(delays[Math.Min(attempt, delays.Length - 1)], ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
            attempt++;
            var client = _client;
            var topic = _topic;
            if (client is null || topic is null)
                return;
            SetStatus($"正在重新连接喵~（第 {attempt} 次）");
            var ok = await client.ConnectAsync([topic], ct).ConfigureAwait(false);
            if (!ok)
                continue;
            if (ct.IsCancellationRequested || !IsInRoom)
                return;
            Volatile.Write(ref _connected, 1);
            SetStatus("已重新连接喵~，正在同步房间");
            await SendHiAsync().ConfigureAwait(false);
            return;
        }
    }

    private void SetStatus(string status)
    {
        lock (_stateLock)
            _status = status;
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        var handler = Changed;
        if (handler is null)
            return;
        if (Dispatcher.UIThread.CheckAccess())
            handler();
        else
            Dispatcher.UIThread.Post(handler, DispatcherPriority.Background);
    }

    private static string SanitizeNickname(string? nickname)
    {
        var value = (nickname ?? "").Trim();
        if (value.Length == 0)
            return "猫友";
        return value.Length > MaxNicknameLength ? value[..MaxNicknameLength] : value;
    }

    private static string SongKey(SongItem? song)
    {
        if (song is null)
            return "";
        if (!string.IsNullOrEmpty(song.Hash))
            return "h:" + song.Hash;
        if (song.LocalTrackId != 0)
            return "l:" + song.LocalTrackId;
        return $"n:{song.Name}|{song.Singer}";
    }

    private static string SongKey(ListenTogetherSongInfo? song)
    {
        if (song is null)
            return "";
        if (!string.IsNullOrEmpty(song.Hash))
            return "h:" + song.Hash;
        if (song.LocalTrackId != 0)
            return "l:" + song.LocalTrackId;
        return $"n:{song.Name}|{song.Singer}";
    }

    private static bool IsSameSong(SongItem? local, ListenTogetherSongInfo? remote) =>
        local is not null && remote is not null && SongKey(local) == SongKey(remote);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _player.PropertyChanged -= OnPlayerPropertyChanged;
        Volatile.Write(ref _inRoom, 0);
        Volatile.Write(ref _connected, 0);
        StopTimer();
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _cts?.Dispose(); } catch { /* ignore */ }
        _cts = null;
        var client = _client;
        _client = null;
        _topic = null;
        if (client is not null)
        {
            client.MessageReceived -= OnWireMessage;
            client.Disconnected -= OnClientDisconnected;
            _ = client.DisposeAsync().AsTask();
        }
    }

    private readonly record struct MemberEntry(string Name, long LastSeenMs);
}
