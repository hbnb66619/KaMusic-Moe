using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using Serilog;
using Uri = Android.Net.Uri;

namespace KaMusic.Android.Services;

/// <summary>
/// 冷启动进入主界面时检查系统电池优化白名单；未加入时先弹应用内公告，
/// 用户点“确认”后直接拉起系统“忽略电池优化”授权弹窗（不主动跳设置页）。
/// </summary>
internal static class AndroidBatteryExemption
{
    internal const string DialogTitle = "后台播放保护";
    internal const string DialogMessage = "为保证你的听歌体验，请把电池限制策略改为无限制";
    internal const string ConfirmText = "确认";
    internal const string CancelText = "取消";
    internal const string StillRestrictedText = "未授权后台无限制，息屏或切后台时播放仍可能卡顿";
    internal const string GrantedText = "已设为后台无限制喵~";

    internal static bool IsIgnoringBatteryOptimizations(Context context)
    {
        try
        {
            var power = context.GetSystemService(Context.PowerService) as PowerManager;
            return power?.IsIgnoringBatteryOptimizations(context.PackageName!) == true;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot query battery optimization whitelist");
            return true;
        }
    }

    /// <summary>拉起系统授权弹窗；成功返回 true。</summary>
    internal static bool RequestIgnoreBatteryOptimizations(Activity activity)
    {
        try
        {
            var packageUri = Uri.Parse("package:" + activity.PackageName);
            var intent = new Intent(Settings.ActionRequestIgnoreBatteryOptimizations, packageUri);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            activity.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Direct battery exemption dialog unavailable, falling back");
        }

        try
        {
            // 个别 ROM 没有实现 ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS，退回电池优化列表。
            activity.StartActivity(new Intent(Settings.ActionIgnoreBatteryOptimizationSettings));
            return false;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Battery optimization settings unavailable");
            ShowToast(activity, "当前系统不支持自动申请，请到系统设置将本应用电池策略设为无限制");
            return false;
        }
    }

    internal static void ShowPrompt(Activity activity, Action onConfirm, Action onCancel)
    {
        if (activity.IsFinishing || activity.IsDestroyed)
            return;

        var dialog = new AlertDialog.Builder(activity)
            .SetTitle(DialogTitle)!
            .SetMessage(DialogMessage)!
            .SetPositiveButton(ConfirmText, (_, _) => onConfirm())!
            .SetNegativeButton(CancelText, (_, _) => onCancel())!
            .Create();
        if (dialog is null)
            return;
        dialog.CancelEvent += (_, _) => onCancel();
        dialog.Show();
    }

    internal static void ShowToast(Context context, string message)
    {
        try
        {
            Toast.MakeText(context, message, ToastLength.Short)?.Show();
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Cannot show battery exemption toast");
        }
    }
}
