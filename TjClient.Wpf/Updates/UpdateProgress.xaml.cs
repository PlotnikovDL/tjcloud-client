using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TjClient.Updates;

namespace TjClient.Wpf;

public partial class UpdateProgress : Window
{
    private static readonly Brush PrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x2B, 0x49)));
    private static readonly Brush MutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x56, 0x65, 0x7B)));
    private static readonly Brush PendingBadgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xED, 0xF1, 0xF7)));
    private static readonly Brush ActiveBadgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x24, 0x59, 0xB5)));
    private static readonly Brush DoneBadgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x1F, 0x6E, 0x43)));
    private static readonly Brush ErrorBadgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x97, 0x39, 0x22)));
    private static readonly Brush WhiteBrush = Brushes.White;

    private readonly Func<bool> isOwnerExiting;
    private bool canClose;
    private bool forceClose;
    private int lastActiveStep = 1;

    public UpdateStage CurrentStage { get; private set; } = UpdateStage.Downloading;

    public UpdateProgress(string installed, string available, Func<bool>? isOwnerExiting = null)
    {
        this.isOwnerExiting = isOwnerExiting ?? (() => false);
        InitializeComponent();
        InstalledVersion.Text = installed;
        AvailableVersion.Text = available;
        Closing += OnClosing;
    }

    public void Apply(UpdateProgressInfo progress)
    {
        CurrentStage = progress.Stage;
        InstalledVersion.Text = progress.InstalledVersion;
        AvailableVersion.Text = progress.AvailableVersion;

        var terminal = progress.Stage is UpdateStage.Declined or UpdateStage.RebootRequired or UpdateStage.Failed;
        canClose = terminal;

        switch (progress.Stage)
        {
            case UpdateStage.Downloading:
                lastActiveStep = 1;
                HeadingText.Text = "Обновление клиента";
                ApplyStepState(1, StepVisual.Active);
                ApplyStepState(2, StepVisual.Pending);
                ApplyStepState(3, StepVisual.Pending);
                ShowActiveProgress(
                    determinate: progress.TotalBytes > 0,
                    percent: progress.TotalBytes > 0 ? Math.Clamp(progress.BytesReceived * 100d / progress.TotalBytes, 0d, 100d) : 0d,
                    detail: FormatDownloadDetail(progress.BytesReceived, progress.TotalBytes),
                    hint: "Клиент проверяет цифровую подпись пакета перед установкой. Настройки и очередь файлов сохранятся.");
                break;

            case UpdateStage.Verifying:
                lastActiveStep = 1;
                HeadingText.Text = "Обновление клиента";
                ApplyStepState(1, StepVisual.Active);
                ApplyStepState(2, StepVisual.Pending);
                ApplyStepState(3, StepVisual.Pending);
                ShowActiveProgress(
                    determinate: true,
                    percent: 100d,
                    detail: "Проверка цифровой подписи загруженного пакета...",
                    hint: "После проверки клиент остановит передачу и запустит установщик.");
                break;

            case UpdateStage.StoppingTransfer:
                lastActiveStep = 2;
                HeadingText.Text = "Обновление клиента";
                ApplyStepState(1, StepVisual.Done);
                ApplyStepState(2, StepVisual.Active);
                ApplyStepState(3, StepVisual.Pending);
                ShowActiveProgress(
                    determinate: false,
                    percent: 0d,
                    detail: "Безопасная остановка передачи журналов...",
                    hint: "Подтверждённые смещения и очередь файлов сохранятся.");
                break;

            case UpdateStage.StartingInstaller:
                lastActiveStep = 2;
                HeadingText.Text = "Обновление клиента";
                ApplyStepState(1, StepVisual.Done);
                ApplyStepState(2, StepVisual.Active);
                ApplyStepState(3, StepVisual.Pending);
                ShowActiveProgress(
                    determinate: false,
                    percent: 0d,
                    detail: "Запуск установщика. Подтвердите запрос прав администратора в Windows.",
                    hint: "После подтверждения откроется окно установки новой версии.");
                break;

            case UpdateStage.Installing:
                lastActiveStep = 2;
                HeadingText.Text = "Обновление клиента";
                ApplyStepState(1, StepVisual.Done);
                ApplyStepState(2, StepVisual.Active);
                ApplyStepState(3, StepVisual.Pending);
                ShowActiveProgress(
                    determinate: false,
                    percent: 0d,
                    detail: "Переход к установщику новой версии...",
                    hint: "Старое окно сейчас закроется. После установки TJCloud Client откроется автоматически.");
                break;

            case UpdateStage.Declined:
                var declinedStep = Math.Max(lastActiveStep, 2);
                HeadingText.Text = "Обновление отложено";
                ApplyTerminalSteps(declinedStep);
                ShowTerminalResult(
                    "Установка отменена",
                    string.IsNullOrWhiteSpace(progress.Detail)
                        ? "Запрос прав администратора отменён. Клиент продолжает работу в прежней версии."
                        : progress.Detail!);
                break;

            case UpdateStage.RebootRequired:
                var rebootStep = Math.Max(lastActiveStep, 2);
                HeadingText.Text = "Требуется перезагрузка Windows";
                ApplyTerminalSteps(rebootStep);
                ShowTerminalResult(
                    "Установка отложена до перезагрузки",
                    string.IsNullOrWhiteSpace(progress.Detail)
                        ? "Перезагрузите компьютер в удобное время и повторите обновление. Автоматическая перезагрузка не выполняется."
                        : progress.Detail!);
                break;

            case UpdateStage.Failed:
                HeadingText.Text = "Не удалось обновить клиент";
                ApplyTerminalSteps(lastActiveStep);
                ShowTerminalResult(
                    "Установка не выполнена",
                    string.IsNullOrWhiteSpace(progress.Detail)
                        ? "Не удалось выполнить обновление. Клиент продолжает работу в прежней версии."
                        : progress.Detail!);
                break;
        }
    }

    public void ForceClose()
    {
        forceClose = true;
        if (IsLoaded) Close();
    }

    internal static string FormatSummary(UpdateProgressInfo progress) => progress.Stage switch
    {
        UpdateStage.Downloading when progress.TotalBytes > 0 =>
            $"Скачивание обновления {progress.AvailableVersion}: {Math.Clamp((int)(progress.BytesReceived * 100L / progress.TotalBytes), 0, 100)}%.",
        UpdateStage.Downloading => $"Скачивание обновления {progress.AvailableVersion}...",
        UpdateStage.Verifying => $"Проверка подписи обновления {progress.AvailableVersion}...",
        UpdateStage.StoppingTransfer => $"Остановка передачи журналов перед установкой {progress.AvailableVersion}...",
        UpdateStage.StartingInstaller => $"Запуск установщика {progress.AvailableVersion}. Подтвердите запрос прав администратора в Windows.",
        UpdateStage.Installing => $"Запущен установщик обновления {progress.AvailableVersion}. Клиент закроется и откроется после установки.",
        UpdateStage.Declined => string.IsNullOrWhiteSpace(progress.Detail)
            ? "Запрос прав администратора отменён. Установка не выполнена."
            : progress.Detail!,
        UpdateStage.RebootRequired => string.IsNullOrWhiteSpace(progress.Detail)
            ? "Требуется перезагрузка Windows для завершения замены файлов. Автоматическая перезагрузка не выполняется."
            : progress.Detail!,
        UpdateStage.Failed => string.IsNullOrWhiteSpace(progress.Detail)
            ? "Не удалось выполнить обновление. Установка не начата."
            : progress.Detail!,
        _ => ""
    };

    private void ShowActiveProgress(bool determinate, double percent, string detail, string hint)
    {
        ProgressPanel.Visibility = Visibility.Visible;
        ResultBanner.Visibility = Visibility.Collapsed;
        FooterPanel.Visibility = Visibility.Collapsed;
        ProgressIndicator.IsIndeterminate = !determinate;
        if (determinate) ProgressIndicator.Value = percent;
        StageDetailText.Text = detail;
        HintText.Text = hint;
    }

    private void ShowTerminalResult(string title, string detail)
    {
        ProgressPanel.Visibility = Visibility.Collapsed;
        ResultBanner.Visibility = Visibility.Visible;
        FooterPanel.Visibility = Visibility.Visible;
        ResultTitleText.Text = title;
        ResultDetailText.Text = detail;
        if (ShowActivated && IsVisible) Activate();
        CloseButton.Focus();
    }

    private void ApplyTerminalSteps(int failedStep)
    {
        for (var step = 1; step <= 3; step++)
            ApplyStepState(step, step < failedStep ? StepVisual.Done : step == failedStep ? StepVisual.Error : StepVisual.Pending);
    }

    private void ApplyStepState(int step, StepVisual visual)
    {
        var (badge, glyph, label, number) = step switch
        {
            1 => (DownloadBadge, DownloadGlyph, DownloadLabel, "1"),
            2 => (InstallBadge, InstallGlyph, InstallLabel, "2"),
            _ => (LaunchBadge, LaunchGlyph, LaunchLabel, "3")
        };
        switch (visual)
        {
            case StepVisual.Pending:
                badge.Background = PendingBadgeBrush;
                glyph.Foreground = MutedBrush;
                glyph.Text = number;
                label.Foreground = MutedBrush;
                label.FontWeight = FontWeights.Normal;
                break;
            case StepVisual.Active:
                badge.Background = ActiveBadgeBrush;
                glyph.Foreground = WhiteBrush;
                glyph.Text = number;
                label.Foreground = PrimaryBrush;
                label.FontWeight = FontWeights.SemiBold;
                break;
            case StepVisual.Done:
                badge.Background = DoneBadgeBrush;
                glyph.Foreground = WhiteBrush;
                glyph.Text = "\u2713";
                label.Foreground = PrimaryBrush;
                label.FontWeight = FontWeights.Normal;
                break;
            case StepVisual.Error:
                badge.Background = ErrorBadgeBrush;
                glyph.Foreground = WhiteBrush;
                glyph.Text = "!";
                label.Foreground = ErrorBadgeBrush;
                label.FontWeight = FontWeights.SemiBold;
                break;
        }
    }

    private static string FormatDownloadDetail(long received, long total)
    {
        if (total <= 0) return "Скачивание пакета обновления...";
        var clamped = Math.Clamp(received, 0, total);
        var percent = (int)Math.Clamp(clamped * 100L / total, 0, 100);
        var (divisor, unit) = total switch
        {
            >= 1048576 => (1048576d, "МиБ"),
            >= 1024 => (1024d, "КиБ"),
            _ => (1d, "Б")
        };
        var culture = CultureInfo.GetCultureInfo("ru-RU");
        string Format(long value) => (value / divisor).ToString(divisor == 1d ? "0" : "0.#", culture);
        return $"Скачивание пакета: {Format(clamped)} / {Format(total)} {unit} ({percent}%)";
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!canClose && !forceClose && !isOwnerExiting()) e.Cancel = true;
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private static Brush Freeze(SolidColorBrush brush) { brush.Freeze(); return brush; }

    private enum StepVisual { Pending, Active, Done, Error }
}
