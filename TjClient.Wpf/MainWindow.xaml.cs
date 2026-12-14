using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using TjClient.Core;
using TjClient.Updates;
using Forms = System.Windows.Forms;

namespace TjClient.Wpf;

public partial class MainWindow : Window
{
    private readonly string stateDirectory;
    private readonly string settingsPath;
    private readonly bool smoke;
    private readonly DiagnosticsLog diagnostics;
    private readonly Func<ClientProfile, CollectorClient> createClient;
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon trayIcon;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private ClientProfile profile = new();
    private bool recipientVerified;
    private CancellationTokenSource? cancellation;
    private bool loading = true, busy, running, exiting;
    private int failures;
    private DateTimeOffset nextCycle;
    private bool updateQuiescing;
    private bool updateDrainFailed;
    private bool startIntentPending;
    private int activeOperations;
    private TaskCompletionSource operationsDrained = CompletedDrain();

    private static TaskCompletionSource CompletedDrain()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    // Leases cover the entire async UI operation, including queue/network disposal.
    // busy alone is not a completion signal: Start/Retry may clear it between awaits.
    private IDisposable? AdmitOperation()
    {
        Dispatcher.VerifyAccess();
        if (updateQuiescing || exiting) return null;
        if (activeOperations++ == 0)
            operationsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return new OperationLease(this);
    }

    private sealed class OperationLease(MainWindow owner) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (--owner.activeOperations == 0) owner.operationsDrained.TrySetResult();
        }
    }

    internal async Task<bool> PrepareForUpdateAsync(TimeSpan timeout, CancellationToken token)
    {
        Dispatcher.VerifyAccess();
        if (updateQuiescing || exiting) return false;
        updateQuiescing = true;
        updateDrainFailed = false;
        timer.Stop();
        SetBusy(busy);
        try
        {
            if (!startIntentPending) cancellation?.Cancel();
            await operationsDrained.Task.WaitAsync(timeout, token);
            if (busy || exiting || updateDrainFailed || startIntentPending || token.IsCancellationRequested) throw new OperationCanceledException();
            return true;
        }
        catch
        {
            ResumeAfterUpdate();
            return false;
        }
    }

    internal void ResumeAfterUpdate()
    {
        Dispatcher.VerifyAccess();
        updateQuiescing = false;
        // Read the current intent, never restore a snapshot over a user pause/revocation.
        running = profile.Running && !startIntentPending;
        if (!exiting) timer.Start();
        SetBusy(busy);
    }

    private void OperationFailed(Exception error, bool pause = false)
    {
        if (updateQuiescing && error is not OperationCanceledException) updateDrainFailed = true;
        if (pause && !updateQuiescing)
        {
            LogPauseReason(error);
            Pause();
        }
        StatusText.Text = Friendly(error);
    }

    private void LogPauseReason(Exception error)
    {
        if (error is TransportException transport)
        {
            var extra = transport.RequestError.HasValue ? $" request={transport.RequestError.Value}" : "";
            if (transport.SocketError.HasValue) extra += $" socket={transport.SocketError.Value}";
            diagnostics.Write($"cycle-pause TransportException status={transport.StatusCode} transient={transport.Transient}{extra}");
            return;
        }
        diagnostics.Write($"cycle-pause {error.GetType().Name} hresult=0x{error.HResult:X8}");
    }

    public MainWindow(string stateDirectory, bool smoke, Func<ClientProfile, CollectorClient>? createClient = null,
        Func<string, IUpdateLifetime, UpdateCoordinator>? createUpdates = null, Func<Task<bool>>? requestUpdateConsent = null)
    {
        this.stateDirectory = stateDirectory;
        this.smoke = smoke;
        diagnostics = new DiagnosticsLog(Path.Combine(stateDirectory, "diagnostics.log"));
        this.createClient = createClient ?? (value => new CollectorClient(value.Endpoint, value.Token, trace: diagnostics.Write));
        settingsPath = Path.Combine(stateDirectory, "settings.dpapi");
        InitializeComponent();
        Title += " - " + typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        SincePicker.ApplyTemplate();
        if (SincePicker.Template.FindName("PART_TextBox", SincePicker) is System.Windows.Controls.Primitives.DatePickerTextBox dateText)
        {
            dateText.HorizontalContentAlignment = HorizontalAlignment.Center;
            dateText.VerticalContentAlignment = VerticalAlignment.Center;
            dateText.TextAlignment = TextAlignment.Center;
            dateText.Padding = new Thickness(0);
        }
        profile = ProtectedStore.Load<ClientProfile>(settingsPath) ?? new() { Endpoint = "https://app.tjcloud.ru" };
        var upgraded = profile.UpgradeInterval();
        if (upgraded != profile) { profile = upgraded; SaveProfile(); }
        FolderBox.Text = profile.Folder;
        RefreshFolderList();
        EndpointBox.Text = profile.Endpoint;
        TokenBox.Password = profile.Token;
        IntervalBox.Text = profile.IntervalSeconds.ToString();
        NewFilesRadio.IsChecked = profile.Mode == InitialMode.NewFiles;
        SinceRadio.IsChecked = profile.Mode == InitialMode.ModifiedSince;
        SincePicker.SelectedDate = profile.Since?.LocalDateTime;
        StartupBox.IsChecked = profile.Startup;
        try { profile.RequireConsent(); RecipientCheck.IsChecked = true; } catch (InvalidOperationException) { }
        FolderBox.TextChanged += (_, _) =>
        {
            if (loading) return;
            profile = profile.ChangeFolder(FolderBox.Text);
            loading = true; NewFilesRadio.IsChecked = true; SincePicker.SelectedDate = null; loading = false;
            InvalidateConsent();
        };
        EndpointBox.TextChanged += (_, _) =>
        {
            if (loading) return;
            profile = profile.ChangeEndpoint(EndpointBox.Text);
            loading = true; TokenBox.Password = ""; loading = false;
            InvalidateConsent();
        };
        TokenBox.PasswordChanged += (_, _) => InvalidateConsent();
        IntervalBox.TextChanged += (_, _) => InvalidateConsent();
        NewFilesRadio.Checked += (_, _) => InvalidateConsent();
        SinceRadio.Checked += (_, _) => InvalidateConsent();
        SincePicker.SelectedDateChanged += (_, _) => InvalidateConsent();
        StartupBox.Click += (_, _) => SetStartup();
        RecipientCheck.Checked += (_, _) => { if (!loading) SetBusy(busy); };
        RecipientCheck.Unchecked += (_, _) => RevokeConsent();
        using (var iconStream = typeof(MainWindow).Assembly.GetManifestResourceStream("TjCloudClient.Branding.Icon")
            ?? throw new InvalidOperationException("Не найдена иконка приложения."))
        {
            Icon = System.Windows.Media.Imaging.BitmapFrame.Create(iconStream,
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            Icon.Freeze();
            iconStream.Position = 0;
            using var sourceIcon = new System.Drawing.Icon(iconStream);
            trayIcon = (System.Drawing.Icon)sourceIcon.Clone();
        }
        tray = new Forms.NotifyIcon { Text = "TJ Cloud Client - на паузе", Icon = trayIcon, Visible = true };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => Dispatcher.Invoke(() => { Show(); WindowState = WindowState.Normal; Activate(); }));
        menu.Items.Add("Пауза", null, (_, _) => Dispatcher.Invoke(Pause));
        menu.Items.Add("Выход", null, async (_, _) => await Dispatcher.InvokeAsync(Exit));
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => { Show(); WindowState = WindowState.Normal; Activate(); };
        Closing += OnClosing;
        Closed += (_, _) => { tray.Dispose(); trayIcon.Dispose(); };
        timer.Tick += async (_, _) => { if (running && !busy && DateTimeOffset.UtcNow >= nextCycle) await Cycle(); };
        timer.Start();
        loading = false;
        SetBusy(false);
        UpdateRecipient();
        ConfigureUpdates(createUpdates, requestUpdateConsent);
        Loaded += async (_, _) =>
        {
            if (smoke) { await Smoke(); return; }
            BeginUpdates();
            if (profile.Running)
            {
                try { profile.RequireConsent(); running = true; await Cycle(); }
                catch { Pause(); StatusText.Text = "Нужно заново проверить параметры и подтвердить передачу."; }
            }
        };
    }

    private void InvalidateConsent()
    {
        if (loading) return;
        recipientVerified = false;
        startIntentPending = false;
        RecipientCheck.IsChecked = false;
        UpdateModeAvailability();
        UpdateRecipient();
        profile = profile with { ConsentBinding = "", Running = false };
    }
    private void UpdateRecipient()
    {
        try
        {
            var endpoint = EndpointPolicy.Parse(EndpointBox.Text.Trim());
            RecipientText.Text = endpoint.AbsoluteUri + (recipientVerified ? " - проверен" : " - не проверен");
        }
        catch (ArgumentException) { RecipientText.Text = "Адрес недопустим. Укажите HTTPS-адрес без логина и параметров в настройках."; }
    }
    private void MarkRecipientVerified()
    {
        recipientVerified = true;
        UpdateRecipient();
        LastContactText.Text = $"Последняя успешная связь: {DateTime.Now:G}";
    }

    private ClientProfile ReadFields()
    {
        if (!int.TryParse(IntervalBox.Text, out var interval) || !ClientProfile.ValidInterval(interval)) throw new InvalidOperationException("Интервал - целое число от 60 до 86 400 секунд.");
        var endpoint = EndpointPolicy.Parse(EndpointBox.Text.Trim());
        if (!Path.IsPathFullyQualified(FolderBox.Text.Trim())) throw new InvalidOperationException("Укажите полный локальный или UNC-путь.");
        return profile with { Folder = Path.GetFullPath(FolderBox.Text.Trim()), Endpoint = endpoint.AbsoluteUri, Token = TokenBox.Password,
            IntervalSeconds = interval, Mode = SinceRadio.IsChecked == true ? InitialMode.ModifiedSince : InitialMode.NewFiles,
            Since = SincePicker.SelectedDate is DateTime date ? new DateTimeOffset(date) : null, Startup = StartupBox.IsChecked == true };
    }
    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выберите папку технологического журнала", Multiselect = false };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }
    private async void StartClick(object sender, RoutedEventArgs e) => await Start(true);
    private async void SendClick(object sender, RoutedEventArgs e)
    {
        if (profile.ConsentBinding.Length != 0) await Cycle(retryQuotaNow: true);
        else await Start(false);
    }
    private Task Start(bool schedule) => Cycle(schedule);

    private async Task Cycle(bool? startSchedule = null, bool retryQuotaNow = false)
    {
        if (busy) return;
        using var operation = AdmitOperation();
        if (operation == null) return;
        SetBusy(true);
        cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        CollectorStatus? verified = null;
        try
        {
            if (RecipientCheck.IsChecked != true) throw new InvalidOperationException("Подтвердите передачу событий выбранному получателю.");
            var active = profile;

            if (startSchedule.HasValue)
            {
                active = ReadFields();
                if (active.Mode == InitialMode.ModifiedSince && active.Since == null)
                    throw new InvalidOperationException("Выберите дату начала.");
                JournalFolder.Validate(active.Folders);
                recipientVerified = false;
                UpdateRecipient();
                StatusText.Text = "Подключаюсь к получателю...";
                startIntentPending = true;
                using var api = createClient(active);
                verified = await api.Status(ct);
                ct.ThrowIfCancellationRequested();
                if (verified.ProtocolVersion != 1 || verified.SourceId <= 0 || verified.ChunkBytes is < 1 or > 4194304 || verified.MaxFileBytes <= 0)
                    throw new InvalidOperationException("Несовместимый протокол сервера.");
                if (active.ConsentBinding.Length != 0 && active.SourceId != verified.SourceId)
                {
                    InvalidateConsent();
                    throw new InvalidOperationException("Источник у получателя изменился. Подтвердите передачу заново.");
                }
                active = (active with { SourceId = verified.SourceId, SourceName = verified.SourceName, Running = false }).Approve();
                SaveProfile(active);
                profile = active;
                MarkRecipientVerified();
            }
            active.RequireConsent();
            StatusText.Text = "Начинаю обход папок...";
            string?[] folderErrors;
            bool quotaExceeded;
            try { (folderErrors, quotaExceeded) = await DeliverFolders(active, ct, verified, scheduled: !startSchedule.HasValue && running, retryQuotaNow: retryQuotaNow); }
            catch (TransportException error) when (error.Transient && verified != null)
            {
                // Позиции чтения уже сохранены. Плановый запуск продолжит передачу после восстановления связи.
                CommitSchedule();
                throw;
            }
            CommitSchedule();
            if (folderErrors.Any(error => error != null))
            {
                if (updateQuiescing) updateDrainFailed = true;
                StatusText.Text = string.Join(Environment.NewLine, folderErrors.Where(error => error != null));
                return;
            }
            failures = 0;
            StatusText.Text = quotaExceeded
                ? (running
                    ? "Сервер не принимает журналы: исчерпана квота приёма. Наблюдение включено, клиент повторит отправку примерно через час."
                    : "Сервер не принимает журналы: исчерпана квота приёма. Включите наблюдение или нажмите «Отправить сейчас» позже.")
                : (running
                    ? "Наблюдение включено. После импорта порция исчезнет из очереди."
                    : "Отправка сейчас завершена. Периодическое наблюдение на паузе.");
        }
        catch (OperationCanceledException) { startIntentPending = false; StatusText.Text = "На паузе. Подтверждённые смещения сохранены."; }
        catch (TransportException error) when (error.Transient)
        {
            if (updateQuiescing) updateDrainFailed = true;
            startIntentPending = false;
            failures++;
            StatusText.Text = error.Message + " Повтор с ограниченной задержкой.";
        }
        catch (Exception error)
        {
            if (verified == null || error is TransportException) startIntentPending = false;
            if (error is TransportException or InvalidDataException) { recipientVerified = false; UpdateRecipient(); }
            OperationFailed(error, pause: !startSchedule.HasValue);
        }
        finally
        {
            cancellation.Dispose(); cancellation = null;
            nextCycle = DateTimeOffset.UtcNow.AddSeconds(Math.Max(profile.IntervalSeconds, failures == 0 ? 0 : Math.Min(900, 5 * Math.Pow(2, Math.Min(failures - 1, 8)))));
            SetBusy(false);
        }

        void CommitSchedule()
        {
            ct.ThrowIfCancellationRequested();
            if (!startSchedule.HasValue) return;
            var confirmed = profile with { Running = startSchedule.Value };
            SaveProfile(confirmed);
            profile = confirmed;
            running = confirmed.Running;
            startIntentPending = false;
        }
    }
    private void RevokeConsent()
    {
        if (loading) return;
        profile = profile with { ConsentBinding = "" };
        Pause();
    }
    private void PauseClick(object sender, RoutedEventArgs e) => Pause();
    private void Pause()
    {
        running = false; cancellation?.Cancel();
        profile = profile with { Running = false };
        if (!loading) SaveProfile();
        startIntentPending = false;
        StatusText.Text = "На паузе. Подтверждённые смещения сохранены.";
        if (!busy) SetBusy(false);
    }
    private void OpenClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(new Uri(EndpointPolicy.Parse(EndpointBox.Text.Trim()), "/import").AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { StatusText.Text = Friendly(error); }
    }
    private void MoreClick(object sender, RoutedEventArgs e)
    {
        MoreButton.ContextMenu.PlacementTarget = MoreButton;
        MoreButton.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        MoreButton.ContextMenu.IsOpen = true;
    }
    private async void RetryClick(object sender, RoutedEventArgs e)
    {
        if (busy || running || QueueGrid.SelectedItem is not QueueRow { IsFolder: false } row) return;
        using var operation = AdmitOperation();
        if (operation == null) return;
        try
        {
            profile.RequireConsent();
            var selectedFolder = profile.Folders.Single(f => f.Path == (row.Root ?? profile.Folder));
            using (var queue = OpenQueue(profile with { Folder = selectedFolder.Path }))
            {
                var item = queue.All().Single(x => x.UploadPath == row.Key);
                if (item.State is not (QueueState.Expired or QueueState.Error or QueueState.ImportStatusUnavailable or QueueState.QuotaExceeded)) throw new InvalidOperationException("Выберите истёкшую передачу, ошибку, отказ по квоте или файл с недоступным статусом импорта.");
                var accepted = item.JobId != null || item.State == QueueState.ImportStatusUnavailable;
                if (accepted && item.UploadId == null)
                    throw new InvalidOperationException($"Файл принят. Проверьте задание {item.DisplayNumber} на сайте.");
                var question = accepted ? "Проверить статус импорта принятого файла?"
                    : "Повторить выбранную передачу с прежней идентичностью файла? Истёкшая передача будет зарегистрирована заново.";
                if (MessageBox.Show(this, question, "Явный повтор", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
                if (updateQuiescing || exiting) return;
                var registerAgain = !accepted && item.State == QueueState.Expired;
                if (!item.IsArchive && item.RangeStart == null && !accepted && (item.UploadId == null || registerAgain))
                {
                    SetBusy(true);
                    cancellation = new CancellationTokenSource();
                    var ct = cancellation.Token;
                    var folder = selectedFolder.Path;
                    try
                    {
                        await Task.Run(() =>
                        {
                            using var access = FolderAccess.Open(selectedFolder);
                            access.Read(() =>
                            {
                                using var locked = new LockedLog(folder, item.File);
                                if (item.Hash.Length != 0 && locked.Hash() != item.Hash) throw new FileChangedException();
                                locked.Verify();
                            });
                        }, ct);
                        ct.ThrowIfCancellationRequested();
                    }
                    finally { cancellation.Dispose(); cancellation = null; SetBusy(false); }
                }
                queue.Save(item with { State = item.JobId != null ? QueueState.Delivered : accepted ? QueueState.AwaitingImport : QueueState.Pending, UploadId = registerAgain ? null : item.UploadId,
                    Offset = registerAgain ? 0 : item.Offset, Attempts = 0, NextAttemptTicks = 0, Error = "" });
            }
            await Cycle();
        }
        catch (Exception error) { OperationFailed(error); }
    }
    private QueueStore OpenQueue(ClientProfile value) => new(Path.Combine(stateDirectory, value.QueueKey + ".db"));
    private void SaveProfile(ClientProfile? value = null) { if (!smoke) ProtectedStore.Save(settingsPath, value ?? profile); }
    private void UpdateModeAvailability()
    {
        ModePanel.IsEnabled = !busy && !running && !updateQuiescing;
        SincePicker.IsEnabled = ModePanel.IsEnabled && SinceRadio.IsChecked == true;
        ModeCaption.Text = SinceRadio.IsChecked == true ? "Существующие по дате изменения" : "Только новые события";
    }
    private void SetBusy(bool value)
    {
        busy = value;
        SourceSettings.IsEnabled = TransferSettings.IsEnabled = !value && !running && !updateQuiescing;
        UpdateModeAvailability();
        StartButton.IsEnabled = !value && !running && !updateQuiescing && RecipientCheck.IsChecked == true;
        StartButton.Visibility = value || running ? Visibility.Collapsed : Visibility.Visible;
        PauseButton.Visibility = value || running ? Visibility.Visible : Visibility.Collapsed;
        SendButton.IsEnabled = !value && !updateQuiescing;
        UpdateRetryButton();
        tray.Text = running ? "TJ Cloud Client - наблюдение" : "TJ Cloud Client - на паузе";
    }
    private void ShowQueue(IReadOnlyList<QueueItem> items)
    {
        DisplayRows(RowsForFolder(items, profile.Folder, false));
    }

    private static string StateName(QueueState state) => state switch
    {
        QueueState.Baseline => "Существовал до наблюдения", QueueState.Pending => "Ожидает отправки", QueueState.Uploading => "Передаётся", QueueState.Retry => "Ожидает повтора",
        QueueState.QuotaExceeded => "Квота сервера - повтор",
        QueueState.AwaitingImport => "Принят, ждёт обработки", QueueState.Delivered => "Получено сервером", QueueState.Importing => "Импортируется", QueueState.Imported => "Импортировано", QueueState.ImportFailed => "Ошибка импорта",
        QueueState.ImportStatusUnavailable => "Принято - статус импорта недоступен",
        QueueState.Expired => "Истекла - нужен повтор", QueueState.Conflict => "Конфликт - остановлено", _ => "Ошибка файла"
    };
    private static string Friendly(Exception error) => error switch
    {
        TransportException or FileChangedException or QueueFullException or InvalidOperationException or ArgumentException => error.Message,
        UnauthorizedAccessException => "Нет доступа. Проверьте учётную запись и права на чтение папки.",
        IOException => "Ошибка чтения папки, файл занят, изменён или путь содержит ссылку. Передача остановлена.",
        _ => "Операция остановлена. Проверьте параметры, доступ к папке и состояние сервера. Секреты в диагностику не записываются."
    };
    private void SetStartup()
    {
        if (loading || smoke) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (StartupBox.IsChecked == true) key.SetValue("TJCloudClient", "\"" + Environment.ProcessPath + "\"");
            else key.DeleteValue("TJCloudClient", false);
            var actual = key.GetValue("TJCloudClient") as string;
            if ((actual != null) != (StartupBox.IsChecked == true)) throw new IOException();
            profile = profile with { Startup = StartupBox.IsChecked == true };
            SaveProfile();
        }
        catch { StartupBox.IsChecked = profile.Startup; StatusText.Text = "Не удалось изменить автозапуск текущего пользователя."; }
    }
    private void OnClosing(object? sender, CancelEventArgs e) { if (!exiting) { e.Cancel = true; Hide(); } }
    private async void Exit()
    {
        exiting = true;
        await DisposeUpdatesAsync();
        Pause();
        var wait = Stopwatch.StartNew();
        while (busy && wait.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(50);
        exiting = true; timer.Stop(); CloseUpdateProgress(); Close(); Application.Current.Shutdown();
    }
    private async Task Smoke()
    {
        await Task.Delay(500);
        var ok = TokenBox is System.Windows.Controls.PasswordBox && NewFilesRadio.IsChecked == true && StartupBox.IsChecked == false && !StartButton.IsEnabled;
        await Start(true);
        ok &= !running && StatusText.Text.Contains("Подтвердите");
        loading = false;
        EndpointBox.Text = "https://localhost";
        TokenBox.Password = "synthetic";
        EndpointBox.Text = "https://other.example";
        ok &= TokenBox.Password.Length == 0 && RecipientCheck.IsChecked == false;
        profile = new ClientProfile { Folder = @"C:\synthetic", Endpoint = "https://localhost", Token = "synthetic", SourceId = 1 }.Approve();
        RecipientCheck.IsChecked = true;
        RecipientCheck.IsChecked = false;
        ok &= profile.ConsentBinding.Length == 0;
        RecipientCheck.IsChecked = true;
        FolderBox.Text = @"C:\synthetic";
        ok &= RecipientCheck.IsChecked == false;
        var mode = UpdateProduction.IsInstalledCopy() ? "installed" : "portable";
        File.WriteAllText(Path.Combine(stateDirectory, "window-smoke.txt"), ok ? $"PASS masked-token default-new startup-off origin-clears-token folder-clears-consent consent-revoked mode={mode}" : "FAIL");
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(this);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using (var image = File.Create(Path.Combine(stateDirectory, "window-smoke.png"))) encoder.Save(image);
        await Task.Delay(3000);
        exiting = true; timer.Stop(); Close(); Application.Current.Shutdown(ok ? 0 : 1);
    }
}

public sealed record QueueRow(string Path, string State, long Offset, long Size, string Job, string Error)
{
    public string? Root { get; init; }
    public string Key { get; init; } = Path;
    public long? RangeStart { get; init; }
    public QueueState Code { get; init; }
    public bool ShowRoot { get; init; }
    public bool HasError { get; init; }
    public long NextAttemptTicks { get; init; }
    public int ArchiveFileCount { get; init; }
    public long UncompressedBytes { get; init; }
    public string? ArchiveSummary { get; init; }
    public int? FolderCount { get; init; }
    public bool IsFolder => FolderCount.HasValue;
    public bool Expanded { get; init; }
    public int Depth { get; init; }
    public Thickness Indent => new(8 + 17 * Depth, 0, 8, 0);
    public string Marker => IsFolder ? (Expanded ? "▾" : "▸") : "";
    public string Name => Path.Length == 0 ? Root ?? "" : System.IO.Path.GetFileName(Path);
    public string CountLabel => IsFolder ? $"файлов: {FolderCount:N0}" : ArchiveFileCount > 0 ? $"файлов: {ArchiveFileCount:N0}" : RangeStart is long start ? $"[{start}, {start + Size})" : "";
    public string FullPath => ArchiveFileCount > 0 ? $"{Root ?? ""} - архив из {ArchiveFileCount:N0} файлов ({UncompressedBytes:N0} Б без сжатия)" : System.IO.Path.Combine(Root ?? "", Path.Replace('/', '\\'));
    public string Progress
    {
        get
        {
            var (divisor, unit) = Math.Max(Offset, Size) switch
            {
                >= 1073741824 when !IsFolder || Size >= 10L * 1073741824 => (1073741824d, "ГиБ"),
                >= 1048576 => (1048576d, "МиБ"),
                >= 1024 => (1024d, "КиБ"),
                _ => (1d, "Б")
            };
            string Format(long value) => value > 0 && value / divisor < 0.1 ? "<0,1" : (value / divisor).ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
            return $"{Format(Offset)} / {Format(Size)} {unit}";
        }
    }
    public string Details => FullPath
        + (RangeStart is long start ? $"\nДиапазон байт: [{start}, {start + Size})" : "")
        + $"\nПередано: {Offset:N0} / {Size:N0} Б"
        + (string.IsNullOrEmpty(ArchiveSummary) ? "" : "\nФайлы:\n" + ArchiveSummary)
        + (Job.Length == 0 ? "" : "\nЗадание: " + Job)
        + (Code == QueueState.QuotaExceeded && NextAttemptTicks > 0
            ? $"\nСледующая попытка: {new DateTimeOffset(NextAttemptTicks, TimeSpan.Zero).ToLocalTime():HH:mm}"
            : "")
        + (Error.Length == 0 ? "" : "\n" + Error);
}
