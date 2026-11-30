using System.Security;
using System.Windows;
using TjClient.Core;

namespace TjClient.Wpf;

internal static class FolderTests
{
    private const string Hour = "rphost_1/26112501.log";
    private static string Event(int number) => $"01:15.000001-0,EXCP,0,Descr=fixture-{number}\r\n";

    internal static void Multiple() => CompactWindowTests.InSta(async () =>
    {
        using var state = new Fixture();
        using var first = new Fixture();
        using var second = new Fixture();
        using var collector = new QueueTests.JournalCollector();
        var legacy = new ClientProfile { Endpoint = "https://localhost/", SourceId = 1, Token = "synthetic", Folder = first.Root }.Approve();
        ProtectedStore.Save(Path.Combine(state.Root, "settings.dpapi"), legacy);
        string a = first.File(Hour, Event(0));
        using (var queue = new QueueStore(Path.Combine(state.Root, legacy.QueueKey + ".db")))
            queue.BeginObservation(first.Root, legacy.Mode, null);
        File.AppendAllText(a, Event(1));
        var configured = legacy.WithFolders([new(first.Root), new(second.Root)]);
        var window = new MainWindow(state.Root, false, collector.Connect);
        try
        {
            await window.CheckFoldersAndStart(configured);
            string b = second.File(Hour, Event(2));
            await window.PollFolders();
            Assert.True(collector.Texts.Order().SequenceEqual(new[] { Event(1), Event(2) }));
            Directory.Move(second.Root, second.Root + ".offline");
            try
            {
                File.AppendAllText(a, Event(3));
                await window.PollFolders();
                Assert.True(window.StatusText.Text.Contains(second.Root) && collector.Texts.Contains(Event(3)));
            }
            finally { Directory.Move(second.Root + ".offline", second.Root); }
            File.AppendAllText(b, Event(4));
        }
        finally { window.DisposeTestWindow(); }

        var reopened = new MainWindow(state.Root, false, collector.Connect);
        try
        {
            await reopened.PollFolders();
            Assert.True(collector.Texts.Order().SequenceEqual(Enumerable.Range(1, 4).Select(Event)));
            await reopened.CheckFoldersAndStart(configured.WithFolders([new(second.Root)]));
            File.AppendAllText(a, Event(5));
            File.AppendAllText(Path.Combine(second.Root, Hour), Event(6));
            await reopened.PollFolders();
            Assert.True(collector.Files.Count == 5 && collector.Texts.Contains(Event(6)) && !collector.Texts.Contains(Event(5)));
            Assert.True(collector.Files.Values.All(file => file.Registrations == 1 && file.Completions == 1));
        }
        finally { reopened.DisposeTestWindow(); }
    });

    internal static void EditSelection() => CompactWindowTests.InSta(() =>
    {
        using var state = new Fixture();
        var window = new MainWindow(state.Root, false) { ShowActivated = false };
        try
        {
            window.Show();
            window.FolderBox.Text = @"C:\TestTJ";
            window.Dispatcher.BeginInvoke(() =>
            {
                var editor = window.OwnedWindows.OfType<FolderEditor>().Single();
                editor.PathBox.Text = @"\\files.example.test\journal";
                editor.OtherAccount.IsChecked = true;
                editor.LoginBox.Text = @"TEST\reader";
                editor.SecretBox.Password = "synthetic";
                editor.Remember.IsChecked = true;
                editor.SaveButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            });
            window.OpenAddFolder();
            Assert.Equal(2, window.FolderList.Items.Count);
            var saved = ProtectedStore.Load<ClientProfile>(Path.Combine(state.Root, "settings.dpapi"))!;
            Assert.True(saved.Folders[1].SavedPassword is { Length: > 0 } && saved.ConsentBinding.Length == 0);
            window.FolderList.SelectedIndex = 1;
            window.Dispatcher.BeginInvoke(() =>
            {
                var editor = window.OwnedWindows.OfType<FolderEditor>().Single();
                Assert.Equal(@"TEST\reader", editor.LoginBox.Text);
                Assert.Equal("", editor.SecretBox.Password);
                editor.PathBox.Text = @"\\other.example.test\journal";
                editor.SaveButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert.True(editor.IsVisible && editor.ErrorText.Text.Contains("пароль"));
                editor.DialogResult = false;
            });
            window.OpenEditFolder();
            Assert.Equal(saved.Folders[1].Path, ((JournalFolder)window.FolderList.SelectedItem).Path);
        }
        finally { window.DisposeTestWindow(); }
        return Task.CompletedTask;
    });

    internal static void AccountStorage()
    {
        using var fixture = new Fixture();
        var folder = new JournalFolder(@"\\files.example.test\journal", "fixture");
        var encrypted = Protect("synthetic-fixture-password");
        var profile = new ClientProfile { Endpoint = "https://localhost", SourceId = 1, Token = "synthetic" };
        var saved = profile.WithFolders([folder with { SavedPassword = encrypted }]).Approve();
        var path = Path.Combine(fixture.Root, "settings.dpapi");
        ProtectedStore.Save(path, saved);
        var restored = ProtectedStore.Load<ClientProfile>(path)!;
        restored.RequireConsent();
        Assert.True(restored.Folders[0].SavedPassword!.SequenceEqual(encrypted));
        var session = profile.WithFolders([folder with { SessionPassword = encrypted }]).Approve();
        ProtectedStore.Save(path, session);
        var unloaded = ProtectedStore.Load<ClientProfile>(path)!.Folders[0];
        Assert.True(unloaded.SessionPassword == null && unloaded.SavedPassword == null);
        Assert.Throws<UnauthorizedAccessException>(() => FolderAccess.Open(unloaded));
        Assert.Throws<InvalidOperationException>(() => (saved with { ConfiguredFolders = [folder with { Path = @"\\other.example.test\journal" }] }).RequireConsent());
        Assert.Throws<ArgumentException>(() => profile.WithFolders([new(fixture.Root), new(Path.Combine(fixture.Root, "inside"))]));
    }

    private static byte[] Protect(string value)
    {
        using var secret = new SecureString();
        foreach (var ch in value) secret.AppendChar(ch);
        return JournalFolder.ProtectPassword(secret);
    }

    // Интеграционный запуск на отдельной SMB-папке с одним синтетическим журналом.
    public static int SmbAccount(string path)
    {
        var login = Console.ReadLine() ?? throw new InvalidOperationException();
        var password = Console.ReadLine() ?? throw new InvalidOperationException();
        var folder = new JournalFolder(path, login, Protect(password));
        CompactWindowTests.InSta(async () =>
        {
            using var state = new Fixture();
            using var collector = new QueueTests.JournalCollector();
            var profile = new ClientProfile { Endpoint = "https://localhost/", Token = "synthetic", SourceId = 1,
                Mode = InitialMode.ModifiedSince, Since = DateTimeOffset.Now.AddDays(-1) };
            var window = new MainWindow(state.Root, false, collector.Connect);
            try
            {
                await window.CheckFolderAccess(profile.WithFolders([new(path)]), false);
                await window.CheckFolderAccess(profile.WithFolders([folder with { SavedPassword = Protect(Guid.NewGuid().ToString()) }]), false);
                await window.CheckFoldersAndStart(profile.WithFolders([folder]));
                Assert.True(collector.Files.Count == 1 && collector.Files.Values.Single().Completions == 1);
            }
            finally { window.DisposeTestWindow(); }
            var reopened = new MainWindow(state.Root, false, collector.Connect);
            try
            {
                await reopened.PollFolders();
                Assert.True(reopened.StatusText.Text.Contains("завершена") && collector.Files.Values.Single().Registrations == 1);
            }
            finally { reopened.DisposeTestWindow(); }
        });
        Console.WriteLine("PASS SMB current user denied, wrong password denied, correct account delivered, saved account resumed");
        return 0;
    }
}

public partial class MainWindow
{
    internal void OpenAddFolder() => AddFolder(this, new RoutedEventArgs());
    internal void OpenEditFolder() => EditFolder(this, new RoutedEventArgs());
    internal Task PollFolders() => Cycle();

    internal async Task CheckFolderAccess(ClientProfile candidate, bool expected)
    {
        profile = candidate;
        loading = true;
        FolderBox.Text = profile.Folder;
        RefreshFolderList();
        EndpointBox.Text = profile.Endpoint;
        TokenBox.Password = profile.Token;
        SinceRadio.IsChecked = profile.Mode == InitialMode.ModifiedSince;
        NewFilesRadio.IsChecked = !SinceRadio.IsChecked;
        SincePicker.SelectedDate = profile.Since?.LocalDateTime;
        loading = false;
        CheckClick(this, new RoutedEventArgs());
        while (busy) await Task.Delay(10);
        Assert.True((checkedProfile != null) == expected, "Результат проверки папки: " + StatusText.Text);
        if (!expected) Assert.True(StatusText.Text.Contains(profile.Folder));
    }

    internal async Task CheckFoldersAndStart(ClientProfile candidate)
    {
        await CheckFolderAccess(candidate, true);
        RecipientCheck.IsChecked = true;
        await Start(false);
        Assert.True(profile.ConsentBinding.Length > 0, "Согласие на отправку должно сохраниться");
    }
}
