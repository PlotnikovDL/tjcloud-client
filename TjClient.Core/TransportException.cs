namespace TjClient.Core;

public sealed class TransportException(int statusCode, bool transient, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    internal bool PublicationPending { get; init; }
    public bool Transient { get; } = transient;
}
