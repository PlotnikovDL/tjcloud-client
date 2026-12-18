using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Text.Json;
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

    internal static void LabelStorageAndEditor() => CompactWindowTests.InSta(() =>
    {
        Assert.Equal("", JournalFolder.NormalizeLabel(null));
        Assert.Equal("", JournalFolder.NormalizeLabel("   "));
        Assert.Equal("Сервер 1", JournalFolder.NormalizeLabel("  Сервер 1  "));
        Assert.Equal(new string('a', JournalFolder.MaxLabelLength), JournalFolder.NormalizeLabel(new string('a', JournalFolder.MaxLabelLength)));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel(new string('a', JournalFolder.MaxLabelLength + 1)));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel("bad\nlabel"));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel("bad\tlabel"));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel("bad\0label"));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel("bad\u200elabel"));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel("bad\u200blabel"));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel("bad\u202elabel"));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel("bad\u00adlabel"));
        Assert.Throws<ArgumentException>(() => JournalFolder.NormalizeLabel("bad\uD800label"));
        Assert.Equal("Папка \U0001F4C1", JournalFolder.NormalizeLabel("Папка \U0001F4C1"));

        using var state = new Fixture();
        using var local = new Fixture();
        using var remote = new Fixture();
        var profile = new ClientProfile { Endpoint = "https://localhost", SourceId = 1, Token = "synthetic" };

        // Единственная папка с меткой и без логина не должна терять метку при сохранении и перезапуске.
        var single = profile.WithFolders([new(local.Root, Label: "  Локальный  ")]).Approve();
        Assert.True(single.ConfiguredFolders != null && single.ConfiguredFolders.Length == 1);
        Assert.Equal("Локальный", single.Folders[0].Label);
        Assert.Equal($"Локальный ({local.Root})", single.Folders[0].DisplayName);
        var settingsPath = Path.Combine(state.Root, "single.dpapi");
        ProtectedStore.Save(settingsPath, single);
        var restored = ProtectedStore.Load<ClientProfile>(settingsPath)!;
        restored.RequireConsent();
        Assert.Equal("Локальный", restored.Folders[0].Label);

        // Изменение или очистка метки сбрасывает привязку согласия.
        Assert.Throws<InvalidOperationException>(() => (single with { ConfiguredFolders = [single.Folders[0] with { Label = "Другой" }] }).RequireConsent());
        Assert.Throws<InvalidOperationException>(() => (single with { ConfiguredFolders = [single.Folders[0] with { Label = "" }] }).RequireConsent());

        // Старые профили без меток сохраняют прежний ConsentBinding (JSON без поля Label).
        var legacyJson = JsonSerializer.Serialize(profile.WithFolders([new(local.Root), new(remote.Root)]).Approve());
        var stripped = legacyJson.Replace(",\"Label\":\"\"", "");
        var fromLegacy = JsonSerializer.Deserialize<ClientProfile>(stripped)!;
        fromLegacy.RequireConsent();
        Assert.Equal("", fromLegacy.Folders[0].Label);

        // Удаление второй папки сохраняет метку первой; очистка метки единственной папки возвращает ConfiguredFolders к null.
        var two = profile.WithFolders([new(local.Root, Label: "Локальный"), new(remote.Root, Label: "Сетевой")]);
        var oneLeft = two.WithFolders([two.Folders[0]]);
        Assert.True(oneLeft.ConfiguredFolders != null && oneLeft.Folders[0].Label == "Локальный");
        var cleared = oneLeft.WithFolders([oneLeft.Folders[0] with { Label = "   " }]);
        Assert.True(cleared.ConfiguredFolders == null && cleared.Folders[0].Label == "");

        // Окно редактирования сохраняет и перечитывает метку; ComboBox использует DisplayName.
        var window = new MainWindow(state.Root, false) { ShowActivated = false };
        try
        {
            window.Show();
            window.FolderBox.Text = local.Root;
            window.Dispatcher.BeginInvoke(() =>
            {
                var editor = window.OwnedWindows.OfType<FolderEditor>().Single();
                editor.LabelBox.Text = "  Рабочий узел  ";
                editor.SaveButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            });
            window.OpenEditFolder();
            Assert.Equal("DisplayName", window.FolderList.DisplayMemberPath);
            Assert.Equal(Visibility.Visible, window.FolderList.Visibility);
            var saved = ProtectedStore.Load<ClientProfile>(Path.Combine(state.Root, "settings.dpapi"))!;
            Assert.Equal("Рабочий узел", saved.Folders[0].Label);

            window.Dispatcher.BeginInvoke(() =>
            {
                var editor = window.OwnedWindows.OfType<FolderEditor>().Single();
                Assert.Equal("Рабочий узел", editor.LabelBox.Text);
                editor.LabelBox.Text = "bad\tlabel";
                editor.SaveButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert.True(editor.IsVisible && editor.ErrorText.Text.Contains("управляющие"));
                editor.DialogResult = false;
            });
            window.OpenEditFolder();
        }
        finally { window.DisposeTestWindow(); }
        return Task.CompletedTask;
    });

    internal static void LabelDeliveryAndArchive()
    {
        using var local = new Fixture();
        using var remote = new Fixture();
        using var unlabeled = new Fixture();
        using var state = new Fixture();
        var live = local.File(Hour, Event(1));
        var oldTime = DateTime.UtcNow.AddMinutes(-30);
        var closed = remote.File("rphost_2/26112502.log", string.Concat(Enumerable.Repeat(Event(2), 10)));
        File.SetLastWriteTimeUtc(closed, oldTime);
        var plain = unlabeled.File("rphost_3/26112503.log", Event(3));

        bool supportsFolders = false;
        var bodies = new ConcurrentBag<(string Raw, string Kind, string? Label, bool HasLabel)>();
        var ids = new ConcurrentDictionary<string, string>();
        using var http = new HttpClient(new Handler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/status"))
                return TransportTests.Json(new
                {
                    protocol_version = 1,
                    source_id = 1,
                    source_name = "Синтетический",
                    chunk_bytes = 65536,
                    max_file_bytes = 2_000_000,
                    supports_pass_numbers = true,
                    supports_archives = true,
                    max_archive_uncompressed_bytes = 2_000_000,
                    max_archive_files = 100,
                    supports_folders = supportsFolders
                });
            if (path.EndsWith("/uploads") && request.Method == HttpMethod.Post)
            {
                var raw = await request.Content!.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                var rel = root.GetProperty("relative_path").GetString()!;
                var kind = root.TryGetProperty("kind", out var k) ? k.GetString()! : "file";
                var hasLabel = root.TryGetProperty("folder_label", out var l);
                bodies.Add((raw, kind, hasLabel ? l.GetString() : null, hasLabel));
                var size = root.GetProperty("size_bytes").GetInt64();
                var id = ids.GetOrAdd(rel, _ => Guid.NewGuid().ToString());
                return TransportTests.Json(new { upload_id = id, relative_path = rel, size_bytes = size, received_bytes = size, status = "imported", job_id = 1L, error = (string?)null });
            }
            var uploadId = path.Split("/uploads/")[1].Split('/')[0];
            return TransportTests.Json(new { upload_id = uploadId, relative_path = "rphost_1/26112501.log", size_bytes = 1, received_bytes = 1, status = "imported", job_id = 1L, error = (string?)null });
        }));
        using var api = new CollectorClient("https://localhost", "synthetic", http);

        // 1. Старый сервер (supports_folders = false): метка не отправляется.
        using (var q1 = new QueueStore(Path.Combine(state.Root, "q1.db")))
        {
            q1.BeginObservation(local.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
            new ClientEngine(local.Root, 1, q1, api, folderLabel: "Локальный").Run().GetAwaiter().GetResult();
        }
        using (var q2 = new QueueStore(Path.Combine(state.Root, "q2.db")))
        {
            q2.BeginObservation(remote.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
            new ClientEngine(remote.Root, 1, q2, api, folderLabel: "Сетевой").Run().GetAwaiter().GetResult();
        }
        Assert.True(bodies.Count == 2 && bodies.All(b => !b.HasLabel), "На старый сервер folder_label отправляться не должен");
        Assert.True(bodies.Any(b => b.Kind == "archive"));

        // 2. Сервер обновился (supports_folders = true): следующий цикл отправляет метки без перезапуска.
        supportsFolders = true;
        bodies.Clear();
        using (var q3 = new QueueStore(Path.Combine(state.Root, "q3.db")))
        {
            q3.BeginObservation(local.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
            new ClientEngine(local.Root, 1, q3, api, folderLabel: "Локальный").Run().GetAwaiter().GetResult();
        }
        using (var q4 = new QueueStore(Path.Combine(state.Root, "q4.db")))
        {
            q4.BeginObservation(remote.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
            new ClientEngine(remote.Root, 1, q4, api, folderLabel: "Сетевой").Run().GetAwaiter().GetResult();
        }
        using (var q5 = new QueueStore(Path.Combine(state.Root, "q5.db")))
        {
            q5.BeginObservation(unlabeled.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
            new ClientEngine(unlabeled.Root, 1, q5, api, folderLabel: "").Run().GetAwaiter().GetResult();
        }
        Assert.Equal(3, bodies.Count);
        Assert.True(bodies.Any(b => b.Kind == "file" && b.Label == "Локальный"));
        Assert.True(bodies.Any(b => b.Kind == "archive" && b.Label == "Сетевой"));
        Assert.True(bodies.Any(b => b.Kind == "file" && !b.HasLabel));
        foreach (var body in bodies)
        {
            Assert.True(!body.Raw.Contains(local.Root, StringComparison.OrdinalIgnoreCase));
            Assert.True(!body.Raw.Contains(remote.Root, StringComparison.OrdinalIgnoreCase));
            Assert.True(!body.Raw.Contains(unlabeled.Root, StringComparison.OrdinalIgnoreCase));
            Assert.True(!body.Raw.Contains(Path.GetFileName(local.Root), StringComparison.OrdinalIgnoreCase));
        }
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
        RecipientCheck.IsChecked = true;
        await Start(false);
        Assert.True(expected == StatusText.Text.Contains("завершена"), "Результат запуска: " + StatusText.Text);
        if (!expected) Assert.True(StatusText.Text.Contains(profile.Folder));
    }

    internal async Task CheckFoldersAndStart(ClientProfile candidate)
    {
        await CheckFolderAccess(candidate, true);
        Assert.True(profile.ConsentBinding.Length > 0, "Согласие на отправку должно сохраниться");
    }
}
