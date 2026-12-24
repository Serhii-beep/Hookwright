using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;

using Hookwright.Signing;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Hookwright.Chaos.Tests.Helpers;

internal sealed class HostileEndpointServer : IAsyncDisposable
{
    public const int RetryAfterSeconds = 1;

    private static readonly TimeSpan Trickle = TimeSpan.FromMilliseconds(50);

    private static readonly byte[] Half = "{\"received\":"u8.ToArray();

    private static readonly WebhookVerifier Verifier = new(new HmacSha256Signer());

    private readonly ConcurrentQueue<Arrival> _arrivals = new();
    private readonly ConcurrentDictionary<string, int> _seen = new();
    private readonly TimeSpan _takes;
    private readonly Func<Arrival, Reply> _script;
    private WebApplication? _app;
    private int _sequence;

    private HostileEndpointServer(TimeSpan takes, Func<Arrival, Reply> script)
    {
        _takes = takes;
        _script = script;
    }

    public Uri Url { get; private set; } = new("http://localhost/");

    public WebhookSecret Secret { get; } = WebhookSecret.Generate();

    public IReadOnlyList<Arrival> Arrivals => [.. _arrivals.OrderBy(arrival => arrival.ArrivedAt)];

    public static async Task<HostileEndpointServer> StartAsync(TimeSpan takes, Func<Arrival, Reply> script)
    {
        HostileEndpointServer server = new(takes, script);
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));

        WebApplication app = builder.Build();
        app.Run(server.RespondAsync);
        await app.StartAsync();

        server._app = app;
        server.Url = new Uri(app.Urls.Single());

        return server;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private static async Task ReplyAsync(HttpContext context, Arrival arrival)
    {
        HttpResponse response = context.Response;
        CancellationToken gone = context.RequestAborted;

        switch (arrival.Reply)
        {
            case Reply.Accept:
                response.StatusCode = StatusCodes.Status200OK;
                break;
            case Reply.ServerError:
                response.StatusCode = StatusCodes.Status500InternalServerError;
                break;
            case Reply.Throttle:
                response.StatusCode = StatusCodes.Status429TooManyRequests;
                response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                break;
            case Reply.Gone:
                response.StatusCode = StatusCodes.Status410Gone;
                break;
            case Reply.Hang:
                await Task.Delay(Timeout.InfiniteTimeSpan, gone);
                break;
            case Reply.Drop:
                arrival.Finish();
                context.Abort();
                break;
            case Reply.AcceptThenDrop:
                arrival.Finish();
                await response.Body.FlushAsync(gone);
                context.Abort();
                break;
            case Reply.AcceptHalf:
                arrival.Finish();
                response.ContentLength = 2 * Half.Length;
                await response.Body.WriteAsync(Half, gone);
                await response.Body.FlushAsync(gone);
                context.Abort();
                break;
            case Reply.AcceptSlowly:
                arrival.Finish();

                while (!gone.IsCancellationRequested)
                {
                    await response.Body.WriteAsync(Half.AsMemory(0, 1), gone);
                    await response.Body.FlushAsync(gone);
                    await Task.Delay(Trickle, gone);
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(arrival), arrival.Reply, "No reply is defined for this value.");
        }
    }

    private async Task RespondAsync(HttpContext context)
    {
        using MemoryStream body = new();
        await context.Request.Body.CopyToAsync(body);

        Arrival arrival = Record(context.Request, body.GetBuffer().AsSpan(0, (int)body.Length));

        try
        {
            await Task.Delay(_takes, context.RequestAborted);
            await ReplyAsync(context, arrival);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The sender gave up, or was killed.
        }
        finally
        {
            arrival.Finish();
        }
    }

    private Arrival Record(HttpRequest request, ReadOnlySpan<byte> body)
    {
        Dictionary<string, string> headers = request.Headers.ToDictionary(
            header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        Sent sent = JsonSerializer.Deserialize<Sent>(body).ShouldNotBeNull();
        string eventId = headers.GetValueOrDefault(SignedWebhookHeaders.IdHeaderName, string.Empty);

        Arrival arrival = new()
        {
            EventId = eventId,
            Partition = sent.Partition,
            Index = sent.Index,
            Seen = _seen.AddOrUpdate(eventId, 1, (_, soFar) => soFar + 1),
            Sequence = Interlocked.Increment(ref _sequence),
            Signed = Verifier.Verify(headers, body, [Secret], TimeProvider.System.GetUtcNow()).IsValid,
            ArrivedAt = Stopwatch.GetTimestamp(),
            WallArrivedAt = TimeProvider.System.GetUtcNow().UtcTicks
        };

        arrival.Reply = _script(arrival);
        _arrivals.Enqueue(arrival);

        return arrival;
    }
}