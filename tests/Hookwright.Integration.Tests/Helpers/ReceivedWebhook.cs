namespace Hookwright.Integration.Tests.Helpers;

internal sealed class ReceivedWebhook
{
    public ReceivedWebhook(string requestLine, IReadOnlyDictionary<string, string> headers, ReadOnlyMemory<byte> body)
    {
        RequestLine = requestLine;
        Headers = headers;
        Body = body;
    }

    public string RequestLine { get; }

    public IReadOnlyDictionary<string, string> Headers { get; }

    public ReadOnlyMemory<byte> Body { get; }
}