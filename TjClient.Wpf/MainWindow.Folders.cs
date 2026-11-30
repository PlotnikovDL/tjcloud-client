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
            InvalidateCheck(true);
            QueueGrid.ItemsSource = null;
            TotalText.Text = "всего 0";
            StatusText.Text = folders.Count == 0 ? "Добавьте папку технологического журнала." : "Проверьте папки и подтвердите отправку.";
        }
        catch (Exception error) { OperationFailed(error); }
    }

    private (List<QueueRow> Rows, bool Initialized) PreviewFolders(ClientProfile candidate, CancellationToken ct)
    {
        var rows = new List<QueueRow>();
        bool initialized = false;
        foreach (var folder in candidate.Folders)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var access = FolderAccess.Open(folder);
                var snapshot = access.Read(() =>
                {
                    var files = LogScanner.Scan(folder.Path);
                    foreach (var file in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var reader = new LockedLog(folder.Path, file, growing: true);
                    }
                    return files;
                });
                using var queue = OpenQueue(candidate with { Folder = folder.Path });
                initialized |= queue.Initialized;
                var preview = queue.Initialized ? queue.PreviewPeriod(snapshot, candidate.Mode, candidate.Since)
                    : PreviewPlan.Select(candidate, snapshot).Select(x => new QueueItem(x)).ToList();
                rows.AddRange(RowsForFolder(preview, folder.Path, candidate.Folders.Count > 1));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Не удалось прочитать папку {folder.Path}. Проверьте путь и права доступа.");
            }
        }
        return (rows, initialized);
    }

    private void ConfirmFolders(ClientProfile selected)
    {
        foreach (var folder in selected.Folders)
        {
            using var access = FolderAccess.Open(folder);
            using var queue = OpenQueue(selected with { Folder = folder.Path });
            access.Read(() => queue.ConfirmObservation(folder.Path, selected.Mode, selected.Since));
        }
    }

    private async Task<string?[]> DeliverFolders(ClientProfile active, CancellationToken ct)
    {
        var folders = active.Folders;
        var rows = new IReadOnlyList<QueueRow>[folders.Count];
        async Task<string?> Deliver(JournalFolder folder, int index)
        {
            try
            {
                using var access = FolderAccess.Open(folder);
                using var queue = OpenQueue(active with { Folder = folder.Path });
                using var api = createClient(active);
                access.Read(() => queue.BeginObservation(folder.Path, active.Mode, active.Since));
                var engine = new ClientEngine(folder.Path, active.SourceId, queue, api, access);
                var lastProgress = DateTimeOffset.MinValue;
                Task Publish()
                {
                    var current = RowsForFolder(queue.All(), folder.Path, folders.Count > 1);
                    return Dispatcher.InvokeAsync(() =>
                    {
                        rows[index] = current;
                        DisplayRows(rows.Where(group => group != null).SelectMany(group => group).ToList());
                    }).Task;
                }
                engine.Progress += item =>
                {
                    if ((DateTimeOffset.UtcNow - lastProgress).TotalMilliseconds < 350) return;
                    lastProgress = DateTimeOffset.UtcNow;
                    _ = Publish();
                };
                try { await engine.Run(ct); }
                finally { await Publish(); }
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
