using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TjClient.Core;

static class ArchiveTests
{
    private const string EventA = "01:15.000001-10,EXCP,1,Descr='archive-event-a'\r\n";
    private const string EventB = "02:25.000002-12,DBMSSQL,2,Sql='select 1'\r\n";
    private const string EventC = "03:35.000003-5,CALL,1,Context='live-event-c'\r\n";

    public static void ClosedFilesBatchWithoutSqlitePayload()
    {
        using var fixture = new Fixture();
        var oldTime = DateTime.UtcNow.AddMinutes(-30);
        var f1 = fixture.File("rphost_1/26112501.log", string.Concat(Enumerable.Repeat(EventA, 40)));
        var f2 = fixture.File("SRV01/rphost_2/26112502.log", string.Concat(Enumerable.Repeat(EventB, 40)));
        var bom = fixture.File("rphost_1/26112503.log", "\uFEFF");
        var live = fixture.File("rphost_3/26112504.log", EventC);
        File.SetLastWriteTimeUtc(f1, oldTime);
        File.SetLastWriteTimeUtc(f2, oldTime);
        File.SetLastWriteTimeUtc(bom, oldTime);

        var db = Path.Combine(fixture.Root, "queue.db");
        using var server = new ArchiveCollector { ChunkBytes = 256 };
        using var queue = new QueueStore(db);
        queue.BeginObservation(fixture.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);

        var engine = new ClientEngine(fixture.Root, 1, queue, server.Api);
        engine.Run().GetAwaiter().GetResult();

        var archiveUploads = server.Uploads.Values.Where(u => u.Kind == "archive").ToList();
        var fileUploads = server.Uploads.Values.Where(u => u.Kind == "file").ToList();
        Assert.Equal(1, archiveUploads.Count);
        Assert.Equal(1, fileUploads.Count);

        var arc = archiveUploads.Single();
        Assert.Equal(2, arc.FileCount);
        Assert.Equal(new FileInfo(f1).Length + new FileInfo(f2).Length, arc.UncompressedBytes);
        Assert.Equal("identity", arc.LastContentEncoding);
        var extracted = UnpackTarGz(arc.Bytes.ToArray());
        Assert.Equal(2, extracted.Count);
        Assert.True(extracted["rphost_1/26112501.log"].SequenceEqual(File.ReadAllBytes(f1)));
        Assert.True(extracted["SRV01/rphost_2/26112502.log"].SequenceEqual(File.ReadAllBytes(f2)));
        Assert.True(fileUploads.Single().Bytes.ToArray().SequenceEqual(File.ReadAllBytes(live)));

        // Проверяем, что в SQLite payload попала только живая порция, а закрытые файлы туда не писались.
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM payload WHERE path LIKE 'tjarchives/%'";
            Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        }

        // Временный .tar.gz удалён сразу после публикации/доставки.
        Assert.True(!Directory.Exists(queue.TempDirectory) || !Directory.EnumerateFiles(queue.TempDirectory).Any(),
            "Временный архив не удалён после доставки.");

        server.MarkAllImported();
        engine.Run().GetAwaiter().GetResult();
        Assert.Equal(0, queue.All().Count);
    }

    public static void DeterministicPackingAndMidArchiveResume()
    {
        using var fixture = new Fixture();
        var oldTime = DateTime.UtcNow.AddMinutes(-30);
        var f1 = fixture.File("rphost_1/26112501.log", string.Concat(Enumerable.Repeat(EventA, 120)));
        var f2 = fixture.File("rphost_2/26112502.log", string.Concat(Enumerable.Repeat(EventB, 120)));
        File.SetLastWriteTimeUtc(f1, oldTime);
        File.SetLastWriteTimeUtc(f2, oldTime);

        var files = LogScanner.Scan(fixture.Root);
        var tempDir = Path.Combine(fixture.Root, "tmp-det");
        var pathKey = QueueStore.ComputeArchivePath("id", files);
        var p1 = ArchivePacker.Pack(fixture.Root, files, tempDir, pathKey, FolderAccess.Current, CancellationToken.None);
        var bytes1 = File.ReadAllBytes(p1.TempFilePath);
        ArchivePacker.DeleteQuietly(p1.TempFilePath);
        var p2 = ArchivePacker.Pack(fixture.Root, files, tempDir, pathKey, FolderAccess.Current, CancellationToken.None);
        var bytes2 = File.ReadAllBytes(p2.TempFilePath);
        Assert.Equal(p1.Sha256, p2.Sha256);
        Assert.True(bytes1.SequenceEqual(bytes2), "Повторная упаковка должна быть детерминированной.");
        ArchivePacker.DeleteQuietly(p2.TempFilePath);

        var db = Path.Combine(fixture.Root, "queue.db");
        using var server = new ArchiveCollector { ChunkBytes = 256, FailAfterChunkNumber = 1 };
        using (var queue = new QueueStore(db))
        {
            queue.BeginObservation(fixture.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
            var engine = new ClientEngine(fixture.Root, 1, queue, server.Api);
            Assert.Throws<TransportException>(() => engine.Run().GetAwaiter().GetResult());
            var item = queue.All().Single();
            Assert.Equal(QueueState.Retry, item.State);
            Assert.Equal(256L, item.Offset);
            queue.Save(item with { NextAttemptTicks = 0 });
            // Удаляем временный .tar.gz - при возобновлении клиент пересоберёт тот же архив по исходникам.
            ArchivePacker.DeleteQuietly(ArchivePacker.TempPathFor(queue.TempDirectory, item.UploadPath));
        }

        server.FailAfterChunkNumber = 0;
        using (var reopened = new QueueStore(db))
        {
            var engine = new ClientEngine(fixture.Root, 1, reopened, server.Api);
            engine.Run().GetAwaiter().GetResult();
            var item = reopened.All().Single();
            Assert.Equal(QueueState.Delivered, item.State);
            Assert.Equal(1, server.Uploads.Count);
            Assert.Equal(1, server.Uploads.Values.Single().Registrations);
            Assert.Equal(1, server.Uploads.Values.Single().Completions);
        }

        // Подмена исходника после регистрации и пропажи временного файла переводит передачу в Conflict.
        using var fixture2 = new Fixture();
        var f3 = fixture2.File("rphost_1/26112501.log", string.Concat(Enumerable.Repeat(EventA, 120)));
        File.SetLastWriteTimeUtc(f3, oldTime);
        using var server2 = new ArchiveCollector { ChunkBytes = 256, FailAfterChunkNumber = 1 };
        using var queue2 = new QueueStore(Path.Combine(fixture2.Root, "queue2.db"));
        queue2.BeginObservation(fixture2.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
        var engine2 = new ClientEngine(fixture2.Root, 1, queue2, server2.Api);
        Assert.Throws<TransportException>(() => engine2.Run().GetAwaiter().GetResult());
        var partial = queue2.All().Single();
        queue2.Save(partial with { NextAttemptTicks = 0 });
        ArchivePacker.DeleteQuietly(ArchivePacker.TempPathFor(queue2.TempDirectory, partial.UploadPath));
        var tampered = File.ReadAllBytes(f3);
        tampered[0] ^= 0x01;
        File.WriteAllBytes(f3, tampered);
        File.SetLastWriteTimeUtc(f3, oldTime);
        server2.FailAfterChunkNumber = 0;
        Assert.Throws<FileChangedException>(() => engine2.Run().GetAwaiter().GetResult());
        Assert.Equal(QueueState.Conflict, queue2.All().Single().State);
    }

    public static void PreRegistrationGrowingFileDetachesCleanly()
    {
        using var fixture = new Fixture();
        var oldTime = DateTime.UtcNow.AddMinutes(-30);
        var growingPath = fixture.File("rphost_1/26112501.log", EventA);
        var closedPath = fixture.File("rphost_2/26112502.log", EventB);
        File.SetLastWriteTimeUtc(growingPath, oldTime);
        File.SetLastWriteTimeUtc(closedPath, oldTime);

        var db = Path.Combine(fixture.Root, "queue.db");
        using var server = new ArchiveCollector();
        using var queue = new QueueStore(db);
        queue.BeginObservation(fixture.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);

        // Захватываем оба файла в архив, затем до регистрации дописываем первый файл.
        var archiveOpts = new ArchiveOptions(128 * 1024 * 1024, 256 * 1024 * 1024, 500, TimeSpan.FromMinutes(15));
        queue.Bind(fixture.Root, server.Api.Endpoint.AbsoluteUri, 1);
        queue.Capture(fixture.Root, 1024 * 1024, Guid.NewGuid(), CancellationToken.None, null, null, archiveOpts);
        Assert.Equal(1, queue.All().Count);
        Assert.Equal(2, queue.All().Single().ArchiveFiles!.Count);

        File.AppendAllText(growingPath, EventC);

        var engine = new ClientEngine(fixture.Root, 1, queue, server.Api);
        engine.Run().GetAwaiter().GetResult();

        var archives = server.Uploads.Values.Where(u => u.Kind == "archive").ToList();
        var singles = server.Uploads.Values.Where(u => u.Kind == "file").ToList();
        Assert.Equal(1, archives.Count);
        Assert.Equal(1, singles.Count);
        Assert.Equal(1, archives.Single().FileCount);
        var extracted = UnpackTarGz(archives.Single().Bytes.ToArray());
        Assert.True(extracted["rphost_2/26112502.log"].SequenceEqual(File.ReadAllBytes(closedPath)));
        Assert.Equal(EventA + EventC, Encoding.UTF8.GetString(singles.Single().Bytes.ToArray()));
    }

    public static void ParallelTransfersAndFatalErrorStopsSiblings()
    {
        using var fixture = new Fixture();
        var oldTime = DateTime.UtcNow.AddMinutes(-30);
        for (int i = 1; i <= 6; i++)
        {
            var p = fixture.File($"rphost_{i}/261125{i:D2}.log", string.Concat(Enumerable.Repeat(EventA, 20)));
            File.SetLastWriteTimeUtc(p, oldTime);
        }

        using var server = new ArchiveCollector { MaxArchiveFiles = 1, ArtificialDelayMs = 40 };
        using var queue = new QueueStore(Path.Combine(fixture.Root, "queue.db"));
        queue.BeginObservation(fixture.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);

        var engine = new ClientEngine(fixture.Root, 1, queue, server.Api);
        engine.Run().GetAwaiter().GetResult();

        Assert.Equal(6, server.Uploads.Count);
        Assert.True(server.MaxObservedConcurrency >= 2 && server.MaxObservedConcurrency <= 4,
            $"Ожидалась параллельность 2..4, получили {server.MaxObservedConcurrency}");

        // Критическая 401 останавливает параллельный проход и пробрасывает TransportException.
        using var fixture2 = new Fixture();
        for (int i = 1; i <= 4; i++)
        {
            var p = fixture2.File($"rphost_{i}/261125{i:D2}.log", EventA);
            File.SetLastWriteTimeUtc(p, oldTime);
        }
        using var server2 = new ArchiveCollector { MaxArchiveFiles = 1, RejectChunksWith = HttpStatusCode.Unauthorized };
        using var queue2 = new QueueStore(Path.Combine(fixture2.Root, "queue2.db"));
        queue2.BeginObservation(fixture2.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
        Assert.Throws<TransportException>(() => new ClientEngine(fixture2.Root, 1, queue2, server2.Api).Run().GetAwaiter().GetResult());
    }

    public static void SqliteVacuumReclaimsPayloadSpace()
    {
        using var fixture = new Fixture();
        var bigLine = "01:15.000001-10,EXCP,1,Descr='" + new string('z', 200_000) + "'\r\n";
        var f = fixture.File("rphost_1/26112501.log", string.Concat(Enumerable.Repeat(bigLine, 20)));
        var db = Path.Combine(fixture.Root, "queue.db");
        using var server = new ArchiveCollector();
        using var queue = new QueueStore(db);
        queue.BeginObservation(fixture.Root, InitialMode.ModifiedSince, DateTimeOffset.MinValue);
        var engine = new ClientEngine(fixture.Root, 1, queue, server.Api);
        engine.Run().GetAwaiter().GetResult();
        long sizeWithPayload = new FileInfo(db).Length;
        Assert.True(sizeWithPayload > 1_000_000, $"Ожидали раздутый payload (>1 МБ), получили {sizeWithPayload}");

        server.MarkAllImported();
        engine.Run().GetAwaiter().GetResult();
        Assert.Equal(0, queue.All().Count);
        long sizeAfterVacuum = new FileInfo(db).Length;
        Assert.True(sizeAfterVacuum < 256 * 1024, $"Ожидали сжатие SQLite после VACUUM (<256 КБ), получили {sizeAfterVacuum}");
    }

    public static void ArchiveQueueRowPresentation() => TjClient.Wpf.CompactWindowTests.InSta(() =>
    {
        using var fixture = new Fixture();
        var window = new TjClient.Wpf.MainWindow(fixture.Root, false) { ShowActivated = false };
        try
        {
            window.Show();
            var files = Enumerable.Range(1, 7)
                .Select(i => new LocalFile($"rphost_{i}/2611250{i}.log", 1024 * i, 0, 0))
                .ToList();
            var arcPath = QueueStore.ComputeArchivePath("id", files);
            var item = new QueueItem(new LocalFile(arcPath, 4096, 0, 0), Offset: 2048, State: QueueState.Uploading, JobId: 5)
            {
                ArchivePath = arcPath,
                ArchiveFiles = files,
                UncompressedBytes = files.Sum(x => x.Size)
            };
            window.AssertArchiveQueueRow(item);
        }
        finally { window.DisposeTestWindow(); }
        return Task.CompletedTask;
    });

    private static Dictionary<string, byte[]> UnpackTarGz(byte[] blob)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var ms = new MemoryStream(blob);
        using var gz = new GZipStream(ms, CompressionMode.Decompress);
        using var reader = new TarReader(gz);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) != null)
        {
            if (entry.EntryType != TarEntryType.RegularFile) continue;
            using var content = new MemoryStream();
            entry.DataStream!.CopyTo(content);
            result[entry.Name] = content.ToArray();
        }
        return result;
    }

    private sealed class ArchiveUploadSlot
    {
        public readonly object Sync = new();
        public string Id { get; } = Guid.NewGuid().ToString();
        public string RelativePath { get; init; } = "";
        public string Kind { get; init; } = "file";
        public long SizeBytes { get; init; }
        public long UncompressedBytes { get; init; }
        public int FileCount { get; init; }
        public string Sha256 { get; init; } = "";
        public string State { get; set; } = "uploading";
        public string LastContentEncoding { get; set; } = "";
        public int Registrations { get; set; }
        public int Completions { get; set; }
        public MemoryStream Bytes { get; } = new();
    }

    private sealed class ArchiveCollector : IDisposable
    {
        private readonly HttpClient http;
        private int inFlight;
        private int maxConcurrency;
        private int chunkCalls;
        public ConcurrentDictionary<string, ArchiveUploadSlot> Uploads { get; } = new();
        public ConcurrentDictionary<string, ArchiveUploadSlot> ById { get; } = new();
        public CollectorClient Api { get; }
        public int ChunkBytes { get; set; } = 4 * 1024 * 1024;
        public long MaxArchiveUncompressedBytes { get; set; } = 256L * 1024 * 1024;
        public int MaxArchiveFiles { get; set; } = 500;
        public int ArtificialDelayMs { get; set; }
        public int FailAfterChunkNumber { get; set; }
        public HttpStatusCode? RejectChunksWith { get; set; }
        public int MaxObservedConcurrency => Volatile.Read(ref maxConcurrency);

        public ArchiveCollector()
        {
            http = new HttpClient(new Handler(Handle));
            Api = new CollectorClient("https://localhost", "synthetic", http);
        }

        public void MarkAllImported()
        {
            foreach (var u in Uploads.Values)
            {
                lock (u.Sync)
                {
                    if (u.State == "queued") u.State = "imported";
                }
            }
        }

        private async Task<HttpResponseMessage> Handle(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/status"))
            {
                return TransportTests.Json(new
                {
                    protocol_version = 1,
                    supports_pass_numbers = true,
                    supports_archives = true,
                    max_archive_uncompressed_bytes = MaxArchiveUncompressedBytes,
                    max_archive_files = MaxArchiveFiles,
                    source_id = 1,
                    source_name = "Архивный тест",
                    chunk_bytes = ChunkBytes,
                    max_file_bytes = 2L * 1024 * 1024 * 1024
                });
            }

            if (path.EndsWith("/uploads") && request.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var root = doc.RootElement;
                var rel = root.GetProperty("relative_path").GetString()!;
                var kind = root.TryGetProperty("kind", out var k) ? k.GetString()! : "file";
                var slot = Uploads.GetOrAdd(rel, _ =>
                {
                    var created = new ArchiveUploadSlot
                    {
                        RelativePath = rel,
                        Kind = kind,
                        SizeBytes = root.GetProperty("size_bytes").GetInt64(),
                        Sha256 = root.GetProperty("sha256").GetString()!,
                        UncompressedBytes = root.TryGetProperty("uncompressed_bytes", out var u) ? u.GetInt64() : 0,
                        FileCount = root.TryGetProperty("file_count", out var fc) ? fc.GetInt32() : 1
                    };
                    ById[created.Id] = created;
                    return created;
                });
                lock (slot.Sync)
                {
                    slot.Registrations++;
                    return SlotJson(slot);
                }
            }

            var id = path.Split("/uploads/")[1].Split('/')[0];
            var target = ById[id];

            if (path.EndsWith("/chunk") && request.Method == HttpMethod.Put)
            {
                if (RejectChunksWith.HasValue) return new HttpResponseMessage(RejectChunksWith.Value);
                var current = Interlocked.Increment(ref inFlight);
                UpdateMax(current);
                try
                {
                    if (ArtificialDelayMs > 0) await Task.Delay(ArtificialDelayMs);
                    var callNo = Interlocked.Increment(ref chunkCalls);
                    if (FailAfterChunkNumber > 0 && callNo > FailAfterChunkNumber)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    var offset = long.Parse(request.RequestUri.Query.Split('=')[1]);
                    var encoding = string.Join(",", request.Content!.Headers.ContentEncoding);
                    byte[] data;
                    if (target.Kind == "archive")
                    {
                        Assert.Equal("identity", encoding);
                        data = await request.Content.ReadAsByteArrayAsync();
                    }
                    else
                    {
                        Assert.Equal("gzip", encoding);
                        using var gz = new GZipStream(await request.Content.ReadAsStreamAsync(), CompressionMode.Decompress);
                        using var ms = new MemoryStream();
                        await gz.CopyToAsync(ms);
                        data = ms.ToArray();
                    }
                    var expectedHash = request.Headers.GetValues("X-Chunk-SHA256").Single();
                    Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), expectedHash);
                    lock (target.Sync)
                    {
                        target.LastContentEncoding = encoding;
                        if (offset == target.Bytes.Length) target.Bytes.Write(data, 0, data.Length);
                        else Assert.True(offset < target.Bytes.Length && offset + data.Length <= target.Bytes.Length);
                        return SlotJson(target);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            }

            if (path.EndsWith("/complete") && request.Method == HttpMethod.Post)
            {
                lock (target.Sync)
                {
                    Assert.Equal(target.SizeBytes, target.Bytes.Length);
                    Assert.Equal(target.Sha256, Convert.ToHexStringLower(SHA256.HashData(target.Bytes.ToArray())));
                    if (target.State == "uploading") target.Completions++;
                    target.State = "queued";
                    return SlotJson(target);
                }
            }

            lock (target.Sync) return SlotJson(target);
        }

        private void UpdateMax(int value)
        {
            while (true)
            {
                var prev = Volatile.Read(ref maxConcurrency);
                if (value <= prev) return;
                if (Interlocked.CompareExchange(ref maxConcurrency, value, prev) == prev) return;
            }
        }

        private static HttpResponseMessage SlotJson(ArchiveUploadSlot slot) => TransportTests.Json(new
        {
            upload_id = slot.Id,
            relative_path = slot.RelativePath,
            size_bytes = slot.SizeBytes,
            received_bytes = slot.Bytes.Length,
            status = slot.State,
            job_id = slot.State == "uploading" ? (int?)null : 42,
            error = (string?)null,
            pass_number = 1
        });

        public void Dispose() { Api.Dispose(); http.Dispose(); }
    }
}
