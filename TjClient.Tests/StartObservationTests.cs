using System.ComponentModel;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using TjClient.Core;

namespace TjClient.Wpf;

internal static class StartObservationTests
{
    public static void LargeFolder() => Run(null);

    internal static void Run(string? screenshots, JournalFolder? network = null) => CompactWindowTests.InSta(async () =>
    {
        using var state = new Fixture();
        using var local = new Fixture();
        using var receiver = new QueueTests.JournalCollector();
        var time = new DateTime(2026, 1, 1);
        var marker = new byte[] { 0xef, 0xbb, 0xbf };
        string directory = Directory.CreateDirectory(Path.Combine(local.Root, "rphost_1")).FullName;
        for (int i = 0; i < 3000; i++)
            File.WriteAllBytes(Path.Combine(directory, time.AddHours(i).ToString("yyMMddHH") + ".log"), marker);
        var folders = new List<JournalFolder> { new(local.Root) };
        if (network != null) folders.Add(network);
        var profile = new ClientProfile { Endpoint = "https://localhost/", Token = "synthetic" }.WithFolders(folders);
        ProtectedStore.Save(Path.Combine(state.Root, "settings.dpapi"), profile);
        var window = new MainWindow(state.Root, false, receiver.Connect) { ShowActivated = false };
        try
        {
            window.Show();
            await window.StartAndPauseDuringScan(screenshots);
            Assert.True(receiver.Files.IsEmpty);
            await window.StartWithoutPreview();
            Assert.True(window.StatusText.Text.Contains("Наблюдение включено"), window.StatusText.Text);
            foreach (var folder in folders)
            {
                var saved = ProtectedStore.Load<ClientProfile>(Path.Combine(state.Root, "settings.dpapi"))!;
                using var queue = new QueueStore(Path.Combine(state.Root, (saved with { Folder = folder.Path }).QueueKey + ".db"));
                Assert.True(queue.Initialized);
            }
            Assert.True(receiver.Files.IsEmpty);
            File.AppendAllText(Path.Combine(directory, "26010100.log"), "01:10.000001-0,EXCP,0,Descr=local\n");
            await window.PollFolders();
            Assert.Equal(1, receiver.Files.Count);
            Assert.Equal(1, receiver.Files.Values.Single().Completions);
        }
        finally { window.DisposeTestWindow(); }
    });

    public static void InvalidKeyAndUnavailableFolder() => CompactWindowTests.InSta(async () =>
    {
        using var state = new Fixture();
        using var available = new Fixture();
        using var collector = new QueueTests.JournalCollector();
        available.File("rphost_1/26112501.log", "00:10.000001-0,EXCP,0,Descr=available\n");
        var absent = Path.Combine(state.Root, "unavailable");
        var source = new ClientProfile { Endpoint = "https://localhost/", Token = "synthetic",
            Mode = InitialMode.ModifiedSince, Since = DateTimeOffset.Now.AddDays(-1) }.WithFolders([new(absent), new(available.Root)]);
        ProtectedStore.Save(Path.Combine(state.Root, "settings.dpapi"), source);
        using var http = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized))));
        var window = new MainWindow(state.Root, false, p => new CollectorClient(p.Endpoint, p.Token, http));
        try
        {
            await window.StartWithoutPreview();
            Assert.True(window.StatusText.Text.Contains("Ключ недействителен") && !window.RecipientText.Text.EndsWith(" - проверен"));
            Assert.True(!Directory.EnumerateFiles(state.Root, "*.db").Any());
        }
        finally { window.DisposeTestWindow(); }

        window = new MainWindow(state.Root, false, collector.Connect);
        try
        {
            await window.StartWithoutPreview();
            Assert.True(window.StatusText.Text.Contains(absent) && collector.Files.Count == 1);
            Directory.CreateDirectory(Path.Combine(absent, "rphost_1"));
            File.WriteAllText(Path.Combine(absent, "rphost_1/26112501.log"), "00:11.000002-0,EXCP,0,Descr=restored\n");
            await window.PollFolders();
            Assert.Equal(2, collector.Files.Count);
            Assert.True(collector.Files.Values.All(f => f.Registrations == 1));
        }
        finally { window.DisposeTestWindow(); }
    });

    public static int Network(string path)
    {
        var login = Console.ReadLine()!;
        using var secret = new SecureString();
        foreach (var ch in Console.ReadLine()!) secret.AppendChar(ch);
        var folder = new JournalFolder(path, login, JournalFolder.ProtectPassword(secret));
        using (var access = FolderAccess.Open(folder))
            Assert.True(access.Read(() => Directory.GetFiles(path, "*.log", SearchOption.AllDirectories).Length) >= 2000);
        Run(null, folder);
        Console.WriteLine("PASS single start, pause and resume with large local and authenticated SMB folders");
        return 0;
    }
}

public partial class MainWindow
{
    internal Task StartWithoutPreview()
    {
        RecipientCheck.IsChecked = true;
        StartButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        return operationsDrained.Task;
    }

    internal async Task StartAndPauseDuringScan(string? output)
    {
        RecipientCheck.IsChecked = true;
        Assert.True(StartButton.IsEnabled && FindName("CheckButton") == null);
        if (output != null) SaveVisual(this, Path.Combine(output, "ready.png"), 1);
        bool paused = false;
        var property = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))!;
        void Changed(object? sender, EventArgs args)
        {
            if (paused || !StatusText.Text.Contains("просмотрено файлов: 1")) return;
            paused = true;
            Assert.True(PauseButton.IsEnabled && PauseButton.IsVisible && RecipientText.Text.EndsWith(" - проверен"));
            if (output != null) SaveVisual(this, Path.Combine(output, "scanning.png"), 1);
            PauseButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }
        property.AddValueChanged(StatusText, Changed);
        try { await StartWithoutPreview(); }
        finally { property.RemoveValueChanged(StatusText, Changed); }
        Assert.True(paused && !busy && !running && StartButton.IsEnabled);
        Assert.True(!ProtectedStore.Load<ClientProfile>(settingsPath)!.Running);
    }
}
