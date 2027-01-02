using System.ComponentModel;
using KugouAvaloniaPlayer.Models;

namespace KaMusic.Mobile.Services;

/// <summary>
/// 手机端更新服务对外暴露的成员，设置页与启动检查都依赖它。
/// </summary>
public interface IMobileAppUpdateService : INotifyPropertyChanged
{
    bool IsCheckingUpdate { get; }
    bool IsDownloadingUpdate { get; }
    int DownloadProgress { get; }
    string? UpdateMessage { get; }
    bool CanOpenRelease { get; }
    string? PendingInstallApkPath { get; }
    bool HasPendingInstallApk { get; }

    Task<UpdateCheckResult> CheckForUpdatesAsync(bool showNoUpdateToast = false);
    Task<UpdateCheckResult> CheckForUpdatesSilentlyAsync();
    /// <summary>每次更新到新版本后，第一次打开软件时弹一次「新版本公告」。</summary>
    Task ShowCurrentVersionAnnouncementAsync();
    Task ContinueInstallAsync();
    Task OpenReleaseAsync();
}
