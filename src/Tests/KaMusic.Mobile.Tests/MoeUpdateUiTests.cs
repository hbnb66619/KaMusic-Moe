using System.Net;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KaMusic.Mobile.Services;
using KugouAvaloniaPlayer.Models;
using Vela.Avalonia.Controls;
using Xunit;

namespace KaMusic.Mobile.Tests;

public sealed class MoeUpdateUiTests
{
    private const string Releases = "https://github.com/hbnb66619/KaMusic-Moe/releases";
    private const string Arm64 = "KaMusic_5.2.11-moe.4-arm64-v8a.apk";

    [AvaloniaFact]
    public async Task SilentCheck_DetectsMoe4_ShowsDialogOnUiThread()
    {
        using var host = new MoeHost();
        var check = host.Service.CheckForUpdatesSilentlyAsync();
        host.WaitUntil(() => host.Dialog.IsDialogOpen);
        Assert.True(host.Dialog.IsDialogOpen);
        Assert.Contains("发现新版本 v5.2.11-moe.4", host.Service.UpdateMessage);
        Assert.Contains(Arm64, host.Text);
        host.Click("稍后喵~");
        Assert.Equal(UpdateCheckState.Available, (await check).State);
    }

    [AvaloniaFact]
    public async Task VisibleCheck_DetectsMoe4_ShowsDialogAndReportsMessage()
    {
        using var host = new MoeHost();
        var check = host.Service.CheckForUpdatesAsync(true);
        host.WaitUntil(() => host.Dialog.IsDialogOpen);
        Assert.True(host.Dialog.IsDialogOpen);
        Assert.False(host.Service.IsCheckingUpdate);
        host.Click("稍后喵~");
        Assert.Equal(UpdateCheckState.Available, (await check).State);
    }

    private sealed class MoeHost : IDisposable
    {
        public Window Window { get; } = new() { Width = 393, Height = 852 };
        public VelaDialogHost Dialog { get; } = new() { Content = new Panel() };
        public Device Platform { get; } = new();
        public MoeClientFactory Http { get; } = new();
        public MoeAppUpdateService Service { get; }
        public string Text => string.Join("\n", Dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));

        public MoeHost()
        {
            var dialogs = new MobileDialogManager(new MobileActionSheetService());
            dialogs.AttachHost(Dialog);
            Service = new MoeAppUpdateService(Http, Platform, dialogs, new MobileToastManager());
            Window.Content = Dialog;
            Window.Show();
            Layout();
        }

        public void Click(string label)
        {
            var button = Assert.Single(Dialog.GetVisualDescendants().OfType<Button>(),
                b => b.IsEffectivelyVisible && Equals(b.Content, label));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        public void WaitUntil(Func<bool> condition)
        {
            for (var i = 0; i < 100 && !condition(); i++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(20);
                Layout();
            }
        }

        public void Layout()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        public void Dispose() => Window.Close();
    }

    private sealed class Device : DefaultMobilePlatformServices, IMobilePlatformServices
    {
        public override string CacheDirectory { get; } = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        public string AppVersion { get; set; } = "5.2.11-moe.3";
        public IReadOnlyList<string> SupportedAbis { get; set; } = ["arm64-v8a"];
        public bool CanInstallUpdates { get; set; } = true;
        public Task<ApkInstallResult> InstallApkAsync(string apkPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(ApkInstallResult.Launched);
        public Task<bool> OpenUrlAsync(string url) => Task.FromResult(true);
    }

    private sealed class MoeClientFactory : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(80, cancellationToken);
            var url = request.RequestUri!.AbsoluteUri;
            if (request.RequestUri.Host == "api.github.com")
            {
                var feed = new object[]
                {
                    new
                    {
                        tag_name = "v5.2.11-moe.4",
                        draft = false,
                        prerelease = false,
                        html_url = $"{Releases}/tag/v5.2.11-moe.4",
                        published_at = "2027-01-01T12:00:00Z",
                        body = "## 更新亮点\n- 后台电池无限制申请",
                        assets = new object[]
                        {
                            new
                            {
                                name = Arm64,
                                browser_download_url = $"{Releases}/download/v5.2.11-moe.4/{Arm64}",
                                size = 44404964L
                            }
                        }
                    }
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(feed))
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
