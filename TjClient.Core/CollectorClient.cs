using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TjClient.Core;

public sealed record CollectorStatus(int ProtocolVersion, long SourceId, string SourceName, int ChunkBytes, long MaxFileBytes, bool SupportsPassNumbers = false, bool SupportsArchives = false, long MaxArchiveUncompressedBytes = 0, int MaxArchiveFiles = 0, bool SupportsFolders = false);
public sealed record Upload(string UploadId, string RelativePath, long SizeBytes, long ReceivedBytes, string Status, long? JobId, string? Error, long? PassNumber = null);

public sealed class CollectorClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient client;
    private readonly bool ownsClient;
    private readonly Uri endpoint;
    private readonly string token;
    private readonly Action<string>? trace;
    public Uri Endpoint => endpoint;
    public CollectorClient(string endpoint, string token, HttpClient? client = null, Action<string>? trace = null)
    {
        this.endpoint = EndpointPolicy.Parse(endpoint);
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl)) throw new ArgumentException("Укажите ключ источника.");
        this.token = token;
        this.trace = trace;
        this.client = client ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60)
        }) { Timeout = TimeSpan.FromSeconds(90) };
        ownsClient = client == null;
    }
    public Task<CollectorStatus> Status(CancellationToken ct = default) => Send<CollectorStatus>(HttpMethod.Get, "status", null, ct);
    public Task<Upload> Register(string relative, long size, string hash, CancellationToken ct = default, Guid? passId = null, string? folderLabel = null)
    {
        var registration = new Dictionary<string, object> { ["relative_path"] = relative, ["size_bytes"] = size, ["sha256"] = hash };
        if (passId.HasValue) registration["pass_id"] = passId.Value;
        if (!string.IsNullOrEmpty(folderLabel)) registration["folder_label"] = folderLabel;
        var payload = JsonSerializer.Serialize(registration);
        return Send<Upload>(HttpMethod.Post, "uploads", () => new StringContent(payload, Encoding.UTF8, "application/json"), ct);
    }
    public Task<Upload> RegisterArchive(string relative, long size, string hash, long uncompressedBytes, int fileCount, CancellationToken ct = default, Guid? passId = null, string? folderLabel = null)
    {
        var registration = new Dictionary<string, object>
        {
            ["relative_path"] = relative,
            ["size_bytes"] = size,
            ["sha256"] = hash,
            ["kind"] = "archive",
            ["uncompressed_bytes"] = uncompressedBytes,
            ["file_count"] = fileCount
        };
        if (passId.HasValue) registration["pass_id"] = passId.Value;
        if (!string.IsNullOrEmpty(folderLabel)) registration["folder_label"] = folderLabel;
        var payload = JsonSerializer.Serialize(registration);
        return Send<Upload>(HttpMethod.Post, "uploads", () => new StringContent(payload, Encoding.UTF8, "application/json"), ct);
    }
    public async Task<Upload> Chunk(string id, long offset, byte[] data, CancellationToken ct = default)
    {
        if (data.Length > 4 * 1024 * 1024 || data.Length == 0) throw new ArgumentOutOfRangeException(nameof(data));
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Optimal, true)) await gzip.WriteAsync(data, ct);
        var compressed = memory.ToArray();
        var chunkHash = Convert.ToHexStringLower(SHA256.HashData(data));
        return await Send<Upload>(HttpMethod.Put, $"uploads/{Id(id)}/chunk?offset={offset}", () =>
        {
            var body = new ByteArrayContent(compressed);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            body.Headers.ContentEncoding.Add("gzip");
            return body;
        }, ct, chunkHash);
    }
    public Task<Upload> ArchiveChunk(string id, long offset, byte[] data, CancellationToken ct = default)
    {
        if (data.Length > 4 * 1024 * 1024 || data.Length == 0) throw new ArgumentOutOfRangeException(nameof(data));
        var chunkHash = Convert.ToHexStringLower(SHA256.HashData(data));
        return Send<Upload>(HttpMethod.Put, $"uploads/{Id(id)}/chunk?offset={offset}", () =>
        {
            var body = new ByteArrayContent(data);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            body.Headers.ContentEncoding.Add("identity");
            return body;
        }, ct, chunkHash);
    }
    public Task<Upload> Complete(string id, CancellationToken ct = default) => Send<Upload>(HttpMethod.Post, $"uploads/{Id(id)}/complete", null, ct);
    public Task<Upload> Get(string id, CancellationToken ct = default) => Send<Upload>(HttpMethod.Get, $"uploads/{Id(id)}", null, ct);
    private static string Id(string id) => Guid.Parse(id).ToString();

    private async Task<T> Send<T>(HttpMethod method, string path, Func<HttpContent?>? createContent, CancellationToken ct, string? chunkHash = null)
    {
        var label = SanitizePath(method, path);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (client.Timeout != Timeout.InfiniteTimeSpan) deadline.CancelAfter(client.Timeout);
            try
            {
                var result = await SendCore<T>(method, path, createContent?.Invoke(), deadline.Token, chunkHash, forceNewConnection: attempt > 0);
                if (attempt > 0) trace?.Invoke($"network-retry-ok {label}");
                return result;
            }
            catch (HttpRequestException e)
            {
                ct.ThrowIfCancellationRequested();
                var socketError = FindSocketError(e);
                var details = FormatDetails(e.HttpRequestError.ToString(), socketError);
                var certError = IsCertificateOrTlsSecurityError(e);
                if (!certError && attempt == 0)
                {
                    trace?.Invoke($"network-retry {label} {details}");
                    continue;
                }
                trace?.Invoke($"network-error {label} {(certError ? "tls" : "transient")} {details}");
                throw new TransportException(0, !certError, certError
                    ? $"Сертификат или TLS-соединение не прошли проверку ({details})."
                    : $"Сетевая ошибка ({details}). Передача будет продолжена после задержки.")
                {
                    RequestError = e.HttpRequestError,
                    SocketError = socketError
                };
            }
            catch (IOException e)
            {
                ct.ThrowIfCancellationRequested();
                var socketError = FindSocketError(e);
                var details = FormatDetails(e.GetType().Name, socketError);
                if (attempt == 0)
                {
                    trace?.Invoke($"network-retry {label} {details}");
                    continue;
                }
                trace?.Invoke($"network-error {label} io {details}");
                throw new TransportException(0, true, $"Сетевой обрыв при чтении ответа ({details}). Передача будет продолжена после задержки.")
                {
                    SocketError = socketError
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                trace?.Invoke($"network-timeout {label}");
                throw new TransportException(0, true, "Сервер не ответил вовремя.");
            }
            catch (JsonException)
            {
                if (attempt == 0)
                {
                    trace?.Invoke($"network-retry {label} JsonException");
                    continue;
                }
                trace?.Invoke($"network-error {label} json JsonException");
                throw new TransportException(0, true, "Некорректный формат ответа сервера (JsonException). Передача будет продолжена после задержки.");
            }
        }
        throw new InvalidOperationException();
    }

    private async Task<T> SendCore<T>(HttpMethod method, string path, HttpContent? content, CancellationToken ct, string? chunkHash, bool forceNewConnection)
    {
        using var request = new HttpRequestMessage(method, new Uri(endpoint, "/api/collector/v1/" + path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Requested-With", "TJCloudClient");
        if (forceNewConnection) request.Headers.ConnectionClose = true;
        if (chunkHash != null) request.Headers.Add("X-Chunk-SHA256", chunkHash);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var code = (int)response.StatusCode;
            if (code == 503 && method == HttpMethod.Post && path.EndsWith("/complete", StringComparison.Ordinal)
                && await IsPublicationPending(response, ct))
                throw new TransportException(503, true, "Файл принят, ожидается обработка.") { PublicationPending = true };
            if (code == 413)
            {
                var detail = await TryReadDetail(response, ct);
                if (IsQuotaDetail(detail))
                {
                    trace?.Invoke($"http-error {SanitizePath(method, path)} HTTP/413 quota");
                    throw new TransportException(413, false,
                        "Сервер не принимает журналы: исчерпана квота приёма. Передача будет повторена автоматически.")
                    {
                        QuotaExceeded = true,
                        AreaQuotaBlocked = IsAreaQuotaBlockedDetail(detail)
                    };
                }
            }
            trace?.Invoke($"http-error {SanitizePath(method, path)} HTTP/{code}");
            throw new TransportException(code, code is 408 or 429 or 500 or 502 or 503 or 504, code switch
            {
                401 => "Ключ недействителен или отозван. Отправка остановлена.",
                403 => "Источник приостановлен. Отправка остановлена.",
                409 => "Конфликт файла или смещения. Отправка остановлена.",
                410 => "Передача истекла. Требуется явная повторная регистрация.",
                413 => "Превышен лимит сервера.",
                >= 300 and < 400 => "Перенаправление запрещено. Проверьте HTTPS-адрес.",
                _ => $"Сервер отклонил запрос (HTTP {code})."
            });
        }
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var body = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (body.Length + read > 65536) throw new InvalidDataException("Слишком большой ответ сервера.");
            body.Write(buffer, 0, read);
        }
        return JsonSerializer.Deserialize<T>(body.ToArray(), Json) ?? throw new InvalidDataException("Пустой ответ сервера.");
    }

    internal static bool IsCertificateOrTlsSecurityError(HttpRequestException error)
    {
        if (error.HttpRequestError != HttpRequestError.SecureConnectionError) return false;
        for (Exception? current = error.InnerException; current != null; current = current.InnerException)
        {
            if (current is SocketException or IOException) return false;
        }
        return true;
    }

    internal static SocketError? FindSocketError(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
        {
            if (current is SocketException socket) return socket.SocketErrorCode;
        }
        return null;
    }

    internal static string FormatDetails(string primary, SocketError? socketError) =>
        socketError.HasValue ? $"{primary}, SocketError.{socketError.Value}" : primary;

    private static string SanitizePath(HttpMethod method, string path)
    {
        var clean = path.Split('?', 2)[0];
        if (clean.StartsWith("uploads/", StringComparison.Ordinal))
        {
            var slash = clean.IndexOf('/', 8);
            clean = slash < 0 ? "uploads/<id>" : "uploads/<id>" + clean[slash..];
        }
        return $"{method.Method} /api/collector/v1/{clean}";
    }

    internal static bool IsQuotaDetail(string? detail) => detail is
        "Исчерпана квота приёма области"
        or "Исчерпана квота области"
        or "Исчерпана общая квота приёма";

    internal static bool IsAreaQuotaBlockedDetail(string? detail) => detail is
        "Исчерпана квота области";

    private static async Task<bool> IsPublicationPending(HttpResponseMessage response, CancellationToken ct) =>
        // В версии 1 приёмник области подтверждает публикацию этим ответом до появления задания.
        await TryReadDetail(response, ct) == "Файл сохранён, ожидается подтверждение автозагрузки";

    private static async Task<string?> TryReadDetail(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/json" || response.Content.Headers.ContentLength > 1024)
            return null;
        var bytes = new byte[1025];
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        var size = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
        if (size == bytes.Length) return null;
        try
        {
            using var json = JsonDocument.Parse(bytes.AsMemory(0, size));
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String
                ? detail.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }
    public void Dispose() { if (ownsClient) client.Dispose(); }
}
