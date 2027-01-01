using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using KugouAvaloniaPlayer.Models;
using KugouAvaloniaPlayer.Views;
using Velopack;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
/// 电脑端更新服务：只读取自有仓库 hbnb66619/KaMusic-Moe 的发布包（Velopack 应用），
/// 下载时使用 MoeDesktopUpdateSource 的多线程分段下载。
/// </summary>
public sealed class AppUpdateService(
    IKugouToastManager toastManager,
    IHttpClientFactory httpClientFactory,
    ILogger<AppUpdateService> logger) : IAppUpdateService
{
    private const string SourceName = "KaMusic-Moe";
    private int _isRestartingForUpdate;

    private UpdateManager CreateUpdateManager() =>
        new(
            new MoeDesktopUpdateSource(httpClientFactory, () => SettingsManager.Settings.UpdateDownloadThreads),
            new UpdateOptions { AllowVersionDowngrade = true });

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool showNoUpdateToast = false)
    {
        try
        {
            var updateManager = CreateUpdateManager();
            if (!updateManager.IsInstalled)
            {
                logger.LogInformation("未通过 Velopack 安装，跳过更新检查。");
                if (showNoUpdateToast)
                    Dispatcher.UIThread.Post(() =>
                    {
                        toastManager.CreateToast()
                            .OfType(NotificationType.Information)
                            .WithTitle("检查更新")
                            .WithContent("应用未通过安装包安装，无法自动更新。")
                            .Dismiss().After(TimeSpan.FromSeconds(3))
                            .Queue();
                    });
                return new(UpdateCheckState.Unsupported, $"当前运行版本不支持自动更新，请从发布页下载正式安装包：{MoeDesktopUpdateSource.ReleasesUrl}");
            }

            var updateInfo = await updateManager.CheckForUpdatesAsync();
            logger.LogInformation("{SourceName} 更新源检查完成，版本: {Version}",
                SourceName,
                updateInfo?.TargetFullRelease.Version.ToString() ?? "无更新");

            if (updateInfo is null)
            {
                logger.LogInformation("当前已是最新版本。");
                if (showNoUpdateToast)
                    Dispatcher.UIThread.Post(() =>
                    {
                        toastManager.CreateToast()
                            .OfType(NotificationType.Success)
                            .WithTitle("检查更新")
                            .WithContent("当前已是最新版本。")
                            .Dismiss().After(TimeSpan.FromSeconds(3))
                            .Queue();
                    });
                return new(UpdateCheckState.Current, "当前已是最新版本。");
            }

            LogUpdateInfo(SourceName, updateInfo);
            Dispatcher.UIThread.Post(() => ShowActionToast(updateManager, updateInfo));
            return new(UpdateCheckState.Available, $"发现新版本 {updateInfo.TargetFullRelease.Version}，可从更新通知开始下载。");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "检查更新失败。");
            if (showNoUpdateToast)
                Dispatcher.UIThread.Post(() =>
                {
                    toastManager.CreateToast()
                        .OfType(NotificationType.Error)
                        .WithTitle("检查更新失败")
                        .WithContent("暂时无法检查更新，请检查网络后重试。")
                        .Dismiss().After(TimeSpan.FromSeconds(4))
                        .Queue();
                });
            return new(UpdateCheckState.Failed, "检查失败，请检查网络后重试。");
        }
    }

    private void ShowActionToast(UpdateManager updateManager, UpdateInfo updateInfo)
    {
        toastManager.CreateToast()
            .WithTitle("发现新版本")
            .WithContent($"版本 {updateInfo.TargetFullRelease.Version} 现已发布，详细可在设置“更新与关于”中查看，是否立即更新？")
            .WithActionButton(CreateStandardToastActionButton("稍后"), _ => { }, true)
            .WithActionButton(CreateStandardToastActionButton("立即更新"), toast =>
            {
                _ = ShowUpdatingToastAndDownloadAsync(updateManager, updateInfo);
            }, true)
            .Queue();
    }

    private async Task ShowUpdatingToastAndDownloadAsync(UpdateManager updateManager, UpdateInfo updateInfo)
    {
        var progress = new ProgressBar { Value = 0, ShowProgressText = true, Minimum = 0, Maximum = 100 };
        IKugouToast? toast = null;

        var hideButton = new Button
        {
            Content = "后台下载",
            MinWidth = 80,
            Height = 32,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top
        };
        ToolTip.SetTip(hideButton, "后台继续下载");

        hideButton.Click += (_, _) =>
        {
            if (toast is not null)
                toastManager.Dismiss(toast);
        };

        var threads = MoeDesktopUpdateSource.ResolveThreads(SettingsManager.Settings.UpdateDownloadThreads);
        var sourceStatusText = new TextBlock
        {
            Text = $"正在下载更新（{threads} 线程）。",
            Opacity = 0.72,
            VerticalAlignment = VerticalAlignment.Center
        };

        var progressContent = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowSpacing = 12,
            ColumnSpacing = 12,
            MinWidth = 260
        };
        progressContent.Children.Add(sourceStatusText);
        progressContent.Children.Add(hideButton);
        Grid.SetColumn(hideButton, 1);
        progressContent.Children.Add(progress);
        Grid.SetRow(progress, 1);
        Grid.SetColumnSpan(progress, 2);

        toast = toastManager.CreateToast()
            .WithTitle("正在下载更新...")
            .WithContent(progressContent)
            .Queue();

        try
        {
            logger.LogInformation("开始从 {SourceName} 下载更新 {Version}（{Threads} 线程）。",
                SourceName,
                updateInfo.TargetFullRelease.Version,
                threads);
            LogUpdateInfo(SourceName, updateInfo);

            await Task.Run(async () =>
            {
                var lastLoggedProgress = -10;
                await updateManager.DownloadUpdatesAsync(updateInfo,
                    percentage =>
                    {
                        if (percentage == 100 || percentage >= lastLoggedProgress + 10)
                        {
                            lastLoggedProgress = percentage;
                            logger.LogInformation("{SourceName} 更新下载进度: {Progress}%。",
                                SourceName,
                                percentage);
                        }

                        Dispatcher.UIThread.Post(() => { progress.Value = percentage; });
                    });
            });
            logger.LogInformation("从 {SourceName} 下载更新完成: {Package}。",
                SourceName,
                updateInfo.TargetFullRelease.FileName);

            Dispatcher.UIThread.Post(() =>
            {
                toastManager.Dismiss(toast);
                ShowReadyToRestartToast(updateManager, updateInfo);
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "从 {SourceName} 下载更新失败。更新包信息: {UpdateInfo}",
                SourceName,
                DescribeUpdateInfo(updateInfo));
            Dispatcher.UIThread.Post(() =>
            {
                toastManager.Dismiss(toast);
                toastManager.CreateToast()
                    .OfType(NotificationType.Error)
                    .WithTitle("更新下载失败")
                    .WithContent(ex.Message)
                    .Dismiss().After(TimeSpan.FromSeconds(4))
                    .Queue();
            });
        }
    }

    private void LogUpdateInfo(string sourceName, UpdateInfo updateInfo)
    {
        logger.LogInformation(
            "{SourceName} 更新包详情: Target={Target}; Base={Base}; Deltas={DeltaCount}; DeltaList={DeltaList}; IsDowngrade={IsDowngrade}",
            sourceName,
            FormatAsset(updateInfo.TargetFullRelease),
            updateInfo.BaseRelease is null ? "null" : FormatAsset(updateInfo.BaseRelease),
            updateInfo.DeltasToTarget.Length,
            updateInfo.DeltasToTarget.Length == 0
                ? "无"
                : string.Join(" -> ", updateInfo.DeltasToTarget.Select(FormatAsset)),
            updateInfo.IsDowngrade);
    }

    private static string DescribeUpdateInfo(UpdateInfo updateInfo)
    {
        return $"Target={FormatAsset(updateInfo.TargetFullRelease)}; " +
               $"Base={(updateInfo.BaseRelease is null ? "null" : FormatAsset(updateInfo.BaseRelease))}; " +
               $"Deltas={updateInfo.DeltasToTarget.Length}; " +
               $"IsDowngrade={updateInfo.IsDowngrade}";
    }

    private static string FormatAsset(VelopackAsset asset)
    {
        return $"{asset.FileName} [{asset.Type}, v{asset.Version}, {FormatBytes(asset.Size)}, sha256={asset.SHA256}]";
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)bytes;
        var unitIndex = 0;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return $"{value:0.##} {units[unitIndex]}";
    }

    private void ShowReadyToRestartToast(UpdateManager updateManager, UpdateInfo newVersion)
    {
        toastManager.CreateToast()
            .OfType(NotificationType.Success)
            .WithTitle("更新就绪")
            .WithContent("新版本已下载完毕，重启软件即可应用更新。")
            .WithActionButton(CreateStandardToastActionButton("稍后"), _ => { }, true)
            .WithActionButton(
                CreateStandardToastActionButton("立即重启"),
                _ => RestartToApplyUpdate(updateManager, newVersion),
                true)
            .Queue();
    }

    /// <summary>通知 Velopack 等待当前进程优雅退出后再安装并重启，避免直接 Environment.Exit 触发 macOS 原生渲染退出竞态。</summary>
    private void RestartToApplyUpdate(UpdateManager updateManager, UpdateInfo newVersion)
    {
        if (Interlocked.Exchange(ref _isRestartingForUpdate, 1) != 0)
            return;

        try
        {
            logger.LogInformation("准备通过优雅退出应用更新 {Version}。", newVersion.TargetFullRelease.Version);
            updateManager.WaitExitThenApplyUpdates(newVersion.TargetFullRelease, silent: false, restart: true);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _isRestartingForUpdate, 0);
            logger.LogError(ex, "启动更新安装程序失败。更新包信息: {UpdateInfo}", DescribeUpdateInfo(newVersion));
            Dispatcher.UIThread.Post(() =>
            {
                toastManager.CreateToast()
                    .OfType(NotificationType.Error)
                    .WithTitle("启动更新失败")
                    .WithContent(ex.Message)
                    .Dismiss().After(TimeSpan.FromSeconds(4))
                    .Queue();
            });
            return;
        }

        Dispatcher.UIThread.Post(ShutdownForUpdate);
    }

    /// <summary>走 Avalonia 桌面生命周期优雅关闭应用，确保窗口、OpenGL 渲染会话与 SQLite 连接池在 ProcessExit 前完成释放。</summary>
    private static void ShutdownForUpdate()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.MainWindow is MainWindow mainWindow)
                mainWindow.CanClose = true;
            desktop.Shutdown();
            return;
        }

        AppDatabase.CloseAllPools();
        Environment.Exit(0);
    }

    private static Button CreateStandardToastActionButton(object content)
    {
        var button = new Button
        {
            Content = content,
            Margin = new Thickness(12, 8, 0, 12),
            MinHeight = 36,
            Padding = new Thickness(16, 8)
        };

        ApplyClass(button.Classes, "Standard");
        return button;
    }

    private static void ApplyClass(Classes classes, string className)
    {
        if (!classes.Contains(className))
            classes.Add(className);
    }
}
