using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using TjClient.Updates;

namespace TjClient.Wpf;

public partial class MainWindow : IUpdateLifetime
{
    private UpdateCoordinator? updates;
    private Func<Task<bool>>? updateConsentPrompt;
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(24) };
    private Task updateWork = Task.CompletedTask;
    private Task updatePreferenceWork = Task.CompletedTask;
    private bool updatesStarted;
    private bool updateRevokeNotSaved;
    private UpdateProgress? updateProgress;
    private bool updateProgressShown;
    private UpdateStage? lastUpdateStage;
    private string? lastUpdateDetail;

    private void ConfigureUpdates(Func<string, IUpdateLifetime, UpdateCoordinator>? factory, Func<Task<bool>>? prompt)
    {
        updates = smoke ? null : factory?.Invoke(stateDirectory, this);
        updateConsentPrompt = prompt ?? (() => Task.FromResult(MessageBox.Show(this,
            "Разрешить автоматические обновления клиента?\n\nПодписанные пакеты загружаются из GitHub. Перед установкой клиент безопасно остановит передачу и перезапустится, сохранив профиль и очередь. Это отдельное согласие, оно не разрешает отправку журналов. Отключить можно в настройках.",
            "Обновления TJ Cloud Client", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes));
        AutoUpdateBox.IsEnabled = UpdateButton.IsEnabled = updates != null;
        if (!smoke && updates == null)
        {
            AutoUpdateBox.Content = "Portable-версия обновляется вручную";
            AutoUpdateBox.ToolTip = "Закройте клиент и распакуйте ZIP новой версии.";
        }
        AutoUpdateBox.IsChecked = updates?.Consent == true;
        AutoUpdateBox.Click += (_, _) => updatePreferenceWork = ChangeUpdateConsentAsync();
        updateTimer.Tick += (_, _) => QueueUpdateCheck(false);
        Closed += (_, _) => { updateTimer.Stop(); CloseUpdateProgress(); updatePreferenceWork = DisposeUpdatesAsync(); };
    }
    private void BeginUpdates()
    {
        if (updates == null || updatesStarted) return;
        updatesStarted = true;
        updateWork = InitializeUpdatesAsync();
    }
    private async Task InitializeUpdatesAsync()
    {
        try
        {
            await updates!.InitializeAsync(updateConsentPrompt!);
            AutoUpdateBox.IsChecked = updates.Consent == true;
            updateTimer.Start();
            if (updates.Consent == true) await CheckUpdatesAsync(false);
        }
        catch { SetUpdateStatus("Не удалось сохранить настройку обновлений. Автопроверка не запущена."); }
    }
    private async Task ChangeUpdateConsentAsync()
    {
        if (updates == null) return;
        try
        {
            await updates.SetConsentAsync(AutoUpdateBox.IsChecked == true);
            updateRevokeNotSaved = false;
            if (updates.Consent == true) QueueUpdateCheck(false);
            else SetUpdateStatus("Автоматические обновления отключены.");
        }
        catch
        {
            updateRevokeNotSaved = updates.Consent == false;
            SetUpdateStatus("Не удалось сохранить настройку обновлений.");
        }
        AutoUpdateBox.IsChecked = updates.Consent == true;
    }
    private void UpdateClick(object sender, RoutedEventArgs e) => QueueUpdateCheck(true);
    private void QueueUpdateCheck(bool manual)
    {
        if (updates == null || exiting) return;
        if (updates.Consent != true)
        {
            if (manual) SetUpdateStatus("Разрешите обновления в настройках. Без согласия запросы не отправляются.");
            return;
        }
        if (!updateWork.IsCompleted)
        {
            if (manual) SetUpdateStatus("Проверка или загрузка обновления уже выполняется.");
            return;
        }
        updateWork = CheckUpdatesAsync(manual);
    }
    private async Task CheckUpdatesAsync(bool manual)
    {
        try
        {
            updateProgressShown = false;
            lastUpdateStage = null;
            lastUpdateDetail = null;
            if (manual) SetUpdateStatus("Проверка обновлений...");
            var result = await updates!.CheckAsync();
            if (exiting) return;
            var shown = updateProgressShown;
            var stage = lastUpdateStage;
            var detail = lastUpdateDetail;
            SetUpdateStatus(result switch
            {
                UpdateOutcome.UpToDate when manual => "Установлена актуальная версия клиента.",
                UpdateOutcome.Failed when shown && !string.IsNullOrWhiteSpace(detail) => detail!,
                UpdateOutcome.Failed when manual || shown => "Не удалось проверить обновление или его подпись. Установка не начата.",
                UpdateOutcome.Postponed when stage == UpdateStage.Declined && !string.IsNullOrWhiteSpace(detail) => detail!,
                UpdateOutcome.Postponed when stage == UpdateStage.Declined => "Запрос прав администратора отменён. Установка не выполнена.",
                UpdateOutcome.Postponed => "Обновление отложено. Чтобы вернуться к нему, выберите «Ещё» и «Проверить обновления».",
                UpdateOutcome.Deferred when stage == UpdateStage.RebootRequired && !string.IsNullOrWhiteSpace(detail) => detail!,
                UpdateOutcome.Deferred => "Обновление отложено: клиент пока нельзя безопасно перезапустить.",
                UpdateOutcome.Cancelled when manual || shown => "Обновление отменено.",
                UpdateOutcome.InstallerLaunched => "Запущен установщик обновления. Ожидается перезапуск.",
                _ => ""
            });
        }
        catch
        {
            if (manual || updateProgressShown)
                SetUpdateStatus("Не удалось проверить обновления. Установка не начата.");
        }
    }
    private void SetUpdateStatus(string message)
    {
        if (updateRevokeNotSaved)
            message = "Не удалось сохранить настройку. Отключение обновлений действует только до перезапуска клиента.";
        UpdateStatusText.Text = message;
        UpdateStatusText.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    private async Task DisposeUpdatesAsync()
    {
        try { if (updates != null) await updates.DisposeAsync(); }
        catch { /* Shutdown must not turn an updater cleanup error into a process crash. */ }
    }
    private void CloseUpdateProgress()
    {
        var dialog = updateProgress;
        updateProgress = null;
        dialog?.ForceClose();
    }
    private void ApplyUpdateProgress(UpdateProgressInfo progress)
    {
        if (exiting) return;
        updateProgressShown = true;
        lastUpdateStage = progress.Stage;
        lastUpdateDetail = progress.Detail;
        if (updateProgress == null)
        {
            var dialog = new UpdateProgress(progress.InstalledVersion, progress.AvailableVersion, () => exiting)
            {
                Icon = Icon,
                ShowActivated = ShowActivated
            };
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                dialog.Owner = this;
                dialog.ShowInTaskbar = false;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                dialog.ShowInTaskbar = true;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            dialog.Closed += (_, _) => { if (ReferenceEquals(updateProgress, dialog)) updateProgress = null; };
            updateProgress = dialog;
            dialog.Apply(progress);
            dialog.Show();
        }
        else
        {
            updateProgress.Apply(progress);
            if (!updateProgress.IsVisible) updateProgress.Show();
        }
        SetUpdateStatus(UpdateProgress.FormatSummary(progress));
    }
    void IUpdateLifetime.ReportProgress(UpdateProgressInfo progress)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (Dispatcher.CheckAccess()) ApplyUpdateProgress(progress);
        else _ = Dispatcher.InvokeAsync(() => ApplyUpdateProgress(progress), DispatcherPriority.Normal);
    }
    Task<bool> IUpdateLifetime.ConfirmAsync(string installed, string available, CancellationToken token) =>
        Dispatcher.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (exiting) return false;
            var dialog = new UpdateOffer(installed, available) { Icon = Icon };
            if (IsVisible && WindowState != WindowState.Minimized)
            {
                dialog.Owner = this;
                dialog.ShowInTaskbar = false;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            using var registration = token.Register(() => Dispatcher.InvokeAsync(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            }));
            return dialog.ShowDialog() == true;
        }).Task;

    Task<bool> IUpdateLifetime.PrepareAsync(CancellationToken token) => Dispatcher.InvokeAsync(async () =>
    {
        SetUpdateStatus("Обновление загружено. Безопасная остановка передачи...");
        return await PrepareForUpdateAsync(TimeSpan.FromSeconds(30), token);
    }).Task.Unwrap();
    Task IUpdateLifetime.ResumeAsync() => Dispatcher.InvokeAsync(() => ResumeAfterUpdate()).Task;
    Task IUpdateLifetime.LaunchAsync(Action launch, CancellationToken token) => Dispatcher.InvokeAsync(() =>
    {
        VerifyUpdateExit(token);
        launch();
    }).Task;
    private void VerifyUpdateExit(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!updateQuiescing || busy || activeOperations != 0 || exiting || startIntentPending)
            throw new InvalidOperationException("Выход для обновления не разрешён.");
    }
    Task IUpdateLifetime.CloseAsync() => ((IUpdateLifetime)this).CloseAsync(() => { }, CancellationToken.None);
    Task IUpdateLifetime.CloseAsync(Action commit, CancellationToken token) => Dispatcher.InvokeAsync(() =>
    {
        VerifyUpdateExit(token);
        commit();
        exiting = true;
        timer.Stop();
        updateTimer.Stop();
        CloseUpdateProgress();
        Close();
        Application.Current?.Shutdown();
    }).Task;
}
