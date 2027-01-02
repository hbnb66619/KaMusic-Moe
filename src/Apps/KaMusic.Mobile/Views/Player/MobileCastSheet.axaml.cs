using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services.Casting;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileCastSheet : UserControl
{
    private MobileTvCastService? _service;
    private CancellationTokenSource? _scanCts;
    private bool _scanning;
    private bool _connecting;
    private bool _attached;

    public MobileCastSheet()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => Attach();
        DetachedFromVisualTree += (_, _) => Detach();
    }

    public MobileTvCastService? Service
    {
        get => _service;
        set
        {
            if (ReferenceEquals(_service, value))
                return;
            var wasAttached = this.IsAttachedToVisualTree();
            if (wasAttached)
                Detach();
            _service = value;
            if (wasAttached)
                Attach();
        }
    }

    private void Attach()
    {
        if (_service is null || _attached)
            return;
        _attached = true;
        _service.StateChanged += OnServiceStateChanged;
        Refresh();
        if (!_service.IsCasting)
            _ = ScanAsync();
        else
            ScanStatusText.Text = "已连接电视，可以点「重新扫描喵~」换一台喵~";
    }

    private void Detach()
    {
        _attached = false;
        if (_service is not null)
            _service.StateChanged -= OnServiceStateChanged;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
    }

    private void OnServiceStateChanged() => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        var service = _service;
        if (service is null)
            return;
        var connected = service.IsCasting;
        ConnectedPanel.IsVisible = connected;
        if (connected)
        {
            ConnectedTitleText.Text = $"已投屏到 {service.DeviceName}喵~";
            ConnectedIpText.Text = $"电视 IP：{service.DeviceIp}";
            ConnectedSongText.Text = string.IsNullOrWhiteSpace(service.NowPlayingText)
                ? "正在播放：还没有播放歌曲喵~"
                : $"正在播放：{service.NowPlayingText}";
        }
        DisconnectButton.IsEnabled = connected && !_connecting;
        UpdateDeviceButtons();
    }

    private void UpdateDeviceButtons()
    {
        var enabled = !_scanning && !_connecting;
        foreach (var child in DeviceListPanel.Children)
        {
            if (child is Button button)
                button.IsEnabled = enabled;
        }
    }

    private async Task ScanAsync()
    {
        var service = _service;
        if (service is null || _scanning || _connecting)
            return;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;
        _scanning = true;
        DeviceListPanel.Children.Clear();
        EmptyText.IsVisible = false;
        RescanButton.IsEnabled = false;
        ScanStatusText.Text = "正在扫描同一个 Wi-Fi 下的电视喵~…";
        UpdateDeviceButtons();
        try
        {
            var devices = await service.ScanAsync(TimeSpan.FromSeconds(4.5), token);
            if (token.IsCancellationRequested)
                return;
            DeviceListPanel.Children.Clear();
            foreach (var device in devices)
                DeviceListPanel.Children.Add(BuildDeviceRow(device));
            ScanStatusText.Text = devices.Count > 0
                ? $"扫到 {devices.Count} 台设备喵~，点一下就能投屏："
                : "扫描完成喵~";
            EmptyText.IsVisible = devices.Count == 0;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            ScanStatusText.Text = "扫描失败喵~ 请确认手机已连接 Wi-Fi 后重试。";
            EmptyText.IsVisible = false;
        }
        finally
        {
            _scanning = false;
            RescanButton.IsEnabled = true;
            UpdateDeviceButtons();
        }
    }

    private Button BuildDeviceRow(TvCastDevice device)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var textPanel = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textPanel.Children.Add(new TextBlock
        {
            Text = device.Name,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textPanel.Children.Add(new TextBlock
        {
            Text = device.Subtitle,
            FontSize = 12,
            Opacity = 0.72
        });
        grid.Children.Add(textPanel);
        var actionText = new TextBlock
        {
            Text = _service?.IsCasting == true && _service.DeviceIp == device.IpAddress ? "已连接喵~" : "投屏喵~",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.85
        };
        Grid.SetColumn(actionText, 1);
        grid.Children.Add(actionText);
        var button = new Button
        {
            Classes = { "device" },
            Content = grid,
            Tag = device
        };
        button.Click += OnDeviceClick;
        return button;
    }

    private async void OnDeviceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TvCastDevice device } || _service is null || _connecting)
            return;
        _connecting = true;
        UpdateDeviceButtons();
        RescanButton.IsEnabled = false;
        ScanStatusText.Text = $"正在连接 {device.Name}（{device.IpAddress}）喵~…";
        try
        {
            await _service.CastToAsync(device);
            ScanStatusText.Text = $"已连接 {device.Name}（{device.IpAddress}）喵~";
            EmptyText.IsVisible = false;
        }
        catch (Exception ex)
        {
            ScanStatusText.Text = $"投屏到 {device.Name} 失败喵~：{ex.Message}";
        }
        finally
        {
            _connecting = false;
            RescanButton.IsEnabled = true;
            Refresh();
            UpdateDeviceButtons();
        }
    }

    private async void OnRescanClick(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _scanning || _connecting)
            return;
        await ScanAsync();
    }

    private async void OnDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (_service is null)
            return;
        DisconnectButton.IsEnabled = false;
        try
        {
            await _service.DisconnectAsync();
        }
        finally
        {
            Refresh();
        }
    }
}
