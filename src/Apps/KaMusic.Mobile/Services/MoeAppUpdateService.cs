using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Services;
using Serilog;

namespace KaMusic.Mobile.Services;

/// <summary>
/// 猫娘音乐更新服务：只读取 hbnb66619/KaMusic-Moe 的 Release，并使用多线程分段下载安装包。
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "Only owns an in-memory SemaphoreSlim without AvailableWaitHandle; intentionally not disposed to avoid ObjectDisposedException on in-flight async operations.")]
public sealed partial class MoeAppUpdateService(
    IHttpClientFactory clients, IMobilePlatformServices platform, IKugouDialogManager dialogs, IKugouToastManager toasts)
    : ObservableObject, IAppUpdateService, IMobileAppUpdateService
{
    internal const string ReleasesUrl = "https://github.com/hbnb66619/KaMusic-Moe/releases";
    internal const string ReleasesApi = "https://api.github.com/repos/hbnb66619/KaMusic-Moe/releases";
    internal const string ReleasesAtomUrl = "https://github.com/hbnb66619/KaMusic-Moe/releases.atom";
    internal const string ExpandedAssetsUrlFormat = "https://github.com/hbnb66619/KaMusic-Moe/releases/expanded_assets/{0}";
    internal const int MinThreads = 1;
    internal const int MaxThreads = 16;
    internal const int DefaultThreads = 8;

    private readonly SemaphoreSlim _operation = new(1, 1);
    private string _releaseUrl = ReleasesUrl;

    [ObservableProperty] public partial bool IsCheckingUpdate { get; private set; }
    [ObservableProperty] public partial bool IsDownloadingUpdate { get; private set; }
    [ObservableProperty] public partial int DownloadProgress { get; private set; }
    [ObservableProperty] public partial string? UpdateMessage { get; private set; }
    [ObservableProperty] public partial bool CanOpenRelease { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingInstallApk))]
    public partial string? PendingInstallApkPath { get; private set; }
    public bool HasPendingInstallApk => PendingInstallApkPath is not null;

    public Task<UpdateCheckResult> CheckForUpdatesAsync(bool showNoUpdateToast = false) =>
        CheckForUpdatesCoreAsync(showNoUpdateToast, silent: false);

    public Task<UpdateCheckResult> CheckForUpdatesSilentlyAsync() =>
        CheckForUpdatesCoreAsync(showNoUpdateToast: false, silent: true);

    public async Task ShowCurrentVersionAnnouncementAsync()
    {
        if (platform.IsHeadlessTest)
            return;
        var versionText = platform.AppVersion;
        if (!MoeVersion.TryParseAppVersion(versionText, out var currentVersion))
            return;
        var displayVersion = $"v{versionText}";
        if (string.Equals(SettingsManager.Settings.LastAnnouncedVersion, displayVersion, StringComparison.OrdinalIgnoreCase))
            return;

        string summary;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var client = clients.CreateClient(nameof(MoeAppUpdateService));
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"KA-Music/{versionText}");
            using var response = await client.GetAsync($"{ReleasesApi}?per_page=20", timeout.Token);
            if (!response.IsSuccessStatusCode)
                return;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var feed = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            if (!MoeRelease.TryGetSummaryForVersion(feed.RootElement, currentVersion, out summary) ||
                string.IsNullOrWhiteSpace(summary))
                return;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "获取当前版本更新公告失败");
            return;
        }

        var content = new ScrollViewer
        {
            MaxHeight = 300,
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = summary
            }
        };
        var shown = dialogs.CreateDialog()
            .WithTitle($"新版本公告 · {displayVersion}喵~")
            .WithContent(content)
            .WithActionButton("知道啦喵~", _ => { }, true, "primary")
            .TryShow();
        if (!shown)
            return;
        SettingsManager.Settings.LastAnnouncedVersion = displayVersion;
        SettingsManager.Save();
    }

    private async Task<UpdateCheckResult> CheckForUpdatesCoreAsync(bool showNoUpdateToast, bool silent)
    {
        if (!_operation.Wait(0))
            return new(UpdateCheckState.Failed, "更新正在进行中。喵~");

        try
        {
            if (platform.SupportedAbis.Count == 0)
                return silent
                    ? new(UpdateCheckState.Unsupported, "当前平台不支持 Android 更新。喵~")
                    : Report(UpdateCheckState.Unsupported, "当前平台不支持 Android 更新。喵~", showNoUpdateToast);
            if (!MoeVersion.TryParseAppVersion(platform.AppVersion, out var current))
                return silent
                    ? new(UpdateCheckState.Failed, "无法识别当前版本，请前往发布页查看。喵~")
                    : Report(UpdateCheckState.Failed, "无法识别当前版本，请前往发布页查看。喵~", showNoUpdateToast);

            if (!silent)
            {
                CanOpenRelease = false;
                IsCheckingUpdate = true;
                UpdateMessage = "正在检查更新…喵~";
            }

            MoeRelease? release;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var client = clients.CreateClient(nameof(MoeAppUpdateService));
                release = await FetchLatestReleaseAsync(client, current, timeout.Token);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "检查猫娘音乐更新源失败");
                return silent
                    ? new(UpdateCheckState.Failed, "检查更新失败，请稍后重试或在浏览器中查看。喵~")
                    : Report(UpdateCheckState.Failed, "检查更新失败，请稍后重试或在浏览器中查看。喵~", showNoUpdateToast);
            }
            finally
            {
                if (!silent)
                    IsCheckingUpdate = false;
            }

            if (release is null)
                return silent
                    ? new(UpdateCheckState.Current, "当前已是最新版本喵~")
                    : Report(UpdateCheckState.Current, "当前已是最新版本喵~", showNoUpdateToast);

            CanOpenRelease = false;
            _releaseUrl = release.HtmlUrl;
            UpdateMessage = $"发现新版本 {release.TagName}喵~";
            var choice = await PromptAsync(current, release);
            if (choice == UpdateAction.Browser)
                await OpenReleaseAsync();
            else if (choice == UpdateAction.Install)
                return await DownloadAndInstallAsync(release);
            return new(UpdateCheckState.Available, UpdateMessage ?? $"发现新版本 {release.TagName}喵~");
        }
        finally
        {
            _operation.Release();
        }
    }

    private async Task<MoeRelease?> FetchLatestReleaseAsync(HttpClient client, MoeVersion current, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ReleasesApi}?per_page=15");
        request.Headers.UserAgent.ParseAdd($"KA-Music/{platform.AppVersion}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            Log.Warning("GitHub API 触发限流，改用发布页数据检查更新");
            return await MoeRelease.FetchFromWebAsync(client, current, platform.SupportedAbis, cancellationToken)
                .ConfigureAwait(false);
        }
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var feed = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        return MoeRelease.FindBest(feed.RootElement, current, platform.SupportedAbis);
    }

    private enum UpdateAction { Later, Browser, Install }

    private Task<UpdateAction> PromptAsync(MoeVersion current, MoeRelease release)
    {
        var asset = release.Asset;
        var size = asset.Size > 0 ? $" · {Megabytes(asset.Size)} MB" : "";
        var content = new ScrollViewer
        {
            MaxHeight = 250,
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = $"v{current} → {release.TagName} · {release.PublishedAt}\n{asset.Name}{size}\n\n{release.Summary}"
            }
        };
        var choice = new TaskCompletionSource<UpdateAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dialogs.CreateDialog().WithTitle($"发现新版本 {release.TagName}喵~").WithContent(content)
                .WithActionButton("稍后喵~", _ => choice.TrySetResult(UpdateAction.Later), true, "ghost")
                .WithActionButton("浏览器打开喵~", _ => choice.TrySetResult(UpdateAction.Browser), true, "secondary")
                .WithActionButton(platform.CanInstallUpdates ? "立即下载并安装喵~" : "前往下载喵~",
                    _ => choice.TrySetResult(platform.CanInstallUpdates ? UpdateAction.Install : UpdateAction.Browser), true, "primary")
                .OnDismissed(_ => choice.TrySetResult(UpdateAction.Later)).TryShow())
        {
            CanOpenRelease = true;
            choice.TrySetResult(UpdateAction.Later);
        }
        return choice.Task;
    }

    private async Task<UpdateCheckResult> DownloadAndInstallAsync(MoeRelease release)
    {
        PendingInstallApkPath = null;
        DownloadProgress = 0;
        IsDownloadingUpdate = true;
        var threads = ResolveThreads();
        UpdateMessage = $"正在下载 {release.Asset.Name}（{threads} 线程）…喵~";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            using var client = clients.CreateClient(nameof(MoeAppUpdateService));
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"KA-Music/{platform.AppVersion}");
            var directory = Path.Combine(platform.CacheDirectory, "updates");
            var asset = release.Asset;
            long received = 0;
            var progress = new Progress<long>(delta =>
            {
                var now = Interlocked.Add(ref received, delta);
                var total = asset.Size;
                var percent = total > 0 ? (int)Math.Min(100, now * 100 / total) : 0;
                DownloadProgress = percent;
                UpdateMessage = total > 0
                    ? $"正在下载 {asset.Name} · {percent}%（{Megabytes(now)} / {Megabytes(total)} MB，{threads} 线程）喵~"
                    : $"正在下载 {asset.Name} · {Megabytes(now)} MB（{threads} 线程）喵~";
            });
            PendingInstallApkPath = await DownloadAsync(client, asset, directory, threads, progress, timeout.Token);
            DownloadProgress = 100;
        }
        catch (OperationCanceledException)
        {
            return Report(UpdateCheckState.Failed, "下载超时，请重试或在浏览器中下载。喵~", true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "下载 Android 安装包失败");
            return Report(UpdateCheckState.Failed, "下载失败，请重试或在浏览器中下载。喵~", true);
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
        return await InstallPendingAsync();
    }

    internal static int ResolveThreads()
    {
        var configured = SettingsManager.Settings.UpdateDownloadThreads;
        return configured <= 0 ? DefaultThreads : Math.Clamp(configured, MinThreads, MaxThreads);
    }

    internal static async Task<string> DownloadAsync(
        HttpClient client, MoeApkAsset asset, string directory, int threads,
        IProgress<long> progress, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        foreach (var file in Directory.EnumerateFiles(directory))
            if (Path.GetExtension(file) is ".apk" or ".part")
                File.Delete(file);

        var path = Path.Combine(directory, asset.Name);
        var part = path + ".part";

        var (supportsRanges, probedTotal) = await ProbeAsync(client, asset.Url, token).ConfigureAwait(false);
        var total = asset.Size > 0 ? asset.Size : probedTotal;
        if (asset.Size > 0 && probedTotal > 0 && asset.Size != probedTotal)
            throw new InvalidDataException("安装包大小与发布信息不一致。喵~");

        if (threads > 1 && supportsRanges && total > 0)
            await DownloadParallelAsync(client, asset.Url, part, total, threads, progress, token).ConfigureAwait(false);
        else
            await DownloadSingleAsync(client, asset.Url, part, total, progress, token).ConfigureAwait(false);

        var actual = new FileInfo(part).Length;
        if (total > 0 && actual != total)
            throw new InvalidDataException("安装包下载不完整。喵~");
        if (!string.IsNullOrEmpty(asset.Sha256))
        {
            await using var verify = File.OpenRead(part);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(verify, token).ConfigureAwait(false));
            if (!string.Equals(hash, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包校验和 (SHA256) 不匹配。喵~");
        }

        File.Move(part, path);
        return path;
    }

    internal static async Task<(bool SupportsRanges, long Total)> ProbeAsync(
        HttpClient client, string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PartialContent)
            return (true, response.Content.Headers.ContentRange?.Length ?? 0);
        if (response.IsSuccessStatusCode)
            return (false, response.Content.Headers.ContentLength ?? 0);
        response.EnsureSuccessStatusCode();
        return (false, 0);
    }

    internal static async Task DownloadSingleAsync(
        HttpClient client, string url, string part, long total, IProgress<long> progress, CancellationToken token)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var expected = total > 0 ? total : response.Content.Headers.ContentLength.GetValueOrDefault();
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = new byte[65536];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            received += read;
            progress.Report(read);
            if (expected > 0 && received > expected)
                throw new InvalidDataException("安装包超过预期大小。喵~");
        }
        if (received == 0 || (expected > 0 && received != expected))
            throw new InvalidDataException("安装包下载不完整。喵~");
    }

    internal static async Task DownloadParallelAsync(
        HttpClient client, string url, string part, long total, int threads,
        IProgress<long> progress, CancellationToken token)
    {
        await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            file.SetLength(total);

        var segmentSize = total / threads;
        if (segmentSize <= 0)
        {
            await DownloadSingleAsync(client, url, part, total, progress, token).ConfigureAwait(false);
            return;
        }

        var tasks = new List<Task>(threads);
        for (var i = 0; i < threads; i++)
        {
            var start = i * segmentSize;
            var end = i == threads - 1 ? total - 1 : start + segmentSize - 1;
            tasks.Add(DownloadSegmentAsync(client, url, part, start, end, progress, token));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task DownloadSegmentAsync(
        HttpClient client, string url, string part, long start, long end,
        IProgress<long> progress, CancellationToken token)
    {
        var position = start;
        var attempt = 0;
        while (position <= end)
        {
            if (attempt++ >= 3)
                throw new InvalidDataException("分段下载失败。喵~");
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(position, end);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw new InvalidDataException("服务器未按分段返回安装包。喵~");

                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var output = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 65536, true);
                output.Seek(position, SeekOrigin.Begin);
                var buffer = new byte[65536];
                int read;
                while (position <= end && (read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    var allowed = (int)Math.Min(read, end - position + 1);
                    await output.WriteAsync(buffer.AsMemory(0, allowed), token).ConfigureAwait(false);
                    position += allowed;
                    progress.Report(allowed);
                }
                if (position <= end)
                    throw new InvalidDataException("分段下载不完整。喵~");
            }
            catch (Exception ex) when (attempt < 3 && !token.IsCancellationRequested)
            {
                Log.Warning(ex, "分段下载失败，正在重试第 {Attempt} 次", attempt);
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
    }

    public async Task ContinueInstallAsync()
    {
        if (!_operation.Wait(0))
            return;
        try
        {
            await InstallPendingAsync();
        }
        finally
        {
            _operation.Release();
        }
    }

    private async Task<UpdateCheckResult> InstallPendingAsync()
    {
        if (PendingInstallApkPath is not { } path || !File.Exists(path))
        {
            PendingInstallApkPath = null;
            return Report(UpdateCheckState.Failed, "安装包已被清理，请重新下载。喵~", true);
        }

        try
        {
            switch (await platform.InstallApkAsync(path))
            {
                case ApkInstallResult.Launched:
                    PendingInstallApkPath = null;
                    return Report(UpdateCheckState.Available, "已打开系统安装程序。喵~", false);
                case ApkInstallResult.PermissionRequired:
                    return Report(UpdateCheckState.Available, "请允许安装未知应用，返回后点击“继续安装”。喵~", false);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "启动系统安装程序失败");
        }
        return Report(UpdateCheckState.Failed, "无法启动安装程序，请重试或在浏览器中下载。喵~", true);
    }

    public async Task OpenReleaseAsync()
    {
        if (!await platform.OpenUrlAsync(_releaseUrl))
            Report(UpdateCheckState.Failed, $"无法打开浏览器，请访问 {_releaseUrl}喵~", true);
    }

    private UpdateCheckResult Report(UpdateCheckState state, string message, bool notify)
    {
        UpdateMessage = message;
        CanOpenRelease = state == UpdateCheckState.Failed;
        if (notify)
            toasts.CreateToast().WithTitle(message)
                .OfType(CanOpenRelease ? NotificationType.Warning : NotificationType.Information)
                .Dismiss().After(TimeSpan.FromSeconds(3)).Queue();
        return new(state, message);
    }

    private static string Megabytes(long bytes) => (bytes / 1048576d).ToString("0.0");
}

/// <summary>
/// 猫娘音乐版本号：基础版本 + moe 修订号，标签形如 v5.2.11-moe.2。
/// </summary>
internal readonly record struct MoeVersion(int Major, int Minor, int Patch, int Moe) : IComparable<MoeVersion>
{
    private static readonly Regex TagRegex = new(
        @"^v(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)-moe\.(?<moe>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AppVersionRegex = new(
        @"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?:-moe\.(?<moe>\d+))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public int CompareTo(MoeVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result != 0)
            return result;
        result = Minor.CompareTo(other.Minor);
        if (result != 0)
            return result;
        result = Patch.CompareTo(other.Patch);
        return result != 0 ? result : Moe.CompareTo(other.Moe);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}-moe.{Moe}";

    internal static bool TryParseTag(string? tag, out MoeVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        var match = TagRegex.Match(tag.Trim());
        return TryBuild(match, out version);
    }

    internal static bool TryParseAppVersion(string? value, out MoeVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var raw = value.Trim();
        if (raw.StartsWith('v') || raw.StartsWith('V'))
            raw = raw[1..];
        return TryBuild(AppVersionRegex.Match(raw), out version);
    }

    private static bool TryBuild(Match match, out MoeVersion version)
    {
        version = default;
        if (!match.Success)
            return false;
        if (!int.TryParse(match.Groups["major"].Value, out var major) ||
            !int.TryParse(match.Groups["minor"].Value, out var minor) ||
            !int.TryParse(match.Groups["patch"].Value, out var patch))
            return false;
        var moe = 0;
        if (match.Groups["moe"].Success && !int.TryParse(match.Groups["moe"].Value, out moe))
            return false;
        version = new MoeVersion(major, minor, patch, moe);
        return true;
    }
}

internal sealed record MoeApkAsset(string Name, string Url, long Size, string? Sha256);

internal sealed record MoeRelease(
    string TagName,
    MoeVersion Version,
    string HtmlUrl,
    string PublishedAt,
    string Summary,
    MoeApkAsset Asset)
{
    internal static bool TryGetSummaryForVersion(JsonElement feed, MoeVersion target, out string summary)
    {
        summary = string.Empty;
        if (feed.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in feed.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || IsTrue(item, "draft"))
                continue;
            if (!MoeVersion.TryParseTag(Text(item, "tag_name"), out var version) ||
                version.CompareTo(target) != 0)
                continue;
            summary = GitHubReleaseService.FormatReleaseSummary(Text(item, "body"));
            return true;
        }
        return false;
    }

    internal static MoeRelease? FindBest(JsonElement feed, MoeVersion current, IReadOnlyList<string> abis)
    {
        if (feed.ValueKind != JsonValueKind.Array)
            return null;

        MoeRelease? best = null;
        foreach (var item in feed.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || IsTrue(item, "draft"))
                continue;
            if (IsTrue(item, "prerelease"))
                continue;

            var tag = Text(item, "tag_name");
            if (!MoeVersion.TryParseTag(tag, out var version) || version.CompareTo(current) <= 0)
                continue;
            if (best is not null && version.CompareTo(best.Version) <= 0)
                continue;
            if (!item.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;
            if (MatchAsset(assets, abis) is not { } asset)
                continue;

            var url = Text(item, "html_url");
            best = new MoeRelease(
                tag,
                version,
                url.StartsWith(MoeAppUpdateService.ReleasesUrl + "/", StringComparison.OrdinalIgnoreCase)
                    ? url
                    : $"{MoeAppUpdateService.ReleasesUrl}/tag/{tag}",
                GitHubReleaseService.FormatPublishedAt(Text(item, "published_at")),
                GitHubReleaseService.FormatReleaseSummary(Text(item, "body")),
                asset);
        }
        return best;
    }

    private static MoeApkAsset? MatchAsset(JsonElement assets, IReadOnlyList<string> abis)
    {
        foreach (var abi in abis)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                    continue;
                var name = Text(asset, "name");
                var url = Text(asset, "browser_download_url");
                if (!name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOfAny(['/', '\\']) >= 0 ||
                    !IsTrustedDownloadUrl(url))
                    continue;

                var file = name.ToLowerInvariant();
                if (!MatchesAbi(file, abi))
                    continue;

                var size = asset.TryGetProperty("size", out var sizeProp) &&
                           sizeProp.ValueKind == JsonValueKind.Number && sizeProp.TryGetInt64(out var bytes)
                    ? bytes
                    : 0;
                return new MoeApkAsset(name, url, size, ParseOptionalSha256(asset));
            }
        }
        return null;
    }

    internal static bool MatchesAbi(string lowerFileName, string abi) => abi switch
    {
        "arm64-v8a" => lowerFileName.Contains("arm64"),
        "armeabi-v7a" => !lowerFileName.Contains("arm64") &&
            (lowerFileName.Contains("armeabi-v7a") || lowerFileName.Contains("arm32") ||
             lowerFileName.EndsWith("-arm.apk", StringComparison.Ordinal)),
        _ => false
    };

    internal static MoeApkAsset? MatchAssetFromNames(
        IReadOnlyList<(string Name, string Url)> assets, IReadOnlyList<string> abis)
    {
        foreach (var abi in abis)
        {
            foreach (var (name, url) in assets)
            {
                if (!name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOfAny(['/', '\\']) >= 0 ||
                    !IsTrustedDownloadUrl(url) ||
                    !MatchesAbi(name.ToLowerInvariant(), abi))
                    continue;
                return new MoeApkAsset(name, url, 0, null);
            }
        }
        return null;
    }

    private static readonly Regex AtomEntryRegex = new(
        @"<entry>(?<body>.*?)</entry>", RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AtomTagLinkRegex = new(
        $"href=\"(?<url>{Regex.Escape(MoeAppUpdateService.ReleasesUrl)}/tag/(?<tag>[^\"]+))\"",
        RegexOptions.Compiled);

    private static readonly Regex AtomTitleRegex = new(
        @"<title>(?<title>.*?)</title>", RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex AtomUpdatedRegex = new(
        @"<updated>(?<value>.*?)</updated>", RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex ExpandedAssetRegex = new(
        $"href=\"(?<path>{Regex.Escape(new Uri(MoeAppUpdateService.ReleasesUrl).AbsolutePath)}/download/[^\"]+)\"",
        RegexOptions.Compiled);

    internal static IReadOnlyList<(string Tag, string Title, string Updated)> ParseAtomEntries(string atom)
    {
        var results = new List<(string, string, string)>();
        foreach (Match entry in AtomEntryRegex.Matches(atom))
        {
            var body = entry.Groups["body"].Value;
            var link = AtomTagLinkRegex.Match(body);
            if (!link.Success)
                continue;
            var tag = WebUtility.HtmlDecode(link.Groups["tag"].Value).Trim();
            var title = AtomTitleRegex.Match(body);
            var updated = AtomUpdatedRegex.Match(body);
            results.Add((
                tag,
                title.Success ? WebUtility.HtmlDecode(title.Groups["title"].Value).Trim() : tag,
                updated.Success ? updated.Groups["value"].Value.Trim() : string.Empty));
        }
        return results;
    }

    internal static IReadOnlyList<(string Name, string Url)> ParseExpandedAssets(string html)
    {
        var results = new List<(string, string)>();
        foreach (Match match in ExpandedAssetRegex.Matches(html))
        {
            var path = WebUtility.HtmlDecode(match.Groups["path"].Value);
            var name = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            results.Add((name, $"https://github.com{path}"));
        }
        return results;
    }

    /// <summary>
    /// GitHub API 被限流时的备用通道：读取发布页 Atom 与附件列表，不受 API 配额限制。
    /// </summary>
    internal static async Task<MoeRelease?> FetchFromWebAsync(
        HttpClient client, MoeVersion current, IReadOnlyList<string> abis, CancellationToken token)
    {
        var atom = await client.GetStringAsync(MoeAppUpdateService.ReleasesAtomUrl, token).ConfigureAwait(false);
        MoeVersion? bestVersion = null;
        string? bestTag = null;
        string? bestTitle = null;
        string? bestUpdated = null;
        foreach (var (tag, title, updated) in ParseAtomEntries(atom))
        {
            if (!MoeVersion.TryParseTag(tag, out var version) || version.CompareTo(current) <= 0)
                continue;
            if (bestVersion is not null && version.CompareTo(bestVersion.Value) <= 0)
                continue;
            bestVersion = version;
            bestTag = tag;
            bestTitle = title;
            bestUpdated = updated;
        }
        if (bestTag is null || bestVersion is null)
            return null;

        var assetsHtml = await client
            .GetStringAsync(string.Format(MoeAppUpdateService.ExpandedAssetsUrlFormat, Uri.EscapeDataString(bestTag)), token)
            .ConfigureAwait(false);
        if (MatchAssetFromNames(ParseExpandedAssets(assetsHtml), abis) is not { } asset)
            return null;

        return new MoeRelease(
            bestTag,
            bestVersion.Value,
            $"{MoeAppUpdateService.ReleasesUrl}/tag/{bestTag}",
            GitHubReleaseService.FormatPublishedAt(bestUpdated ?? string.Empty),
            string.IsNullOrWhiteSpace(bestTitle) ? "该版本暂未填写发布说明。喵~" : bestTitle,
            asset);
    }

    internal static bool IsTrustedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        return url.StartsWith(MoeAppUpdateService.ReleasesUrl + "/download/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ParseOptionalSha256(JsonElement asset)
    {
        string? raw = null;
        if (asset.TryGetProperty("sha256", out var prop) && prop.ValueKind == JsonValueKind.String)
            raw = prop.GetString()?.Trim();
        // GitHub Releases API 现在返回的是 digest: "sha256:<64位十六进制>"，旧字段 sha256 已不再下发。
        if (string.IsNullOrEmpty(raw) &&
            asset.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String)
        {
            var value = digest.GetString()?.Trim();
            const string prefix = "sha256:";
            if (value is not null && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                raw = value[prefix.Length..].Trim();
        }
        if (string.IsNullOrEmpty(raw) || raw.Length != 64)
            return null;
        foreach (var ch in raw)
            if (!Uri.IsHexDigit(ch))
                return null;
        return raw.ToUpperInvariant();
    }

    private static string Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static bool IsTrue(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}
