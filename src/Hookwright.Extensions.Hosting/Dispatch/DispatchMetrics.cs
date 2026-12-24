using System.Collections.Frozen;
using System.Diagnostics.Metrics;

using Hookwright.Core.Deliveries;

namespace Hookwright.Dispatch;

/// <summary>
/// The engine's counters, on the one meter an OpenTelemetry pipeline subscribes to by name.
/// </summary>
public static class DispatchMetrics
{
    /// <summary>
    /// The meter every Hookwright instrument hangs off.
    /// </summary>
    public const string MeterName = "Hookwright";

    private static readonly Meter Meter = new(MeterName);

    private static readonly FrozenDictionary<AttemptOutcome, KeyValuePair<string, object?>> OutcomeTags =
        Enum.GetValues<AttemptOutcome>().ToFrozenDictionary(
            outcome => outcome,
            outcome => new KeyValuePair<string, object?>("outcome", outcome.ToString()));

    internal static readonly Counter<long> Claimed = Meter.CreateCounter<long>(
        "hookwright.deliveries.claimed", "{delivery}", "Deliveries taken under a lease.");

    internal static readonly Counter<long> Reclaimed = Meter.CreateCounter<long>(
        "hookwright.leases.reclaimed", "{delivery}", "Deliveries returned to the queue because the worker holding them never reported back.");

    internal static readonly Counter<long> Released = Meter.CreateCounter<long>(
        "hookwright.leases.released", "{delivery}", "Deliveries handed back by a worker that stopped before starting them.");

    internal static readonly Counter<long> Blocked = Meter.CreateCounter<long>(
        "hookwright.deliveries.blocked", "{delivery}", "Deliveries a claim came to and set aside, because an older delivery of their partition was unfinished.");

    internal static readonly Counter<long> Stranded = Meter.CreateCounter<long>(
        "hookwright.deliveries.stranded", "{delivery}", "Deliveries found set aside with nothing unfinished ahead of them, and returned to the queue.");

    internal static readonly Counter<long> Attempted = Meter.CreateCounter<long>(
        "hookwright.deliveries.attempted", "{delivery}", "Attempts made, tagged with their outcome.");

    internal static readonly Counter<long> Stale = Meter.CreateCounter<long>(
        "hookwright.deliveries.stale", "{delivery}", "Deliveries returned to the queue unattempted because too little of their lease remained to send them under.");

    internal static readonly Counter<long> Deferred = Meter.CreateCounter<long>(
        "hookwright.deliveries.deferred", "{delivery}", "Deliveries returned to the queue unattempted because their endpoint's circuit would not admit them.");

    internal static readonly Counter<long> Cancelled = Meter.CreateCounter<long>(
        "hookwright.deliveries.cancelled", "{delivery}", "Deliveries abandoned unattempted because their endpoint had been disabled.");

    internal static readonly Counter<long> Late = Meter.CreateCounter<long>(
        "hookwright.completions.late", "{delivery}", "Results the store dropped because the lease had lapsed and the delivery been reclaimed.");

    internal static readonly Counter<long> Lost = Meter.CreateCounter<long>(
        "hookwright.completions.lost", "{delivery}", "Results the store could not record. Their leases lapse and the deliveries are attempted again.");

    internal static readonly Counter<long> CircuitsOpened = Meter.CreateCounter<long>(
        "hookwright.circuits.opened", "{circuit}", "Endpoint circuits opened by a run of failures, failed probes included.");

    internal static readonly Counter<long> CircuitsClosed = Meter.CreateCounter<long>(
        "hookwright.circuits.closed", "{circuit}", "Endpoint circuits closed by a probe that was answered.");

    internal static readonly Counter<long> EndpointsDisabled = Meter.CreateCounter<long>(
        "hookwright.endpoints.disabled", "{endpoint}", "Endpoints the engine disabled, for a 410 or for failing longer than allowed.");

    internal static readonly Counter<long> EndpointsHeld = Meter.CreateCounter<long>(
        "hookwright.endpoints.held", "{endpoint}", "Pauses an endpoint asked for, by saying it had too many requests or by naming a delay with a failure.");

    internal static void CountAttempt(AttemptOutcome outcome)
    {
        Attempted.Add(1, OutcomeTags[outcome]);
    }
}