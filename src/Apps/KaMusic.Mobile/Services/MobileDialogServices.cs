using Avalonia.Controls;
using Avalonia.Controls.Templates;
using KuGou.Net.Abstractions.Models;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using KaMusic.Core.Library;
using KugouAvaloniaPlayer.ViewModels;

namespace KaMusic.Mobile.Services;

public sealed class MobileLoginDialogService(
    MobileNavigationService navigation, IKugouDialogManager dialogs, LoginViewModel login) : ILoginDialogService
{
    public void ShowLoginDialog(LoginViewModel loginViewModel)
    {
        if (navigation.CurrentPage is not MobilePage { Model: LoginViewModel })
            navigation.PushPage(new MobilePage("登录喵~", loginViewModel));
    }

    public void ShowSessionExpiredDialog() => dialogs.CreateDialog()
        .WithTitle("登录已过期喵~").WithContent("请重新登录以同步你的音乐。喵~")
        .WithActionButton("稍后喵~", _ => { }, true, "ghost")
        .WithActionButton("重新登录喵~", _ => ShowLoginDialog(login), true, "primary").TryShow();
}

internal static class MobilePrompt
{
    public static Task<T?> Show<T>(IKugouDialogManager dialogs, string title, Control body,
        Func<T?> read, string confirmText = "确定喵~") where T : class
    {
        var result = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dialogs.CreateDialog().WithTitle(title).WithContent(body)
            .WithActionButton("取消喵~", _ => { }, true, "ghost")
            .WithActionButton(confirmText, dialog =>
            {
                if (read() is not { } value)
                    return;
                result.TrySetResult(value);
                dialog.Dismiss();
            }, false, "primary")
            .OnDismissed(_ => result.TrySetResult(null)).TryShow())
            result.TrySetResult(null);
        return result.Task;
    }

    public static Task<T?> Choose<T>(IKugouDialogManager dialogs, string title, IReadOnlyList<T> items,
        Func<T, string> label) where T : class
    {
        if (items.Count == 0)
            return Task.FromResult<T?>(null);
        var list = new ListBox
        {
            MaxHeight = 340,
            ItemsSource = items,
            ItemTemplate = new FuncDataTemplate<T>((item, _) => new TextBlock { Text = label(item) })
        };
        return Show(dialogs, title, list, () => list.SelectedItem as T);
    }
}

public sealed class MobileCreatePlaylistDialogService(IKugouDialogManager dialogs) : ICreatePlaylistDialogService
{
    public Task<string?> PromptPlaylistNameAsync(string? defaultValue = null) =>
        PromptTextAsync("新建歌单喵~", "歌单名称喵~", defaultValue, "创建喵~");

    public Task<string?> PromptTextAsync(string title, string watermark, string? defaultValue = null,
        string confirmText = "确定喵~")
    {
        var input = new TextBox { PlaceholderText = watermark, Text = defaultValue };
        return MobilePrompt.Show(dialogs, title, input,
            () => string.IsNullOrWhiteSpace(input.Text) ? null : input.Text.Trim(), confirmText);
    }

    public async Task<LocalPlaylistEditResult?> PromptLocalPlaylistEditAsync(string currentName, string? currentCoverPath) =>
        await PromptTextAsync("编辑歌单喵~", "歌单名称喵~", currentName) is { } name
            ? new LocalPlaylistEditResult(name, currentCoverPath) : null;

    public Task<JellyfinConnectionOptions?> PromptJellyfinConnectionAsync(JellyfinServerSettings? currentSettings)
    {
        var server = new TextBox { PlaceholderText = "服务器地址喵~", Text = currentSettings?.ServerUrl };
        var user = new TextBox { PlaceholderText = "用户 ID喵~", Text = currentSettings?.UserId };
        var key = new TextBox { PlaceholderText = "API Key", Text = currentSettings?.ApiKey, PasswordChar = '●' };
        return MobilePrompt.Show(dialogs, "连接 Jellyfin喵~",
            new StackPanel { Spacing = 10, Children = { server, user, key } },
            () => Uri.TryCreate(server.Text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
                && !string.IsNullOrWhiteSpace(user.Text) && !string.IsNullOrWhiteSpace(key.Text)
                ? new JellyfinConnectionOptions(uri.AbsoluteUri, user.Text.Trim(), key.Text.Trim()) : null);
    }

    public Task<JellyfinLibrary?> PromptJellyfinLibraryAsync(IReadOnlyList<JellyfinLibrary> libraries) =>
        MobilePrompt.Choose(dialogs, "选择音乐库喵~", libraries, item => item.Name);
}

public sealed class MobileMatchService(IKugouDialogManager dialogs) : ILocalLyricMatchService, ILocalSingerMatchService
{
    public async Task<SingerLite?> MatchSingerAsync(SingerLite localSinger, List<SearchAuthorItem> candidates) =>
        await MobilePrompt.Choose(dialogs, "选择歌手喵~", candidates, item => item.Name) is { } artist
            ? new SingerLite { Id = artist.AuthorId, Name = artist.Name } : null;

    public async Task<LocalLyricMatchResult?> MatchLyricAsync(SongItem localSong, List<SongInfo> candidates) =>
        await MobilePrompt.Choose(dialogs, "选择临时歌词喵~", candidates, song => song.Name) is { } selected
            ? new LocalLyricMatchResult(selected, LocalLyricMatchAction.Temporary) : null;
}

public sealed class MobileLibrarySearchService(IKugouDialogManager dialogs, ILocalMusicLibraryService library)
    : ILocalMusicSearchDialogService, ITrackPlaylistSearchDialogService
{
    public void Show(Func<LocalTrackSearchResult, Task> openResultAction) =>
        ShowSearch("搜索本地音乐喵~", new LocalMusicSearchDialogViewModel(library, async result =>
        {
            dialogs.DismissDialog();
            await openResultAction(result);
        }, dialogs.DismissDialog));

    public void Show(SongItem song, Func<LocalTrackSearchResult, Task> openResultAction) =>
        ShowSearch("所在歌单喵~", new TrackPlaylistSearchDialogViewModel(library, song, openResultAction, dialogs.DismissDialog));

    private void ShowSearch(string title, IDisposable model)
    {
        if (!dialogs.CreateDialog().WithTitle(title).WithContent(model).OnDismissed(_ => model.Dispose()).TryShow())
            model.Dispose();
    }
}

public sealed class MobileAudioMatchDialogService(IKugouDialogManager dialogs) : IAudioMatchDialogService
{
    public void ShowAudioMatchDialog() => dialogs.CreateDialog()
        .WithTitle("听歌识曲喵~").WithContent("当前平台暂不支持录音识曲。喵~")
        .WithActionButton("知道了喵~", _ => { }).TryShow();
}
