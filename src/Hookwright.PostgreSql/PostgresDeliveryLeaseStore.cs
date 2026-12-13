using Hookwright.Core.Deliveries;
using Hookwright.Core.Storage;
using Hookwright.EntityFrameworkCore.Stores;

using Microsoft.EntityFrameworkCore;

namespace Hookwright.PostgreSql;

/// <summary>
/// The PostgreSQL claim.
/// </summary>
/// <remarks>
/// The two indexes over partitions each cover a delivery only while it is in certain states, and
/// PostgreSQL uses such an index only where it can read those states in the statement. So the
/// statements that rely on them name the states by number: 0 is pending, 1 in flight and 6
/// blocked.
/// </remarks>
public sealed class PostgresDeliveryLeaseStore : EfDeliveryLeaseStore
{
    /// <summary>
    /// Creates the store.
    /// </summary>
    public PostgresDeliveryLeaseStore(DbContext context)
        : base(context)
    {

    }

    /// <inheritdoc />
    protected override IComparer<Guid> EndpointOrder => Comparer<Guid>.Default;

    /// <inheritdoc />
    public override async Task<int> UnblockAsync(CancellationToken cancellationToken)
    {
        return await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE hookwright_deliveries AS d
                SET state = {(short)DeliveryState.Pending}
                FROM (
                    SELECT blocked.id
                    FROM hookwright_deliveries AS blocked
                    WHERE blocked.state = {(short)DeliveryState.Blocked}
                        AND blocked.id = (
                            SELECT first.id
                            FROM hookwright_deliveries AS first
                            WHERE first.endpoint_id = blocked.endpoint_id
                                AND first.partition_key = blocked.partition_key
                                AND first.state IN (0, 1, 6)
                            ORDER BY first.created_at, first.id
                            LIMIT 1)
                    FOR UPDATE SKIP LOCKED) AS freed
                WHERE d.id = freed.id
                """, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<TakenDelivery>> TakeAsync(
        string leaseOwner,
        int count,
        DateTimeOffset now,
        DateTimeOffset leaseExpiresAt,
        ClaimRound round,
        Guid after,
        Guid upTo,
        CancellationToken cancellationToken)
    {
        DateTimeOffset dueBy = now.ToUniversalTime();
        DateTimeOffset expiresAt = leaseExpiresAt.ToUniversalTime();
        Guid[] limited = [.. round.Limits.Select(limit => limit.Key.Value)];
        int[] limits = [.. round.Limits.Select(limit => limit.Value)];

        return await Context.Database
             .SqlQuery<TakenDelivery>($"""
                WITH RECURSIVE lane AS (
                    (SELECT d.endpoint_id, d.next_attempt_at
                    FROM hookwright_deliveries AS d
                    WHERE d.state = {(short)DeliveryState.Pending}
                        AND d.endpoint_id > {after}
                        AND d.endpoint_id <= {upTo}
                    ORDER BY d.endpoint_id, d.next_attempt_at
                    LIMIT 1)
                    UNION ALL
                    SELECT following.endpoint_id, following.next_attempt_at
                    FROM lane
                    CROSS JOIN LATERAL (
                        SELECT d.endpoint_id, d.next_attempt_at
                        FROM hookwright_deliveries AS d
                        WHERE d.state = {(short)DeliveryState.Pending}
                            AND d.endpoint_id > lane.endpoint_id
                            AND d.endpoint_id <= {upTo}
                        ORDER BY d.endpoint_id, d.next_attempt_at
                        LIMIT 1) AS following),
                due AS (
                    SELECT taken.id, taken.blocked
                    FROM lane
                    CROSS JOIN LATERAL (
                        SELECT d.id,
                            d.partition_key IS NOT NULL AND d.id <> (
                                SELECT first.id
                                FROM hookwright_deliveries AS first
                                WHERE first.endpoint_id = d.endpoint_id
                                    AND first.partition_key = d.partition_key
                                    AND first.state IN (0, 1, 6)
                                ORDER BY first.created_at, first.id
                                LIMIT 1) AS blocked
                        FROM hookwright_deliveries AS d
                        WHERE d.state = {(short)DeliveryState.Pending}
                            AND d.endpoint_id = lane.endpoint_id
                            AND d.next_attempt_at <= {dueBy}
                        ORDER BY d.next_attempt_at
                        LIMIT COALESCE(({limits})[array_position({limited}, lane.endpoint_id)], {round.PerEndpoint})
                        FOR UPDATE SKIP LOCKED) AS taken
                    WHERE lane.next_attempt_at <= {dueBy}
                    LIMIT {count})
                UPDATE hookwright_deliveries AS d
                SET state = CASE WHEN due.blocked THEN {(short)DeliveryState.Blocked} ELSE {(short)DeliveryState.InFlight} END,
                    lease_owner = CASE WHEN due.blocked THEN NULL ELSE {leaseOwner} END,
                    lease_expires_at = CASE WHEN due.blocked THEN NULL ELSE {expiresAt} END,
                    attempt_count = d.attempt_count + CASE WHEN due.blocked THEN 0 ELSE 1 END
                FROM due
                WHERE d.id = due.id
                RETURNING d.id AS "Id", d.endpoint_id AS "EndpointId", due.blocked AS "Blocked"
                """)
             .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task BlockBehindAsync(IReadOnlyList<Guid> blocked, CancellationToken cancellationToken)
    {
        Guid[] ids = [.. blocked];

        await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE hookwright_deliveries AS d
                SET state = {(short)DeliveryState.Blocked}
                FROM (
                    SELECT waiting.id
                    FROM hookwright_deliveries AS known
                    INNER JOIN hookwright_deliveries AS waiting
                        ON waiting.endpoint_id = known.endpoint_id
                        AND waiting.partition_key = known.partition_key
                        AND waiting.created_at > known.created_at
                    WHERE known.id = ANY({ids})
                        AND waiting.state = 0
                    LIMIT {BlockedAtOnce}
                    FOR UPDATE OF waiting SKIP LOCKED) AS behind
                WHERE d.id = behind.id
                """, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> UnblockNextAsync(IReadOnlyList<Guid> known, CancellationToken cancellationToken)
    {
        Guid[] ids = [.. known];

        return await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE hookwright_deliveries AS d
                SET state = {(short)DeliveryState.Pending}
                FROM (
                    SELECT next.id
                    FROM hookwright_deliveries AS next
                    WHERE next.state = {(short)DeliveryState.Blocked}
                        AND next.id = ANY(ARRAY(
                            SELECT (
                                SELECT first.id
                                FROM hookwright_deliveries AS first
                                WHERE first.endpoint_id = known.endpoint_id
                                    AND first.partition_key = known.partition_key
                                    AND first.state IN (0, 1, 6)
                                ORDER BY first.created_at, first.id
                                LIMIT 1)
                            FROM hookwright_deliveries AS known
                            WHERE known.id = ANY({ids})))
                    FOR UPDATE SKIP LOCKED) AS freed
                WHERE d.id = freed.id
                """, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async Task<int> UpdateDeliveriesAsync(
        string leaseOwner,
        IReadOnlyList<DeliveryCompletion> completions,
        CancellationToken cancellationToken)
    {
        Guid[] ids = [.. completions.Select(completion => completion.DeliveryId.Value)];
        short[] states = [.. completions.Select(completion => (short)completion.State)];
        DateTimeOffset?[] nextAttemptAt = [.. completions.Select(completion => completion.NextAttemptAt?.ToUniversalTime())];
        DateTimeOffset?[] completedAt = [.. completions.Select(completion => completion.CompletedAt?.ToUniversalTime())];
        int[] attemptsGivenBack = [.. completions.Select(completion => completion.GivesBackAttempt ? 1 : 0)];

        return await Context.Database
            .ExecuteSqlAsync($"""
                UPDATE hookwright_deliveries AS d
                SET state = v.state,
                    next_attempt_at = COALESCE(v.next_attempt_at, d.next_attempt_at),
                    completed_at = v.completed_at,
                    lease_owner = NULL,
                    lease_expires_at = NULL,
                    attempt_count = d.attempt_count - v.attempts_given_back
                FROM unnest({ids}, {states}, {nextAttemptAt}, {completedAt}, {attemptsGivenBack})
                    AS v(id, state, next_attempt_at, completed_at, attempts_given_back)
                WHERE d.id = v.id AND d.lease_owner = {leaseOwner}
            """, cancellationToken).ConfigureAwait(false);
    }
}