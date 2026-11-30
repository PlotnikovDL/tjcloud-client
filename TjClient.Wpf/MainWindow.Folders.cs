using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using TjClient.Core;

namespace TjClient.Wpf;

public partial class MainWindow
{
    private void RefreshFolderList()
    {
        bool configured = profile.ConfiguredFolders != null;
        FolderList.ItemsSource = profile.Folders;
        FolderList.SelectedIndex = 0;
        FolderList.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        FolderBox.Visibility = BrowseButton.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        RecipientCheck.Content = profile.Folders.Count > 1
            ? $"Разрешаю передавать события из выбранных папок ({profile.Folders.Count}) указанному получателю"
            : "Разрешаю передавать события из этой папки указанному получателю";
    }

    private void AddFolder(object sender, RoutedEventArgs e) => ConfigureFolder(add: true);
    private void EditFolder(object sender, RoutedEventArgs e) => ConfigureFolder(add: false);

    private void ConfigureFolder(bool add)
    {
        if (busy || running || updateQuiescing) return;
        using var operation = AdmitOperation();
        if (operation == null) return;
        var folders = profile.Folders.Where(f => !string.IsNullOrWhiteSpace(f.Path)).ToList();
        var index = add || folders.Count == 0 ? -1 : Math.Max(0, FolderList.SelectedIndex);
        var editor = new FolderEditor(index < 0 ? null : folders[index]) { Owner = this };
        if (editor.ShowDialog() != true || updateQuiescing || exiting) return;
        try
        {
            if (editor.Result == null) folders.RemoveAt(index);
            else if (index < 0) folders.Add(editor.Result);
            else folders[index] = editor.Result;
            var changed = profile.WithFolders(folders);
            SaveProfile(changed);
            profile = changed;
            loading = true;
            FolderBox.Text = profile.Folder;
            RefreshFolderList();
            loading = false;
            InvalidateConsent();
            QueueGrid.ItemsSource = null;
            TotalText.Text = "всего 0";
            StatusText.Text = folders.Count == 0 ? "Добавьте папку технологического журнала." : "Подтвердите передачу из выбранных папок и нажмите «Запустить».";
        }
        catch (Exception error) { OperationFailed(error); }
    }

    private async Task<string?[]> DeliverFolders(ClientProfile active, CancellationToken ct, CollectorStatus? verified)
    {
        var folders = active.Folders;
        var rows = new IReadOnlyList<QueueRow>[folders.Count];
        var scanLines = new string?[folders.Count];
        async Task<string?> Deliver(JournalFolder folder, int index)
        {
            try
            {
                using var access = FolderAccess.Open(folder);
                using var queue = OpenQueue(active with { Folder = folder.Path });
                using var api = createClient(active);
                var lastScan = System.Diagnostics.Stopwatch.StartNew();
                void Scanned(int count)
                {
                    if (count > 1 && lastScan.ElapsedMilliseconds < 250) return;
                    lastScan.Restart();
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (ct.IsCancellationRequested || cancellation?.Token != ct) return;
                        scanLines[index] = $"{folder.Path} - просмотрено файлов: {count}";
                        StatusText.Text = string.Join(Environment.NewLine, scanLines.Where(line => line != null));
                    });
                }
                Scanned(0);
                var engine = new ClientEngine(folder.Path, active.SourceId, queue, api, access);
                engine.ScanProgress += Scanned;
                if (verified == null)
                    engine.RecipientVerified += () => Dispatcher.BeginInvoke(() =>
                    {
                        if (cancellation?.Token == ct && !ct.IsCancellationRequested) MarkRecipientVerified();
                    });
                var lastProgress = DateTimeOffset.MinValue;
                void Publish()
                {
                    var current = RowsForFolder(queue.All(), folder.Path, folders.Count > 1);
                    Dispatcher.BeginInvoke(() =>
                    {
                        rows[index] = current;
                        DisplayRows(rows.Where(group => group != null).SelectMany(group => group).ToList());
                    });
                }
                engine.Progress += item =>
                {
                    if ((DateTimeOffset.UtcNow - lastProgress).TotalMilliseconds < 350) return;
                    lastProgress = DateTimeOffset.UtcNow;
                    Publish();
                };
                try
                {
                    await engine.Run(ct, verified,
                        () => queue.PrepareObservation(folder.Path, active.Mode, active.Since, ct, Scanned));
                }
                finally { Publish(); }
                return null;
            }
            catch (Exception error) when ((folders.Count > 1 || folder.Path.StartsWith(@"\\", StringComparison.Ordinal))
                && IsFolderUnavailable(error))
            {
                return folder.UserName.Length > 0 && folder.SavedPassword == null && folder.SessionPassword == null
                    ? $"Введите пароль для {folder.Path} через «Настроить...»."
                    : $"Не удалось прочитать {folder.Path}. Проверьте доступ к папке.";
            }
        }
        return await Task.WhenAll(folders.Select((folder, index) => Task.Run(() => Deliver(folder, index), ct)));
    }

    private static bool IsFolderUnavailable(Exception error) => error is UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException
        || error is IOException && (error.HResult & 0xffff) is 32 or 33 or 53 or 59 or 64 or 65 or 67 or 86 or 121 or 1219 or 1231 or 1326;

    private static List<QueueRow> RowsForFolder(IReadOnlyList<QueueItem> items, string root, bool multiple) =>
        items.Select(x => new QueueRow(multiple ? Path.Combine(root, x.File.RelativePath) : x.File.RelativePath,
            StateName(x.State), x.Offset, x.File.Size, x.JobId?.ToString() ?? "", x.Error)
            { Key = x.UploadPath, Root = root, RangeStart = x.RangeStart }).ToList();

    private void DisplayRows(IReadOnlyList<QueueRow> rows)
    {
        QueueGrid.ItemsSource = rows;
        TotalText.Text = $"всего {rows.Count}";
    }
}
