using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Hookwright.Integration.Tests.Helpers;

internal sealed class WebhookReceiver : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Channel<ReceivedWebhook> _received = Channel.CreateUnbounded<ReceivedWebhook>();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _serving;

    public WebhookReceiver()
    {
        _listener.Start();
        Url = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/hooks");
        _serving = ServeAsync();
    }

    public Uri Url { get; }

    public Task<ReceivedWebhook> NextAsync(CancellationToken token)
    {
        return _received.Reader.ReadAsync(token).AsTask().WaitAsync(Patience, token);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _serving;

        _listener.Dispose();
        _stopping.Dispose();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(_stopping.Token);

                try
                {
                    await AnswerAsync(client.GetStream(), _stopping.Token);
                }
                catch (IOException)
                {
                    // The sender hung up. The next connection is answered all the same.
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    private async Task AnswerAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] buffer = new byte[64 * 1024];
        int read = 0;
        int head;

        while ((head = buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8)) < 0)
        {
            read += await ReadSomeAsync(stream, buffer, read, token);
        }

        string[] lines = Encoding.ASCII.GetString(buffer, 0, head).Split("\r\n");
        Dictionary<string, string> headers = lines.Skip(1)
            .Select(line => line.Split(':', 2))
            .ToDictionary(pair => pair[0].Trim(), pair => pair[1].Trim(), StringComparer.OrdinalIgnoreCase);
        int body = head + 4;
        int length = int.Parse(headers["Content-Length"], CultureInfo.InvariantCulture);

        while (read < body + length)
        {
            read += await ReadSomeAsync(stream, buffer, read, token);
        }

        _received.Writer.TryWrite(new ReceivedWebhook(lines[0], headers, buffer.AsMemory(body, length)));

        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
    }

    private static async Task<int> ReadSomeAsync(NetworkStream stream, byte[] buffer, int from, CancellationToken token)
    {
        int some = await stream.ReadAsync(buffer.AsMemory(from), token);

        return some > 0 ? some : throw new IOException("The sender hung up in the middle of its request.");
    }
}