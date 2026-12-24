using System.Diagnostics;

using Hookwright.Core.Deliveries;

namespace Hookwright.Chaos.Tests.Helpers;

internal static class Invariants
{
    public static readonly TimeSpan Slack = TimeSpan.FromMilliseconds(200);

    public static IReadOnlyList<string> Violations(
        IReadOnlyList<Delivery> deliveries,
        IReadOnlyList<Arrival> arrivals,
        TimeSpan retryStep,
        long lapsed)
    {
        List<string> violations = [];
        ILookup<string, Arrival> byEvent = arrivals.ToLookup(arrival => arrival.EventId);
        HashSet<string> published = [.. deliveries.Select(delivery => delivery.EventId.ToString())];
        bool retired = arrivals.Any(arrival => arrival.Reply is Reply.Gone);
        List<string> early = [];
        int repeats = 0;

        foreach (Arrival arrival in arrivals)
        {
            if (!published.Contains(arrival.EventId))
            {
                violations.Add($"The endpoint was sent {arrival.EventId}, which nobody published to it.");
            }

            if (!arrival.Signed)
            {
                violations.Add($"A request for {arrival.EventId} carried a signature that does not verify.");
            }
        }

        foreach (Delivery delivery in deliveries)
        {
            Arrival[] seen = [.. byEvent[delivery.EventId.ToString()]];

            if (!delivery.IsTerminal || delivery.LeaseOwner is not null)
            {
                violations.Add($"{delivery.Id} was left {delivery.State}, leased to {delivery.LeaseOwner ?? "nobody"}.");
            }

            if (delivery.State is DeliveryState.Succeeded && !seen.Any(arrival => arrival.Accepted))
            {
                violations.Add($"{delivery.Id} is recorded as delivered, and its endpoint never accepted {delivery.EventId}.");
            }

            if (IsLost(delivery, seen, retired))
            {
                violations.Add($"{delivery.Id} ended {delivery.State}, and its endpoint never refused {delivery.EventId} for good.");
            }

            repeats += Math.Max(0, seen.Length - 1 - seen.Count(arrival => arrival.MayBeRepeated));
            early.AddRange(EarlyRetries(seen, retryStep));
        }

        if (repeats > lapsed)
        {
            violations.Add($"{repeats} requests repeated one that had not failed, and only {lapsed} leases lapsed to explain them.");
        }

        if (early.Count > lapsed)
        {
            violations.AddRange(early);
        }

        violations.AddRange(OutOfOrder(deliveries, byEvent));
        violations.AddRange(SentWhilePaused(arrivals));

        return violations;
    }

    public static int MostAtOnce(IReadOnlyList<Arrival> arrivals)
    {
        int atOnce = 0;
        int most = 0;

        foreach ((long _, int change) in arrivals
            .SelectMany(arrival => new[] { (At: arrival.ArrivedAt, Change: 1), (At: arrival.FinishedAt, Change: -1) })
            .OrderBy(edge => edge.At)
            .ThenBy(edge => edge.Change))
        {
            atOnce += change;
            most = Math.Max(most, atOnce);
        }

        return most;
    }

    private static bool IsLost(Delivery delivery, Arrival[] seen, bool retired)
    {
        return delivery.State switch
        {
            DeliveryState.Failed => !seen.Any(arrival => arrival.Reply is Reply.Gone),
            DeliveryState.Cancelled => !retired,
            DeliveryState.Dead => true,
            _ => false
        };
    }

    private static IEnumerable<string> EarlyRetries(Arrival[] seen, TimeSpan retryStep)
    {
        for (int i = 0; i + 1 < seen.Length; i++)
        {
            if (!seen[i].MayBeRepeated)
            {
                continue;
            }

            TimeSpan asked = seen[i].Reply is Reply.Throttle
                ? TimeSpan.FromSeconds(Math.Max(HostileEndpointServer.RetryAfterSeconds, retryStep.TotalSeconds))
                : retryStep;
            TimeSpan waited = Between(seen[i], seen[i + 1]);

            if (waited < asked - Slack)
            {
                yield return $"{seen[i].EventId} came back {waited.TotalMilliseconds:F0} ms after {seen[i].Reply}, which asks for {asked.TotalMilliseconds:F0} ms.";
            }
        }
    }

    private static IEnumerable<string> SentWhilePaused(IReadOnlyList<Arrival> arrivals)
    {
        TimeSpan asked = TimeSpan.FromSeconds(HostileEndpointServer.RetryAfterSeconds);

        foreach (Arrival throttled in arrivals.Where(arrival => arrival.Reply is Reply.Throttle))
        {
            int sent = arrivals.Count(arrival =>
                Stopwatch.GetElapsedTime(throttled.FinishedAt, arrival.ArrivedAt) > Slack
                && Between(throttled, arrival) < asked - Slack);

            if (sent > 0)
            {
                yield return $"The endpoint asked to be left alone for {asked.TotalSeconds:F0} s after {throttled.EventId}, and was sent {sent} requests inside that time.";
            }
        }
    }

    private static TimeSpan Between(Arrival finished, Arrival next)
    {
        TimeSpan steady = Stopwatch.GetElapsedTime(finished.FinishedAt, next.ArrivedAt);
        TimeSpan wall = TimeSpan.FromTicks(next.WallArrivedAt - finished.WallFinishedAt);

        return steady > wall ? steady : wall;
    }

    private static IEnumerable<string> OutOfOrder(IReadOnlyList<Delivery> deliveries, ILookup<string, Arrival> byEvent)
    {
        foreach (IGrouping<string?, Delivery> partition in deliveries
            .Where(delivery => delivery.PartitionKey is not null)
            .GroupBy(delivery => delivery.PartitionKey))
        {
            long settledAt = 0;
            int ahead = -1;
            Delivery? unsent = null;

            foreach (Delivery delivery in partition.OrderBy(delivery => delivery.CreatedAt))
            {
                Arrival[] seen = [.. byEvent[delivery.EventId.ToString()]];

                if (seen.Length == 0)
                {
                    unsent ??= delivery;

                    continue;
                }

                if (unsent is not null)
                {
                    yield return $"Partition '{partition.Key}': {seen[0].Index} was sent, and {unsent.Id}, published before it, never was.";
                }

                if (seen[0].ArrivedAt < settledAt)
                {
                    yield return $"Partition '{partition.Key}': {seen[0].Index} was sent before {ahead} was settled.";
                }

                settledAt = (seen.FirstOrDefault(arrival => arrival.Accepted) ?? seen[^1]).FinishedAt;
                ahead = seen[0].Index;
            }
        }
    }
}