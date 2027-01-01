using System.Net.Sockets;

namespace KugouAvaloniaPlayer.Services.ListenTogether;

/// <summary>
///     极简 MQTT 3.1.1 客户端（仅 QoS 0）：连接公共 Broker，订阅主题并收发消息。
///     纯 Socket 实现，不依赖第三方包，兼容 Android AOT 与裁剪。
/// </summary>
public sealed class MqttLiteClient : IAsyncDisposable
{
    private const int KeepAliveSeconds = 30;
    private readonly string _host;
    private readonly int _port;
    private readonly string _clientId;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private TaskCompletionSource<bool>? _connAck;
    private TaskCompletionSource<bool>? _subAck;
    private int _disposed;
    private int _faulted;

    public MqttLiteClient(string host, int port, string clientId)
    {
        _host = host;
        _port = port;
        _clientId = clientId;
    }

    /// <summary>收到 PUBLISH 消息（topic, payload）。回调在网络线程上触发。</summary>
    public event Action<string, byte[]>? MessageReceived;

    /// <summary>连接意外断开（非主动 Dispose）时触发。</summary>
    public event Action? Disconnected;

    public bool IsConnected => Volatile.Read(ref _faulted) == 0 && _stream is not null && Volatile.Read(ref _disposed) == 0;

    public async Task<bool> ConnectAsync(string[] topics, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await CloseTransportAsync().ConfigureAwait(false);
        Volatile.Write(ref _faulted, 0);

        var tcp = new TcpClient();
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(8));
            await tcp.ConnectAsync(_host, _port, connectCts.Token).ConfigureAwait(false);
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            _tcp = tcp;
            _stream = stream;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            _connAck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // 读取循环必须先启动，否则没人读 CONNACK/SUBACK 会超时。
            _ = Task.Run(() => ReadLoopAsync(stream, token), CancellationToken.None);
            await SendPacketAsync(BuildConnectPacket(_clientId, KeepAliveSeconds), ct).ConfigureAwait(false);
            var ackTask = _connAck.Task;
            var ack = await Task.WhenAny(ackTask, Task.Delay(TimeSpan.FromSeconds(8), token)).ConfigureAwait(false) == ackTask
                      && await ackTask.ConfigureAwait(false);
            if (!ack)
            {
                await CloseTransportAsync().ConfigureAwait(false);
                return false;
            }

            if (topics.Length == 0)
            {
                _ = Task.Run(() => PingLoopAsync(token), CancellationToken.None);
                return true;
            }

            _subAck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var body = new MemoryStream();
            body.WriteByte(0x00);
            body.WriteByte(0x01); // packet identifier = 1
            foreach (var topic in topics)
                WriteUtf8String(body, topic);
            body.WriteByte(0x00); // requested QoS = 0
            await SendPacketAsync(WrapPacket(0x82, body.ToArray()), ct).ConfigureAwait(false);
            var subTask = _subAck.Task;
            var sub = await Task.WhenAny(subTask, Task.Delay(TimeSpan.FromSeconds(8), token)).ConfigureAwait(false) == subTask
                      && await subTask.ConfigureAwait(false);
            if (!sub)
            {
                await CloseTransportAsync().ConfigureAwait(false);
                return false;
            }

            _ = Task.Run(() => PingLoopAsync(token), CancellationToken.None);
            return true;
        }
        catch
        {
            try { tcp.Dispose(); } catch { /* ignore */ }
            await CloseTransportAsync().ConfigureAwait(false);
            return false;
        }
    }

    public async Task<bool> PublishAsync(string topic, byte[] payload, CancellationToken ct)
    {
        if (Volatile.Read(ref _faulted) != 0 || _stream is null)
            return false;
        var body = new MemoryStream();
        WriteUtf8String(body, topic);
        body.Write(payload, 0, payload.Length);
        try
        {
            await SendPacketAsync(WrapPacket(0x30, body.ToArray()), ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task SendPacketAsync(byte[] packet, CancellationToken ct)
    {
        var stream = _stream ?? throw new IOException("未连接");
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(packet, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReadLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[5];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
                var first = header[0];
                var remaining = 0;
                var multiplier = 1;
                for (var i = 0; i < 4; i++)
                {
                    await stream.ReadExactlyAsync(header.AsMemory(0, 1), ct).ConfigureAwait(false);
                    var b = header[0];
                    remaining += (b & 0x7F) * multiplier;
                    if ((b & 0x80) == 0)
                        break;
                    multiplier <<= 7;
                }

                if (remaining < 0 || remaining > 1024 * 1024)
                    throw new IOException("数据包过大");

                var body = remaining == 0 ? [] : new byte[remaining];
                if (remaining > 0)
                    await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);

                switch (first >> 4)
                {
                    case 2: // CONNACK
                        _connAck?.TrySetResult(body.Length >= 2 && body[1] == 0);
                        break;
                    case 9: // SUBACK
                        _subAck?.TrySetResult(body.Length >= 3 && body[^1] != 0x80);
                        break;
                    case 3: // PUBLISH
                        HandlePublish(first, body);
                        break;
                    case 13: // PINGRESP
                    default:
                        break;
                }
            }
        }
        catch
        {
            // 主动关闭或网络中断
        }

        if (Volatile.Read(ref _disposed) == 0 && !ct.IsCancellationRequested)
        {
            Volatile.Write(ref _faulted, 1);
            _connAck?.TrySetResult(false);
            _subAck?.TrySetResult(false);
            try { Disconnected?.Invoke(); } catch { /* ignore */ }
        }
    }

    private void HandlePublish(byte first, byte[] body)
    {
        var qos = (first >> 1) & 0x03;
        if (body.Length < 2)
            return;
        var topicLength = (body[0] << 8) | body[1];
        var offset = 2 + topicLength;
        if (qos > 0)
            offset += 2; // packet identifier
        if (offset > body.Length)
            return;
        var topic = System.Text.Encoding.UTF8.GetString(body, 2, topicLength);
        var payload = body[offset..];
        try
        {
            MessageReceived?.Invoke(topic, payload);
        }
        catch
        {
            // ignore
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(KeepAliveSeconds / 2), ct).ConfigureAwait(false);
                if (Volatile.Read(ref _faulted) != 0)
                    return;
                await SendPacketAsync([0xC0, 0x00], ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // ignore
        }
    }

    private static byte[] BuildConnectPacket(string clientId, int keepAliveSeconds)
    {
        var body = new MemoryStream();
        WriteUtf8String(body, "MQTT");
        body.WriteByte(0x04); // protocol level 4 = 3.1.1
        body.WriteByte(0x02); // clean session
        body.WriteByte((byte)(keepAliveSeconds >> 8));
        body.WriteByte((byte)(keepAliveSeconds & 0xFF));
        WriteUtf8String(body, clientId);
        return WrapPacket(0x10, body.ToArray());
    }

    private static void WriteUtf8String(MemoryStream ms, string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        ms.WriteByte((byte)(bytes.Length >> 8));
        ms.WriteByte((byte)(bytes.Length & 0xFF));
        ms.Write(bytes, 0, bytes.Length);
    }

    private static byte[] WrapPacket(byte fixedHeader, byte[] body)
    {
        var packet = new byte[5 + body.Length];
        var index = 0;
        packet[index++] = fixedHeader;
        var length = body.Length;
        do
        {
            var digit = (byte)(length % 128);
            length /= 128;
            if (length > 0)
                digit |= 0x80;
            packet[index++] = digit;
        } while (length > 0);

        Buffer.BlockCopy(body, 0, packet, index, body.Length);
        index += body.Length;
        return index == packet.Length ? packet : packet[..index];
    }

    private Task CloseTransportAsync()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _stream?.Write([0xE0, 0x00], 0, 2); } catch { /* ignore */ }
        try { _stream?.Dispose(); } catch { /* ignore */ }
        try { _tcp?.Dispose(); } catch { /* ignore */ }
        try { _cts?.Dispose(); } catch { /* ignore */ }
        _stream = null;
        _tcp = null;
        _cts = null;
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await CloseTransportAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }
}
