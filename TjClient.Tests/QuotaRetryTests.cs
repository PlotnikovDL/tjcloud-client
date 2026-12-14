using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TjClient.Core;

namespace TjClient.Wpf;

static class QuotaRetryTests
{
    private static HttpResponseMessage QuotaResponse(string detail)
    {
        var response = TransportTests.Json(new { detail });
        response.StatusCode = HttpStatusCode.RequestEntityTooLarge;
        return response;
    }

    public static void TransportClassification()
    {
        foreach (var detail in new[]
        {
            "Исчерпана квота приёма области",
            "Исчерпана квота области",
            "Исчерпана общая квота приёма"
        })
        {
            var traces = new List<string>();
            using var http = new HttpClient(new Handler(_ => Task.FromResult(QuotaResponse(detail))));
            using var client = new CollectorClient("https://localhost", "synthetic-token", http, traces.Add);
            try
            {
                client.Register("rphost_1/26121401.log", 10, new string('a', 64)).GetAwaiter().GetResult();
                throw new Exception("Ожидался отказ 413 по квоте");
            }
            catch (TransportException error)
            {
                Assert.Equal(413, error.StatusCode);
                Assert.True(!error.Transient);
                Assert.True(error.QuotaExceeded, "Должен распознаваться отказ по квоте: " + detail);
                Assert.Equal(detail == "Исчерпана квота области", error.AreaQuotaBlocked);
                Assert.True(error.Message.Contains("квот", StringComparison.OrdinalIgnoreCase), error.Message);
                Assert.True(traces.Any(t => t.Contains("HTTP/413 quota")));
            }
        }

        foreach (var body in new HttpContent[]
        {
            new StringContent(JsonSerializer.Serialize(new { detail = "Превышен размер файла" }), Encoding.UTF8, "application/json"),
            new StringContent(JsonSerializer.Serialize(new { detail = "Превышен максимальный размер файла" }), Encoding.UTF8, "application/json"),
            new StringContent(JsonSerializer.Serialize(new { detail = "Превышен размер тела блока" }), Encoding.UTF8, "application/json"),
            new StringContent(""),
            new StringContent("synthetic-secret-413-text")
        })
        {
            using (body)
            {
                using var http = new HttpClient(new Handler(_ => Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge) { Content = body })));
                using var client = new CollectorClient("https://localhost", "synthetic-token", http);
                try
                {
                    client.Register("rphost_1/26121401.log", 10, new string('a', 64)).GetAwaiter().GetResult();
                    throw new Exception("Ожидался отказ 413 по лимиту размера");
                }
                catch (TransportException error)
                {
                    Assert.Equal(413, error.StatusCode);
                    Assert.True(!error.Transient);
                    Assert.True(!error.QuotaExceeded);
                    Assert.True(!error.AreaQuotaBlocked);
                    Assert.Equal("Превышен лимит сервера.", error.Message);
                    Assert.True(!error.Message.Contains("synthetic-secret"));
                }
            }
        }
    }

    public static void RegisterQuotaRetryAndDeliver()
    {
        foreach (var detail in new[] { "Исчерпана квота приёма области", "Исчерпана общая квота приёма" })
        {
            using var fixture = new Fixture();
            fixture.File("rphost_1/26121401.log", "00:01.000001-0,EXCP,0,Descr=quota-test\n");
            var db = Path.Combine(fixture.Root, "queue.db");
            var server = new MemoryCollector();
            int registerAttempts = 0;
            bool quotaFull = true;
            server.Intercept = request =>
            {
                if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/uploads"))
                {
                    registerAttempts++;
                    if (quotaFull) return QuotaResponse(detail);
                }
                return null;
            };
            using var http = new HttpClient(new Handler(server.Handle));
            using var api = new CollectorClient("https://localhost", "synthetic", http);

            using (var queue = LegacyQueue.Open(db, fixture.Root))
            {
                var before = DateTimeOffset.UtcNow;
                var engine = new ClientEngine(fixture.Root, 1, queue, api);
                engine.Run().GetAwaiter().GetResult();
                var item = queue.All().Single();
                Assert.Equal(QueueState.QuotaExceeded, item.State);
                Assert.Equal(1, item.Attempts);
                Assert.Equal(1, registerAttempts);
                Assert.True(item.Error.Contains("квот", StringComparison.OrdinalIgnoreCase), item.Error);
                var delay = new DateTimeOffset(item.NextAttemptTicks, TimeSpan.Zero) - before;
                Assert.True(delay >= TimeSpan.FromMinutes(59) && delay <= TimeSpan.FromMinutes(61),
                    $"Ожидалась задержка около часа, получено {delay}");

                // Повторный проход до истечения часа не обращается к серверу.
                engine.Run().GetAwaiter().GetResult();
                Assert.Equal(1, registerAttempts);

                // Явный флаг retryQuotaNow повторяет сразу (даже если квота всё ещё занята).
                engine.Run(CancellationToken.None, null, null, retryQuotaNow: true).GetAwaiter().GetResult();
                Assert.Equal(2, registerAttempts);
                Assert.Equal(QueueState.QuotaExceeded, queue.All().Single().State);
                Assert.Equal(2, queue.All().Single().Attempts);
            }

            // После перезапуска и освобождения квоты проход по расписанию сам доставляет файл.
            quotaFull = false;
            using (var reopened = new QueueStore(db))
            {
                var persisted = reopened.All().Single();
                Assert.Equal(QueueState.QuotaExceeded, persisted.State);
                reopened.Save(persisted with { NextAttemptTicks = 0 });
                new ClientEngine(fixture.Root, 1, reopened, api).Run().GetAwaiter().GetResult();
                var delivered = reopened.All().Single();
                Assert.Equal(QueueState.Delivered, delivered.State);
                Assert.Equal("", delivered.Error);
                Assert.Equal(1, server.Completions);
            }
        }
    }

    public static void MidTransferChunkQuotaAndAreaBlock()
    {
        using var fixture = new Fixture();
        const string payload1 = "00:01.000001-0,EXCP,0,Descr=chunk-quota-1\n";
        const string payload2 = "00:02.000001-0,EXCP,0,Descr=chunk-quota-2\n";
        fixture.File("rphost_1/26121401.log", payload1);
        fixture.File("rphost_1/26121402.log", payload2);
        var db = Path.Combine(fixture.Root, "queue.db");
        var server = new MultiSlotCollector { ChunkBytes = 8 };
        int chunkAttempts = 0;
        bool quotaFull = true;
        server.Intercept = request =>
        {
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.EndsWith("/chunk"))
            {
                chunkAttempts++;
                // Первый блок первого файла проходит, на втором блоке срабатывает квота области.
                if (quotaFull && chunkAttempts >= 2)
                    return QuotaResponse("Исчерпана квота области");
            }
            return null;
        };

        using var http = new HttpClient(new Handler(server.Handle));
        using var api = new CollectorClient("https://localhost", "synthetic", http);
        using var queue = LegacyQueue.Open(db, fixture.Root);
        var engine = new ClientEngine(fixture.Root, 1, queue, api);
        engine.Run().GetAwaiter().GetResult();

        var items = queue.All().OrderBy(x => x.File.RelativePath, StringComparer.Ordinal).ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal(QueueState.QuotaExceeded, items[0].State);
        Assert.True(items[0].UploadId != null && items[0].Offset == 8, $"Ожидалось смещение 8, получено {items[0].Offset}");
        Assert.True(items[0].NextAttemptTicks > DateTimeOffset.UtcNow.AddMinutes(59).UtcTicks);
        // Второй файл в этом проходе отложен сразу без лишней регистрации, так как заблокирована вся область.
        Assert.Equal(QueueState.QuotaExceeded, items[1].State);
        Assert.True(items[1].UploadId == null);
        Assert.Equal(1, server.Registrations);

        // Повторный проход до истечения часа не делает ни GET, ни PUT, ни POST.
        int getsBefore = server.Gets;
        int regsBefore = server.Registrations;
        int chunksBefore = chunkAttempts;
        engine.Run().GetAwaiter().GetResult();
        Assert.Equal(getsBefore, server.Gets);
        Assert.Equal(regsBefore, server.Registrations);
        Assert.Equal(chunksBefore, chunkAttempts);

        // Квота освободилась, наступило время следующей попытки - оба файла доставляются, первый докачивается со смещения 8.
        quotaFull = false;
        foreach (var item in items) queue.Save(item with { NextAttemptTicks = 0 });
        engine.Run().GetAwaiter().GetResult();

        var after = queue.All().OrderBy(x => x.File.RelativePath, StringComparer.Ordinal).ToList();
        Assert.Equal(QueueState.Delivered, after[0].State);
        Assert.Equal(QueueState.Delivered, after[1].State);
        Assert.Equal(2, server.Registrations);
        Assert.Equal(2, server.Completions);
        Assert.Equal(payload1, Encoding.UTF8.GetString(server.ContentOf("rphost_1/26121401.log")));
        Assert.Equal(payload2, Encoding.UTF8.GetString(server.ContentOf("rphost_1/26121402.log")));
    }

    public static void PartialRoomAllowsSmallerAndOversizeStaysError()
    {
        using var fixture = new Fixture();
        fixture.File("rphost_1/26121401.log", new string('a', 20)); // Не помещается в остаток квоты (10 Б)
        fixture.File("rphost_1/26121402.log", new string('b', 25)); // >= 20 Б: откладывается без лишнего POST
        fixture.File("rphost_1/26121403.log", new string('c', 60)); // > max_file_bytes (50 Б): постоянная ошибка Error
        fixture.File("rphost_1/26121404.log", new string('d', 5));  // < 20 Б: помещается в остаток и доставляется
        var db = Path.Combine(fixture.Root, "queue.db");
        var server = new MultiSlotCollector { MaxFileBytes = 50, ChunkBytes = 64 };
        long remainingQuota = 10;
        int registerCalls = 0;
        server.Intercept = request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/uploads"))
            {
                registerCalls++;
                using var doc = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var size = doc.RootElement.GetProperty("size_bytes").GetInt64();
                if (size > remainingQuota) return QuotaResponse("Исчерпана квота приёма области");
                remainingQuota -= size;
            }
            return null;
        };

        using var http = new HttpClient(new Handler(server.Handle));
        using var api = new CollectorClient("https://localhost", "synthetic", http);
        using var queue = LegacyQueue.Open(db, fixture.Root);
        var engine = new ClientEngine(fixture.Root, 1, queue, api);
        engine.Run().GetAwaiter().GetResult();

        var items = queue.All().OrderBy(x => x.File.RelativePath, StringComparer.Ordinal).ToList();
        Assert.Equal(QueueState.QuotaExceeded, items[0].State);
        Assert.Equal(QueueState.QuotaExceeded, items[1].State);
        Assert.Equal(QueueState.Error, items[2].State);
        Assert.Equal(0L, items[2].NextAttemptTicks);
        Assert.Equal(QueueState.Delivered, items[3].State);
        // 1 запрос на 20 Б (413) + 1 запрос на 5 Б (201); 25 Б отложен локально, 60 Б отсеян до отправки.
        Assert.Equal(2, registerCalls);

        // Квота увеличена - 20 Б и 25 Б догружаются сами, 60 Б остаётся постоянной ошибкой и не повторяется.
        remainingQuota = 1000;
        queue.Save(items[0] with { NextAttemptTicks = 0 });
        queue.Save(items[1] with { NextAttemptTicks = 0 });
        engine.Run().GetAwaiter().GetResult();

        var after = queue.All().OrderBy(x => x.File.RelativePath, StringComparer.Ordinal).ToList();
        Assert.Equal(QueueState.Delivered, after[0].State);
        Assert.Equal(QueueState.Delivered, after[1].State);
        Assert.Equal(QueueState.Error, after[2].State);
        Assert.Equal(QueueState.Delivered, after[3].State);
        Assert.Equal(3, server.Completions);
    }

    public static void ArchiveQuotaRetry()
    {
        using var fixture = new Fixture();
        var oldTime = DateTime.UtcNow.AddHours(-2);
        for (int i = 1; i <= 4; i++)
        {
            var p = fixture.File($"rphost_1/2612140{i}.log", $"00:0{i}.000001-0,EXCP,0,Descr=arc-{i}\n" + new string('x', 400));
            File.SetLastWriteTimeUtc(p, oldTime);
        }
        var db = Path.Combine(fixture.Root, "queue.db");
        var server = new MultiSlotCollector { SupportsArchives = true, MaxArchiveUncompressedBytes = 1000, MaxArchiveFiles = 2, ChunkBytes = 4096 };
        bool quotaFull = true;
        server.Intercept = request =>
        {
            if (quotaFull && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/uploads"))
                return QuotaResponse("Исчерпана квота приёма области");
            return null;
        };

        using var http = new HttpClient(new Handler(server.Handle));
        using var api = new CollectorClient("https://localhost", "synthetic", http);
        using var queue = new QueueStore(db);
        queue.ConfirmObservation(fixture.Root, InitialMode.ModifiedSince, DateTimeOffset.UtcNow.AddDays(-1));
        var engine = new ClientEngine(fixture.Root, 1, queue, api);
        engine.Run().GetAwaiter().GetResult();

        var archives = queue.All();
        Assert.Equal(2, archives.Count);
        Assert.True(archives.All(a => a.IsArchive && a.State == QueueState.QuotaExceeded && a.NextAttemptTicks > DateTimeOffset.UtcNow.AddMinutes(59).UtcTicks));

        // Повтор после освобождения квоты доставляет оба архива.
        quotaFull = false;
        foreach (var a in archives) queue.Save(a with { NextAttemptTicks = 0 });
        engine.Run().GetAwaiter().GetResult();
        Assert.True(queue.All().All(a => a.State == QueueState.Delivered));
        Assert.Equal(2, server.Completions);
    }

    public static void WpfQuotaPresentationAndLifecycle() => CompactWindowTests.InSta(async () =>
    {
        using var fixture = new Fixture();
        var root = Path.Combine(fixture.Root, "exports");
        Directory.CreateDirectory(root);
        var saved = new ClientProfile
        {
            Folder = root,
            Endpoint = "https://localhost",
            Token = "synthetic",
            SourceId = 1,
            Running = true,
            IntervalSeconds = 86400
        }.Approve();
        ProtectedStore.Save(Path.Combine(fixture.Root, "settings.dpapi"), saved);
        using (var queue = new QueueStore(Path.Combine(fixture.Root, saved.QueueKey + ".db")))
            queue.BeginObservation(root, saved.Mode, saved.Since);

        var server = new MemoryCollector();
        bool quotaFull = true;
        server.Intercept = request =>
            quotaFull && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/uploads")
                ? QuotaResponse("Исчерпана квота приёма области")
                : null;
        using var http = new HttpClient(new Handler(server.Handle));
        var window = new MainWindow(fixture.Root, false, p => new CollectorClient(p.Endpoint, p.Token, http)) { ShowActivated = false };
        try
        {
            window.Show();
            await window.TestQuotaPresentationAndLifecycle(fixture, server, () => quotaFull = false);
        }
        finally { window.DisposeTestWindow(); }
    });

    private sealed class MultiSlotCollector
    {
        private readonly object gate = new();
        private readonly Dictionary<string, Slot> byPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Slot> byId = new(StringComparer.OrdinalIgnoreCase);
        public int ChunkBytes { get; set; } = 64;
        public long MaxFileBytes { get; set; } = 100000;
        public bool SupportsArchives { get; set; }
        public long MaxArchiveUncompressedBytes { get; set; }
        public int MaxArchiveFiles { get; set; }
        public int Registrations { get; private set; }
        public int Completions { get; private set; }
        public int Gets { get; private set; }
        public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

        public byte[] ContentOf(string path) { lock (gate) return byPath[path].Bytes.ToArray(); }

        public async Task<HttpResponseMessage> Handle(HttpRequestMessage request)
        {
            var intercepted = Intercept?.Invoke(request);
            if (intercepted != null) return intercepted;
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/status"))
            {
                return TransportTests.Json(new
                {
                    protocol_version = 1,
                    supports_pass_numbers = true,
                    supports_archives = SupportsArchives,
                    max_archive_uncompressed_bytes = MaxArchiveUncompressedBytes,
                    max_archive_files = MaxArchiveFiles,
                    source_id = 1,
                    source_name = "Синтетический",
                    chunk_bytes = ChunkBytes,
                    max_file_bytes = MaxFileBytes
                });
            }
            if (path.EndsWith("/uploads") && request.Method == HttpMethod.Post)
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var rel = json.RootElement.GetProperty("relative_path").GetString()!;
                var size = json.RootElement.GetProperty("size_bytes").GetInt64();
                var kind = json.RootElement.TryGetProperty("kind", out var k) ? k.GetString()! : "file";
                lock (gate)
                {
                    if (!byPath.TryGetValue(rel, out var slot))
                    {
                        slot = new Slot(rel, size, kind);
                        byPath[rel] = slot;
                        byId[slot.Id] = slot;
                        Registrations++;
                    }
                    return slot.ToJson();
                }
            }
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var id = parts[4];
            Slot current;
            lock (gate) current = byId[id];
            if (request.Method == HttpMethod.Get)
            {
                lock (gate) { Gets++; return current.ToJson(); }
            }
            if (path.EndsWith("/chunk"))
            {
                var offset = long.Parse(request.RequestUri.Query.Split('=')[1]);
                byte[] incoming;
                if (request.Content!.Headers.ContentEncoding.Contains("gzip"))
                {
                    using var gzip = new GZipStream(await request.Content.ReadAsStreamAsync(), CompressionMode.Decompress);
                    using var ms = new MemoryStream();
                    await gzip.CopyToAsync(ms);
                    incoming = ms.ToArray();
                }
                else
                {
                    incoming = await request.Content.ReadAsByteArrayAsync();
                }
                lock (gate)
                {
                    if (offset == current.Bytes.Length) current.Bytes.Write(incoming, 0, incoming.Length);
                    return current.ToJson();
                }
            }
            if (path.EndsWith("/complete"))
            {
                lock (gate)
                {
                    if (current.State == "uploading")
                    {
                        current.State = "queued";
                        Completions++;
                    }
                    return current.ToJson();
                }
            }
            throw new InvalidOperationException("Неожиданный запрос: " + path);
        }

        private sealed class Slot(string relative, long size, string kind)
        {
            public string Id { get; } = Guid.NewGuid().ToString();
            public string Relative { get; } = relative;
            public long Size { get; } = size;
            public string Kind { get; } = kind;
            public string State { get; set; } = "uploading";
            public MemoryStream Bytes { get; } = new();
            public HttpResponseMessage ToJson() => TransportTests.Json(new
            {
                upload_id = Id,
                relative_path = Relative,
                size_bytes = Size,
                received_bytes = Bytes.Length,
                status = State,
                job_id = State == "uploading" ? (int?)null : 9,
                error = (string?)null
            });
        }
    }
}

public partial class MainWindow
{
    internal async Task TestQuotaPresentationAndLifecycle(Fixture fixture, MemoryCollector server, Action freeQuota)
    {
        // Дожидаемся завершения автоцикла из Loaded.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await operationsDrained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(running && !busy);

        // 1. Проверка отображения в таблице очереди, сводки папки, фильтра ошибок и ширины колонки «Состояние».
        var retryAt = DateTimeOffset.UtcNow.AddHours(1).UtcTicks;
        ShowQueue(new[]
        {
            new QueueItem(new LocalFile("rphost_1/26121401.log", 2048, 0, 0), State: QueueState.QuotaExceeded,
                NextAttemptTicks: retryAt, Error: "Сервер не принимает журналы: исчерпана квота приёма. Передача будет повторена автоматически."),
            new QueueItem(new LocalFile("rphost_2/26121402.log", 4096, 0, 0), State: QueueState.QuotaExceeded,
                NextAttemptTicks: retryAt, Error: "Сервер не принимает журналы: исчерпана квота приёма."),
            new QueueItem(new LocalFile("rphost_2/26121403.log", 4096, 0, 0), State: QueueState.Error,
                Error: "Превышен лимит сервера.")
        });
        UpdateLayout();
        var collapsed = QueueGrid.Items.Cast<QueueRow>().ToList();
        Assert.Equal("Квота исчерпана: 1", collapsed[0].State);
        Assert.True(collapsed[0].HasError);
        Assert.Equal("Квота: 1 · Ошибок: 1", collapsed[1].State);
        ToggleQueueFolder(collapsed[0]);
        UpdateLayout();
        var quotaRow = QueueGrid.Items.Cast<QueueRow>().Single(x => !x.IsFolder && x.Code == QueueState.QuotaExceeded);
        Assert.Equal("Квота сервера - повтор", quotaRow.State);
        Assert.True(quotaRow.HasError);
        Assert.True(quotaRow.Details.Contains("Следующая попытка:") && quotaRow.Details.Contains("квот"));
        var stateText = (TextBlock)QueueGrid.Columns[1].GetCellContent(quotaRow);
        stateText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(stateText.DesiredSize.Width <= QueueGrid.Columns[1].ActualWidth - 16,
            $"Текст состояния не поместился в колонку: {stateText.DesiredSize.Width} > {QueueGrid.Columns[1].ActualWidth - 16}");

        // Фильтр «Только с ошибками» показывает отклонённый по квоте файл.
        ErrorsOnly.IsChecked = true;
        Assert.True(QueueGrid.Items.Cast<QueueRow>().Any(x => !x.IsFolder && x.Code == QueueState.QuotaExceeded));
        ErrorsOnly.IsChecked = false;
        quotaRow = QueueGrid.Items.Cast<QueueRow>().Single(x => !x.IsFolder && x.Code == QueueState.QuotaExceeded);

        // В режиме паузы кнопка «Повторить выбранное» активна для строки с квотой.
        var wasRunning = running;
        running = false;
        QueueGrid.SelectedItem = quotaRow;
        UpdateRetryButton();
        Assert.True(RetryButton.IsEnabled, "Кнопка «Повторить выбранное» должна быть активна для отказа по квоте");
        running = wasRunning;

        // 2. Живой цикл с отказом 413 по квоте: наблюдение НЕ ставится на паузу, строка статуса объясняет причину.
        fixture.File("exports/rphost_1/26121410.log", "00:01.000001-0,EXCP,0,Descr=live-quota\n");
        await Cycle();
        Assert.True(running, "Отказ 413 по квоте не должен ставить наблюдение на паузу");
        Assert.True(StatusText.Text.Contains("квот", StringComparison.OrdinalIgnoreCase), StatusText.Text);
        using (var queue = OpenQueue(profile))
            Assert.Equal(QueueState.QuotaExceeded, queue.All().Single().State);

        // 3. После освобождения квоты «Отправить сейчас» сразу догружает файл без ожидания часа.
        freeQuota();
        SendButton.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (busy && DateTimeOffset.UtcNow < deadline) await Task.Delay(20);
        await operationsDrained.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using (var queue = OpenQueue(profile))
            Assert.Equal(QueueState.Delivered, queue.All().Single().State);
        Assert.Equal(1, server.Completions);
        Assert.True(running, "Наблюдение должно остаться включённым после «Отправить сейчас»");
    }
}
