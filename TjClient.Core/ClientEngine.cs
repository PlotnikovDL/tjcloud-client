using System.Runtime.ExceptionServices;

namespace TjClient.Core;

public sealed class ClientEngine(string root, long sourceId, QueueStore queue, CollectorClient api, FolderAccess? folderAccess = null, string? folderLabel = null)
{
    private const int MaxConcurrency = 4;
    private const long TargetArchiveUncompressedBytes = 128L * 1024 * 1024;
    private const int DefaultMaxArchiveFiles = 500;
    private static readonly TimeSpan ClosedFileGrace = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan QuotaRetryDelay = TimeSpan.FromHours(1);

    private readonly FolderAccess access = folderAccess ?? FolderAccess.Current;
    private readonly string? label = string.IsNullOrWhiteSpace(folderLabel) ? null : JournalFolder.NormalizeLabel(folderLabel);
    public event Action<QueueItem>? Progress;
    public event Action<int>? ScanProgress;
    public event Action? RecipientVerified;
    public Task Run(CancellationToken ct = default) => Run(ct, null, null);

    public async Task Run(CancellationToken ct, CollectorStatus? verified, Func<IReadOnlyList<LocalFile>?>? prepareObservation,
        Guid? passId = null, bool retryQuotaNow = false)
    {
        var pass = passId ?? Guid.NewGuid();
        queue.Bind(root, api.Endpoint.AbsoluteUri, sourceId);
        if (queue.All().Any(x => x.State == QueueState.Conflict)) throw new FileChangedException();
        CollectorStatus status;
        try { status = verified ?? await api.Status(ct); }
        catch (TransportException error) when (error.Transient)
        {
            access.Read(() => queue.Capture(root, queue.BatchLimit, pass, ct, prepareObservation?.Invoke(), ScanProgress));
            throw;
        }
        if (status.ProtocolVersion != 1 || status.SourceId != sourceId || status.ChunkBytes is < 1 or > 4194304 || status.MaxFileBytes <= 0)
            throw new InvalidDataException("Несовместимый протокол или изменился получатель.");
        RecipientVerified?.Invoke();
        var target = Math.Min(status.MaxFileBytes, 1024 * 1024);
        queue.RememberBatchLimit(target);
        var archiveOptions = BuildArchiveOptions(status);
        int concurrency = status.SupportsArchives ? MaxConcurrency : 1;
        CleanupArchiveTemps();
        var snapshot = access.Read(() => prepareObservation?.Invoke());
        IOException? scanError = null;
        bool hasRoom = true;
        try { hasRoom = access.Read(() => queue.Capture(root, target, pass, ct, snapshot, ScanProgress, archiveOptions)); }
        catch (IOException error) when (error is not FileChangedException) { scanError = error; }
        // Статус уже известной передачи не зависит от доступности исходного каталога.
        var quotaTracker = new QuotaPassTracker();
        var pollNowTicks = DateTimeOffset.UtcNow.UtcTicks;
        var knownToPoll = queue.All()
            .Where(x => x.UploadId != null
                && x.State is QueueState.Pending or QueueState.Uploading or QueueState.Retry or QueueState.QuotaExceeded
                    or QueueState.Delivered or QueueState.Importing or QueueState.AwaitingImport
                && (x.NextAttemptTicks <= pollNowTicks || (retryQuotaNow && x.State == QueueState.QuotaExceeded)))
            .ToList();
        await RunBounded(knownToPoll, concurrency, ct, async (known, token) =>
        {
            try
            {
                var updated = Apply(known, await api.Get(known.UploadId!, token));
                Save(updated);
                if (updated.IsArchive && ShouldDeleteArchiveTemp(updated.State))
                    ArchivePacker.DeleteQuietly(ArchivePacker.TempPathFor(queue.TempDirectory, updated.UploadPath));
            }
            catch (TransportException error)
            {
                var saved = SaveTransportFailure(known, error);
                if (error.QuotaExceeded) quotaTracker.Record(saved, error, saved.NextAttemptTicks);
                if (error.StatusCode is not (410 or 413)) throw;
            }
        });
        if (!hasRoom && scanError == null)
        {
            try { access.Read(() => queue.Capture(root, target, pass, ct, snapshot, ScanProgress, archiveOptions)); }
            catch (IOException error) when (error is not FileChangedException) { scanError = error; }
        }
        foreach (var known in queue.All().Where(x => !x.IsArchive && x.RangeStart == null && x.Hash.Length != 0 && x.State is QueueState.Delivered or QueueState.Importing or QueueState.Imported or QueueState.ImportFailed or QueueState.Expired or QueueState.ImportStatusUnavailable))
        {
            ct.ThrowIfCancellationRequested();
            if (!access.Read(() => File.Exists(Path.Combine(root, known.File.RelativePath)))) continue;
            try
            {
                using var locked = access.Read(() => new LockedLog(root, known.File));
                if (locked.Hash() != known.Hash) throw new FileChangedException();
                access.Read(locked.Verify);
            }
            catch (FileChangedException error) { Save(known with { State = QueueState.Conflict, Error = error.Message }); throw; }
        }
        int detachedCount = 0;
        await RunPendingTransfers(status, concurrency, scanError, retryQuotaNow, quotaTracker, ct, () => Interlocked.Increment(ref detachedCount));
        if (detachedCount > 0 && scanError == null)
        {
            try { access.Read(() => queue.Capture(root, target, pass, ct, null, ScanProgress, archiveOptions)); }
            catch (IOException error) when (error is not FileChangedException) { scanError = error; }
            await RunPendingTransfers(status, concurrency, scanError, retryQuotaNow, quotaTracker, ct, null);
        }
        CleanupArchiveTemps();
        queue.CompactIfEmpty();
        if (scanError != null) throw scanError;
    }

    private async Task RunPendingTransfers(CollectorStatus status, int concurrency, IOException? scanError, bool retryQuotaNow,
        QuotaPassTracker quotaTracker, CancellationToken ct, Action? onDetached)
    {
        var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
        var pending = queue.All()
            .Where(x => x.State is QueueState.Pending or QueueState.Uploading or QueueState.Retry or QueueState.QuotaExceeded
                && (x.NextAttemptTicks <= nowTicks || (retryQuotaNow && x.State == QueueState.QuotaExceeded))
                && (scanError == null || (!x.IsArchive && x.RangeStart != null)))
            .ToList();
        await RunBounded(pending, concurrency, ct, (item, token) => TransferWithErrorHandling(item, status, quotaTracker, token, onDetached));
    }

    private async Task TransferWithErrorHandling(QueueItem item, CollectorStatus status, QuotaPassTracker quotaTracker, CancellationToken ct, Action? onDetached)
    {
        var current = item;
        try
        {
            if (current.IsArchive)
                await TransferArchive(current, status, quotaTracker, ct, updated => current = updated, onDetached);
            else
                await TransferFile(current, status, quotaTracker, ct);
        }
        catch (FileChangedException error)
        {
            var saved = queue.Find(current.UploadPath) ?? current;
            Save(saved with { State = QueueState.Conflict, Error = error.Message });
            throw;
        }
        catch (TransportException error)
        {
            var saved = SaveTransportFailure(current, error);
            if (error.QuotaExceeded) quotaTracker.Record(saved, error, saved.NextAttemptTicks);
            if (error.StatusCode is not (410 or 413)) throw;
        }
    }

    private bool DeferIfQuotaBlocked(QueueItem item, QuotaPassTracker quotaTracker)
    {
        if (!quotaTracker.TryDefer(item, out var retryAt, out var quotaMessage)) return false;
        var saved = queue.Find(item.UploadPath) ?? item;
        if (saved.JobId == null && saved.State != QueueState.AwaitingImport)
            Save(saved with { State = QueueState.QuotaExceeded, Attempts = saved.Attempts + 1, NextAttemptTicks = retryAt, Error = quotaMessage });
        return true;
    }

    private sealed class QuotaPassTracker
    {
        private readonly object gate = new();
        private bool areaBlocked;
        private long rejectedUnregisteredSize = long.MaxValue;
        private long nextAttemptTicks;
        private string message = "";

        public void Record(QueueItem item, TransportException error, long retryAtTicks)
        {
            lock (gate)
            {
                if (error.AreaQuotaBlocked) areaBlocked = true;
                else if (item.UploadId == null)
                    rejectedUnregisteredSize = Math.Min(rejectedUnregisteredSize, QuotaBytes(item));
                if (nextAttemptTicks == 0 || retryAtTicks < nextAttemptTicks) nextAttemptTicks = retryAtTicks;
                message = error.Message;
            }
        }

        public bool TryDefer(QueueItem item, out long retryAtTicks, out string errorMessage)
        {
            lock (gate)
            {
                if (areaBlocked || (item.UploadId == null && QuotaBytes(item) >= rejectedUnregisteredSize))
                {
                    retryAtTicks = nextAttemptTicks;
                    errorMessage = message;
                    return true;
                }
                retryAtTicks = 0;
                errorMessage = "";
                return false;
            }
        }

        private static long QuotaBytes(QueueItem item) => item.IsArchive ? item.UncompressedBytes : item.File.Size;
    }

    private static async Task RunBounded<T>(IReadOnlyList<T> items, int concurrency, CancellationToken ct, Func<T, CancellationToken, Task> action)
    {
        if (items.Count == 0) return;
        if (concurrency <= 1 || items.Count == 1)
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                await action(item, ct);
            }
            return;
        }
        using var groupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        object errorLock = new();
        Exception? fatal = null;
        var tasks = new List<Task>(items.Count);
        foreach (var item in items)
        {
            tasks.Add(Task.Run(async () =>
            {
                bool acquired = false;
                try
                {
                    await gate.WaitAsync(groupCts.Token);
                    acquired = true;
                    groupCts.Token.ThrowIfCancellationRequested();
                    await action(item, groupCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && groupCts.IsCancellationRequested)
                {
                    // Соседний поток уже остановил проход критической ошибкой.
                }
                catch (Exception error)
                {
                    lock (errorLock)
                    {
                        if (fatal == null)
                        {
                            fatal = error;
                            groupCts.Cancel();
                        }
                    }
                }
                finally
                {
                    if (acquired) gate.Release();
                }
            }, CancellationToken.None));
        }
        await Task.WhenAll(tasks);
        ct.ThrowIfCancellationRequested();
        if (fatal != null) ExceptionDispatchInfo.Capture(fatal).Throw();
    }

    private static ArchiveOptions? BuildArchiveOptions(CollectorStatus status)
    {
        if (!status.SupportsArchives || status.MaxArchiveUncompressedBytes <= 0 || status.MaxArchiveFiles <= 0)
            return null;
        var maxUncompressed = Math.Min(status.MaxArchiveUncompressedBytes, status.MaxFileBytes);
        if (maxUncompressed <= 0) return null;
        var target = Math.Min(TargetArchiveUncompressedBytes, maxUncompressed);
        var maxFiles = Math.Min(DefaultMaxArchiveFiles, status.MaxArchiveFiles);
        return new ArchiveOptions(target, maxUncompressed, maxFiles, ClosedFileGrace);
    }

    private static bool ShouldDeleteArchiveTemp(QueueState state) =>
        state is QueueState.Delivered or QueueState.AwaitingImport or QueueState.Importing
            or QueueState.Imported or QueueState.ImportFailed or QueueState.ImportStatusUnavailable;

    private void CleanupArchiveTemps()
    {
        var active = queue.All()
            .Where(x => x.IsArchive && !ShouldDeleteArchiveTemp(x.State))
            .Select(x => x.UploadPath);
        ArchivePacker.CleanupOrphans(queue.TempDirectory, active);
    }

    private async Task TransferArchive(QueueItem item, CollectorStatus status, QuotaPassTracker quotaTracker, CancellationToken ct,
        Action<QueueItem> trackCurrent, Action? onDetached)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            trackCurrent(item);
            var maxUncompressed = Math.Min(status.MaxArchiveUncompressedBytes, status.MaxFileBytes);
            if (!status.SupportsArchives || maxUncompressed <= 0 || status.MaxArchiveFiles <= 0)
            {
                Save(item with { State = QueueState.Error, NextAttemptTicks = 0,
                    Error = "Сервер не поддерживает пакетную передачу архивов ТЖ." });
                return;
            }
            if (item.UncompressedBytes > maxUncompressed || item.ArchiveFiles!.Count > status.MaxArchiveFiles)
            {
                Save(item with { State = QueueState.Error, NextAttemptTicks = 0,
                    Error = $"Размер или число файлов архива превышает лимит сервера ({maxUncompressed} Б, {status.MaxArchiveFiles} файлов). Остальная очередь продолжается." });
                return;
            }
            if (DeferIfQuotaBlocked(item, quotaTracker)) return;

            var tempPath = ArchivePacker.TempPathFor(queue.TempDirectory, item.UploadPath);
            PackedArchive packed;
            if (item.File.Size > 0 && item.Hash.Length == 64 && ArchivePacker.VerifyTempFile(tempPath, item.File.Size, item.Hash, ct))
            {
                packed = new PackedArchive(tempPath, item.File.Size, item.Hash);
            }
            else
            {
                try
                {
                    packed = ArchivePacker.Pack(root, item.ArchiveFiles!, queue.TempDirectory, item.UploadPath, access, ct,
                        allowGrowing: item.UploadId != null);
                }
                catch (ArchiveFileChangedException changed)
                {
                    if (item.UploadId != null) throw new FileChangedException();
                    ArchivePacker.DeleteQuietly(tempPath);
                    bool exists = access.Read(() => File.Exists(Path.Combine(root, changed.File.RelativePath)));
                    var replacement = queue.DetachArchiveFile(item, changed.File, exists);
                    onDetached?.Invoke();
                    if (replacement == null)
                    {
                        Progress?.Invoke(item with { State = QueueState.Imported });
                        return;
                    }
                    item = replacement;
                    Progress?.Invoke(item);
                    continue;
                }
            }

            if (packed.CompressedBytes > maxUncompressed || packed.CompressedBytes > 2147483648L)
            {
                ArchivePacker.DeleteQuietly(packed.TempFilePath);
                Save(item with { State = QueueState.Error, NextAttemptTicks = 0,
                    Error = $"Размер сжатого архива {packed.CompressedBytes} байт превышает лимит сервера. Остальная очередь продолжается." });
                return;
            }
            if (item.Hash.Length != 0 && item.Hash != packed.Sha256) throw new FileChangedException();
            if (item.File.Size != packed.CompressedBytes || item.Hash != packed.Sha256)
            {
                item = item with { File = item.File with { Size = packed.CompressedBytes }, Hash = packed.Sha256 };
                trackCurrent(item);
                Save(item);
            }
            if (item.UploadId == null)
            {
                item = Apply(item, await api.RegisterArchive(item.UploadPath, item.File.Size, item.Hash,
                    item.UncompressedBytes, item.ArchiveFiles!.Count, ct,
                    status.SupportsPassNumbers ? item.PassId : null,
                    status.SupportsFolders ? label : null));
                trackCurrent(item);
                Save(item);
            }
            if (item.State != QueueState.Uploading)
            {
                if (ShouldDeleteArchiveTemp(item.State)) ArchivePacker.DeleteQuietly(packed.TempFilePath);
                return;
            }
            using (var archiveStream = new FileStream(packed.TempFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
            {
                archiveStream.Position = item.Offset;
                while (item.Offset < item.File.Size)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(status.ChunkBytes, item.File.Size - item.Offset);
                    var bytes = new byte[count];
                    await archiveStream.ReadExactlyAsync(bytes, ct);
                    var upload = await api.ArchiveChunk(item.UploadId!, item.Offset, bytes, ct);
                    if (upload.ReceivedBytes != item.Offset + bytes.Length)
                        throw new InvalidDataException("Сервер подтвердил неверное смещение.");
                    item = Apply(item, upload);
                    trackCurrent(item);
                    Save(item);
                }
            }
            try
            {
                var result = await api.Complete(item.UploadId!, ct);
                item = Apply(item, result, completed: true);
                trackCurrent(item);
                Save(item);
                if (ShouldDeleteArchiveTemp(item.State)) ArchivePacker.DeleteQuietly(packed.TempFilePath);
            }
            catch (TransportException error) when (error.PublicationPending)
            {
                Save(item with { State = QueueState.AwaitingImport, Attempts = 0, NextAttemptTicks = 0, Error = "" });
                ArchivePacker.DeleteQuietly(packed.TempFilePath);
            }
            return;
        }
    }

    private async Task TransferFile(QueueItem item, CollectorStatus status, QuotaPassTracker quotaTracker, CancellationToken ct)
    {
        if (item is { RangeStart: null, UploadId: null, JobId: null, Offset: 0 } && item.File.Size is 0 or 3)
        {
            // Старая очередь хранит файл целиком. Позиция чтения уже сохранена при её обновлении.
            using var small = item.File.Size == 3 ? access.Read(() => new LockedLog(root, item.File)) : null;
            if (small == null || small.StartsWithUtf8Marker())
            {
                if (small != null && item.Hash.Length != 0 && item.Hash != small.Hash()) throw new FileChangedException();
                queue.Discard(item);
                return;
            }
        }
        if (item.File.Size > status.MaxFileBytes || item.File.Size > 2147483648L)
        {
            Save(item with { State = QueueState.Error, NextAttemptTicks = 0,
                Error = $"Размер файла {item.File.Size} байт превышает лимит {Math.Min(status.MaxFileBytes, 2147483648L)} байт. Остальная очередь продолжается. После устранения причины нажмите «Повторить выбранное»." });
            return;
        }
        if (DeferIfQuotaBlocked(item, quotaTracker)) return;
        using var locked = item.RangeStart == null ? access.Read(() => new LockedLog(root, item.File)) : null;
        var hash = locked?.Hash() ?? item.Hash;
        if (locked != null) access.Read(locked.Verify);
        if (item.Hash.Length != 0 && item.Hash != hash) throw new FileChangedException();
        item = item with { Hash = hash };
        Save(item);
        if (item.UploadId == null)
        {
            item = Apply(item, await api.Register(item.UploadPath, item.File.Size, hash, ct,
                status.SupportsPassNumbers ? item.PassId : null,
                status.SupportsFolders ? label : null));
            Save(item);
        }
        if (item.State != QueueState.Uploading) return;
        if (locked != null) locked.Stream.Position = item.Offset;
        while (item.Offset < item.File.Size)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(status.ChunkBytes, item.File.Size - item.Offset);
            byte[] bytes;
            if (locked == null) bytes = queue.ReadPayload(item.UploadPath, item.Offset, count);
            else
            {
                bytes = new byte[count];
                await locked.Stream.ReadExactlyAsync(bytes, ct);
            }
            var upload = await api.Chunk(item.UploadId!, item.Offset, bytes, ct);
            if (upload.ReceivedBytes != item.Offset + bytes.Length) throw new InvalidDataException("Сервер подтвердил неверное смещение.");
            item = Apply(item, upload);
            Save(item);
        }
        if (locked != null && locked.Hash() != hash) throw new FileChangedException();
        if (locked != null) access.Read(locked.Verify);
        try
        {
            var result = await api.Complete(item.UploadId!, ct);
            Save(Apply(item, result, completed: true));
        }
        catch (TransportException error) when (error.PublicationPending)
        {
            Save(item with { State = QueueState.AwaitingImport, Attempts = 0, NextAttemptTicks = 0, Error = "" });
        }
    }
    private QueueItem SaveTransportFailure(QueueItem item, TransportException error)
    {
        var saved = queue.Find(item.UploadPath) ?? item;
        var attempts = saved.Attempts + 1;
        var published = saved.JobId != null || saved.State == QueueState.AwaitingImport;
        var state = error.StatusCode switch
        {
            409 => QueueState.Conflict,
            410 when published => QueueState.ImportStatusUnavailable,
            410 => QueueState.Expired,
            413 when error.QuotaExceeded => published ? saved.State : QueueState.QuotaExceeded,
            _ when error.Transient => published ? saved.State : QueueState.Retry,
            _ => QueueState.Error
        };
        var nextAttempt = error.QuotaExceeded
            ? DateTimeOffset.UtcNow.Add(QuotaRetryDelay).UtcTicks
            : error.Transient
                ? DateTimeOffset.UtcNow.AddSeconds(Math.Min(900, 5 * Math.Pow(2, Math.Min(attempts - 1, 8))) + Random.Shared.NextDouble() * 2).UtcTicks
                : 0;
        var updated = saved with
        {
            State = state,
            Attempts = attempts,
            NextAttemptTicks = nextAttempt,
            Error = state == QueueState.ImportStatusUnavailable ? "Файл принят. Статус импорта недоступен." : error.Message
        };
        Save(updated);
        return updated;
    }
    private void Save(QueueItem item) { queue.Save(item); Progress?.Invoke(item); }
    private static QueueItem Apply(QueueItem item, Upload upload, bool completed = false)
    {
        if (!Guid.TryParse(upload.UploadId, out _) || upload.RelativePath != item.UploadPath || upload.SizeBytes != item.File.Size
            || upload.ReceivedBytes < 0 || upload.ReceivedBytes > item.File.Size || (item.UploadId != null && item.UploadId != upload.UploadId))
            throw new InvalidDataException("Некорректная идентичность передачи в ответе сервера.");
        var state = upload.Status switch
        {
            "uploading" when completed || item.State == QueueState.AwaitingImport => QueueState.AwaitingImport,
            "uploading" => QueueState.Uploading,
            "queued" => QueueState.Delivered,
            "importing" => QueueState.Importing,
            "imported" => QueueState.Imported,
            "failed" => QueueState.ImportFailed,
            "expired" when item.State == QueueState.AwaitingImport => QueueState.ImportStatusUnavailable,
            "expired" => QueueState.Expired,
            _ => throw new InvalidDataException("Неизвестное состояние передачи.")
        };
        if (state == QueueState.AwaitingImport && (upload.ReceivedBytes != item.File.Size || upload.JobId != null))
            throw new InvalidDataException("Сервер не подтвердил полный размер принятого файла.");
        if (item.JobId != null && (upload.JobId != item.JobId || state is QueueState.Uploading or QueueState.Expired))
            throw new InvalidDataException("Сервер изменил состояние принятого файла. Повторная отправка запрещена.");
        if (state is QueueState.Delivered or QueueState.Importing or QueueState.Imported or QueueState.ImportFailed)
            if (upload.ReceivedBytes != item.File.Size || upload.JobId == null) throw new InvalidDataException("Не подтверждено завершение передачи.");
        if (upload.PassNumber is <= 0 || (item.PassNumber != null && upload.PassNumber != null && upload.PassNumber != item.PassNumber))
            throw new InvalidDataException("Сервер вернул неверный номер прохода.");
        return item with { PassNumber = upload.PassNumber ?? item.PassNumber,
            UploadId = upload.UploadId, Offset = upload.ReceivedBytes, State = state, JobId = upload.JobId, Error = state == QueueState.ImportFailed ? "Ошибка импорта. Подробности на сайте." : "", Attempts = upload.ReceivedBytes > item.Offset || state != QueueState.Uploading ? 0 : item.Attempts, NextAttemptTicks = 0 };
    }
}
