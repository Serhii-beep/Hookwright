using System.Diagnostics;
using System.Net;
using System.Text.Json;

using Hookwright.Chaos.Tests.Helpers;
using Hookwright.Signing;

namespace Hookwright.Chaos.Tests;

public sealed class HostileEndpointServerTests
{
    private static readonly HmacSha256Signer Signer = new();

    [Theory]
    [InlineData(nameof(Reply.Accept), HttpStatusCode.OK)]
    [InlineData(nameof(Reply.ServerError), HttpStatusCode.InternalServerError)]
    [InlineData(nameof(Reply.Throttle), HttpStatusCode.TooManyRequests)]
    [InlineData(nameof(Reply.Gone), HttpStatusCode.Gone)]
    public async Task Server_GivenAReplyThatIsAnAnswer_AnswersWithItsStatus(string reply, HttpStatusCode status)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using HostileEndpointServer server = await HostileEndpointServer.StartAsync(TimeSpan.Zero, _ => Enum.Parse<Reply>(reply));
        using HttpClient client = new();
        using HttpRequestMessage request = Signed(server, "evt_1", new Sent(null, 0, string.Empty));

        using HttpResponseMessage response = await client.SendAsync(request, token);

        response.StatusCode.ShouldBe(status);
        response.Headers.RetryAfter?.Delta.ShouldBe(
            status is HttpStatusCode.TooManyRequests ? TimeSpan.FromSeconds(HostileEndpointServer.RetryAfterSeconds) : null);
    }

    [Fact]
    public async Task Server_GivenHang_AnswersNothingUntilTheSenderGivesUp()
    {
        TimeSpan patience = TimeSpan.FromMilliseconds(300);
        CancellationToken token = TestContext.Current.CancellationToken;
        await using HostileEndpointServer server = await HostileEndpointServer.StartAsync(TimeSpan.Zero, _ => Reply.Hang);
        using HttpClient client = new() { Timeout = patience };
        using HttpRequestMessage request = Signed(server, "evt_1", new Sent(null, 0, string.Empty));

        await Should.ThrowAsync<TaskCanceledException>(() => client.SendAsync(request, token));

        Arrival arrival = server.Arrivals.ShouldHaveSingleItem();
        arrival.Failed.ShouldBeTrue();
        arrival.Accepted.ShouldBeFalse();
    }

    [Fact]
    public async Task Server_GivenDrop_CutsTheConnectionWithoutAnAnswer()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using HostileEndpointServer server = await HostileEndpointServer.StartAsync(TimeSpan.Zero, _ => Reply.Drop);
        using HttpClient client = new();
        using HttpRequestMessage request = Signed(server, "evt_1", new Sent(null, 0, string.Empty));

        await Should.ThrowAsync<HttpRequestException>(() => client.SendAsync(request, token));

        server.Arrivals.ShouldHaveSingleItem().Failed.ShouldBeTrue();
    }

    [Theory]
    [InlineData(nameof(Reply.AcceptThenDrop))]
    [InlineData(nameof(Reply.AcceptHalf))]
    public async Task Server_GivenAnAcceptanceItCutsShort_LeavesTheSenderWithNoWholeAnswer(string reply)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using HostileEndpointServer server = await HostileEndpointServer.StartAsync(TimeSpan.Zero, _ => Enum.Parse<Reply>(reply));
        using HttpClient client = new();
        using HttpRequestMessage request = Signed(server, "evt_1", new Sent(null, 0, string.Empty));

        Exception cut = await Should.ThrowAsync<Exception>(async () =>
        {
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            await response.Content.ReadAsByteArrayAsync(token);
        });

        (cut is HttpRequestException or IOException).ShouldBeTrue(cut.ToString());
        Arrival arrival = server.Arrivals.ShouldHaveSingleItem();
        arrival.Accepted.ShouldBeTrue();
        arrival.MayBeRepeated.ShouldBeTrue();
    }

    [Fact]
    public async Task Server_GivenAcceptSlowly_AnswersAtOnceAndKeepsTheBodyComing()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using HostileEndpointServer server = await HostileEndpointServer.StartAsync(TimeSpan.Zero, _ => Reply.AcceptSlowly);
        using HttpClient client = new();
        using HttpRequestMessage request = Signed(server, "evt_1", new Sent(null, 0, string.Empty));

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        await using Stream body = await response.Content.ReadAsStreamAsync(token);
        long started = Stopwatch.GetTimestamp();
        byte[] three = new byte[3];
        await body.ReadExactlyAsync(three, token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Stopwatch.GetElapsedTime(started).ShouldBeGreaterThan(TimeSpan.FromMilliseconds(50));
        server.Arrivals.ShouldHaveSingleItem().MayBeRepeated.ShouldBeFalse();
    }

    [Fact]
    public async Task Server_Always_RecordsWhatArrivedAndLetsTheScriptAnswerByIt()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        await using HostileEndpointServer server = await HostileEndpointServer.StartAsync(
            TimeSpan.Zero, arrival => arrival.Seen == 1 ? Reply.ServerError : Reply.Accept);
        using HttpClient client = new();

        using HttpRequestMessage first = Signed(server, "evt_1", new Sent("order-7", 4, string.Empty));
        using HttpResponseMessage refused = await client.SendAsync(first, token);
        using HttpRequestMessage again = Signed(server, "evt_1", new Sent("order-7", 4, string.Empty));
        using HttpResponseMessage accepted = await client.SendAsync(again, token);
        using HttpRequestMessage forged = Signed(server, "evt_2", new Sent(null, 5, string.Empty), WebhookSecret.Generate());
        using HttpResponseMessage unverified = await client.SendAsync(forged, token);

        refused.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        IReadOnlyList<Arrival> arrivals = server.Arrivals;
        arrivals.Select(arrival => (arrival.EventId, arrival.Partition, arrival.Index, arrival.Seen, arrival.Sequence, arrival.Signed)).ShouldBe(
        [
            ("evt_1", "order-7", 4, 1, 1, true),
            ("evt_1", "order-7", 4, 2, 2, true),
            ("evt_2", null, 5, 1, 3, false)
        ]);
        arrivals.ShouldAllBe(arrival => arrival.FinishedAt >= arrival.ArrivedAt && arrival.FinishedAt < long.MaxValue);
    }

    private static HttpRequestMessage Signed(HostileEndpointServer server, string eventId, Sent sent, WebhookSecret? key = null)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(sent);
        SignedWebhookHeaders signed = SignedWebhookHeaders.Create(
            Signer, eventId, TimeProvider.System.GetUtcNow(), body, [key ?? server.Secret]);
        HttpRequestMessage request = new(HttpMethod.Post, server.Url) { Content = new ByteArrayContent(body) };

        request.Headers.Add(SignedWebhookHeaders.IdHeaderName, signed.Id);
        request.Headers.Add(SignedWebhookHeaders.TimestampHeaderName, signed.Timestamp);
        request.Headers.Add(SignedWebhookHeaders.SignatureHeaderName, signed.Signature);

        return request;
    }
}