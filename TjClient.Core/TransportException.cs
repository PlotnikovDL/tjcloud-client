using System.Net.Http;
using System.Net.Sockets;

namespace TjClient.Core;

public sealed class TransportException(int statusCode, bool transient, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    internal bool PublicationPending { get; init; }
    public bool QuotaExceeded { get; init; }
    internal bool AreaQuotaBlocked { get; init; }
    public bool Transient { get; } = transient;
    public HttpRequestError? RequestError { get; init; }
    public SocketError? SocketError { get; init; }
}
