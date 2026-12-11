using System.Text;

namespace TjClient.Core;

// Безопасный локальный журнал сетевых обрывов и автопауз: только технические коды, без секретов и путей файлов ТЖ.
public sealed class DiagnosticsLog(string path, long maxBytes = 256 * 1024)
{
    private readonly object gate = new();
    private readonly string path = Path.GetFullPath(path);
    private readonly long maxBytes = Math.Max(4096, maxBytes);

    public string FilePath => path;

    public void Write(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return;
        var clean = entry.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var line = $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {clean}{Environment.NewLine}";
        lock (gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                if (File.Exists(path) && new FileInfo(path).Length + Encoding.UTF8.GetByteCount(line) > maxBytes)
                {
                    var backup = Path.Combine(directory ?? "", Path.GetFileNameWithoutExtension(path) + ".prev" + Path.GetExtension(path));
                    File.Move(path, backup, overwrite: true);
                }
                File.AppendAllText(path, line, Encoding.UTF8);
            }
            catch { /* Ошибка локального журнала диагностики не должна мешать передаче. */ }
        }
    }
}
