using System.Windows;
using System.Windows.Threading;
using TjClient.Core;

namespace TjClient.Wpf;

static class WindowTests
{
    public static void PollIntervals() => CompactWindowTests.InSta(async () =>
    {
        foreach (int savedSeconds in new[] { 30, 300 })
        {
            using var fixture = new Fixture();
            var server = new MemoryCollector();
            using var http = new HttpClient(new Handler(server.Handle));
            var saved = new ClientProfile { Folder = fixture.Root, Endpoint = "https://localhost", Token = "synthetic", SourceId = 1, Running = true }.Approve();
            var path = Path.Combine(fixture.Root, "settings.dpapi");
            ProtectedStore.Save(path, saved with { IntervalSeconds = savedSeconds });
            var window = new MainWindow(fixture.Root, false, p => new CollectorClient(p.Endpoint, p.Token, http)) { ShowActivated = false };
            try
            {
                window.Show();
                await window.TestPollIntervals(savedSeconds == 30 ? 60 : 300);
            }
            finally { window.DisposeTestWindow(); }
        }
    });

    public static void PausedHistory() => CompactWindowTests.InSta(async () =>
    {
        using var fixture = new Fixture();
        var server = new MemoryCollector();
        using var http = new HttpClient(new Handler(server.Handle));
        var window = new MainWindow(fixture.Root, false, p => new CollectorClient(p.Endpoint, p.Token, http)) { ShowActivated = false };
        try
        {
            window.Show();
            await window.TestPausedHistory(fixture, server);
        }
        finally { window.DisposeTestWindow(); }
    });
    public static void TransientErrorsDoNotPauseObservation() => CompactWindowTests.InSta(async () =>
    {
        using var fixture = new Fixture();
        var root = Path.Combine(fixture.Root, "exports");
        Directory.CreateDirectory(root);
        var saved = new ClientProfile { Folder = root, Endpoint = "https://localhost", Token = "synthetic",
            SourceId = 1, Running = true, IntervalSeconds = 86400 }.Approve();
        ProtectedStore.Save(Path.Combine(fixture.Root, "settings.dpapi"), saved);
        using (var queue = new QueueStore(Path.Combine(fixture.Root, saved.QueueKey + ".db")))
            queue.BeginObservation(root, saved.Mode, saved.Since);
        var server = new MemoryCollector();
        using var http = new HttpClient(new Handler(server.Handle));
        var window = new MainWindow(fixture.Root, false, p => new CollectorClient(p.Endpoint, p.Token, http,
            new DiagnosticsLog(Path.Combine(fixture.Root, "diagnostics.log")).Write)) { ShowActivated = false };
        try
        {
            window.Show();
            await window.TestTransientErrorsKeepRunning(fixture, root, server);
        }
        finally { window.DisposeTestWindow(); }
    });

    public static void RestoredSendAndAcceptedRetry() => CompactWindowTests.InSta(async () =>
    {
        foreach (var running in new[] { true, false })
        {
            using var fixture = new Fixture();
            var root = Path.Combine(fixture.Root, "exports");
            Directory.CreateDirectory(root);
            var saved = new ClientProfile { Folder = root, Endpoint = "https://localhost", Token = "synthetic",
                SourceId = 1, Running = running, IntervalSeconds = 86400 }.Approve();
            ProtectedStore.Save(Path.Combine(fixture.Root, "settings.dpapi"), saved);
            using (var queue = new QueueStore(Path.Combine(fixture.Root, saved.QueueKey + ".db")))
                queue.BeginObservation(root, saved.Mode, saved.Since);
            var server = new MemoryCollector();
            using var http = new HttpClient(new Handler(server.Handle));
            var window = new MainWindow(fixture.Root, false, p => new CollectorClient(p.Endpoint, p.Token, http)) { ShowActivated = false };
            try
            {
                window.Show();
                await window.TestRestoredSendAndAcceptedRetry(fixture, server, running);
            }
            finally { window.DisposeTestWindow(); }
        }
    });
    public static void Cancellation() => Run().GetAwaiter().GetResult();
    private static async Task Run()
    {
        using var fixture = new Fixture();
        await using var server = await BodyServer.Start();
        using var http = TestTls.Create(server.Ca);
        using (var warm = new CollectorClient(server.Address, "synthetic", http)) await warm.Status();
        server.HangStatusBody = true;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var window = new MainWindow(fixture.Root, true, value => new CollectorClient(value.Endpoint, value.Token, http));
            app.Dispatcher.BeginInvoke(async () =>
            {
                try { await window.CheckCancellationRegression(server, completed); }
                catch (Exception error) { completed.TrySetException(error); window.DisposeTestWindow(); app.Shutdown(); }
            });
            app.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await completed.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { thread.Join(TimeSpan.FromSeconds(3)); }
    }
}

// Компилируется только тестами вместе с неизменёнными XAML и code-behind окна.
public partial class MainWindow
{
    internal async Task TestPollIntervals(int expected)
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await operationsDrained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(running && !busy);
        double remaining = (nextCycle - DateTimeOffset.UtcNow).TotalSeconds;
        Assert.True(remaining > expected - 5 && remaining <= expected);
        Assert.Equal(expected.ToString(), IntervalBox.Text);
        Assert.Equal(expected, ProtectedStore.Load<ClientProfile>(settingsPath)!.IntervalSeconds);
        Pause();
        foreach (int seconds in new[] { 59, 86401, 60, 86400 })
        {
            IntervalBox.Text = seconds.ToString();
            RecipientCheck.IsChecked = true;
            await Start(false);
            if (seconds is 59 or 86401)
                Assert.True(StatusText.Text.Contains("от 60 до 86 400"));
            else
                Assert.Equal(seconds, ProtectedStore.Load<ClientProfile>(settingsPath)!.IntervalSeconds);
        }
    }

    internal async Task TestPausedHistory(Fixture fixture, MemoryCollector server)
    {
        const string old = "rphost_1/26030101.log", boundary = "rphost_1/26030102.log", accepted = "rphost_1/26030103.log";
        var since = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTimeUtc(fixture.File("exports/" + old, "00:01.000001-0,EXCP,0,Descr=old\n"), since.ToUniversalTime().AddSeconds(-1));
        File.SetLastWriteTimeUtc(fixture.File("exports/" + boundary, "00:01.000001-0,EXCP,0,Descr=boundary\n"), since.ToUniversalTime());
        FolderBox.Text = Path.Combine(fixture.Root, "exports");
        EndpointBox.Text = "https://localhost";
        TokenBox.Password = "synthetic";

        RecipientCheck.IsChecked = true;
        await Start(true);
        Assert.True(running && !ModePanel.IsEnabled);
        Assert.Equal(0, server.Registrations);
        fixture.File("exports/" + accepted, "00:01.000001-0,EXCP,0,Descr=accepted\n");
        await Cycle();
        server.State = "imported";
        await Cycle();
        using var queue = OpenQueue(profile);
        Assert.Equal(0, queue.All().Count);
        Assert.Equal(1, server.Registrations);

        PauseButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        SettingsExpander.IsExpanded = true;
        Assert.True(SinceRadio.IsEnabled, "После паузы должен быть доступен исторический режим");
        SinceRadio.IsChecked = true;
        Assert.True(SincePicker.IsEnabled);
        RecipientCheck.IsChecked = true;
        await Start(true);
        Assert.True(!running && StatusText.Text.Contains("дату"), "Для исторического режима нужна дата");
        SincePicker.SelectedDate = since;
        Assert.True(RecipientCheck.IsEnabled && RecipientCheck.IsChecked != true);
        Assert.Equal(0, queue.All().Count);
        Assert.Equal(1, server.Registrations);
        await Start(true);
        Assert.True(!running, "Для нового периода требуется подтверждение получателя");
        Assert.Equal(0, queue.All().Count);

        // Коллектор теста обслуживает одну активную передачу.
        server.Bytes.SetLength(0);
        server.State = "uploading";
        RecipientCheck.IsChecked = true;
        await Start(true);
        Assert.True(running);
        Assert.True(queue.All().All(x => x.File.RelativePath != old));
        Assert.Equal(QueueState.Delivered, queue.All().Single(x => x.File.RelativePath == boundary).State);
        Assert.True(queue.All().All(x => x.File.RelativePath != accepted));
        Assert.True(server.Relative.EndsWith("/" + boundary));
        Assert.Equal(2, server.Registrations);
        Assert.Equal(2, server.Completions);
        await Cycle();
        Assert.Equal(2, server.Registrations);
        Pause();
    }
    internal async Task TestTransientErrorsKeepRunning(Fixture fixture, string root, MemoryCollector server)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((!running || busy) && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(!busy && running, "Наблюдение должно восстановиться при открытии окна");

        // 1. Одиночный сетевой обрыв: повтор на новом соединении, без ошибок и паузы.
        server.LoseChunkReplies = 1;
        fixture.File("exports/rphost_1/26112501.log", "00:01.000001-0,EXCP,0,Descr=single-drop\n");
        await Cycle();
        Assert.True(running, "Одиночный обрыв не должен останавливать наблюдение");
        Assert.Equal(1, server.Completions);

        // 2. Постоянный сетевой обрыв: задержка без автопаузы, вид ошибки сохранён.
        server.Intercept = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "still down",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset));
        await Cycle();
        Assert.True(running, "Сетевая ошибка не должна переводить клиент на паузу");
        Assert.True(StatusText.Text.Contains("ConnectionError") && StatusText.Text.Contains("SocketError.ConnectionReset"), StatusText.Text);
        server.Intercept = null;

        // 3. Временная недоступность единственной локальной папки во время планового прохода не ставит на паузу.
        Directory.Move(root, root + "-offline");
        try
        {
            await Cycle();
            Assert.True(running, "Временная недоступность локальной папки не должна ставить наблюдение на паузу");
            Assert.True(StatusText.Text.Contains(root), StatusText.Text);
        }
        finally { Directory.Move(root + "-offline", root); }

        // 4. Постоянный отказ авторизации (HTTP 401) переводит на паузу и записывает причину в diagnostics.log.
        server.Intercept = _ => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
        await Cycle();
        Assert.True(!running, "HTTP 401 должен останавливать наблюдение");
        var diagPath = Path.Combine(stateDirectory, "diagnostics.log");
        Assert.True(File.Exists(diagPath), "Ожидался файл diagnostics.log");
        var diag = File.ReadAllText(diagPath);
        Assert.True(diag.Contains("network-retry-ok"), diag);
        Assert.True(diag.Contains("cycle-pause TransportException status=401"), diag);
        Assert.True(!diag.Contains("synthetic"), "Секреты не должны попадать в diagnostics.log");
    }

    internal async Task TestRestoredSendAndAcceptedRetry(Fixture fixture, MemoryCollector server, bool wasRunning)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((running != wasRunning || busy) && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(!busy && running == wasRunning);
        var path = fixture.File("exports/rphost_1/26112501.log", "00:01.000001-0,EXCP,0,Descr=synthetic\n");
        SendButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (busy && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(!busy && running == wasRunning);
        Assert.Equal(1, server.Completions);
        File.Delete(path);
        server.Intercept = request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/uploads/")
            ? new HttpResponseMessage(System.Net.HttpStatusCode.Gone) : null;
        await Cycle();
        using var queue = OpenQueue(profile);
        var accepted = queue.All().Single();
        Assert.Equal(QueueState.ImportStatusUnavailable, accepted.State);
        Assert.Equal(server.Id, accepted.UploadId);
        Assert.Equal(accepted.File.Size, accepted.Offset);
        Assert.Equal(7L, accepted.JobId);
        Assert.Equal(wasRunning, running);

        Pause();
        server.Intercept = null;
        server.State = "imported";
        ShowQueue(queue.All());
        SelectQueueFileForRetry();
        await ClickRetryWithAnswer(true);
        Assert.Equal(0, queue.All().Count);
        Assert.Equal(1, server.Registrations);
        Assert.Equal(1, server.Completions);

        queue.Save(accepted with { State = QueueState.Expired });
        Assert.Equal(QueueState.ImportStatusUnavailable, queue.All().Single().State);
        queue.Save(accepted with { State = QueueState.Delivered, Offset = 0, UploadId = null });
        var legacy = queue.All().Single();
        Assert.Equal(QueueState.ImportStatusUnavailable, legacy.State);
        Assert.Equal(accepted.Offset, legacy.Offset);
        ShowQueue([legacy]);
        SelectQueueFileForRetry();
        RetryButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
        Assert.True(StatusText.Text.Contains("задание 7"));
        await Cycle();
        Assert.Equal(1, server.Registrations);
    }
    internal async Task CheckCancellationRegression(BodyServer server, TaskCompletionSource completed)
    {
        FolderBox.Text = stateDirectory;
        EndpointBox.Text = server.Address;
        TokenBox.Password = "synthetic";
        RecipientCheck.IsChecked = true;
        StartButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await server.BodyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(busy);
        Pause();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (busy && DateTimeOffset.UtcNow < deadline) await Task.Delay(25);
        Assert.True(!busy && StartButton.IsEnabled, "Пауза должна отменять проверку и освобождать кнопки");
        Assert.True(cancellation == null);
        Assert.True(!recipientVerified && !running && profile.ConsentBinding.Length == 0);
        await OversizeRetryRegression(server);
        // Имитация зависшего файлового ввода: выход не должен ждать busy бесконечно.
        SetBusy(true);
        Closed += (_, _) => completed.TrySetResult();
        Exit();
    }
    internal void DisposeTestWindow()
    {
        cancellation?.Cancel();
        exiting = true;
        timer.Stop();
        CloseUpdateProgress();
        tray.Dispose();
        Close();
    }
    private async Task OversizeRetryRegression(BodyServer server)
    {
        server.HangStatusBody = false;
        server.Collector.MaxFileBytes = 2;
        var root = Path.Combine(stateDirectory, "exports");
        var path = Path.Combine(root, "rphost_1", "26112501.log");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "00:01.000001-0,EXCP,0,Descr=synthetic oversized file\n");
        profile = new ClientProfile { Folder = root, Endpoint = server.Address, Token = "synthetic", SourceId = 1,
            Mode = InitialMode.ModifiedSince, Since = DateTimeOffset.MinValue }.Approve();
        RecipientCheck.IsChecked = true;
        using (var queue = OpenQueue(profile)) queue.BeginObservation(root, profile.Mode, profile.Since);
        await Cycle();
        using (var queue = OpenQueue(profile))
        {
            Assert.Equal(QueueState.Error, queue.All().Single().State);
            ShowQueue(queue.All());
        }
        SelectQueueFileForRetry();
        Assert.True(RetryButton.IsEnabled);
        server.Collector.MaxFileBytes = 100000;
        await Cycle();
        Assert.Equal(0, server.Collector.Registrations);
        SelectQueueFileForRetry();
        await ClickRetryWithAnswer(false);
        using (var queue = OpenQueue(profile)) Assert.Equal(QueueState.Error, queue.All().Single().State);
        File.Delete(path);
        SelectQueueFileForRetry();
        await ClickRetryWithAnswer(true);
        using (var queue = OpenQueue(profile)) Assert.Equal(QueueState.Delivered, queue.All().Single().State);
        Assert.Equal(1, server.Collector.Registrations);
        Assert.Equal(1, server.Collector.Completions);
    }
    private void SelectQueueFileForRetry()
    {
        ErrorsOnly.IsChecked = true;
        QueueGrid.SelectedItem = QueueGrid.Items.Cast<QueueRow>().Single(x => !x.IsFolder);
    }

    private async Task ClickRetryWithAnswer(bool yes)
    {
        var threadId = DialogAnswer.CurrentThreadId();
        var answer = Task.Run(() => DialogAnswer.Click(threadId, yes));
        RetryButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
        await answer;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (busy && DateTimeOffset.UtcNow < deadline) await Task.Delay(25);
        Assert.True(!busy, "Явный повтор должен завершаться");
    }
}

// Ответ только нашему модальному окну в указанном UI-потоке, без глобальных клавиш.
static class DialogAnswer
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
    internal static extern uint CurrentThreadId();
    private delegate bool EnumWindow(nint window, nint parameter);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, EnumWindow callback, nint parameter);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(nint window, System.Text.StringBuilder text, int capacity);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint window, int id);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(nint window, uint message, nint wparam, nint lparam);
    internal static void Click(uint thread, bool yes)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(3))
        {
            var clicked = false;
            EnumThreadWindows(thread, (window, _) =>
            {
                var title = new System.Text.StringBuilder(128);
                GetWindowText(window, title, title.Capacity);
                if (title.ToString() != "Явный повтор") return true;
                var button = GetDlgItem(window, yes ? 6 : 7);
                if (button != 0) clicked = PostMessage(button, 0x00F5, 0, 0);
                return !clicked;
            }, 0);
            if (clicked) return;
            Thread.Sleep(25);
        }
        throw new Exception("Не найден собственный диалог подтверждения повтора");
    }
}
