using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KugouAvaloniaPlayer.Services.ListenTogether;

namespace KaMusic.Mobile.Views.Player;

public partial class MobileListenTogetherSheet : UserControl
{
    private ListenTogetherService? _service;
    private bool _busy;
    private bool _updatingCode;
    private DispatcherTimer? _copyResetTimer;
    private string? _pendingKickId;
    private string? _pendingKickName;

    public MobileListenTogetherSheet()
    {
        InitializeComponent();
        RoomCodeBox.TextChanged += OnRoomCodeTextChanged;
        AttachedToVisualTree += (_, _) => Attach();
        DetachedFromVisualTree += (_, _) => Detach();
    }

    public ListenTogetherService? Service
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

    public string? DefaultNickname { get; set; }

    private void Attach()
    {
        if (_service is null)
            return;
        _service.Changed -= Refresh;
        _service.Changed += Refresh;
        if (string.IsNullOrWhiteSpace(NicknameBox.Text))
            NicknameBox.Text = ResolveDefaultNickname();
        Refresh();
    }

    private void Detach()
    {
        if (_service is not null)
            _service.Changed -= Refresh;
        _copyResetTimer?.Stop();
    }

    private static string SuggestNickname()
    {
        var random = Random.Shared.Next(10, 100);
        return $"猫友{random}";
    }

    private string ResolveDefaultNickname()
    {
        var value = (DefaultNickname ?? "").Replace("喵~", "").Trim();
        if (value.Length == 0 || value.Contains("未登录") || value == "我的")
            value = SuggestNickname();
        return value.Length > 12 ? value[..12] : value;
    }

    private void OnRoomCodeTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updatingCode)
            return;
        var current = RoomCodeBox.Text ?? "";
        var filtered = ListenTogetherService.FilterRoomCodeInput(current);
        if (filtered == current)
            return;
        _updatingCode = true;
        try
        {
            RoomCodeBox.Text = filtered;
            RoomCodeBox.CaretIndex = filtered.Length;
        }
        finally
        {
            _updatingCode = false;
        }
    }

    private void Refresh()
    {
        var service = _service;
        if (service is null)
            return;
        var inRoom = service.IsInRoom;
        LobbyPanel.IsVisible = !inRoom;
        RoomPanel.IsVisible = inRoom;

        if (!inRoom)
        {
            HideKickConfirm();
            var status = service.StatusText;
            var show = !string.IsNullOrWhiteSpace(status) && status != "还没加入房间喵~";
            LobbyStatusText.IsVisible = show;
            LobbyStatusText.Text = status;
            return;
        }

        RoomCodeText.Text = service.RoomCode;
        RoomStatusText.Text = service.StatusText;
        RoomSongText.Text = service.RoomSongText ?? "还没有歌曲喵~，随便放一首吧";

        var members = service.GetMembers();
        UpdateRoomSettings(service, members);

        MembersTitle.Text = $"房间成员（{members.Count} 人）喵~";
        MemberListPanel.Children.Clear();
        foreach (var member in members)
            MemberListPanel.Children.Add(BuildMemberRow(service, member));

        if (_pendingKickId is not null && !members.Any(member => member.ClientId == _pendingKickId))
            HideKickConfirm();
    }

    private void UpdateRoomSettings(ListenTogetherService service, IReadOnlyList<ListenTogetherMember> members)
    {
        var isHost = service.IsHost;
        var onlyHost = service.HostOnlyControl;

        OnlyHostControlButton.IsEnabled = isHost;
        AllControlButton.IsEnabled = isHost;
        OnlyHostControlButton.Classes.Set("primary", onlyHost);
        OnlyHostControlButton.Classes.Set("secondary", !onlyHost);
        AllControlButton.Classes.Set("primary", !onlyHost);
        AllControlButton.Classes.Set("secondary", onlyHost);
        OnlyHostControlButton.Content = onlyHost ? "✓ 仅房主能切歌喵~" : "仅房主能切歌喵~";
        AllControlButton.Content = !onlyHost ? "✓ 都能切歌喵~" : "都能切歌喵~";
        ControlModeHint.Text = isHost
            ? $"当前有 {members.Count} 人在房间里，点下面选项立刻生效喵~"
            : $"只有房主能修改喵~。当前：{(onlyHost ? "仅房主能切歌" : "都能切歌")}";
    }

    private Control BuildMemberRow(ListenTogetherService service, ListenTogetherMember member)
    {
        var name = member.IsSelf ? $"{member.Name}（本猫）" : member.Name;
        var roleBrush = this.TryFindResource(
            member.IsHost ? "VelaAccentStrongBrush" : "VelaTextSecondaryBrush", out var found)
            ? found as IBrush
            : Brushes.Gray;

        var nameBlock = new TextBlock
        {
            Text = name,
            FontSize = 14,
            FontWeight = FontWeight.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var roleBadge = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Background = this.TryFindResource(
                member.IsHost ? "VelaAccentSubtleBrush" : "VelaSurfaceBrush", out var badgeBrush)
                ? badgeBrush as IBrush
                : null,
            Child = new TextBlock
            {
                Text = member.IsHost ? "房主" : "成员",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = roleBrush
            }
        };

        var namePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { nameBlock, roleBadge }
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8
        };
        grid.Children.Add(namePanel);

        if (service.IsHost && !member.IsSelf)
        {
            var kickButton = new Button
            {
                Content = "踢出喵~",
                FontSize = 12,
                Padding = new Thickness(10, 4),
                MinHeight = 32,
                CornerRadius = new CornerRadius(16),
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(kickButton, $"踢出{member.Name}");
            Grid.SetColumn(kickButton, 2);
            var target = member;
            kickButton.Click += (_, _) => ShowKickConfirm(target);
            grid.Children.Add(kickButton);
        }

        return new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 9),
            Background = this.TryFindResource("VelaSurfaceMutedBrush", out var brush) ? brush as IBrush : null,
            Child = grid
        };
    }

    private void ShowKickConfirm(ListenTogetherMember member)
    {
        _pendingKickId = member.ClientId;
        _pendingKickName = member.Name;
        KickConfirmText.Text = $"确定把「{member.Name}」踢出房间吗喵~？";
        KickConfirmOverlay.IsVisible = true;
    }

    private void HideKickConfirm()
    {
        _pendingKickId = null;
        _pendingKickName = null;
        KickConfirmOverlay.IsVisible = false;
    }

    private void OnKickCancelClick(object? sender, RoutedEventArgs e) => HideKickConfirm();

    private void OnKickConfirmClick(object? sender, RoutedEventArgs e)
    {
        var targetId = _pendingKickId;
        var targetName = _pendingKickName;
        HideKickConfirm();
        if (_service is null || string.IsNullOrEmpty(targetId))
            return;
        var kicked = _service.KickMember(targetId);
        if (!kicked && targetName is not null)
            RoomStatusText.Text = "只有房主才能踢人喵~";
        Refresh();
    }

    private void OnOnlyHostControlClick(object? sender, RoutedEventArgs e)
    {
        if (_service is null)
            return;
        if (!_service.SetHostOnlyControl(true))
            ControlModeHint.Text = "只有房主可以修改切歌权限喵~";
        Refresh();
    }

    private void OnAllControlClick(object? sender, RoutedEventArgs e)
    {
        if (_service is null)
            return;
        if (!_service.SetHostOnlyControl(false))
            ControlModeHint.Text = "只有房主可以修改切歌权限喵~";
        Refresh();
    }

    private void UpdateBusy()
    {
        CreateRoomButton.IsEnabled = !_busy;
        JoinRoomButton.IsEnabled = !_busy;
        LeaveButton.IsEnabled = !_busy;
        CreateRoomButton.Content = _busy && _service?.IsInRoom != true ? "正在连接喵~…" : "创建房间喵~";
    }

    private async void OnCreateRoomClick(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _busy)
            return;
        _busy = true;
        UpdateBusy();
        try
        {
            await _service.CreateRoomAsync(NicknameBox.Text ?? "");
        }
        finally
        {
            _busy = false;
            UpdateBusy();
            Refresh();
        }
    }

    private async void OnJoinRoomClick(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _busy)
            return;
        var code = ListenTogetherService.FilterRoomCodeInput(RoomCodeBox.Text);
        if (code.Length != 6)
        {
            LobbyStatusText.IsVisible = true;
            LobbyStatusText.Text = "房间码不对喵~，应该是 6 位字母或数字";
            return;
        }

        _busy = true;
        UpdateBusy();
        try
        {
            await _service.JoinRoomAsync(code, NicknameBox.Text ?? "");
        }
        finally
        {
            _busy = false;
            UpdateBusy();
            Refresh();
        }
    }

    private async void OnCopyCodeClick(object? sender, RoutedEventArgs e)
    {
        var code = _service?.RoomCode;
        if (string.IsNullOrEmpty(code))
            return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
                await clipboard.SetTextAsync(code);
        }
        catch
        {
            // 复制失败时仍然提示房间码，用户可手抄
        }

        CopyCodeButton.Content = "已复制喵~";
        _copyResetTimer?.Stop();
        _copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        _copyResetTimer.Tick += (_, _) =>
        {
            _copyResetTimer?.Stop();
            CopyCodeButton.Content = "复制喵~";
        };
        _copyResetTimer.Start();
    }

    private async void OnLeaveClick(object? sender, RoutedEventArgs e)
    {
        if (_service is null || _busy)
            return;
        _busy = true;
        UpdateBusy();
        try
        {
            await _service.LeaveAsync();
        }
        finally
        {
            _busy = false;
            UpdateBusy();
            Refresh();
        }
    }
}
