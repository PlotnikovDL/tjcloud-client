using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace TjClient.Core;

public enum InitialMode { NewFiles, ModifiedSince }
public enum QueueState { Baseline, Pending, Uploading, Retry, Delivered, Importing, Imported, ImportFailed, Expired, Conflict, Error, ImportStatusUnavailable, AwaitingImport, QuotaExceeded }
public sealed record QueueItem(LocalFile File, string Hash = "", string? UploadId = null, long Offset = 0, QueueState State = QueueState.Pending, long? JobId = null, int Attempts = 0, long NextAttemptTicks = 0, string Error = "", long? RangeStart = null)
{
    public Guid? PassId { get; init; }
    public long? PassNumber { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public long? DisplayNumber => PassNumber ?? JobId;
    public string? FolderIdentity { get; init; }
    public IReadOnlyList<LocalFile>? ArchiveFiles { get; init; }
    public long UncompressedBytes { get; init; }
    public string? ArchivePath { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsArchive => ArchiveFiles is { Count: > 0 } && !string.IsNullOrEmpty(ArchivePath);
    [System.Text.Json.Serialization.JsonIgnore]
    public string UploadPath
    {
        get
        {
            if (IsArchive) return ArchivePath!;
            if (RangeStart is not long start) return File.RelativePath;
            var name = File.RelativePath.ToUpperInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(FolderIdentity == null ? name : FolderIdentity + "\n" + name));
            var parts = File.RelativePath.Split('/');
            return $"tjparts/{Convert.ToHexStringLower(hash)}-{start:x}-{start + File.Size:x}/{parts[^2]}/{parts[^1]}";
        }
    }
}
public sealed class QueueFullException() : IOException("Очередь заполнена. Предел - 10000 передач.");

internal sealed record ArchiveOptions(long TargetUncompressedBytes, long MaxUncompressedBytes, int MaxFiles, TimeSpan ClosedGrace);

public sealed class QueueStore : IDisposable
{
    private const int PageBytes = 64 * 1024;
    private readonly object gate = new();
    private readonly SqliteConnection db;
    private readonly int quota;
    internal string TempDirectory { get; }
    // До Cut лежит история, пропущенная при старте. После Position начинаются новые события.
    private sealed record Cursor(long Created, long Position, long Cut, long History, bool Backfill, bool Aligned);

    public QueueStore(string path, int quota = 10000)
    {
        if (quota is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(quota));
        this.quota = quota;
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);
        TempDirectory = Path.Combine(dir, "tmp");
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        Execute("""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            PRAGMA busy_timeout=5000;
            CREATE TABLE IF NOT EXISTS files(path TEXT PRIMARY KEY COLLATE NOCASE, metadata TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS cursors(path TEXT PRIMARY KEY COLLATE NOCASE, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS payload(path TEXT COLLATE NOCASE, page INTEGER, data BLOB NOT NULL, PRIMARY KEY(path,page)) WITHOUT ROWID;
            """);
        if (Initialized && Setting("journal_cursors") == null)
        {
            using var transaction = db.BeginTransaction();
            foreach (var item in AllLocked())
            {
                bool skipped = item.State == QueueState.Baseline;
                PutCursor(item.File.RelativePath, new(item.File.CreatedTicks, item.File.Size, skipped ? item.File.Size : 0, 0, false, !skipped));
                if (skipped || item.State == QueueState.Imported) Remove(item);
            }
            Set("journal_cursors", "1");
            transaction.Commit();
        }
    }

    public void Bind(string root, string endpoint, long sourceId)
    {
        var identity = new ClientProfile { Folder = root, Endpoint = endpoint, SourceId = sourceId }.QueueKey;
        lock (gate)
        {
            using var transaction = db.BeginTransaction();
            var stored = Setting("identity");
            if (stored != null && stored != identity) throw new InvalidOperationException("Очередь относится к другой папке или получателю. Нужна отдельная подтверждённая очередь.");
            Set("identity", identity);
            transaction.Commit();
        }
    }
    public bool Initialized { get { lock (gate) return Setting("initialized") != null; } }

    public IReadOnlyList<QueueItem> All() { lock (gate) return AllLocked(); }
    private IReadOnlyList<QueueItem> AllLocked()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT metadata FROM files ORDER BY path";
        using var rows = cmd.ExecuteReader();
        var result = new List<QueueItem>();
        while (rows.Read())
        {
            var item = JsonSerializer.Deserialize<QueueItem>(rows.GetString(0))!;
            if (item.JobId != null && (item.State == QueueState.Expired
                || (item.State == QueueState.Delivered && item.UploadId == null)))
                item = item with { State = QueueState.ImportStatusUnavailable, Offset = item.File.Size,
                    Error = "Файл принят. Проверьте результат импорта на сайте." };
            result.Add(item);
        }
        return result;
    }
    public void BeginObservation(string root, InitialMode mode, DateTimeOffset? since)
    {
        lock (gate) { if (Setting("initialized") == null) InitializeObservationLocked(root, mode, since, CancellationToken.None, null); }
    }
    public IReadOnlyList<LocalFile>? PrepareObservation(string root, InitialMode mode, DateTimeOffset? since, CancellationToken ct, Action<int> progress)
    {
        lock (gate)
        {
            long threshold = Threshold(mode, since);
            if (Setting("initialized") != null && DiscoverySince == threshold && (threshold != 0
                || (Setting("initial_mode") ?? nameof(InitialMode.NewFiles)) == mode.ToString())) return null;
            return InitializeObservationLocked(root, mode, since, ct, progress);
        }
    }

    public void ConfirmObservation(string root, InitialMode mode, DateTimeOffset? since)
    {
        lock (gate) InitializeObservationLocked(root, mode, since, CancellationToken.None, null);
    }

    private IReadOnlyList<LocalFile> InitializeObservationLocked(string root, InitialMode mode, DateTimeOffset? since,
        CancellationToken ct, Action<int>? progress)
    {
        long threshold = Threshold(mode, since);
        // Для уже открытых файлов сохраняем границу наблюдения, даже если в файле пока только метка.
        var files = LogScanner.Enumerate(root, ct, progress).ToList();
        using var transaction = db.BeginTransaction();
        bool continueNew = Setting("initialized") != null && mode == InitialMode.NewFiles && DiscoverySince == 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var cursor = GetCursor(file.RelativePath);
            bool selected = mode == InitialMode.ModifiedSince && file.ModifiedTicks >= threshold;
            if (cursor == null) PutCursor(file.RelativePath, InitialCursor(root, file, selected || continueNew));
            else if (selected && cursor.History < cursor.Cut)
                PutCursor(file.RelativePath, cursor with { Backfill = true });
        }
        Set("initial_mode", mode.ToString());
        Set("discovery_since_ticks", threshold.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Set("initialized", "1");
        Set("journal_cursors", "1");
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return files;
    }
    public IReadOnlyList<QueueItem> PreviewPeriod(IReadOnlyList<LocalFile> files, InitialMode mode, DateTimeOffset? since)
    {
        lock (gate)
        {
            long threshold = Threshold(mode, since);
            var preview = AllLocked().ToList();
            bool continueNew = Setting("initialized") != null && mode == InitialMode.NewFiles && DiscoverySince == 0;
            foreach (var file in files)
            {
                var cursor = GetCursor(file.RelativePath);
                bool selected = mode == InitialMode.ModifiedSince && file.ModifiedTicks >= threshold;
                if (cursor == null || cursor.History < cursor.Cut || file.Size > cursor.Position)
                    preview.Add(new(file, State: selected || (cursor == null ? continueNew : cursor.Backfill || file.Size > cursor.Position)
                        ? QueueState.Pending : QueueState.Baseline));
            }
            return preview;
        }
    }
    private static long Threshold(InitialMode mode, DateTimeOffset? since) => mode == InitialMode.NewFiles ? 0 :
        since?.UtcTicks ?? throw new ArgumentException("Выберите дату начала.");
    private long DiscoverySince => Convert.ToInt64(Setting("discovery_since_ticks"));

    private static Cursor InitialCursor(string root, LocalFile file, bool selected)
    {
        if (selected && LogScanner.IsMarkerOnly(root, file)) return new(file.CreatedTicks, 3, 0, 0, false, true);
        return new(file.CreatedTicks, selected ? 0 : file.Size, selected ? 0 : file.Size, 0, false, selected || file.Size == 0);
    }

    internal long BatchLimit { get { lock (gate) return long.TryParse(Setting("batch_limit"), out long bytes) ? bytes : 1; } }
    internal void RememberBatchLimit(long bytes)
    {
        lock (gate)
        {
            long current = long.TryParse(Setting("batch_limit"), out long existing) ? existing : 1;
            if (bytes != current) Set("batch_limit", bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    internal bool Capture(string root, long targetBytes, Guid passId, CancellationToken ct, IReadOnlyList<LocalFile>? snapshot = null,
        Action<int>? progress = null, ArchiveOptions? archives = null)
    {
        lock (gate)
        {
            if (Setting("initialized") == null) throw new InvalidOperationException("Нужно подтвердить начальный режим.");
            long threshold = DiscoverySince;
            int available = quota - Count();
            if (available <= 0) return false;
            var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            var closedCandidates = archives != null ? new List<(LocalFile File, Cursor NextCursor)>() : null;
            var unregisteredArchiveIndex = BuildUnregisteredArchiveIndexLocked();
            bool hasRoom = true;
            foreach (var file in snapshot ?? LogScanner.Enumerate(root, ct, progress))
            {
                ct.ThrowIfCancellationRequested();
                var cursor = GetCursor(file.RelativePath);
                if (cursor == null)
                {
                    cursor = InitialCursor(root, file, file.ModifiedTicks >= threshold);
                    PutCursor(file.RelativePath, cursor);
                }
                if (cursor.Created != file.CreatedTicks || cursor.Position > file.Size) throw new FileChangedException();
                bool history = cursor.Backfill && cursor.History < cursor.Cut;
                if (!history && cursor.Position == file.Size) continue;
                // Если файл попал в ещё не зарегистрированный архив, но успел вырасти до упаковки -
                // отцепляем его от архива сразу, чтобы не нарезать хвост отдельно от начала.
                if (unregisteredArchiveIndex.TryGetValue(file.RelativePath, out var pendingArchivePath))
                {
                    var currentArchive = FindLocked(pendingArchivePath);
                    if (currentArchive is { IsArchive: true, UploadId: null })
                    {
                        var member = currentArchive.ArchiveFiles!.FirstOrDefault(
                            f => string.Equals(f.RelativePath, file.RelativePath, StringComparison.OrdinalIgnoreCase));
                        if (member != null)
                        {
                            var replacement = DetachArchiveFileLocked(currentArchive, member, fileExistsOnDisk: true);
                            unregisteredArchiveIndex.Remove(file.RelativePath);
                            if (replacement != null)
                            {
                                foreach (var kept in replacement.ArchiveFiles!)
                                    unregisteredArchiveIndex[kept.RelativePath] = replacement.UploadPath;
                            }
                            cursor = GetCursor(file.RelativePath)!;
                            history = cursor.Backfill && cursor.History < cursor.Cut;
                            available = quota - Count();
                        }
                    }
                }
                bool wholeHistory = history && cursor.History == 0 && cursor.Cut == file.Size;
                bool wholeFresh = !history && cursor.Position == 0 && cursor.Aligned;
                if (closedCandidates != null
                    && (wholeHistory || wholeFresh)
                    && file.Size > 0
                    && file.Size <= archives!.MaxUncompressedBytes
                    && nowTicks - file.ModifiedTicks >= archives.ClosedGrace.Ticks)
                {
                    if (file.Size == 3 && LogScanner.IsMarkerOnly(root, file))
                    {
                        PutCursor(file.RelativePath, cursor with { History = cursor.Cut, Backfill = false, Aligned = true, Position = Math.Max(3, cursor.Position) });
                        continue;
                    }
                    closedCandidates.Add((file, cursor with { Position = file.Size, History = file.Size, Backfill = false, Aligned = true }));
                    continue;
                }
                if (available <= 0) { hasRoom = false; break; }
                using var log = new LockedLog(root, file, growing: true);
                bool markerAtBoundary = cursor.Cut is > 0 and <= 3 && cursor.History < cursor.Cut && file.Size >= 3;
                if ((markerAtBoundary || (cursor.Position == 0 && file.Size == 3)) && log.StartsWithUtf8Marker())
                {
                    cursor = cursor with { History = cursor.Cut, Backfill = false, Aligned = true, Position = Math.Max(3, cursor.Position) };
                    PutCursor(file.RelativePath, cursor);
                    history = false;
                }
                if (history)
                {
                    long start = cursor.History;
                    foreach (long end in BatchEnds(log.Stream, start, file.Size, cursor.Cut, targetBytes, ct))
                    {
                        bool finished = end >= cursor.Cut;
                        cursor = cursor with { History = end, Backfill = !finished,
                            Aligned = finished || cursor.Aligned, Position = Math.Max(cursor.Position, end) };
                        Stage(file, log, start, end, cursor, passId, ct);
                        start = end;
                        if (--available == 0) { hasRoom = false; break; }
                    }
                    if (!hasRoom) break;
                    if (cursor.Backfill) continue;
                }
                if (cursor.Position == file.Size) continue;
                if (!cursor.Aligned)
                {
                    // Если наблюдение началось посреди записи, пропускаем её до первого полного разделителя.
                    long end = JournalRecords.Ends(log.Stream, 0, file.Size, ct).FirstOrDefault(x => x >= cursor.Cut);
                    if (end == 0) continue;
                    cursor = cursor with { Aligned = true, Position = end };
                    PutCursor(file.RelativePath, cursor);
                }
                long position = cursor.Position;
                foreach (long end in BatchEnds(log.Stream, position, file.Size, file.Size, targetBytes, ct))
                {
                    cursor = cursor with { Position = end };
                    Stage(file, log, position, end, cursor, passId, ct);
                    position = end;
                    if (--available == 0) { hasRoom = false; break; }
                }
                if (!hasRoom) break;
            }
            if (closedCandidates is { Count: > 0 })
            {
                if (!StageArchiveBatches(closedCandidates, archives!, passId, ref available, ct))
                    hasRoom = false;
            }
            return hasRoom;
        }
    }

    private bool StageArchiveBatches(List<(LocalFile File, Cursor NextCursor)> candidates, ArchiveOptions options,
        Guid passId, ref int available, CancellationToken ct)
    {
        var ordered = candidates
            .OrderBy(x => x.File.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.File.RelativePath, StringComparer.Ordinal)
            .ToList();
        var identity = Setting("identity");
        int index = 0;
        while (index < ordered.Count)
        {
            ct.ThrowIfCancellationRequested();
            if (available <= 0) return false;
            var batch = new List<(LocalFile File, Cursor NextCursor)>();
            long batchBytes = 0;
            while (index < ordered.Count && batch.Count < options.MaxFiles)
            {
                var next = ordered[index];
                if (batch.Count > 0 && batchBytes + next.File.Size > options.TargetUncompressedBytes) break;
                batch.Add(next);
                batchBytes += next.File.Size;
                index++;
            }
            var files = batch.Select(x => x.File).ToList();
            var archivePath = ComputeArchivePath(identity, files);
            var item = new QueueItem(
                new LocalFile(archivePath, 0, files.Max(f => f.ModifiedTicks), files.Min(f => f.CreatedTicks)),
                State: QueueState.Pending)
            {
                FolderIdentity = identity,
                PassId = passId,
                ArchivePath = archivePath,
                ArchiveFiles = files,
                UncompressedBytes = batchBytes
            };
            using var tx = db.BeginTransaction();
            SaveLocked(item);
            foreach (var entry in batch) PutCursor(entry.File.RelativePath, entry.NextCursor);
            tx.Commit();
            available--;
        }
        return true;
    }

    private Dictionary<string, string> BuildUnregisteredArchiveIndexLocked()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in AllLocked())
        {
            if (item.IsArchive && item.UploadId == null)
            {
                foreach (var f in item.ArchiveFiles!)
                    map[f.RelativePath] = item.UploadPath;
            }
        }
        return map;
    }

    internal QueueItem? DetachArchiveFile(QueueItem item, LocalFile changed, bool fileExistsOnDisk)
    {
        if (!item.IsArchive) throw new InvalidOperationException("Ожидался элемент архива.");
        lock (gate) return DetachArchiveFileLocked(item, changed, fileExistsOnDisk);
    }

    private QueueItem? DetachArchiveFileLocked(QueueItem item, LocalFile changed, bool fileExistsOnDisk)
    {
        using var tx = db.BeginTransaction();
        Remove(item);
        if (fileExistsOnDisk)
        {
            var existing = GetCursor(changed.RelativePath);
            if (existing != null)
                PutCursor(changed.RelativePath, new Cursor(existing.Created, 0, 0, 0, false, true));
        }
        else
        {
            using var del = db.CreateCommand();
            del.CommandText = "DELETE FROM cursors WHERE path=$p";
            del.Parameters.AddWithValue("$p", changed.RelativePath);
            del.ExecuteNonQuery();
        }
        var remaining = item.ArchiveFiles!
            .Where(f => !string.Equals(f.RelativePath, changed.RelativePath, StringComparison.OrdinalIgnoreCase))
            .ToList();
        QueueItem? replacement = null;
        if (remaining.Count > 0)
        {
            var identity = item.FolderIdentity ?? Setting("identity");
            var archivePath = ComputeArchivePath(identity, remaining);
            replacement = new QueueItem(
                new LocalFile(archivePath, 0, remaining.Max(f => f.ModifiedTicks), remaining.Min(f => f.CreatedTicks)),
                State: QueueState.Pending)
            {
                FolderIdentity = identity,
                PassId = item.PassId,
                ArchivePath = archivePath,
                ArchiveFiles = remaining,
                UncompressedBytes = remaining.Sum(f => f.Size)
            };
            SaveLocked(replacement);
        }
        tx.Commit();
        return replacement;
    }

    internal void CompactIfEmpty()
    {
        lock (gate)
        {
            if (Count() != 0) return;
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA freelist_count";
            var freePages = Convert.ToInt64(cmd.ExecuteScalar());
            if (freePages <= 64) return;
            Execute("VACUUM; PRAGMA wal_checkpoint(TRUNCATE);");
        }
    }

    internal static string ComputeArchivePath(string? folderIdentity, IReadOnlyList<LocalFile> files)
    {
        var sb = new StringBuilder();
        if (folderIdentity != null) sb.Append(folderIdentity).Append('\n');
        foreach (var file in files
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.RelativePath, StringComparer.Ordinal))
        {
            sb.Append(file.RelativePath.ToUpperInvariant()).Append('|')
              .Append(file.Size).Append('|')
              .Append(file.ModifiedTicks).Append('|')
              .Append(file.CreatedTicks).Append('\n');
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return $"tjarchives/{Convert.ToHexStringLower(hash)}.tar.gz";
    }

    private static IEnumerable<long> BatchEnds(FileStream stream, long start, long size, long stopAfter, long target, CancellationToken ct)
    {
        long previous = start;
        foreach (long end in JournalRecords.Ends(stream, start, size, ct))
        {
            if (end - start > target && previous > start)
            {
                yield return previous;
                start = previous;
            }
            previous = end;
            if (end >= stopAfter || end - start >= target)
            {
                yield return end;
                start = end;
            }
            if (end >= stopAfter) break;
        }
        if (previous > start) yield return previous;
    }
    private void Stage(LocalFile source, LockedLog log, long start, long end, Cursor cursor, Guid passId, CancellationToken ct)
    {
        var item = new QueueItem(source with { Size = end - start }, RangeStart: start) { FolderIdentity = Setting("identity"), PassId = passId };
        string key = item.UploadPath;
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO payload(path,page,data) VALUES ($path,$page,$data)";
        cmd.Parameters.AddWithValue("$path", key);
        var page = cmd.Parameters.Add("$page", SqliteType.Integer);
        var data = cmd.Parameters.Add("$data", SqliteType.Blob);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[(int)Math.Min(PageBytes, end - start)];
        for (long offset = start; offset < end;)
        {
            ct.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, end - offset);
            int copied = 0;
            while (copied < count)
            {
                int n = RandomAccess.Read(log.Stream.SafeFileHandle, buffer.AsSpan(copied, count - copied), offset + copied);
                if (n == 0) throw new FileChangedException();
                copied += n;
            }
            hash.AppendData(buffer, 0, count);
            page.Value = (offset - start) / PageBytes;
            data.Value = count == buffer.Length ? buffer : buffer[..count];
            cmd.ExecuteNonQuery();
            offset += count;
        }
        log.Verify();
        SaveLocked(item with { Hash = Convert.ToHexStringLower(hash.GetHashAndReset()) });
        PutCursor(source.RelativePath, cursor);
        tx.Commit();
    }

    internal byte[] ReadPayload(string path, long offset, int count)
    {
        lock (gate)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT page,data FROM payload WHERE path=$p AND page BETWEEN $first AND $last ORDER BY page";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$first", offset / PageBytes);
            cmd.Parameters.AddWithValue("$last", (offset + count - 1) / PageBytes);
            using var rows = cmd.ExecuteReader();
            var bytes = new byte[count];
            int copied = 0;
            while (copied < count && rows.Read())
            {
                long position = offset + copied;
                if (rows.GetInt64(0) != position / PageBytes) break;
                int skip = (int)(position % PageBytes);
                copied += (int)rows.GetBytes(1, skip, bytes, copied, Math.Min(count - copied, PageBytes - skip));
            }
            if (copied != count) throw new InvalidDataException("В локальной очереди отсутствуют байты порции.");
            return bytes;
        }
    }
    public QueueItem? Find(string uploadPath) { lock (gate) return FindLocked(uploadPath); }
    private QueueItem? FindLocked(string uploadPath)
    {
        var json = Lookup("SELECT metadata FROM files WHERE path=$p", uploadPath);
        if (json == null) return null;
        var item = JsonSerializer.Deserialize<QueueItem>(json)!;
        if (item.JobId != null && (item.State == QueueState.Expired
            || (item.State == QueueState.Delivered && item.UploadId == null)))
            item = item with { State = QueueState.ImportStatusUnavailable, Offset = item.File.Size,
                Error = "Файл принят. Проверьте результат импорта на сайте." };
        return item;
    }
    public void Save(QueueItem item)
    {
        lock (gate)
        {
            if (item.State == QueueState.Imported)
            {
                using var tx = db.BeginTransaction();
                Remove(item);
                tx.Commit();
                return;
            }
            SaveLocked(item);
        }
    }
    private void SaveLocked(QueueItem item)
    {
        if (item.State == QueueState.Imported)
        {
            Remove(item);
            return;
        }
        Upsert("INSERT INTO files(path,metadata) VALUES($p,$v) ON CONFLICT(path) DO UPDATE SET metadata=excluded.metadata", item.UploadPath, JsonSerializer.Serialize(item));
    }
    internal void Discard(QueueItem item)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            Remove(item);
            tx.Commit();
        }
    }
    private void Remove(QueueItem item)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM payload WHERE path=$p; DELETE FROM files WHERE path=$p";
        cmd.Parameters.AddWithValue("$p", item.UploadPath);
        cmd.ExecuteNonQuery();
    }
    private int Count() { using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM files"; return Convert.ToInt32(cmd.ExecuteScalar()); }
    private Cursor? GetCursor(string path) => Lookup("SELECT data FROM cursors WHERE path=$p", path) is string json ? JsonSerializer.Deserialize<Cursor>(json) : null;
    private void PutCursor(string path, Cursor cursor) =>
        Upsert("INSERT INTO cursors(path,data) VALUES($p,$v) ON CONFLICT(path) DO UPDATE SET data=excluded.data", path, JsonSerializer.Serialize(cursor));
    private string? Setting(string key) => Lookup("SELECT value FROM settings WHERE key=$p", key);
    private void Set(string key, string value) =>
        Upsert("INSERT INTO settings(key,value) VALUES($p,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);
    private string? Lookup(string sql, string key)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$p", key);
        return cmd.ExecuteScalar() as string;
    }
    private void Upsert(string sql, string key, string value)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$p", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }
    private void Execute(string sql) { using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    public void Dispose() { lock (gate) db.Dispose(); }
}
