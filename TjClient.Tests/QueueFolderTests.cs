using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TjClient.Core;

namespace TjClient.Wpf;

public partial class MainWindow
{
    internal static void CaptureQueueFolders(string? directory = null) => CompactWindowTests.InSta(async () =>
    {
        if (directory != null) Directory.CreateDirectory(directory);
        using var fixture = new Fixture();
        var window = new MainWindow(fixture.Root, false) { ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = 0 };
        try
        {
            window.Show();
            window.profile = window.profile with { Folder = @"C:\Тест\ТЖ" };
            window.FolderBox.Text = window.profile.Folder;
            var sample = FolderQueueSample();
            window.ShowQueue(sample);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(2, window.QueueGrid.Items.Count);
            var second = (QueueRow)window.QueueGrid.Items[1];
            Assert.Equal(1200, second.FolderCount);
            Assert.Equal("Ошибок: 1 · Передаются: 1", second.State);
            Assert.Equal(1198L * 1048576 + 524288, second.Offset);
            if (directory != null) SaveQueueVisual(window.QueuePanel, Path.Combine(directory, "folders.png"));

            window.ClickQueueName(second);
            window.PressQueueKey(Key.Left);
            Assert.Equal(2, window.QueueGrid.Items.Count);
            window.PressQueueKey(Key.Right);
            window.ClickQueueName(window.VisibleQueueRow("rphost_202"));
            Assert.Equal(604, window.QueueGrid.Items.Count);
            var last = window.VisibleQueueRow("26120223.log");
            window.QueueGrid.ScrollIntoView(last);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scroll = QueueVisualChildren<ScrollViewer>(window.QueueGrid).First();
            var oldOffset = scroll.VerticalOffset;
            Assert.True(oldOffset > 100);
            window.ShowQueue(sample);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(Math.Abs(scroll.VerticalOffset - oldOffset) <= 1, "При обновлении очереди потеряна позиция прокрутки");
            window.ErrorsOnly.IsChecked = true;
            Assert.Equal(3, window.QueueGrid.Items.Count);
            var failed = window.VisibleQueueRow("26120223.log");
            window.ClickQueueName(failed);
            window.ShowQueue(sample);
            var selection = (QueueRow)window.QueueGrid.SelectedItem;
            Assert.Equal(failed.Key, selection.Key);
            Assert.True(window.RetryButton.IsEnabled);
            Assert.True(selection.Details.Contains(@"C:\Тест\ТЖ\Узел-02\rphost_202\26120223.log"));
            Assert.True(selection.Details.Contains("Нет доступа к файлу."));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal(Visibility.Visible, ((DataGridRow)window.QueueGrid.ItemContainerGenerator.ContainerFromItem(selection)).DetailsVisibility);
            if (directory != null)
            {
                SaveQueueVisual(window.QueuePanel, Path.Combine(directory, "error.png"));
                SaveQueueVisual(window.RootPanel, Path.Combine(directory, "client.png"));
            }
            window.ErrorsOnly.IsChecked = false;
            Assert.Equal(604, window.QueueGrid.Items.Count);
            window.ShowQueue(Array.Empty<QueueItem>());
            window.ErrorsOnly.IsChecked = true;
            Assert.Equal("В очереди нет ошибок", window.QueueEmpty.Text);
            Assert.Equal(Visibility.Visible, window.QueueEmpty.Visibility);
            window.AssertRangeAndRootIdentity();
        }
        finally { window.DisposeTestWindow(); }
    });

    private QueueRow VisibleQueueRow(string name) => QueueGrid.Items.Cast<QueueRow>().Single(row => row.Name == name);

    private void PressQueueKey(Key key)
    {
        var routed = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(QueueGrid), 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        QueueGrid.RaiseEvent(routed);
        Assert.True(routed.Handled);
    }

    private void ClickQueueName(QueueRow row)
    {
        QueueGrid.ScrollIntoView(row);
        QueueGrid.UpdateLayout();
        var cell = QueueGrid.Columns[0].GetCellContent(row);
        QueueVisualChildren<Button>(cell).Single().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private void AssertRangeAndRootIdentity()
    {
        var item = new QueueItem(new LocalFile("rphost_1/26120223.log", 12, 0, 0), State: QueueState.Error, JobId: 17, RangeStart: 0) { PassNumber = 1 };
        var left = RowsForFolder([item, item with { RangeStart = 12, JobId = 18 }], @"C:\Первый", true);
        var right = RowsForFolder([item with { JobId = 19 }], @"D:\Второй", true);
        Assert.True(left.Concat(right).All(row => row.Job == "1" && row.Details.Contains("Задание: 1")));
        DisplayRows(left.Concat(right).ToList());
        var leaves = QueueGrid.Items.Cast<QueueRow>().Where(x => !x.IsFolder).ToList();
        Assert.Equal(3, leaves.Count);
        Assert.Equal(1, VisibleQueueRow(@"C:\Первый").FolderCount);
        var selected = leaves.Single(x => x.Root == @"C:\Первый" && x.RangeStart == 12);
        ClickQueueName(selected);
        DisplayRows(right.Concat(left).ToList());
        var current = (QueueRow)QueueGrid.SelectedItem;
        Assert.Equal(selected.Root, current.Root);
        Assert.Equal(selected.Key, current.Key);
        Assert.Equal(12L, current.RangeStart);
        ClickQueueName(VisibleQueueRow(@"C:\Первый"));
        Assert.True(!RetryButton.IsEnabled);
    }

    private static void SaveQueueVisual(FrameworkElement element, string path)
    {
        element.UpdateLayout();
        var size = new Rect(0, 0, element.ActualWidth, element.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, size);
            dc.DrawRectangle(new VisualBrush(element), null, size);
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * 1.5), (int)Math.Ceiling(size.Height * 1.5),
            144, 144, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static List<QueueItem> FolderQueueSample()
    {
        var files = new List<QueueItem>();
        for (var node = 1; node <= 2; node++)
        for (var process = 1; process <= 2; process++)
        for (var hour = 0; hour < 600; hour++)
        {
            var time = new DateTime(2026, 11, 8).AddHours(hour);
            var path = $"Узел-{node:00}/rphost_{node * 100 + process}/{time:yyMMddHH}.log";
            var state = QueueState.Imported;
            if (node == 2 && hour == 599)
                state = process == 2 ? QueueState.Error : QueueState.Uploading;
            long size = 1048576;
            var offset = state == QueueState.Error ? 0 : state == QueueState.Uploading ? size / 2 : size;
            files.Add(new QueueItem(new LocalFile(path, size, 0, 0), Offset: offset, State: state,
                Error: state == QueueState.Error ? "Нет доступа к файлу." : ""));
        }
        return files;
    }
}
