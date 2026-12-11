namespace TjClient.Core;

public sealed record LocalFile(string RelativePath, long Size, long ModifiedTicks, long CreatedTicks);

public static class LogScanner
{
    public static IReadOnlyList<LocalFile> Scan(string root, int? limit = null)
    {
        if (limit is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(limit));
        var result = new List<LocalFile>();
        foreach (var file in Enumerate(root))
        {
            if (IsMarkerOnly(root, file)) continue;
            if (limit.HasValue && result.Count >= limit.Value) throw new QueueFullException();
            result.Add(file);
        }
        return result;
    }

    internal static bool IsMarkerOnly(string root, LocalFile file)
    {
        if (file.Size != 3) return false;
        using var log = new LockedLog(root, file, growing: true);
        return log.StartsWithUtf8Marker();
    }

    internal static IEnumerable<LocalFile> Enumerate(string root, CancellationToken ct = default, Action<int>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Каталог не найден или недоступен.");
        var directory = new DirectoryInfo(Path.GetFullPath(root));
        int count = 0;
        return Walk(directory, 0);

        IEnumerable<LocalFile> Walk(DirectoryInfo current, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (depth > 8) throw new IOException("Превышена глубина каталога (8).");
            EnsureNoReparse(current.FullName);
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (entry is DirectoryInfo child)
                {
                    foreach (var file in Walk(child, depth + 1)) yield return file;
                    continue;
                }
                var relative = Path.GetRelativePath(directory.FullName, entry.FullName).Replace('\\', '/');
                if (!IsLogPath(relative)) continue;
                var info = (FileInfo)entry;
                // При открытом файле 1С размер из листинга каталога может отставать от фактического.
                // Если 1С удалила устаревший файл во время обхода, пропускаем его без срыва цикла.
                long length;
                long modifiedTicks;
                long createdTicks;
                try
                {
                    info.Refresh();
                    if (!info.Exists) continue;
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Ссылки и точки повторного анализа в исходном пути запрещены.");
                    length = info.Length;
                    modifiedTicks = info.LastWriteTimeUtc.Ticks;
                    createdTicks = info.CreationTimeUtc.Ticks;
                }
                catch (FileNotFoundException) { continue; }
                progress?.Invoke(++count);
                if (length != 0) yield return new(relative, length, modifiedTicks, createdTicks);
            }
        }
    }

    public static void EnsureNoReparse(string path)
    {
        for (var current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Ссылки и точки повторного анализа в исходном пути запрещены.");
    }

    public static bool IsLogPath(string path)
    {
        var segments = path.Split('/');
        if (segments.Length < 2 || segments.Length > 10 || segments.Any(s => s.Length == 0 || s is "." or ".."
            || s.Any(c => char.IsControl(c) || "\\:< >\"|?*".Replace(" ", "").Contains(c)) || s.EndsWith('.') || s.EndsWith(' '))) return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(segments[^2], @"^.+_[0-9]+$")) return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(segments[^1], @"^[0-9]{8}\.log$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return false;
        var name = segments[^1];
        return DateTime.TryParseExact("20" + name[..8], "yyyyMMddHH", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _);
    }
}
