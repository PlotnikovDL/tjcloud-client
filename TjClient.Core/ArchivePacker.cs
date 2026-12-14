using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TjClient.Core;

public sealed class ArchiveFileChangedException(LocalFile file, Exception inner)
    : IOException("Файл архива изменился до начала передачи.", inner)
{
    public LocalFile File { get; } = file;
}

internal sealed record PackedArchive(string TempFilePath, long CompressedBytes, string Sha256);

internal static class ArchivePacker
{
    public static string TempPathFor(string tempDir, string archiveUploadPath)
    {
        var name = Path.GetFileName(archiveUploadPath);
        if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".tar.gz", StringComparison.Ordinal))
            throw new ArgumentException("Некорректный путь архива.", nameof(archiveUploadPath));
        return Path.Combine(tempDir, name);
    }

    public static PackedArchive Pack(string root, IReadOnlyList<LocalFile> files, string tempDir, string archiveUploadPath,
        FolderAccess access, CancellationToken ct, bool allowGrowing = false)
    {
        if (files.Count == 0) throw new ArgumentException("Список файлов архива пуст.", nameof(files));
        Directory.CreateDirectory(tempDir);
        var finalPath = TempPathFor(tempDir, archiveUploadPath);
        var partPath = finalPath + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        var ordered = files
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.RelativePath, StringComparer.Ordinal)
            .ToList();
        try
        {
            string sha256;
            long compressedBytes;
            using (var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var hashing = new HashingWriteStream(output))
            {
                using (var gzip = new GZipStream(hashing, CompressionLevel.Optimal, leaveOpen: true))
                using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
                {
                    foreach (var file in ordered)
                    {
                        ct.ThrowIfCancellationRequested();
                        LockedLog locked;
                        try
                        {
                            locked = access.Read(() => new LockedLog(root, file, growing: allowGrowing));
                        }
                        catch (IOException error)
                        {
                            throw new ArchiveFileChangedException(file, error);
                        }
                        using (locked)
                        {
                            try
                            {
                                if (!allowGrowing && locked.Stream.Length != file.Size) throw new FileChangedException();
                                locked.Stream.Position = 0;
                                using var bounded = new ExactLengthStream(locked.Stream, file.Size);
                                var entry = new PaxTarEntry(TarEntryType.RegularFile, file.RelativePath)
                                {
                                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
                                    ModificationTime = new DateTimeOffset(file.ModifiedTicks, TimeSpan.Zero),
                                    Uid = 0,
                                    Gid = 0,
                                    UserName = "",
                                    GroupName = "",
                                    DataStream = bounded
                                };
                                tar.WriteEntry(entry);
                                if (bounded.BytesRead != file.Size || (!allowGrowing && locked.Stream.Length != file.Size))
                                    throw new FileChangedException();
                                access.Read(locked.Verify);
                            }
                            catch (IOException error) when (error is not ArchiveFileChangedException)
                            {
                                throw new ArchiveFileChangedException(file, error);
                            }
                        }
                    }
                }
                hashing.Flush();
                output.Flush();
                sha256 = hashing.FinishHash();
                compressedBytes = hashing.BytesWritten;
            }
            File.Move(partPath, finalPath, overwrite: true);
            return new PackedArchive(finalPath, compressedBytes, sha256);
        }
        catch
        {
            DeleteQuietly(partPath);
            throw;
        }
    }

    public static bool VerifyTempFile(string path, long expectedSize, string expectedSha256, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        try
        {
            var info = new FileInfo(path);
            if (info.Length != expectedSize) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }
            return string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), expectedSha256, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static void DeleteQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static void CleanupOrphans(string tempDir, IEnumerable<string> activeArchiveUploadPaths)
    {
        if (!Directory.Exists(tempDir)) return;
        var keep = new HashSet<string>(
            activeArchiveUploadPaths.Select(p => Path.GetFileName(p)),
            StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var file in Directory.EnumerateFiles(tempDir))
            {
                var name = Path.GetFileName(file);
                if (!keep.Contains(name)) DeleteQuietly(file);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class HashingWriteStream(Stream inner) : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long BytesWritten { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            hash.AppendData(buffer, offset, count);
            inner.Write(buffer, offset, count);
            BytesWritten += count;
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length == 0) return;
            hash.AppendData(buffer);
            inner.Write(buffer);
            BytesWritten += buffer.Length;
        }
        public string FinishHash() => Convert.ToHexStringLower(hash.GetHashAndReset());
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) hash.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class ExactLengthStream(Stream inner, long length) : Stream
    {
        private long position;
        public long BytesRead => position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => position;
            set
            {
                if (value < 0 || value > length) throw new ArgumentOutOfRangeException(nameof(value));
                inner.Position = value;
                position = value;
            }
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var left = length - position;
            if (left <= 0) return 0;
            var toRead = (int)Math.Min(count, left);
            var n = inner.Read(buffer, offset, toRead);
            if (n == 0) throw new FileChangedException();
            position += n;
            return n;
        }
        public override int Read(Span<byte> buffer)
        {
            var left = length - position;
            if (left <= 0) return 0;
            var toRead = (int)Math.Min(buffer.Length, left);
            var n = inner.Read(buffer[..toRead]);
            if (n == 0) throw new FileChangedException();
            position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = target;
            return target;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
