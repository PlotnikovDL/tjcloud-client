using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TjClient.Updates;

namespace TjClient.Wpf;

static class UpdateProgressTests
{
    public static void BackendReportsStagesOnValidUpdate() => CompactWindowTests.InSta(async () =>
    {
        using var fixture = new Fixture();
        using var feed = new SignedUpdateTests.Feed { Version = "1.0.14",
            Url = "https://github.com/PlotnikovDL/tjcloud-client/releases/download/v1.0.14/TJCloudClient-1.0.14-win-x64-setup.exe",
            Payload = new byte[256 * 1024] };
        using var http = new HttpClient(feed);
        var lifetime = new RecordingLifetime();
        using var backend = new SignedUpdateBackend(fixture.Root, "1.0.13", feed.PublicKey, lifetime, http,
            _ => Task.CompletedTask);
        Assert.Equal(UpdateOutcome.InstallerLaunched, await backend.CheckAsync(CancellationToken.None));
        var events = lifetime.Events.ToArray();
        Assert.True(events.Length >= 5, "Ожидались события этапов загрузки, проверки, остановки и запуска");
        Assert.Equal(UpdateStage.Downloading, events[0].Stage);
        Assert.True(events.Any(e => e.Stage == UpdateStage.Downloading && e.BytesReceived == feed.Payload.Length && e.TotalBytes == feed.Payload.Length));
        var distinct = events.Select(e => e.Stage).Distinct().ToArray();
        Assert.True(distinct.SequenceEqual([
            UpdateStage.Downloading,
            UpdateStage.Verifying,
            UpdateStage.StoppingTransfer,
            UpdateStage.StartingInstaller,
            UpdateStage.Installing
        ]), "Нарушен порядок этапов обновления: " + string.Join(", ", distinct));
        Assert.True(events.All(e => e.InstalledVersion == "1.0.13" && e.AvailableVersion == "1.0.14"));
        Assert.True(SignedUpdateBackend.InstallerArguments.Contains("/SILENT") && !SignedUpdateBackend.InstallerArguments.Contains("/VERYSILENT"));
    });

    public static void BackendReportsDeclinedOnUacCancel() => CompactWindowTests.InSta(async () =>
    {
        using var fixture = new Fixture();
        using var feed = new SignedUpdateTests.Feed();
        using var http = new HttpClient(feed);
        var lifetime = new RecordingLifetime();
        using var backend = new SignedUpdateBackend(fixture.Root, "0.9.0", feed.PublicKey, lifetime, http,
            _ => throw new Win32Exception(1223));
        Assert.Equal(UpdateOutcome.Postponed, await backend.CheckAsync(CancellationToken.None));
        Assert.Equal(1, lifetime.Resumed);
        Assert.Equal(0, lifetime.Closed);
        var last = lifetime.Events.Last();
        Assert.Equal(UpdateStage.Declined, last.Stage);
        Assert.True(last.Detail?.Contains("прав администратора") == true, "При отмене UAC нужно объяснение");
    });

    public static void BackendReportsFailedOnSignatureAndDownloadError() => CompactWindowTests.InSta(async () =>
    {
        // Same-length tampered payload must fail at Verifying with signature message.
        using (var fixture = new Fixture())
        using (var feed = new SignedUpdateTests.Feed())
        using (var tamper = new TamperPayloadHandler(feed, feed.Url, sameLengthTamper: true))
        using (var http = new HttpClient(tamper))
        {
            var lifetime = new RecordingLifetime();
            using var backend = new SignedUpdateBackend(fixture.Root, "0.9.0", feed.PublicKey, lifetime, http,
                _ => throw new Exception("Повреждённый пакет нельзя запускать"));
            Assert.Equal(UpdateOutcome.Failed, await backend.CheckAsync(CancellationToken.None));
            var last = lifetime.Events.Last();
            Assert.Equal(UpdateStage.Failed, last.Stage);
            Assert.True(last.Detail?.Contains("Подпись") == true, "При подмене пакета нужно сообщение о подписи");
        }

        // HTTP failure during package download must fail at Downloading with download message.
        using (var fixture = new Fixture())
        using (var feed = new SignedUpdateTests.Feed())
        using (var failDownload = new TamperPayloadHandler(feed, feed.Url, sameLengthTamper: false))
        using (var http = new HttpClient(failDownload))
        {
            var lifetime = new RecordingLifetime();
            using var backend = new SignedUpdateBackend(fixture.Root, "0.9.0", feed.PublicKey, lifetime, http,
                _ => throw new Exception("Недогруженный пакет нельзя запускать"));
            Assert.Equal(UpdateOutcome.Failed, await backend.CheckAsync(CancellationToken.None));
            var last = lifetime.Events.Last();
            Assert.Equal(UpdateStage.Failed, last.Stage);
            Assert.True(last.Detail?.Contains("загрузить") == true, "При обрыве загрузки нужно сообщение о загрузке");
        }
    });

    public static void WpfProgressWindowLifecycleAndOutcomes() => CompactWindowTests.InSta(async () =>
    {
        using var fixture = new Fixture();
        var visualDir = Environment.GetEnvironmentVariable("TJ_UPDATE_PROGRESS_VISUAL_DIR");
        var window = new MainWindow(fixture.Root, false) { ShowActivated = false };
        try
        {
            window.Show();
            var lifetime = (IUpdateLifetime)window;
            lifetime.ReportProgress(new(UpdateStage.Downloading, "1.0.13", "1.0.14", 26L * 1024 * 1024, 52L * 1024 * 1024));
            var progress = window.OwnedWindows.OfType<UpdateProgress>().Single();
            Assert.Equal("1.0.13", progress.InstalledVersion.Text);
            Assert.Equal("1.0.14", progress.AvailableVersion.Text);
            Assert.True(!progress.ProgressIndicator.IsIndeterminate, "Во время скачивания нужен определённый прогресс");
            Assert.Equal(50d, progress.ProgressIndicator.Value);
            Assert.True(progress.StageDetailText.Text.Contains("50%"), "Нужны проценты скачивания");
            Assert.Equal(Visibility.Collapsed, progress.FooterPanel.Visibility);
            // User close button is ignored while active update is running.
            progress.Close();
            Assert.True(progress.IsVisible, "Активное окно прогресса нельзя случайно закрыть до результата");
            SaveVisual(progress, visualDir, "progress-download.png");

            lifetime.ReportProgress(new(UpdateStage.Verifying, "1.0.13", "1.0.14", 52L * 1024 * 1024, 52L * 1024 * 1024));
            Assert.True(progress.StageDetailText.Text.Contains("подпис"), "На этапе проверки нужно сообщение о подписи");
            lifetime.ReportProgress(new(UpdateStage.StoppingTransfer, "1.0.13", "1.0.14"));
            Assert.True(progress.ProgressIndicator.IsIndeterminate, "При остановке передачи нужен неопределённый прогресс");
            lifetime.ReportProgress(new(UpdateStage.StartingInstaller, "1.0.13", "1.0.14"));
            Assert.True(progress.StageDetailText.Text.Contains("администратора"), "При запуске установщика нужна подсказка про права администратора");
            lifetime.ReportProgress(new(UpdateStage.Installing, "1.0.13", "1.0.14"));
            Assert.True(progress.StageDetailText.Text.Contains("установщик"), "При переходе к установщику нужен статус перехода");
            SaveVisual(progress, visualDir, "progress-handoff.png");

            // UAC decline switches to terminal banner with Close button.
            lifetime.ReportProgress(new(UpdateStage.Declined, "1.0.13", "1.0.14",
                Detail: "Запрос прав администратора отменён. Установка не выполнена, клиент продолжает работу в прежней версии."));
            Assert.Equal(Visibility.Visible, progress.ResultBanner.Visibility);
            Assert.Equal(Visibility.Visible, progress.FooterPanel.Visibility);
            Assert.Equal("Обновление отложено", progress.HeadingText.Text);
            SaveVisual(progress, visualDir, "progress-declined.png");

            // Reboot required (Inno exit code 8) switches to clear explanation without automatic reboot.
            lifetime.ReportProgress(new(UpdateStage.RebootRequired, "1.0.13", "1.0.14",
                Detail: "Windows ожидает перезагрузки для завершения замены файлов TJCloud Client, поэтому обновление сейчас не установлено. Перезагрузите компьютер в удобное время и повторите обновление. Автоматическая перезагрузка не выполняется."));
            Assert.Equal(Visibility.Visible, progress.ResultBanner.Visibility);
            Assert.Equal(Visibility.Visible, progress.FooterPanel.Visibility);
            Assert.Equal("Требуется перезагрузка Windows", progress.HeadingText.Text);
            Assert.True(progress.ResultDetailText.Text.Contains("Автоматическая перезагрузка не выполняется"), "Нужно явное указание отсутствия автоперезагрузки");
            SaveVisual(progress, visualDir, "progress-reboot-required.png");
            var closePeer = new ButtonAutomationPeer(progress.CloseButton);
            ((IInvokeProvider)closePeer).Invoke();
            await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Assert.True(!progress.IsVisible && !window.OwnedWindows.OfType<UpdateProgress>().Any(),
                "Кнопка Закрыть должна закрывать окно результата обновления");

            // Error after automatic (non-manual) check where user accepted update must stay visible in both window and status line.
            using var autoFixture = new Fixture();
            var failedBackend = new FailingAfterAcceptBackend();
            var autoWindow = new MainWindow(autoFixture.Root, false, null,
                (path, life) =>
                {
                    failedBackend.Lifetime = life;
                    return new UpdateCoordinator(path, () => failedBackend);
                },
                () => Task.FromResult(true)) { ShowActivated = false };
            try
            {
                autoWindow.Show();
                var waitStart = DateTime.UtcNow;
                UpdateProgress? autoProgress = null;
                while ((DateTime.UtcNow - waitStart).TotalSeconds < 5)
                {
                    autoProgress = autoWindow.OwnedWindows.OfType<UpdateProgress>().SingleOrDefault();
                    if (autoProgress != null && autoProgress.CurrentStage == UpdateStage.Failed) break;
                    await Task.Delay(30);
                }
                Assert.True(autoProgress != null, "Окно ошибки обновления должно открыться после автопроверки");
                Assert.Equal(UpdateStage.Failed, autoProgress!.CurrentStage);
                Assert.Equal(Visibility.Visible, autoProgress.ResultBanner.Visibility);
                Assert.True(autoProgress.ResultDetailText.Text.Contains("Подпись"), "Деталь ошибки должна содержать причину");
                await autoWindow.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Assert.True(((TextBlock)autoWindow.FindName("UpdateStatusText")).Text.Contains("Подпись"),
                    "После согласия пользователя ошибка должна оставаться в строке статуса даже при автопроверке");
                SaveVisual(autoProgress, visualDir, "progress-failed.png");
            }
            finally { autoWindow.DisposeTestWindow(); }

            // Hidden in tray: UpdateProgress must open independently in taskbar and close cleanly on DisposeTestWindow.
            window.Hide();
            lifetime.ReportProgress(new(UpdateStage.Downloading, "1.0.13", "1.0.14", 0, 1024));
            var trayProgress = window.GetUpdateProgressForTest();
            Assert.True(trayProgress != null && trayProgress.IsVisible && trayProgress.Owner == null && trayProgress.ShowInTaskbar,
                "При скрытом в трее главном окне окно прогресса должно открываться самостоятельно в панели задач");
        }
        finally { window.DisposeTestWindow(); }
    });

    private static void SaveVisual(Window window, string? directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        window.UpdateLayout();
        var panel = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(panel.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(panel.ActualHeight)),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(panel);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, fileName));
        encoder.Save(stream);
    }

    private sealed class RecordingLifetime : IUpdateLifetime
    {
        public readonly ConcurrentQueue<UpdateProgressInfo> Events = new();
        public int Prepared, Closed, Resumed;
        public Task<bool> ConfirmAsync(string installed, string available, CancellationToken token) => Task.FromResult(true);
        public Task<bool> PrepareAsync(CancellationToken token) { Prepared++; return Task.FromResult(true); }
        public Task CloseAsync() { Closed++; return Task.CompletedTask; }
        public Task ResumeAsync() { Resumed++; return Task.CompletedTask; }
        public void ReportProgress(UpdateProgressInfo progress) => Events.Enqueue(progress);
    }

    private sealed class TamperPayloadHandler(HttpMessageHandler inner, string targetUrl, bool sameLengthTamper) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsoluteUri != targetUrl) return await base.SendAsync(request, token);
            if (!sameLengthTamper) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            var response = await base.SendAsync(request, token);
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            bytes[^1] ^= 0xFF;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }

    private sealed class FailingAfterAcceptBackend : IUpdateBackend
    {
        public IUpdateLifetime? Lifetime;
        public Task<UpdateOutcome> CheckAsync(CancellationToken token)
        {
            Lifetime?.ReportProgress(new(UpdateStage.Downloading, "1.0.13", "1.0.14", 1024, 1024));
            Lifetime?.ReportProgress(new(UpdateStage.Failed, "1.0.13", "1.0.14",
                Detail: "Подпись загруженного пакета не прошла проверку. Установка не начата."));
            return Task.FromResult(UpdateOutcome.Failed);
        }
        public void Dispose() { }
    }
}

public partial class MainWindow
{
    internal UpdateProgress? GetUpdateProgressForTest() => updateProgress;
}
