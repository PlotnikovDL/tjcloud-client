using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TjClient.Core;

namespace TjClient.Wpf;

public partial class MainWindow
{
    private readonly HashSet<(string Root, string Key)> expandedFolders = new();
    private readonly HashSet<(string Root, string Key)> collapsedErrorFolders = new();
    private QueueFolder queueTree = new("", "");

    private sealed class QueueFolder(string source, string relativePath)
    {
        private readonly string root = source;
        private readonly string path = relativePath;
        private readonly SortedDictionary<string, QueueFolder> folders = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<QueueRow> files = new();
        private readonly Dictionary<QueueState, int> states = new();
        private int fileCount;
        private long offset, size;
        internal int ErrorCount { get; private set; }
        internal int Transfers { get; private set; }

        private QueueFolder Child(string name, string source, bool isRoot = false)
        {
            if (!folders.TryGetValue(name, out var child))
                folders[name] = child = new QueueFolder(source, isRoot ? "" : Path.Combine(path, name));
            return child;
        }

        internal void Add(QueueRow row)
        {
            var source = row.Root ?? "";
            var parent = row.ShowRoot ? Child(source, source, isRoot: true) : this;
            var parts = row.Path.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            for (int index = 0; index < parts.Length - 1; index++)
                parent = parent.Child(parts[index], source);
            parent.files.Add(row);
        }

        internal void Summarize()
        {
            fileCount = files.Where(file => file.ArchiveFileCount > 0).Sum(file => file.ArchiveFileCount)
                + files.Where(file => file.ArchiveFileCount == 0).Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            foreach (var file in files)
            {
                states[file.Code] = states.GetValueOrDefault(file.Code) + 1;
                Transfers++;
                if (file.HasError) ErrorCount++;
                offset += file.Offset;
                size += file.Size;
            }
            foreach (var folder in folders.Values)
            {
                folder.Summarize();
                fileCount += folder.fileCount;
                Transfers += folder.Transfers;
                ErrorCount += folder.ErrorCount;
                offset += folder.offset;
                size += folder.size;
                foreach (var state in folder.states)
                    states[state.Key] = states.GetValueOrDefault(state.Key) + state.Value;
            }
        }

        private string Summary()
        {
            var parts = new List<string>();
            var quota = states.GetValueOrDefault(QueueState.QuotaExceeded);
            var otherErrors = ErrorCount - quota;
            if (quota > 0) parts.Add(otherErrors > 0 ? $"Квота: {quota}" : $"Квота исчерпана: {quota}");
            if (otherErrors > 0) parts.Add($"Ошибок: {otherErrors}");
            if (states.TryGetValue(QueueState.Uploading, out var active)) parts.Add($"Передаются: {active}");
            if (parts.Count == 0)
            {
                if (states.Count == 1) return StateName(states.Keys.First());
                var pending = states.GetValueOrDefault(QueueState.Pending);
                if (pending > 0) parts.Add($"Ожидают: {pending}");
                var waiting = states.GetValueOrDefault(QueueState.AwaitingImport);
                if (waiting > 0) parts.Add($"Ждут обработки: {waiting}");
                var importing = states.GetValueOrDefault(QueueState.Importing);
                if (importing > 0) parts.Add($"Импортируются: {importing}");
                if (parts.Count == 0) parts.Add($"Импортировано: {states.GetValueOrDefault(QueueState.Imported)} из {Transfers}");
            }
            return string.Join(" · ", parts);
        }

        internal void AppendRows(List<QueueRow> visible, int depth, bool onlyErrors, HashSet<(string, string)> toggled)
        {
            foreach (var child in folders.Values)
            {
                if (onlyErrors && child.ErrorCount == 0) continue;
                var open = toggled.Contains((child.root, child.path)) != onlyErrors;
                visible.Add(new QueueRow(child.path, child.Summary(), child.offset, child.size, "", "") {
                    Root = child.root, Key = child.path, FolderCount = child.fileCount,
                    Expanded = open, Depth = depth, HasError = child.ErrorCount > 0 });
                if (open) child.AppendRows(visible, depth + 1, onlyErrors, toggled);
            }
            foreach (var file in files)
                if (!onlyErrors || file.HasError) visible.Add(file with { Depth = depth });
        }
    }

    private static List<QueueRow> RowsForFolder(IReadOnlyList<QueueItem> items, string root, bool multiple) =>
        items.Select(x =>
        {
            if (x.IsArchive)
            {
                var shortKey = Path.GetFileName(x.ArchivePath ?? "");
                if (shortKey.Length > 8) shortKey = shortKey[..8];
                var count = x.ArchiveFiles!.Count;
                var displaySize = x.File.Size > 0 ? x.File.Size : x.UncompressedBytes;
                var sample = string.Join("\n", x.ArchiveFiles.Take(5).Select(f => "  " + f.RelativePath.Replace('/', '\\')));
                if (count > 5) sample += $"\n  ... и ещё {count - 5:N0}";
                return new QueueRow($"Архив ТЖ ({shortKey})", StateName(x.State), x.Offset, displaySize, x.DisplayNumber?.ToString() ?? "", x.Error)
                {
                    Key = x.UploadPath,
                    Root = root,
                    Code = x.State,
                    ShowRoot = multiple,
                    ArchiveFileCount = count,
                    UncompressedBytes = x.UncompressedBytes,
                    ArchiveSummary = sample,
                    NextAttemptTicks = x.NextAttemptTicks,
                    HasError = x.State is QueueState.Error or QueueState.Conflict or QueueState.Expired or QueueState.ImportFailed
                        or QueueState.ImportStatusUnavailable or QueueState.Retry or QueueState.QuotaExceeded || !string.IsNullOrWhiteSpace(x.Error)
                };
            }
            return new QueueRow(x.File.RelativePath, StateName(x.State), x.Offset, x.File.Size, x.DisplayNumber?.ToString() ?? "", x.Error)
            {
                Key = x.UploadPath, Root = root, RangeStart = x.RangeStart, Code = x.State, ShowRoot = multiple,
                NextAttemptTicks = x.NextAttemptTicks,
                HasError = x.State is QueueState.Error or QueueState.Conflict or QueueState.Expired or QueueState.ImportFailed
                    or QueueState.ImportStatusUnavailable or QueueState.Retry or QueueState.QuotaExceeded || !string.IsNullOrWhiteSpace(x.Error)
            };
        }).ToList();

    private void DisplayRows(IReadOnlyList<QueueRow> rows)
    {
        queueTree = new QueueFolder("", "");
        foreach (var row in rows) queueTree.Add(row);
        queueTree.Summarize();
        RefreshQueueRows();
    }

    private void RefreshQueueRows()
    {
        var selection = QueueGrid.SelectedItem as QueueRow;
        var onlyErrors = ErrorsOnly.IsChecked == true;
        var rows = new List<QueueRow>();
        queueTree.AppendRows(rows, 0, onlyErrors, onlyErrors ? collapsedErrorFolders : expandedFolders);
        QueueGrid.ItemsSource = rows;
        if (selection != null)
            QueueGrid.SelectedItem = rows.FirstOrDefault(x => x.Root == selection.Root && x.Key == selection.Key && x.IsFolder == selection.IsFolder);
        TotalText.Text = onlyErrors ? $"С ошибками: {queueTree.ErrorCount} из {queueTree.Transfers}" : $"всего {queueTree.Transfers}";
        QueueEmpty.Text = onlyErrors ? "В очереди нет ошибок" : "Очередь пуста";
        QueueEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilterQueue(object sender, RoutedEventArgs e)
    {
        collapsedErrorFolders.Clear();
        RefreshQueueRows();
    }

    private void UpdateRetryButton()
    {
        RetryButton.IsEnabled = !busy && !running && !updateQuiescing && QueueGrid.SelectedItem is QueueRow
            { IsFolder: false, Code: QueueState.Expired or QueueState.Error or QueueState.ImportStatusUnavailable or QueueState.QuotaExceeded };
    }

    private void QueueSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRetryButton();

    private void ToggleQueueFolder(QueueRow row)
    {
        var folders = ErrorsOnly.IsChecked == true ? collapsedErrorFolders : expandedFolders;
        var key = (row.Root ?? "", row.Key);
        if (!folders.Remove(key)) folders.Add(key);
        RefreshQueueRows();
    }

    private void OpenQueueEntry(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: QueueRow row }) return;
        QueueGrid.SelectedItem = row;
        if (row.IsFolder) ToggleQueueFolder(row);
    }

    private void QueueKeyDown(object sender, KeyEventArgs e)
    {
        if (QueueGrid.SelectedItem is not QueueRow { IsFolder: true } row) return;
        if (e.Key is Key.Enter or Key.Space || e.Key == Key.Right && !row.Expanded || e.Key == Key.Left && row.Expanded)
        {
            e.Handled = true;
            ToggleQueueFolder(row);
            if (QueueGrid.ItemContainerGenerator.ContainerFromItem(QueueGrid.SelectedItem) is DataGridRow selected)
                selected.Focus();
        }
    }
}
